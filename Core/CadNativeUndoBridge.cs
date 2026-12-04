using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Runtime;
using process_pipeline.Core.Config;
using process_pipeline.Core.Maintenance;
using process_pipeline.Utils;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace process_pipeline.Core
{
    /// <summary>
    /// 带有“非当前主图 DWG 副作用”的可逆操作接口（例如：纯内存核查状态标记、跨外部 B.dwg 双图回滚）。
    /// 当 AutoCAD 原生 Undo/Redo 回滚/重做当前图纸中的非持久化序号 Xrecord 时，
    /// 由 <see cref="NativeUndoTimelineState"/> 精准回放非主图副作用，且绝不二次改写当前主图数据库以保护原生 Redo 栈。
    /// </summary>
    public interface INativeUndoSideEffectOperation : IUserOperation
    {
        /// <summary>
        /// 仅回滚非主图副作用（纯内存状态 / 外部 B.dwg），禁止对当前活动主图 Database 执行写事务。
        /// </summary>
        void ReplaySideEffectUndo();

        /// <summary>
        /// 仅重做非主图副作用（纯内存状态 / 外部 B.dwg），禁止对当前活动主图 Database 执行写事务。
        /// </summary>
        void ReplaySideEffectRedo();
    }

    /// <summary>
    /// 单文档与 AutoCAD 原生 Undo/Redo 深度融合的时间轴状态（挂载于 <see cref="DocumentCheckSession"/>）。
    ///
    /// 核心设计：
    /// 1. 在文档 NamedObjectsDictionary 中按需创建一个非持久化 Xrecord（PIPE_PLUGIN_UNDO_JOURNAL，
    ///    通过 Database.MarkObjectNonPersistent 标记，100% 参与 AutoCAD 原生 U/UNDO/REDO/MREDO 且绝不写入保存的 DWG 文件）；
    /// 2. 所有带非主图副作用的操作（如纯内存“标为已忽略”或双图维护）在同一个原生命令 Undo Group 内推进序号树（ParentSeq -> Seq），
    ///    支持单步、多步（UNDO N / MREDO N）及任意分支撤回重做的精确回放；
    /// 3. 同步维护轻量操作描述栈（NativeUndoLabels / NativeRedoLabels），驱动核查面板与属性面板的 Undo/Redo 按钮提示与可用态。
    /// </summary>
    public sealed class NativeUndoTimelineState
    {
        public const string JournalDictionaryKey = "PIPE_PLUGIN_UNDO_JOURNAL";
        private const int MaxTrackedLabels = 128;

        private sealed class JournalNode
        {
            public int Seq { get; set; }
            public int ParentSeq { get; set; }
            public INativeUndoSideEffectOperation Operation { get; set; }
        }

        private readonly Dictionary<int, JournalNode> _nodes = new Dictionary<int, JournalNode>();
        private readonly List<string> _undoLabels = new List<string>();
        private readonly List<string> _redoLabels = new List<string>();

        private int _seqAllocator;

        public ObjectId JournalXrecordId { get; private set; } = ObjectId.Null;
        public int CurrentJournalSeq { get; private set; }
        public bool IsReplayingSideEffect { get; private set; }

        public event EventHandler StateChanged;

        public bool CanNativeUndo => _undoLabels.Count > 0;
        public bool CanNativeRedo => _redoLabels.Count > 0;
        public int NativeUndoDepth => _undoLabels.Count;
        public int NativeRedoDepth => _redoLabels.Count;
        public string NextNativeUndoDescription => _undoLabels.Count > 0 ? _undoLabels[_undoLabels.Count - 1] : string.Empty;
        public string NextNativeRedoDescription => _redoLabels.Count > 0 ? _redoLabels[_redoLabels.Count - 1] : string.Empty;

        /// <summary>
        /// 确保当前文档存在非持久化序号 Xrecord（首次创建时临时关闭 Undo 录制，避免首步撤销误删该 Xrecord 自身）。
        /// </summary>
        public ObjectId EnsureJournalXrecord(Autodesk.AutoCAD.DatabaseServices.Database db)
        {
            if (db == null || db.IsDisposed)
                return ObjectId.Null;

            if (!JournalXrecordId.IsNull && JournalXrecordId.IsValid && !JournalXrecordId.IsErased)
                return JournalXrecordId;

            bool prevUndoRecording = db.UndoRecording;
            try
            {
                if (prevUndoRecording)
                {
                    db.DisableUndoRecording(true);
                }

                using (PaletteRefreshManager.SuppressEventsScope())
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    var nod = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForWrite);
                    if (nod.Contains(JournalDictionaryKey))
                    {
                        ObjectId existingId = nod.GetAt(JournalDictionaryKey);
                        if (!existingId.IsNull && existingId.IsValid && !existingId.IsErased)
                        {
                            if (tr.GetObject(existingId, OpenMode.ForWrite, false) is Xrecord existingXr)
                            {
                                existingXr.Data = new ResultBuffer(new TypedValue((int)DxfCode.Int32, CurrentJournalSeq));
                                Autodesk.AutoCAD.DatabaseServices.Database.MarkObjectNonPersistent(existingId, true);
                                JournalXrecordId = existingId;
                                tr.Commit();
                                return JournalXrecordId;
                            }
                        }
                    }

                    var xrec = new Xrecord
                    {
                        Data = new ResultBuffer(new TypedValue((int)DxfCode.Int32, CurrentJournalSeq))
                    };
                    ObjectId createdId = nod.SetAt(JournalDictionaryKey, xrec);
                    tr.AddNewlyCreatedDBObject(xrec, true);
                    Autodesk.AutoCAD.DatabaseServices.Database.MarkObjectNonPersistent(createdId, true);
                    JournalXrecordId = createdId;
                    tr.Commit();
                }
            }
            finally
            {
                if (prevUndoRecording)
                {
                    try { db.DisableUndoRecording(false); } catch { }
                }
            }

            return JournalXrecordId;
        }

        /// <summary>
        /// 在当前原生 CAD 命令 Undo 组内登记一条非主图副作用节点，并将新序号写入非持久化 Xrecord（纳入本次原生 Undo 组）。
        /// </summary>
        public int CommitSideEffectStep(Autodesk.AutoCAD.DatabaseServices.Database db, INativeUndoSideEffectOperation op)
        {
            if (db == null || db.IsDisposed || op == null)
                return CurrentJournalSeq;

            ObjectId xrecId = EnsureJournalXrecord(db);
            if (xrecId.IsNull || !xrecId.IsValid || xrecId.IsErased)
                return CurrentJournalSeq;

            int parentSeq = CurrentJournalSeq;
            int nextSeq = ++_seqAllocator;

            using (PaletteRefreshManager.SuppressEventsScope())
            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                if (tr.GetObject(xrecId, OpenMode.ForWrite, false) is Xrecord xrec)
                {
                    xrec.Data = new ResultBuffer(new TypedValue((int)DxfCode.Int32, nextSeq));
                }
                tr.Commit();
            }

            _nodes[nextSeq] = new JournalNode
            {
                Seq = nextSeq,
                ParentSeq = parentSeq,
                Operation = op
            };
            CurrentJournalSeq = nextSeq;
            return nextSeq;
        }

        /// <summary>
        /// 无 CAD 数据库的纯逻辑单元测试入口：直接登记树节点（与 CommitSideEffectStep 使用完全相同的树结构）。
        /// </summary>
        internal int RecordPureMemoryJournalStepForTest(INativeUndoSideEffectOperation op)
        {
            if (op == null) return CurrentJournalSeq;
            int parentSeq = CurrentJournalSeq;
            int nextSeq = ++_seqAllocator;
            _nodes[nextSeq] = new JournalNode
            {
                Seq = nextSeq,
                ParentSeq = parentSeq,
                Operation = op
            };
            CurrentJournalSeq = nextSeq;
            return nextSeq;
        }

        /// <summary>
        /// 从非持久化 Xrecord 中读取当前序号值；读取失败时返回 null。
        /// </summary>
        public static int? TryReadSeqFromXrecord(DBObject obj)
        {
            if (!(obj is Xrecord xrec) || xrec.Data == null)
                return null;

            foreach (TypedValue tv in xrec.Data)
            {
                if (tv.TypeCode == (int)DxfCode.Int32 && tv.Value != null)
                {
                    return Convert.ToInt32(tv.Value);
                }
            }
            return null;
        }

        /// <summary>
        /// 将非主图副作用状态精准回放至 AutoCAD 原生 Undo/Redo 回滚后的目标序号 targetSeq。
        /// 通过树上最近公共祖先（LCA）路径，完整支持单步、多步（UNDO N / MREDO N）与任意分支撤回重做。
        /// </summary>
        public bool ReconcileToSeq(int targetSeq)
        {
            if (targetSeq == CurrentJournalSeq || targetSeq < 0)
                return false;

            if (targetSeq != 0 && !_nodes.ContainsKey(targetSeq))
                return false;

            // 构建 Current -> Root 与 Target -> Root 的祖先链
            var currentChain = BuildPathToRoot(CurrentJournalSeq);
            var targetChain = BuildPathToRoot(targetSeq);
            var targetSet = new HashSet<int>(targetChain);

            int lca = 0;
            foreach (int seq in currentChain)
            {
                if (targetSet.Contains(seq))
                {
                    lca = seq;
                    break;
                }
            }

            // 1. 从 Current 沿父指针上行至 LCA，依次执行 ReplaySideEffectUndo
            var undoSteps = new List<JournalNode>();
            int cursor = CurrentJournalSeq;
            while (cursor != lca && _nodes.TryGetValue(cursor, out JournalNode node))
            {
                undoSteps.Add(node);
                cursor = node.ParentSeq;
            }

            // 2. 从 LCA 下行至 Target，依次执行 ReplaySideEffectRedo
            var redoSteps = new List<JournalNode>();
            cursor = targetSeq;
            while (cursor != lca && _nodes.TryGetValue(cursor, out JournalNode node))
            {
                redoSteps.Add(node);
                cursor = node.ParentSeq;
            }
            redoSteps.Reverse();

            if (undoSteps.Count == 0 && redoSteps.Count == 0)
            {
                CurrentJournalSeq = targetSeq;
                return false;
            }

            IsReplayingSideEffect = true;
            try
            {
                foreach (JournalNode step in undoSteps)
                {
                    step.Operation?.ReplaySideEffectUndo();
                }

                foreach (JournalNode step in redoSteps)
                {
                    step.Operation?.ReplaySideEffectRedo();
                }

                CurrentJournalSeq = targetSeq;
            }
            finally
            {
                IsReplayingSideEffect = false;
            }

            RaiseStateChanged();
            return true;
        }

        private List<int> BuildPathToRoot(int startSeq)
        {
            var path = new List<int>();
            var visited = new HashSet<int>();
            int cursor = startSeq;
            while (visited.Add(cursor))
            {
                path.Add(cursor);
                if (cursor == 0 || !_nodes.TryGetValue(cursor, out JournalNode node))
                    break;
                cursor = node.ParentSeq;
            }
            return path;
        }

        public void RecordPluginStep(string description)
        {
            string label = string.IsNullOrWhiteSpace(description) ? "插件核查操作" : description.Trim();
            PushUndoLabel(label);
            _redoLabels.Clear();
            RaiseStateChanged();
        }

        public void RecordNativeCadStep(string cmdName)
        {
            string clean = string.IsNullOrWhiteSpace(cmdName) ? "图面编辑" : cmdName.Trim().TrimStart('_');
            PushUndoLabel($"CAD 编辑 ({clean})");
            _redoLabels.Clear();
            RaiseStateChanged();
        }

        public void RecordNativeUndoCompleted()
        {
            if (_undoLabels.Count > 0)
            {
                string popped = _undoLabels[_undoLabels.Count - 1];
                _undoLabels.RemoveAt(_undoLabels.Count - 1);
                _redoLabels.Add(popped);
            }
            else
            {
                _redoLabels.Add("CAD 操作");
            }
            RaiseStateChanged();
        }

        public void RecordNativeRedoCompleted()
        {
            if (_redoLabels.Count > 0)
            {
                string popped = _redoLabels[_redoLabels.Count - 1];
                _redoLabels.RemoveAt(_redoLabels.Count - 1);
                PushUndoLabel(popped);
            }
            RaiseStateChanged();
        }

        public void Clear()
        {
            _nodes.Clear();
            _undoLabels.Clear();
            _redoLabels.Clear();
            _seqAllocator = 0;
            CurrentJournalSeq = 0;
            RaiseStateChanged();
        }

        public void RaiseStateChanged()
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        private void PushUndoLabel(string label)
        {
            _undoLabels.Add(label);
            if (_undoLabels.Count > MaxTrackedLabels)
            {
                _undoLabels.RemoveAt(0);
            }
        }
    }

    /// <summary>
    /// AutoCAD 原生 Undo/Redo 单轨融合调度器（BUG-20）。
    ///
    /// 核心铁律：
    /// 1. 交互式 AutoCAD 活动文档中，所有插件操作均在原生命令 `_PIPE_UNDO_STEP` 中执行，
    ///    使每次插件点击严格对应 AutoCAD 原生 Undo 栈中的 1 个原子步骤；
    /// 2. 无论从 CAD 顶部按钮、CAD 绘图区 Ctrl+Z/Y、核查面板还是属性编辑面板触发撤销/重做，
    ///    全部统一驱动 AutoCAD 原生 `_.U` / `_.MREDO 1`，彻底消除双栈错位、吞队列与二次抵消；
    /// 3. 无头测试与离线 SideDatabase 场景自动平滑走本地 `HybridUndoRedoManager` 同步执行，确保自动化测试 100% 兼容。
    /// </summary>
    public static class CadNativeUndoBridge
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        public const string InternalStepCommandName = "_PIPE_UNDO_STEP";

        private sealed class PendingStepItem
        {
            public Autodesk.AutoCAD.DatabaseServices.Database TargetDb { get; set; }
            public IUserOperation Operation { get; set; }
            public Action OnAfterExecuted { get; set; }
        }

        private static readonly Queue<PendingStepItem> _pendingSteps = new Queue<PendingStepItem>();
        private static readonly object _queueLock = new object();

        /// <summary>
        /// 标识当前是否正在执行内部封装命令 `_PIPE_UNDO_STEP`（防止 CommandEnded 重复登记通用 CAD 标签）。
        /// </summary>
        public static bool IsExecutingPluginUndoStep { get; private set; }

        /// <summary>
        /// 仅限自动化测试（如 accoreconsole.exe 端到端原生 Undo 测试）显式启用桥接模式。
        /// </summary>
        internal static bool ForceEnableInHeadlessTest { get; set; }

        /// <summary>
        /// 判断目标数据库当前是否应走“AutoCAD 原生 Undo/Redo 单轨融合模式”。
        /// </summary>
        public static bool IsNativeUndoActive(Autodesk.AutoCAD.DatabaseServices.Database targetDb)
        {
            if (targetDb == null || targetDb.IsDisposed)
                return false;

            if (ConfigManager.IsHeadlessOrSuppressedUi && !ForceEnableInHeadlessTest)
                return false;

            try
            {
                Document activeDoc = AcadApp.DocumentManager?.MdiActiveDocument;
                return activeDoc != null &&
                       !activeDoc.IsDisposed &&
                       activeDoc.Database != null &&
                       !activeDoc.Database.IsDisposed &&
                       WorkbenchXrefManager.IsSameDatabase(activeDoc.Database, targetDb);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 统一执行可逆插件操作：
        /// - 交互式活动文档：纳入 AutoCAD 原生命令 `_PIPE_UNDO_STEP` 原子步（1 次点击 = 1 步原生 Undo）；
        /// - 无头/离线库：走本地 `HybridUndoRedoManager` 同步执行。
        /// </summary>
        public static bool ExecuteOperation(
            Autodesk.AutoCAD.DatabaseServices.Database targetDb,
            IUserOperation operation,
            Action onAfterExecuted = null,
            Action<string> onBusyBlocked = null)
        {
            if (operation == null)
                return false;

            var session = targetDb != null
                ? DocumentSessionManager.GetOrCreateSession(targetDb)
                : DocumentSessionManager.GetActiveSession();

            if (!IsNativeUndoActive(targetDb))
            {
                if (session != null)
                {
                    session.UndoRedoManager.ExecuteOperation(operation);
                }
                else
                {
                    operation.Execute();
                }

                onAfterExecuted?.Invoke();
                return true;
            }

            Document activeDoc = AcadApp.DocumentManager?.MdiActiveDocument;
            if (activeDoc == null || activeDoc.IsDisposed)
                return false;

            // 若当前已经处于命令上下文（如正在执行交互拾取命令或 _PIPE_UNDO_STEP 内部），直接作为当前原生 Undo 步同步执行
            if (!AcadApp.DocumentManager.IsApplicationContext)
            {
                ExecuteInsideCommandContext(activeDoc, operation, onAfterExecuted);
                return true;
            }

            // 处于无模式面板（ApplicationContext）：若 CAD 正在执行其它交互命令，安全提示避免打断用户画图
            if (!string.IsNullOrEmpty(activeDoc.CommandInProgress))
            {
                string busyCmd = activeDoc.CommandInProgress.Trim();
                onBusyBlocked?.Invoke($"当前 CAD 正在执行命令 [{busyCmd}]，请先完成或按 ESC 退出后再操作");
                return false;
            }

            lock (_queueLock)
            {
                _pendingSteps.Enqueue(new PendingStepItem
                {
                    TargetDb = activeDoc.Database,
                    Operation = operation,
                    OnAfterExecuted = onAfterExecuted
                });
            }

            FocusDrawingAreaQuietly();
            activeDoc.SendStringToExecute(InternalStepCommandName + "\n", true, false, false);
            return true;
        }

        /// <summary>
        /// 统一撤销入口：交互式活动文档直接驱动 AutoCAD 原生 `_.U`，无头/离线库走本地 `HybridUndoRedoManager.Undo()`。
        /// </summary>
        public static bool RequestUndo(
            Autodesk.AutoCAD.DatabaseServices.Database targetDb,
            Action<string> onBusyBlocked = null,
            Action<IUserOperation> onLocalUndone = null)
        {
            var session = targetDb != null
                ? DocumentSessionManager.TryGetSession(targetDb)
                : DocumentSessionManager.GetActiveSession();

            if (!IsNativeUndoActive(targetDb))
            {
                if (session == null || !session.UndoRedoManager.CanUndo)
                    return false;
                IUserOperation undone = session.UndoRedoManager.Undo();
                onLocalUndone?.Invoke(undone);
                return undone != null;
            }

            Document activeDoc = AcadApp.DocumentManager?.MdiActiveDocument;
            if (activeDoc == null || activeDoc.IsDisposed)
                return false;

            if (!string.IsNullOrEmpty(activeDoc.CommandInProgress))
            {
                string busyCmd = activeDoc.CommandInProgress.Trim();
                onBusyBlocked?.Invoke($"当前 CAD 正在执行命令 [{busyCmd}]，请先按 ESC 退出后再撤销");
                return false;
            }

            FocusDrawingAreaQuietly();
            activeDoc.SendStringToExecute("_.U\n", true, false, false);
            return true;
        }

        /// <summary>
        /// 统一重做入口：交互式活动文档直接驱动 AutoCAD 原生 `_.MREDO 1`，无头/离线库走本地 `HybridUndoRedoManager.Redo()`。
        /// </summary>
        public static bool RequestRedo(
            Autodesk.AutoCAD.DatabaseServices.Database targetDb,
            Action<string> onBusyBlocked = null,
            Action<IUserOperation> onLocalRedone = null)
        {
            var session = targetDb != null
                ? DocumentSessionManager.TryGetSession(targetDb)
                : DocumentSessionManager.GetActiveSession();

            if (!IsNativeUndoActive(targetDb))
            {
                if (session == null || !session.UndoRedoManager.CanRedo)
                    return false;
                IUserOperation redone = session.UndoRedoManager.Redo();
                onLocalRedone?.Invoke(redone);
                return redone != null;
            }

            Document activeDoc = AcadApp.DocumentManager?.MdiActiveDocument;
            if (activeDoc == null || activeDoc.IsDisposed)
                return false;

            if (!string.IsNullOrEmpty(activeDoc.CommandInProgress))
            {
                string busyCmd = activeDoc.CommandInProgress.Trim();
                onBusyBlocked?.Invoke($"当前 CAD 正在执行命令 [{busyCmd}]，请先按 ESC 退出后再重做");
                return false;
            }

            FocusDrawingAreaQuietly();
            activeDoc.SendStringToExecute("_.MREDO\n1\n", true, false, false);
            return true;
        }

        /// <summary>
        /// 由隐藏命令 `_PIPE_UNDO_STEP` 消费队首待执行操作并在原生 Undo 组内完成执行。
        /// </summary>
        internal static void DrainNextPendingStep()
        {
            PendingStepItem item = null;
            lock (_queueLock)
            {
                if (_pendingSteps.Count > 0)
                {
                    item = _pendingSteps.Dequeue();
                }
            }

            if (item?.Operation == null)
                return;

            Document activeDoc = AcadApp.DocumentManager?.MdiActiveDocument;
            if (activeDoc == null || activeDoc.IsDisposed || activeDoc.Database == null)
                return;

            if (item.TargetDb != null && !WorkbenchXrefManager.IsSameDatabase(activeDoc.Database, item.TargetDb))
                return;

            ExecuteInsideCommandContext(activeDoc, item.Operation, item.OnAfterExecuted);
        }

        /// <summary>
        /// 在当前 CAD 命令上下文内原子执行单个插件操作，并按需推进非持久化序号 Xrecord 以纳入原生 Undo/Redo 时间轴。
        /// </summary>
        internal static void ExecuteInsideCommandContext(
            Document activeDoc,
            IUserOperation operation,
            Action onAfterExecuted = null)
        {
            if (activeDoc == null || activeDoc.IsDisposed || activeDoc.Database == null || operation == null)
                return;

            var session = DocumentSessionManager.GetOrCreateSession(activeDoc.Database);
            bool prevFlag = IsExecutingPluginUndoStep;
            IsExecutingPluginUndoStep = true;
            try
            {
                // 确保非持久化序号 Xrecord 提前存在（若需要），避免在主操作事务内才创建
                INativeUndoSideEffectOperation sideEffectOp = operation as INativeUndoSideEffectOperation;
                if (sideEffectOp != null)
                {
                    session.NativeUndoTimeline.EnsureJournalXrecord(activeDoc.Database);
                }

                // 在事件抑制作用域内执行首次修改，避免刚执行完又被 Idle 监听器重复重算一遍
                long beforeBroadcastSeq = DocumentSessionManager.BroadcastSequence;
                using (PaletteRefreshManager.SuppressEventsScope())
                {
                    operation.Execute();
                }

                // 在同一个原生命令 Undo 组内推进非持久化序号 Xrecord（与主图修改绑定成不可分割的 1 步）
                if (sideEffectOp != null)
                {
                    session.NativeUndoTimeline.CommitSideEffectStep(activeDoc.Database, sideEffectOp);
                }

                session.NativeUndoTimeline.RecordPluginStep(operation.Description);
                onAfterExecuted?.Invoke();

                // 若该改图操作内部尚未自行广播会话变更，则补发一次统一通知以同步侧边属性面板（绝不重复发两次）
                if (operation.TouchesCadDatabase &&
                    DocumentSessionManager.BroadcastSequence == beforeBroadcastSeq)
                {
                    bool isStructural =
                        operation is ErasePlanEntitiesOperation ||
                        operation is MoveEntitiesToPlanLayerOperation ||
                        operation is BindPipeGroupOperation ||
                        operation is Core.AttributeEditor.UpsertPipeAttributeBlockOperation ||
                        operation is ExecuteMaintenanceCaseOperation;

                    List<string> affectedHandles = null;
                    if (!isStructural && !operation.TargetObjectId.IsNull && operation.TargetObjectId.IsValid)
                    {
                        string h = operation.TargetObjectId.Handle.ToString();
                        if (!string.IsNullOrWhiteSpace(h))
                            affectedHandles = new List<string> { h };
                    }

                    DocumentSessionManager.RaiseSessionDataChanged(
                        activeDoc.Database,
                        "Plugin:UndoStep",
                        affectedPipeHandles: affectedHandles,
                        isStructuralChange: isStructural);
                }
            }
            catch (System.Exception ex)
            {
                Logger.Error(ex, $"CadNativeUndoBridge 执行插件操作失败: {operation.Description}");
                throw;
            }
            finally
            {
                IsExecutingPluginUndoStep = prevFlag;
            }
        }

        private static void FocusDrawingAreaQuietly()
        {
            try
            {
                Autodesk.AutoCAD.Internal.Utils.SetFocusToDwgView();
            }
            catch
            {
                try { AcadApp.MainWindow?.Focus(); } catch { }
            }
        }
    }

    /// <summary>
    /// 供 <see cref="CadNativeUndoBridge"/> 内部调度的隐藏命令包装器：
    /// 标记 <see cref="CommandFlags.NoHistory"/> 确保用户按空格/回车绝不会误重复执行，
    /// 同时由 AutoCAD 宿主为每次调用自动创建严格独立的 1 步原生 Undo Group。
    /// </summary>
    public class CadNativeUndoStepCommands
    {
        [CommandMethod(CadNativeUndoBridge.InternalStepCommandName, CommandFlags.Modal | CommandFlags.NoHistory)]
        public void ExecutePendingPluginUndoStep()
        {
            CadNativeUndoBridge.DrainNextPendingStep();
        }
    }
}
