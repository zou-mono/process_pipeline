using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using NetTopologySuite.Geometries;
using process_pipeline.Commands;
using process_pipeline.Core.Config;
using process_pipeline.Core.DataSource;
using process_pipeline.Core.Maintenance.Domain;
using process_pipeline.Core.Maintenance.Rules;
using process_pipeline.Core.PreCheck;
using process_pipeline.Geometry;
using process_pipeline.Models;
using process_pipeline.Utils;
using Database = Autodesk.AutoCAD.DatabaseServices.Database;

namespace process_pipeline.Core.Maintenance
{
    /// <summary>
    /// 候选管线及关联属性块的轻量级几何快照（供 GraphicManager 在不打开外部数据库的情况下极速绘制三方区分色瞬态高亮）。
    /// </summary>
    public class CandidateVisualGeometry
    {
        public string Handle { get; set; } = string.Empty;
        public PipeSourceRole Role { get; set; }
        public LineString CurveGeometry { get; set; }
        public Point3d? AttachmentMinPoint { get; set; }
        public Point3d? AttachmentMaxPoint { get; set; }
    }

    /// <summary>
    /// 业务人员在界面针对单条规划管线 A 做出的配对确认或冲突方案手工选定记录。
    /// </summary>
    public class MaintenanceUserOverride
    {
        public bool? ConfirmNoB { get; set; }
        public string SelectedBHandle { get; set; }
        public bool? ConfirmNoC { get; set; }
        public string SelectedCHandle { get; set; }
        public string SelectedCaseId { get; set; }
        public bool? ConfirmSurveyAsOriginalPipeForExpand { get; set; }
    }

    /// <summary>
    /// 挂载于 CheckIssueItem.RulePayload 的动态维护专属扩展载荷（贯穿核查、高亮、人机确认、双图执行、Undo/Redo 与质量审计）。
    /// </summary>
    public class MaintenanceIssuePayload
    {
        public string ReviewId { get; set; } = string.Empty;
        public string SpecialtyCode { get; set; } = "ws";
        public string PlanDwgPath { get; set; } = string.Empty;
        public string PreviousDwgPath { get; set; } = string.Empty;
        public string SurveyDwgPath { get; set; } = string.Empty;

        public RouteMatchContext MatchContext { get; set; }
        public RuleEvaluationResult Evaluation { get; set; }
        public MaintenanceUserOverride UserOverride { get; set; } = new MaintenanceUserOverride();

        /// <summary>
        /// 已确认或用户手工选定的最终待执行方案（无冲突时等于 Evaluation.PrimaryRecommendation）。
        /// </summary>
        public ReviewCaseCandidate SelectedCandidate =>
             ResolveSelectedCandidate();

        /// <summary>
        /// 候选 B 对象的几何快照表（按 Handle 索引，用于绘制青色 ACI=4 管线与属性块外框瞬态高亮）。
        /// </summary>
        public Dictionary<string, CandidateVisualGeometry> VisualGeometriesB { get; set; } =
            new Dictionary<string, CandidateVisualGeometry>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 候选 C 对象的几何快照表（按 Handle 索引，用于绘制黄色 ACI=2 勘测管线瞬态高亮）。
        /// </summary>
        public Dictionary<string, CandidateVisualGeometry> VisualGeometriesC { get; set; } =
            new Dictionary<string, CandidateVisualGeometry>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 当前已被已修复（Resolved）规划管线占用锁定的上版管 B 句柄映射（BHandle -> 已修复 PlanAHandle）。
        /// </summary>
        public Dictionary<string, string> ClaimedPreviousBByHandle { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 若本条规划管线因前置核查未通过而被短路阻断（如 CheckPlan 图层不合规或 MatchGroup 缺文字标注），
        /// 记录对应前置规则 ID（如 "CheckPlan" / "MatchGroup"），供右键菜单上下文感知透出就地修复项。
        /// </summary>
        public string PreconditionStage { get; set; } = string.Empty;

        /// <summary>
        /// 从共享数据准备层（PipeDatasetContext.LastPlanTextMatchSummary）透传的前置文字标注匹配详情（含候选标注与占用管线）。
        /// </summary>
        public PipeAttachmentMatchItem PreconditionTextMatchItem { get; set; }

        /// <summary>
        /// 从共享数据准备层（PipeDatasetContext.LastPlanDataCheckReport）透传的前置新版数据规范异常详情。
        /// </summary>
        public PreCheckItem PreconditionPlanCheckItem { get; set; }

        public ReviewCaseCandidate ResolveSelectedCandidate()
        {
            if (Evaluation == null)
                return null;

            if (!string.IsNullOrWhiteSpace(UserOverride?.SelectedCaseId) && Evaluation.Candidates != null)
            {
                ReviewCaseCandidate chosen = Evaluation.Candidates.FirstOrDefault(c =>
                    string.Equals(c.CaseId, UserOverride.SelectedCaseId, StringComparison.OrdinalIgnoreCase));
                if (chosen != null)
                    return chosen;
            }

            return Evaluation.PrimaryRecommendation;
        }
    }

    /// <summary>
    /// 全图 A / B / C 三方空间同路由聚合与规则推导完整结构化报告（Stage 8 Commit 8.5）。
    /// </summary>
    public class RouteAggregationReport
    {
        public int TotalPlanPipeCount { get; set; }
        public double InitialTotalPlanLengthMeters { get; set; }
        public int TotalPreviousPipeCount { get; set; }
        public int TotalSurveyRawCount { get; set; }
        public int TotalSurveyMergedCount { get; set; }

        public int AutoReadyToRecheckCount { get; set; }
        public int PendingManualReviewCount { get; set; }

        public Dictionary<string, int> CountByRecommendedCase { get; } =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, int> CountByErrorCode { get; } =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        public List<CheckIssueItem> AllReviewItems { get; } = new List<CheckIssueItem>();
        public Dictionary<ObjectId, CheckIssueItem> IssueMap { get; } = new Dictionary<ObjectId, CheckIssueItem>();
    }

    /// <summary>
    /// A / B / C 三方同路由空间候选聚合与规则推导编排服务（Stage 8 Commit 8.5）。
    /// 
    /// 核心设计：
    /// 1. 严格遵循引擎职责分工：
    ///    - 调用 <see cref="CompareSegmentService"/> 执行 A ↔ B 同打断体系折线段共线覆盖检索与 19 项原属性继承；
    ///    - 调用 <see cref="CadAttributeLinkAdapter"/> 严格校验 B 的唯一 ws 属性块关联（覆盖 E003 / T13）；
    ///    - 调用 <see cref="MatchPipeService"/> 执行 C 勘测短碎管按管径拓扑合并重构与 A ↔ C 分段匹配；
    /// 2. 统一通过 <see cref="SourceRoleRegistry"/> 登记三方逻辑角色（A / B / C），解耦物理图层前缀（覆盖 T16）；
    /// 3. 自动检测一对多候选 B、多条 A 争用同一条 B、跨段变径或并行多条勘测管 C（标记 E002 待核查并生成瞬态配对连线）；
    /// 4. 驱动 <see cref="MaintenanceRuleEngine"/> 输出统一四态的 <see cref="CheckIssueItem"/> 列表，并支持人工确认后毫秒级单条重评。
    /// </summary>
    public class RouteCandidateMatcher
    {
        public const string DefaultRuleId = "MaintainPipe";
        public const string DefaultRuleName = "业务规则核查";

        private readonly MaintenanceRuleSettings _settings;
        private readonly MaintenanceRuleEngine _ruleEngine;
        private readonly DataSourceService _dataSourceService = new DataSourceService();
        private readonly CadAttributeLinkAdapter _linkAdapter = new CadAttributeLinkAdapter();
        private readonly GeometryFactory _geometryFactory =
            NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory();

        public RouteCandidateMatcher(
            MaintenanceRuleSettings settings = null,
            MaintenanceRuleEngine ruleEngine = null)
        {
            _settings = settings ?? CadConfig.Maintenance ?? new MaintenanceRuleSettings();
            _ruleEngine = ruleEngine ?? new MaintenanceRuleEngine(_settings);
        }

        /// <summary>
        /// 对主图 A.dwg 及绑定的上版 B.dwg、勘测 C.dwg 执行全量三方同路由聚合与业务规则评估。
        /// </summary>
        public RouteAggregationReport AggregateAndEvaluate(
            Database planDb,
            PipeDatasetContext datasetContext = null,
            Database explicitPreviousDb = null,
            Database explicitSurveyDb = null,
            SourceRoleRegistry roleRegistry = null,
            string specialtyCode = null,
            IDictionary<string, MaintenanceUserOverride> existingOverridesByPlanHandle = null,
            IDictionary<string, CheckIssueItem> existingItemsByIssueId = null,
            ProgressContext progress = null)
        {
            if (planDb == null)
                throw new ArgumentNullException(nameof(planDb));

            var report = new RouteAggregationReport();
            var ctx = datasetContext ?? DocumentSessionManager.GetOrCreateSession(planDb)?.DatasetContext ?? new PipeDatasetContext();
            var registry = roleRegistry ?? new SourceRoleRegistry();
            SpecialtyMaintenanceProfile profile = _settings.GetSpecialtyProfile(specialtyCode);

            // 1. 解析并校验上版数据 B 的图属唯一关联及外部文件只读状态
            Database prevDb = explicitPreviousDb;
            bool disposePrevDb = false;
            string prevDwgPath = string.Empty;
            bool isPrevReadOnly = false;
            var prevLinksByHandle = new Dictionary<string, AttributeLinkResolution>(StringComparer.OrdinalIgnoreCase);
            var prevBlockExtentsByBlockHandle = new Dictionary<string, (Point3d Min, Point3d Max)>(StringComparer.OrdinalIgnoreCase);

            try
            {
                if (prevDb == null)
                {
                    if (ctx.PreviousDataSource == null || !ctx.PreviousDataSource.IsValid)
                    {
                        _dataSourceService.TryAutoResolveDataSources(planDb, ctx, needPreviousData: true, needSurveyData: false);
                    }
                    if (ctx.PreviousDataSource != null && ctx.PreviousDataSource.IsValid)
                    {
                        prevDwgPath = ctx.PreviousDataSource.FilePath ?? string.Empty;
                        prevDb = _dataSourceService.OpenOrReadDatabase(ctx.PreviousDataSource, out disposePrevDb);
                    }
                }
                else
                {
                    prevDwgPath = SafeGetDbPath(prevDb);
                }

                if (!string.IsNullOrWhiteSpace(prevDwgPath) && File.Exists(prevDwgPath))
                {
                    FileAttributes attr = File.GetAttributes(prevDwgPath);
                    isPrevReadOnly = (attr & FileAttributes.ReadOnly) == FileAttributes.ReadOnly;
                }

                if (prevDb != null)
                {
                    var prevPipeLayers = profile.PreviousPipeLayers ?? CadConfig.PreviousData.PipeLayers;
                    var prevAttrLayers = new[] { profile.AttributeLayer };
                    prevLinksByHandle = _linkAdapter.ResolveAndValidateDatabaseLinks(prevDb, prevPipeLayers, prevAttrLayers);
                    prevBlockExtentsByBlockHandle = CaptureBlockExtents(prevDb, prevLinksByHandle.Values);

                    foreach (var kvp in prevLinksByHandle)
                    {
                        registry.RegisterRole(
                            prevDb,
                            kvp.Key,
                            PipeSourceRole.PreviousB,
                            pipeId: $"B_{kvp.Key}",
                            sourceDwgPath: prevDwgPath,
                            sourcePipeHandle: kvp.Key,
                            sourceAttachmentHandle: kvp.Value?.BlockHandle ?? string.Empty);
                    }
                }
            }
            finally
            {
                if (disposePrevDb && prevDb != null)
                {
                    prevDb.Dispose();
                    prevDb = null;
                }
            }

            // 2. 调用 CompareSegmentService 获取规划 A 与上版 B 的同打断体系共线覆盖配对报告
            var compareService = new CompareSegmentService(planDb, null, _geometryFactory)
            {
                OverridePreviousDatabase = explicitPreviousDb
            };
            CompareSegmentCheckReport compareReport = compareService.InspectPlanVsPreviousData(
                ctx,
                explicitPreviousDb,
                forceReloadPrevious: true,
                existingIssuesById: null,
                progress: progress);

            // 若当前主图无有效规划管线，直接返回空报告
            if (ctx.PlanPipesById == null || ctx.PlanPipesById.Count == 0)
            {
                return report;
            }

            // 2.5 执行新版规划管线与上版数据的同源几何匹配及属性挂接补全（Stage 10 Commit 10.3），
            // 确保后续勘测分段比对与业务规则推导均可直接消费存量管线的同源继承属性
            HomologousPipeBinder.EnsureHomologousPreviousEnriched(
                planDb,
                ctx,
                explicitPreviousDb: explicitPreviousDb,
                forceRebind: true,
                preloadedPreviousLinks: prevLinksByHandle.Count > 0 ? prevLinksByHandle : null);

            // 3. 调用 MatchPipeService 获取规划 A 与拓扑合并后勘测管 C 的分段匹配报告（复用步骤 2 刚采集完成的共享规划管线与文字标注准备层，零重复扫描）
            var matchPipeService = new MatchPipeService(planDb, null)
            {
                OverrideSurveyDatabase = explicitSurveyDb
            };
            MatchPipeCheckReport surveyReport = matchPipeService.InspectPlanVsSurveyPipes(
                ctx,
                explicitSurveyDb,
                existingIssuesById: null,
                progress: progress,
                reusePreparedPlanContext: true);

            string planDwgPath = SafeGetDbPath(planDb);
            string surveyDwgPath = explicitSurveyDb != null
                ? SafeGetDbPath(explicitSurveyDb)
                : (ctx.SurveyDataSource?.FilePath ?? string.Empty);

            var orderedPlanPipes = ctx.PlanPipesById.Values
                .Where(p => p != null && p.Polyline != null && GeometryHelper.IsValidPolylineGeometry(p.Polyline))
                .OrderBy(p => p.Handle, StringComparer.OrdinalIgnoreCase)
                .ToList();

            report.TotalPlanPipeCount = orderedPlanPipes.Count;
            report.InitialTotalPlanLengthMeters = orderedPlanPipes.Sum(p => p.Polyline.Length);
            report.TotalPreviousPipeCount = compareReport?.TotalPreviousPolylines ?? 0;
            report.TotalSurveyRawCount = surveyReport?.SurveyRawPolylineCount ?? 0;
            report.TotalSurveyMergedCount = surveyReport?.SurveyMergedPolylineCount ?? 0;

            // 4. 构建按规划管 Handle 分组的候选 B 与候选 C 索引，并统计同一条 B 被多少条 A 命中（多 A 争用检测）
            var bPairsByPlanHandle = new Dictionary<string, List<HomologousPipeComparisonItem>>(StringComparer.OrdinalIgnoreCase);
            var planClaimantsPerBHandle = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            if (compareReport?.HomologousPairs != null)
            {
                foreach (HomologousPipeComparisonItem pair in compareReport.HomologousPairs)
                {
                    if (pair == null || string.IsNullOrWhiteSpace(pair.PlanHandle) || string.IsNullOrWhiteSpace(pair.PreviousHandle))
                        continue;

                    if (!bPairsByPlanHandle.TryGetValue(pair.PlanHandle, out var list))
                    {
                        list = new List<HomologousPipeComparisonItem>();
                        bPairsByPlanHandle[pair.PlanHandle] = list;
                    }
                    list.Add(pair);

                    if (!planClaimantsPerBHandle.TryGetValue(pair.PreviousHandle, out var claimants))
                    {
                        claimants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        planClaimantsPerBHandle[pair.PreviousHandle] = claimants;
                    }
                    claimants.Add(pair.PlanHandle);
                }
            }

            var cSegsByPlanHandle = new Dictionary<string, List<MatchPipeSegmentCheckItem>>(StringComparer.OrdinalIgnoreCase);
            if (surveyReport?.AllSegmentItems != null)
            {
                foreach (MatchPipeSegmentCheckItem segItem in surveyReport.AllSegmentItems)
                {
                    if (segItem == null || !segItem.IsMatchedToSurvey || string.IsNullOrWhiteSpace(segItem.PlanHandle))
                        continue;

                    if (!cSegsByPlanHandle.TryGetValue(segItem.PlanHandle, out var list))
                    {
                        list = new List<MatchPipeSegmentCheckItem>();
                        cSegsByPlanHandle[segItem.PlanHandle] = list;
                    }
                    list.Add(segItem);
                }
            }

            // 5. 汇总已被已修复（Resolved）规划管线占用的上版 B 句柄，并索引共享准备层中的前置 CHKCUR/CHKATTR 异常详情（O(1) 零重复扫描）
            var hostSession = DocumentSessionManager.GetOrCreateSession(planDb);
            var claimedBMap = SourceRoleRegistry.CollectClaimedPreviousBMap(planDb, hostSession?.ExecutedMaintenanceReceipts);
            var preconditionTextByPipeId = BuildPreconditionTextLookup(ctx.LastPlanTextMatchSummary);
            var preconditionPlanByPipeId = BuildPreconditionPlanLookup(ctx.LastPlanDataCheckReport);

            foreach (EnrichedPlanPipeInfo planInfo in orderedPlanPipes)
            {
                registry.RegisterRole(
                    planDb,
                    planInfo.Handle,
                    PipeSourceRole.PlanA,
                    pipeId: $"A_{planInfo.Handle}",
                    sourceDwgPath: planDwgPath,
                    sourcePipeHandle: planInfo.Handle,
                    originalLayerName: planInfo.LayerName);

                PipeFeature planFeature = BuildPlanPipeFeature(planInfo, planDwgPath);

                var routeCtx = new RouteMatchContext
                {
                    ReviewId = $"REV_{planInfo.Handle}",
                    PlanA = planFeature
                };

                var visualB = new Dictionary<string, CandidateVisualGeometry>(StringComparer.OrdinalIgnoreCase);
                var visualC = new Dictionary<string, CandidateVisualGeometry>(StringComparer.OrdinalIgnoreCase);
                var helperLines = new List<MatchItem>();

                // 5.1 组装同路由候选 B
                if (bPairsByPlanHandle.TryGetValue(planInfo.Handle, out List<HomologousPipeComparisonItem> bPairs) && bPairs.Count > 0)
                {
                    foreach (HomologousPipeComparisonItem pair in bPairs)
                    {
                        ctx.PreviousPolylinesByHandle.TryGetValue(pair.PreviousHandle, out CadPolyline prevPoly);
                        prevLinksByHandle.TryGetValue(pair.PreviousHandle, out AttributeLinkResolution linkRes);

                        PipeFeature bFeat = BuildPreviousPipeFeature(pair, prevPoly, linkRes, prevDwgPath, isPrevReadOnly);
                        routeCtx.CandidatesB.Add(bFeat);

                        var vis = new CandidateVisualGeometry
                        {
                            Handle = pair.PreviousHandle,
                            Role = PipeSourceRole.PreviousB,
                            CurveGeometry = prevPoly?.Geometry
                        };
                        if (linkRes != null && !string.IsNullOrWhiteSpace(linkRes.BlockHandle) &&
                            prevBlockExtentsByBlockHandle.TryGetValue(linkRes.BlockHandle, out var ext))
                        {
                            vis.AttachmentMinPoint = ext.Min;
                            vis.AttachmentMaxPoint = ext.Max;
                        }
                        visualB[pair.PreviousHandle] = vis;

                        if (pair.HelperLine != null)
                        {
                            helperLines.Add(pair.HelperLine);
                        }
                    }

                    if (routeCtx.CandidatesB.Count == 1)
                    {
                        PipeFeature singleB = routeCtx.CandidatesB[0];
                        routeCtx.MatchedB = singleB;
                        if (claimedBMap.TryGetValue(singleB.Handle, out string claimedOwnerA) &&
                            !string.Equals(claimedOwnerA, planInfo.Handle, StringComparison.OrdinalIgnoreCase))
                        {
                            routeCtx.ClaimedByResolvedPlanHandleOnB = claimedOwnerA;
                            routeCtx.MatchModeB = MatchConfirmationMode.AmbiguousMultipleCandidates;
                        }
                        else
                        {
                            bool multiAContention = planClaimantsPerBHandle.TryGetValue(singleB.Handle, out var claimants) && claimants.Count > 1;
                            routeCtx.HasMultiPlanContentionOnB = multiAContention;
                            routeCtx.MatchModeB = multiAContention
                                ? MatchConfirmationMode.AmbiguousMultipleCandidates
                                : MatchConfirmationMode.AutoSingleCandidate;
                        }
                    }
                    else
                    {
                        routeCtx.MatchModeB = MatchConfirmationMode.AmbiguousMultipleCandidates;
                    }
                }
                else
                {
                    routeCtx.MatchModeB = MatchConfirmationMode.UnconfirmedAutoNone;
                }

                // 5.2 组装同路由候选 C（勘测合并管段）
                if (cSegsByPlanHandle.TryGetValue(planInfo.Handle, out List<MatchPipeSegmentCheckItem> cSegs) && cSegs.Count > 0)
                {
                    var distinctCFeatures = new List<PipeFeature>();
                    foreach (MatchPipeSegmentCheckItem seg in cSegs)
                    {
                        PipeFeature cFeat = BuildSurveyPipeFeature(seg, surveyDwgPath);
                        distinctCFeatures.Add(cFeat);

                        LineString cGeom = seg.RawCompareResult?.BestBasePolyline?.Geometry;
                        if (!string.IsNullOrWhiteSpace(cFeat.Handle))
                        {
                            visualC[cFeat.Handle] = new CandidateVisualGeometry
                            {
                                Handle = cFeat.Handle,
                                Role = PipeSourceRole.SurveyC,
                                CurveGeometry = cGeom
                            };
                        }

                        if (seg.HelperLine != null)
                        {
                            helperLines.Add(seg.HelperLine);
                        }
                    }

                    routeCtx.CandidatesC.AddRange(distinctCFeatures);

                    if (distinctCFeatures.Count == 1)
                    {
                        routeCtx.MatchedC = distinctCFeatures[0];
                        routeCtx.MatchModeC = MatchConfirmationMode.AutoSingleCandidate;
                    }
                    else
                    {
                        // 多段勘测匹配：若全部为可比圆管、管径完全一致且区间不重叠（仅为微小间断的同规格现状管），合并为唯一候选；
                        // 若存在跨段变径、渠箱或并行多管重叠，则严格判定为 AmbiguousMultipleCandidates (E002)！
                        bool allSameComparableDiameter =
                            distinctCFeatures.All(f => f.Diameter != null && f.Diameter.IsComparableCircular && f.Diameter.WidthMm.HasValue) &&
                            distinctCFeatures.Select(f => Math.Round(f.Diameter.WidthMm.Value, 1)).Distinct().Count() == 1 &&
                            !HasOverlappingTargetIntervals(cSegs);

                        if (allSameComparableDiameter)
                        {
                            PipeFeature mergedC = distinctCFeatures[0];
                            string combinedHandles = string.Join(",", distinctCFeatures.Select(f => f.Handle).Distinct(StringComparer.OrdinalIgnoreCase));
                            mergedC.Attributes["ALL_MATCHED_HANDLES"] = combinedHandles;
                            routeCtx.MatchedC = mergedC;
                            routeCtx.MatchModeC = MatchConfirmationMode.AutoSingleCandidate;
                        }
                        else
                        {
                            routeCtx.MatchModeC = MatchConfirmationMode.AmbiguousMultipleCandidates;
                        }
                    }
                }
                else
                {
                    routeCtx.MatchModeC = MatchConfirmationMode.UnconfirmedAutoNone;
                }

                // 5.3 应用已保存的人工确认/选定覆盖项（若存在）
                MaintenanceUserOverride userOverride = null;
                string issueId = $"{DefaultRuleId}:{planInfo.Handle}:0";

                if (existingOverridesByPlanHandle != null &&
                    existingOverridesByPlanHandle.TryGetValue(planInfo.Handle, out MaintenanceUserOverride explicitOv))
                {
                    userOverride = explicitOv;
                }
                else if (existingItemsByIssueId != null &&
                         existingItemsByIssueId.TryGetValue(issueId, out CheckIssueItem prevIssue) &&
                         prevIssue?.RulePayload is MaintenanceIssuePayload prevPayload)
                {
                    userOverride = prevPayload.UserOverride;
                }

                ApplyUserOverrideToContext(routeCtx, userOverride, claimedBMap);

                // 5.4 执行规则引擎评估并封装 CheckIssueItem
                RuleEvaluationResult eval = _ruleEngine.Evaluate(routeCtx, profile.SpecialtyCode);
                ApplySelectedCaseOverride(eval, userOverride, specialtyCode);

                Point3d repLocation = GetMidPointOfLineString(planInfo.Polyline.Geometry);
                preconditionTextByPipeId.TryGetValue(planInfo.PipeId, out PipeAttachmentMatchItem preTextItem);
                preconditionPlanByPipeId.TryGetValue(planInfo.PipeId, out PreCheckItem prePlanItem);

                var payload = new MaintenanceIssuePayload
                {
                    ReviewId = routeCtx.ReviewId,
                    SpecialtyCode = profile.SpecialtyCode,
                    PlanDwgPath = planDwgPath,
                    PreviousDwgPath = prevDwgPath,
                    SurveyDwgPath = surveyDwgPath,
                    MatchContext = routeCtx,
                    Evaluation = eval,
                    UserOverride = userOverride ?? new MaintenanceUserOverride(),
                    VisualGeometriesB = visualB,
                    VisualGeometriesC = visualC,
                    ClaimedPreviousBByHandle = new Dictionary<string, string>(claimedBMap, StringComparer.OrdinalIgnoreCase),
                    PreconditionTextMatchItem = preTextItem,
                    PreconditionPlanCheckItem = prePlanItem
                };

                var peerPlanIds = new List<ObjectId>();
                var seenPeerIds = new HashSet<ObjectId> { planInfo.PipeId };
                if (!string.IsNullOrWhiteSpace(routeCtx.ClaimedByResolvedPlanHandleOnB))
                {
                    ObjectId ownerOid = CadMaintenanceExecutor.TryResolveObjectIdByHandle(planDb, routeCtx.ClaimedByResolvedPlanHandleOnB);
                    if (!ownerOid.IsNull && ownerOid.IsValid && !ownerOid.IsErased && seenPeerIds.Add(ownerOid))
                    {
                        peerPlanIds.Add(ownerOid);
                    }
                }
                if (routeCtx.HasMultiPlanContentionOnB &&
                    routeCtx.MatchedB != null &&
                    !string.IsNullOrWhiteSpace(routeCtx.MatchedB.Handle) &&
                    planClaimantsPerBHandle.TryGetValue(routeCtx.MatchedB.Handle, out HashSet<string> rivalHandles))
                {
                    foreach (string rivalH in rivalHandles)
                    {
                        if (string.IsNullOrWhiteSpace(rivalH) ||
                            string.Equals(rivalH, planInfo.Handle, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        ObjectId rivalOid = CadMaintenanceExecutor.TryResolveObjectIdByHandle(planDb, rivalH);
                        if (!rivalOid.IsNull && rivalOid.IsValid && !rivalOid.IsErased && seenPeerIds.Add(rivalOid))
                        {
                            peerPlanIds.Add(rivalOid);
                        }
                    }
                }

                var issueItem = new CheckIssueItem
                {
                    IssueId = issueId,
                    RuleId = DefaultRuleId,
                    RuleName = DefaultRuleName,
                    Type = eval.RecommendedStatus == IssueReviewStatus.Pending && eval.ErrorCode == "E002"
                        ? ProblemType.OneToMany
                        : ProblemType.DirectionConflict,
                    Level = eval.RecommendedStatus == IssueReviewStatus.Pending
                        ? ProblemLevel.Error
                        : ProblemLevel.Warning,
                    TargetObjectId = planInfo.PipeId,
                    TargetHandle = planInfo.Handle,
                    LayerName = planInfo.LayerName,
                    PeerReferenceObjectIds = peerPlanIds,
                    Location = repLocation,
                    Diameter = planFeature.Diameter?.WidthMm ?? planInfo.EffectiveDiameter ?? 0.0,
                    Description = eval.ObjectiveDescription,
                    Remark = eval.ObjectiveDescription,
                    Solution = eval.HelpSolution,
                    Status = eval.RecommendedStatus,
                    PossibleMatches = helperLines,
                    RulePayload = payload
                };

                // 单管线前置顺序短路透传：若当前管线因前置 CHKCUR（图层不合规）或 CHKATTR（缺文字标注/多段共标）被阻断，
                // 直接将共享准备层的前置诊断、候选标注与占用参考管线透传至本行，支持在 CHKRULE 右键就地修复并自动重算。
                ApplyPreconditionDiagnosticsToIssue(issueItem, payload, eval);

                // 若先前已被人工标记为 Ignored 或已执行完成 Resolved，保留人工归档状态
                if (existingItemsByIssueId != null &&
                    existingItemsByIssueId.TryGetValue(issueId, out CheckIssueItem oldItem) &&
                    oldItem != null &&
                    (oldItem.Status == IssueReviewStatus.Ignored || oldItem.Status == IssueReviewStatus.Resolved))
                {
                    issueItem.Status = oldItem.Status;
                    if (!string.IsNullOrWhiteSpace(oldItem.Remark))
                        issueItem.Remark = oldItem.Remark;
                }

                report.AllReviewItems.Add(issueItem);
                if (!planInfo.PipeId.IsNull)
                {
                    report.IssueMap[planInfo.PipeId] = issueItem;
                }

                // 统计分布
                if (issueItem.Status == IssueReviewStatus.ToRecheck)
                {
                    report.AutoReadyToRecheckCount++;
                    string cid = payload.SelectedCandidate?.CaseId ?? "UNKNOWN";
                    report.CountByRecommendedCase[cid] =
                        (report.CountByRecommendedCase.TryGetValue(cid, out int cc) ? cc : 0) + 1;
                }
                else if (issueItem.Status == IssueReviewStatus.Pending)
                {
                    report.PendingManualReviewCount++;
                    string ec = !string.IsNullOrWhiteSpace(eval.ErrorCode) ? eval.ErrorCode : "UNCLASSIFIED";
                    report.CountByErrorCode[ec] =
                        (report.CountByErrorCode.TryGetValue(ec, out int ce) ? ce : 0) + 1;
                }
            }

            return report;
        }

        /// <summary>
        /// 当业务人员在右键菜单中更新了某条记录的同路由配对确认（指定 B/C、确认无 B/C）或手工选定冲突 CASE 后，
        /// 无需重跑全图空间索引，直接基于内存上下文毫秒级刷新该行的规则结论与四态状态。
        /// </summary>
        public RuleEvaluationResult ReevaluateSingleIssue(CheckIssueItem issueItem)
        {
            if (issueItem == null || !(issueItem.RulePayload is MaintenanceIssuePayload payload) || payload.MatchContext == null)
                return null;

            ApplyUserOverrideToContext(payload.MatchContext, payload.UserOverride, payload.ClaimedPreviousBByHandle);
            RuleEvaluationResult eval = _ruleEngine.Evaluate(payload.MatchContext, payload.SpecialtyCode);
            ApplySelectedCaseOverride(eval, payload.UserOverride, payload.SpecialtyCode);

            payload.Evaluation = eval;
            issueItem.Status = eval.RecommendedStatus;
            issueItem.Description = eval.ObjectiveDescription;
            issueItem.Remark = eval.ObjectiveDescription;
            issueItem.Solution = eval.HelpSolution;
            issueItem.Level = eval.RecommendedStatus == IssueReviewStatus.Pending
                ? ProblemLevel.Error
                : ProblemLevel.Warning;

            ApplyPreconditionDiagnosticsToIssue(issueItem, payload, eval);

            return eval;
        }

        private static Dictionary<ObjectId, PipeAttachmentMatchItem> BuildPreconditionTextLookup(PipeSpatialMatchSummary summary)
        {
            var dict = new Dictionary<ObjectId, PipeAttachmentMatchItem>();
            if (summary == null)
                return dict;

            if (summary.UnmatchedPipes != null)
            {
                foreach (var item in summary.UnmatchedPipes)
                {
                    if (item?.Pipe != null && !item.Pipe.PipeId.IsNull)
                    {
                        dict[item.Pipe.PipeId] = item;
                    }
                }
            }

            if (summary.ConflictMatches != null)
            {
                foreach (var item in summary.ConflictMatches)
                {
                    if (item?.Pipe != null && !item.Pipe.PipeId.IsNull && !dict.ContainsKey(item.Pipe.PipeId))
                    {
                        dict[item.Pipe.PipeId] = item;
                    }
                }
            }

            if (summary.UniqueMatches != null)
            {
                foreach (var item in summary.UniqueMatches)
                {
                    if (item?.Pipe != null && !item.Pipe.PipeId.IsNull &&
                        item.MatchedAttachment?.Attributes != null &&
                        item.MatchedAttachment.Attributes.ContainsKey("IRREGULAR_LABEL") &&
                        !dict.ContainsKey(item.Pipe.PipeId))
                    {
                        dict[item.Pipe.PipeId] = item;
                    }
                }
            }

            return dict;
        }

        private static Dictionary<ObjectId, PreCheckItem> BuildPreconditionPlanLookup(PlanDataCheckReport report)
        {
            var dict = new Dictionary<ObjectId, PreCheckItem>();
            if (report == null)
                return dict;

            if (report.NonStandardLayerItems != null)
            {
                foreach (var item in report.NonStandardLayerItems)
                {
                    if (item != null && !item.TargetObjectId.IsNull)
                    {
                        dict[item.TargetObjectId] = item;
                    }
                }
            }

            if (report.ColorLayerMismatchItems != null)
            {
                foreach (var item in report.ColorLayerMismatchItems)
                {
                    if (item != null && !item.TargetObjectId.IsNull && !dict.ContainsKey(item.TargetObjectId))
                    {
                        dict[item.TargetObjectId] = item;
                    }
                }
            }

            return dict;
        }

        /// <summary>
        /// 按单管线前置顺序短路规则将 CHKCUR / CHKATTR 的前置问题诊断与高亮引用透传至 CHKRULE 行，
        /// 当该行就地修复后自动清空前置标记与旧文字标注高亮。
        /// </summary>
        internal static void ApplyPreconditionDiagnosticsToIssue(
            CheckIssueItem issueItem,
            MaintenanceIssuePayload payload,
            RuleEvaluationResult eval)
        {
            if (issueItem == null || payload == null || eval == null)
                return;

            PipeFeature planA = payload.MatchContext?.PlanA;
            bool isBoxCulvertPlanA =
                planA?.Diameter != null &&
                planA.Diameter.RawWidth.HasValue && planA.Diameter.RawWidth.Value > 1e-3 &&
                planA.Diameter.RawHeight.HasValue && planA.Diameter.RawHeight.Value > 1e-3;
            bool isMissingPlanDiameter =
                eval.RecommendedStatus == IssueReviewStatus.Pending &&
                string.Equals(eval.ErrorCode, MaintenanceRuleEngine.ErrorUncomparableDiameter, StringComparison.OrdinalIgnoreCase) &&
                !isBoxCulvertPlanA &&
                (planA?.Diameter == null || !planA.Diameter.IsComparableCircular || !planA.Diameter.WidthMm.HasValue);

            bool isUnknownPlanCategory =
                eval.RecommendedStatus == IssueReviewStatus.Pending &&
                string.Equals(eval.ErrorCode, MaintenanceRuleEngine.ErrorRuleConflictOrUncovered, StringComparison.OrdinalIgnoreCase) &&
                planA != null &&
                planA.PlanCategory == PlanPipeCategory.Unknown;

            if (isUnknownPlanCategory)
            {
                payload.PreconditionStage = PlanDataCheckService.DefaultRuleId;
                string preDesc = payload.PreconditionPlanCheckItem != null &&
                                 !string.IsNullOrWhiteSpace(payload.PreconditionPlanCheckItem.Description)
                    ? payload.PreconditionPlanCheckItem.Description
                    : eval.ObjectiveDescription;
                issueItem.Description = $"[E005] [前置-新版数据核查] {preDesc}";
                issueItem.Remark = issueItem.Description;
                issueItem.Solution = "当前规划管线图层无法识别规划状态；请右键直接【移入推荐标准图层】或先执行 1. 新版数据核查 (CHKCUR)，修复后将自动重算本行维护方案";
                return;
            }

            if (isMissingPlanDiameter)
            {
                payload.PreconditionStage = MatchGroupService.DefaultRuleId;
                PipeAttachmentMatchItem tm = payload.PreconditionTextMatchItem;
                if (tm != null && !string.IsNullOrWhiteSpace(tm.Description))
                {
                    issueItem.Description = $"[E001] [前置-图属标注核查] {tm.Description}";
                    issueItem.Remark = issueItem.Description;

                    bool hasCandidates =
                        (tm.CandidateTextAnnotations != null && tm.CandidateTextAnnotations.Count > 0) ||
                        (tm.MatchedAttachment != null && !tm.MatchedAttachment.AttachmentId.IsNull);

                    issueItem.Solution = hasCandidates
                        ? "当前规划管线尚未关联有效文字标注（无法读取管径）；请右键直接关联候选文字标注或【图面拾取标注关联...】，关联后将自动重算本行维护方案"
                        : "当前规划管线周边未找到有效文字标注；请右键点击【图面拾取标注关联...】或在图面补充规范管径标注后刷新重算";

                    // 同步透传候选文字标注（如 162）与占用管线（如 102），使 CHKRULE 单击该行也能在图面完整标出 105+162+102
                    var related = issueItem.RelatedObjectIds ?? (issueItem.RelatedObjectIds = new List<ObjectId>());
                    related.Clear();
                    var seenRel = new HashSet<ObjectId>();
                    if (tm.MatchedAttachment != null && !tm.MatchedAttachment.AttachmentId.IsNull && seenRel.Add(tm.MatchedAttachment.AttachmentId))
                    {
                        related.Add(tm.MatchedAttachment.AttachmentId);
                    }
                    if (tm.CandidateTextAnnotations != null)
                    {
                        foreach (var cand in tm.CandidateTextAnnotations)
                        {
                            if (cand != null && !cand.AttachmentId.IsNull && seenRel.Add(cand.AttachmentId))
                            {
                                related.Add(cand.AttachmentId);
                            }
                        }
                    }

                    if (tm.PeerReferenceObjectIds != null && tm.PeerReferenceObjectIds.Count > 0)
                    {
                        var peers = issueItem.PeerReferenceObjectIds ?? (issueItem.PeerReferenceObjectIds = new List<ObjectId>());
                        foreach (ObjectId pid in tm.PeerReferenceObjectIds)
                        {
                            if (!pid.IsNull && !peers.Contains(pid))
                            {
                                peers.Add(pid);
                            }
                        }
                    }
                }
                else
                {
                    issueItem.Solution = "当前规划管线缺少可比较管径；请右键点击【图面拾取标注关联...】或在图面补充规范管径标注后刷新重算";
                }
                return;
            }

            // 前置问题已清除：复位 PreconditionStage 并清理旧前置文字标注引用
            if (!string.IsNullOrEmpty(payload.PreconditionStage))
            {
                payload.PreconditionStage = string.Empty;
                issueItem.RelatedObjectIds?.Clear();
            }
        }

        public static void ApplyUserOverrideToContext(
            RouteMatchContext ctx,
            MaintenanceUserOverride ov,
            IDictionary<string, string> claimedBMap = null)
        {
            if (ctx == null || ov == null)
                return;

            if (ov.ConfirmNoB == true)
            {
                ctx.MatchedB = null;
                ctx.MatchModeB = MatchConfirmationMode.ConfirmedNoneExists;
                ctx.HasMultiPlanContentionOnB = false;
                ctx.ClaimedByResolvedPlanHandleOnB = string.Empty;
            }
            else if (!string.IsNullOrWhiteSpace(ov.SelectedBHandle) && ctx.CandidatesB != null)
            {
                PipeFeature chosenB = ctx.CandidatesB.FirstOrDefault(b =>
                    string.Equals(b.Handle, ov.SelectedBHandle.Trim(), StringComparison.OrdinalIgnoreCase));
                if (chosenB != null)
                {
                    ctx.MatchedB = chosenB;
                    ctx.HasMultiPlanContentionOnB = false;

                    string curPlanH = ctx.PlanA?.Handle ?? string.Empty;
                    if (claimedBMap != null &&
                        claimedBMap.TryGetValue(chosenB.Handle, out string ownerA) &&
                        !string.Equals(ownerA, curPlanH, StringComparison.OrdinalIgnoreCase))
                    {
                        ctx.ClaimedByResolvedPlanHandleOnB = ownerA;
                        ctx.MatchModeB = MatchConfirmationMode.AmbiguousMultipleCandidates;
                    }
                    else
                    {
                        ctx.ClaimedByResolvedPlanHandleOnB = string.Empty;
                        ctx.MatchModeB = MatchConfirmationMode.ConfirmedSpecificTarget;
                    }
                }
            }

            if (ov.ConfirmNoC == true)
            {
                ctx.MatchedC = null;
                ctx.MatchModeC = MatchConfirmationMode.ConfirmedNoneExists;
            }
            else if (!string.IsNullOrWhiteSpace(ov.SelectedCHandle) && ctx.CandidatesC != null)
            {
                PipeFeature chosenC = ctx.CandidatesC.FirstOrDefault(c =>
                    string.Equals(c.Handle, ov.SelectedCHandle.Trim(), StringComparison.OrdinalIgnoreCase));
                if (chosenC != null)
                {
                    ctx.MatchedC = chosenC;
                    ctx.MatchModeC = MatchConfirmationMode.ConfirmedSpecificTarget;
                }
            }

            if (ov.ConfirmSurveyAsOriginalPipeForExpand.HasValue)
            {
                ctx.ConfirmSurveyAsOriginalPipeForExpand = ov.ConfirmSurveyAsOriginalPipeForExpand.Value;
            }
        }

        private void ApplySelectedCaseOverride(RuleEvaluationResult eval, MaintenanceUserOverride ov, string specialtyCode)
        {
            if (eval == null || ov == null || string.IsNullOrWhiteSpace(ov.SelectedCaseId))
                return;

            // 支持对 E005（规则交叉 / 三方冲突 / 未命中标准规则）以及 E001（非圆管渠箱等不可比断面）进行人工选定处置方案（BUG-23）
            bool allowManualCase =
                string.Equals(eval.ErrorCode, MaintenanceRuleEngine.ErrorRuleConflictOrUncovered, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(eval.ErrorCode, MaintenanceRuleEngine.ErrorUncomparableDiameter, StringComparison.OrdinalIgnoreCase);

            if (!allowManualCase)
                return;

            string targetCaseId = ov.SelectedCaseId.Trim();
            ReviewCaseCandidate chosen = eval.Candidates?.FirstOrDefault(c =>
                string.Equals(c.CaseId, targetCaseId, StringComparison.OrdinalIgnoreCase));

            if (chosen == null && eval.MatchContext != null)
            {
                var manualCands = _ruleEngine.BuildManualOverrideCandidates(eval.MatchContext, specialtyCode);
                chosen = manualCands.FirstOrDefault(c =>
                    string.Equals(c.CaseId, targetCaseId, StringComparison.OrdinalIgnoreCase));
                if (chosen != null)
                {
                    if (eval.Candidates == null)
                        eval.Candidates = new List<ReviewCaseCandidate>();
                    if (!eval.Candidates.Any(c => string.Equals(c.CaseId, chosen.CaseId, StringComparison.OrdinalIgnoreCase)))
                        eval.Candidates.Add(chosen);
                }
            }

            if (chosen != null)
            {
                eval.PrimaryRecommendation = chosen;
                eval.ErrorCode = string.Empty;
                eval.RecommendedStatus = IssueReviewStatus.ToRecheck;
                eval.ObjectiveDescription =
                    $"[{chosen.CaseId} 人工选定->{chosen.PlanResultCategory}] {MaintenanceRuleEngine.FormatFactSummary(eval.MatchContext)}";
                eval.HelpSolution =
                    $"已人工选定执行 {chosen.FormatActionPreview()}；右键点击【确认并执行方案】完成新版与上版图纸同步更新";
            }
        }

        /// <summary>
        /// 当规划管线在 CHKATTR（关联文字标注）或 CHKCUR（移入标准图层）发生修改或撤销后，
        /// 将最新的 <see cref="EnrichedPlanPipeInfo"/>（管径、坡度、管长、图层与规划分类）同步回 <see cref="PipeFeature"/>，
        /// 供 <see cref="ReevaluateSingleIssue"/> 毫秒级联动刷新 CHKRULE 对应行。
        /// </summary>
        public static void SyncPlanFeatureFromEnrichedInfo(PipeFeature planFeature, EnrichedPlanPipeInfo planInfo)
        {
            if (planFeature == null || planInfo == null)
                return;

            if (!string.IsNullOrWhiteSpace(planInfo.LayerName))
            {
                planFeature.LayerName = planInfo.LayerName;
            }

            PlanPipeCategory category = PipeFeature.ParsePlanCategory(planInfo.ResolvedCategoryId);
            if (category == PlanPipeCategory.Unknown)
            {
                category = PipeFeature.ParsePlanCategory(planInfo.LayerName);
            }
            planFeature.PlanCategory = category;

            var attrs = planFeature.Attributes ?? (planFeature.Attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

            if (planInfo.TextSlope.HasValue)
                attrs["PD"] = $"{planInfo.TextSlope.Value:0.##}";
            else if (planInfo.CanExemptMissingPlanAnnotation && planInfo.InheritedSlope.HasValue)
                attrs["PD"] = $"{planInfo.InheritedSlope.Value:0.##}";
            else
                attrs.Remove("PD");

            if (planInfo.TextLength.HasValue)
                attrs["LEN"] = $"{planInfo.TextLength.Value:0.##}";
            else
                attrs.Remove("LEN");

            if (!string.IsNullOrWhiteSpace(planInfo.RawLabelText))
                attrs["RAW_LABEL"] = planInfo.RawLabelText;
            else
                attrs.Remove("RAW_LABEL");

            DiameterNormalizationResult normDiam;
            if (!string.IsNullOrWhiteSpace(planInfo.RawLabelText))
            {
                normDiam = DiameterNormalizer.Normalize(planInfo.RawLabelText);
                attrs["DIAMETER_SOURCE"] = "PLAN_TEXT";
            }
            else if (planInfo.TextDiameter.HasValue)
            {
                normDiam = DiameterNormalizer.Normalize($"{planInfo.TextDiameter.Value:0}");
                attrs["DIAMETER_SOURCE"] = "PLAN_TEXT";
            }
            else if (planInfo.CanExemptMissingPlanAnnotation && planInfo.InheritedDiameter.HasValue)
            {
                string inheritedW = $"{planInfo.InheritedDiameter.Value:0}";
                string inheritedH = planInfo.InheritedHeight.HasValue && planInfo.InheritedHeight.Value > 1e-3
                    ? $"{planInfo.InheritedHeight.Value:0}"
                    : "0";
                if (planInfo.Inherited19Attributes != null)
                {
                    if (planInfo.Inherited19Attributes.TryGetValue("WIDTH", out string rawW) && !string.IsNullOrWhiteSpace(rawW))
                        inheritedW = rawW;
                    if (planInfo.Inherited19Attributes.TryGetValue("HEITH", out string rawH) && !string.IsNullOrWhiteSpace(rawH))
                        inheritedH = rawH;
                }

                normDiam = DiameterNormalizer.Normalize(inheritedW, inheritedH);
                attrs["DIAMETER_SOURCE"] = "INHERITED_B";
            }
            else
            {
                normDiam = DiameterNormalizer.Normalize(string.Empty);
                attrs.Remove("DIAMETER_SOURCE");
            }

            planFeature.Diameter = normDiam;
        }

        private static PipeFeature BuildPlanPipeFeature(EnrichedPlanPipeInfo planInfo, string planDwgPath)
        {
            var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // 若满足上版同源免标补全条件，先挂载高程/埋深/材质/坡度等工程背景属性（排除 SJLY/GHZT/LEN/WIDTH/YWIDTH 留给业务规则赋值）
            if (planInfo.CanExemptMissingPlanAnnotation && planInfo.Inherited19Attributes != null)
            {
                foreach (var kvp in planInfo.Inherited19Attributes)
                {
                    if (string.IsNullOrWhiteSpace(kvp.Key) || string.IsNullOrWhiteSpace(kvp.Value))
                        continue;

                    if (string.Equals(kvp.Key, "SJLY", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(kvp.Key, "GHZT", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(kvp.Key, "LEN", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(kvp.Key, "WIDTH", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(kvp.Key, "YWIDTH", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    attrs[kvp.Key] = kvp.Value;
                }
            }

            if (planInfo.TextSlope.HasValue)
                attrs["PD"] = $"{planInfo.TextSlope.Value:0.##}";
            else if (planInfo.CanExemptMissingPlanAnnotation && planInfo.InheritedSlope.HasValue)
                attrs["PD"] = $"{planInfo.InheritedSlope.Value:0.##}";

            if (planInfo.TextLength.HasValue)
                attrs["LEN"] = $"{planInfo.TextLength.Value:0.##}";

            if (!string.IsNullOrWhiteSpace(planInfo.FlowDirectionCode))
            {
                attrs["LX"] = planInfo.FlowDirectionCode;
            }
            else if (!planInfo.HasFlowArrowConflict &&
                     planInfo.HasHomologousPreviousMatch &&
                     planInfo.Inherited19Attributes != null &&
                     planInfo.Inherited19Attributes.TryGetValue("LX", out string prevLx) &&
                     !string.IsNullOrWhiteSpace(prevLx))
            {
                attrs["LX"] = Core.AttributeEditor.PipeAttributeSchemaReader.NormalizeToStoredCode("LX", prevLx);
            }

            if (!string.IsNullOrWhiteSpace(planInfo.RawLabelText))
                attrs["RAW_LABEL"] = planInfo.RawLabelText;

            DiameterNormalizationResult normDiam;
            if (!string.IsNullOrWhiteSpace(planInfo.RawLabelText))
            {
                normDiam = DiameterNormalizer.Normalize(planInfo.RawLabelText);
                attrs["DIAMETER_SOURCE"] = "PLAN_TEXT";
            }
            else if (planInfo.TextDiameter.HasValue)
            {
                normDiam = DiameterNormalizer.Normalize($"{planInfo.TextDiameter.Value:0}");
                attrs["DIAMETER_SOURCE"] = "PLAN_TEXT";
            }
            else if (planInfo.CanExemptMissingPlanAnnotation && planInfo.InheritedDiameter.HasValue)
            {
                string inheritedW = $"{planInfo.InheritedDiameter.Value:0}";
                string inheritedH = planInfo.InheritedHeight.HasValue && planInfo.InheritedHeight.Value > 1e-3
                    ? $"{planInfo.InheritedHeight.Value:0}"
                    : "0";
                if (planInfo.Inherited19Attributes != null)
                {
                    if (planInfo.Inherited19Attributes.TryGetValue("WIDTH", out string rawW) && !string.IsNullOrWhiteSpace(rawW))
                        inheritedW = rawW;
                    if (planInfo.Inherited19Attributes.TryGetValue("HEITH", out string rawH) && !string.IsNullOrWhiteSpace(rawH))
                        inheritedH = rawH;
                }

                normDiam = DiameterNormalizer.Normalize(inheritedW, inheritedH);
                attrs["DIAMETER_SOURCE"] = "INHERITED_B";
                if (!string.IsNullOrWhiteSpace(planInfo.HomologousPreviousHandle))
                    attrs["HOMOLOGOUS_B_HANDLE"] = planInfo.HomologousPreviousHandle;
            }
            else
            {
                normDiam = DiameterNormalizer.Normalize(string.Empty);
            }

            PlanPipeCategory category = PipeFeature.ParsePlanCategory(planInfo.ResolvedCategoryId);
            if (category == PlanPipeCategory.Unknown)
            {
                category = PipeFeature.ParsePlanCategory(planInfo.LayerName);
            }

            return new PipeFeature
            {
                PipeId = $"A_{planInfo.Handle}",
                Role = PipeSourceRole.PlanA,
                Handle = planInfo.Handle,
                SourceDwgPath = planDwgPath,
                LayerName = planInfo.LayerName,
                PlanCategory = category,
                Diameter = normDiam,
                GeometryLengthMeters = planInfo.Polyline?.Length ?? 0.0,
                Attributes = attrs
            };
        }

        private static PipeFeature BuildPreviousPipeFeature(
            HomologousPipeComparisonItem pair,
            CadPolyline prevPoly,
            AttributeLinkResolution linkRes,
            string prevDwgPath,
            bool isPrevReadOnly)
        {
            var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (pair.Inherited19Attributes != null)
            {
                foreach (var kvp in pair.Inherited19Attributes)
                {
                    attrs[kvp.Key] = kvp.Value;
                }
            }
            if (linkRes?.Attributes != null)
            {
                foreach (var kvp in linkRes.Attributes)
                {
                    attrs[kvp.Key] = kvp.Value;
                }
            }

            attrs.TryGetValue("WIDTH", out string widthStr);
            attrs.TryGetValue("HEITH", out string heightStr);
            if (string.IsNullOrWhiteSpace(widthStr) && pair.PreviousDiameter.HasValue)
            {
                widthStr = $"{pair.PreviousDiameter.Value:0}";
            }

            return new PipeFeature
            {
                PipeId = $"B_{pair.PreviousHandle}",
                Role = PipeSourceRole.PreviousB,
                Handle = pair.PreviousHandle,
                SourceDwgPath = prevDwgPath,
                LayerName = pair.PreviousLayerName ?? prevPoly?.LayerName ?? string.Empty,
                HasValidUniqueAttributeLink = linkRes != null && linkRes.IsValidUniqueLink,
                AttributeBlockHandle = linkRes?.BlockHandle ?? string.Empty,
                IsReadOnlyTarget = isPrevReadOnly,
                Diameter = DiameterNormalizer.Normalize(widthStr, heightStr),
                GeometryLengthMeters = pair.PreviousLength,
                Attributes = attrs
            };
        }

        private static PipeFeature BuildSurveyPipeFeature(MatchPipeSegmentCheckItem seg, string surveyDwgPath)
        {
            string primaryHandle = seg.SurveyHandles != null && seg.SurveyHandles.Count > 0
                ? seg.SurveyHandles[0]
                : $"SEG_{seg.SubIndex}";
            string joinedHandles = seg.SurveyHandles != null && seg.SurveyHandles.Count > 0
                ? string.Join(",", seg.SurveyHandles.Take(4)) + (seg.SurveyHandles.Count > 4 ? $"等{seg.SurveyHandles.Count}段" : "")
                : primaryHandle;

            string widthStr = seg.SurveyDiameter.HasValue ? $"{seg.SurveyDiameter.Value:0}" : string.Empty;
            string heightStr = seg.SurveyHeight.HasValue ? $"{seg.SurveyHeight.Value:0}" : "0";

            var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["WIDTH"] = widthStr,
                ["HEITH"] = heightStr,
                ["SURVEY_HANDLES"] = seg.SurveyHandles != null ? string.Join(",", seg.SurveyHandles) : string.Empty
            };

            return new PipeFeature
            {
                PipeId = $"C_{primaryHandle}",
                Role = PipeSourceRole.SurveyC,
                Handle = joinedHandles,
                SourceDwgPath = surveyDwgPath,
                LayerName = seg.RawCompareResult?.BestBasePolyline?.LayerName ?? "勘测管",
                Diameter = DiameterNormalizer.Normalize(widthStr, heightStr),
                GeometryLengthMeters = seg.RawCompareResult?.BestBasePolyline?.Length ?? 0.0,
                Attributes = attrs
            };
        }

        private static bool HasOverlappingTargetIntervals(IList<MatchPipeSegmentCheckItem> segs)
        {
            if (segs == null || segs.Count <= 1)
                return false;

            var ordered = segs
                .Where(s => s?.TargetInterval != null)
                .OrderBy(s => s.TargetInterval.Start)
                .ToList();

            for (int i = 0; i < ordered.Count - 1; i++)
            {
                double overlap = ordered[i].TargetInterval.End - ordered[i + 1].TargetInterval.Start;
                if (overlap > 1.0)
                    return true;
            }
            return false;
        }

        private static Dictionary<string, (Point3d Min, Point3d Max)> CaptureBlockExtents(
            Database db,
            IEnumerable<AttributeLinkResolution> resolutions)
        {
            var dict = new Dictionary<string, (Point3d Min, Point3d Max)>(StringComparer.OrdinalIgnoreCase);
            if (db == null || resolutions == null)
                return dict;

            try
            {
                using (OpenCloseTransaction tr = db.TransactionManager.StartOpenCloseTransaction())
                {
                    foreach (AttributeLinkResolution res in resolutions)
                    {
                        if (res == null || res.BlockId.IsNull || !res.BlockId.IsValid || res.BlockId.IsErased ||
                            string.IsNullOrWhiteSpace(res.BlockHandle))
                            continue;

                        if (tr.GetObject(res.BlockId, OpenMode.ForRead, false) is BlockReference br)
                        {
                            try
                            {
                                Extents3d ext = br.GeometricExtents;
                                dict[res.BlockHandle] = (ext.MinPoint, ext.MaxPoint);
                            }
                            catch
                            {
                                Point3d p = br.Position;
                                dict[res.BlockHandle] = (new Point3d(p.X - 1.5, p.Y - 1.5, p.Z), new Point3d(p.X + 1.5, p.Y + 1.5, p.Z));
                            }
                        }
                    }
                }
            }
            catch
            {
                // Ignore
            }

            return dict;
        }

        private static Point3d GetMidPointOfLineString(LineString line)
        {
            if (line == null || line.IsEmpty || line.Coordinates == null || line.Coordinates.Length == 0)
                return Point3d.Origin;

            Coordinate[] coords = line.Coordinates;
            if (coords.Length == 1)
                return new Point3d(coords[0].X, coords[0].Y, 0.0);

            int mid = coords.Length / 2;
            Coordinate a = coords[Math.Max(0, mid - 1)];
            Coordinate b = coords[mid];
            return new Point3d((a.X + b.X) * 0.5, (a.Y + b.Y) * 0.5, 0.0);
        }

        private static string SafeGetDbPath(Database db)
        {
            if (db == null)
                return string.Empty;
            try
            {
                return db.Filename ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}
