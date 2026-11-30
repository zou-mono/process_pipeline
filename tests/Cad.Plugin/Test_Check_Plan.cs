using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Runtime;
using NetTopologySuite.Geometries;
using NLog;
using process_pipeline.Commands;
using process_pipeline.Core;
using process_pipeline.Core.DataSource;
using process_pipeline.Core.PreCheck;
using process_pipeline.Models;

namespace Cad.Plugin
{
    /// <summary>
    /// 阶段四 Commit 4.1 无 UI 命令行自动化测试：
    /// 验证统一数据预核查模块（Core/PreCheck）与规划数据自身合规核查服务（PlanDataCheckService）。
    /// 
    /// 覆盖场景：
    /// 1. 通用预核查（PreCheckService）：图层存在性、有效实体非空校验及阻断级（Blocking）错误识别；
    /// 2. 跨图纸平面坐标范围（Extents3d / Envelope）对齐度校验（新版数据 vs 上版数据 vs 勘测管，以及坐标系偏离阻断模拟）；
    /// 3. 规划数据（Data\新版数据.dwg）自身合规核查：
    ///    - 三类规划管线（规划新建管、现状管、规划改扩建管）正常分类统计与富化上下文写入；
    ///    - 颜色与图层名不一致检出：3-污水管-现状 图层中 4 条绿色（ACI=3）管线（Handle: 139, 213, 241, 242）；
    ///    - 退化零长度几何检出：3-污水管-现状 图层中 1 条长度为 0 的退化闭合线（Handle: 184）；
    ///    - 残留旧图层图元检出：0污水-已核实需新增 的 3 条多段线（10D, 10F, 1A3）与 0污水-属性 的 3 个 ws 属性块（4EA, 517, 52C）；
    /// 4. “颜色优先级高于图层名”归类验证及图元颜色修复/清理后的 CheckIncremental 增量刷新验证。
    /// </summary>
    public class Test_Check_Plan : CadCommandBase
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        [CommandMethod("test_check_plan")]
        public override void Execute()
        {
            Logger.Info("========== 开始执行 [test_check_plan] 统一数据预核查与规划数据合规核查测试 ==========");

            int passedChecks = 0;
            int failedChecks = 0;

            void AssertTrue(bool condition, string checkName)
            {
                if (condition)
                {
                    passedChecks++;
                    Logger.Info($"  [PASS] {checkName}");
                }
                else
                {
                    failedChecks++;
                    Logger.Error($"  [FAIL] {checkName}");
                }
            }

            string dataDir = @"D:\Codes\Tools\process_pipeline\Data";
            string planDwgPath = Path.Combine(dataDir, "新版数据.dwg");
            string prevDwgPath = Path.Combine(dataDir, "上版数据.dwg");
            string surveyDwgPath = Path.Combine(dataDir, "勘测管.dwg");

            AssertTrue(File.Exists(planDwgPath), $"规划数据文件存在: {planDwgPath}");
            AssertTrue(File.Exists(prevDwgPath), $"上版数据文件存在: {prevDwgPath}");
            AssertTrue(File.Exists(surveyDwgPath), $"勘测数据文件存在: {surveyDwgPath}");

            if (!File.Exists(planDwgPath))
            {
                Logger.Error("缺少 Data\\新版数据.dwg，测试提前终止。");
                return;
            }

            // ====================================================================
            // 场景 1：验证通用预核查（图层存在性、有效实体非空与阻断级拦截）
            // ====================================================================
            Logger.Info("--- 场景 1：验证 PreCheckService 图层存在性、有效实体非空与阻断级拦截 ---");
            using (var planDb = new Database(false, true))
            {
                planDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                planDb.CloseInput(true);

                // 1.1 校验流向箭头与规划管线前置条件（新版数据.dwg 应正常通过）
                PreCheckSummary arrowPreCheck = PreCheckService.ValidateFlowArrowPreConditions(
                    planDb,
                    showDialogOnError: false);

                int detectedPipes = arrowPreCheck.LayerGroupDetails.FirstOrDefault(d => d.Requirement.GroupTitle == "管线数据")?.ValidEntityCount ?? 0;
                int detectedArrows = arrowPreCheck.LayerGroupDetails.FirstOrDefault(d => d.Requirement.GroupTitle == "箭头数据")?.ValidEntityCount ?? 0;
                Logger.Info($"  [流向箭头前置预核查] 阻断项={arrowPreCheck.BlockingItems.Count}, 规划管线实体数={detectedPipes}, 流向箭头实体数={detectedArrows}");

                AssertTrue(!arrowPreCheck.HasBlockingIssues && detectedPipes > 200 && detectedArrows > 0,
                    $"新版数据.dwg 通过流向箭头前置预核查 (管线={detectedPipes}, 箭头={detectedArrows})");

                // 1.2 模拟缺失图层组阻断检测
                PreCheckSummary missingLayerCheck = PreCheckService.ValidateLayerGroups(planDb, new[]
                {
                    new LayerGroupRequirement
                    {
                        GroupTitle = "测试不存在图层",
                        LayerNames = new List<string> { "99-不存在的测试图层A", "99-不存在的测试图层B" },
                        AllowedDxfNames = new List<string> { "LWPOLYLINE" },
                        EntityTypeHint = "Polyline",
                        MinRequiredEntityCount = 1
                    }
                });

                string blockingMsg = missingLayerCheck.FormatBlockingDialogMessage();
                AssertTrue(missingLayerCheck.HasBlockingIssues &&
                           missingLayerCheck.BlockingItems[0].Code == "LAYER_MISSING" &&
                           blockingMsg.Contains("[Title]") &&
                           blockingMsg.Contains("[Hint]"),
                    "缺失目标图层时准确触发 LAYER_MISSING 阻断级错误并生成标准 [Title]/[Hint] 提示文本");

                // 1.3 模拟预加载实体数为 0 的阻断检测
                PreCheckSummary emptyInputCheck = PreCheckService.ValidateFlowArrowPreConditions(
                    planDb,
                    preloadedPipeCount: 0,
                    preloadedArrowCount: 15,
                    showDialogOnError: false);
                AssertTrue(emptyInputCheck.HasBlockingIssues && emptyInputCheck.BlockingItems[0].Code == "FLOW_ARROW_INPUT_EMPTY",
                    "当管线或箭头有效图元数量为 0 时准确触发 FLOW_ARROW_INPUT_EMPTY 阻断拦截");
            }

            // ====================================================================
            // 场景 2：验证跨图纸平面坐标范围（Extents3d / Envelope）对齐校验
            // ====================================================================
            Logger.Info("--- 场景 2：验证跨图纸平面坐标范围 (Extents3d) 对齐度校验 ---");
            if (File.Exists(prevDwgPath) && File.Exists(surveyDwgPath))
            {
                using (var planDb = new Database(false, true))
                using (var prevDb = new Database(false, true))
                using (var surveyDb = new Database(false, true))
                {
                    planDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                    planDb.CloseInput(true);
                    prevDb.ReadDwgFile(prevDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                    prevDb.CloseInput(true);
                    surveyDb.ReadDwgFile(surveyDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                    surveyDb.CloseInput(true);

                    PreCheckSummary crossSummary = PreCheckService.ValidateCrossDatasetPreConditions(
                        planDb,
                        prevDb,
                        surveyDb,
                        showDialogOnError: false);

                    foreach (ExtentAlignmentResult detail in crossSummary.ExtentAlignmentDetails)
                    {
                        Logger.Info($"  [跨图范围校验] {detail.SummaryMessage}");
                    }

                    AssertTrue(!crossSummary.HasBlockingIssues && crossSummary.ExtentAlignmentDetails.Count == 2,
                        "新版数据、上版数据与勘测数据三图跨图前置预核查全部通过（0 阻断项）");

                    ExtentAlignmentResult planVsPrev = crossSummary.ExtentAlignmentDetails.FirstOrDefault(d => d.ReferenceName == "上版数据");
                    ExtentAlignmentResult planVsSurvey = crossSummary.ExtentAlignmentDetails.FirstOrDefault(d => d.ReferenceName == "勘测数据");

                    AssertTrue(planVsPrev != null && planVsPrev.IsAligned && planVsPrev.OverlapRatio >= 0.80,
                        $"规划数据 vs 上版数据平面坐标范围高度重合 (重叠率={planVsPrev?.OverlapRatio:P1}, 中心距={planVsPrev?.CenterDistance:F2}m)");

                    AssertTrue(planVsSurvey != null && planVsSurvey.IsAligned && planVsSurvey.OverlapRatio >= 0.80,
                        $"规划数据 vs 勘测数据平面坐标范围高度重合 (重叠率={planVsSurvey?.OverlapRatio:P1}, 中心距={planVsSurvey?.CenterDistance:F2}m)");

                    // 模拟坐标系不一致（例如地方独立坐标 [0~500, 0~500] vs CGCS2000 投影坐标）
                    var localCoordEnv = new Envelope(0, 500, 0, 500);
                    ExtentAlignmentResult misalignedResult = PreCheckService.ValidateCrossDrawingExtents(
                        planVsPrev.PrimaryEnvelope,
                        planVsPrev.PrimaryEntityCount,
                        localCoordEnv,
                        100,
                        "规划数据(CGCS2000)",
                        "错误坐标系参考图(独立坐标)");

                    Logger.Info($"  [模拟坐标系偏离] {misalignedResult.SummaryMessage.Replace("\n", " | ")}");
                    AssertTrue(!misalignedResult.IsAligned && misalignedResult.OverlapRatio == 0.0,
                        "当两张图纸坐标系不一致导致平面范围无交集时，准确判定 IsAligned=false 并阻断预警");
                }
            }

            // ====================================================================
            // 场景 3：验证规划数据（Data\新版数据.dwg）自身合规核查（颜色优先、退化线、残留图层）
            // ====================================================================
            Logger.Info("--- 场景 3：验证规划数据 (新版数据.dwg) 颜色优先、退化几何与残留图层核查 ---");
            using (var planDb = new Database(false, true))
            {
                planDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                planDb.CloseInput(true);

                var datasetContext = new PipeDatasetContext();
                var planCheckSvc = new PlanDataCheckService(planDb);
                PlanDataCheckReport report = planCheckSvc.InspectPlanningData(
                    CadConfig.PlanningData,
                    datasetContext);

                int normalNew = report.NormalCountByCategoryId.TryGetValue("PlanNew", out int nNew) ? nNew : 0;
                int normalExisting = report.NormalCountByCategoryId.TryGetValue("Existing", out int nEx) ? nEx : 0;
                int normalExpand = report.NormalCountByCategoryId.TryGetValue("PlanExpand", out int nExp) ? nExp : 0;

                int cLayerNew2025 = report.NormalCountByLayer.TryGetValue("3-污水管-2025新建", out int l1) ? l1 : 0;
                int cLayerPressNew = report.NormalCountByLayer.TryGetValue("3-污水压力管-规划新建", out int l2) ? l2 : 0;
                int cLayerExisting = report.NormalCountByLayer.TryGetValue("3-污水管-现状", out int l3) ? l3 : 0;
                int cLayerPressEx = report.NormalCountByLayer.TryGetValue("3-污水压力管-现状", out int l4) ? l4 : 0;
                int cLayerExpand = report.NormalCountByLayer.TryGetValue("3-污水管-规划扩建", out int l5) ? l5 : 0;

                Logger.Info(
                    $"  [规划管线统计] 扫描曲线总数={report.TotalScannedPlanCurves}, 有效管线数={report.ValidPlanPipeCount}, " +
                    $"正常合规数={report.NormalCompliantPipeCount} " +
                    $"(规划新建={normalNew}[2025新建:{cLayerNew2025}, 压力新建:{cLayerPressNew}], " +
                    $"现状管={normalExisting}[现状:{cLayerExisting}, 压力现状:{cLayerPressEx}], " +
                    $"规划扩建={normalExpand}[规划扩建:{cLayerExpand}])");

                AssertTrue(cLayerNew2025 == 10 && cLayerPressNew == 3 && normalNew == 13,
                    $"规划新建管（红色 ACI=1）正常图元数准确：3-污水管-2025新建=10 条, 3-污水压力管-规划新建=3 条 (实际={cLayerNew2025}+{cLayerPressNew})");

                AssertTrue(cLayerExisting == 219 && cLayerPressEx == 5 && normalExisting == 224,
                    $"现状管（蓝色 ACI=5）非退化正常图元数准确：3-污水管-现状=219 条(另有 3 条零长度退化线共 222 条蓝色图元), 3-污水压力管-现状=5 条 (实际={cLayerExisting}+{cLayerPressEx})");

                AssertTrue(cLayerExpand == 15 && normalExpand == 15,
                    $"规划改扩建管（洋红色 ACI=6）正常图元数准确：3-污水管-规划扩建=15 条 (实际={cLayerExpand})");

                // 3.1 验证颜色与图层名不一致项：4 条绿色 (ACI=3) 现状管 (Handle: 139, 213, 241, 242)
                var mismatchHandles = report.ColorLayerMismatchItems
                    .Select(i => i.TargetHandle)
                    .OrderBy(h => h, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                Logger.Info($"  [颜色与图层不一致异常] 共检出 {report.ColorLayerMismatchItems.Count} 条，Handles=[{string.Join(", ", mismatchHandles)}]");
                foreach (PreCheckItem item in report.ColorLayerMismatchItems)
                {
                    Logger.Info($"    -> Handle={item.TargetHandle}, Layer={item.LayerName}, ACI={item.EffectiveColorAci}: {item.Description}");
                }

                var expectedGreenHandles = new HashSet<string>(new[] { "139", "213", "241", "242" }, StringComparer.OrdinalIgnoreCase);
                bool greenMatchExact = report.ColorLayerMismatchItems.Count == 4 &&
                                       report.ColorLayerMismatchItems.All(i =>
                                           expectedGreenHandles.Contains(i.TargetHandle) &&
                                           i.EffectiveColorAci == 3 &&
                                           i.LayerName == "3-污水管-现状");
                AssertTrue(greenMatchExact,
                    $"准确检出 3-污水管-现状 图层中 4 条绿色(ACI=3)颜色冲突管线: 139, 213, 241, 242 (实际=[{string.Join(", ", mismatchHandles)}])");

                // 3.2 验证退化零长度几何：检出 3-污水管-现状 中的退化零长度线 (含 Handle=184, 188, 1C8)
                var degHandles = report.DegenerateGeometryItems
                    .Select(i => i.TargetHandle)
                    .OrderBy(h => h, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                Logger.Info($"  [退化零长度几何异常] 共检出 {report.DegenerateGeometryItems.Count} 条，Handles=[{string.Join(", ", degHandles)}]");
                foreach (PreCheckItem item in report.DegenerateGeometryItems)
                {
                    Logger.Info($"    -> Handle={item.TargetHandle}, Layer={item.LayerName}: {item.Description}");
                }

                var expectedDegHandles = new HashSet<string>(new[] { "184", "188", "1C8" }, StringComparer.OrdinalIgnoreCase);
                AssertTrue(report.DegenerateGeometryItems.Count == 3 &&
                           degHandles.All(h => expectedDegHandles.Contains(h)) &&
                           degHandles.Any(h => string.Equals(h, "184", StringComparison.OrdinalIgnoreCase)),
                    $"准确检出 3-污水管-现状 图层中全部 3 条长度为 0 的退化线 (含闭合退化线 Handle=184，实际=[{string.Join(", ", degHandles)}])");

                // 3.3 验证 0污水-* 维护图层中缺少 PIPE_MAINT_ROLE 已入库标记的残留/误置图元（10D, 10F, 1A3 与 ws 块 4EA, 517, 52C）必须全部纳入待核查
                var dynamicMaintenanceHandles = new HashSet<string>(
                    new[] { "10D", "10F", "1A3", "4EA", "517", "52C" },
                    StringComparer.OrdinalIgnoreCase);
                var reportedUncommittedMaintHandles = report.NonStandardLayerItems
                    .Select(i => i.TargetHandle)
                    .Where(h => dynamicMaintenanceHandles.Contains(h))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                AssertTrue(reportedUncommittedMaintHandles.Count == 6,
                    $"0污水-* 维护图层中无 PIPE_MAINT_ROLE 已入库标记的 6 个残留/误置图元 (10D, 10F, 1A3, 4EA, 517, 52C) 全部纳入待核查 (实际={reportedUncommittedMaintHandles.Count}/6)");

                AssertTrue(report.IssueMap.Count == 13,
                    $"规划数据自检共生成 13 条待核查 CheckIssueItem (4条颜色冲突 + 3条零长度退化线 + 6条无入库标记0污水-*图元, 实际={report.IssueMap.Count})");

                // 3.4 验证 PipeDatasetContext 富化属性写入
                int enrichedWithCategory = datasetContext.PlanPipesById.Values.Count(p =>
                    !string.IsNullOrWhiteSpace(p.ResolvedCategoryId) &&
                    p.Polyline != null &&
                    p.Polyline.Attributes != null &&
                    p.Polyline.Attributes.ContainsKey("CATEGORY_ID") &&
                    p.Polyline.Attributes.ContainsKey("GHZT"));

                AssertTrue(datasetContext.PlanPipesById.Count == 256 && enrichedWithCategory == 256,
                    $"全部 256 条非退化有效规划管线（252正常+4颜色冲突）均已挂载分类属性写入 PipeDatasetContext (实际={enrichedWithCategory}/256)");
            }

            // ====================================================================
            // 场景 4：验证“颜色优先级高于图层名”归类逻辑与图元修复后的 CheckIncremental 增量重算
            // ====================================================================
            Logger.Info("--- 场景 4：验证“颜色优先级高于图层名”判定与图元修复后的 CheckIncremental 增量刷新 ---");
            using (var editDb = new Database(false, true))
            {
                editDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                editDb.CloseInput(true);

                var session = DocumentSessionManager.GetOrCreateSession(editDb);
                var planCheckSvc = new PlanDataCheckService(editDb);
                Dictionary<ObjectId, CheckIssueItem> initialIssues = planCheckSvc.CheckAll();

                // 4.1 将 3-污水管-现状 图层上的 Handle=139 管线颜色改为红色 (ACI=1，代表规划新建管)，验证颜色优先级高于图层名
                PreCheckItem item139 = planCheckSvc.LastReport.ColorLayerMismatchItems.First(i => i.TargetHandle == "139");
                using (Transaction tr = editDb.TransactionManager.StartTransaction())
                {
                    Entity ent139 = tr.GetObject(item139.TargetObjectId, OpenMode.ForWrite) as Entity;
                    ent139.Color = Color.FromColorIndex(ColorMethod.ByAci, 1); // 改为红色 ACI=1
                    tr.Commit();
                }

                PlanDataCheckReport afterRedReport = planCheckSvc.InspectPlanningData(CadConfig.PlanningData, session.DatasetContext);
                EnrichedPlanPipeInfo enriched139 = session.DatasetContext.PlanPipesByHandle["139"];
                Logger.Info(
                    $"  [颜色优先验证] Handle=139 (位于图层 {enriched139.LayerName}) 改赋红色(ACI=1)后 -> " +
                    $"判定类别={enriched139.ResolvedCategoryId}({enriched139.ResolvedCategoryName}), 颜色图层不一致标记={enriched139.HasColorLayerMismatch}");

                AssertTrue(enriched139.ResolvedCategoryId == "PlanNew" &&
                           enriched139.ResolvedCategoryName == "规划新建管" &&
                           enriched139.HasColorLayerMismatch,
                    "当管线位于现状层但颜色为红色(ACI=1)时，严格按“颜色优先级高于图层名”归类为[规划新建管]并保留颜色图层冲突提示");

                // 4.2 在内存中修复全部 13 处异常（4条绿线改回蓝色 ACI=5，擦除 3 条退化线及 6 个无入库标记 0污水-* 残留图元），验证 CheckIncremental 增量归档
                using (Transaction tr = editDb.TransactionManager.StartTransaction())
                {
                    foreach (PreCheckItem mismatch in planCheckSvc.LastReport.ColorLayerMismatchItems)
                    {
                        Entity ent = tr.GetObject(mismatch.TargetObjectId, OpenMode.ForWrite) as Entity;
                        if (ent != null)
                        {
                            ent.Color = Color.FromColorIndex(ColorMethod.ByAci, 5); // 恢复现状管标准蓝色 ACI=5
                        }
                    }

                    foreach (PreCheckItem deg in planCheckSvc.LastReport.DegenerateGeometryItems)
                    {
                        Entity ent = tr.GetObject(deg.TargetObjectId, OpenMode.ForWrite) as Entity;
                        ent?.Erase(true);
                    }

                    foreach (PreCheckItem uncomm in planCheckSvc.LastReport.NonStandardLayerItems)
                    {
                        Entity ent = tr.GetObject(uncomm.TargetObjectId, OpenMode.ForWrite) as Entity;
                        ent?.Erase(true);
                    }

                    tr.Commit();
                }

                Dictionary<ObjectId, CheckIssueItem> afterIncremental = planCheckSvc.CheckIncremental(
                    initialIssues.Keys.ToList(),
                    initialIssues);

                int resolvedCount = afterIncremental.Values.Count(i => i.Status == IssueReviewStatus.Resolved);
                int remainingPending = afterIncremental.Values.Count(i => i.Status != IssueReviewStatus.Resolved);
                Logger.Info($"  [增量重算验证] 修复全部 13 处异常后，CheckIncremental 结果：已修复(Resolved)={resolvedCount}, 剩余未修复={remainingPending}");

                AssertTrue(resolvedCount == 13 && remainingPending == 0,
                    $"PlanDataCheckService.CheckIncremental 在颜色修正、退化线清理与未入库维护层清理后自动将全部 13 条问题状态更新为 Resolved (实际={resolvedCount}/13)");
            }

            // =========================================================================
            // 场景 5：验证 CHECKPLAN 与 FlowArrowService 的多规则共存及流向属性富化同步（Commit 4.2）
            // =========================================================================
            Logger.Info("--- 场景 5：验证 CHECKPLAN 与 FlowArrowService 多规则共存及流向属性富化同步 (Commit 4.2) ---");
            using (Database comboDb = new Database(false, true))
            {
                comboDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, false, null);
                comboDb.CloseInput(true);

                var comboSession = DocumentSessionManager.GetOrCreateSession(comboDb);

                // 5.1 先执行规划数据自检（CheckPlan）并归并到会话
                var planSvc = new PlanDataCheckService(comboDb, Ed);
                comboSession.RegisterActiveRule(planSvc);
                Dictionary<ObjectId, CheckIssueItem> planIssues = planSvc.CheckAll();
                comboSession.MergeRuleIssues(planSvc.RuleId, planIssues, isIncremental: false);

                // 5.2 再执行流向箭头核查（FlowArrow）并归并到同一会话
                var flowSvc = new FlowArrowService(comboDb, Ed, false)
                {
                    MaxBufferDistance = CadConfig.MaxBufferDistance,
                    ArrowLayerName = CadConfig.ArrowLayers,
                    AngleTolerance = CadConfig.AngleTolerance,
                    PipeLayerName = CadConfig.PipeLayers
                };
                comboSession.RegisterActiveRule(flowSvc);
                Dictionary<ObjectId, CheckIssueItem> flowIssues = flowSvc.CheckAll();
                comboSession.MergeRuleIssues(flowSvc.RuleId, flowIssues, isIncremental: false);

                int checkPlanInSession = comboSession.CurrentIssues.Values.Count(i => i.RuleId == PlanDataCheckService.DefaultRuleId);
                int flowArrowInSession = comboSession.CurrentIssues.Values.Count(i => i.RuleId == "FlowArrow");
                Logger.Info(
                    $"  [多规则会话共存] ActiveRules 数={comboSession.ActiveRules.Count}, " +
                    $"会话总 CurrentIssues={comboSession.CurrentIssues.Count} (CheckPlan={checkPlanInSession}, FlowArrow={flowArrowInSession})");

                AssertTrue(comboSession.ActiveRules.Count == 2 &&
                           checkPlanInSession > 0 &&
                           flowArrowInSession == flowIssues.Count,
                    $"DocumentCheckSession 同时注册 CheckPlan 与 FlowArrow 两条活动规则，并保留 CheckPlan({checkPlanInSession}条) 与 FlowArrow({flowArrowInSession}条) 问题项");

                // 5.3 验证规划管线在 PipeDatasetContext 中同时具备规划分类属性（GHZT）与流向核查属性（LX / LX_VALID）
                int enrichedWithBoth = comboSession.DatasetContext.PlanPipesById.Values.Count(p =>
                    p.Polyline != null &&
                    p.Polyline.Attributes.ContainsKey("GHZT") &&
                    p.Polyline.Attributes.ContainsKey("LX") &&
                    p.Polyline.Attributes.ContainsKey("LX_VALID"));
                int consistentFlowPipes = comboSession.DatasetContext.PlanPipesById.Values.Count(p => p.IsFlowDirectionConsistent == true);

                Logger.Info(
                    $"  [上下文富化同步] PlanPipesById 总数={comboSession.DatasetContext.PlanPipesById.Count}, " +
                    $"同时具备规划状态(GHZT)与流向属性(LX)的管线数={enrichedWithBoth}, 流向一致管线数={consistentFlowPipes}");

                AssertTrue(comboSession.DatasetContext.PlanPipesById.Count == 256 &&
                           enrichedWithBoth == 256 &&
                           consistentFlowPipes > 100,
                    $"FlowArrowService 核查完成后将全部 256 条有效规划管线的流向属性(LX/LX_VALID)同步写入 PipeDatasetContext 且过滤退化线 (实际={enrichedWithBoth}/256, 顺向={consistentFlowPipes})");
            }

            // =========================================================================
            // 场景 6：验证 Stage 10 Commit 10.1 CHKCUR（新版数据核查）含专业关键字的非标图层名称检查与增量修复
            // =========================================================================
            Logger.Info("--- 场景 6：验证 CHKCUR（新版数据核查）非标专业图层名称检查及设施图层免误报 ---");
            using (Database nonStdDb = new Database(false, true))
            {
                nonStdDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, false, null);
                nonStdDb.CloseInput(true);

                ObjectId misnamedPipeId = ObjectId.Null;
                ObjectId pumpStationPolyId = ObjectId.Null;
                ObjectId committedMaintPipeId = ObjectId.Null;
                ObjectId uncommittedMaintPipeId = ObjectId.Null;

                using (Transaction trAdd = nonStdDb.TransactionManager.StartTransaction())
                {
                    LayerTable lt = (LayerTable)trAdd.GetObject(nonStdDb.LayerTableId, OpenMode.ForWrite);
                    ObjectId misnamedLayerId;
                    if (!lt.Has("3-污水管-新建"))
                    {
                        var misnamedLtr = new LayerTableRecord
                        {
                            Name = "3-污水管-新建",
                            Color = Color.FromColorIndex(ColorMethod.ByAci, 1)
                        };
                        misnamedLayerId = lt.Add(misnamedLtr);
                        trAdd.AddNewlyCreatedDBObject(misnamedLtr, true);
                    }
                    else
                    {
                        misnamedLayerId = lt["3-污水管-新建"];
                    }

                    ObjectId facilityLayerId;
                    if (!lt.Has("污水提升泵站"))
                    {
                        var facilityLtr = new LayerTableRecord
                        {
                            Name = "污水提升泵站",
                            Color = Color.FromColorIndex(ColorMethod.ByAci, 7)
                        };
                        facilityLayerId = lt.Add(facilityLtr);
                        trAdd.AddNewlyCreatedDBObject(facilityLtr, true);
                    }
                    else
                    {
                        facilityLayerId = lt["污水提升泵站"];
                    }

                    BlockTable bt = (BlockTable)trAdd.GetObject(nonStdDb.BlockTableId, OpenMode.ForRead);
                    BlockTableRecord ms = (BlockTableRecord)trAdd.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                    var misnamedPl = new Polyline(2);
                    misnamedPl.SetDatabaseDefaults(nonStdDb);
                    misnamedPl.AddVertexAt(0, new Autodesk.AutoCAD.Geometry.Point2d(100, 100), 0, 0, 0);
                    misnamedPl.AddVertexAt(1, new Autodesk.AutoCAD.Geometry.Point2d(150, 100), 0, 0, 0);
                    misnamedPl.LayerId = misnamedLayerId;
                    misnamedPipeId = ms.AppendEntity(misnamedPl);
                    trAdd.AddNewlyCreatedDBObject(misnamedPl, true);

                    var pumpPl = new Polyline(2);
                    pumpPl.SetDatabaseDefaults(nonStdDb);
                    pumpPl.AddVertexAt(0, new Autodesk.AutoCAD.Geometry.Point2d(200, 200), 0, 0, 0);
                    pumpPl.AddVertexAt(1, new Autodesk.AutoCAD.Geometry.Point2d(220, 200), 0, 0, 0);
                    pumpPl.LayerId = facilityLayerId;
                    pumpStationPolyId = ms.AppendEntity(pumpPl);
                    trAdd.AddNewlyCreatedDBObject(pumpPl, true);

                    ObjectId maintLayerId;
                    if (!lt.Has("0污水-已核实需新增"))
                    {
                        var maintLtr = new LayerTableRecord
                        {
                            Name = "0污水-已核实需新增",
                            Color = Color.FromColorIndex(ColorMethod.ByAci, 5)
                        };
                        maintLayerId = lt.Add(maintLtr);
                        trAdd.AddNewlyCreatedDBObject(maintLtr, true);
                    }
                    else
                    {
                        maintLayerId = lt["0污水-已核实需新增"];
                    }

                    var committedPl = new Polyline(2);
                    committedPl.SetDatabaseDefaults(nonStdDb);
                    committedPl.AddVertexAt(0, new Autodesk.AutoCAD.Geometry.Point2d(300, 300), 0, 0, 0);
                    committedPl.AddVertexAt(1, new Autodesk.AutoCAD.Geometry.Point2d(360, 300), 0, 0, 0);
                    committedPl.LayerId = maintLayerId;
                    committedMaintPipeId = ms.AppendEntity(committedPl);
                    trAdd.AddNewlyCreatedDBObject(committedPl, true);
                    process_pipeline.Core.Maintenance.SourceRoleRegistry.WriteRoleToXData(
                        nonStdDb,
                        trAdd,
                        committedPl,
                        new process_pipeline.Core.Maintenance.SourceRoleRecord
                        {
                            Role = process_pipeline.Core.Maintenance.PipeSourceRole.PlanA,
                            PipeId = "A_COMMITTED_TEST",
                            LocalHandle = committedMaintPipeId.Handle.ToString(),
                            CommittedLengthMeters = 60.0,
                            CommittedCaseId = "CASE-06"
                        });

                    var uncommittedPl = new Polyline(2);
                    uncommittedPl.SetDatabaseDefaults(nonStdDb);
                    uncommittedPl.AddVertexAt(0, new Autodesk.AutoCAD.Geometry.Point2d(400, 300), 0, 0, 0);
                    uncommittedPl.AddVertexAt(1, new Autodesk.AutoCAD.Geometry.Point2d(460, 300), 0, 0, 0);
                    uncommittedPl.LayerId = maintLayerId;
                    uncommittedMaintPipeId = ms.AppendEntity(uncommittedPl);
                    trAdd.AddNewlyCreatedDBObject(uncommittedPl, true);

                    trAdd.Commit();
                }

                var nonStdSession = DocumentSessionManager.GetOrCreateSession(nonStdDb);
                var chkCurSvc = new PlanDataCheckService(nonStdDb);
                Dictionary<ObjectId, CheckIssueItem> chkCurIssues = chkCurSvc.CheckAll();

                AssertTrue(
                    chkCurSvc.RuleName == "新版数据核查" &&
                    chkCurSvc.LastReport.NonStandardLayerItems.Count == 8 &&
                    chkCurIssues.TryGetValue(misnamedPipeId, out CheckIssueItem nonStdIssue) &&
                    nonStdIssue.RuleName == "新版数据核查" &&
                    nonStdIssue.Description.Contains("3-污水管-新建") &&
                    nonStdIssue.GetEffectiveSolution().Contains("移入标准图层") &&
                    chkCurIssues.TryGetValue(uncommittedMaintPipeId, out CheckIssueItem uncommMaintIssue) &&
                    uncommMaintIssue.Description.Contains("缺少已入库标记") &&
                    !chkCurIssues.ContainsKey(committedMaintPipeId) &&
                    !chkCurIssues.ContainsKey(pumpStationPolyId),
                    "[CHKCUR 非标与0污水-*入库准入检查] 准确检出非标图层与无入库标记的0污水-*管线，精准放行带PIPE_MAINT_ROLE标记的已入库管线与设施图层");

                // 将非标图层管线移入标准图层 3-污水管-2025新建 并赋红色 ACI=1，验证增量修复为 Resolved
                using (Transaction trFixLayer = nonStdDb.TransactionManager.StartTransaction())
                {
                    LayerTable ltFix = (LayerTable)trFixLayer.GetObject(nonStdDb.LayerTableId, OpenMode.ForRead);
                    var plFix = (Entity)trFixLayer.GetObject(misnamedPipeId, OpenMode.ForWrite);
                    plFix.LayerId = ltFix["3-污水管-2025新建"];
                    plFix.Color = Color.FromColorIndex(ColorMethod.ByAci, 1);
                    trFixLayer.Commit();
                }

                var afterFixLayer = chkCurSvc.CheckIncremental(new List<ObjectId> { misnamedPipeId }, chkCurIssues);
                AssertTrue(
                    afterFixLayer.TryGetValue(misnamedPipeId, out CheckIssueItem resolvedNonStd) &&
                    resolvedNonStd.Status == IssueReviewStatus.Resolved,
                    "[CHKCUR 增量修复] 将非标图层管线移至标准图层 '3-污水管-2025新建' 后自动归档为 Resolved");
            }

            // =========================================================================
            // 场景 7：验证 Stage 10 Commit 10.4 CHKFLOW 一管多箭头方向归拢判定及全量箭头关联外框/连线
            // =========================================================================
            Logger.Info("--- 场景 7：验证 CHKFLOW 一管多箭头同向直接通过、全反向一键翻转、同反向混杂不漏检及全量连线 ---");
            using (Database multiArrowDb = new Database(true, true))
            {
                Database prevW = HostApplicationServices.WorkingDatabase;
                ObjectId pipeAllSameId = ObjectId.Null;
                ObjectId pipeAllRevId = ObjectId.Null;
                ObjectId pipeMixed3Id = ObjectId.Null;
                try
                {
                    HostApplicationServices.WorkingDatabase = multiArrowDb;
                    using (Transaction trMa = multiArrowDb.TransactionManager.StartTransaction())
                    {
                        LayerTable ltMa = (LayerTable)trMa.GetObject(multiArrowDb.LayerTableId, OpenMode.ForWrite);
                        var ltrPipe = new LayerTableRecord
                        {
                            Name = "3-污水管-2025新建",
                            Color = Color.FromColorIndex(ColorMethod.ByAci, 1)
                        };
                        ObjectId lidPipe = ltMa.Add(ltrPipe);
                        trMa.AddNewlyCreatedDBObject(ltrPipe, true);

                        var ltrArr = new LayerTableRecord { Name = "3-标注-流向" };
                        ObjectId lidArr = ltMa.Add(ltrArr);
                        trMa.AddNewlyCreatedDBObject(ltrArr, true);

                        BlockTable btMa = (BlockTable)trMa.GetObject(multiArrowDb.BlockTableId, OpenMode.ForWrite);
                        var arrowDef = new BlockTableRecord { Name = "jt-test" };
                        ObjectId arrowDefId = btMa.Add(arrowDef);
                        trMa.AddNewlyCreatedDBObject(arrowDef, true);
                        var arrowSeg = new Line(Autodesk.AutoCAD.Geometry.Point3d.Origin, new Autodesk.AutoCAD.Geometry.Point3d(2.0, 0, 0));
                        arrowSeg.SetDatabaseDefaults(multiArrowDb);
                        arrowDef.AppendEntity(arrowSeg);
                        trMa.AddNewlyCreatedDBObject(arrowSeg, true);

                        BlockTableRecord msMa = (BlockTableRecord)trMa.GetObject(btMa[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                        ObjectId AddHorizPipe(double y)
                        {
                            var pl = new Polyline(2);
                            pl.SetDatabaseDefaults(multiArrowDb);
                            pl.AddVertexAt(0, new Autodesk.AutoCAD.Geometry.Point2d(0, y), 0, 0, 0);
                            pl.AddVertexAt(1, new Autodesk.AutoCAD.Geometry.Point2d(300, y), 0, 0, 0); // 方向 0°（向东）
                            pl.LayerId = lidPipe;
                            ObjectId pid = msMa.AppendEntity(pl);
                            trMa.AddNewlyCreatedDBObject(pl, true);
                            return pid;
                        }

                        // 注意：GeometryHelper.ArrowAngle(br) 默认正西(180°)为基准：(br.Rotation * 180/PI + 180) % 360
                        // 因此向东(0°)对应 br.Rotation = Math.PI，向西(180°)对应 br.Rotation = 0.0
                        void AddArrowAt(double x, double y, bool pointEastSameAsPipe)
                        {
                            var br = new BlockReference(new Autodesk.AutoCAD.Geometry.Point3d(x, y, 0), arrowDefId);
                            br.SetDatabaseDefaults(multiArrowDb);
                            br.LayerId = lidArr;
                            br.Rotation = pointEastSameAsPipe ? Math.PI : 0.0;
                            msMa.AppendEntity(br);
                            trMa.AddNewlyCreatedDBObject(br, true);
                        }

                        // 1) y=0：3 个箭头全部同向 -> 应归拢直接通过（0 问题）
                        pipeAllSameId = AddHorizPipe(0.0);
                        AddArrowAt(50.0, 3.0, true);
                        AddArrowAt(150.0, 4.0, true);
                        AddArrowAt(250.0, 5.0, true);

                        // 2) y=200：3 个箭头全部反向 -> 应归拢为 1 条 DirectionConflict（含全部 3 个箭头外框与连线，支持翻转）
                        pipeAllRevId = AddHorizPipe(200.0);
                        AddArrowAt(50.0, 203.0, false);
                        AddArrowAt(150.0, 204.0, false);
                        AddArrowAt(250.0, 205.0, false);

                        // 3) y=400：前 2 个较近箭头同向(dist=2m, 3m)，第 3 个箭头反向(dist=8m) -> 修复原 takeCount=2 漏检，必须检出 OneToMany 冲突且含全部 3 根连线！
                        pipeMixed3Id = AddHorizPipe(400.0);
                        AddArrowAt(50.0, 402.0, true);
                        AddArrowAt(150.0, 403.0, true);
                        AddArrowAt(250.0, 408.0, false);

                        trMa.Commit();
                    }

                    var maSession = DocumentSessionManager.GetOrCreateSession(multiArrowDb);
                    maSession.ClearAll();
                    var maFlowSvc = new FlowArrowService(multiArrowDb, null, false) { SuppressBlockingDialog = true };
                    var maIssues = maFlowSvc.CheckAll();

                    bool samePassed = !maIssues.ContainsKey(pipeAllSameId) &&
                                      maSession.DatasetContext.PlanPipesById.TryGetValue(pipeAllSameId, out var sameInfo) &&
                                      sameInfo.IsFlowDirectionConsistent == true;

                    bool revConsolidated = maIssues.TryGetValue(pipeAllRevId, out CheckIssueItem revIssue) &&
                                           revIssue.Type == process_pipeline.Utils.ProblemType.DirectionConflict &&
                                           revIssue.PossibleMatches.Count == 3 &&
                                           revIssue.RelatedObjectIds.Count == 3 &&
                                           revIssue.Description.Contains("3 个流向箭头方向均相反");

                    bool mixed3Caught = maIssues.TryGetValue(pipeMixed3Id, out CheckIssueItem mixedIssue) &&
                                        mixedIssue.Type == process_pipeline.Utils.ProblemType.OneToMany &&
                                        mixedIssue.PossibleMatches.Count == 3 &&
                                        mixedIssue.RelatedObjectIds.Count == 3 &&
                                        mixedIssue.Description.Contains("一管多箭头方向冲突");

                    var maVm = new process_pipeline.Forms.MainCheckWindowViewModel();
                    maVm.UpdateFromIssueItems(maIssues.Values, isIncremental: false);
                    var rowRev = maVm.Rows.FirstOrDefault(r => r.TargetObjectId == pipeAllRevId);
                    var rowMixed = maVm.Rows.FirstOrDefault(r => r.TargetObjectId == pipeMixed3Id);

                    maVm.SetSelectedRows(new[] { rowRev }, syncCadSelection: false);
                    bool canReverseAllRev = maVm.CanReverseSelectedPipe();
                    maVm.SetSelectedRows(new[] { rowMixed }, syncCadSelection: false);
                    bool cannotReverseMixed = !maVm.CanReverseSelectedPipe();

                    AssertTrue(
                        samePassed && revConsolidated && mixed3Caught && canReverseAllRev && cannotReverseMixed,
                        "[CHKFLOW 多箭头归拢闭环] 3同向直接通过、3全反向支持一键翻转且挂齐3连线、2近同向+1远反向精准检出冲突不漏检且隐藏无效翻转菜单");
                }
                finally
                {
                    if (prevW != null) HostApplicationServices.WorkingDatabase = prevW;
                }
            }

            // =========================================================================
            // 场景 8：验证 CHKCUR 方案 A 右键一键修复闭环（移入推荐/指定规划图层+随层、删除残留/退化图元、1A3+AD 1:1 匹配联动与完整 Undo/Redo）
            // =========================================================================
            Logger.Info("--- 场景 8：验证 CHKCUR 右键一键移入标准规划图层、随层颜色修正、残留/退化图元删除与 Undo/Redo 闭环 ---");
            using (Database fixDb = new Database(false, true))
            {
                fixDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                Database prevW8 = HostApplicationServices.WorkingDatabase;
                try
                {
                    HostApplicationServices.WorkingDatabase = fixDb;
                    var fixSession = DocumentSessionManager.GetOrCreateSession(fixDb);
                    fixSession.ClearAll();

                    var chkPlanSvc8 = new PlanDataCheckService(fixDb) { SuppressBlockingDialog = true };
                    Dictionary<ObjectId, CheckIssueItem> planIssues8 = chkPlanSvc8.CheckAll();

                    var vm8 = new process_pipeline.Forms.MainCheckWindowViewModel();
                    vm8.SwitchActiveDatabase(fixDb);
                    vm8.UpdateFromIssueItems(planIssues8.Values, isIncremental: false);

                    var row1A3 = vm8.Rows.FirstOrDefault(r => string.Equals(r.Id, "1A3", StringComparison.OrdinalIgnoreCase));
                    var row10D = vm8.Rows.FirstOrDefault(r => string.Equals(r.Id, "10D", StringComparison.OrdinalIgnoreCase));
                    var row10F = vm8.Rows.FirstOrDefault(r => string.Equals(r.Id, "10F", StringComparison.OrdinalIgnoreCase));
                    var row139 = vm8.Rows.FirstOrDefault(r => string.Equals(r.Id, "139", StringComparison.OrdinalIgnoreCase));
                    var row184 = vm8.Rows.FirstOrDefault(r => string.Equals(r.Id, "184", StringComparison.OrdinalIgnoreCase));
                    var row4EA = vm8.Rows.FirstOrDefault(r => string.Equals(r.Id, "4EA", StringComparison.OrdinalIgnoreCase));
                    var row517 = vm8.Rows.FirstOrDefault(r => string.Equals(r.Id, "517", StringComparison.OrdinalIgnoreCase));
                    var row52C = vm8.Rows.FirstOrDefault(r => string.Equals(r.Id, "52C", StringComparison.OrdinalIgnoreCase));

                    AssertTrue(
                        row1A3 != null && row10D != null && row10F != null && row139 != null &&
                        row184 != null && row4EA != null && row517 != null && row52C != null,
                        "[CHKCUR 方案A前置] 成功加载新版数据全部待测异常行 (1A3/10D/10F/139/184/4EA/517/52C)");

                    // 8.1 选中 [1A3]（0污水-已核实需新增 蓝色现状管）-> 一键移入推荐图层 3-污水管-现状 -> CHKATTR 精准匹配 AD (d600) -> Undo/Redo
                    vm8.SetSelectedRows(new[] { row1A3 }, syncCadSelection: false);
                    bool menu1A3Ok =
                        vm8.MoveToRecommendedPlanLayerVisibility == System.Windows.Visibility.Visible &&
                        vm8.RecommendedPlanLayerName == "3-污水管-现状" &&
                        vm8.MoveToRecommendedPlanLayerHeader == "移入推荐图层：3-污水管-现状" &&
                        vm8.MoveToSpecificPlanLayerVisibility == System.Windows.Visibility.Visible &&
                        vm8.MoveToSpecificPlanLayerHeader == "移入指定图层" &&
                        vm8.PlanLayerMoveOptions.Count == 5 &&
                        vm8.PlanLayerMoveOptions.All(o => o.Swatch != null && o.Swatch.FillBrush != null &&
                            !o.Header.Contains("·红") && !o.Header.Contains("·蓝") && !o.Header.Contains("·洋红")) &&
                        vm8.PlanLayerMoveOptions.First(o => o.TargetLayerName == "3-污水管-2025新建").SwatchColor == System.Windows.Media.Color.FromRgb(255, 0, 0) &&
                        vm8.PlanLayerMoveOptions.First(o => o.TargetLayerName == "3-污水管-现状").SwatchColor == System.Windows.Media.Color.FromRgb(0, 0, 255) &&
                        vm8.PlanLayerMoveOptions.First(o => o.TargetLayerName == "3-污水管-规划扩建").SwatchColor == System.Windows.Media.Color.FromRgb(255, 0, 255) &&
                        vm8.ErasePlanEntitiesVisibility == System.Windows.Visibility.Visible &&
                        vm8.ErasePlanEntitiesHeader == "删除该残留图元";

                    vm8.MoveToRecommendedPlanLayerCommand.Execute(null);
                    string layer1A3AfterMove = string.Empty;
                    int color1A3AfterMove = -1;
                    using (var tr8 = fixDb.TransactionManager.StartOpenCloseTransaction())
                    {
                        var ent1A3 = (Entity)tr8.GetObject(row1A3.TargetObjectId, OpenMode.ForRead);
                        layer1A3AfterMove = ent1A3.Layer;
                        color1A3AfterMove = ent1A3.ColorIndex;
                        tr8.Commit();
                    }

                    // 移回标准规划图层后运行 CHKATTR，确认 [AD] (d600) 立即与 [1A3] 1:1 匹配成功
                    var mgSvc8 = new MatchGroupService(fixDb) { UsePlanningTextMode = true, SuppressBlockingDialog = true };
                    var mgIssues8 = mgSvc8.CheckAll();
                    bool adNoLongerOrphan = !mgIssues8.Values.Any(i => string.Equals(i.TargetHandle, "AD", StringComparison.OrdinalIgnoreCase));
                    bool pipe1A3MatchedAd = fixSession.DatasetContext.PlanPipesById.TryGetValue(row1A3.TargetObjectId, out var info1A3) &&
                                            string.Equals(info1A3.MatchedTextHandle, "AD", StringComparison.OrdinalIgnoreCase) &&
                                            info1A3.TextDiameter.HasValue && Math.Abs(info1A3.TextDiameter.Value - 600.0) < 1e-3;

                    // Undo 回退验证
                    vm8.UndoCommand.Execute(null);
                    string layer1A3AfterUndo = string.Empty;
                    int color1A3AfterUndo = -1;
                    using (var tr8u = fixDb.TransactionManager.StartOpenCloseTransaction())
                    {
                        var ent1A3 = (Entity)tr8u.GetObject(row1A3.TargetObjectId, OpenMode.ForRead);
                        layer1A3AfterUndo = ent1A3.Layer;
                        color1A3AfterUndo = ent1A3.ColorIndex;
                        tr8u.Commit();
                    }

                    // Redo 重做验证
                    vm8.RedoCommand.Execute(null);
                    string layer1A3AfterRedo = string.Empty;
                    int color1A3AfterRedo = -1;
                    using (var tr8r = fixDb.TransactionManager.StartOpenCloseTransaction())
                    {
                        var ent1A3 = (Entity)tr8r.GetObject(row1A3.TargetObjectId, OpenMode.ForRead);
                        layer1A3AfterRedo = ent1A3.Layer;
                        color1A3AfterRedo = ent1A3.ColorIndex;
                        tr8r.Commit();
                    }

                    AssertTrue(
                        menu1A3Ok &&
                        layer1A3AfterMove == "3-污水管-现状" && color1A3AfterMove == 256 &&
                        adNoLongerOrphan && pipe1A3MatchedAd &&
                        layer1A3AfterUndo == "0污水-已核实需新增" && color1A3AfterUndo == 5 &&
                        layer1A3AfterRedo == "3-污水管-现状" && color1A3AfterRedo == 256 &&
                        row1A3.SourceIssue.Status == IssueReviewStatus.Resolved,
                        "[CHKCUR 方案A 1A3移入联动与Undo/Redo] 1A3一键移入'3-污水管-现状'(ByLayer)后与标注[AD](d600)实现1:1匹配，且Undo/Redo完整可逆");

                    // 8.2 颜色不一致管线 [139]（3-污水管-现状 绿色 ACI=3）-> 推荐随层修正且隐藏删除菜单 -> Undo 回退绿色
                    vm8.SetSelectedRows(new[] { row139 }, syncCadSelection: false);
                    bool menu139Ok =
                        vm8.MoveToRecommendedPlanLayerVisibility == System.Windows.Visibility.Visible &&
                        vm8.MoveToRecommendedPlanLayerHeader == "修正颜色为随层：3-污水管-现状" &&
                        vm8.MoveToSpecificPlanLayerVisibility == System.Windows.Visibility.Visible &&
                        vm8.ErasePlanEntitiesVisibility == System.Windows.Visibility.Collapsed;

                    vm8.MoveToRecommendedPlanLayerCommand.Execute(null);
                    int color139AfterFix = -1;
                    using (var tr139 = fixDb.TransactionManager.StartOpenCloseTransaction())
                    {
                        color139AfterFix = ((Entity)tr139.GetObject(row139.TargetObjectId, OpenMode.ForRead)).ColorIndex;
                        tr139.Commit();
                    }
                    vm8.UndoCommand.Execute(null);
                    int color139AfterUndo = -1;
                    using (var tr139u = fixDb.TransactionManager.StartOpenCloseTransaction())
                    {
                        color139AfterUndo = ((Entity)tr139u.GetObject(row139.TargetObjectId, OpenMode.ForRead)).ColorIndex;
                        tr139u.Commit();
                    }

                    AssertTrue(
                        menu139Ok && color139AfterFix == 256 && color139AfterUndo == 3,
                        "[CHKCUR 方案A 颜色随层修正] [139]一键修正为ByLayer且不暴露误删按钮，Undo精准恢复绿色ACI=3");

                    // 8.3 多选异色未入库曲线 [10D(洋红), 10F(红)] -> 隐藏单推荐项、保留指定规划图层二级菜单与批量删除
                    vm8.SetSelectedRows(new[] { row10D, row10F }, syncCadSelection: false);
                    bool mixedCurveMenuOk =
                        vm8.MoveToRecommendedPlanLayerVisibility == System.Windows.Visibility.Collapsed &&
                        vm8.MoveToSpecificPlanLayerVisibility == System.Windows.Visibility.Visible &&
                        vm8.MoveToSpecificPlanLayerHeader == "批量移入指定图层 (共 2 条)" &&
                        vm8.ErasePlanEntitiesVisibility == System.Windows.Visibility.Visible;

                    // 通过二级菜单单选将 [10D] 移入 3-污水管-规划扩建
                    vm8.SetSelectedRows(new[] { row10D }, syncCadSelection: false);
                    var expandOpt = vm8.PlanLayerMoveOptions.FirstOrDefault(o => o.TargetLayerName == "3-污水管-规划扩建");
                    expandOpt?.SelectCommand.Execute(null);
                    string layer10DAfterMove = string.Empty;
                    using (var tr10D = fixDb.TransactionManager.StartOpenCloseTransaction())
                    {
                        layer10DAfterMove = ((Entity)tr10D.GetObject(row10D.TargetObjectId, OpenMode.ForRead)).Layer;
                        tr10D.Commit();
                    }
                    vm8.UndoCommand.Execute(null);

                    AssertTrue(
                        mixedCurveMenuOk && expandOpt != null && layer10DAfterMove == "3-污水管-规划扩建",
                        "[CHKCUR 方案A 二级菜单指定图层] 异色多选智能隐藏单推荐项，二级菜单可一键移入指定标准规划图层");

                    // 8.4 维护图层残留属性块 [4EA, 517, 52C] -> 禁止移入管线图层、支持批量删除与完整 Undo/Redo
                    vm8.SetSelectedRows(new[] { row4EA, row517, row52C }, syncCadSelection: false);
                    bool blockMenuOk =
                        vm8.MoveToRecommendedPlanLayerVisibility == System.Windows.Visibility.Collapsed &&
                        vm8.MoveToSpecificPlanLayerVisibility == System.Windows.Visibility.Collapsed &&
                        vm8.ErasePlanEntitiesVisibility == System.Windows.Visibility.Visible &&
                        vm8.ErasePlanEntitiesHeader == "批量删除选中残留/异常图元 (共 3 项)";

                    vm8.EraseSelectedPlanEntitiesCommand.Execute(null);
                    bool blocksErased = row4EA.TargetObjectId.IsErased && row517.TargetObjectId.IsErased && row52C.TargetObjectId.IsErased &&
                                        row4EA.SourceIssue.Status == IssueReviewStatus.Resolved;

                    vm8.UndoCommand.Execute(null);
                    bool blocksRestored = !row4EA.TargetObjectId.IsErased && !row517.TargetObjectId.IsErased && !row52C.TargetObjectId.IsErased &&
                                          row4EA.SourceIssue.Status == IssueReviewStatus.Pending;

                    vm8.RedoCommand.Execute(null);
                    bool blocksReErased = row4EA.TargetObjectId.IsErased && row517.TargetObjectId.IsErased && row52C.TargetObjectId.IsErased;

                    AssertTrue(
                        blockMenuOk && blocksErased && blocksRestored && blocksReErased,
                        "[CHKCUR 方案A 残留块批量删除与Undo/Redo] 4EA/517/52C 隐藏移层菜单，批量删除与 Ctrl+Z/Ctrl+Y 恢复完全无损");

                    // 8.5 退化零长度图元 [184] -> 仅显示删除该退化图元，删除与 Undo 恢复正常
                    vm8.SetSelectedRows(new[] { row184 }, syncCadSelection: false);
                    bool degMenuOk =
                        vm8.MoveToRecommendedPlanLayerVisibility == System.Windows.Visibility.Collapsed &&
                        vm8.MoveToSpecificPlanLayerVisibility == System.Windows.Visibility.Collapsed &&
                        vm8.ErasePlanEntitiesVisibility == System.Windows.Visibility.Visible &&
                        vm8.ErasePlanEntitiesHeader == "删除该退化图元";

                    vm8.EraseSelectedPlanEntitiesCommand.Execute(null);
                    bool degErased = row184.TargetObjectId.IsErased && row184.SourceIssue.Status == IssueReviewStatus.Resolved;
                    vm8.UndoCommand.Execute(null);
                    bool degRestored = !row184.TargetObjectId.IsErased && row184.SourceIssue.Status == IssueReviewStatus.Pending;

                    AssertTrue(
                        degMenuOk && degErased && degRestored,
                        "[CHKCUR 方案A 退化图元删除与Undo] [184] 仅暴露'删除该退化图元'，删除后可按 Ctrl+Z 完整恢复");

                    // 8.6 验证二级菜单色块 O(5) 定点实时更新与无变更零重建复用
                    vm8.SetSelectedRows(new[] { row139 }, syncCadSelection: false);
                    var optExisting = vm8.PlanLayerMoveOptions.First(o => o.TargetLayerName == "3-污水管-现状");
                    var swatchBefore = optExisting.Swatch;
                    vm8.RefreshPlanLayerSwatches();
                    bool zeroAllocWhenUnchanged = ReferenceEquals(optExisting.Swatch, swatchBefore) &&
                                                  optExisting.SwatchColor == System.Windows.Media.Color.FromRgb(0, 0, 255);

                    // 在 CAD 数据库中将 '3-污水管-现状' 图层颜色修改为青色 ACI=4 (0,255,255)
                    using (Transaction trChgColor = fixDb.TransactionManager.StartTransaction())
                    {
                        var ltChg = (LayerTable)trChgColor.GetObject(fixDb.LayerTableId, OpenMode.ForRead);
                        var ltrChg = (LayerTableRecord)trChgColor.GetObject(ltChg["3-污水管-现状"], OpenMode.ForWrite);
                        ltrChg.Color = Color.FromColorIndex(ColorMethod.ByAci, 4);
                        trChgColor.Commit();
                    }

                    vm8.RefreshPlanLayerSwatches();
                    var optAfterChg = vm8.PlanLayerMoveOptions.First(o => o.TargetLayerName == "3-污水管-现状");
                    bool updatedInPlaceToCyan = ReferenceEquals(optAfterChg, optExisting) &&
                                                !ReferenceEquals(optAfterChg.Swatch, swatchBefore) &&
                                                optAfterChg.SwatchColor == System.Windows.Media.Color.FromRgb(0, 255, 255);

                    // 改回蓝色 ACI=5 后再次校验实时同步
                    using (Transaction trRestoreColor = fixDb.TransactionManager.StartTransaction())
                    {
                        var ltRes = (LayerTable)trRestoreColor.GetObject(fixDb.LayerTableId, OpenMode.ForRead);
                        var ltrRes = (LayerTableRecord)trRestoreColor.GetObject(ltRes["3-污水管-现状"], OpenMode.ForWrite);
                        ltrRes.Color = Color.FromColorIndex(ColorMethod.ByAci, 5);
                        trRestoreColor.Commit();
                    }
                    vm8.RefreshPlanLayerSwatches();
                    bool restoredBackToBlue = optAfterChg.SwatchColor == System.Windows.Media.Color.FromRgb(0, 0, 255);

                    AssertTrue(
                        zeroAllocWhenUnchanged && updatedInPlaceToCyan && restoredBackToBlue,
                        "[CHKCUR 方案A 色块实时同步与零重建复用] 图层色未变时零重建复用冻结画刷，CAD改色后右键弹出前原地刷新为最新真实色块");
                }
                finally
                {
                    if (prevW8 != null) HostApplicationServices.WorkingDatabase = prevW8;
                }
            }

            // =========================================================================
            // 场景 9：验证左侧【图层】树按“数据源 -> 图层”两级分组、点击数据源节点按数据文件筛选及新版/上版同名图层隔离
            // =========================================================================
            Logger.Info("--- 场景 9：验证左侧【图层】树两级分组（数据源 -> 图层）、数据源筛选与同名图层彻底隔离 ---");
            {
                var mixedIssues = new List<CheckIssueItem>
                {
                    new CheckIssueItem
                    {
                        IssueId = "CheckPlan:NEW_1:0",
                        RuleId = PlanDataCheckService.DefaultRuleId,
                        RuleName = PlanDataCheckService.DefaultRuleName,
                        TargetHandle = "1A3",
                        DataSourceName = "新版数据",
                        LayerName = "0污水-已核实需新增",
                        Status = IssueReviewStatus.Pending,
                        Description = "新版未入库管线",
                        Remark = "新版未入库管线"
                    },
                    new CheckIssueItem
                    {
                        IssueId = "CheckPlan:NEW_2:0",
                        RuleId = PlanDataCheckService.DefaultRuleId,
                        RuleName = PlanDataCheckService.DefaultRuleName,
                        TargetHandle = "139",
                        DataSourceName = "新版数据",
                        LayerName = "3-污水管-现状",
                        Status = IssueReviewStatus.Pending,
                        Description = "新版颜色不一致",
                        Remark = "新版颜色不一致"
                    },
                    new CheckIssueItem
                    {
                        IssueId = "CompareSegment:PREV_B1:MISSING",
                        RuleId = CompareSegmentService.DefaultRuleId,
                        RuleName = CompareSegmentService.DefaultRuleName,
                        TargetHandle = "上版_B1",
                        DataSourceName = "上版数据",
                        LayerName = "0污水-已核实需新增",
                        Status = IssueReviewStatus.Pending,
                        Description = "上版管段在新版中缺失",
                        Remark = "上版管段在新版中缺失"
                    },
                    new CheckIssueItem
                    {
                        IssueId = "CompareSegment:PREV_B2:MISSING",
                        RuleId = CompareSegmentService.DefaultRuleId,
                        RuleName = CompareSegmentService.DefaultRuleName,
                        TargetHandle = "上版_B2",
                        DataSourceName = "上版数据",
                        LayerName = "0污水-规划新建",
                        Status = IssueReviewStatus.Pending,
                        Description = "上版管段在新版中缺失2",
                        Remark = "上版管段在新版中缺失2"
                    }
                };

                var vm9 = new process_pipeline.Forms.MainCheckWindowViewModel();
                vm9.UpdateFromIssueItems(mixedIssues, isIncremental: false);

                var layerRoot9 = vm9.TreeNodes.FirstOrDefault(n => n.FilterKind == process_pipeline.Forms.TreeFilterKind.LayerRoot);
                var newDsNode = layerRoot9?.Children.FirstOrDefault(c => c.FilterKind == process_pipeline.Forms.TreeFilterKind.DataSourceCategory && c.DataSourceFilter == "新版数据");
                var prevDsNode = layerRoot9?.Children.FirstOrDefault(c => c.FilterKind == process_pipeline.Forms.TreeFilterKind.DataSourceCategory && c.DataSourceFilter == "上版数据");
                var newSameLayerNode = newDsNode?.Children.FirstOrDefault(c => c.FilterKind == process_pipeline.Forms.TreeFilterKind.LayerItem && c.LayerFilter == "0污水-已核实需新增");
                var prevSameLayerNode = prevDsNode?.Children.FirstOrDefault(c => c.FilterKind == process_pipeline.Forms.TreeFilterKind.LayerItem && c.LayerFilter == "0污水-已核实需新增");

                bool treeStructureOk =
                    layerRoot9 != null &&
                    layerRoot9.Children.Count == 2 &&
                    ReferenceEquals(layerRoot9.Children[0], newDsNode) &&
                    ReferenceEquals(layerRoot9.Children[1], prevDsNode) &&
                    newDsNode.CountText == "(2)" &&
                    prevDsNode.CountText == "(2)" &&
                    newSameLayerNode != null && newSameLayerNode.CountText == "(1)" &&
                    prevSameLayerNode != null && prevSameLayerNode.CountText == "(1)";

                // 1) 点击【新版数据】节点 -> 仅显示新版数据 2 行
                vm9.SelectedTreeNode = newDsNode;
                var visNewDs = vm9.GetVisibleRows();
                bool filterNewDsOk = visNewDs.Count == 2 && visNewDs.All(r => r.DataSourceName == "新版数据");

                // 2) 点击【上版数据】节点 -> 仅显示上版数据 2 行
                vm9.SelectedTreeNode = prevDsNode;
                var visPrevDs = vm9.GetVisibleRows();
                bool filterPrevDsOk = visPrevDs.Count == 2 && visPrevDs.All(r => r.DataSourceName == "上版数据");

                // 3) 点击【上版数据 -> 0污水-已核实需新增】-> 仅显示上版同名图层 1 行（严禁混入新版 1A3）
                vm9.SelectedTreeNode = prevSameLayerNode;
                var visPrevSameLayer = vm9.GetVisibleRows();
                bool isolatePrevLayerOk = visPrevSameLayer.Count == 1 && visPrevSameLayer[0].Id == "上版_B1" && visPrevSameLayer[0].DataSourceName == "上版数据";

                // 4) 点击【新版数据 -> 0污水-已核实需新增】-> 仅显示新版同名图层 1 行（严禁混入上版_B1）
                vm9.SelectedTreeNode = newSameLayerNode;
                var visNewSameLayer = vm9.GetVisibleRows();
                bool isolateNewLayerOk = visNewSameLayer.Count == 1 && visNewSameLayer[0].Id == "1A3" && visNewSameLayer[0].DataSourceName == "新版数据";

                // 5) 点击【图层】根节点 -> 显示全部 4 条活动行；关键字搜“上版数据” -> 过滤为 2 行
                vm9.SelectedTreeNode = layerRoot9;
                bool filterRootOk = vm9.GetVisibleRows().Count == 4;
                vm9.Keyword = "上版数据";
                bool filterKeywordDsOk = vm9.GetVisibleRows().Count == 2 && vm9.GetVisibleRows().All(r => r.DataSourceName == "上版数据");

                AssertTrue(
                    treeStructureOk && filterNewDsOk && filterPrevDsOk && isolatePrevLayerOk && isolateNewLayerOk && filterRootOk && filterKeywordDsOk,
                    "[数据源->图层两级树与筛选隔离] 点击数据源节点按数据文件筛选，点击子图层按(数据源+图层)精准隔离新版/上版同名图层");
            }

            // =========================================================================
            // 场景 10：验证智能嗅探“同目录优先于 Config.json 历史路径”与外部参照 O(1) 状态单事务查询
            // =========================================================================
            Logger.Info("--- 场景 10：验证智能嗅探同目录优先及 Xref O(1) 状态单事务查询 ---");
            {
                string tempRoot10 = Path.Combine(Path.GetTempPath(), "pipe_sniff_test_" + Guid.NewGuid().ToString("N"));
                string dirOld = Path.Combine(tempRoot10, "OldProject");
                string dirNew = Path.Combine(tempRoot10, "NewProject");
                string dirNoSibling = Path.Combine(tempRoot10, "NoSiblingProject");

                string savedPrevRemember = CadConfig.DataSources.LastPreviousDataDwgPath;
                string savedSurvRemember = CadConfig.DataSources.LastSurveyDataDwgPath;
                bool savedPreferSame = CadConfig.DataSources.PreferSameDrawingLayers;
                bool savedPreferMdi = CadConfig.DataSources.PreferOpenMdiDocuments;

                try
                {
                    Directory.CreateDirectory(dirOld);
                    Directory.CreateDirectory(dirNew);
                    Directory.CreateDirectory(dirNoSibling);

                    string oldPrev = Path.Combine(dirOld, "上版数据.dwg");
                    string oldSurv = Path.Combine(dirOld, "勘测管.dwg");
                    string newPlan = Path.Combine(dirNew, "新版数据.dwg");
                    string newPrev = Path.Combine(dirNew, "上版数据.dwg");
                    string newSurv = Path.Combine(dirNew, "勘测数据.dwg");
                    string soloPlan = Path.Combine(dirNoSibling, "新版数据.dwg");

                    File.Copy(prevDwgPath, oldPrev, true);
                    File.Copy(surveyDwgPath, oldSurv, true);
                    File.Copy(planDwgPath, newPlan, true);
                    File.Copy(prevDwgPath, newPrev, true);
                    File.Copy(surveyDwgPath, newSurv, true);
                    File.Copy(planDwgPath, soloPlan, true);

                    CadConfig.DataSources.LastPreviousDataDwgPath = oldPrev;
                    CadConfig.DataSources.LastSurveyDataDwgPath = oldSurv;
                    CadConfig.DataSources.PreferSameDrawingLayers = false;
                    CadConfig.DataSources.PreferOpenMdiDocuments = false;

                    var dsSvc10 = new process_pipeline.Core.DataSource.DataSourceService();
                    bool newDirPriorityOk = false;
                    bool fallbackRememberedOk = false;
                    bool xrefPairO1Ok = false;

                    using (var newDb = new Database(false, true))
                    {
                        newDb.ReadDwgFile(newPlan, FileOpenMode.OpenForReadAndAllShare, true, "");
                        var pDesc = dsSvc10.ResolvePreviousDataSource(newDb);
                        var sDesc = dsSvc10.ResolveSurveyDataSource(newDb);
                        newDirPriorityOk =
                            pDesc != null && string.Equals(Path.GetFullPath(pDesc.FilePath), Path.GetFullPath(newPrev), StringComparison.OrdinalIgnoreCase) &&
                            sDesc != null && string.Equals(Path.GetFullPath(sDesc.FilePath), Path.GetFullPath(newSurv), StringComparison.OrdinalIgnoreCase);

                        // 验证 GetReferenceXrefPairState 对未挂载与已挂载+开关显隐的 O(1) 状态检测
                        var xrefMgr10 = new process_pipeline.Core.Maintenance.WorkbenchXrefManager();
                        var emptyPair = xrefMgr10.GetReferenceXrefPairState(newDb);
                        xrefMgr10.AttachOrUpdateOverlayXref(newDb, newPrev, process_pipeline.Core.Maintenance.WorkbenchXrefManager.DefaultPreviousXrefName, forceVisible: true);
                        var attachedPair = xrefMgr10.GetReferenceXrefPairState(newDb);
                        xrefMgr10.SetSingleReferenceXrefVisibility(newDb, process_pipeline.Core.Maintenance.WorkbenchXrefManager.DefaultPreviousXrefName, visible: false);
                        var hiddenPair = xrefMgr10.GetReferenceXrefPairState(newDb);
                        xrefMgr10.SetSingleReferenceXrefVisibility(newDb, process_pipeline.Core.Maintenance.WorkbenchXrefManager.DefaultPreviousXrefName, visible: true);
                        var restoredPair = xrefMgr10.GetReferenceXrefPairState(newDb);

                        xrefPairO1Ok =
                            !emptyPair.Previous.IsAttached && !emptyPair.Survey.IsAttached &&
                            attachedPair.Previous.IsAttached && attachedPair.Previous.IsVisible && !attachedPair.Survey.IsAttached &&
                            hiddenPair.Previous.IsAttached && !hiddenPair.Previous.IsVisible &&
                            restoredPair.Previous.IsAttached && restoredPair.Previous.IsVisible;
                    }

                    using (var soloDb = new Database(false, true))
                    {
                        soloDb.ReadDwgFile(soloPlan, FileOpenMode.OpenForReadAndAllShare, true, "");
                        var pDesc = dsSvc10.ResolvePreviousDataSource(soloDb);
                        var sDesc = dsSvc10.ResolveSurveyDataSource(soloDb);
                        fallbackRememberedOk =
                            pDesc != null && string.Equals(Path.GetFullPath(pDesc.FilePath), Path.GetFullPath(oldPrev), StringComparison.OrdinalIgnoreCase) &&
                            sDesc != null && string.Equals(Path.GetFullPath(sDesc.FilePath), Path.GetFullPath(oldSurv), StringComparison.OrdinalIgnoreCase);
                    }

                    AssertTrue(
                        newDirPriorityOk && fallbackRememberedOk && xrefPairO1Ok,
                        "[同目录优先嗅探 + Xref O(1) 查询] 新目录优先命中同级上版/勘测文件不串台、无同级文件时精准回退历史记忆路径，且 Xref O(1) 状态查询准确");

                    // 场景 11：验证跨标签页 / 跨进程修改并保存上版数据后，外部参照与后台缓存按文件指纹自动重载/失效
                    Logger.Info("--- 场景 11：验证外部参照与后台缓存跨标签页/跨进程修改保存自动联动更新 ---");
                    using (var syncHostDb = new Database(false, true))
                    {
                        syncHostDb.ReadDwgFile(newPlan, FileOpenMode.OpenForReadAndAllShare, true, "");
                        var syncCtx = new process_pipeline.Core.DataSource.PipeDatasetContext
                        {
                            PreviousDataSource = new process_pipeline.Core.DataSource.DataSourceDescriptor
                            {
                                Kind = process_pipeline.Core.DataSource.DataSourceKind.ExternalDwgFile,
                                FilePath = newPrev,
                                DisplayName = "上版数据.dwg",
                                PipeLayers = new List<string>(CadConfig.PreviousData.PipeLayers),
                                AttachmentLayers = new List<string>(CadConfig.PreviousData.AttributeLayers)
                            }
                        };
                        syncCtx.UpdatePreviousDataset(new List<process_pipeline.Models.CadPolyline>());

                        var xrefMgr11 = new process_pipeline.Core.Maintenance.WorkbenchXrefManager();
                        xrefMgr11.AttachOrUpdateOverlayXref(
                            syncHostDb,
                            newPrev,
                            process_pipeline.Core.Maintenance.WorkbenchXrefManager.DefaultPreviousXrefName,
                            forceVisible: true);

                        // 1) 未修改外部文件前：缓存保持有效且 ReloadModifiedReferenceXrefsIfNeeded 零开销跳过
                        bool unchangedBeforeOk =
                            syncCtx.IsPreviousDataCacheCurrent() &&
                            xrefMgr11.ReloadModifiedReferenceXrefsIfNeeded(syncHostDb, syncCtx).Count == 0;

                        // 2) 模拟在另一标签页或外部 CAD 进程修改并保存上版数据 DWG（向模型空间追加一条曲线并写回磁盘）
                        string tempSavePath = newPrev + ".tmp_save.dwg";
                        using (var extPrevDb = new Database(false, true))
                        {
                            extPrevDb.ReadDwgFile(newPrev, FileOpenMode.OpenForReadAndAllShare, true, "");
                            extPrevDb.CloseInput(true);
                            using (Transaction trExt = extPrevDb.TransactionManager.StartTransaction())
                            {
                                var btExt = (BlockTable)trExt.GetObject(extPrevDb.BlockTableId, OpenMode.ForRead);
                                var msExt = (BlockTableRecord)trExt.GetObject(btExt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                                var extraLine = new Line(
                                    new Autodesk.AutoCAD.Geometry.Point3d(0, 0, 0),
                                    new Autodesk.AutoCAD.Geometry.Point3d(10, 0, 0));
                                extraLine.SetDatabaseDefaults(extPrevDb);
                                msExt.AppendEntity(extraLine);
                                trExt.AddNewlyCreatedDBObject(extraLine, true);
                                trExt.Commit();
                            }
                            extPrevDb.SaveAs(tempSavePath, DwgVersion.Current);
                        }
                        File.Copy(tempSavePath, newPrev, true);
                        File.Delete(tempSavePath);
                        // 显式前推 2 秒修改时间，防止测试在 10ms 内高速执行导致文件系统时间粒度一致
                        File.SetLastWriteTimeUtc(newPrev, DateTime.UtcNow.AddSeconds(2));

                        // 3) 校验后台缓存自动失效 + 外部参照自动重载 + 二次调用零重复重载
                        bool cacheAutoInvalidated = !syncCtx.IsPreviousDataCacheCurrent() && !syncCtx.IsPreviousDataCacheValid;
                        var reloadedList = xrefMgr11.ReloadModifiedReferenceXrefsIfNeeded(syncHostDb, syncCtx);
                        bool xrefAutoReloaded = reloadedList.Count == 1 &&
                                                string.Equals(reloadedList[0], process_pipeline.Core.Maintenance.WorkbenchXrefManager.DefaultPreviousXrefName, StringComparison.OrdinalIgnoreCase);
                        bool noDuplicateReload = xrefMgr11.ReloadModifiedReferenceXrefsIfNeeded(syncHostDb, syncCtx).Count == 0;

                        AssertTrue(
                            unchangedBeforeOk && cacheAutoInvalidated && xrefAutoReloaded && noDuplicateReload,
                            $"[跨进程/跨标签页自动联动] unchanged={unchangedBeforeOk}, cacheInv={cacheAutoInvalidated}, xrefReload={xrefAutoReloaded}(cnt={reloadedList.Count}), noDup={noDuplicateReload}, warn={string.Join(";", xrefMgr11.LastWarnings)}");

                        // 4) [BUG-11 步骤2回归] 校验空 Extents3d 缩放安全防护 & ExecuteWithUnloadedXref 异常退出时 WorkingDatabase 必须在 sideDb 释放前安全恢复
                        bool zoomEmptySafe = false;
                        string zoomErr = "";
                        try
                        {
                            var activeEd = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument?.Editor;
                            if (activeEd != null)
                            {
                                process_pipeline.Geometry.GeometryHelper.ZoomToExtents(activeEd, new Extents3d());
                                process_pipeline.Geometry.GeometryHelper.ZoomToExtents(activeEd, new Extents3d(
                                    new Autodesk.AutoCAD.Geometry.Point3d(5, 5, 0),
                                    new Autodesk.AutoCAD.Geometry.Point3d(5, 5, 0)));
                            }
                            zoomEmptySafe = true;
                        }
                        catch (System.Exception zex)
                        {
                            zoomErr = zex.GetType().Name + ":" + zex.Message;
                            zoomEmptySafe = false;
                        }

                        Database dbBeforeSide = HostApplicationServices.WorkingDatabase;
                        bool sideDbUsedInside = false;
                        bool exceptionCaught = false;
                        try
                        {
                            xrefMgr11.ExecuteWithUnloadedXref(syncHostDb, newPrev, sideDb =>
                            {
                                sideDbUsedInside = process_pipeline.Core.Maintenance.WorkbenchXrefManager.IsSameDatabase(
                                    HostApplicationServices.WorkingDatabase, sideDb);
                                throw new InvalidOperationException("模拟后台库写入异常以验证 WorkingDatabase 恢复顺序");
                            });
                        }
                        catch (InvalidOperationException)
                        {
                            exceptionCaught = true;
                        }

                        Database dbAfterSide = HostApplicationServices.WorkingDatabase;
                        bool workingDbValidAfter = dbAfterSide != null &&
                                                   !dbAfterSide.IsDisposed &&
                                                   process_pipeline.Core.Maintenance.WorkbenchXrefManager.IsSameDatabase(dbAfterSide, dbBeforeSide);

                        AssertTrue(
                            zoomEmptySafe && sideDbUsedInside && exceptionCaught && workingDbValidAfter,
                            $"[BUG-11 步骤2回归] zoomEmptySafe={zoomEmptySafe}({zoomErr}), sideDbUsed={sideDbUsedInside}, exCaught={exceptionCaught}, workingDbRestored={workingDbValidAfter}");

                        // 5) [BUG-12 回归] 退化单点/零长度管线（模拟 Handle=184）双击跳转定位与瞬态高亮验证
                        var hostDoc12 = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
                        if (hostDoc12 != null && hostDoc12.Database != null && hostDoc12.Editor != null)
                        {
                            ObjectId degPlId = ObjectId.Null;
                            string degHandle = string.Empty;
                            const double TargetX = 12345.6;
                            const double TargetY = 67890.2;
                            using (Transaction trDeg = hostDoc12.Database.TransactionManager.StartTransaction())
                            {
                                var btDeg = (BlockTable)trDeg.GetObject(hostDoc12.Database.BlockTableId, OpenMode.ForRead);
                                var msDeg = (BlockTableRecord)trDeg.GetObject(btDeg[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                                var degPl = new Polyline(2);
                                degPl.AddVertexAt(0, new Autodesk.AutoCAD.Geometry.Point2d(TargetX, TargetY), 0, 0, 0);
                                degPl.AddVertexAt(1, new Autodesk.AutoCAD.Geometry.Point2d(TargetX, TargetY), 0, 0, 0);
                                degPl.SetDatabaseDefaults(hostDoc12.Database);
                                degPlId = msDeg.AppendEntity(degPl);
                                trDeg.AddNewlyCreatedDBObject(degPl, true);
                                degHandle = degPl.Handle.ToString();
                                trDeg.Commit();
                            }

                            var selector12 = new process_pipeline.Commands.SelectByHandleService(hostDoc12.Database, hostDoc12.Editor);
                            selector12.SelectByHandles(new[] { degPlId }, bZoomToExtent: true);

                            bool viewCenteredOk = false;
                            bool viewSizeOk = false;
                            using (ViewTableRecord curView = hostDoc12.Editor.GetCurrentView())
                            {
                                viewCenteredOk = Math.Abs(curView.CenterPoint.X - TargetX) < 1e-2 &&
                                                 Math.Abs(curView.CenterPoint.Y - TargetY) < 1e-2;
                                viewSizeOk = curView.Width >= 20.0 && curView.Height >= 20.0;
                            }

                            var degIssue = new CheckIssueItem
                            {
                                IssueId = $"PLAN_DEGENERATE:{degHandle}:0",
                                RuleId = "PLAN_DATA_CHECK",
                                RuleName = "规划数据核查",
                                TargetObjectId = degPlId,
                                TargetHandle = degHandle,
                                Status = IssueReviewStatus.Pending,
                                Description = $"退化零长度管线 (Handle={degHandle})"
                            };
                            process_pipeline.Utils.GraphicManager.DrawIssueHighlights(hostDoc12.Database, new[] { degIssue });
                            bool hasTransientRing = process_pipeline.Utils.GraphicManager.ActiveTransientCount > 0;
                            bool hasBadge = process_pipeline.Utils.GraphicManager.ActiveTransientBadges
                                .Any(b => b.LabelText != null && b.LabelText.IndexOf(degHandle, StringComparison.OrdinalIgnoreCase) >= 0);
                            process_pipeline.Utils.GraphicManager.ClearAuxiliaryGraphics();

                            // 清理测试用退化图元
                            using (Transaction trClean = hostDoc12.Database.TransactionManager.StartTransaction())
                            {
                                if (trClean.GetObject(degPlId, OpenMode.ForWrite, false) is Entity entClean)
                                {
                                    entClean.Erase(true);
                                }
                                trClean.Commit();
                            }

                            AssertTrue(
                                viewCenteredOk && viewSizeOk && hasTransientRing && hasBadge,
                                $"[BUG-12 回归-退化零长度管线定位与高亮] centered={viewCenteredOk}, sizeOk={viewSizeOk}, ring={hasTransientRing}, badge={hasBadge}");
                        }
                    }
                }
                finally
                {
                    CadConfig.DataSources.LastPreviousDataDwgPath = savedPrevRemember;
                    CadConfig.DataSources.LastSurveyDataDwgPath = savedSurvRemember;
                    CadConfig.DataSources.PreferSameDrawingLayers = savedPreferSame;
                    CadConfig.DataSources.PreferOpenMdiDocuments = savedPreferMdi;
                    try { if (Directory.Exists(tempRoot10)) Directory.Delete(tempRoot10, true); } catch { }
                }
            }

            string finalSummary = $"[test_check_plan] 测试完成：通过 {passedChecks} 项，失败 {failedChecks} 项。";
            if (failedChecks == 0)
            {
                Logger.Info($"========== {finalSummary} ==========");
            }
            else
            {
                Logger.Error($"========== {finalSummary} ==========");
            }
        }
    }
}
