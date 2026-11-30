using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using NetTopologySuite.Geometries;
using process_pipeline.Core.Config;
using process_pipeline.Core.DataSource;
using process_pipeline.Forms;
using process_pipeline.Geometry;
using process_pipeline.Models;
using process_pipeline.Utils;
using AcadDb = Autodesk.AutoCAD.DatabaseServices;

namespace process_pipeline.Core.PreCheck
{
    /// <summary>
    /// 规划数据自身合规核查与属性预组装服务（Stage 4 Commit 4.1 & 4.2, Stage 8 Commit 8.1）。
    /// 
    /// 核心职责：
    /// 1. 颜色优先 + 图层名双重一致性核查：
    ///    - 按“颜色优先级高于图层名”原则判定每根规划管线的业务类别（规划新建管 ACI=1 红 / 现状管 ACI=5 蓝 / 规划改扩建管 ACI=6 洋红）；
    ///    - 当图元有效颜色与所属图层标准颜色不一致（如 3-污水管-现状 中的 4 条绿色 ACI=3 管线：Handle 139, 213, 241, 242）时，生成待核查问题项；
    /// 2. 退化几何核查：
    ///    - 自动识别规划图层中长度为 0（或近似为 0）的退化闭合线/零长度线（如 Handle=184）；
    /// 3. 富化属性写入上下文：
    ///    - 将所有有效规划管线的分类结果（CATEGORY_ID / GHZT）及提取出的 CadPolyline 同步写入 <see cref="PipeDatasetContext"/>；
    /// 4. 实现 <see cref="ICheckRule"/> 接口：
    ///    - 支持在主核查面板中展示，并在用户修改管线颜色、切换图层或删除退化图元后毫秒级增量刷新状态。
    /// </summary>
    public class PlanDataCheckService : CadBase<Dictionary<ObjectId, CheckIssueItem>>, ICheckRule
    {
        public const string DefaultRuleId = "CheckPlan";
        public const string DefaultRuleName = "新版数据核查";

        /// <summary>
        /// 判定退化零长度管线的长度阈值（米）。
        /// </summary>
        public const double DefaultDegenerateLengthTolerance = 1e-3;

        private readonly AcadDb.Database _db;
        private readonly Editor _ed;
        private readonly GeometryFactory _geometryFactory =
            NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory();

        public string RuleId => DefaultRuleId;
        public string RuleName => DefaultRuleName;

        /// <summary>
        /// 规划数据图层与颜色分类配置（默认读取 Config.json 中的 CadConfig.PlanningData）。
        /// </summary>
        public PlanningDataSettings Settings { get; set; } = CadConfig.PlanningData;

        /// <summary>
        /// 退化几何长度判定容差（米，默认 0.001m）。
        /// </summary>
        public double DegenerateLengthTolerance { get; set; } = DefaultDegenerateLengthTolerance;

        /// <summary>
        /// 在批量全量核查调度时，是否静默子规则自带的模态阻断弹窗（由顶层 CheckPipelineCoordinator 统一汇总弹窗，Stage 6 Commit 6.4）。
        /// </summary>
        public bool SuppressBlockingDialog { get; set; } = false;

        /// <summary>
        /// 最近一次执行规划自检生成的完整结构化报告。
        /// </summary>
        public PlanDataCheckReport LastReport { get; private set; }

        public PlanDataCheckService(AcadDb.Database db, Editor ed = null) : base(db, ed)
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
            var existingIssues = session?.CurrentIssues != null && session.CurrentIssues.Count > 0
                ? new Dictionary<ObjectId, CheckIssueItem>(session.CurrentIssues)
                : new Dictionary<ObjectId, CheckIssueItem>();

            return CheckIncremental(objectIds, existingIssues, context);
        }

        /// <summary>
        /// 执行规划数据全量合规自检并同步富化上下文（ICheckRule.CheckAll）。
        /// </summary>
        public Dictionary<ObjectId, CheckIssueItem> CheckAll(ProgressContext context = null)
        {
            var session = DocumentSessionManager.GetOrCreateSession(_db);
            var existingSameRuleIssues = new Dictionary<ObjectId, CheckIssueItem>();

            if (session?.CurrentIssues != null)
            {
                foreach (var kvp in session.CurrentIssues)
                {
                    if (kvp.Value != null && string.Equals(kvp.Value.RuleId, RuleId, StringComparison.OrdinalIgnoreCase))
                    {
                        existingSameRuleIssues[kvp.Key] = kvp.Value;
                    }
                }
            }

            PlanDataCheckReport report = InspectPlanningData(
                Settings ?? CadConfig.PlanningData,
                session?.DatasetContext,
                existingSameRuleIssues,
                context);

            LastReport = report;

            if (report.TotalScannedPlanCurves == 0 && _ed != null)
            {
                if (!SuppressBlockingDialog && !ConfigManager.IsHeadlessOrSuppressedUi)
                {
                    var planLayers = (Settings ?? CadConfig.PlanningData)?.GetAllPipeLayers() ?? new HashSet<string>();
                    CadDialogService.ShowMessage(
                        "[Title]当前文档未找到可核查的新版管线数据。\n\n" +
                        "[Hint]CHKCUR 命令针对当前激活文档核查新版数据管线图层名称、颜色一致性与退化几何：\n" +
                        $"1.Entity类型必须是Line或者Polyline;\n" +
                        $"2.新版数据管线图层名称：{string.Join("、", planLayers)}.",
                        type: MessageBoxType.Warning);
                }
                return null;
            }

            session?.RegisterActiveRule(this);
            session?.MergeRuleIssues(RuleId, report.IssueMap, isIncremental: false);
            return report.IssueMap;
        }

        protected override void OnSuccess(Dictionary<ObjectId, CheckIssueItem> result, bool bOnlyUpdate = false)
        {
            var session = DocumentSessionManager.GetOrCreateSession(_db);

            if (bOnlyUpdate)
            {
                var merged = session != null
                    ? session.MergeRuleIssues(RuleId, result ?? new Dictionary<ObjectId, CheckIssueItem>(), isIncremental: true)
                    : (result ?? new Dictionary<ObjectId, CheckIssueItem>());
                if (session != null && session.IssuesById.Count > 0)
                {
                    palCheckPipe.Instance.UpdateIssueItems(session.GetAllIssueItems(), isIncremental: true);
                }
                else
                {
                    palCheckPipe.Instance.UpdateIncrementalData(merged);
                }
                return;
            }

            session?.RegisterActiveRule(this);
            if (result == null || result.Count == 0)
            {
                Ed?.WriteMessage($"\n[{RuleName}] 检查通过：当前文档共 {LastReport?.NormalCompliantPipeCount ?? 0} 条规划管线全部符合颜色与图层标准规范，无退化几何异常。\n");
                if (session != null)
                {
                    session.MergeRuleIssues(RuleId, new Dictionary<ObjectId, CheckIssueItem>(), isIncremental: false);
                    if (palCheckPipe.Instance.IsVisible)
                    {
                        palCheckPipe.Instance.UpdateIssueItems(session.GetAllIssueItems(), isIncremental: false, activeRuleId: RuleId);
                    }
                }
                return;
            }

            int colorMismatchCount = LastReport?.ColorLayerMismatchItems.Count ?? 0;
            int degenerateCount = LastReport?.DegenerateGeometryItems.Count ?? 0;
            int nonStdLayerCount = LastReport?.NonStandardLayerItems.Count ?? 0;
            Ed?.WriteMessage(
                $"\n[{RuleName}] 核查完成：共检出 {result.Count} 项待核查问题（颜色与图层冲突：{colorMismatchCount} 项，图层名称不合规：{nonStdLayerCount} 项，退化零长度几何：{degenerateCount} 项）。\n");

            var mergedAll = session != null
                ? session.MergeRuleIssues(RuleId, result, isIncremental: false)
                : result;
            if (session != null && session.IssuesById.Count > 0)
            {
                palCheckPipe.Instance.ShowIssueItems(session.GetAllIssueItems(), RuleId);
            }
            else
            {
                palCheckPipe.Instance.Show(mergedAll);
            }
        }

        /// <summary>
        /// 执行规划数据自身合规核查，返回完整的结构化统计与异常明细报告（Stage 4 Commit 4.1）。
        /// </summary>
        public PlanDataCheckReport InspectPlanningData(
            PlanningDataSettings settings = null,
            PipeDatasetContext datasetContext = null,
            Dictionary<ObjectId, CheckIssueItem> existingSameRuleIssues = null,
            ProgressContext progress = null)
        {
            var cfg = settings ?? Settings ?? CadConfig.PlanningData ?? new PlanningDataSettings();
            var report = new PlanDataCheckReport();

            // 1. 构建图层 -> 规划类别规则映射，以及 ACI / RGB -> 规划类别规则映射
            var layerToRule = new Dictionary<string, PlanPipeCategoryRule>(StringComparer.OrdinalIgnoreCase);
            var aciToRule = new Dictionary<short, PlanPipeCategoryRule>();
            var rgbToRule = new Dictionary<string, PlanPipeCategoryRule>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> whitelistedKnownLayers = BuildWhitelistedKnownLayers(cfg);
            List<string> specialtyKeywords = ResolveSpecialtyKeywords(cfg);
            string allowedPipeLayerHint = string.Join("、", cfg.GetAllPipeLayers());

            if (cfg.Categories != null)
            {
                foreach (PlanPipeCategoryRule cat in cfg.Categories)
                {
                    if (cat == null) continue;

                    if (!string.IsNullOrWhiteSpace(cat.CategoryId))
                    {
                        report.NormalCountByCategoryId[cat.CategoryId] = 0;
                        report.ResolvedCountByCategoryId[cat.CategoryId] = 0;
                    }

                    if (cat.ColorAci > 0 && !aciToRule.ContainsKey(cat.ColorAci))
                    {
                        aciToRule[cat.ColorAci] = cat;
                    }

                    if (!string.IsNullOrWhiteSpace(cat.ColorRgb))
                    {
                        rgbToRule[NormalizeRgbString(cat.ColorRgb)] = cat;
                    }

                    if (cat.PipeLayers != null)
                    {
                        foreach (string layer in cat.PipeLayers)
                        {
                            if (!string.IsNullOrWhiteSpace(layer))
                            {
                                string trimmed = layer.Trim();
                                layerToRule[trimmed] = cat;
                                report.NormalCountByLayer[trimmed] = 0;
                            }
                        }
                    }
                }
            }

            using (OpenCloseTransaction tr = _db.TransactionManager.StartOpenCloseTransaction())
            {
                // 预先读取 LayerTable 中各图层的默认颜色（用于解析 ByLayer=256 的实体实际颜色）
                var layerColorMap = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
                LayerTable lt = tr.GetObject(_db.LayerTableId, OpenMode.ForRead) as LayerTable;
                if (lt != null)
                {
                    foreach (ObjectId layerId in lt)
                    {
                        if (layerId.IsNull || layerId.IsErased) continue;
                        LayerTableRecord ltr = tr.GetObject(layerId, OpenMode.ForRead) as LayerTableRecord;
                        if (ltr != null && !string.IsNullOrWhiteSpace(ltr.Name))
                        {
                            layerColorMap[ltr.Name.Trim()] = ltr.Color;
                        }
                    }
                }

                BlockTable bt = tr.GetObject(_db.BlockTableId, OpenMode.ForRead) as BlockTable;
                if (bt != null && bt.Has(BlockTableRecord.ModelSpace))
                {
                    BlockTableRecord ms = tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead) as BlockTableRecord;
                    if (ms != null)
                    {
                        var msIds = new List<ObjectId>();
                        foreach (ObjectId id in ms)
                        {
                            if (!id.IsNull && !id.IsErased)
                            {
                                msIds.Add(id);
                            }
                        }

                        progress?.SetTotal(Math.Max(1, msIds.Count));

                        foreach (ObjectId objId in msIds)
                        {
                            if (progress != null)
                            {
                                if (progress.Token.IsCancellationRequested)
                                    break;
                                progress.Step();
                            }

                            Entity ent = tr.GetObject(objId, OpenMode.ForRead) as Entity;
                            if (ent == null || ent.IsErased || string.IsNullOrWhiteSpace(ent.Layer))
                                continue;

                            string layerName = ent.Layer.Trim();
                            string handle = objId.Handle.ToString();

                            // 仅扫描位于规划管线标准图层上的曲线图元（0污水-* 等动态维护成果图层属于合法业务图层，不作为异常报错）
                            if (layerToRule.TryGetValue(layerName, out PlanPipeCategoryRule layerRule))
                            {
                                Curve curve = ent as Curve;
                                if (curve == null)
                                    continue;

                                report.TotalScannedPlanCurves++;

                                short effectiveAci = ResolveEffectiveColor(ent, layerColorMap, out string effectiveRgb);
                                Point3d basePt = GetEntityRepresentativePoint(ent);

                                // A1. 校验是否为退化零长度几何（如 Handle=184, 188, 1C8 长度为 0 的退化线）
                                if (IsDegenerateCurve(curve, DegenerateLengthTolerance, out double curveLength))
                                {
                                    int vCount = (curve is Polyline dpl) ? dpl.NumberOfVertices : 2;
                                    bool isClosed = (curve is Polyline cpl) && cpl.Closed;
                                    var degItem = new PreCheckItem
                                    {
                                        Code = "PLAN_DEGENERATE_GEOMETRY",
                                        Severity = PreCheckSeverity.Reviewable,
                                        PlanIssueKind = PlanIssueKind.DegenerateGeometry,
                                        Title = "退化零长度管线",
                                        Description = $"图层 [{layerName}] 存在退化零长度图元 (Handle={handle}, 顶点数={vCount}, 闭合={isClosed}, 长度={curveLength:F4}m)。",
                                        TargetObjectId = objId,
                                        TargetHandle = handle,
                                        LayerName = layerName,
                                        EffectiveColorAci = effectiveAci,
                                        Location = basePt
                                    };
                                    report.DegenerateGeometryItems.Add(degItem);
                                    AddToIssueMapWithHistory(report.IssueMap, degItem, existingSameRuleIssues);
                                    continue;
                                }

                                // A2. 有效管线：执行“颜色优先 + 图层名一致性”双重核查
                                report.ValidPlanPipeCount++;

                                PlanPipeCategoryRule colorRule = MatchRuleByColor(effectiveAci, effectiveRgb, aciToRule, rgbToRule);
                                PlanPipeCategoryRule resolvedRule = colorRule ?? layerRule;

                                bool isColorLayerConsistent =
                                    colorRule != null &&
                                    layerRule != null &&
                                    string.Equals(colorRule.CategoryId, layerRule.CategoryId, StringComparison.OrdinalIgnoreCase);

                                if (resolvedRule != null && !string.IsNullOrWhiteSpace(resolvedRule.CategoryId))
                                {
                                    if (!report.ResolvedCountByCategoryId.ContainsKey(resolvedRule.CategoryId))
                                        report.ResolvedCountByCategoryId[resolvedRule.CategoryId] = 0;
                                    report.ResolvedCountByCategoryId[resolvedRule.CategoryId]++;
                                }

                                if (isColorLayerConsistent)
                                {
                                    report.NormalCompliantPipeCount++;
                                    report.NormalCountByCategoryId[resolvedRule.CategoryId]++;
                                    report.NormalCountByLayer[layerName]++;
                                }
                                else
                                {
                                    string colorDesc = FormatAciColorDescription(effectiveAci, colorRule);
                                    string expectedDesc = FormatAciColorDescription(layerRule.ColorAci, layerRule);
                                    string issueDesc = colorRule == null
                                        ? $"管线颜色与图层不一致：图元实际颜色为 [{colorDesc}]，不属于标准三类管线颜色，且与所在图层 [{layerName}] 要求的 [{expectedDesc}] 冲突。"
                                        : $"管线颜色与图层不一致：图元颜色为 [{colorDesc}]，但位于图层 [{layerName}]（要求 [{expectedDesc}]），已按颜色优先归为 [{colorRule.CategoryName}]。";

                                    var mismatchItem = new PreCheckItem
                                    {
                                        Code = "PLAN_COLOR_LAYER_MISMATCH",
                                        Severity = PreCheckSeverity.Reviewable,
                                        PlanIssueKind = PlanIssueKind.ColorLayerMismatch,
                                        Title = "颜色与图层不一致",
                                        Description = issueDesc,
                                        TargetObjectId = objId,
                                        TargetHandle = handle,
                                        LayerName = layerName,
                                        EffectiveColorAci = effectiveAci,
                                        Location = basePt
                                    };
                                    report.ColorLayerMismatchItems.Add(mismatchItem);
                                    AddToIssueMapWithHistory(report.IssueMap, mismatchItem, existingSameRuleIssues);
                                }

                                // A3. 构建并同步 EnrichedPlanPipeInfo 至 PipeDatasetContext
                                CadPolyline extractedPoly = ExtractPlanCurveToCadPolyline(curve, objId, handle, layerName, effectiveAci);

                                EnrichedPlanPipeInfo enriched = datasetContext != null
                                    ? datasetContext.GetOrCreatePlanPipeInfo(objId, handle)
                                    : new EnrichedPlanPipeInfo { PipeId = objId, Handle = handle };

                                enriched.PipeId = objId;
                                enriched.Handle = handle;
                                enriched.LayerName = layerName;
                                enriched.ColorAci = effectiveAci;
                                enriched.ResolvedCategoryId = resolvedRule?.CategoryId ?? string.Empty;
                                enriched.ResolvedCategoryName = resolvedRule?.CategoryName ?? string.Empty;
                                enriched.HasColorLayerMismatch = !isColorLayerConsistent;
                                if (extractedPoly != null)
                                {
                                    enriched.Polyline = extractedPoly;
                                }
                                enriched.SyncToPolylineAttributes();

                                report.EnrichedPipes[objId] = enriched;
                            }
                            else if (IsDynamicMaintenanceLayer(layerName, specialtyKeywords))
                            {
                                // 0{专业}-* 动态维护成果/属性图层严格准入：新打开的新版数据中此类图层应为空，
                                // 仅放行经 CHKRULE 正式入库且带 PIPE_MAINT_ROLE 标记的图元；任何缺少入库标记的图元（线/块/文字等）一律纳入 CHKCUR 待核查
                                if (ent is BlockReference maybeXrefBr && IsExternalReferenceBlock(tr, maybeXrefBr))
                                    continue;

                                bool isCommitted = ent is BlockReference maintBr
                                    ? Maintenance.SourceRoleRegistry.IsCommittedPlanBlockOrLinked(_db, tr, maintBr)
                                    : Maintenance.SourceRoleRegistry.IsCommittedPlanEntity(ent);

                                if (!isCommitted)
                                {
                                    short effectiveAci = ResolveEffectiveColor(ent, layerColorMap, out _);
                                    Point3d basePt = GetEntityRepresentativePoint(ent);
                                    string uncommDesc;
                                    if (ent is Curve uncommCurve)
                                    {
                                        PreCheckService.TryGetCurveLength(uncommCurve, out double uncommLen);
                                        uncommDesc = $"未标记入库的管线位于维护成果图层：曲线图元 [{handle}] (L={uncommLen:F2}m) 位于 [{layerName}]，缺少已入库标记（PIPE_MAINT_ROLE），疑为手工误置或残留旧版管线（新版数据标准管线图层要求：{allowedPipeLayerHint}）。";
                                    }
                                    else if (ent is BlockReference uncommBr)
                                    {
                                        uncommDesc = $"未标记入库的属性块位于维护成果图层：块图元 [{handle}]（块名：{uncommBr.Name}）位于 [{layerName}]，缺少已入库标记（PIPE_MAINT_ROLE），疑为手工误置或残留旧版属性块。";
                                    }
                                    else
                                    {
                                        uncommDesc = $"未标记入库的图元位于维护成果图层：{ent.GetType().Name} [{handle}] 位于 [{layerName}]，缺少已入库标记（PIPE_MAINT_ROLE），疑为手工误置或残留旧版要素。";
                                    }

                                    var uncommItem = new PreCheckItem
                                    {
                                        Code = "PLAN_UNCOMMITTED_MAINT_LAYER",
                                        Severity = PreCheckSeverity.Reviewable,
                                        PlanIssueKind = PlanIssueKind.NonStandardLayer,
                                        Title = "未标记入库占用维护图层",
                                        Description = uncommDesc,
                                        TargetObjectId = objId,
                                        TargetHandle = handle,
                                        LayerName = layerName,
                                        EffectiveColorAci = effectiveAci,
                                        Location = basePt
                                    };
                                    report.NonStandardLayerItems.Add(uncommItem);
                                    AddToIssueMapWithHistory(report.IssueMap, uncommItem, existingSameRuleIssues);
                                }
                            }
                            else if (ent is Curve nonStdCurve &&
                                     IsNonStandardSpecialtyPipeLayer(layerName, whitelistedKnownLayers, specialtyKeywords))
                            {
                                // Stage 10 Commit 10.1：识别包含当前专业关键字（如“污水”）但不属于标准规划/标注/箭头/维护/外部参照图层的曲线图元
                                short effectiveAci = ResolveEffectiveColor(ent, layerColorMap, out _);
                                Point3d basePt = GetEntityRepresentativePoint(ent);
                                PreCheckService.TryGetCurveLength(nonStdCurve, out double nonStdLen);

                                var nonStdItem = new PreCheckItem
                                {
                                    Code = "PLAN_NONSTANDARD_LAYER",
                                    Severity = PreCheckSeverity.Reviewable,
                                    PlanIssueKind = PlanIssueKind.NonStandardLayer,
                                    Title = "图层名称不合规",
                                    Description = $"管线图层名称不合规：曲线图元 [{handle}] (L={nonStdLen:F2}m) 位于非标准专业图层 [{layerName}]（新版数据标准管线图层要求：{allowedPipeLayerHint}）。",
                                    TargetObjectId = objId,
                                    TargetHandle = handle,
                                    LayerName = layerName,
                                    EffectiveColorAci = effectiveAci,
                                    Location = basePt
                                };
                                report.NonStandardLayerItems.Add(nonStdItem);
                                AddToIssueMapWithHistory(report.IssueMap, nonStdItem, existingSameRuleIssues);
                            }
                        }
                    }
                }

                tr.Commit();
            }

            LastReport = report;
            if (datasetContext != null)
            {
                datasetContext.LastPlanDataCheckReport = report;
            }
            return report;
        }

        /// <summary>
        /// 增量重算（ICheckRule.CheckIncremental）：
        /// 当用户在 CAD 中修改了问题图元的颜色（如将绿色改为蓝色）、移动到正确图层或删除了退化图元后，
        /// 自动重新评估并将已合规的记录状态更新为 Resolved。
        /// </summary>
        public Dictionary<ObjectId, CheckIssueItem> CheckIncremental(
            List<ObjectId> targetPipeIds,
            Dictionary<ObjectId, CheckIssueItem> existingIssues,
            ProgressContext progress = null)
        {
            var session = DocumentSessionManager.GetOrCreateSession(_db);
            var result = session != null
                ? session.GetRuleIssueDictionary(RuleId)
                : new Dictionary<ObjectId, CheckIssueItem>();

            if (existingIssues != null)
            {
                foreach (var kvp in existingIssues)
                {
                    if (kvp.Value == null)
                        continue;

                    if (string.IsNullOrWhiteSpace(kvp.Value.RuleId) ||
                        string.Equals(kvp.Value.RuleId, RuleId, StringComparison.OrdinalIgnoreCase))
                    {
                        result[kvp.Key] = kvp.Value;
                    }
                }
            }

            PlanDataCheckReport latestReport = InspectPlanningData(
                Settings ?? CadConfig.PlanningData,
                session?.DatasetContext,
                result,
                progress);

            var currentAbnormalIds = new HashSet<ObjectId>(latestReport.IssueMap.Keys);
            var existingKeys = result.Keys.ToList();

            foreach (ObjectId oldId in existingKeys)
            {
                CheckIssueItem oldItem = result[oldId];
                if (oldItem == null) continue;

                if (!string.IsNullOrWhiteSpace(oldItem.RuleId) &&
                    !string.Equals(oldItem.RuleId, RuleId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (oldId.IsNull || !oldId.IsValid || oldId.IsErased)
                {
                    oldItem.Status = IssueReviewStatus.Resolved;
                    oldItem.Description = "已修复：退化图元已删除";
                    oldItem.Remark = "图元已删除（已归档）";
                    oldItem.PossibleMatches?.Clear();
                    continue;
                }

                if (!currentAbnormalIds.Contains(oldId))
                {
                    oldItem.Status = IssueReviewStatus.Resolved;
                    oldItem.Description = "已修复：新版数据管线图层与颜色已合规";
                    oldItem.Remark = "图层与颜色已合规（已修复）";
                    oldItem.PossibleMatches?.Clear();
                }
            }

            foreach (var kvp in latestReport.IssueMap)
            {
                result[kvp.Key] = kvp.Value;
            }

            session?.MergeRuleIssues(RuleId, result, isIncremental: true);
            return result;
        }

        /// <summary>
        /// 判断数据库变更实体是否与规划数据自检相关（ICheckRule.IsRelevantChange）。
        /// </summary>
        public bool IsRelevantChange(Entity ent)
        {
            if (ent == null || string.IsNullOrWhiteSpace(ent.Layer))
                return false;

            var cfg = Settings ?? CadConfig.PlanningData;
            if (cfg == null)
                return false;

            string layer = ent.Layer.Trim();
            if (cfg.GetAllPipeLayers().Contains(layer))
                return true;

            var keywords = ResolveSpecialtyKeywords(cfg);
            if (IsDynamicMaintenanceLayer(layer, keywords))
                return true;

            if (ent is Curve)
            {
                var whitelisted = BuildWhitelistedKnownLayers(cfg);
                return IsNonStandardSpecialtyPipeLayer(layer, whitelisted, keywords);
            }

            return false;
        }

        private static bool IsDynamicMaintenanceLayer(string layerName, List<string> specialtyKeywords)
        {
            if (string.IsNullOrWhiteSpace(layerName))
                return false;

            string trimmed = layerName.Trim();
            if (trimmed.IndexOf('|') >= 0 || trimmed.StartsWith("REF_", StringComparison.OrdinalIgnoreCase))
                return false;

            if (specialtyKeywords != null)
            {
                foreach (string kw in specialtyKeywords)
                {
                    if (!string.IsNullOrWhiteSpace(kw) &&
                        trimmed.StartsWith("0" + kw, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            if (CadConfig.PreviousData?.PipeLayers != null &&
                CadConfig.PreviousData.PipeLayers.Any(l => !string.IsNullOrWhiteSpace(l) &&
                    string.Equals(l.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (CadConfig.PreviousData?.AttributeLayers != null &&
                CadConfig.PreviousData.AttributeLayers.Any(l => !string.IsNullOrWhiteSpace(l) &&
                    string.Equals(l.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            return false;
        }

        private static bool IsExternalReferenceBlock(OpenCloseTransaction tr, BlockReference br)
        {
            if (tr == null || br == null || br.BlockTableRecord.IsNull)
                return false;

            try
            {
                if (tr.GetObject(br.BlockTableRecord, OpenMode.ForRead, false) is BlockTableRecord btr)
                {
                    return btr.IsFromExternalReference || btr.IsFromOverlayReference;
                }
            }
            catch
            {
            }
            return false;
        }

        private static readonly string[] NonPipeFacilityOrAnnotationTokens =
        {
            "厂", "泵", "井", "站", "池", "口", "范围", "分区", "汇水", "纳污",
            "标注", "文字", "名称", "规格", "流向", "箭头", "图框", "图例", "表格", "高程", "坐标"
        };

        private static HashSet<string> BuildWhitelistedKnownLayers(PlanningDataSettings planSettings)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "0", "Defpoints" };
            if (planSettings != null)
            {
                foreach (string l in planSettings.GetAllPipeLayers()) set.Add(l);
                foreach (string l in planSettings.GetAllTextLayers()) set.Add(l);
                foreach (string l in planSettings.GetArrowLayersSet()) set.Add(l);
            }

            if (CadConfig.PreviousData?.PipeLayers != null)
            {
                foreach (string l in CadConfig.PreviousData.PipeLayers)
                    if (!string.IsNullOrWhiteSpace(l)) set.Add(l.Trim());
            }

            if (CadConfig.PreviousData?.AttributeLayers != null)
            {
                foreach (string l in CadConfig.PreviousData.AttributeLayers)
                    if (!string.IsNullOrWhiteSpace(l)) set.Add(l.Trim());
            }

            if (CadConfig.SurveyData?.PipeLayers != null)
            {
                foreach (string l in CadConfig.SurveyData.PipeLayers)
                    if (!string.IsNullOrWhiteSpace(l)) set.Add(l.Trim());
            }

            if (CadConfig.SurveyData?.AttributeLayers != null)
            {
                foreach (string l in CadConfig.SurveyData.AttributeLayers)
                    if (!string.IsNullOrWhiteSpace(l)) set.Add(l.Trim());
            }

            return set;
        }

        private static List<string> ResolveSpecialtyKeywords(PlanningDataSettings planSettings)
        {
            var keywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            SpecialtyMaintenanceProfile activeProfile = CadConfig.Maintenance?.GetSpecialtyProfile();
            if (!string.IsNullOrWhiteSpace(activeProfile?.SpecialtyName))
            {
                keywords.Add(activeProfile.SpecialtyName.Trim());
            }

            if (keywords.Count == 0 && planSettings?.Categories != null)
            {
                string[] commonSpecialties = { "污水", "给水", "雨水", "再生水", "电力", "通信", "燃气", "管廊" };
                foreach (string layer in planSettings.GetAllPipeLayers())
                {
                    foreach (string sp in commonSpecialties)
                    {
                        if (layer.IndexOf(sp, StringComparison.OrdinalIgnoreCase) >= 0)
                            keywords.Add(sp);
                    }
                }
            }

            if (keywords.Count == 0)
            {
                keywords.Add("污水");
            }

            return keywords.ToList();
        }

        private static bool IsNonStandardSpecialtyPipeLayer(
            string layerName,
            HashSet<string> whitelistedLayers,
            List<string> specialtyKeywords)
        {
            if (string.IsNullOrWhiteSpace(layerName))
                return false;

            string trimmed = layerName.Trim();

            // 1. 排除外部参照依赖图层（含 '|' 或 REF_ 前缀）
            if (trimmed.IndexOf('|') >= 0 || trimmed.StartsWith("REF_", StringComparison.OrdinalIgnoreCase))
                return false;

            // 2. 排除所有已配置的标准规划/上版/勘测白名单图层
            if (whitelistedLayers != null && whitelistedLayers.Contains(trimmed))
                return false;

            // 3. 排除 0{专业}-* 动态维护成果图层（如 0污水-已核实无调整 等）
            if (specialtyKeywords != null)
            {
                foreach (string kw in specialtyKeywords)
                {
                    if (trimmed.StartsWith("0" + kw, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
            }

            // 4. 必须包含当前专业关键字（如“污水”）
            bool matchesSpecialty = specialtyKeywords != null &&
                                    specialtyKeywords.Any(kw =>
                                        !string.IsNullOrWhiteSpace(kw) &&
                                        trimmed.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0);
            if (!matchesSpecialty)
                return false;

            // 5. 排除污水处理厂、泵站、检查井、汇水范围、标注文字等非管线辅助底图图层
            foreach (string token in NonPipeFacilityOrAnnotationTokens)
            {
                if (trimmed.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// 当 CAD 数据库中的某个对象发生增、删、改时，判断该对象是否与本核查规则相关，
        /// 并返回受其影响、需要重新核查的 ObjectId 集合（ICheckRule.GetAffectedTargetIds）。
        /// </summary>
        public IEnumerable<ObjectId> GetAffectedTargetIds(DBObject changedObj)
        {
            if (changedObj == null || changedObj.ObjectId.IsNull)
                return Enumerable.Empty<ObjectId>();

            if (changedObj is Entity ent)
            {
                if (IsRelevantChange(ent))
                {
                    return new[] { ent.ObjectId };
                }

                // 若实体曾经在问题列表中（例如刚被移出规划图层或擦除），同样纳入重算范围
                var session = DocumentSessionManager.GetOrCreateSession(_db);
                if ((session?.CurrentIssues != null && session.CurrentIssues.ContainsKey(ent.ObjectId)) ||
                    (session?.ObjectIdToIssueIds != null && session.ObjectIdToIssueIds.ContainsKey(ent.ObjectId)))
                {
                    return new[] { ent.ObjectId };
                }
            }

            return Enumerable.Empty<ObjectId>();
        }

        private CadPolyline ExtractPlanCurveToCadPolyline(
            Curve curve,
            ObjectId objId,
            string handle,
            string layerName,
            short effectiveAci)
        {
            if (curve == null)
                return null;

            var attrs = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["LAYER"] = layerName,
                ["COLOR_ACI"] = effectiveAci
            };

            if (curve is Polyline pl)
            {
                var cadPoly = GeometryHelper.ConvertAutoCadPolylineToPolyline(pl, objId, _geometryFactory, "plan", attrs);
                // 规划管线的管径 WIDTH 严格来源于关联文字标注（TextDiameter），移除由 Polyline.ConstantWidth 线宽回退写入的伪管径
                if (cadPoly?.Attributes != null && cadPoly.Attributes.ContainsKey("WIDTH"))
                {
                    cadPoly.Attributes["CONSTANT_LINE_WIDTH"] = cadPoly.Attributes["WIDTH"];
                    cadPoly.Attributes.Remove("WIDTH");
                }
                return cadPoly;
            }

            if (curve is Line line)
            {
                var c0 = new Coordinate(line.StartPoint.X, line.StartPoint.Y);
                var c1 = new Coordinate(line.EndPoint.X, line.EndPoint.Y);
                if (c0.Distance(c1) <= 1e-6)
                    return null;

                var lineGeom = _geometryFactory.CreateLineString(new[] { c0, c1 });
                var seg = new CadSegment
                {
                    Start = c0,
                    End = c1,
                    Geometry = lineGeom,
                    SourceHandles = new List<string> { handle },
                    SourceSegmentIndex = 0,
                    LayerName = layerName,
                    DatasetName = "plan"
                };

                return new CadPolyline
                {
                    SourceHandles = new List<string> { handle },
                    LayerName = layerName,
                    DatasetName = "plan",
                    Geometry = lineGeom,
                    Segments = new List<CadSegment> { seg },
                    Attributes = attrs
                };
            }

            return null;
        }

        private static void AddToIssueMapWithHistory(
            Dictionary<ObjectId, CheckIssueItem> issueMap,
            PreCheckItem preCheckItem,
            Dictionary<ObjectId, CheckIssueItem> existingSameRuleIssues)
        {
            if (preCheckItem == null || preCheckItem.TargetObjectId.IsNull)
                return;

            CheckIssueItem issue = preCheckItem.ToCheckIssueItem(DefaultRuleId);
            if (existingSameRuleIssues != null &&
                existingSameRuleIssues.TryGetValue(preCheckItem.TargetObjectId, out CheckIssueItem oldIssue) &&
                oldIssue != null &&
                oldIssue.Status == IssueReviewStatus.Ignored)
            {
                issue.Status = IssueReviewStatus.Ignored;
                issue.Remark = oldIssue.Remark;
            }

            issueMap[preCheckItem.TargetObjectId] = issue;
        }

        /// <summary>
        /// 解析实体的有效显示颜色（处理直接赋色 1~255、ByLayer=256 以及 RGB 真彩色）。
        /// </summary>
        public static short ResolveEffectiveColor(
            Entity ent,
            Dictionary<string, Color> layerColorMap,
            out string effectiveRgb)
        {
            effectiveRgb = string.Empty;
            if (ent == null)
                return 0;

            Color c = ent.Color;
            int rawAci = ent.ColorIndex;

            // 若实体为 ByLayer (256) 或 ByBlock (0)，回退读取所属图层的颜色
            if ((rawAci == 256 || rawAci == 0) &&
                !string.IsNullOrWhiteSpace(ent.Layer) &&
                layerColorMap != null &&
                layerColorMap.TryGetValue(ent.Layer.Trim(), out Color layerColor) &&
                layerColor != null)
            {
                c = layerColor;
                rawAci = layerColor.ColorIndex;
            }

            if (c != null && c.ColorMethod == ColorMethod.ByColor)
            {
                effectiveRgb = $"{c.Red},{c.Green},{c.Blue}";
            }

            return (short)rawAci;
        }

        private static PlanPipeCategoryRule MatchRuleByColor(
            short effectiveAci,
            string effectiveRgb,
            Dictionary<short, PlanPipeCategoryRule> aciToRule,
            Dictionary<string, PlanPipeCategoryRule> rgbToRule)
        {
            if (!string.IsNullOrWhiteSpace(effectiveRgb) &&
                rgbToRule != null &&
                rgbToRule.TryGetValue(NormalizeRgbString(effectiveRgb), out PlanPipeCategoryRule byRgb))
            {
                return byRgb;
            }

            if (effectiveAci > 0 &&
                aciToRule != null &&
                aciToRule.TryGetValue(effectiveAci, out PlanPipeCategoryRule byAci))
            {
                return byAci;
            }

            return null;
        }

        private static string NormalizeRgbString(string rgb)
        {
            if (string.IsNullOrWhiteSpace(rgb))
                return string.Empty;

            return rgb.Replace(" ", "").Trim();
        }

        private static bool IsDegenerateCurve(Curve curve, double tolerance, out double length)
        {
            length = 0.0;
            if (curve == null)
                return true;

            if (!PreCheckService.TryGetCurveLength(curve, out length))
                return true;

            if (length <= tolerance)
                return true;

            if (curve is Polyline pl && pl.NumberOfVertices < 2)
                return true;

            return false;
        }

        private static Point3d GetEntityRepresentativePoint(Entity ent)
        {
            if (ent == null)
                return Point3d.Origin;

            try
            {
                if (ent is BlockReference br)
                    return br.Position;

                if (ent is Curve curve)
                {
                    if (PreCheckService.TryGetCurveLength(curve, out double len) && len > 1e-4)
                    {
                        return curve.GetPointAtDist(len * 0.5);
                    }
                    return curve.StartPoint;
                }

                Extents3d ext = ent.GeometricExtents;
                return new Point3d(
                    (ext.MinPoint.X + ext.MaxPoint.X) * 0.5,
                    (ext.MinPoint.Y + ext.MaxPoint.Y) * 0.5,
                    0.0);
            }
            catch
            {
                try
                {
                    if (ent is Polyline pl && pl.NumberOfVertices > 0)
                        return pl.GetPoint3dAt(0);
                }
                catch
                {
                    // Ignore
                }
                return Point3d.Origin;
            }
        }

        private static string FormatAciColorDescription(short aci, PlanPipeCategoryRule matchedRule)
        {
            string colorName;
            switch (aci)
            {
                case 1:
                    colorName = "红色";
                    break;
                case 2:
                    colorName = "黄色";
                    break;
                case 3:
                    colorName = "绿色";
                    break;
                case 4:
                    colorName = "青色";
                    break;
                case 5:
                    colorName = "蓝色";
                    break;
                case 6:
                    colorName = "洋红色";
                    break;
                case 7:
                    colorName = "白/黑色";
                    break;
                default:
                    colorName = $"ACI={aci}";
                    break;
            }

            if (matchedRule != null && !string.IsNullOrWhiteSpace(matchedRule.CategoryName))
            {
                return $"ACI={aci} {colorName}({matchedRule.CategoryName})";
            }

            return $"ACI={aci} {colorName}";
        }
    }
}
