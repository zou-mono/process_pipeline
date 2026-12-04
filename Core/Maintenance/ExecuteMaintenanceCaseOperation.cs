using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using process_pipeline.Models;
using process_pipeline.Utils;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;
using Database = Autodesk.AutoCAD.DatabaseServices.Database;

namespace process_pipeline.Core.Maintenance
{
    /// <summary>
    /// 动态维护规则单条/批量双图事务执行与可逆回滚操作（Stage 8 Commit 8.8，实现 <see cref="IUserOperation"/>）。
    /// 
    /// 核心特性：
    /// 1. 无缝接入 <see cref="HybridUndoRedoManager"/>（Ctrl+Z / Ctrl+Y 及工具栏撤销/重做按钮）；
    /// 2. Execute() 按顺序执行选中行的确认方案（同步更新主图 A.dwg 与磁盘/内存 B.dwg，并将行状态推进为 Resolved 已修复）；
    /// 3. Undo() 按逆序精准回退主图 A.dwg（擦除新建 Group 与 ws 块、还原图层与 XData）与上版 B.dwg（还原图层与原属性值并重载 Xref），
    ///    同时将面板行状态完整还原为执行前的待复核（ToRecheck）快照。
    /// </summary>
    public class ExecuteMaintenanceCaseOperation : IUserOperation, INativeUndoSideEffectOperation
    {
        private sealed class ItemExecutionEntry
        {
            public CheckIssueItem TargetIssue { get; set; }
            public CheckIssueItem BeforeSnapshot { get; set; }
            public CheckIssueItem AfterSnapshot { get; set; }
            public MaintenanceExecutionReceipt LastReceipt { get; set; }
            public MaintenanceExecutionReceipt SavedReceiptForRedo { get; set; }
        }

        private readonly Database _planDb;
        private readonly Database _explicitPreviousDb;
        private readonly CadMaintenanceExecutor _executor;
        private readonly SourceRoleRegistry _roleRegistry;
        private readonly List<ItemExecutionEntry> _entries;
        private readonly Action<IReadOnlyList<CheckIssueItem>, bool> _onBatchCompleted;
        private readonly Action<CheckIssueItem, MaintenanceExecutionReceipt> _onReceiptProduced;

        public string Description { get; }
        public bool TouchesCadDatabase => true;
        public ObjectId TargetObjectId =>
            _entries.Count > 0 && _entries[0].TargetIssue != null
                ? _entries[0].TargetIssue.TargetObjectId
                : ObjectId.Null;

        /// <summary>
        /// 最近一次 Execute() 产生的全部执行回执（含成功项与失败拦截项）。
        /// </summary>
        public List<MaintenanceExecutionReceipt> LastReceipts { get; } = new List<MaintenanceExecutionReceipt>();

        public ExecuteMaintenanceCaseOperation(
            Database planDb,
            IList<CheckIssueItem> issueItems,
            CadMaintenanceExecutor executor = null,
            Database explicitPreviousDb = null,
            SourceRoleRegistry roleRegistry = null,
            Action<IReadOnlyList<CheckIssueItem>, bool> onBatchCompleted = null,
            Action<CheckIssueItem, MaintenanceExecutionReceipt> onReceiptProduced = null)
        {
            _planDb = planDb ?? throw new ArgumentNullException(nameof(planDb));
            if (issueItems == null || issueItems.Count == 0)
                throw new ArgumentException("待执行的动态维护记录集合不能为空。", nameof(issueItems));

            _executor = executor ?? new CadMaintenanceExecutor();
            _explicitPreviousDb = explicitPreviousDb;
            _roleRegistry = roleRegistry;
            _onBatchCompleted = onBatchCompleted;
            _onReceiptProduced = onReceiptProduced;

            _entries = issueItems
                .Where(i => i != null)
                .Select(i => new ItemExecutionEntry
                {
                    TargetIssue = i,
                    BeforeSnapshot = i.CloneSnapshot()
                })
                .ToList();

            if (_entries.Count == 1)
            {
                var first = _entries[0].TargetIssue;
                string caseId = (first.RulePayload as MaintenanceIssuePayload)?.ResolveSelectedCandidate()?.CaseId ?? "维护方案";
                Description = $"执行管线 [{first.TargetHandle}] 动态维护 ({caseId})";
            }
            else
            {
                Description = $"批量执行 {_entries.Count} 条管线动态维护方案";
            }
        }

        public void Execute()
        {
            LastReceipts.Clear();

            Document activeDoc = null;
            try
            {
                activeDoc = AcadApp.DocumentManager?.MdiActiveDocument;
            }
            catch
            {
                activeDoc = null;
            }

            bool isActiveDocDb = activeDoc != null && WorkbenchXrefManager.IsSameDatabase(activeDoc.Database, _planDb);
            DocumentLock docLock = isActiveDocDb ? WorkbenchXrefManager.AcquireDocumentLockIfNeeded(_planDb) : null;

            try
            {
                if (isActiveDocDb)
                {
                    try
                    {
                        GraphicManager.ClearAuxiliaryGraphics();
                        activeDoc.Editor?.SetImpliedSelection(Array.Empty<ObjectId>());
                    }
                    catch
                    {
                        // Ignore
                    }
                }

                var affectedIssues = new List<CheckIssueItem>(_entries.Count);

                using (PaletteRefreshManager.SuppressEventsScope())
                using (ProgressContext progress = _entries.Count >= 5
                    ? ProgressContext.StartScope($"正在执行 {_entries.Count} 条动态维护双图更新", allowCancel: false)
                    : null)
                {
                    progress?.SetTotal(_entries.Count);

                    foreach (ItemExecutionEntry entry in _entries)
                    {
                        progress?.Step();
                        MaintenanceExecutionReceipt receipt = _executor.ExecuteIssueItem(
                            _planDb,
                            entry.TargetIssue,
                            _explicitPreviousDb,
                            _roleRegistry);

                        LastReceipts.Add(receipt);
                        if (receipt.Succeeded && !receipt.SkippedAsAlreadyExecuted)
                        {
                            entry.LastReceipt = receipt;
                            entry.SavedReceiptForRedo = receipt;
                            entry.AfterSnapshot = entry.TargetIssue?.CloneSnapshot();
                            affectedIssues.Add(entry.TargetIssue);
                            DocumentSessionManager.GetOrCreateSession(_planDb)?.RecordCommittedReceipt(receipt);
                        }

                        _onReceiptProduced?.Invoke(entry.TargetIssue, receipt);
                    }
                }

                DocumentSessionManager.GetOrCreateSession(_planDb)?.DatasetContext.InvalidatePreviousData();

                if (isActiveDocDb && affectedIssues.Count > 0)
                {
                    try { _planDb.TransactionManager?.QueueForGraphicsFlush(); } catch { }
                    try { activeDoc.TransactionManager?.FlushGraphics(); } catch { }
                    try { activeDoc.Editor?.UpdateScreen(); } catch { }
                }

                _onBatchCompleted?.Invoke(affectedIssues, false);
            }
            finally
            {
                docLock?.Dispose();
            }
        }

        public void Undo()
        {
            UndoCore(skipPlanDbMutation: false);
        }

        public void ReplaySideEffectUndo()
        {
            UndoCore(skipPlanDbMutation: true);
        }

        public void ReplaySideEffectRedo()
        {
            var session = DocumentSessionManager.GetOrCreateSession(_planDb);
            var restoredIssues = new List<CheckIssueItem>(_entries.Count);
            foreach (ItemExecutionEntry entry in _entries)
            {
                if (entry.SavedReceiptForRedo == null || !entry.SavedReceiptForRedo.Succeeded)
                    continue;

                entry.LastReceipt = entry.SavedReceiptForRedo;
                session?.RecordCommittedReceipt(entry.SavedReceiptForRedo);
                if (entry.TargetIssue != null && entry.AfterSnapshot != null)
                {
                    RestoreIssueState(entry.TargetIssue, entry.AfterSnapshot);
                    restoredIssues.Add(entry.TargetIssue);
                }
            }

            session?.DatasetContext.InvalidatePreviousData();
            _onBatchCompleted?.Invoke(restoredIssues, false);
        }

        private void UndoCore(bool skipPlanDbMutation)
        {
            Document activeDoc = null;
            try
            {
                activeDoc = AcadApp.DocumentManager?.MdiActiveDocument;
            }
            catch
            {
                activeDoc = null;
            }

            bool isActiveDocDb = activeDoc != null && WorkbenchXrefManager.IsSameDatabase(activeDoc.Database, _planDb);
            DocumentLock docLock = (!skipPlanDbMutation && isActiveDocDb)
                ? WorkbenchXrefManager.AcquireDocumentLockIfNeeded(_planDb)
                : null;

            try
            {
                if (isActiveDocDb && !skipPlanDbMutation)
                {
                    try
                    {
                        GraphicManager.ClearAuxiliaryGraphics();
                        activeDoc.Editor?.SetImpliedSelection(Array.Empty<ObjectId>());
                    }
                    catch
                    {
                        // Ignore
                    }
                }

                var restoredIssues = new List<CheckIssueItem>(_entries.Count);

                using (PaletteRefreshManager.SuppressEventsScope())
                {
                    var session = DocumentSessionManager.GetOrCreateSession(_planDb);
                    for (int i = _entries.Count - 1; i >= 0; i--)
                    {
                        ItemExecutionEntry entry = _entries[i];
                        if (entry.LastReceipt == null || !entry.LastReceipt.Succeeded)
                            continue;

                        MaintenanceExecutionReceipt receiptToRollback = entry.LastReceipt;
                        bool rolledBack = _executor.RollbackReceipt(
                            _planDb,
                            receiptToRollback,
                            _explicitPreviousDb,
                            _roleRegistry,
                            skipPlanDbMutation: skipPlanDbMutation);

                        if (rolledBack && entry.TargetIssue != null && entry.BeforeSnapshot != null)
                        {
                            session?.UnrecordCommittedReceipt(receiptToRollback);
                            RestoreIssueState(entry.TargetIssue, entry.BeforeSnapshot);
                            entry.SavedReceiptForRedo = receiptToRollback;
                            entry.LastReceipt = null;
                            restoredIssues.Add(entry.TargetIssue);
                        }
                    }
                }

                DocumentSessionManager.GetOrCreateSession(_planDb)?.DatasetContext.InvalidatePreviousData();

                if (isActiveDocDb && !skipPlanDbMutation && restoredIssues.Count > 0)
                {
                    try { _planDb.TransactionManager?.QueueForGraphicsFlush(); } catch { }
                    try { activeDoc.TransactionManager?.FlushGraphics(); } catch { }
                    try { activeDoc.Editor?.UpdateScreen(); } catch { }
                }

                _onBatchCompleted?.Invoke(restoredIssues, true);
            }
            finally
            {
                docLock?.Dispose();
            }
        }

        private static void RestoreIssueState(CheckIssueItem target, CheckIssueItem before)
        {
            target.Status = before.Status;
            target.LayerName = before.LayerName;
            target.Description = before.Description;
            target.Remark = before.Remark;
            target.Solution = before.Solution;
            target.RelatedObjectIds = before.RelatedObjectIds != null
                ? new List<ObjectId>(before.RelatedObjectIds)
                : new List<ObjectId>();
        }
    }
}
