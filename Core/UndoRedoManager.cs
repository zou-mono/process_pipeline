using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using process_pipeline.Core.Config;
using process_pipeline.Core.Maintenance;
using process_pipeline.Core.PreCheck;
using process_pipeline.Geometry;
using process_pipeline.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace process_pipeline.Core
{
    /// <summary>
    /// 可逆人工核查操作统一接口（Commit 4.1）。
    /// 
    /// 架构设计说明：
    /// 1. 为什么需要抽象 IUserOperation：
    ///    在管线核查的人机交互（Human-in-the-loop）流程中，人工操作分为两类：
    ///    - 纯 UI 内存状态判读（如：将某条或多条存疑管线标记为“已忽略/待复核/已修复”、修改核查备注），
    ///      此类操作不改动 DWG 数据库，CAD 原生 UNDO 命令无法感知，必须由插件自身的 Undo/Redo 栈管理；
    ///    - 涉及 CAD 图元修改的复合修复操作（如：在面板中一键单条或批量翻转多段线流向），
    ///      既修改了 CAD 数据库 Entity，又变更了面板行的核查状态。
    /// 2. 通过统一的 Command 模式接口封装 Execute() 与 Undo()，使 HybridUndoRedoManager 能够以一致的方式
    ///    执行、回滚和重做任何单条或批量人工核查动作。
    /// </summary>
    public interface IUserOperation
    {
        /// <summary>
        /// 操作的人类可读描述（用于 UI 状态栏反馈及撤销/重做按钮提示，如“批量翻转 5 条管线流向”）。
        /// </summary>
        string Description { get; }

        /// <summary>
        /// 标识该操作是否修改了 CAD 图面数据库（True = 涉及 CAD 实体事务修改；False = 仅修改内存判读状态）。
        /// </summary>
        bool TouchesCadDatabase { get; }

        /// <summary>
        /// 关联的目标 CAD 图元 ObjectId（批量操作或无特定图元时可为首个图元或 ObjectId.Null）。
        /// </summary>
        ObjectId TargetObjectId { get; }

        /// <summary>
        /// 执行（或重做 Redo）该操作。
        /// </summary>
        void Execute();

        /// <summary>
        /// 撤销（Undo）该操作，恢复到执行前的状态快照。
        /// </summary>
        void Undo();
    }

    /// <summary>
    /// 混合撤销/重做管理器（Commit 4.1）。
    /// 
    /// 架构设计说明：
    /// 1. 每个文档会话（<see cref="DocumentCheckSession"/>）拥有自己独立的 <see cref="HybridUndoRedoManager"/> 实例，
    ///    确保在多张 DWG 图纸之间切换时，各自的 Undo/Redo 操作历史栈完全隔离、互不污染。
    /// 2. 提供 <see cref="StateChanged"/> 事件，当栈状态变化时通知 WPF 主窗口刷新“撤销/重做”按钮的可用性（CanExecute）与提示文本。
    /// </summary>
    public class HybridUndoRedoManager
    {
        private readonly Stack<IUserOperation> _undoStack = new Stack<IUserOperation>();
        private readonly Stack<IUserOperation> _redoStack = new Stack<IUserOperation>();

        /// <summary>
        /// 当 Undo/Redo 栈发生变化时触发（用于通知 UI 刷新按钮状态）。
        /// </summary>
        public event EventHandler StateChanged;

        /// <summary>
        /// 当前是否可以执行撤销。
        /// </summary>
        public bool CanUndo => _undoStack.Count > 0;

        /// <summary>
        /// 当前是否可以执行重做。
        /// </summary>
        public bool CanRedo => _redoStack.Count > 0;

        /// <summary>
        /// 当前可撤销的操作数量。
        /// </summary>
        public int UndoCount => _undoStack.Count;

        /// <summary>
        /// 当前可重做的操作数量。
        /// </summary>
        public int RedoCount => _redoStack.Count;

        /// <summary>
        /// 下一步即将撤销的操作描述（若无可撤销操作则返回空字符串）。
        /// </summary>
        public string NextUndoDescription => _undoStack.Count > 0 ? _undoStack.Peek().Description : string.Empty;

        /// <summary>
        /// 下一步即将重做的操作描述（若无可重做操作则返回空字符串）。
        /// </summary>
        public string NextRedoDescription => _redoStack.Count > 0 ? _redoStack.Peek().Description : string.Empty;

        /// <summary>
        /// 查看栈顶即将撤销的操作实例（不弹出栈）。
        /// </summary>
        public IUserOperation PeekUndo() => _undoStack.Count > 0 ? _undoStack.Peek() : null;

        /// <summary>
        /// 查看栈顶即将重做的操作实例（不弹出栈）。
        /// </summary>
        public IUserOperation PeekRedo() => _redoStack.Count > 0 ? _redoStack.Peek() : null;

        /// <summary>
        /// 执行一个新的人工可逆操作，并将其压入撤销栈，同时清空重做栈。
        /// </summary>
        public void ExecuteOperation(IUserOperation operation)
        {
            if (operation == null)
                throw new ArgumentNullException(nameof(operation));

            operation.Execute();
            _undoStack.Push(operation);
            _redoStack.Clear();
            OnStateChanged();
        }

        /// <summary>
        /// 将一个已经在外部完成首次执行的操作直接记录到撤销栈中，并清空重做栈。
        /// </summary>
        public void RecordExecutedOperation(IUserOperation operation)
        {
            if (operation == null)
                throw new ArgumentNullException(nameof(operation));

            _undoStack.Push(operation);
            _redoStack.Clear();
            OnStateChanged();
        }

        /// <summary>
        /// 撤销最近一次人工操作，并将其移入重做栈。
        /// </summary>
        /// <returns>被撤销的操作实例；若栈为空则返回 null。</returns>
        public IUserOperation Undo()
        {
            if (_undoStack.Count == 0)
                return null;

            IUserOperation op = _undoStack.Pop();
            op.Undo();
            _redoStack.Push(op);
            OnStateChanged();
            return op;
        }

        /// <summary>
        /// 重做最近一次被撤销的人工操作，并将其移回撤销栈。
        /// </summary>
        /// <returns>被重做的操作实例；若栈为空则返回 null。</returns>
        public IUserOperation Redo()
        {
            if (_redoStack.Count == 0)
                return null;

            IUserOperation op = _redoStack.Pop();
            op.Execute();
            _undoStack.Push(op);
            OnStateChanged();
            return op;
        }

        /// <summary>
        /// 清空当前撤销与重做栈（如重新执行全量核查或关闭文档时调用）。
        /// </summary>
        public void Clear()
        {
            if (_undoStack.Count == 0 && _redoStack.Count == 0)
                return;

            _undoStack.Clear();
            _redoStack.Clear();
            OnStateChanged();
        }

        private void OnStateChanged()
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// 人工核查状态与属性修改操作（支持单条与批量，Commit 4.2 & Commit 5.5）。
    /// </summary>
    public class ChangeIssueStatusOperation : IUserOperation, INativeUndoSideEffectOperation
    {
        private readonly List<(CheckIssueItem Before, CheckIssueItem After, Action<CheckIssueItem> ApplyAction)> _items;
        private readonly Action _onBatchCompleted;

        public string Description { get; }
        public bool TouchesCadDatabase => false;
        public ObjectId TargetObjectId => _items.Count > 0 && _items[0].After != null ? _items[0].After.TargetObjectId : ObjectId.Null;

        public ChangeIssueStatusOperation(
            CheckIssueItem beforeSnapshot,
            CheckIssueItem afterSnapshot,
            Action<CheckIssueItem> applyIssueAction,
            string description = null,
            Action onBatchCompleted = null)
            : this(new[] { (beforeSnapshot, afterSnapshot, applyIssueAction) }, description, onBatchCompleted)
        {
        }

        public ChangeIssueStatusOperation(
            IList<(CheckIssueItem Before, CheckIssueItem After, Action<CheckIssueItem> ApplyAction)> items,
            string description = null,
            Action onBatchCompleted = null)
        {
            if (items == null || items.Count == 0)
                throw new ArgumentException("修改项集合不能为空", nameof(items));

            _items = items
                .Where(x => x.Before != null && x.After != null && x.ApplyAction != null)
                .Select(x => (x.Before.CloneSnapshot(), x.After.CloneSnapshot(), x.ApplyAction))
                .ToList();
            _onBatchCompleted = onBatchCompleted;

            if (!string.IsNullOrWhiteSpace(description))
            {
                Description = description;
            }
            else if (_items.Count == 1)
            {
                var first = _items[0].After;
                string handleText = !string.IsNullOrWhiteSpace(first.TargetHandle) ? first.TargetHandle : first.IssueId;
                Description = $"修改 {handleText} 状态为“{first.GetStatusDisplayText()}”";
            }
            else
            {
                var first = _items[0].After;
                Description = $"批量修改 {_items.Count} 条管线状态为“{first.GetStatusDisplayText()}”";
            }
        }

        public void Execute()
        {
            foreach (var item in _items)
            {
                item.ApplyAction(item.After.CloneSnapshot());
            }
            _onBatchCompleted?.Invoke();
        }

        public void Undo()
        {
            foreach (var item in _items)
            {
                item.ApplyAction(item.Before.CloneSnapshot());
            }
            _onBatchCompleted?.Invoke();
        }

        public void ReplaySideEffectUndo() => Undo();

        public void ReplaySideEffectRedo() => Execute();
    }

    /// <summary>
    /// 翻转 CAD 管线（Curve/Polyline/Line）流向并联动更新 UI 核查状态的复合可逆操作（支持单条与批量，Commit 4.2 & Commit 5.5）。
    /// 
    /// 架构设计说明：
    /// 1. 结合了 CAD 数据库实体批量修改（在单次 DocumentLock 与单个 Transaction 内遍历执行 Curve.ReverseCurve）与 UI 核查状态回滚。
    /// 2. 由于 Curve.ReverseCurve() 具有自反性（连续翻转两次即恢复原方向），
    ///    Execute() 与 Undo() 均可在同一个事务中安全地批量反转所有选中管线的顶点顺序并一次性 Regen()，
    ///    按一次 Ctrl+Z 即可整批撤销所有反转的管线并恢复各自的原始核查状态。
    /// </summary>
    public class ReverseCurveOperation : IUserOperation
    {
        private readonly List<(ObjectId CurveId, CheckIssueItem BeforeSnapshot)> _items;
        private readonly Action<IReadOnlyList<(ObjectId CurveId, CheckIssueItem Snapshot)>, bool> _onBatchStateRestoredOrChanged;

        public string Description { get; }
        public bool TouchesCadDatabase => true;
        public ObjectId TargetObjectId => _items.Count > 0 ? _items[0].CurveId : ObjectId.Null;

        public ReverseCurveOperation(
            ObjectId curveId,
            CheckIssueItem beforeSnapshot,
            Action<ObjectId, CheckIssueItem, bool> onStateRestoredOrChanged)
            : this(
                new[] { (curveId, beforeSnapshot) },
                (batchList, isUndo) =>
                {
                    if (onStateRestoredOrChanged != null && batchList.Count > 0)
                    {
                        onStateRestoredOrChanged(batchList[0].CurveId, batchList[0].Snapshot, isUndo);
                    }
                })
        {
        }

        public ReverseCurveOperation(
            IList<(ObjectId CurveId, CheckIssueItem BeforeSnapshot)> items,
            Action<IReadOnlyList<(ObjectId CurveId, CheckIssueItem Snapshot)>, bool> onBatchStateRestoredOrChanged)
        {
            if (items == null || items.Count == 0)
                throw new ArgumentException("待翻转的管线集合不能为空", nameof(items));

            _items = items
                .Where(x => !x.CurveId.IsNull)
                .Select(x => (x.CurveId, x.BeforeSnapshot?.CloneSnapshot()))
                .ToList();
            _onBatchStateRestoredOrChanged = onBatchStateRestoredOrChanged;

            if (_items.Count == 1)
            {
                var first = _items[0];
                string handleText = !string.IsNullOrWhiteSpace(first.BeforeSnapshot?.TargetHandle)
                    ? first.BeforeSnapshot.TargetHandle
                    : (!first.CurveId.IsNull ? first.CurveId.Handle.ToString() : "未知管线");
                Description = $"翻转管线 {handleText} 流向";
            }
            else
            {
                Description = $"批量翻转 {_items.Count} 条管线流向";
            }
        }

        public void Execute()
        {
            var reversedIds = TryReverseCurvesInCad(_items.Select(x => x.CurveId).ToList());
            if (reversedIds.Count == 0)
                return;

            var reversedSet = new HashSet<ObjectId>(reversedIds);
            var afterList = new List<(ObjectId CurveId, CheckIssueItem Snapshot)>(_items.Count);
            foreach (var item in _items)
            {
                if (!reversedSet.Contains(item.CurveId))
                    continue;

                CheckIssueItem afterSnapshot = item.BeforeSnapshot?.CloneSnapshot();
                if (afterSnapshot != null)
                {
                    afterSnapshot.Status = IssueReviewStatus.Resolved;
                    afterSnapshot.Remark = "已翻转管线流向（已修复）";
                }
                afterList.Add((item.CurveId, afterSnapshot));
            }

            _onBatchStateRestoredOrChanged?.Invoke(afterList, false);
        }

        public void Undo()
        {
            var reversedIds = TryReverseCurvesInCad(_items.Select(x => x.CurveId).ToList());
            if (reversedIds.Count == 0)
                return;

            var reversedSet = new HashSet<ObjectId>(reversedIds);
            var beforeList = new List<(ObjectId CurveId, CheckIssueItem Snapshot)>(_items.Count);
            foreach (var item in _items)
            {
                if (!reversedSet.Contains(item.CurveId))
                    continue;

                beforeList.Add((item.CurveId, item.BeforeSnapshot?.CloneSnapshot()));
            }

            _onBatchStateRestoredOrChanged?.Invoke(beforeList, true);
        }

        /// <summary>
        /// 在单次文档锁与单个事务保护下，批量反转多条目标 Curve（Line / Polyline 等）的起点与终点方向并刷新显示。
        /// 
        /// 安全性说明：
        /// 严禁在 WPF 非模态面板（ApplicationExecutionContext）或跨 MDI 文档切换后的右键菜单回调中调用
        /// doc.Editor.Regen()（底层 P/Invoke ads_regen()），否则当视口焦点位于非模态面板或存在瞬态图形/夹点时
        /// 极易触发 System.AccessViolationException。此处改用 Entity.RecordGraphicsModified(true) 配合
        /// QueueForGraphicsFlush / FlushGraphics / UpdateScreen 实现安全、局部的图形缓存刷新。
        /// </summary>
        private static List<ObjectId> TryReverseCurvesInCad(IList<ObjectId> curveIds)
        {
            var reversed = new List<ObjectId>();
            if (curveIds == null || curveIds.Count == 0)
                return reversed;

            ObjectId firstValidId = curveIds.FirstOrDefault(id => !id.IsNull && id.IsValid && !id.IsErased);
            if (firstValidId.IsNull)
                return reversed;

            Document activeDoc = null;
            try
            {
                activeDoc = AcadApp.DocumentManager?.MdiActiveDocument;
            }
            catch
            {
                activeDoc = null;
            }

            Database targetDb = firstValidId.Database ?? activeDoc?.Database;
            if (targetDb == null)
                return reversed;

            bool isActiveDoc = activeDoc != null && !activeDoc.IsDisposed && WorkbenchXrefManager.IsSameDatabase(activeDoc.Database, targetDb);
            DocumentLock docLock = WorkbenchXrefManager.AcquireDocumentLockIfNeeded(targetDb);

            try
            {
                if (isActiveDoc)
                {
                    try
                    {
                        process_pipeline.Utils.GraphicManager.ClearAuxiliaryGraphics(activeDoc);
                        activeDoc.Editor?.SetImpliedSelection(Array.Empty<ObjectId>());
                    }
                    catch
                    {
                        // 忽略预选集与瞬态图形清理异常
                    }
                }

                using (process_pipeline.Utils.PaletteRefreshManager.SuppressEventsScope())
                using (ProgressContext progress = curveIds.Count >= 10
                    ? ProgressContext.StartScope($"正在批量翻转 {curveIds.Count} 条管线流向", allowCancel: false)
                    : null)
                using (Transaction tr = targetDb.TransactionManager.StartTransaction())
                {
                    try
                    {
                        progress?.SetTotal(curveIds.Count);
                        foreach (ObjectId curveId in curveIds)
                        {
                            progress?.Step();
                            if (curveId.IsNull || !curveId.IsValid || curveId.IsErased || curveId.Database != targetDb)
                                continue;

                            Curve cv = tr.GetObject(curveId, OpenMode.ForWrite, false) as Curve;
                            if (cv == null || cv.IsErased)
                                continue;

                            cv.ReverseCurve();
                            cv.RecordGraphicsModified(true);
                            reversed.Add(curveId);
                        }

                        if (reversed.Count > 0)
                        {
                            tr.Commit();
                        }
                        else
                        {
                            tr.Abort();
                        }
                    }
                    catch
                    {
                        tr.Abort();
                        reversed.Clear();
                    }
                }

                if (reversed.Count > 0 && isActiveDoc)
                {
                    try { targetDb.TransactionManager?.QueueForGraphicsFlush(); } catch { }
                    try { activeDoc.TransactionManager?.FlushGraphics(); } catch { }
                    try { activeDoc.Editor?.UpdateScreen(); } catch { }
                }
            }
            finally
            {
                docLock?.Dispose();
            }

            return reversed;
        }
    }

    /// <summary>
    /// 裁定“一管多箭头方向冲突”的复合可逆操作（采用同向箭头，或采用反向箭头并翻转管线）：
    /// 1. 在单个事务与 PaletteRefreshManager.SuppressEventsScope() 保护下写入专用 XData (PIPE_FLOW_ARROW = 指定箭头句柄)，
    ///    采用反向箭头时同步翻转管线几何方向（Curve.ReverseCurve()）；
    /// 2. 事务提交后局部同步 PipeDatasetContext 流向属性并通知会话变更（触发已打开的 PIPEATTR 面板实时更新 LX 与分组）；
    /// 3. Undo 时完整还原几何方向与原始 PIPE_FLOW_ARROW XData（含清除原无 XData 状态），并恢复冲突核查记录与属性表状态。
    /// </summary>
    public class ResolveFlowArrowConflictOperation : IUserOperation
    {
        private readonly ObjectId _pipeId;
        private readonly string _targetArrowHandle;
        private readonly double _targetArrowAngle;
        private readonly bool _reversePipe;
        private readonly CheckIssueItem _beforeSnapshot;
        private readonly Action<ObjectId, CheckIssueItem, bool> _onStateRestoredOrChanged;

        private string _previousPinnedArrowHandle;
        private bool _hasCapturedPreviousState;
        private bool _executedGeometryReverse;

        public string Description { get; }
        public bool TouchesCadDatabase => true;
        public ObjectId TargetObjectId => _pipeId;

        public ResolveFlowArrowConflictOperation(
            ObjectId pipeId,
            string targetArrowHandle,
            double targetArrowAngle,
            bool reversePipe,
            CheckIssueItem beforeSnapshot,
            Action<ObjectId, CheckIssueItem, bool> onStateRestoredOrChanged)
        {
            if (pipeId.IsNull)
                throw new ArgumentException("目标管线 ObjectId 不能为空", nameof(pipeId));
            if (string.IsNullOrWhiteSpace(targetArrowHandle))
                throw new ArgumentException("指定流向箭头句柄不能为空", nameof(targetArrowHandle));

            _pipeId = pipeId;
            _targetArrowHandle = targetArrowHandle.Trim();
            _targetArrowAngle = targetArrowAngle;
            _reversePipe = reversePipe;
            _beforeSnapshot = beforeSnapshot?.CloneSnapshot();
            _onStateRestoredOrChanged = onStateRestoredOrChanged;

            string pipeHandle = !string.IsNullOrWhiteSpace(_beforeSnapshot?.TargetHandle)
                ? _beforeSnapshot.TargetHandle
                : pipeId.Handle.ToString();
            string lxCode = Geometry.GeometryHelper.ClassifyFlowDirectionCode(_targetArrowAngle);
            string lxLabel = AttributeEditor.PipeAttributeSchemaReader.FormatForUiDisplay("LX", lxCode);
            Description = _reversePipe
                ? $"管线 {pipeHandle} 采用反向箭头 [{_targetArrowHandle}]（{lxLabel}）并翻转流向"
                : $"管线 {pipeHandle} 确认采用同向箭头 [{_targetArrowHandle}]（{lxLabel}）";
        }

        public void Execute()
        {
            if (!ApplyToCad(isUndo: false, out Database targetDb))
                return;

            SyncSinglePipeFlowContext(targetDb, _pipeId, "ResolveFlowArrowConflict");

            CheckIssueItem afterSnapshot = _beforeSnapshot?.CloneSnapshot();
            if (afterSnapshot != null)
            {
                string lxCode = Geometry.GeometryHelper.ClassifyFlowDirectionCode(_targetArrowAngle);
                string lxLabel = AttributeEditor.PipeAttributeSchemaReader.FormatForUiDisplay("LX", lxCode);
                afterSnapshot.Status = IssueReviewStatus.Resolved;
                afterSnapshot.Remark = _reversePipe
                    ? $"已采用反向箭头 [{_targetArrowHandle}]（{lxLabel}）并翻转管线（已修复）"
                    : $"已确认采用同向箭头 [{_targetArrowHandle}]（{lxLabel}）（已修复）";
            }

            _onStateRestoredOrChanged?.Invoke(_pipeId, afterSnapshot, false);
        }

        public void Undo()
        {
            if (!ApplyToCad(isUndo: true, out Database targetDb))
                return;

            SyncSinglePipeFlowContext(targetDb, _pipeId, "UndoResolveFlowArrowConflict");
            _onStateRestoredOrChanged?.Invoke(_pipeId, _beforeSnapshot?.CloneSnapshot(), true);
        }

        private bool ApplyToCad(bool isUndo, out Database targetDb)
        {
            targetDb = null;
            if (_pipeId.IsNull || !_pipeId.IsValid || _pipeId.IsErased)
                return false;

            Document activeDoc = null;
            try { activeDoc = AcadApp.DocumentManager?.MdiActiveDocument; } catch { activeDoc = null; }

            targetDb = _pipeId.Database ?? activeDoc?.Database;
            if (targetDb == null)
                return false;

            bool isActiveDoc = activeDoc != null && !activeDoc.IsDisposed && WorkbenchXrefManager.IsSameDatabase(activeDoc.Database, targetDb);
            DocumentLock docLock = WorkbenchXrefManager.AcquireDocumentLockIfNeeded(targetDb);
            bool committed = false;

            try
            {
                if (isActiveDoc)
                {
                    try
                    {
                        process_pipeline.Utils.GraphicManager.ClearAuxiliaryGraphics(activeDoc);
                        activeDoc.Editor?.SetImpliedSelection(Array.Empty<ObjectId>());
                    }
                    catch { }
                }

                using (process_pipeline.Utils.PaletteRefreshManager.SuppressEventsScope())
                using (Transaction tr = targetDb.TransactionManager.StartTransaction())
                {
                    try
                    {
                        Curve cv = tr.GetObject(_pipeId, OpenMode.ForWrite, false) as Curve;
                        if (cv == null || cv.IsErased)
                        {
                            tr.Abort();
                            return false;
                        }

                        Commands.FlowArrowService.EnsureFlowArrowRegAppRegistered(targetDb, tr);

                        if (!isUndo)
                        {
                            if (!_hasCapturedPreviousState)
                            {
                                _previousPinnedArrowHandle = Commands.FlowArrowService.ReadLinkedArrowHandleFromXData(cv);
                                _hasCapturedPreviousState = true;
                            }

                            if (_reversePipe)
                            {
                                cv.ReverseCurve();
                                _executedGeometryReverse = true;
                            }
                            else
                            {
                                _executedGeometryReverse = false;
                            }

                            Commands.FlowArrowService.WriteLinkedArrowHandleToXData(cv, _targetArrowHandle);
                        }
                        else
                        {
                            if (_reversePipe && _executedGeometryReverse)
                            {
                                cv.ReverseCurve();
                                _executedGeometryReverse = false;
                            }

                            if (!string.IsNullOrWhiteSpace(_previousPinnedArrowHandle))
                            {
                                Commands.FlowArrowService.WriteLinkedArrowHandleToXData(cv, _previousPinnedArrowHandle);
                            }
                            else
                            {
                                Commands.FlowArrowService.ClearLinkedArrowHandleFromXData(cv);
                            }
                        }

                        cv.RecordGraphicsModified(true);
                        tr.Commit();
                        committed = true;
                    }
                    catch
                    {
                        tr.Abort();
                        committed = false;
                    }
                }

                if (committed && isActiveDoc)
                {
                    try { targetDb.TransactionManager?.QueueForGraphicsFlush(); } catch { }
                    try { activeDoc.TransactionManager?.FlushGraphics(); } catch { }
                    try { activeDoc.Editor?.UpdateScreen(); } catch { }
                }
            }
            finally
            {
                docLock?.Dispose();
            }

            return committed;
        }

        internal static void SyncSinglePipeFlowContext(Database db, ObjectId pipeId, string reason)
        {
            if (db == null || pipeId.IsNull)
                return;

            SyncPipesFlowContext(db, new List<ObjectId> { pipeId }, reason);
        }

        internal static void SyncPipesFlowContext(Database db, List<ObjectId> pipeIds, string reason)
        {
            if (db == null || pipeIds == null || pipeIds.Count == 0)
                return;

            try
            {
                var flowSvc = new Commands.FlowArrowService(db, null, false)
                {
                    MaxBufferDistance = CadConfig.MaxBufferDistance,
                    ArrowLayerName = CadConfig.ArrowLayers,
                    AngleTolerance = CadConfig.AngleTolerance,
                    PipeLayerName = CadConfig.PipeLayers,
                    SuppressBlockingDialog = true
                };
                flowSvc.CheckIncremental(pipeIds);
                DocumentSessionManager.RaiseSessionDataChanged(db, reason);
            }
            catch
            {
                // 静默忽略非关键上下文刷新异常，不阻断主操作回写
            }
        }
    }

    /// <summary>
    /// 图面拾取流向箭头并持久化关联至一条或多条管线的可逆操作（CHKFLOW 3.4）：
    /// 1. 向管线写入 PIPE_FLOW_ARROW XData 指向所选流向箭头句柄；
    /// 2. 当管线与所选箭头反向且允许自动翻转时，在同一事务内同步翻转管线走向，使流向立即一致；
    /// 3. 联动刷新 CHKFLOW 核查会话与 PIPEATTR（LX 字段），完整融入 AutoCAD 原生 Ctrl+Z / Ctrl+Y。
    /// </summary>
    public class LinkPipeFlowArrowOperation : IUserOperation
    {
        private sealed class PipeArrowLinkRecord
        {
            public ObjectId PipeId { get; set; }
            public string PipeHandle { get; set; } = string.Empty;
            public string PreviousPinnedArrowHandle { get; set; } = string.Empty;
            public bool HasCaptured { get; set; }
            public bool ReversedByOp { get; set; }
            public bool Linked { get; set; }
        }

        private readonly List<PipeArrowLinkRecord> _records;
        private readonly ObjectId _targetArrowId;
        private readonly string _targetArrowHandle;
        private readonly Autodesk.AutoCAD.Geometry.Point3d _targetArrowPosition;
        private readonly double _targetArrowAngle;
        private readonly bool _autoReverseIfOpposite;
        private readonly Database _targetDatabase;
        private readonly Action<IReadOnlyList<ObjectId>, bool> _onAfterExecuteOrUndo;

        public string Description { get; }
        public bool TouchesCadDatabase => true;
        public ObjectId TargetObjectId => _records.Count > 0 ? _records[0].PipeId : ObjectId.Null;
        public string LinkedArrowHandle => _targetArrowHandle;
        public int LastLinkedCount => _records.Count(r => r.Linked);
        public int LastReversedCount => _records.Count(r => r.ReversedByOp);

        public LinkPipeFlowArrowOperation(
            IEnumerable<ObjectId> pipeIds,
            ObjectId targetArrowId,
            Autodesk.AutoCAD.Geometry.Point3d targetArrowPosition,
            double targetArrowAngle,
            bool autoReverseIfOpposite = true,
            Action<IReadOnlyList<ObjectId>, bool> onAfterExecuteOrUndo = null,
            Database targetDatabase = null)
        {
            if (pipeIds == null)
                throw new ArgumentNullException(nameof(pipeIds));
            if (targetArrowId.IsNull)
                throw new ArgumentException("目标流向箭头 ObjectId 不能为空", nameof(targetArrowId));

            _targetArrowId = targetArrowId;
            _targetArrowHandle = targetArrowId.IsValid ? targetArrowId.Handle.ToString() : string.Empty;
            _targetArrowPosition = targetArrowPosition;
            _targetArrowAngle = targetArrowAngle;
            _autoReverseIfOpposite = autoReverseIfOpposite;
            _onAfterExecuteOrUndo = onAfterExecuteOrUndo;
            _targetDatabase = targetDatabase;

            var seen = new HashSet<ObjectId>();
            _records = new List<PipeArrowLinkRecord>();
            foreach (ObjectId pid in pipeIds)
            {
                if (!pid.IsNull && pid != targetArrowId && seen.Add(pid))
                {
                    _records.Add(new PipeArrowLinkRecord
                    {
                        PipeId = pid,
                        PipeHandle = pid.IsValid ? pid.Handle.ToString() : string.Empty
                    });
                }
            }

            if (_records.Count == 0)
                throw new ArgumentException("待关联流向箭头的管线集合不能为空", nameof(pipeIds));

            string lxCode = Geometry.GeometryHelper.ClassifyFlowDirectionCode(_targetArrowAngle);
            string lxLabel = AttributeEditor.PipeAttributeSchemaReader.FormatForUiDisplay("LX", lxCode);
            Description = _records.Count == 1
                ? $"关联管线 [{_records[0].PipeHandle}] 至流向箭头 [{_targetArrowHandle}]（{lxLabel}）"
                : $"批量关联 {_records.Count} 条管线至流向箭头 [{_targetArrowHandle}]（{lxLabel}）";
        }

        public void Execute()
        {
            Apply(isUndo: false);
        }

        public void Undo()
        {
            Apply(isUndo: true);
        }

        private void Apply(bool isUndo)
        {
            Database db = ResolveTargetDatabase();
            if (db == null)
                return;

            Document activeDoc = null;
            try { activeDoc = AcadApp.DocumentManager?.MdiActiveDocument; } catch { activeDoc = null; }
            bool isActiveDoc = activeDoc != null && !activeDoc.IsDisposed && WorkbenchXrefManager.IsSameDatabase(activeDoc.Database, db);

            DocumentLock docLock = WorkbenchXrefManager.AcquireDocumentLockIfNeeded(db);
            Database prevWorkingDb = HostApplicationServices.WorkingDatabase;
            var touchedPipeIds = new List<ObjectId>(_records.Count);

            try
            {
                if (prevWorkingDb != db)
                {
                    HostApplicationServices.WorkingDatabase = db;
                }

                if (isActiveDoc)
                {
                    try
                    {
                        process_pipeline.Utils.GraphicManager.ClearAuxiliaryGraphics(activeDoc);
                        activeDoc.Editor?.SetImpliedSelection(Array.Empty<ObjectId>());
                    }
                    catch { }
                }

                using (process_pipeline.Utils.PaletteRefreshManager.SuppressEventsScope())
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    Commands.FlowArrowService.EnsureFlowArrowRegAppRegistered(db, tr);

                    foreach (PipeArrowLinkRecord rec in _records)
                    {
                        if (!rec.PipeId.IsValid || rec.PipeId.IsErased)
                            continue;

                        Curve cv = tr.GetObject(rec.PipeId, OpenMode.ForWrite, false) as Curve;
                        if (cv == null || cv.IsErased)
                            continue;

                        if (!isUndo)
                        {
                            rec.Linked = false;
                            rec.ReversedByOp = false;
                            if (!rec.HasCaptured)
                            {
                                rec.PipeHandle = cv.Handle.ToString();
                                rec.PreviousPinnedArrowHandle = Commands.FlowArrowService.ReadLinkedArrowHandleFromXData(cv);
                                rec.HasCaptured = true;
                            }

                            if (_autoReverseIfOpposite &&
                                Commands.FlowArrowService.IsPipeOppositeToPinnedArrow(cv, _targetArrowPosition, _targetArrowAngle, out _, out _, out _))
                            {
                                cv.ReverseCurve();
                                rec.ReversedByOp = true;
                            }

                            Commands.FlowArrowService.WriteLinkedArrowHandleToXData(cv, _targetArrowHandle);
                            cv.RecordGraphicsModified(true);
                            rec.Linked = true;
                            touchedPipeIds.Add(rec.PipeId);
                        }
                        else
                        {
                            if (rec.ReversedByOp)
                            {
                                cv.ReverseCurve();
                                rec.ReversedByOp = false;
                            }

                            if (!string.IsNullOrWhiteSpace(rec.PreviousPinnedArrowHandle))
                            {
                                Commands.FlowArrowService.WriteLinkedArrowHandleToXData(cv, rec.PreviousPinnedArrowHandle);
                            }
                            else
                            {
                                Commands.FlowArrowService.ClearLinkedArrowHandleFromXData(cv);
                            }

                            cv.RecordGraphicsModified(true);
                            touchedPipeIds.Add(rec.PipeId);
                        }
                    }

                    tr.Commit();
                }

                if (isActiveDoc && touchedPipeIds.Count > 0)
                {
                    try
                    {
                        db.TransactionManager?.QueueForGraphicsFlush();
                        activeDoc.TransactionManager?.FlushGraphics();
                        activeDoc.Editor?.UpdateScreen();
                    }
                    catch { }
                }

                if (touchedPipeIds.Count > 0)
                {
                    ResolveFlowArrowConflictOperation.SyncPipesFlowContext(
                        db,
                        touchedPipeIds,
                        isUndo ? "CHKFLOW:UndoLinkArrow" : "CHKFLOW:LinkArrow");
                    _onAfterExecuteOrUndo?.Invoke(touchedPipeIds, isUndo);
                }
            }
            finally
            {
                if (prevWorkingDb != null)
                {
                    try { HostApplicationServices.WorkingDatabase = prevWorkingDb; } catch { }
                }
                docLock?.Dispose();
            }
        }

        private Database ResolveTargetDatabase()
        {
            if (_targetDatabase != null)
                return _targetDatabase;
            foreach (var rec in _records)
            {
                if (!rec.PipeId.IsNull && rec.PipeId.Database != null)
                    return rec.PipeId.Database;
            }
            try { return AcadApp.DocumentManager?.MdiActiveDocument?.Database; } catch { return null; }
        }
    }

    /// <summary>
    /// 解除管线流向箭头持久化关联（清除 PIPE_FLOW_ARROW XData）可逆操作（支持单条与批量，BUG-16）：
    /// 1. 清除管线上的 PIPE_FLOW_ARROW 扩展数据并局部重跑 CHKFLOW 恢复待核查冲突项与 PipeDatasetContext；
    /// 2. 广播会话变更事件实时同步属性编辑面板（PIPEATTR）与核查面板；
    /// 3. Undo 时完整恢复原 PIPE_FLOW_ARROW 句柄并同步刷新。
    /// </summary>
    public class UnlinkPipeFlowArrowOperation : IUserOperation
    {
        private sealed class FlowUnlinkRecord
        {
            public ObjectId PipeId { get; set; }
            public string PipeHandle { get; set; } = string.Empty;
            public string PreviousPinnedArrowHandle { get; set; } = string.Empty;
            public bool HasCaptured { get; set; }
            public bool Unlinked { get; set; }
        }

        private readonly List<FlowUnlinkRecord> _records;
        private readonly Database _targetDatabase;
        private readonly Action<IReadOnlyList<ObjectId>, bool> _onAfterExecuteOrUndo;

        public string Description { get; }
        public bool TouchesCadDatabase => true;
        public ObjectId TargetObjectId => _records.Count > 0 ? _records[0].PipeId : ObjectId.Null;
        public int LastUnlinkedCount => _records.Count(r => r.Unlinked);

        public UnlinkPipeFlowArrowOperation(
            IEnumerable<ObjectId> pipeIds,
            Action<IReadOnlyList<ObjectId>, bool> onAfterExecuteOrUndo = null,
            Database targetDatabase = null)
        {
            if (pipeIds == null)
                throw new ArgumentNullException(nameof(pipeIds));

            _onAfterExecuteOrUndo = onAfterExecuteOrUndo;
            _targetDatabase = targetDatabase;

            var seen = new HashSet<ObjectId>();
            _records = new List<FlowUnlinkRecord>();
            foreach (ObjectId id in pipeIds)
            {
                if (!id.IsNull && seen.Add(id))
                {
                    _records.Add(new FlowUnlinkRecord
                    {
                        PipeId = id,
                        PipeHandle = id.IsValid ? id.Handle.ToString() : string.Empty
                    });
                }
            }

            if (_records.Count == 0)
                throw new ArgumentException("待解除流向箭头关联的管线集合不能为空", nameof(pipeIds));

            Description = _records.Count == 1
                ? $"解除管线 [{_records[0].PipeHandle}] 的关联流向箭头"
                : $"批量解除 {_records.Count} 条管线的关联流向箭头";
        }

        public void Execute()
        {
            Apply(isUndo: false);
        }

        public void Undo()
        {
            Apply(isUndo: true);
        }

        private void Apply(bool isUndo)
        {
            Database db = ResolveTargetDatabase();
            if (db == null)
                return;

            Document activeDoc = null;
            try { activeDoc = AcadApp.DocumentManager?.MdiActiveDocument; } catch { activeDoc = null; }
            bool isActiveDoc = activeDoc != null && !activeDoc.IsDisposed && WorkbenchXrefManager.IsSameDatabase(activeDoc.Database, db);

            DocumentLock docLock = WorkbenchXrefManager.AcquireDocumentLockIfNeeded(db);
            Database prevWorkingDb = HostApplicationServices.WorkingDatabase;
            var touchedPipeIds = new List<ObjectId>(_records.Count);

            try
            {
                HostApplicationServices.WorkingDatabase = db;

                if (isActiveDoc)
                {
                    try { process_pipeline.Utils.GraphicManager.ClearAuxiliaryGraphics(activeDoc); } catch { }
                }

                using (process_pipeline.Utils.PaletteRefreshManager.SuppressEventsScope())
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    Commands.FlowArrowService.EnsureFlowArrowRegAppRegistered(db, tr);

                    foreach (FlowUnlinkRecord rec in _records)
                    {
                        if (!rec.PipeId.IsValid || rec.PipeId.IsErased)
                            continue;

                        Entity ent = tr.GetObject(rec.PipeId, OpenMode.ForWrite, false) as Entity;
                        if (ent == null || ent.IsErased)
                            continue;

                        if (!isUndo)
                        {
                            rec.Unlinked = false;
                            if (!rec.HasCaptured)
                            {
                                rec.PipeHandle = ent.Handle.ToString();
                                rec.PreviousPinnedArrowHandle = Commands.FlowArrowService.ReadLinkedArrowHandleFromXData(ent);
                                rec.HasCaptured = true;
                            }

                            if (!string.IsNullOrWhiteSpace(rec.PreviousPinnedArrowHandle))
                            {
                                Commands.FlowArrowService.ClearLinkedArrowHandleFromXData(ent);
                                rec.Unlinked = true;
                                touchedPipeIds.Add(rec.PipeId);
                            }
                        }
                        else
                        {
                            if (!string.IsNullOrWhiteSpace(rec.PreviousPinnedArrowHandle))
                            {
                                Commands.FlowArrowService.WriteLinkedArrowHandleToXData(ent, rec.PreviousPinnedArrowHandle);
                                touchedPipeIds.Add(rec.PipeId);
                            }
                        }
                    }

                    tr.Commit();
                }

                if (touchedPipeIds.Count > 0)
                {
                    ResolveFlowArrowConflictOperation.SyncPipesFlowContext(
                        db,
                        touchedPipeIds,
                        isUndo ? "CHKFLOW:UndoUnlinkArrow" : "CHKFLOW:UnlinkArrow");
                    _onAfterExecuteOrUndo?.Invoke(touchedPipeIds, isUndo);
                }
            }
            finally
            {
                if (prevWorkingDb != null)
                {
                    try { HostApplicationServices.WorkingDatabase = prevWorkingDb; } catch { }
                }
                docLock?.Dispose();
            }
        }

        private Database ResolveTargetDatabase()
        {
            if (_targetDatabase != null)
                return _targetDatabase;
            foreach (var rec in _records)
            {
                if (!rec.PipeId.IsNull && rec.PipeId.Database != null)
                    return rec.PipeId.Database;
            }
            try { return AcadApp.DocumentManager?.MdiActiveDocument?.Database; } catch { return null; }
        }
    }

    /// <summary>
    /// 管线与属性块 CAD Group + XData (PIPE_CHECK_LINK) 可逆绑定操作（支持单条与批量，Stage 3 Commit 3.2）。
    /// 
    /// 架构设计说明：
    /// 1. 双重图属持久化：
    ///    在创建或修复 CAD GroupDictionary 中 1:1 Group 的同时，向管线（Polyline/Line）与属性块（BlockReference）
    ///    双向写入 XData（注册应用名 PIPE_CHECK_LINK，记录配对实体的十六进制 Handle）。
    ///    即使后续跨图复制粘贴（Ctrl+C/V）或写块（WBLOCK）导致原生 GroupDictionary 丢失，
    ///    GeometryHelper 与 PipeSpatialMatcher 依然可通过 XData 100% 恢复配对关系。
    /// 2. 完整可逆快照（Undo / Redo）：
    ///    首次执行时自动记录目标管线与属性块的原始 XData 值以及受影响的既有 Group 成员快照；
    ///    调用 Undo() 时自动擦除新建 Group、还原被修改的既有 Group 成员、清除或恢复原始 XData，并回滚 UI 核查行状态。
    /// </summary>
    public class BindPipeGroupOperation : IUserOperation
    {
        private sealed class BindPairExecutionRecord
        {
            public ObjectId PipeId { get; set; }
            public ObjectId AttachmentId { get; set; }
            public string PipeHandle { get; set; }
            public string AttachmentHandle { get; set; }
            public CheckIssueItem BeforeSnapshot { get; set; }
            public bool HasCapturedInitialXData { get; set; }
            public string PreviousPipeXDataHandle { get; set; } = string.Empty;
            public string PreviousAttachmentXDataHandle { get; set; } = string.Empty;
            public ObjectId CreatedGroupId { get; set; } = ObjectId.Null;
            public string CreatedGroupName { get; set; } = string.Empty;
            public bool LastExecuteSucceeded { get; set; }
        }

        private sealed class ModifiedGroupSnapshot
        {
            public ObjectId GroupId { get; set; }
            public string GroupName { get; set; }
            public ObjectId[] OriginalMemberIds { get; set; }
        }

        private readonly List<BindPairExecutionRecord> _records;
        private readonly List<ModifiedGroupSnapshot> _modifiedGroups = new List<ModifiedGroupSnapshot>();
        private readonly Action<IReadOnlyList<(ObjectId PipeId, CheckIssueItem Snapshot)>, bool> _onBatchStateRestoredOrChanged;
        private readonly Database _targetDatabase;

        public string Description { get; }
        public bool TouchesCadDatabase => true;
        public ObjectId TargetObjectId => _records.Count > 0 ? _records[0].PipeId : ObjectId.Null;

        /// <summary>
        /// 最近一次 Execute 成功绑定的管线数量。
        /// </summary>
        public int LastBoundCount => _records.Count(r => r.LastExecuteSucceeded);

        public BindPipeGroupOperation(
            ObjectId pipeId,
            ObjectId attachmentId,
            CheckIssueItem beforeSnapshot = null,
            Action<ObjectId, CheckIssueItem, bool> onStateRestoredOrChanged = null,
            Database targetDatabase = null)
            : this(
                new[] { (pipeId, attachmentId, beforeSnapshot) },
                (batchList, isUndo) =>
                {
                    if (onStateRestoredOrChanged != null && batchList.Count > 0)
                    {
                        onStateRestoredOrChanged(batchList[0].PipeId, batchList[0].Snapshot, isUndo);
                    }
                },
                targetDatabase)
        {
        }

        public BindPipeGroupOperation(
            IList<(ObjectId PipeId, ObjectId AttachmentId, CheckIssueItem BeforeSnapshot)> items,
            Action<IReadOnlyList<(ObjectId PipeId, CheckIssueItem Snapshot)>, bool> onBatchStateRestoredOrChanged = null,
            Database targetDatabase = null)
        {
            if (items == null || items.Count == 0)
                throw new ArgumentException("待绑定的管线-属性块配对集合不能为空", nameof(items));

            var seenEntities = new HashSet<ObjectId>();
            _records = new List<BindPairExecutionRecord>(items.Count);
            foreach (var x in items)
            {
                if (x.PipeId.IsNull || x.AttachmentId.IsNull || x.PipeId == x.AttachmentId)
                    continue;

                // 确保单次批量操作中每个管线与属性块最多只参与 1 组 1:1 Group 绑定，杜绝同一实体被重复打开或追加到多个 Group
                if (!seenEntities.Add(x.PipeId) || !seenEntities.Add(x.AttachmentId))
                    continue;

                _records.Add(new BindPairExecutionRecord
                {
                    PipeId = x.PipeId,
                    AttachmentId = x.AttachmentId,
                    PipeHandle = x.PipeId.IsValid ? x.PipeId.Handle.ToString() : string.Empty,
                    AttachmentHandle = x.AttachmentId.IsValid ? x.AttachmentId.Handle.ToString() : string.Empty,
                    BeforeSnapshot = x.BeforeSnapshot?.CloneSnapshot()
                });
            }

            if (_records.Count == 0)
                throw new ArgumentException("待绑定的管线-属性块配对集合中没有有效 ObjectId", nameof(items));

            _onBatchStateRestoredOrChanged = onBatchStateRestoredOrChanged;
            _targetDatabase = targetDatabase;

            if (_records.Count == 1)
            {
                var first = _records[0];
                Description = $"绑定管线 [{first.PipeHandle}] 与属性块 [{first.AttachmentHandle}] 的 Group 及 XData";
            }
            else
            {
                Description = $"批量绑定 {_records.Count} 组管线与属性块 Group 及 XData";
            }
        }

        public void Execute()
        {
            Database db = ResolveTargetDatabase();
            if (db == null)
                return;

            Document activeDoc = null;
            try
            {
                activeDoc = AcadApp.DocumentManager?.MdiActiveDocument;
            }
            catch
            {
                activeDoc = null;
            }

            bool isActiveDoc = activeDoc != null && !activeDoc.IsDisposed && WorkbenchXrefManager.IsSameDatabase(activeDoc.Database, db);
            DocumentLock docLock = WorkbenchXrefManager.AcquireDocumentLockIfNeeded(db);

            try
            {
                if (isActiveDoc)
                {
                    try
                    {
                        activeDoc.Editor?.SetImpliedSelection(Array.Empty<ObjectId>());
                    }
                    catch
                    {
                        // 忽略无头或命令上下文中清空 Pickfirst 选择集异常
                    }
                }

                _modifiedGroups.Clear();
                foreach (var rec in _records)
                {
                    rec.LastExecuteSucceeded = false;
                    rec.CreatedGroupId = ObjectId.Null;
                    rec.CreatedGroupName = string.Empty;
                }

                using (process_pipeline.Utils.PaletteRefreshManager.SuppressEventsScope())
                using (ProgressContext progress = _records.Count >= 10
                    ? ProgressContext.StartScope($"正在批量绑定 {_records.Count} 组图属 Group 与 XData", allowCancel: false)
                    : null)
                {
                    progress?.SetTotal(_records.Count * 2);
                    var validRecords = new List<BindPairExecutionRecord>(_records.Count);

                    // 阶段 1（XData 事务）：独立打开管线与属性块图元写入双向 PIPE_CHECK_LINK XData 并立即提交关闭，
                    // 杜绝在 AppTransaction 持有 Entity(ForWrite) 期间调用 AcDbGroup::append / remove（内部直接调用 acdbOpenObject）引发的对象状态冲突与内存越界。
                    using (Transaction trXData = db.TransactionManager.StartTransaction())
                    {
                        try
                        {
                            PipeSpatialMatcher.EnsureRegAppRegistered(db, trXData);

                            foreach (BindPairExecutionRecord rec in _records)
                            {
                                progress?.Step();
                                if (!rec.PipeId.IsValid || rec.PipeId.IsErased ||
                                    !rec.AttachmentId.IsValid || rec.AttachmentId.IsErased)
                                {
                                    continue;
                                }

                                Entity pipeEnt = trXData.GetObject(rec.PipeId, OpenMode.ForWrite, false) as Entity;
                                Entity attEnt = trXData.GetObject(rec.AttachmentId, OpenMode.ForWrite, false) as Entity;
                                if (pipeEnt == null || attEnt == null)
                                    continue;

                                rec.PipeHandle = rec.PipeId.Handle.ToString();
                                rec.AttachmentHandle = rec.AttachmentId.Handle.ToString();

                                if (!rec.HasCapturedInitialXData)
                                {
                                    rec.PreviousPipeXDataHandle = PipeSpatialMatcher.ReadLinkedHandleFromXData(pipeEnt);
                                    rec.PreviousAttachmentXDataHandle = PipeSpatialMatcher.ReadLinkedHandleFromXData(attEnt);
                                    rec.HasCapturedInitialXData = true;
                                }

                                PipeSpatialMatcher.WriteLinkedHandleToXData(pipeEnt, rec.AttachmentHandle);
                                PipeSpatialMatcher.WriteLinkedHandleToXData(attEnt, rec.PipeHandle);
                                validRecords.Add(rec);
                            }

                            if (validRecords.Count > 0)
                            {
                                trXData.Commit();
                            }
                            else
                            {
                                trXData.Abort();
                                return;
                            }
                        }
                        catch
                        {
                            trXData.Abort();
                            throw;
                        }
                    }

                    // 阶段 2（GroupDictionary 事务）：在不打开任何 Entity(ForWrite) 的前提下执行 Group 剥离与 1:1 新建绑定
                    using (Transaction trGroup = db.TransactionManager.StartTransaction())
                    {
                        try
                        {
                            DBDictionary groupDict = (DBDictionary)trGroup.GetObject(db.GroupDictionaryId, OpenMode.ForWrite);

                            var targetEntitySet = new HashSet<ObjectId>();
                            foreach (var rec in validRecords)
                            {
                                targetEntitySet.Add(rec.PipeId);
                                targetEntitySet.Add(rec.AttachmentId);
                            }

                            // 先将当前 GroupDictionary 条目快照到内存列表，避免在遍历 DBDictionary 迭代器的同时修改字典
                            var existingEntries = new List<KeyValuePair<string, ObjectId>>();
                            foreach (DBDictionaryEntry entry in groupDict)
                            {
                                existingEntries.Add(new KeyValuePair<string, ObjectId>(entry.Key, entry.Value));
                            }

                            // 1. 检查既有 Group 是否已引用本次待绑定的管线或属性块；若有则记录快照并先剥离旧引用
                            foreach (var entry in existingEntries)
                            {
                                if (entry.Value.IsNull || !entry.Value.IsValid || entry.Value.IsErased)
                                    continue;

                                Group existingGrp = trGroup.GetObject(entry.Value, OpenMode.ForRead, false) as Group;
                                if (existingGrp == null || existingGrp.IsErased)
                                    continue;

                                ObjectId[] memberIds = existingGrp.GetAllEntityIds();
                                if (memberIds == null || memberIds.Length == 0)
                                    continue;

                                if (memberIds.Any(id => targetEntitySet.Contains(id)))
                                {
                                    _modifiedGroups.Add(new ModifiedGroupSnapshot
                                    {
                                        GroupId = entry.Value,
                                        GroupName = entry.Key,
                                        OriginalMemberIds = memberIds.ToArray()
                                    });

                                    existingGrp.UpgradeOpen();
                                    foreach (ObjectId idToRemove in memberIds.Where(id => targetEntitySet.Contains(id)).ToList())
                                    {
                                        existingGrp.Remove(idToRemove);
                                    }
                                }
                            }

                            // 2. 为每一对 (Pipe, Attachment) 创建标准 1:1 Group（通过 ObjectIdCollection 一次性追加成员）
                            int boundCount = 0;
                            foreach (BindPairExecutionRecord rec in validRecords)
                            {
                                progress?.Step();
                                string baseGroupName = $"PIPE_GRP_{rec.PipeHandle}_{rec.AttachmentHandle}";
                                string groupName = AllocateGroupName(groupDict, baseGroupName);

                                var newGrp = new Group($"Pipe[{rec.PipeHandle}]-Attr[{rec.AttachmentHandle}]", true);
                                ObjectId grpId = groupDict.SetAt(groupName, newGrp);
                                trGroup.AddNewlyCreatedDBObject(newGrp, true);

                                using (var memberIds = new ObjectIdCollection
                                {
                                    rec.PipeId,
                                    rec.AttachmentId
                                })
                                {
                                    newGrp.Append(memberIds);
                                }

                                rec.CreatedGroupId = grpId;
                                rec.CreatedGroupName = groupName;
                                rec.LastExecuteSucceeded = true;
                                boundCount++;
                            }

                            if (boundCount > 0)
                            {
                                trGroup.Commit();
                            }
                            else
                            {
                                trGroup.Abort();
                                return;
                            }
                        }
                        catch
                        {
                            trGroup.Abort();
                            throw;
                        }
                    }

                    // 确保 CAD 系统变量 PICKSTYLE 开启“编组选择”位（bit 1 = 1，对应快捷键 Ctrl+Shift+A），
                    // 否则当 PICKSTYLE=0 时用户在图面上点击已成组的管线或属性块时 CAD 不会整组联动选中。
                    try
                    {
                        object pickStyleObj = AcadApp.GetSystemVariable("PICKSTYLE");
                        if (pickStyleObj != null)
                        {
                            int pickStyle = Convert.ToInt32(pickStyleObj);
                            if ((pickStyle & 1) == 0)
                            {
                                AcadApp.SetSystemVariable("PICKSTYLE", (short)(pickStyle | 1));
                            }
                        }
                    }
                    catch
                    {
                        // 忽略无头或特殊环境下的系统变量设置异常
                    }
                }

                DocumentSessionManager.GetOrCreateSession(db)?.DatasetContext.InvalidatePreviousData();

                var afterList = new List<(ObjectId PipeId, CheckIssueItem Snapshot)>(_records.Count);
                foreach (BindPairExecutionRecord rec in _records)
                {
                    if (!rec.LastExecuteSucceeded)
                        continue;

                    CheckIssueItem afterSnapshot = rec.BeforeSnapshot?.CloneSnapshot();
                    if (afterSnapshot != null)
                    {
                        afterSnapshot.Status = IssueReviewStatus.Resolved;
                        afterSnapshot.Remark = $"已绑定 Group [{rec.CreatedGroupName}] 与 XData ({PipeSpatialMatcher.XDataRegAppName}:{rec.AttachmentHandle})（已修复）";
                    }
                    afterList.Add((rec.PipeId, afterSnapshot));
                }

                _onBatchStateRestoredOrChanged?.Invoke(afterList, false);
            }
            finally
            {
                docLock?.Dispose();
            }
        }

        public void Undo()
        {
            Database db = ResolveTargetDatabase();
            if (db == null)
                return;

            Document activeDoc = null;
            try
            {
                activeDoc = AcadApp.DocumentManager?.MdiActiveDocument;
            }
            catch
            {
                activeDoc = null;
            }

            bool isActiveDoc = activeDoc != null && !activeDoc.IsDisposed && WorkbenchXrefManager.IsSameDatabase(activeDoc.Database, db);
            DocumentLock docLock = WorkbenchXrefManager.AcquireDocumentLockIfNeeded(db);

            try
            {
                if (isActiveDoc)
                {
                    try
                    {
                        activeDoc.Editor?.SetImpliedSelection(Array.Empty<ObjectId>());
                    }
                    catch
                    {
                        // 忽略无头或命令上下文中清空 Pickfirst 选择集异常
                    }
                }

                using (process_pipeline.Utils.PaletteRefreshManager.SuppressEventsScope())
                {
                    // 阶段 1（Group 回滚事务）：仅打开 Group 对象执行 Clear / Erase 与原成员还原，不打开任何管线或属性块 Entity
                    using (Transaction trGroup = db.TransactionManager.StartTransaction())
                    {
                        try
                        {
                            // 1. 擦除本次操作新建的 Group
                            foreach (BindPairExecutionRecord rec in _records)
                            {
                                if (!rec.CreatedGroupId.IsNull && rec.CreatedGroupId.IsValid && !rec.CreatedGroupId.IsErased)
                                {
                                    Group createdGrp = trGroup.GetObject(rec.CreatedGroupId, OpenMode.ForWrite, false) as Group;
                                    if (createdGrp != null)
                                    {
                                        createdGrp.Clear();
                                        createdGrp.Erase(true);
                                    }
                                }
                            }

                            // 2. 还原执行前被修改的既有 Group 成员
                            foreach (ModifiedGroupSnapshot mod in _modifiedGroups)
                            {
                                if (mod.GroupId.IsNull || !mod.GroupId.IsValid)
                                    continue;

                                Group origGrp = trGroup.GetObject(mod.GroupId, OpenMode.ForWrite, true) as Group;
                                if (origGrp == null)
                                    continue;

                                if (origGrp.IsErased)
                                {
                                    origGrp.Erase(false);
                                }

                                origGrp.Clear();
                                if (mod.OriginalMemberIds != null && mod.OriginalMemberIds.Length > 0)
                                {
                                    using (var memberCol = new ObjectIdCollection())
                                    {
                                        foreach (ObjectId memberId in mod.OriginalMemberIds)
                                        {
                                            if (!memberId.IsNull && memberId.IsValid && !memberId.IsErased)
                                            {
                                                memberCol.Add(memberId);
                                            }
                                        }
                                        if (memberCol.Count > 0)
                                        {
                                            origGrp.Append(memberCol);
                                        }
                                    }
                                }
                            }

                            trGroup.Commit();
                        }
                        catch
                        {
                            trGroup.Abort();
                            throw;
                        }
                    }

                    // 阶段 2（XData 回滚事务）：独立打开管线与属性块还原或清除 PIPE_CHECK_LINK XData
                    using (Transaction trXData = db.TransactionManager.StartTransaction())
                    {
                        try
                        {
                            PipeSpatialMatcher.EnsureRegAppRegistered(db, trXData);

                            foreach (BindPairExecutionRecord rec in _records)
                            {
                                if (rec.PipeId.IsValid && !rec.PipeId.IsErased)
                                {
                                    Entity pipeEnt = trXData.GetObject(rec.PipeId, OpenMode.ForWrite, false) as Entity;
                                    if (pipeEnt != null)
                                    {
                                        if (string.IsNullOrWhiteSpace(rec.PreviousPipeXDataHandle))
                                            PipeSpatialMatcher.ClearLinkedHandleFromXData(pipeEnt);
                                        else
                                            PipeSpatialMatcher.WriteLinkedHandleToXData(pipeEnt, rec.PreviousPipeXDataHandle);
                                    }
                                }

                                if (rec.AttachmentId.IsValid && !rec.AttachmentId.IsErased)
                                {
                                    Entity attEnt = trXData.GetObject(rec.AttachmentId, OpenMode.ForWrite, false) as Entity;
                                    if (attEnt != null)
                                    {
                                        if (string.IsNullOrWhiteSpace(rec.PreviousAttachmentXDataHandle))
                                            PipeSpatialMatcher.ClearLinkedHandleFromXData(attEnt);
                                        else
                                            PipeSpatialMatcher.WriteLinkedHandleToXData(attEnt, rec.PreviousAttachmentXDataHandle);
                                    }
                                }
                            }

                            trXData.Commit();
                        }
                        catch
                        {
                            trXData.Abort();
                            throw;
                        }
                    }
                }

                DocumentSessionManager.GetOrCreateSession(db)?.DatasetContext.InvalidatePreviousData();

                var beforeList = new List<(ObjectId PipeId, CheckIssueItem Snapshot)>(_records.Count);
                foreach (BindPairExecutionRecord rec in _records)
                {
                    beforeList.Add((rec.PipeId, rec.BeforeSnapshot?.CloneSnapshot()));
                }

                _onBatchStateRestoredOrChanged?.Invoke(beforeList, true);
            }
            finally
            {
                docLock?.Dispose();
            }
        }

        private Database ResolveTargetDatabase()
        {
            if (_targetDatabase != null)
                return _targetDatabase;

            foreach (var rec in _records)
            {
                if (!rec.PipeId.IsNull && rec.PipeId.Database != null)
                    return rec.PipeId.Database;
                if (!rec.AttachmentId.IsNull && rec.AttachmentId.Database != null)
                    return rec.AttachmentId.Database;
            }

            try
            {
                return AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            }
            catch
            {
                return null;
            }
        }

        private static string AllocateGroupName(DBDictionary groupDict, string baseName)
        {
            if (!groupDict.Contains(baseName))
                return baseName;

            int suffix = 1;
            while (groupDict.Contains($"{baseName}_{suffix}"))
            {
                suffix++;
            }
            return $"{baseName}_{suffix}";
        }
    }

    /// <summary>
    /// 可逆的“解散异常 CAD Group 编组（CHKATTR 2.7）”复合操作（支持单条与批量）：
    /// 1. 清空并擦除结构异常或重复引用的 CAD Group（保留成员管线与标注/属性块本体不受损）；
    /// 2. 立即触发 CHKATTR 增量重检与会话数据广播，使原成员自动重新参与 1:1 规范配对；
    /// 3. Undo 时完整恢复原 Group 及全部成员，融入 AutoCAD 原生 Ctrl+Z / Ctrl+Y。
    /// </summary>
    public class UngroupInvalidPipeGroupsOperation : IUserOperation
    {
        private sealed class UngroupRecord
        {
            public ObjectId GroupId { get; set; }
            public string GroupName { get; set; } = string.Empty;
            public string GroupDescription { get; set; } = string.Empty;
            public bool WasSelectable { get; set; } = true;
            public ObjectId[] OriginalMemberIds { get; set; }
            public bool HasCaptured { get; set; }
            public bool WasErasedByOp { get; set; }
        }

        private readonly List<UngroupRecord> _records;
        private readonly Action<IReadOnlyList<ObjectId>, bool> _onAfterExecuteOrUndo;
        private readonly Database _targetDatabase;

        public string Description { get; }
        public bool TouchesCadDatabase => true;
        public ObjectId TargetObjectId => _records.Count > 0 ? _records[0].GroupId : ObjectId.Null;
        public int LastUngroupedCount { get; private set; }

        public UngroupInvalidPipeGroupsOperation(
            IEnumerable<(ObjectId GroupId, string GroupName)> groups,
            Action<IReadOnlyList<ObjectId>, bool> onAfterExecuteOrUndo = null,
            Database targetDatabase = null)
        {
            if (groups == null)
                throw new ArgumentNullException(nameof(groups));

            _onAfterExecuteOrUndo = onAfterExecuteOrUndo;
            _targetDatabase = targetDatabase;
            _records = new List<UngroupRecord>();

            var seen = new HashSet<ObjectId>();
            foreach (var item in groups)
            {
                if (!item.GroupId.IsNull && seen.Add(item.GroupId))
                {
                    _records.Add(new UngroupRecord
                    {
                        GroupId = item.GroupId,
                        GroupName = item.GroupName ?? string.Empty
                    });
                }
            }

            if (_records.Count == 0)
                throw new ArgumentException("待解散的异常 CAD 编组集合不能为空", nameof(groups));

            Description = _records.Count == 1
                ? (string.IsNullOrWhiteSpace(_records[0].GroupName)
                    ? "解散异常编组"
                    : $"解散异常编组 [{_records[0].GroupName}]")
                : $"批量解散 {_records.Count} 个异常编组";
        }

        public void Execute()
        {
            Apply(isUndo: false);
        }

        public void Undo()
        {
            Apply(isUndo: true);
        }

        private void Apply(bool isUndo)
        {
            LastUngroupedCount = 0;
            Database db = ResolveTargetDatabase();
            if (db == null)
                return;

            Document activeDoc = null;
            try { activeDoc = AcadApp.DocumentManager?.MdiActiveDocument; } catch { activeDoc = null; }
            bool isActiveDoc = activeDoc != null && !activeDoc.IsDisposed && WorkbenchXrefManager.IsSameDatabase(activeDoc.Database, db);

            DocumentLock docLock = WorkbenchXrefManager.AcquireDocumentLockIfNeeded(db);
            Database prevWorkingDb = HostApplicationServices.WorkingDatabase;
            var affectedIds = new HashSet<ObjectId>();

            try
            {
                if (prevWorkingDb != db)
                {
                    HostApplicationServices.WorkingDatabase = db;
                }

                if (isActiveDoc)
                {
                    try
                    {
                        process_pipeline.Utils.GraphicManager.ClearAuxiliaryGraphics(activeDoc);
                        activeDoc.Editor?.SetImpliedSelection(Array.Empty<ObjectId>());
                    }
                    catch { }
                }

                using (process_pipeline.Utils.PaletteRefreshManager.SuppressEventsScope())
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    foreach (UngroupRecord rec in _records)
                    {
                        if (rec.GroupId.IsNull || !rec.GroupId.IsValid)
                            continue;

                        if (!isUndo)
                        {
                            rec.WasErasedByOp = false;
                            if (!rec.GroupId.IsErased &&
                                tr.GetObject(rec.GroupId, OpenMode.ForWrite, false) is Group grp &&
                                !grp.IsErased)
                            {
                                if (!rec.HasCaptured)
                                {
                                    rec.OriginalMemberIds = grp.GetAllEntityIds() ?? Array.Empty<ObjectId>();
                                    if (string.IsNullOrWhiteSpace(rec.GroupName))
                                        rec.GroupName = grp.Name ?? string.Empty;
                                    rec.GroupDescription = grp.Description ?? string.Empty;
                                    rec.WasSelectable = grp.Selectable;
                                    rec.HasCaptured = true;
                                }

                                if (rec.OriginalMemberIds != null)
                                {
                                    foreach (ObjectId mid in rec.OriginalMemberIds)
                                    {
                                        if (!mid.IsNull) affectedIds.Add(mid);
                                    }
                                }
                                affectedIds.Add(rec.GroupId);

                                grp.Clear();
                                grp.Erase(true);
                                rec.WasErasedByOp = true;
                                LastUngroupedCount++;
                            }
                        }
                        else
                        {
                            if (rec.WasErasedByOp)
                            {
                                DBDictionary groupDict = tr.GetObject(db.GroupDictionaryId, OpenMode.ForWrite) as DBDictionary;
                                string restoreName = !string.IsNullOrWhiteSpace(rec.GroupName)
                                    ? rec.GroupName
                                    : $"RESTORED_GRP_{rec.GroupId.Handle}";

                                Group restoredGrp = null;
                                if (groupDict != null && groupDict.Contains(restoreName))
                                {
                                    ObjectId existingId = groupDict.GetAt(restoreName);
                                    restoredGrp = tr.GetObject(existingId, OpenMode.ForWrite, true) as Group;
                                    if (restoredGrp != null)
                                    {
                                        if (restoredGrp.IsErased)
                                            restoredGrp.Erase(false);
                                        restoredGrp.Clear();
                                        rec.GroupId = existingId;
                                    }
                                }
                                else if (groupDict != null)
                                {
                                    restoredGrp = new Group(rec.GroupDescription ?? string.Empty, rec.WasSelectable);
                                    ObjectId newGrpId = groupDict.SetAt(restoreName, restoredGrp);
                                    tr.AddNewlyCreatedDBObject(restoredGrp, true);
                                    rec.GroupId = newGrpId;
                                }

                                if (restoredGrp != null && rec.OriginalMemberIds != null && rec.OriginalMemberIds.Length > 0)
                                {
                                    using (var col = new ObjectIdCollection())
                                    {
                                        foreach (ObjectId mid in rec.OriginalMemberIds)
                                        {
                                            if (!mid.IsNull && mid.IsValid && !mid.IsErased)
                                            {
                                                col.Add(mid);
                                                affectedIds.Add(mid);
                                            }
                                        }
                                        if (col.Count > 0)
                                        {
                                            restoredGrp.Append(col);
                                        }
                                    }
                                }

                                if (!rec.GroupId.IsNull)
                                {
                                    affectedIds.Add(rec.GroupId);
                                }
                                LastUngroupedCount++;
                            }
                        }
                    }

                    tr.Commit();
                }

                if (affectedIds.Count > 0)
                {
                    var affectedList = affectedIds.ToList();
                    UnlinkPipeTextAnnotationOperation.SyncPipesTextContext(
                        db,
                        affectedList,
                        isUndo ? "CHKATTR:UndoUngroupInvalid" : "CHKATTR:UngroupInvalid");
                    _onAfterExecuteOrUndo?.Invoke(affectedList, isUndo);
                }
            }
            finally
            {
                if (prevWorkingDb != null)
                {
                    try { HostApplicationServices.WorkingDatabase = prevWorkingDb; } catch { }
                }
                docLock?.Dispose();
            }
        }

        private Database ResolveTargetDatabase()
        {
            if (_targetDatabase != null)
                return _targetDatabase;
            foreach (var rec in _records)
            {
                if (!rec.GroupId.IsNull && rec.GroupId.Database != null)
                    return rec.GroupId.Database;
            }
            try { return AcadApp.DocumentManager?.MdiActiveDocument?.Database; } catch { return null; }
        }
    }

    /// <summary>
    /// 规划文字标注单向共享关联可逆操作（N 条规划管线可共享引用同一文字标注）：
    /// 仅向目标管线写入专属 PIPE_TEXT_LINK XData 指向文字标注句柄（与 ws 属性块 PIPE_CHECK_LINK 完全正交隔离），
    /// 不创建 CAD Group，不改动文字标注本体，不抢占相邻管线的既有配对，
    /// 同步刷新 PipeDatasetContext 并完整支持 Ctrl+Z / Ctrl+Y 撤销重做。
    /// </summary>
    public class LinkPipeTextAnnotationOperation : IUserOperation
    {
        private sealed class PipeLinkRecord
        {
            public ObjectId PipeId { get; set; }
            public string PipeHandle { get; set; } = string.Empty;
            public CheckIssueItem BeforeSnapshot { get; set; }
            public bool HasCapturedInitialState { get; set; }
            public string PreviousPipeTextLinkHandle { get; set; } = string.Empty;
            public string PreviousLegacyCheckLinkTextHandle { get; set; } = string.Empty;
            public double? PrevTextDiameter { get; set; }
            public double? PrevTextSlope { get; set; }
            public double? PrevTextLength { get; set; }
            public string PrevRawLabelText { get; set; } = string.Empty;
            public string PrevMatchedTextHandle { get; set; } = string.Empty;
            public bool LastExecuteSucceeded { get; set; }
        }

        private readonly List<PipeLinkRecord> _records;
        private readonly ObjectId _targetTextId;
        private readonly Action<IReadOnlyList<(ObjectId PipeId, CheckIssueItem Snapshot)>, bool> _onBatchStateRestoredOrChanged;
        private readonly Database _targetDatabase;

        public string Description { get; }
        public bool TouchesCadDatabase => true;
        public ObjectId TargetObjectId => _records.Count > 0 ? _records[0].PipeId : ObjectId.Null;
        public int LastLinkedCount => _records.Count(r => r.LastExecuteSucceeded);
        public string LinkedTextHandle { get; private set; } = string.Empty;
        public string LinkedTextDisplay { get; private set; } = string.Empty;

        public LinkPipeTextAnnotationOperation(
            IList<(ObjectId PipeId, CheckIssueItem BeforeSnapshot)> items,
            ObjectId targetTextId,
            Action<IReadOnlyList<(ObjectId PipeId, CheckIssueItem Snapshot)>, bool> onBatchStateRestoredOrChanged = null,
            Database targetDatabase = null)
        {
            if (items == null || items.Count == 0)
                throw new ArgumentException("待关联的规划管线集合不能为空", nameof(items));
            if (targetTextId.IsNull)
                throw new ArgumentException("目标文字标注 ObjectId 不能为空", nameof(targetTextId));

            _targetTextId = targetTextId;
            _onBatchStateRestoredOrChanged = onBatchStateRestoredOrChanged;
            _targetDatabase = targetDatabase;

            var seen = new HashSet<ObjectId>();
            _records = new List<PipeLinkRecord>(items.Count);
            foreach (var item in items)
            {
                if (item.PipeId.IsNull || item.PipeId == targetTextId || !seen.Add(item.PipeId))
                    continue;

                _records.Add(new PipeLinkRecord
                {
                    PipeId = item.PipeId,
                    PipeHandle = item.BeforeSnapshot?.TargetHandle ?? item.PipeId.Handle.ToString(),
                    BeforeSnapshot = item.BeforeSnapshot?.CloneSnapshot()
                });
            }

            if (_records.Count == 0)
                throw new ArgumentException("未找到有效的待关联规划管线", nameof(items));

            string textH = targetTextId.IsValid ? targetTextId.Handle.ToString() : string.Empty;
            Description = _records.Count == 1
                ? $"关联管线 [{_records[0].PipeHandle}] 至文字标注 [{textH}]"
                : $"批量关联 {_records.Count} 条管线至共享文字标注 [{textH}]";
        }

        public void Execute()
        {
            Database db = ResolveTargetDatabase();
            if (db == null)
                throw new InvalidOperationException("无法解析目标 CAD 数据库，文字标注关联失败");

            Document doc = FindMatchingOpenDocument(db);
            DocumentLock docLock = WorkbenchXrefManager.AcquireDocumentLockIfNeeded(db);
            Database prevWorkingDb = HostApplicationServices.WorkingDatabase;
            var afterList = new List<(ObjectId PipeId, CheckIssueItem Snapshot)>(_records.Count);

            try
            {
                HostApplicationServices.WorkingDatabase = db;
                SpatialAttachmentItem parsedTextAtt = null;

                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    if (!_targetTextId.IsValid || _targetTextId.IsErased)
                        throw new InvalidOperationException("目标文字标注图元已失效或被删除");

                    Entity textEnt = tr.GetObject(_targetTextId, OpenMode.ForRead, false) as Entity;
                    if (!(textEnt is DBText || textEnt is MText))
                        throw new InvalidOperationException("所选图元不是有效的文字标注（DBText / MText）");

                    parsedTextAtt = PipeLabelParser.CreateAttachmentFromTextEntity(textEnt, _targetTextId, out _);
                    LinkedTextHandle = textEnt.Handle.ToString();
                    LinkedTextDisplay = parsedTextAtt?.BlockNameOrText
                        ?? (textEnt is DBText dt ? dt.TextString : ((MText)textEnt).Text)
                        ?? string.Empty;

                    PipeSpatialMatcher.EnsureTextLinkRegAppRegistered(db, tr);

                    var session = DocumentSessionManager.GetOrCreateSession(db);
                    var datasetCtx = session?.DatasetContext;

                    double? parsedDiam = TryExtractDoubleAttr(parsedTextAtt?.Attributes, "WIDTH");
                    double? parsedSlope = TryExtractDoubleAttr(parsedTextAtt?.Attributes, "PD");
                    double? parsedLen = TryExtractDoubleAttr(parsedTextAtt?.Attributes, "LEN");

                    foreach (PipeLinkRecord rec in _records)
                    {
                        rec.LastExecuteSucceeded = false;
                        if (!rec.PipeId.IsValid || rec.PipeId.IsErased)
                            continue;

                        Entity pipeEnt = tr.GetObject(rec.PipeId, OpenMode.ForWrite, false) as Entity;
                        if (pipeEnt == null)
                            continue;

                        if (!rec.HasCapturedInitialState)
                        {
                            rec.PipeHandle = pipeEnt.Handle.ToString();
                            rec.PreviousPipeTextLinkHandle = PipeSpatialMatcher.ReadTextLinkedHandleFromXData(pipeEnt);
                            string verified = PipeSpatialMatcher.ReadVerifiedTextLinkedHandleFromXData(db, tr, pipeEnt, out bool isLegacy);
                            rec.PreviousLegacyCheckLinkTextHandle = isLegacy ? verified : string.Empty;
                            if (datasetCtx != null && datasetCtx.PlanPipesById.TryGetValue(rec.PipeId, out var prevInfo) && prevInfo != null)
                            {
                                rec.PrevTextDiameter = prevInfo.TextDiameter;
                                rec.PrevTextSlope = prevInfo.TextSlope;
                                rec.PrevTextLength = prevInfo.TextLength;
                                rec.PrevRawLabelText = prevInfo.RawLabelText ?? string.Empty;
                                rec.PrevMatchedTextHandle = prevInfo.MatchedTextHandle ?? string.Empty;
                            }
                            rec.HasCapturedInitialState = true;
                        }

                        // 仅在管线侧写入专属单向 XData(PIPE_TEXT_LINK)，与 ws 块 PIPE_CHECK_LINK 完全正交隔离
                        PipeSpatialMatcher.WriteTextLinkedHandleToXData(pipeEnt, LinkedTextHandle);
                        rec.LastExecuteSucceeded = true;

                        if (datasetCtx != null)
                        {
                            var enriched = datasetCtx.GetOrCreatePlanPipeInfo(rec.PipeId, rec.PipeHandle);
                            if (enriched != null)
                            {
                                if (parsedDiam.HasValue) enriched.TextDiameter = parsedDiam;
                                if (parsedSlope.HasValue) enriched.TextSlope = parsedSlope;
                                if (parsedLen.HasValue) enriched.TextLength = parsedLen;
                                enriched.RawLabelText = LinkedTextDisplay;
                                enriched.MatchedTextHandle = LinkedTextHandle;
                                enriched.SyncToPolylineAttributes();
                            }
                        }

                        if (rec.BeforeSnapshot != null)
                        {
                            CheckIssueItem afterSnapshot = rec.BeforeSnapshot.CloneSnapshot();
                            afterSnapshot.Status = IssueReviewStatus.Resolved;
                            if (parsedDiam.HasValue && parsedDiam.Value > 0)
                                afterSnapshot.Diameter = parsedDiam.Value;
                            string textPreview = string.IsNullOrWhiteSpace(LinkedTextDisplay)
                                ? $"[{LinkedTextHandle}]"
                                : $"[{LinkedTextHandle}] '{LinkedTextDisplay}'";
                            afterSnapshot.Description = $"已关联文字标注 {textPreview}";
                            afterSnapshot.Remark = $"已关联文字标注 {textPreview}（已持久化，可右键解除或改绑）";
                            afterSnapshot.RelatedObjectIds = new List<ObjectId> { _targetTextId };
                            afterSnapshot.PeerReferenceObjectIds = new List<ObjectId>();
                            afterList.Add((rec.PipeId, afterSnapshot));
                        }
                        else
                        {
                            afterList.Add((rec.PipeId, null));
                        }
                    }

                    tr.Commit();
                }

                _onBatchStateRestoredOrChanged?.Invoke(afterList, false);
                DocumentSessionManager.RaiseSessionDataChanged(db, "CHKATTR:LinkText");
            }
            finally
            {
                if (prevWorkingDb != null)
                {
                    try { HostApplicationServices.WorkingDatabase = prevWorkingDb; } catch { }
                }
                docLock?.Dispose();
            }
        }

        public void Undo()
        {
            Database db = ResolveTargetDatabase();
            if (db == null)
                return;

            Document doc = FindMatchingOpenDocument(db);
            DocumentLock docLock = WorkbenchXrefManager.AcquireDocumentLockIfNeeded(db);
            Database prevWorkingDb = HostApplicationServices.WorkingDatabase;
            var beforeList = new List<(ObjectId PipeId, CheckIssueItem Snapshot)>(_records.Count);

            try
            {
                HostApplicationServices.WorkingDatabase = db;
                var session = DocumentSessionManager.GetOrCreateSession(db);
                var datasetCtx = session?.DatasetContext;

                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    PipeSpatialMatcher.EnsureTextLinkRegAppRegistered(db, tr);
                    PipeSpatialMatcher.EnsureRegAppRegistered(db, tr);

                    foreach (PipeLinkRecord rec in _records)
                    {
                        if (rec.PipeId.IsValid && !rec.PipeId.IsErased)
                        {
                            Entity pipeEnt = tr.GetObject(rec.PipeId, OpenMode.ForWrite, false) as Entity;
                            if (pipeEnt != null)
                            {
                                if (string.IsNullOrWhiteSpace(rec.PreviousPipeTextLinkHandle))
                                    PipeSpatialMatcher.ClearTextLinkedHandleFromXData(pipeEnt);
                                else
                                    PipeSpatialMatcher.WriteTextLinkedHandleToXData(pipeEnt, rec.PreviousPipeTextLinkHandle);

                                if (!string.IsNullOrWhiteSpace(rec.PreviousLegacyCheckLinkTextHandle))
                                    PipeSpatialMatcher.WriteLinkedHandleToXData(pipeEnt, rec.PreviousLegacyCheckLinkTextHandle);
                            }
                        }

                        if (datasetCtx != null && datasetCtx.PlanPipesById.TryGetValue(rec.PipeId, out var info) && info != null)
                        {
                            info.TextDiameter = rec.PrevTextDiameter;
                            info.TextSlope = rec.PrevTextSlope;
                            info.TextLength = rec.PrevTextLength;
                            info.RawLabelText = rec.PrevRawLabelText ?? string.Empty;
                            info.MatchedTextHandle = rec.PrevMatchedTextHandle ?? string.Empty;
                            info.SyncToPolylineAttributes();
                        }

                        beforeList.Add((rec.PipeId, rec.BeforeSnapshot?.CloneSnapshot()));
                    }

                    tr.Commit();
                }

                _onBatchStateRestoredOrChanged?.Invoke(beforeList, true);
                DocumentSessionManager.RaiseSessionDataChanged(db, "CHKATTR:UndoLinkText");
            }
            finally
            {
                if (prevWorkingDb != null)
                {
                    try { HostApplicationServices.WorkingDatabase = prevWorkingDb; } catch { }
                }
                docLock?.Dispose();
            }
        }

        private Database ResolveTargetDatabase()
        {
            if (_targetDatabase != null)
                return _targetDatabase;
            if (!_targetTextId.IsNull && _targetTextId.Database != null)
                return _targetTextId.Database;
            foreach (var rec in _records)
            {
                if (!rec.PipeId.IsNull && rec.PipeId.Database != null)
                    return rec.PipeId.Database;
            }
            try { return AcadApp.DocumentManager?.MdiActiveDocument?.Database; } catch { return null; }
        }

        private static Document FindMatchingOpenDocument(Database db)
        {
            if (db == null)
                return null;

            try
            {
                DocumentCollection docs = AcadApp.DocumentManager;
                if (docs == null) return null;
                foreach (Document d in docs)
                {
                    if (d?.Database != null && d.Database.UnmanagedObject == db.UnmanagedObject)
                        return d;
                }
            }
            catch
            {
            }
            return null;
        }

        private static double? TryExtractDoubleAttr(Dictionary<string, object> attrs, string key)
        {
            if (attrs == null || !attrs.TryGetValue(key, out object val) || val == null)
                return null;
            if (double.TryParse(val.ToString(), out double num) && num > 0)
                return num;
            return null;
        }
    }

    /// <summary>
    /// 解除规划管线文字标注持久化关联（清除 PIPE_TEXT_LINK 与指向文字的旧 PIPE_CHECK_LINK）可逆操作（支持单条与批量，BUG-16）：
    /// 1. 清除管线侧文字关联 XData（绝不误删 ws 属性块绑定的 PIPE_CHECK_LINK）；
    /// 2. 立即重算共享数据准备层与 CHKATTR 核查状态（使管线恢复至【待核查】并重新列出全部候选标注）；
    /// 3. 广播会话变更事件实时同步属性编辑面板（PIPEATTR）与核查面板，且完整支持 Ctrl+Z / Ctrl+Y 撤销重做。
    /// </summary>
    public class UnlinkPipeTextAnnotationOperation : IUserOperation
    {
        private sealed class TextUnlinkRecord
        {
            public ObjectId PipeId { get; set; }
            public string PipeHandle { get; set; } = string.Empty;
            public string PreviousPipeTextLinkHandle { get; set; } = string.Empty;
            public string PreviousLegacyCheckLinkTextHandle { get; set; } = string.Empty;
            public bool HasCaptured { get; set; }
            public bool Unlinked { get; set; }
        }

        private readonly List<TextUnlinkRecord> _records;
        private readonly Database _targetDatabase;
        private readonly Action<IReadOnlyList<ObjectId>, bool> _onAfterExecuteOrUndo;

        public string Description { get; }
        public bool TouchesCadDatabase => true;
        public ObjectId TargetObjectId => _records.Count > 0 ? _records[0].PipeId : ObjectId.Null;
        public int LastUnlinkedCount => _records.Count(r => r.Unlinked);

        public UnlinkPipeTextAnnotationOperation(
            IEnumerable<ObjectId> pipeIds,
            Action<IReadOnlyList<ObjectId>, bool> onAfterExecuteOrUndo = null,
            Database targetDatabase = null)
        {
            if (pipeIds == null)
                throw new ArgumentNullException(nameof(pipeIds));

            _onAfterExecuteOrUndo = onAfterExecuteOrUndo;
            _targetDatabase = targetDatabase;

            var seen = new HashSet<ObjectId>();
            _records = new List<TextUnlinkRecord>();
            foreach (ObjectId id in pipeIds)
            {
                if (!id.IsNull && seen.Add(id))
                {
                    _records.Add(new TextUnlinkRecord
                    {
                        PipeId = id,
                        PipeHandle = id.IsValid ? id.Handle.ToString() : string.Empty
                    });
                }
            }

            if (_records.Count == 0)
                throw new ArgumentException("待解除标注关联的管线集合不能为空", nameof(pipeIds));

            Description = _records.Count == 1
                ? $"解除管线 [{_records[0].PipeHandle}] 的关联标注"
                : $"批量解除 {_records.Count} 条管线的关联标注";
        }

        public void Execute()
        {
            Apply(isUndo: false);
        }

        public void Undo()
        {
            Apply(isUndo: true);
        }

        private void Apply(bool isUndo)
        {
            Database db = ResolveTargetDatabase();
            if (db == null)
                return;

            Document activeDoc = null;
            try { activeDoc = AcadApp.DocumentManager?.MdiActiveDocument; } catch { activeDoc = null; }
            bool isActiveDoc = activeDoc != null && !activeDoc.IsDisposed && WorkbenchXrefManager.IsSameDatabase(activeDoc.Database, db);

            DocumentLock docLock = WorkbenchXrefManager.AcquireDocumentLockIfNeeded(db);
            Database prevWorkingDb = HostApplicationServices.WorkingDatabase;
            var touchedPipeIds = new List<ObjectId>(_records.Count);

            try
            {
                HostApplicationServices.WorkingDatabase = db;

                if (isActiveDoc)
                {
                    try { process_pipeline.Utils.GraphicManager.ClearAuxiliaryGraphics(activeDoc); } catch { }
                }

                using (process_pipeline.Utils.PaletteRefreshManager.SuppressEventsScope())
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    PipeSpatialMatcher.EnsureTextLinkRegAppRegistered(db, tr);
                    PipeSpatialMatcher.EnsureRegAppRegistered(db, tr);

                    foreach (TextUnlinkRecord rec in _records)
                    {
                        if (!rec.PipeId.IsValid || rec.PipeId.IsErased)
                            continue;

                        Entity ent = tr.GetObject(rec.PipeId, OpenMode.ForWrite, false) as Entity;
                        if (ent == null || ent.IsErased)
                            continue;

                        if (!isUndo)
                        {
                            rec.Unlinked = false;
                            if (!rec.HasCaptured)
                            {
                                rec.PipeHandle = ent.Handle.ToString();
                                rec.PreviousPipeTextLinkHandle = PipeSpatialMatcher.ReadTextLinkedHandleFromXData(ent);
                                string verified = PipeSpatialMatcher.ReadVerifiedTextLinkedHandleFromXData(db, tr, ent, out bool isLegacy);
                                rec.PreviousLegacyCheckLinkTextHandle = isLegacy ? verified : string.Empty;
                                rec.HasCaptured = true;
                            }

                            if (!string.IsNullOrWhiteSpace(rec.PreviousPipeTextLinkHandle) ||
                                !string.IsNullOrWhiteSpace(rec.PreviousLegacyCheckLinkTextHandle))
                            {
                                PipeSpatialMatcher.ClearTextLinkedHandleFromXData(ent, db, tr);
                                rec.Unlinked = true;
                                touchedPipeIds.Add(rec.PipeId);
                            }
                        }
                        else
                        {
                            bool restored = false;
                            if (!string.IsNullOrWhiteSpace(rec.PreviousPipeTextLinkHandle))
                            {
                                PipeSpatialMatcher.WriteTextLinkedHandleToXData(ent, rec.PreviousPipeTextLinkHandle);
                                restored = true;
                            }
                            if (!string.IsNullOrWhiteSpace(rec.PreviousLegacyCheckLinkTextHandle))
                            {
                                PipeSpatialMatcher.WriteLinkedHandleToXData(ent, rec.PreviousLegacyCheckLinkTextHandle);
                                restored = true;
                            }
                            if (restored)
                            {
                                touchedPipeIds.Add(rec.PipeId);
                            }
                        }
                    }

                    tr.Commit();
                }

                if (touchedPipeIds.Count > 0)
                {
                    SyncPipesTextContext(db, touchedPipeIds, isUndo ? "CHKATTR:UndoUnlinkText" : "CHKATTR:UnlinkText");
                    _onAfterExecuteOrUndo?.Invoke(touchedPipeIds, isUndo);
                }
            }
            finally
            {
                if (prevWorkingDb != null)
                {
                    try { HostApplicationServices.WorkingDatabase = prevWorkingDb; } catch { }
                }
                docLock?.Dispose();
            }
        }

        internal static void SyncPipesTextContext(Database db, List<ObjectId> pipeIds, string reason)
        {
            if (db == null || pipeIds == null || pipeIds.Count == 0)
                return;

            try
            {
                var session = DocumentSessionManager.GetOrCreateSession(db);
                var ctx = session?.DatasetContext;
                if (ctx != null)
                {
                    // 先清空受影响管线的文字缓存，避免未再匹配时残留旧的 TextDiameter / MatchedTextHandle
                    foreach (ObjectId id in pipeIds)
                    {
                        if (ctx.PlanPipesById.TryGetValue(id, out var info) && info != null)
                        {
                            info.TextDiameter = null;
                            info.TextSlope = null;
                            info.TextLength = null;
                            info.RawLabelText = string.Empty;
                            info.MatchedTextHandle = string.Empty;
                            info.SyncToPolylineAttributes();
                        }
                    }
                    ctx.LastPlanTextMatchSummary = null;
                }

                var matchSvc = new Commands.MatchGroupService(db, null)
                {
                    SuppressBlockingDialog = true
                };
                matchSvc.CheckIncremental(pipeIds);

                var affectedHandles = new List<string>();
                var seenHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (ObjectId id in pipeIds)
                {
                    if (id.IsNull || !id.IsValid)
                        continue;
                    string dxf = string.Empty;
                    try { dxf = id.ObjectClass?.DxfName ?? string.Empty; } catch { }
                    if (string.Equals(dxf, "LWPOLYLINE", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(dxf, "POLYLINE", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(dxf, "LINE", StringComparison.OrdinalIgnoreCase))
                    {
                        string h = id.Handle.ToString();
                        if (!string.IsNullOrWhiteSpace(h) && seenHandles.Add(h))
                        {
                            affectedHandles.Add(h);
                        }
                    }
                }

                DocumentSessionManager.RaiseSessionDataChanged(
                    db,
                    reason,
                    affectedPipeHandles: affectedHandles.Count > 0 ? affectedHandles : null,
                    isStructuralChange: false);
            }
            catch
            {
                // 静默忽略非关键上下文刷新异常，不阻断主操作回写
            }
        }

        private Database ResolveTargetDatabase()
        {
            if (_targetDatabase != null)
                return _targetDatabase;
            foreach (var rec in _records)
            {
                if (!rec.PipeId.IsNull && rec.PipeId.Database != null)
                    return rec.PipeId.Database;
            }
            try { return AcadApp.DocumentManager?.MdiActiveDocument?.Database; } catch { return null; }
        }
    }

    /// <summary>
    /// 可逆的“修改规划文字标注内容（DBText / MText）”操作：
    /// 1. 在文档锁与事件抑制保护下就地修改目标文字实体内容并刷新图形显示；
    /// 2. 自动清理受影响管线的文字解析缓存并触发 CHKATTR 增量核查与 PIPEATTR 会话同步；
    /// 3. 完整支持 Ctrl+Z 恢复原始文字与核查状态 / Ctrl+Y 重新应用修改。
    /// </summary>
    public class EditTextAnnotationOperation : IUserOperation
    {
        private readonly ObjectId _textObjectId;
        private readonly string _newText;
        private readonly List<ObjectId> _relatedPipeIds;
        private readonly Action<IReadOnlyList<ObjectId>, bool> _onAfterExecuteOrUndo;
        private readonly Database _targetDatabase;

        private string _originalRawText = string.Empty;
        private bool _hasCapturedOriginal;
        private bool _lastApplied;

        public string Description { get; }
        public bool TouchesCadDatabase => true;
        public ObjectId TargetObjectId => _textObjectId;
        public string TextHandle { get; }
        public string OriginalRawText => _originalRawText;
        public string NewText => _newText;
        public bool LastApplied => _lastApplied;

        public EditTextAnnotationOperation(
            ObjectId textObjectId,
            string newText,
            IEnumerable<ObjectId> relatedPipeIds = null,
            Action<IReadOnlyList<ObjectId>, bool> onAfterExecuteOrUndo = null,
            Database targetDatabase = null)
        {
            if (textObjectId.IsNull)
                throw new ArgumentException("目标文字标注 ObjectId 不能为空", nameof(textObjectId));
            if (string.IsNullOrWhiteSpace(newText))
                throw new ArgumentException("新的标注文字内容不能为空", nameof(newText));

            _textObjectId = textObjectId;
            _newText = newText.Trim();
            _relatedPipeIds = relatedPipeIds != null
                ? relatedPipeIds.Where(id => !id.IsNull && id != textObjectId).Distinct().ToList()
                : new List<ObjectId>();
            _onAfterExecuteOrUndo = onAfterExecuteOrUndo;
            _targetDatabase = targetDatabase;

            TextHandle = textObjectId.IsValid ? textObjectId.Handle.ToString() : string.Empty;
            Description = $"修改文字标注 [{TextHandle}] 为 '{_newText}'";
        }

        public void Execute()
        {
            Apply(isUndo: false);
        }

        public void Undo()
        {
            Apply(isUndo: true);
        }

        private void Apply(bool isUndo)
        {
            _lastApplied = false;
            Database db = ResolveTargetDatabase();
            if (db == null || !_textObjectId.IsValid || _textObjectId.IsErased)
                return;

            Document activeDoc = null;
            try { activeDoc = AcadApp.DocumentManager?.MdiActiveDocument; } catch { activeDoc = null; }
            bool isActiveDoc = activeDoc != null && !activeDoc.IsDisposed && WorkbenchXrefManager.IsSameDatabase(activeDoc.Database, db);

            DocumentLock docLock = WorkbenchXrefManager.AcquireDocumentLockIfNeeded(db);
            Database prevWorkingDb = HostApplicationServices.WorkingDatabase;
            bool modified = false;

            try
            {
                HostApplicationServices.WorkingDatabase = db;

                if (isActiveDoc)
                {
                    try { process_pipeline.Utils.GraphicManager.ClearAuxiliaryGraphics(activeDoc); } catch { }
                }

                using (process_pipeline.Utils.PaletteRefreshManager.SuppressEventsScope())
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    Entity ent = tr.GetObject(_textObjectId, OpenMode.ForWrite, false) as Entity;
                    if (ent != null && !ent.IsErased)
                    {
                        if (ent is DBText dbText)
                        {
                            if (!_hasCapturedOriginal)
                            {
                                _originalRawText = dbText.TextString ?? string.Empty;
                                _hasCapturedOriginal = true;
                            }

                            string targetValue = isUndo ? _originalRawText : _newText;
                            if (!string.Equals(dbText.TextString, targetValue, StringComparison.Ordinal))
                            {
                                dbText.TextString = targetValue;
                                dbText.RecordGraphicsModified(true);
                                modified = true;
                            }
                        }
                        else if (ent is MText mText)
                        {
                            if (!_hasCapturedOriginal)
                            {
                                _originalRawText = mText.Contents ?? string.Empty;
                                _hasCapturedOriginal = true;
                            }

                            string targetValue = isUndo ? _originalRawText : _newText;
                            if (!string.Equals(mText.Contents, targetValue, StringComparison.Ordinal))
                            {
                                mText.Contents = targetValue;
                                mText.RecordGraphicsModified(true);
                                modified = true;
                            }
                        }
                    }

                    tr.Commit();
                }

                if (modified || (isUndo && _hasCapturedOriginal))
                {
                    _lastApplied = true;
                    if (isActiveDoc && modified)
                    {
                        try
                        {
                            db.TransactionManager?.QueueForGraphicsFlush();
                            activeDoc.TransactionManager?.FlushGraphics();
                            activeDoc.Editor?.UpdateScreen();
                        }
                        catch
                        {
                            // 无头或渲染忙时安全忽略局部刷新异常
                        }
                    }

                    var affectedIds = CollectAffectedIds(db);
                    UnlinkPipeTextAnnotationOperation.SyncPipesTextContext(
                        db,
                        affectedIds,
                        isUndo ? "CHKATTR:UndoEditText" : "CHKATTR:EditText");
                    _onAfterExecuteOrUndo?.Invoke(affectedIds, isUndo);
                }
            }
            finally
            {
                if (prevWorkingDb != null)
                {
                    try { HostApplicationServices.WorkingDatabase = prevWorkingDb; } catch { }
                }
                docLock?.Dispose();
            }
        }

        private List<ObjectId> CollectAffectedIds(Database db)
        {
            var set = new HashSet<ObjectId> { _textObjectId };
            foreach (ObjectId pid in _relatedPipeIds)
            {
                if (!pid.IsNull && pid.IsValid && !pid.IsErased)
                    set.Add(pid);
            }

            var session = DocumentSessionManager.TryGetSession(db);
            if (session != null)
            {
                foreach (CheckIssueItem item in session.GetAllIssueItems())
                {
                    if (item == null ||
                        !string.Equals(item.RuleId, Commands.MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    bool referencesText =
                        item.TargetObjectId == _textObjectId ||
                        (item.RelatedObjectIds != null && item.RelatedObjectIds.Contains(_textObjectId)) ||
                        (item.PossibleMatches != null && item.PossibleMatches.Any(m => m.Id == _textObjectId));

                    if (referencesText && !item.TargetObjectId.IsNull && item.TargetObjectId.IsValid && !item.TargetObjectId.IsErased)
                    {
                        set.Add(item.TargetObjectId);
                    }
                }
            }

            return set.ToList();
        }

        private Database ResolveTargetDatabase()
        {
            if (_targetDatabase != null)
                return _targetDatabase;
            if (!_textObjectId.IsNull && _textObjectId.Database != null)
                return _textObjectId.Database;
            try { return AcadApp.DocumentManager?.MdiActiveDocument?.Database; } catch { return null; }
        }
    }

    /// <summary>
    /// 可逆的“删除多余/孤立规划文字标注（DBText / MText）”复合操作（支持单条与批量，完整融入 AutoCAD 原生 Ctrl+Z / Ctrl+Y，BUG-22）。
    /// </summary>
    public class EraseOrphanTextAnnotationsOperation : IUserOperation
    {
        private sealed class EraseTextRecord
        {
            public ObjectId EntityId { get; set; }
            public string Handle { get; set; } = string.Empty;
            public CheckIssueItem BeforeSnapshot { get; set; }
            public bool WasErasedByOp { get; set; }
        }

        private readonly List<EraseTextRecord> _records;
        private readonly Action<List<(ObjectId EntityId, CheckIssueItem Snapshot)>, bool> _onBatchStateRestoredOrChanged;
        private readonly Database _targetDatabase;

        public string Description { get; }
        public bool TouchesCadDatabase => true;
        public ObjectId TargetObjectId => _records.Count > 0 ? _records[0].EntityId : ObjectId.Null;
        public int LastAffectedCount { get; private set; }

        public EraseOrphanTextAnnotationsOperation(
            IEnumerable<(ObjectId EntityId, CheckIssueItem BeforeSnapshot)> items,
            Action<List<(ObjectId EntityId, CheckIssueItem Snapshot)>, bool> onBatchStateRestoredOrChanged = null,
            Database targetDatabase = null)
        {
            _records = new List<EraseTextRecord>();
            if (items != null)
            {
                var seen = new HashSet<ObjectId>();
                foreach (var item in items)
                {
                    if (!item.EntityId.IsNull && seen.Add(item.EntityId))
                    {
                        string handle = item.BeforeSnapshot?.TargetHandle;
                        if (string.IsNullOrWhiteSpace(handle) && item.EntityId.IsValid)
                            handle = item.EntityId.Handle.ToString();
                        _records.Add(new EraseTextRecord
                        {
                            EntityId = item.EntityId,
                            Handle = handle ?? string.Empty,
                            BeforeSnapshot = item.BeforeSnapshot?.CloneSnapshot()
                        });
                    }
                }
            }

            _onBatchStateRestoredOrChanged = onBatchStateRestoredOrChanged;
            _targetDatabase = targetDatabase;

            Description = _records.Count == 1
                ? $"删除多余文字标注 [{_records[0].Handle}]"
                : $"批量删除 {_records.Count} 个多余文字标注";
        }

        public void Execute()
        {
            Apply(isUndo: false);
        }

        public void Undo()
        {
            Apply(isUndo: true);
        }

        private void Apply(bool isUndo)
        {
            LastAffectedCount = 0;
            if (_records.Count == 0)
                return;

            Database db = ResolveTargetDatabase();
            if (db == null)
                return;

            Document activeDoc = null;
            try { activeDoc = AcadApp.DocumentManager?.MdiActiveDocument; } catch { activeDoc = null; }
            bool isActiveDoc = activeDoc != null && !activeDoc.IsDisposed && WorkbenchXrefManager.IsSameDatabase(activeDoc.Database, db);

            DocumentLock docLock = WorkbenchXrefManager.AcquireDocumentLockIfNeeded(db);
            Database prevWorkingDb = HostApplicationServices.WorkingDatabase;

            try
            {
                if (prevWorkingDb != db)
                {
                    HostApplicationServices.WorkingDatabase = db;
                }

                if (isActiveDoc)
                {
                    try { activeDoc.Editor?.SetImpliedSelection(Array.Empty<ObjectId>()); } catch { }
                    try { process_pipeline.Utils.GraphicManager.ClearAuxiliaryGraphics(activeDoc); } catch { }
                }

                var resultList = new List<(ObjectId EntityId, CheckIssueItem Snapshot)>(_records.Count);

                using (process_pipeline.Utils.PaletteRefreshManager.SuppressEventsScope())
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    foreach (EraseTextRecord rec in _records)
                    {
                        if (rec.EntityId.IsNull || !rec.EntityId.IsValid)
                            continue;

                        if (!isUndo)
                        {
                            if (!rec.EntityId.IsErased &&
                                tr.GetObject(rec.EntityId, OpenMode.ForWrite, false) is Entity ent &&
                                !ent.IsErased &&
                                (ent is DBText || ent is MText))
                            {
                                if (string.IsNullOrWhiteSpace(rec.Handle))
                                    rec.Handle = ent.Handle.ToString();
                                ent.Erase(true);
                                rec.WasErasedByOp = true;
                                LastAffectedCount++;
                            }

                            CheckIssueItem afterSnap = rec.BeforeSnapshot?.CloneSnapshot();
                            if (afterSnap != null)
                            {
                                afterSnap.Status = IssueReviewStatus.Resolved;
                                afterSnap.Description = $"已删除多余文字标注 [{rec.Handle}]";
                                afterSnap.Remark = $"已删除多余文字标注 [{rec.Handle}]（已修复，可按 Ctrl+Z 撤销恢复）";
                                afterSnap.PossibleMatches?.Clear();
                            }
                            resultList.Add((rec.EntityId, afterSnap));
                        }
                        else
                        {
                            if (rec.WasErasedByOp &&
                                tr.GetObject(rec.EntityId, OpenMode.ForWrite, true) is Entity ent &&
                                ent.IsErased)
                            {
                                ent.Erase(false);
                                LastAffectedCount++;
                            }

                            resultList.Add((rec.EntityId, rec.BeforeSnapshot?.CloneSnapshot()));
                        }
                    }

                    tr.Commit();
                }

                if (isActiveDoc && LastAffectedCount > 0)
                {
                    try
                    {
                        db.TransactionManager?.QueueForGraphicsFlush();
                        activeDoc.TransactionManager?.FlushGraphics();
                        activeDoc.Editor?.UpdateScreen();
                    }
                    catch { }
                }

                _onBatchStateRestoredOrChanged?.Invoke(resultList, isUndo);
                DocumentSessionManager.RaiseSessionDataChanged(
                    db,
                    isUndo ? "CHKATTR:UndoEraseOrphanText" : "CHKATTR:EraseOrphanText");
            }
            finally
            {
                if (prevWorkingDb != null)
                {
                    try { HostApplicationServices.WorkingDatabase = prevWorkingDb; } catch { }
                }
                docLock?.Dispose();
            }
        }

        private Database ResolveTargetDatabase()
        {
            if (_targetDatabase != null)
                return _targetDatabase;
            foreach (var rec in _records)
            {
                if (!rec.EntityId.IsNull && rec.EntityId.Database != null)
                    return rec.EntityId.Database;
            }
            try { return AcadApp.DocumentManager?.MdiActiveDocument?.Database; } catch { return null; }
        }
    }

    /// <summary>
    /// 可逆的“规划异常管线一键移入标准规划图层并设为随层 ByLayer”复合操作（支持单条与批量，完整支持 Ctrl+Z / Ctrl+Y）。
    /// 适用场景：
    /// 1. 误放至 0{专业}-* 维护图层且无已入库标记的规划管线（如 1A3/10D/10F）；
    /// 2. 位于非标准专业名称图层（如 3-污水管-新建）的管线；
    /// 3. 位于标准规划图层但颜色覆盖不一致（如绿色 ACI=3）的管线（移入同图层即等价于规范颜色为随层 ByLayer）。
    /// </summary>
    public class MoveEntitiesToPlanLayerOperation : IUserOperation
    {
        private sealed class MoveRecord
        {
            public ObjectId EntityId { get; set; }
            public CheckIssueItem BeforeSnapshot { get; set; }
            public bool HasCapturedOriginal { get; set; }
            public ObjectId OriginalLayerId { get; set; }
            public string OriginalLayerName { get; set; }
            public Color OriginalColor { get; set; }
        }

        private readonly List<MoveRecord> _records;
        private readonly string _targetLayerName;
        private readonly bool _isPureColorFix;
        private readonly Action<List<(ObjectId EntityId, CheckIssueItem Snapshot)>, bool> _onBatchStateRestoredOrChanged;
        private readonly Database _targetDatabase;

        public string Description { get; }
        public bool TouchesCadDatabase => true;
        public ObjectId TargetObjectId => _records.Count > 0 ? _records[0].EntityId : ObjectId.Null;
        public string TargetLayerName => _targetLayerName;

        public MoveEntitiesToPlanLayerOperation(
            IEnumerable<(ObjectId EntityId, CheckIssueItem BeforeSnapshot)> items,
            string targetLayerName,
            bool isPureColorFix = false,
            Action<List<(ObjectId EntityId, CheckIssueItem Snapshot)>, bool> onBatchStateRestoredOrChanged = null,
            Database targetDatabase = null)
        {
            _records = new List<MoveRecord>();
            if (items != null)
            {
                var seen = new HashSet<ObjectId>();
                foreach (var item in items)
                {
                    if (!item.EntityId.IsNull && seen.Add(item.EntityId))
                    {
                        _records.Add(new MoveRecord
                        {
                            EntityId = item.EntityId,
                            BeforeSnapshot = item.BeforeSnapshot?.CloneSnapshot()
                        });
                    }
                }
            }

            _targetLayerName = (targetLayerName ?? string.Empty).Trim();
            _isPureColorFix = isPureColorFix;
            _onBatchStateRestoredOrChanged = onBatchStateRestoredOrChanged;
            _targetDatabase = targetDatabase;

            if (_records.Count == 1)
            {
                string handle = _records[0].EntityId.IsValid ? _records[0].EntityId.Handle.ToString() : "NULL";
                Description = _isPureColorFix
                    ? $"修正管线 [{handle}] 颜色为随层 ({_targetLayerName})"
                    : $"将管线 [{handle}] 移入图层 [{_targetLayerName}]";
            }
            else
            {
                Description = _isPureColorFix
                    ? $"批量修正 {_records.Count} 条管线颜色为随层 ({_targetLayerName})"
                    : $"批量将 {_records.Count} 条管线移入图层 [{_targetLayerName}]";
            }
        }

        public void Execute()
        {
            if (_records.Count == 0 || string.IsNullOrWhiteSpace(_targetLayerName))
                return;

            Database db = ResolveTargetDatabase();
            if (db == null)
                return;

            Document matchingDoc = FindMatchingOpenDocument(db);
            DocumentLock docLock = WorkbenchXrefManager.AcquireDocumentLockIfNeeded(db);
            Database prevWorkingDb = HostApplicationServices.WorkingDatabase;

            try
            {
                if (prevWorkingDb != db)
                {
                    HostApplicationServices.WorkingDatabase = db;
                }

                var afterList = new List<(ObjectId EntityId, CheckIssueItem Snapshot)>(_records.Count);

                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    ObjectId targetLayerId = EnsurePlanLayerExists(db, tr, _targetLayerName);

                    foreach (MoveRecord rec in _records)
                    {
                        if (rec.EntityId.IsNull || !rec.EntityId.IsValid || rec.EntityId.IsErased)
                            continue;

                        if (!(tr.GetObject(rec.EntityId, OpenMode.ForWrite, false) is Entity ent))
                            continue;

                        if (!rec.HasCapturedOriginal)
                        {
                            rec.OriginalLayerId = ent.LayerId;
                            rec.OriginalLayerName = ent.Layer ?? string.Empty;
                            rec.OriginalColor = ent.Color;
                            rec.HasCapturedOriginal = true;
                        }

                        bool sameLayer = string.Equals(rec.OriginalLayerName, _targetLayerName, StringComparison.OrdinalIgnoreCase);
                        ent.LayerId = targetLayerId;
                        ent.Color = Color.FromColorIndex(ColorMethod.ByLayer, 256);

                        CheckIssueItem afterSnap = rec.BeforeSnapshot?.CloneSnapshot();
                        if (afterSnap != null)
                        {
                            afterSnap.Status = IssueReviewStatus.Resolved;
                            afterSnap.LayerName = _targetLayerName;
                            afterSnap.Description = sameLayer
                                ? $"已修复：管线颜色已修正为随层 ByLayer（图层 [{_targetLayerName}]）"
                                : $"已修复：管线已移入标准图层 [{_targetLayerName}] 且颜色已设为随层 ByLayer";
                            afterSnap.Remark = sameLayer
                                ? "颜色已修正为随层 ByLayer（已修复）"
                                : $"已移入 [{_targetLayerName}]（已修复）";
                            afterSnap.PossibleMatches?.Clear();
                        }

                        afterList.Add((rec.EntityId, afterSnap));
                    }

                    tr.Commit();
                }

                RefreshPlanDatasetContext(db);
                _onBatchStateRestoredOrChanged?.Invoke(afterList, false);
            }
            finally
            {
                if (prevWorkingDb != null)
                {
                    try { HostApplicationServices.WorkingDatabase = prevWorkingDb; } catch { }
                }
                docLock?.Dispose();
            }
        }

        public void Undo()
        {
            if (_records.Count == 0)
                return;

            Database db = ResolveTargetDatabase();
            if (db == null)
                return;

            Document matchingDoc = FindMatchingOpenDocument(db);
            DocumentLock docLock = WorkbenchXrefManager.AcquireDocumentLockIfNeeded(db);
            Database prevWorkingDb = HostApplicationServices.WorkingDatabase;

            try
            {
                if (prevWorkingDb != db)
                {
                    HostApplicationServices.WorkingDatabase = db;
                }

                var beforeList = new List<(ObjectId EntityId, CheckIssueItem Snapshot)>(_records.Count);

                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    LayerTable lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);

                    foreach (MoveRecord rec in _records)
                    {
                        if (!rec.HasCapturedOriginal)
                            continue;

                        if (!rec.EntityId.IsNull && rec.EntityId.IsValid && !rec.EntityId.IsErased &&
                            tr.GetObject(rec.EntityId, OpenMode.ForWrite, false) is Entity ent)
                        {
                            if (!rec.OriginalLayerId.IsNull && rec.OriginalLayerId.IsValid && !rec.OriginalLayerId.IsErased)
                            {
                                ent.LayerId = rec.OriginalLayerId;
                            }
                            else if (!string.IsNullOrWhiteSpace(rec.OriginalLayerName) && lt.Has(rec.OriginalLayerName))
                            {
                                ent.LayerId = lt[rec.OriginalLayerName];
                            }

                            if (rec.OriginalColor != null)
                            {
                                ent.Color = rec.OriginalColor;
                            }
                        }

                        beforeList.Add((rec.EntityId, rec.BeforeSnapshot?.CloneSnapshot()));
                    }

                    tr.Commit();
                }

                RefreshPlanDatasetContext(db);
                _onBatchStateRestoredOrChanged?.Invoke(beforeList, true);
            }
            finally
            {
                if (prevWorkingDb != null)
                {
                    try { HostApplicationServices.WorkingDatabase = prevWorkingDb; } catch { }
                }
                docLock?.Dispose();
            }
        }

        private static ObjectId EnsurePlanLayerExists(Database db, Transaction tr, string layerName)
        {
            LayerTable lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            if (lt.Has(layerName))
                return lt[layerName];

            short standardAci = 7;
            var categories = CadConfig.PlanningData?.Categories;
            if (categories != null)
            {
                foreach (var cat in categories)
                {
                    if (cat?.PipeLayers != null &&
                        cat.PipeLayers.Any(l => string.Equals(l?.Trim(), layerName, StringComparison.OrdinalIgnoreCase)))
                    {
                        if (cat.ColorAci > 0 && cat.ColorAci <= 255)
                            standardAci = cat.ColorAci;
                        break;
                    }
                }
            }

            lt.UpgradeOpen();
            var ltr = new LayerTableRecord
            {
                Name = layerName,
                Color = Color.FromColorIndex(ColorMethod.ByAci, standardAci)
            };
            ObjectId layerId = lt.Add(ltr);
            tr.AddNewlyCreatedDBObject(ltr, true);
            return layerId;
        }

        private static void RefreshPlanDatasetContext(Database db)
        {
            try
            {
                var session = DocumentSessionManager.GetOrCreateSession(db);
                if (session?.DatasetContext == null)
                    return;

                var svc = new PlanDataCheckService(db) { SuppressBlockingDialog = true };
                svc.InspectPlanningData(CadConfig.PlanningData, session.DatasetContext);
            }
            catch
            {
                // Non-fatal: dataset context will rebuild on next check if needed
            }
        }

        private Database ResolveTargetDatabase()
        {
            if (_targetDatabase != null)
                return _targetDatabase;
            foreach (var rec in _records)
            {
                if (!rec.EntityId.IsNull && rec.EntityId.Database != null)
                    return rec.EntityId.Database;
            }
            try { return AcadApp.DocumentManager?.MdiActiveDocument?.Database; } catch { return null; }
        }

        private static Document FindMatchingOpenDocument(Database db)
        {
            if (db == null)
                return null;
            try
            {
                DocumentCollection docs = AcadApp.DocumentManager;
                if (docs == null) return null;
                foreach (Document d in docs)
                {
                    if (d?.Database != null && d.Database.UnmanagedObject == db.UnmanagedObject)
                        return d;
                }
            }
            catch { }
            return null;
        }
    }

    /// <summary>
    /// 可逆的“删除异常/残留/退化图元”复合操作（支持单条与批量，完整支持 Ctrl+Z 恢复未删除状态 / Ctrl+Y 重新删除）。
    /// </summary>
    public class ErasePlanEntitiesOperation : IUserOperation
    {
        private sealed class EraseRecord
        {
            public ObjectId EntityId { get; set; }
            public CheckIssueItem BeforeSnapshot { get; set; }
            public bool WasErasedByOp { get; set; }
        }

        private readonly List<EraseRecord> _records;
        private readonly Action<List<(ObjectId EntityId, CheckIssueItem Snapshot)>, bool> _onBatchStateRestoredOrChanged;
        private readonly Database _targetDatabase;

        public string Description { get; }
        public bool TouchesCadDatabase => true;
        public ObjectId TargetObjectId => _records.Count > 0 ? _records[0].EntityId : ObjectId.Null;

        public ErasePlanEntitiesOperation(
            IEnumerable<(ObjectId EntityId, CheckIssueItem BeforeSnapshot)> items,
            Action<List<(ObjectId EntityId, CheckIssueItem Snapshot)>, bool> onBatchStateRestoredOrChanged = null,
            Database targetDatabase = null)
        {
            _records = new List<EraseRecord>();
            if (items != null)
            {
                var seen = new HashSet<ObjectId>();
                foreach (var item in items)
                {
                    if (!item.EntityId.IsNull && seen.Add(item.EntityId))
                    {
                        _records.Add(new EraseRecord
                        {
                            EntityId = item.EntityId,
                            BeforeSnapshot = item.BeforeSnapshot?.CloneSnapshot()
                        });
                    }
                }
            }

            _onBatchStateRestoredOrChanged = onBatchStateRestoredOrChanged;
            _targetDatabase = targetDatabase;

            if (_records.Count == 1)
            {
                string handle = _records[0].EntityId.IsValid ? _records[0].EntityId.Handle.ToString() : "NULL";
                Description = $"删除异常图元 [{handle}]";
            }
            else
            {
                Description = $"批量删除 {_records.Count} 个异常图元";
            }
        }

        public void Execute()
        {
            if (_records.Count == 0)
                return;

            Database db = ResolveTargetDatabase();
            if (db == null)
                return;

            Document matchingDoc = FindMatchingOpenDocument(db);
            DocumentLock docLock = WorkbenchXrefManager.AcquireDocumentLockIfNeeded(db);
            Database prevWorkingDb = HostApplicationServices.WorkingDatabase;

            try
            {
                if (prevWorkingDb != db)
                {
                    HostApplicationServices.WorkingDatabase = db;
                }

                try
                {
                    matchingDoc?.Editor?.SetImpliedSelection(Array.Empty<ObjectId>());
                }
                catch { }

                var afterList = new List<(ObjectId EntityId, CheckIssueItem Snapshot)>(_records.Count);

                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    foreach (EraseRecord rec in _records)
                    {
                        if (rec.EntityId.IsNull || !rec.EntityId.IsValid)
                            continue;

                        if (!rec.EntityId.IsErased &&
                            tr.GetObject(rec.EntityId, OpenMode.ForWrite, false) is Entity ent &&
                            !ent.IsErased)
                        {
                            ent.Erase(true);
                            rec.WasErasedByOp = true;
                        }

                        CheckIssueItem afterSnap = rec.BeforeSnapshot?.CloneSnapshot();
                        if (afterSnap != null)
                        {
                            afterSnap.Status = IssueReviewStatus.Resolved;
                            afterSnap.Description = "已修复：异常/残留图元已删除清理";
                            afterSnap.Remark = "图元已删除（已修复）";
                            afterSnap.PossibleMatches?.Clear();
                        }

                        afterList.Add((rec.EntityId, afterSnap));
                    }

                    tr.Commit();
                }

                _onBatchStateRestoredOrChanged?.Invoke(afterList, false);
            }
            finally
            {
                if (prevWorkingDb != null)
                {
                    try { HostApplicationServices.WorkingDatabase = prevWorkingDb; } catch { }
                }
                docLock?.Dispose();
            }
        }

        public void Undo()
        {
            if (_records.Count == 0)
                return;

            Database db = ResolveTargetDatabase();
            if (db == null)
                return;

            Document matchingDoc = FindMatchingOpenDocument(db);
            DocumentLock docLock = WorkbenchXrefManager.AcquireDocumentLockIfNeeded(db);
            Database prevWorkingDb = HostApplicationServices.WorkingDatabase;

            try
            {
                if (prevWorkingDb != db)
                {
                    HostApplicationServices.WorkingDatabase = db;
                }

                var beforeList = new List<(ObjectId EntityId, CheckIssueItem Snapshot)>(_records.Count);

                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    foreach (EraseRecord rec in _records)
                    {
                        if (rec.WasErasedByOp && !rec.EntityId.IsNull && rec.EntityId.IsValid)
                        {
                            if (tr.GetObject(rec.EntityId, OpenMode.ForWrite, true) is Entity ent && ent.IsErased)
                            {
                                ent.Erase(false);
                            }
                        }

                        beforeList.Add((rec.EntityId, rec.BeforeSnapshot?.CloneSnapshot()));
                    }

                    tr.Commit();
                }

                _onBatchStateRestoredOrChanged?.Invoke(beforeList, true);
            }
            finally
            {
                if (prevWorkingDb != null)
                {
                    try { HostApplicationServices.WorkingDatabase = prevWorkingDb; } catch { }
                }
                docLock?.Dispose();
            }
        }

        private Database ResolveTargetDatabase()
        {
            if (_targetDatabase != null)
                return _targetDatabase;
            foreach (var rec in _records)
            {
                if (!rec.EntityId.IsNull && rec.EntityId.Database != null)
                    return rec.EntityId.Database;
            }
            try { return AcadApp.DocumentManager?.MdiActiveDocument?.Database; } catch { return null; }
        }

        private static Document FindMatchingOpenDocument(Database db)
        {
            if (db == null)
                return null;
            try
            {
                DocumentCollection docs = AcadApp.DocumentManager;
                if (docs == null) return null;
                foreach (Document d in docs)
                {
                    if (d?.Database != null && d.Database.UnmanagedObject == db.UnmanagedObject)
                        return d;
                }
            }
            catch { }
            return null;
        }
    }

    /// <summary>
    /// 可逆的“同步更新已入库管线管长基准与关联 ws 属性块 LEN 字段（CHKQUAL 5.3）”复合操作（支持单条与批量）：
    /// 1. 读取目标管线当前几何长度，同步更新关联 ws 属性块 LEN 属性与管线 PIPE_MAINT_ROLE.CommittedLengthMeters；
    /// 2. 同步刷新当前会话的 InitialPlanLengthsByHandle 与已执行回执基准，重跑 CHKQUAL 立即消除长度漂移告警；
    /// 3. Undo 时完整恢复原 ws 属性块 LEN、原 PIPE_MAINT_ROLE XData 与会话基准，完整融入 AutoCAD 原生 Ctrl+Z / Ctrl+Y。
    /// </summary>
    public class SyncQualityPipeLengthOperation : IUserOperation
    {
        private sealed class LengthSyncRecord
        {
            public ObjectId PipeId { get; set; }
            public ObjectId BlockId { get; set; }
            public string PipeHandle { get; set; } = string.Empty;
            public CheckIssueItem BeforeSnapshot { get; set; }
            public bool HasCaptured { get; set; }
            public bool HasBlockLenAttr { get; set; }
            public string PreviousBlockLenText { get; set; } = string.Empty;
            public SourceRoleRecord PreviousRoleRecord { get; set; }
            public bool HadSessionInitialLen { get; set; }
            public double PreviousSessionInitialLen { get; set; }
            public List<(MaintenanceExecutionReceipt Receipt, double PrevLenAfter, string PrevWrittenLen, bool HadWrittenLen)> PreviousReceipts { get; } =
                new List<(MaintenanceExecutionReceipt, double, string, bool)>();
            public double SyncedLengthMeters { get; set; }
            public bool LastApplied { get; set; }
        }

        private readonly List<LengthSyncRecord> _records;
        private readonly Action<List<(ObjectId PipeId, CheckIssueItem Snapshot)>, bool> _onBatchStateRestoredOrChanged;
        private readonly Database _targetDatabase;

        public string Description { get; }
        public bool TouchesCadDatabase => true;
        public ObjectId TargetObjectId => _records.Count > 0 ? _records[0].PipeId : ObjectId.Null;
        public int LastSyncedCount => _records.Count(r => r.LastApplied);

        public SyncQualityPipeLengthOperation(
            IEnumerable<(ObjectId PipeId, ObjectId BlockId, CheckIssueItem BeforeSnapshot)> items,
            Action<List<(ObjectId PipeId, CheckIssueItem Snapshot)>, bool> onBatchStateRestoredOrChanged = null,
            Database targetDatabase = null)
        {
            _records = new List<LengthSyncRecord>();
            if (items != null)
            {
                var seen = new HashSet<ObjectId>();
                foreach (var item in items)
                {
                    if (!item.PipeId.IsNull && seen.Add(item.PipeId))
                    {
                        string handle = item.BeforeSnapshot?.TargetHandle;
                        if (string.IsNullOrWhiteSpace(handle) && item.PipeId.IsValid)
                            handle = item.PipeId.Handle.ToString();
                        _records.Add(new LengthSyncRecord
                        {
                            PipeId = item.PipeId,
                            BlockId = item.BlockId,
                            PipeHandle = handle ?? string.Empty,
                            BeforeSnapshot = item.BeforeSnapshot?.CloneSnapshot()
                        });
                    }
                }
            }

            _onBatchStateRestoredOrChanged = onBatchStateRestoredOrChanged;
            _targetDatabase = targetDatabase;

            Description = _records.Count == 1
                ? $"同步更新管线 [{_records[0].PipeHandle}] 管长与 ws 属性块 LEN"
                : $"批量同步更新 {_records.Count} 条管线管长与 ws 属性块 LEN";
        }

        public void Execute()
        {
            Apply(isUndo: false);
        }

        public void Undo()
        {
            Apply(isUndo: true);
        }

        private void Apply(bool isUndo)
        {
            if (_records.Count == 0)
                return;

            Database db = ResolveTargetDatabase();
            if (db == null)
                return;

            Document activeDoc = null;
            try { activeDoc = AcadApp.DocumentManager?.MdiActiveDocument; } catch { activeDoc = null; }
            bool isActiveDoc = activeDoc != null && !activeDoc.IsDisposed && WorkbenchXrefManager.IsSameDatabase(activeDoc.Database, db);

            DocumentLock docLock = WorkbenchXrefManager.AcquireDocumentLockIfNeeded(db);
            Database prevWorkingDb = HostApplicationServices.WorkingDatabase;
            var resultList = new List<(ObjectId PipeId, CheckIssueItem Snapshot)>(_records.Count);
            var affectedHandles = new List<string>(_records.Count);

            try
            {
                if (prevWorkingDb != db)
                {
                    HostApplicationServices.WorkingDatabase = db;
                }

                var session = DocumentSessionManager.TryGetSession(db);

                using (process_pipeline.Utils.PaletteRefreshManager.SuppressEventsScope())
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    foreach (LengthSyncRecord rec in _records)
                    {
                        rec.LastApplied = false;
                        if (rec.PipeId.IsNull || !rec.PipeId.IsValid || rec.PipeId.IsErased)
                            continue;

                        if (!(tr.GetObject(rec.PipeId, OpenMode.ForWrite, false) is Curve cv) || cv.IsErased)
                            continue;

                        double currentLen;
                        try
                        {
                            currentLen = Math.Abs(cv.GetDistanceAtParameter(cv.EndParam) - cv.GetDistanceAtParameter(cv.StartParam));
                        }
                        catch
                        {
                            continue;
                        }
                        if (currentLen <= 1e-3)
                            continue;

                        if (string.IsNullOrWhiteSpace(rec.PipeHandle))
                            rec.PipeHandle = cv.Handle.ToString();

                        string formattedLen = currentLen.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);

                        if (!isUndo)
                        {
                            if (!rec.HasCaptured)
                            {
                                rec.PreviousRoleRecord = SourceRoleRegistry.ReadRoleFromXData(cv)?.Clone();

                                if (session != null)
                                {
                                    if (session.InitialPlanLengthsByHandle.TryGetValue(rec.PipeHandle, out double prevInitLen))
                                    {
                                        rec.HadSessionInitialLen = true;
                                        rec.PreviousSessionInitialLen = prevInitLen;
                                    }

                                    foreach (var receipt in session.ExecutedMaintenanceReceipts)
                                    {
                                        if (receipt != null &&
                                            string.Equals(receipt.PlanAHandle, rec.PipeHandle, StringComparison.OrdinalIgnoreCase))
                                        {
                                            string prevW = string.Empty;
                                            bool hadW = receipt.WrittenPlanAAttributes != null &&
                                                        receipt.WrittenPlanAAttributes.TryGetValue("LEN", out prevW);
                                            rec.PreviousReceipts.Add((receipt, receipt.PlanALengthAfter, hadW ? prevW : string.Empty, hadW));
                                        }
                                    }
                                }

                                if (!rec.BlockId.IsNull && rec.BlockId.IsValid && !rec.BlockId.IsErased &&
                                    tr.GetObject(rec.BlockId, OpenMode.ForRead, false) is BlockReference brRead &&
                                    !brRead.IsErased && brRead.AttributeCollection != null)
                                {
                                    foreach (ObjectId attId in brRead.AttributeCollection)
                                    {
                                        if (attId.IsNull || attId.IsErased) continue;
                                        if (tr.GetObject(attId, OpenMode.ForRead, false) is AttributeReference arRead &&
                                            string.Equals(arRead.Tag?.Trim(), "LEN", StringComparison.OrdinalIgnoreCase))
                                        {
                                            rec.HasBlockLenAttr = true;
                                            rec.PreviousBlockLenText = arRead.TextString ?? string.Empty;
                                            break;
                                        }
                                    }
                                }

                                rec.HasCaptured = true;
                            }

                            // 1. 同步更新关联 ws 属性块 LEN 字段
                            if (!rec.BlockId.IsNull && rec.BlockId.IsValid && !rec.BlockId.IsErased &&
                                tr.GetObject(rec.BlockId, OpenMode.ForRead, false) is BlockReference br &&
                                !br.IsErased && br.AttributeCollection != null)
                            {
                                foreach (ObjectId attId in br.AttributeCollection)
                                {
                                    if (attId.IsNull || attId.IsErased) continue;
                                    if (tr.GetObject(attId, OpenMode.ForRead, false) is AttributeReference ar &&
                                        string.Equals(ar.Tag?.Trim(), "LEN", StringComparison.OrdinalIgnoreCase))
                                    {
                                        ar.UpgradeOpen();
                                        ar.TextString = formattedLen;
                                        ar.RecordGraphicsModified(true);
                                        break;
                                    }
                                }
                            }

                            // 2. 同步更新管线 PIPE_MAINT_ROLE XData 的入库锁定长度基准
                            if (rec.PreviousRoleRecord != null)
                            {
                                SourceRoleRecord updatedRole = rec.PreviousRoleRecord.Clone();
                                updatedRole.CommittedLengthMeters = currentLen;
                                SourceRoleRegistry.WriteRoleToXData(db, tr, cv, updatedRole);
                            }

                            // 3. 同步更新当前会话长度追踪与执行回执
                            if (session != null)
                            {
                                session.InitialPlanLengthsByHandle[rec.PipeHandle] = currentLen;
                            }
                            foreach (var rEntry in rec.PreviousReceipts)
                            {
                                rEntry.Receipt.PlanALengthAfter = currentLen;
                                if (rEntry.Receipt.WrittenPlanAAttributes != null)
                                {
                                    rEntry.Receipt.WrittenPlanAAttributes["LEN"] = formattedLen;
                                }
                            }

                            rec.SyncedLengthMeters = currentLen;
                            rec.LastApplied = true;
                            affectedHandles.Add(rec.PipeHandle);

                            CheckIssueItem afterSnap = rec.BeforeSnapshot?.CloneSnapshot();
                            if (afterSnap != null)
                            {
                                afterSnap.Status = IssueReviewStatus.Resolved;
                                afterSnap.Description = rec.HasBlockLenAttr
                                    ? $"已同步更新管长基准及 ws 属性块 LEN={formattedLen}m"
                                    : $"已同步更新已入库管线管长基准为 {formattedLen}m";
                                afterSnap.Remark = $"{afterSnap.Description}（已修复，可按 Ctrl+Z 撤销）";
                            }
                            resultList.Add((rec.PipeId, afterSnap));
                        }
                        else
                        {
                            // 1. 还原关联 ws 属性块 LEN 字段
                            if (rec.HasBlockLenAttr &&
                                !rec.BlockId.IsNull && rec.BlockId.IsValid && !rec.BlockId.IsErased &&
                                tr.GetObject(rec.BlockId, OpenMode.ForRead, false) is BlockReference br &&
                                !br.IsErased && br.AttributeCollection != null)
                            {
                                foreach (ObjectId attId in br.AttributeCollection)
                                {
                                    if (attId.IsNull || attId.IsErased) continue;
                                    if (tr.GetObject(attId, OpenMode.ForRead, false) is AttributeReference ar &&
                                        string.Equals(ar.Tag?.Trim(), "LEN", StringComparison.OrdinalIgnoreCase))
                                    {
                                        ar.UpgradeOpen();
                                        ar.TextString = rec.PreviousBlockLenText ?? string.Empty;
                                        ar.RecordGraphicsModified(true);
                                        break;
                                    }
                                }
                            }

                            // 2. 还原 PIPE_MAINT_ROLE XData 基准长度
                            if (rec.PreviousRoleRecord != null)
                            {
                                SourceRoleRegistry.WriteRoleToXData(db, tr, cv, rec.PreviousRoleRecord.Clone());
                            }

                            // 3. 还原会话长度基准与回执
                            if (session != null)
                            {
                                if (rec.HadSessionInitialLen)
                                    session.InitialPlanLengthsByHandle[rec.PipeHandle] = rec.PreviousSessionInitialLen;
                                else
                                    session.InitialPlanLengthsByHandle.Remove(rec.PipeHandle);
                            }
                            foreach (var rEntry in rec.PreviousReceipts)
                            {
                                rEntry.Receipt.PlanALengthAfter = rEntry.PrevLenAfter;
                                if (rEntry.Receipt.WrittenPlanAAttributes != null)
                                {
                                    if (rEntry.HadWrittenLen)
                                        rEntry.Receipt.WrittenPlanAAttributes["LEN"] = rEntry.PrevWrittenLen;
                                    else
                                        rEntry.Receipt.WrittenPlanAAttributes.Remove("LEN");
                                }
                            }

                            rec.LastApplied = true;
                            affectedHandles.Add(rec.PipeHandle);
                            resultList.Add((rec.PipeId, rec.BeforeSnapshot?.CloneSnapshot()));
                        }
                    }

                    tr.Commit();
                }

                if (isActiveDoc && affectedHandles.Count > 0)
                {
                    try
                    {
                        db.TransactionManager?.QueueForGraphicsFlush();
                        activeDoc.TransactionManager?.FlushGraphics();
                        activeDoc.Editor?.UpdateScreen();
                    }
                    catch { }
                }

                _onBatchStateRestoredOrChanged?.Invoke(resultList, isUndo);
                if (affectedHandles.Count > 0)
                {
                    DocumentSessionManager.RaiseSessionDataChanged(
                        db,
                        isUndo ? "CHKQUAL:UndoSyncLength" : "CHKQUAL:SyncLength",
                        affectedPipeHandles: affectedHandles,
                        isStructuralChange: false);
                }
            }
            finally
            {
                if (prevWorkingDb != null)
                {
                    try { HostApplicationServices.WorkingDatabase = prevWorkingDb; } catch { }
                }
                docLock?.Dispose();
            }
        }

        private Database ResolveTargetDatabase()
        {
            if (_targetDatabase != null)
                return _targetDatabase;
            foreach (var rec in _records)
            {
                if (!rec.PipeId.IsNull && rec.PipeId.Database != null)
                    return rec.PipeId.Database;
            }
            try { return AcadApp.DocumentManager?.MdiActiveDocument?.Database; } catch { return null; }
        }
    }
}
