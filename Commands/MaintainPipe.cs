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
                }
                catch
                {
                    // 外部参照挂载失败不阻塞核心空间计算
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
                // 记录初始规划管线长度快照（仅记录尚未写入的句柄，确保已执行迁移后的管线不会丢失初始基准长度）
                foreach (CheckIssueItem item in report.AllReviewItems)
                {
                    if (item?.RulePayload is MaintenanceIssuePayload mp &&
                        mp.MatchContext?.PlanA != null &&
                        !string.IsNullOrWhiteSpace(mp.MatchContext.PlanA.Handle) &&
                        !session.InitialPlanLengthsByHandle.ContainsKey(mp.MatchContext.PlanA.Handle))
                    {
                        session.InitialPlanLengthsByHandle[mp.MatchContext.PlanA.Handle] =
                            mp.MatchContext.PlanA.GeometryLengthMeters;
                    }
                }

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
                session?.MergeRuleIssueItems(RuleId, report.AllReviewItems, isIncremental: true, incrementalTargetIds: targetIds);
            }

            return merged;
        }

        public IEnumerable<ObjectId> GetAffectedTargetIds(DBObject changedObj)
        {
            var affected = new HashSet<ObjectId>();
            if (changedObj is Entity ent && !ent.ObjectId.IsNull && !string.IsNullOrWhiteSpace(ent.Layer))
            {
                var planLayers = CadConfig.PlanningData.GetAllPipeLayers();
                if ((ent is Polyline || ent is Line) && planLayers.Contains(ent.Layer.Trim()))
                {
                    affected.Add(ent.ObjectId);
                }
            }
            return affected;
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
