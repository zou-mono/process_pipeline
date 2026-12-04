using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using process_pipeline.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using AcadDb = Autodesk.AutoCAD.DatabaseServices;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;
using System.IO;
using System.Reflection;
using Autodesk.AutoCAD.Geometry;
using process_pipeline.Forms;
using process_pipeline.Commands;
using process_pipeline.Geometry;

namespace process_pipeline.Utils
{
    public class Database 
    {
        private Document Doc => AcadApp.DocumentManager?.MdiActiveDocument;
        private AcadDb.Database Db => Doc?.Database ?? HostApplicationServices.WorkingDatabase;

        public ObjectId EnsureAuxLayer(string layerName)
        {
            AcadDb.Database db = Db;
            if (db == null || db.IsDisposed || string.IsNullOrWhiteSpace(layerName))
                return ObjectId.Null;

            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                LayerTable lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForWrite);

                if (lt.Has(layerName))
                {
                    return lt[layerName];
                }

                // 创建新图层
                LayerTableRecord ltr = new LayerTableRecord();
                ltr.Name = layerName;
                ltr.Color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(ColorMethod.ByAci, 1); // 红色（可改）
                ltr.IsLocked = false;
                ltr.IsOff = false;
                ltr.IsFrozen = false;

                ObjectId layerId = lt.Add(ltr);
                tr.AddNewlyCreatedDBObject(ltr, true);

                tr.Commit();

                return layerId;
            }
        }    
    }

    /// <summary>
    /// 面板增量刷新调度器（Commit 3.3）。
    /// 
    /// 架构设计说明：
    /// 1. 彻底解耦业务规则硬编码：
    ///    原有的 RecordIfTargetObject 直接硬编码了 PipeLayers、ArrowLayers、FlowArrowService.ArrowToPipes
    ///    以及 1.5 倍缓冲区的全图空间遍历逻辑。
    ///    现在改为从当前文档会话（DocumentCheckSession.ActiveRule）获取 ICheckRule 实例，
    ///    通过 rule.GetAffectedTargetIds(obj) 统一计算受影响的管线 ID 集合，符合开闭原则（OCP）。
    /// 2. 增强多文档监听安全性：
    ///    StartListening 前先执行解绑，防止重复订阅导致单次图元修改触发多次重算。
    /// </summary>
    public class PaletteRefreshManager
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();
        // 用来存储发生变化的特定受影响目标管线 ID（HashSet 自动去重）
        private static HashSet<ObjectId> _changedObjectIds = new HashSet<ObjectId>();
        // 按每项已激活核查规则（RuleId）分别记录各自受影响的 ObjectId 集合，避免单图元修改连带触发无关规则全量重算
        private static Dictionary<string, HashSet<ObjectId>> _changedObjectIdsByRuleId =
            new Dictionary<string, HashSet<ObjectId>>(StringComparer.OrdinalIgnoreCase);
        // 标记用户在 CAD 原生 LAYER 管理器中手动开关/冻结了 REF_*|* 外部参照图层，用于在 Idle 时同步刷新工具栏 [参考底图] 按钮状态
        private static bool _xrefLayerStateChanged = false;
        // 延迟至 Application.Idle 再桥接执行的 CAD 原生 U/UNDO/REDO/MREDO 命令名及目标库，避免在 CommandEnded 反应器内直接改动数据库
        private static string _pendingCadUndoRedoCmd;
        private static AcadDb.Database _pendingCadUndoRedoDb;
        private static int _suppressEventDepth = 0;
        private Document _currentDoc;
        private AcadDb.Database _currentDb;
        private ICheckRule _activeRule;
        private bool _isListening;

        /// <summary>
        /// 当前是否正在监听指定文档的数据库与命令事件（避免面板隐藏期间切图导致漏挂监听，BUG-18）。
        /// </summary>
        public bool IsListeningFor(Document doc)
        {
            return _isListening &&
                   doc != null &&
                   _currentDoc != null &&
                   doc.Database != null &&
                   _currentDb != null &&
                   Core.Maintenance.WorkbenchXrefManager.IsSameDatabase(doc.Database, _currentDb);
        }

        /// <summary>
        /// 当前是否处于内部批量事务事件抑制作用域中。
        /// </summary>
        public static bool IsEventsSuppressed => _suppressEventDepth > 0;

        /// <summary>
        /// 在插件内部执行批量事务（如批量绑定 Group 与 XData、批量翻转管线）期间暂时抑制 Db_ObjectChanged / Db_ObjectErased 事件重入，
        /// 防止在未提交的 AppTransaction 中对半初始化的 Group/Entity 调用 GetAllEntityIds 或开启嵌套事务导致 AccessViolationException。
        /// </summary>
        public static IDisposable SuppressEventsScope()
        {
            _suppressEventDepth++;
            return new EventSuppressionToken();
        }

        private sealed class EventSuppressionToken : IDisposable
        {
            private bool _disposed;
            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                if (_suppressEventDepth > 0)
                {
                    _suppressEventDepth--;
                }
            }
        }

        // 当 PaletteSet 打开或切换文档时，调用此方法开始监听
        public void StartListening(Document doc)
        {
            if (doc == null) return;

            StopListening(_currentDoc ?? doc);

            _currentDoc = doc;
            _currentDb = doc.Database;
            var session = DocumentSessionManager.GetOrCreateSession(_currentDb);
            _activeRule = session?.ActiveRule;

            _changedObjectIds = new HashSet<ObjectId>();
        
            // 1. 监听底层数据库的增、删、改
            if (_currentDb != null)
            {
                _currentDb.ObjectAppended += Db_ObjectChanged;
                _currentDb.ObjectModified += Db_ObjectChanged;
                _currentDb.ObjectErased += Db_ObjectErased;
            }

            // 2. 监听命令结束与命令取消（如 TEXTEDIT 双击改字后按 ESC 退出会触发 CommandCancelled 而非 CommandEnded，BUG-18）
            doc.CommandEnded += Doc_CommandEnded;
            doc.CommandCancelled += Doc_CommandEnded;
            _isListening = true;
        }

        // 当 PaletteSet 关闭或切换文档时，注销事件，防止内存泄漏
        public void StopListening(Document doc)
        {
            _isListening = false;
            if (_currentDb != null)
            {
                try
                {
                    _currentDb.ObjectAppended -= Db_ObjectChanged;
                    _currentDb.ObjectModified -= Db_ObjectChanged;
                    _currentDb.ObjectErased -= Db_ObjectErased;
                }
                catch
                {
                }
                _currentDb = null;
            }
            var targetDoc = _currentDoc ?? doc;
            if (targetDoc != null)
            {
                try
                {
                    targetDoc.CommandEnded -= Doc_CommandEnded;
                    targetDoc.CommandCancelled -= Doc_CommandEnded;
                }
                catch
                {
                }
            }
            if (doc != null && !Equals(doc, targetDoc))
            {
                try
                {
                    doc.CommandEnded -= Doc_CommandEnded;
                    doc.CommandCancelled -= Doc_CommandEnded;
                }
                catch
                {
                }
            }
            _currentDoc = null;
            _changedObjectIds?.Clear();
            _changedObjectIdsByRuleId?.Clear();
            _xrefLayerStateChanged = false;
            _pendingCadUndoRedoCmd = null;
            _pendingCadUndoRedoDb = null;
            try { Application.Idle -= SafeRefreshPalette_Idle; } catch { }
        }

        // 供人工修复操作（如翻转管线）主动触发增量刷新
        public static void TriggerPaletteRefreshIfNeeded()
        {
            if (_changedObjectIds != null && _changedObjectIds.Count > 0)
            {
                // 先减后加，防止多次点击导致重复订阅 Idle 事件
                Application.Idle -= SafeRefreshPalette_Idle; 
                Application.Idle += SafeRefreshPalette_Idle;
            }
        }

        /// <summary>
        /// 供面板内部已自行管理状态快照的事务操作（如 ReverseCurveOperation 执行与撤销）调用，
        /// 从待刷新队列中移除这些 ObjectId，防止后台 Idle 增量重算覆盖 Undo/Redo 恢复的精确快照。
        /// </summary>
        public static void SuppressIds(IEnumerable<ObjectId> ids)
        {
            if (_changedObjectIds == null || ids == null) return;
            foreach (ObjectId id in ids)
            {
                _changedObjectIds.Remove(id);
                if (_changedObjectIdsByRuleId != null)
                {
                    foreach (var ruleSet in _changedObjectIdsByRuleId.Values)
                    {
                        ruleSet?.Remove(id);
                    }
                }
            }
            if (_changedObjectIds.Count == 0)
            {
                _changedObjectIdsByRuleId?.Clear();
                Application.Idle -= SafeRefreshPalette_Idle;
            }
        }

        // 数据库对象发生变化时的回调（极速执行，严防任何异常穿透回 ObjectARX C++ 反应器）
        private void Db_ObjectChanged(object sender, ObjectEventArgs e)
        {
            if (_suppressEventDepth > 0 || e?.DBObject == null) return;
            try
            {
                if (e.DBObject is LayerTableRecord ltr &&
                    Core.Maintenance.WorkbenchXrefManager.IsXrefDependentLayerName(ltr.Name))
                {
                    _xrefLayerStateChanged = true;
                    Application.Idle -= SafeRefreshPalette_Idle;
                    Application.Idle += SafeRefreshPalette_Idle;
                    return;
                }
                ArrowCacheManager.UpdateArrow(e.DBObject);
                RecordIfTargetObject(e.DBObject);
                ScheduleIdleRefreshForNonCommandEdit();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "PaletteRefreshManager.Db_ObjectChanged 回调执行异常");
            }
        }

        // 处理 删除 和 撤销删除 (ObjectErasedEventArgs)
        private void Db_ObjectErased(object sender, ObjectErasedEventArgs e)
        {
            if (_suppressEventDepth > 0 || e?.DBObject == null) return;
            try
            {
                if (e.Erased)
                {
                    ArrowCacheManager.RemoveArrow(e.DBObject.Id);
                }
                // e.Erased 为 true 表示对象被删除，为 false 表示对象被 UNDO 恢复
                RecordIfTargetObject(e.DBObject);
                ScheduleIdleRefreshForNonCommandEdit();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "PaletteRefreshManager.Db_ObjectErased 回调执行异常");
            }
        }

        /// <summary>
        /// 兼容特性面板（Ctrl+1）、工具栏图层/颜色下拉等不触发 CommandEnded 的原生编辑：
        /// 当当前无命令执行（CommandInProgress 为空）且已捕获到受影响图元时，直接调度 Application.Idle 结算重检（BUG-18）。
        /// </summary>
        private void ScheduleIdleRefreshForNonCommandEdit()
        {
            if (_changedObjectIds == null || _changedObjectIds.Count == 0)
                return;

            try
            {
                Document doc = _currentDoc ?? Application.DocumentManager?.MdiActiveDocument;
                if (doc != null && !doc.IsDisposed && string.IsNullOrEmpty(doc.CommandInProgress))
                {
                    Application.Idle -= SafeRefreshPalette_Idle;
                    Application.Idle += SafeRefreshPalette_Idle;
                }
            }
            catch
            {
                // 忽略文档状态探测异常
            }
        }

        // 委托给当前文档会话的所有已激活 ICheckRule.GetAffectedTargetIds 计算受影响的目标管线 ID，
        // 并在监听到【上版数据】图层或 Group 发生增删改时自动标记 DatasetContext 上版数据缓存失效（Stage 2 Commit 2.3）
        private void RecordIfTargetObject(DBObject obj)
        {
            if (obj == null) return;

            _changedObjectIds = _changedObjectIds ?? new HashSet<ObjectId>();
            _changedObjectIdsByRuleId = _changedObjectIdsByRuleId ??
                                        new Dictionary<string, HashSet<ObjectId>>(StringComparer.OrdinalIgnoreCase);

            var session = DocumentSessionManager.GetOrCreateSession(_currentDb);
            if (session != null)
            {
                if (obj is Group || obj is AttributeReference)
                {
                    session.DatasetContext.InvalidatePreviousData();
                }
                else if (obj is Entity ent && !string.IsNullOrWhiteSpace(ent.Layer))
                {
                    var prevPipeLayers = CadConfig.PreviousData.PipeLayers;
                    var prevAttrLayers = CadConfig.PreviousData.AttributeLayers;
                    bool isPrevPipe = prevPipeLayers != null &&
                                      prevPipeLayers.Any(l => string.Equals(l, ent.Layer, StringComparison.OrdinalIgnoreCase));
                    bool isPrevAttr = prevAttrLayers != null &&
                                      prevAttrLayers.Any(l => string.Equals(l, ent.Layer, StringComparison.OrdinalIgnoreCase));

                    if (isPrevPipe || isPrevAttr)
                    {
                        session.DatasetContext.InvalidatePreviousData();
                    }
                }
            }

            var rulesToQuery = new List<ICheckRule>();
            if (session?.ActiveRules != null && session.ActiveRules.Count > 0)
            {
                rulesToQuery.AddRange(session.ActiveRules.Values.Where(r => r != null));
            }
            else
            {
                var fallbackRule = session?.ActiveRule ?? _activeRule;
                if (fallbackRule != null)
                {
                    rulesToQuery.Add(fallbackRule);
                }
            }

            foreach (ICheckRule rule in rulesToQuery)
            {
                var affected = rule.GetAffectedTargetIds(obj);
                if (affected == null) continue;

                string ruleKey = rule.RuleId ?? string.Empty;
                foreach (ObjectId targetId in affected)
                {
                    if (!targetId.IsNull)
                    {
                        _changedObjectIds.Add(targetId);
                        if (!string.IsNullOrWhiteSpace(ruleKey))
                        {
                            if (!_changedObjectIdsByRuleId.TryGetValue(ruleKey, out HashSet<ObjectId> ruleSet))
                            {
                                ruleSet = new HashSet<ObjectId>();
                                _changedObjectIdsByRuleId[ruleKey] = ruleSet;
                            }
                            ruleSet.Add(targetId);
                        }
                    }
                }
            }

            // 兜底追踪：若变更图元本身已登记在当前会话问题表中（例如用户把问题管线/文字移到了非监控图层如 0 层），
            // 强制将对应规则加入待重检队列，防止跨图层移出后漏检（BUG-18）
            if (session != null && !obj.ObjectId.IsNull)
            {
                var trackedIssues = session.GetIssuesByObjectId(obj.ObjectId);
                if (trackedIssues != null && trackedIssues.Count > 0)
                {
                    foreach (var issue in trackedIssues)
                    {
                        if (issue == null || string.IsNullOrWhiteSpace(issue.RuleId))
                            continue;

                        ObjectId targetId = !issue.TargetObjectId.IsNull ? issue.TargetObjectId : obj.ObjectId;
                        _changedObjectIds.Add(targetId);
                        if (!_changedObjectIdsByRuleId.TryGetValue(issue.RuleId, out HashSet<ObjectId> ruleSet))
                        {
                            ruleSet = new HashSet<ObjectId>();
                            _changedObjectIdsByRuleId[issue.RuleId] = ruleSet;
                        }
                        ruleSet.Add(targetId);
                    }
                }
            }
        }

        // 命令结束时的统一结算（严禁在 CommandEnded 反应器内直接开事务改图，统一推迟至 Application.Idle 执行）
        private void Doc_CommandEnded(object sender, CommandEventArgs e)
        {
            try
            {
                string cmdName = e?.GlobalCommandName?.Trim().TrimStart('_');
                if (!string.IsNullOrWhiteSpace(cmdName) && palCheckPipe.Instance.IsVisible)
                {
                    if (string.Equals(cmdName, "U", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(cmdName, "UNDO", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(cmdName, "REDO", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(cmdName, "MREDO", StringComparison.OrdinalIgnoreCase))
                    {
                        _pendingCadUndoRedoCmd = cmdName;
                        _pendingCadUndoRedoDb = (sender as Document)?.Database ?? _currentDb;
                        Application.Idle -= SafeRefreshPalette_Idle;
                        Application.Idle += SafeRefreshPalette_Idle;
                        return;
                    }
                }

                if (_changedObjectIds != null && _changedObjectIds.Count > 0)
                {
                    Application.Idle -= SafeRefreshPalette_Idle;
                    Application.Idle += SafeRefreshPalette_Idle;
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "PaletteRefreshManager.Doc_CommandEnded 回调执行异常");
            }
        }

        private static void SafeRefreshPalette_Idle(object sender, EventArgs e)
        {
            try { Application.Idle -= SafeRefreshPalette_Idle; } catch { }

            try
            {
                Document doc = Application.DocumentManager?.MdiActiveDocument;
                if (doc == null || doc.IsDisposed || doc.Database == null || doc.Database.IsDisposed)
                {
                    _pendingCadUndoRedoCmd = null;
                    _pendingCadUndoRedoDb = null;
                    return;
                }

                if (!string.IsNullOrWhiteSpace(_pendingCadUndoRedoCmd))
                {
                    string pendingCmd = _pendingCadUndoRedoCmd;
                    AcadDb.Database pendingDb = _pendingCadUndoRedoDb;
                    _pendingCadUndoRedoCmd = null;
                    _pendingCadUndoRedoDb = null;

                    if (palCheckPipe.Instance.IsVisible &&
                        string.IsNullOrEmpty(doc.CommandInProgress) &&
                        (pendingDb == null || Core.Maintenance.WorkbenchXrefManager.IsSameDatabase(pendingDb, doc.Database)))
                    {
                        if (palCheckPipe.Instance.SyncCadUndoRedoCommand(pendingCmd))
                        {
                            _changedObjectIds?.Clear();
                            _changedObjectIdsByRuleId?.Clear();
                            return;
                        }
                    }
                }

                if (_xrefLayerStateChanged)
                {
                    _xrefLayerStateChanged = false;
                    if (palCheckPipe.Instance.IsVisible)
                    {
                        palCheckPipe.Instance.SyncReferenceXrefToolbarState(doc.Database);
                    }
                }

                if (_changedObjectIds == null || _changedObjectIds.Count == 0) return;

                // 若此时仍有 CAD 命令正在执行（如 TEXTEDIT 连续编辑中途触发 Idle），保留队列等待命令结束/取消后再结算（BUG-18）
                if (!string.IsNullOrEmpty(doc.CommandInProgress))
                    return;

                // 1. 把收集到的 ID 拿出来（仅保留属于当前活动文档 Database 的有效 ObjectId），并立刻清空集合
                List<ObjectId> idsToProcess = _changedObjectIds
                    .Where(id => !id.IsNull && id.IsValid && Core.Maintenance.WorkbenchXrefManager.IsSameDatabase(id.Database, doc.Database))
                    .ToList();

                var affectedByRuleId = new Dictionary<string, List<ObjectId>>(StringComparer.OrdinalIgnoreCase);
                if (_changedObjectIdsByRuleId != null)
                {
                    foreach (var kvp in _changedObjectIdsByRuleId)
                    {
                        if (string.IsNullOrWhiteSpace(kvp.Key) || kvp.Value == null)
                            continue;

                        var validRuleIds = kvp.Value
                            .Where(id => !id.IsNull && id.IsValid && Core.Maintenance.WorkbenchXrefManager.IsSameDatabase(id.Database, doc.Database))
                            .Distinct()
                            .ToList();
                        if (validRuleIds.Count > 0)
                        {
                            affectedByRuleId[kvp.Key] = validRuleIds;
                        }
                    }
                    _changedObjectIdsByRuleId.Clear();
                }

                _changedObjectIds.Clear();

                if (idsToProcess.Count == 0) return;

                // 2. 在文档锁保护下触发面板表格的局部增量重算与单行刷新（仅重算真正受图元变更影响的规则）
                using (Core.Maintenance.WorkbenchXrefManager.AcquireDocumentLockIfNeeded(doc.Database))
                {
                    GraphicManager.RefreshDataGrid(doc, idsToProcess, affectedByRuleId);
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "PaletteRefreshManager.SafeRefreshPalette_Idle 空闲刷新异常");
            }
        }
    }
}
