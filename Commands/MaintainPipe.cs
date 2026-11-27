using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using process_pipeline.Core;
using process_pipeline.Core.Config;
using process_pipeline.Core.DataSource;
using process_pipeline.Core.Maintenance;
using process_pipeline.Core.PreCheck;
using process_pipeline.Forms;
using process_pipeline.Models;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;
using AcadDb = Autodesk.AutoCAD.DatabaseServices;

namespace process_pipeline.Commands
{
    /// <summary>
    /// 市政管线“一张图”年度动态维护业务规则核查正式命令入口（Stage 8 Commit 8.10, Stage 9 Commit 9.1 统一命名为 CHKRULE）。
    /// 自动探测并挂载上版数据 B.dwg 与勘测数据 C.dwg 覆盖型外部参照，执行 CASE-01 ~ CASE-09 规则推导并打开主面板。
    /// </summary>
    public class MaintainPipe : CadCommandBase
    {
        [CommandMethod("CHKRULE", CommandFlags.Modal | CommandFlags.NoUndoMarker)]
        public override void Execute()
        {
            if (Doc == null) return;

            PreCheckSummary planPreCheck = PreCheckService.ValidateFullPipelinePreConditions(
                Doc.Database,
                showDialogOnBlocking: !ConfigManager.IsHeadlessOrSuppressedUi);
            if (planPreCheck.HasBlockingIssues)
            {
                Doc.Editor?.WriteMessage("\n[业务规则核查] 当前图纸未检测到有效规划管线数据，已中止核查。\n");
                return;
            }

            var session = DocumentSessionManager.GetOrCreateSession(Doc.Database);
            if (!CheckPipelineCoordinator.EnsureDataSourcesReady(
                    Doc.Database,
                    session?.DatasetContext,
                    needPreviousData: true,
                    needSurveyData: true,
                    out _,
                    allowInteractiveDialog: true))
            {
                Doc.Editor?.WriteMessage("\n[业务规则核查] 上版数据或勘测数据源未就绪，操作已取消。\n");
                return;
            }

            var service = new MaintainPipeService(Doc.Database, Doc.Editor);
            service.Run(MaintainPipeService.DefaultRuleName, bOnlyUpdate: false);
        }
    }

    /// <summary>
    /// 年度动态维护核查规则服务（实现 <see cref="ICheckRule"/>，无缝集成至主核查面板与调度协调器，Stage 8 Commit 8.10）。
    /// </summary>
    public class MaintainPipeService : CadBase<Dictionary<ObjectId, CheckIssueItem>>, ICheckRule
    {
        public const string DefaultRuleId = RouteCandidateMatcher.DefaultRuleId;
        public const string DefaultRuleName = RouteCandidateMatcher.DefaultRuleName;

        private readonly AcadDb.Database _db;
        private readonly Editor _ed;
        private readonly RouteCandidateMatcher _matcher = new RouteCandidateMatcher();
        private readonly WorkbenchXrefManager _xrefManager = new WorkbenchXrefManager();

        public string RuleId => DefaultRuleId;
        public string RuleName => DefaultRuleName;

        public AcadDb.Database OverridePreviousDatabase { get; set; }
        public AcadDb.Database OverrideSurveyDatabase { get; set; }

        /// <summary>
        /// 是否强制在无头测试或后台数据库中也自动挂载 Overlay Xref（默认 false：仅在交互式当前活动文档中自动挂载底图参照）。
        /// </summary>
        public bool ForceAttachOverlayXrefs { get; set; }

        public RouteAggregationReport LastReport { get; private set; }

        public MaintainPipeService(AcadDb.Database db, Editor ed = null) : base(db, ed)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _ed = ed;
        }

        protected override Dictionary<ObjectId, CheckIssueItem> Execute(ProgressContext context)
        {
            return CheckAll(context);
        }

        protected override Dictionary<ObjectId, CheckIssueItem> Execute(ProgressContext context, List<ObjectId> objectIds)
        {
            var session = DocumentSessionManager.GetOrCreateSession(_db);
            var existingIssues = session?.GetRuleIssueDictionary(RuleId) ?? new Dictionary<ObjectId, CheckIssueItem>();
            return CheckIncremental(objectIds, existingIssues, context);
        }

        public Dictionary<ObjectId, CheckIssueItem> CheckAll(ProgressContext context = null)
        {
            var session = DocumentSessionManager.GetOrCreateSession(_db);
            var datasetCtx = session?.DatasetContext ?? new PipeDatasetContext();

            bool isActiveMdiDoc = false;
            try
            {
                isActiveMdiDoc = !ConfigManager.IsHeadlessOrSuppressedUi &&
                                 WorkbenchXrefManager.IsSameDatabase(AcadApp.DocumentManager?.MdiActiveDocument?.Database, _db);
            }
            catch
            {
                isActiveMdiDoc = false;
            }

            if (isActiveMdiDoc || ForceAttachOverlayXrefs)
            {
                try
                {
                    _xrefManager.EnsureDataSourceOverlayXrefs(_db, datasetCtx);
                    if (_xrefManager.LastWarnings.Count > 0)
                    {
                        _ed?.WriteMessage($"\n[参考底图] {string.Join("；", _xrefManager.LastWarnings)}\n");
                    }
                }
                catch (System.Exception ex)
                {
                    _ed?.WriteMessage($"\n[参考底图] 外部参照自动挂载异常：{ex.Message}\n");
                }
            }

            var existingByIssueId = new Dictionary<string, CheckIssueItem>(StringComparer.OrdinalIgnoreCase);
            if (session?.IssuesById != null)
            {
                foreach (var kvp in session.IssuesById)
                {
                    if (kvp.Value != null && string.Equals(kvp.Value.RuleId, RuleId, StringComparison.OrdinalIgnoreCase))
                    {
                        existingByIssueId[kvp.Key] = kvp.Value;
                    }
                }
            }

            RouteAggregationReport report = _matcher.AggregateAndEvaluate(
                _db,
                datasetCtx,
                OverridePreviousDatabase,
                OverrideSurveyDatabase,
                session?.MaintenanceRoleRegistry,
                existingItemsByIssueId: existingByIssueId,
                progress: context);

            LastReport = report;

            if (session != null && report != null)
            {
                SyncSessionPlanLengthBaseline(session, _db, report);
                session.MergeRuleIssueItems(RuleId, report.AllReviewItems, isIncremental: false);
            }

            return report?.IssueMap ?? new Dictionary<ObjectId, CheckIssueItem>();
        }

        public Dictionary<ObjectId, CheckIssueItem> CheckIncremental(
            List<ObjectId> targetIds,
            Dictionary<ObjectId, CheckIssueItem> currentIssues = null,
            ProgressContext context = null)
        {
            var merged = currentIssues != null
                ? new Dictionary<ObjectId, CheckIssueItem>(currentIssues)
                : new Dictionary<ObjectId, CheckIssueItem>();

            var session = DocumentSessionManager.GetOrCreateSession(_db);
            var existingByIssueId = new Dictionary<string, CheckIssueItem>(StringComparer.OrdinalIgnoreCase);
            if (session?.IssuesById != null)
            {
                foreach (var kvp in session.IssuesById)
                {
                    if (kvp.Value != null && string.Equals(kvp.Value.RuleId, RuleId, StringComparison.OrdinalIgnoreCase))
                    {
                        existingByIssueId[kvp.Key] = kvp.Value;
                    }
                }
            }

            RouteAggregationReport report = _matcher.AggregateAndEvaluate(
                _db,
                session?.DatasetContext,
                OverridePreviousDatabase,
                OverrideSurveyDatabase,
                session?.MaintenanceRoleRegistry,
                existingItemsByIssueId: existingByIssueId,
                progress: context);

            LastReport = report;
            if (report != null)
            {
                foreach (var kvp in report.IssueMap)
                {
                    merged[kvp.Key] = kvp.Value;
                }
                if (session != null)
                {
                    SyncSessionPlanLengthBaseline(session, _db, report);
                    session.MergeRuleIssueItems(RuleId, report.AllReviewItems, isIncremental: true, incrementalTargetIds: targetIds);
                }
            }

            return merged;
        }

        /// <summary>
        /// 同步当前会话的规划管线长度基准表（Stage 11 Commit 11.1）：
        /// 1. 对已执行入库（移入四类 0{专业}-* 结果图层）的管线，严格锁定其入库确认时的基准长度与原坐标；
        /// 2. 对仍处于原规划图层（尚未执行入库）的管线，实时同步其最新曲线长度（允许入库前自由拉伸折点、修剪或打断变径管）；
        /// 3. 自动清理入库前已被删除或打断替换的未入库旧句柄，同时严格保留全部已入库句柄以检测入库后误删。
        /// </summary>
        private static void SyncSessionPlanLengthBaseline(
            DocumentCheckSession session,
            AcadDb.Database db,
            RouteAggregationReport report)
        {
            if (session == null || report == null)
                return;

            var dbCommitted = SourceRoleRegistry.CollectCommittedPlanRecordsFromDatabase(db);
            foreach (var kvp in dbCommitted)
            {
                session.CommittedPlanHandles.Add(kvp.Key);
                if (kvp.Value.CommittedLengthMeters.HasValue && kvp.Value.CommittedLengthMeters.Value > 0)
                {
                    session.InitialPlanLengthsByHandle[kvp.Key] = kvp.Value.CommittedLengthMeters.Value;
                }
                if (kvp.Value.CommittedLocationX.HasValue && kvp.Value.CommittedLocationY.HasValue)
                {
                    session.CommittedPlanLocationsByHandle[kvp.Key] =
                        (kvp.Value.CommittedLocationX.Value, kvp.Value.CommittedLocationY.Value);
                }
            }

            if (session.ExecutedMaintenanceReceipts != null)
            {
                foreach (var rec in session.ExecutedMaintenanceReceipts)
                {
                    if (rec != null && rec.Succeeded && !rec.SkippedAsAlreadyExecuted && !string.IsNullOrWhiteSpace(rec.PlanAHandle))
                    {
                        session.RecordCommittedReceipt(rec);
                    }
                }
            }

            var activeUncommittedHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (CheckIssueItem item in report.AllReviewItems)
            {
                if (item?.RulePayload is MaintenanceIssuePayload mp &&
                    mp.MatchContext?.PlanA != null &&
                    !string.IsNullOrWhiteSpace(mp.MatchContext.PlanA.Handle))
                {
                    string h = mp.MatchContext.PlanA.Handle.Trim();
                    if (!session.CommittedPlanHandles.Contains(h))
                    {
                        activeUncommittedHandles.Add(h);
                        session.InitialPlanLengthsByHandle[h] = mp.MatchContext.PlanA.GeometryLengthMeters;
                    }
                }
            }

            var staleUncommittedKeys = session.InitialPlanLengthsByHandle.Keys
                .Where(k => !session.CommittedPlanHandles.Contains(k) && !activeUncommittedHandles.Contains(k))
                .ToList();
            foreach (string staleKey in staleUncommittedKeys)
            {
                session.InitialPlanLengthsByHandle.Remove(staleKey);
            }
        }

        public IEnumerable<ObjectId> GetAffectedTargetIds(DBObject changedObj)
        {
            var affected = new HashSet<ObjectId>();
            if (changedObj == null)
                return affected;

            var session = DocumentSessionManager.GetOrCreateSession(_db);
            var datasetCtx = session?.DatasetContext;

            try
            {
                if (changedObj is Group)
                {
                    datasetCtx?.InvalidatePreviousData();
                    return affected;
                }

                if (changedObj is AttributeReference attrRef && !attrRef.OwnerId.IsNull && attrRef.OwnerId.IsValid)
                {
                    datasetCtx?.InvalidatePreviousData();
                    string ownerBlockHandle = attrRef.OwnerId.Handle.ToString();
                    if (datasetCtx?.PlanPipesById != null)
                    {
                        foreach (var pInfo in datasetCtx.PlanPipesById.Values)
                        {
                            if (pInfo == null || pInfo.PipeId.IsNull) continue;
                            if (string.Equals(pInfo.HomologousPreviousBlockHandle, ownerBlockHandle, StringComparison.OrdinalIgnoreCase))
                            {
                                affected.Add(pInfo.PipeId);
                            }
                        }
                    }

                    if (affected.Count == 0 && datasetCtx?.PlanPipesById != null)
                    {
                        foreach (var pInfo in datasetCtx.PlanPipesById.Values)
                        {
                            if (pInfo != null && !pInfo.PipeId.IsNull)
                            {
                                affected.Add(pInfo.PipeId);
                                break;
                            }
                        }
                    }
                    return affected;
                }

                if (changedObj is Entity ent && !string.IsNullOrWhiteSpace(ent.Layer))
                {
                    string layer = ent.Layer.Trim();
                    string entHandle = !ent.ObjectId.IsNull && ent.ObjectId.IsValid
                        ? ent.ObjectId.Handle.ToString()
                        : (ent.Handle.Value != 0 ? ent.Handle.ToString() : string.Empty);

                    var planPipeLayers = CadConfig.PlanningData.GetAllPipeLayers();
                    var planTextLayers = CadConfig.PlanningData.GetAllTextLayers();
                    var prevPipeLayers = new HashSet<string>(
                        CadConfig.PreviousData.PipeLayers ?? new List<string>(),
                        StringComparer.OrdinalIgnoreCase);
                    var prevAttrLayers = new HashSet<string>(
                        CadConfig.PreviousData.AttributeLayers ?? new List<string>(),
                        StringComparer.OrdinalIgnoreCase);

                    if ((ent is Polyline || ent is Line) && planPipeLayers.Contains(layer))
                    {
                        datasetCtx?.InvalidatePreviousData();
                        if (!ent.ObjectId.IsNull)
                            affected.Add(ent.ObjectId);
                    }
                    else if ((ent is DBText || ent is MText) && planTextLayers.Contains(layer))
                    {
                        AddAffectedPlanPipesNearEntity(ent, entHandle, datasetCtx, affected);
                    }
                    else if (((ent is Polyline || ent is Line) && prevPipeLayers.Contains(layer)) ||
                             (ent is BlockReference && prevAttrLayers.Contains(layer)))
                    {
                        datasetCtx?.InvalidatePreviousData();
                        AddAffectedPlanPipesNearEntity(ent, entHandle, datasetCtx, affected);
                    }
                }
            }
            catch
            {
                // 忽略瞬态事务读取异常
            }

            return affected;
        }

        private static void AddAffectedPlanPipesNearEntity(
            Entity targetEnt,
            string targetHandle,
            PipeDatasetContext datasetCtx,
            HashSet<ObjectId> affected)
        {
            if (datasetCtx?.PlanPipesById == null || datasetCtx.PlanPipesById.Count == 0)
                return;

            if (!string.IsNullOrWhiteSpace(targetHandle))
            {
                foreach (var pInfo in datasetCtx.PlanPipesById.Values)
                {
                    if (pInfo == null || pInfo.PipeId.IsNull) continue;
                    if (string.Equals(pInfo.MatchedTextHandle, targetHandle, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(pInfo.HomologousPreviousBlockHandle, targetHandle, StringComparison.OrdinalIgnoreCase) ||
                        (!string.IsNullOrWhiteSpace(pInfo.HomologousPreviousHandle) &&
                         pInfo.HomologousPreviousHandle.Split(',').Any(h => string.Equals(h.Trim(), targetHandle, StringComparison.OrdinalIgnoreCase))))
                    {
                        affected.Add(pInfo.PipeId);
                    }
                }
            }

            try
            {
                Extents3d ext = targetEnt.GeometricExtents;
                const double expand = 25.0;
                var env = new NetTopologySuite.Geometries.Envelope(
                    ext.MinPoint.X - expand,
                    ext.MaxPoint.X + expand,
                    ext.MinPoint.Y - expand,
                    ext.MaxPoint.Y + expand);

                foreach (var pInfo in datasetCtx.PlanPipesById.Values)
                {
                    if (pInfo?.Polyline?.Geometry == null || pInfo.PipeId.IsNull)
                        continue;

                    if (pInfo.Polyline.Geometry.EnvelopeInternal.Intersects(env))
                    {
                        affected.Add(pInfo.PipeId);
                    }
                }
            }
            catch
            {
                // 若新增/擦除图元暂无有效包围盒，回退放入首个有效管线触发增量重算
                var fallback = datasetCtx.PlanPipesById.Values.FirstOrDefault(p => p != null && !p.PipeId.IsNull);
                if (fallback != null)
                {
                    affected.Add(fallback.PipeId);
                }
            }
        }

        protected override void OnSuccess(Dictionary<ObjectId, CheckIssueItem> result, bool bOnlyUpdate = false)
        {
            var session = DocumentSessionManager.GetOrCreateSession(_db);
            if (bOnlyUpdate)
            {
                if (session != null && session.IssuesById.Count > 0)
                    palCheckPipe.Instance.UpdateIssueItems(session.GetAllIssueItems(), isIncremental: true);
                else
                    palCheckPipe.Instance.UpdateIncrementalData(result ?? new Dictionary<ObjectId, CheckIssueItem>());
                return;
            }

            if (LastReport == null || LastReport.TotalPlanPipeCount <= 0)
                return;

            session?.RegisterActiveRule(this);
            Ed?.WriteMessage(
                $"\n[{RuleName}] 分析完成：共聚合规划管线(A) {LastReport.TotalPlanPipeCount} 条（初始总长 {LastReport.InitialTotalPlanLengthMeters:F2}m），" +
                $"上版管线(B) {LastReport.TotalPreviousPipeCount} 条，勘测管线(C) {LastReport.TotalSurveyRawCount} 条；" +
                $"推荐方案待复核 {LastReport.AutoReadyToRecheckCount} 条，需人工确认待核查 {LastReport.PendingManualReviewCount} 条。\n");

            if (session != null && session.IssuesById.Count > 0)
                palCheckPipe.Instance.ShowIssueItems(session.GetAllIssueItems(), RuleId);
            else if (result != null)
                palCheckPipe.Instance.Show(result);
        }
    }
}
