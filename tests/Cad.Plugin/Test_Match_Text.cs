using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using NLog;
using process_pipeline.Commands;
using process_pipeline.Core;
using process_pipeline.Core.DataSource;
using process_pipeline.Core.PreCheck;
using process_pipeline.Geometry;
using process_pipeline.Models;

namespace Cad.Plugin
{
    /// <summary>
    /// 阶段五 Commit 5.1 无 UI 命令行自动化测试：
    /// 验证规划管线文字标注解析器（PipeLabelParser）及规划管线与文字标注的空间+平行角度配对、PipeDatasetContext 富化组装。
    /// 
    /// 覆盖场景：
    /// 1. PipeLabelParser 正则解析器单元测试：
    ///    - 2-管线规格-现状 格式（"d400"、"d800-i1.0"）；
    ///    - 2-管线名称-2025 格式（"d600-i5.6-L1080"、"DN600-L2216"）；
    ///    - 3-标注-管线标注-规划扩建 格式（"d700-i2.0-L900"）；
    ///    - MText 控制符剥离、%%c 直径转义符、渠箱断面（1200x1000）及非管线文字过滤；
    /// 2. Data\新版数据.dwg 三大规划文字标注图层全量扫描与解析率验证；
    /// 3. 复用 PipeSpatialMatcher 完成规划管线与文字标注的空间距离 + 走向平行角配对，
    ///    验证结果组装写入 PipeDatasetContext（WIDTH / PD / LEN / RAW_LABEL）并输出未匹配管线明细。
    /// </summary>
    public class Test_Match_Text : CadCommandBase
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        [CommandMethod("test_match_text")]
        public override void Execute()
        {
            Logger.Info("========== 开始执行 [test_match_text] 规划管线文字标注解析与空间配对测试 ==========");

            int passedChecks = 0;
            int failedChecks = 0;

            void AssertTrue(bool condition, string description)
            {
                if (condition)
                {
                    passedChecks++;
                    Logger.Info($"  [PASS] {description}");
                }
                else
                {
                    failedChecks++;
                    Logger.Error($"  [FAIL] {description}");
                }
            }

            // =========================================================================
            // 场景 1：验证 PipeLabelParser 正则解析器对各类典型标注格式与 MText 控制符的解析
            // =========================================================================
            Logger.Info("--- 场景 1：验证 PipeLabelParser 正则解析器对典型规划文字标注的解析 ---");

            var p1 = PipeLabelParser.Parse("d400");
            AssertTrue(p1.IsSuccess && p1.Diameter == 400.0 && p1.Height == 0.0 && !p1.Slope.HasValue && !p1.Length.HasValue,
                "解析现状规格 'd400' -> WIDTH=400, HEITH=0, PD=null, LEN=null");

            var p2 = PipeLabelParser.Parse("d800-i1.0");
            AssertTrue(p2.IsSuccess && p2.Diameter == 800.0 && p2.Slope == 1.0 && !p2.Length.HasValue,
                "解析现状带坡度规格 'd800-i1.0' -> WIDTH=800, PD=1.0, LEN=null");

            var p3 = PipeLabelParser.Parse("d600-i5.6-L1080");
            AssertTrue(p3.IsSuccess && p3.Diameter == 600.0 && p3.Slope == 5.6 && p3.Length == 1080.0,
                "解析 2025 新建规格 'd600-i5.6-L1080' -> WIDTH=600, PD=5.6, LEN=1080");

            var p4 = PipeLabelParser.Parse("DN600-L2216");
            AssertTrue(p4.IsSuccess && p4.Prefix == "DN" && p4.Diameter == 600.0 && !p4.Slope.HasValue && p4.Length == 2216.0,
                "解析 2025 新建压力管规格 'DN600-L2216' -> Prefix=DN, WIDTH=600, PD=null, LEN=2216");

            var p5 = PipeLabelParser.Parse("d700-i2.0-L900");
            AssertTrue(p5.IsSuccess && p5.Diameter == 700.0 && p5.Slope == 2.0 && p5.Length == 900.0,
                "解析规划扩建规格 'd700-i2.0-L900' -> WIDTH=700, PD=2.0, LEN=900");

            var p6 = PipeLabelParser.Parse("\\A1;{\\fSimSun|b0|i0;%%c500－i1.5—L320}");
            AssertTrue(p6.IsSuccess && p6.Diameter == 500.0 && p6.Slope == 1.5 && p6.Length == 320.0,
                "解析含 MText 富文本控制码、%%c 直径符与全角连字符标注 -> WIDTH=500, PD=1.5, LEN=320");

            var p7 = PipeLabelParser.Parse("1200x1000-i1.2-L450");
            AssertTrue(p7.IsSuccess && p7.Diameter == 1200.0 && p7.Height == 1000.0 && p7.Slope == 1.2 && p7.Length == 450.0,
                "解析矩形渠箱标注 '1200x1000-i1.2-L450' -> WIDTH=1200, HEITH=1000, PD=1.2, LEN=450");

            var p8 = PipeLabelParser.Parse("2DN1000");
            var p8Attrs = p8.ToAttributeDictionary();
            AssertTrue(
                p8.IsSuccess && p8.Prefix == "DN" && p8.Diameter == 1000.0 && p8.PipeCount == 2 &&
                p8.HasIrregularFormat && p8Attrs.ContainsKey("IRREGULAR_LABEL"),
                $"解析并排双管压力管标注 '2DN1000' -> Prefix=DN, WIDTH=1000, PipeCount=2, 识别为不规范标注 ({p8.IrregularReason})");

            var p9 = PipeLabelParser.Parse("d600-700");
            var p9Attrs = p9.ToAttributeDictionary();
            AssertTrue(
                p9.IsSuccess && p9.Prefix == "d" && p9.Diameter == 600.0 && p9.SecondaryDiameter == 700.0 &&
                p9.HasIrregularFormat && p9Attrs.ContainsKey("IRREGULAR_LABEL"),
                $"解析变径范围标注 'd600-700' -> WIDTH=600, WIDTH_MAX=700, 识别为不规范标注 ({p9.IrregularReason})");

            var pInvalid = PipeLabelParser.Parse("污水规划总平面图-2025");
            AssertTrue(!pInvalid.IsSuccess && !pInvalid.Diameter.HasValue,
                "非管线规格普通文本 '污水规划总平面图-2025' 正确过滤（IsSuccess=false）");

            // =========================================================================
            // 场景 2：扫描 Data\新版数据.dwg 三大规划文字标注图层并验证实测标注解析率与不规范标注识别
            // =========================================================================
            string planDwgPath = @"D:\Codes\Tools\process_pipeline\Data\新版数据.dwg";
            AssertTrue(File.Exists(planDwgPath), $"规划数据测试文件存在: {planDwgPath}");
            if (!File.Exists(planDwgPath))
                return;

            Logger.Info("--- 场景 2：扫描 Data\\新版数据.dwg 规划文字标注图层实体与解析统计 ---");

            using (Database planDb = new Database(false, true))
            {
                planDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, false, null);
                planDb.CloseInput(true);

                var planCfg = CadConfig.PlanningData;
                var targetTextLayers = planCfg.GetAllTextLayers();

                var totalTextByLayer = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var parsedTextByLayer = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var sampleParsedByLayer = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                var irregularParsedTexts = new List<string>();
                var unparsedTexts = new List<string>();

                foreach (string tl in targetTextLayers)
                {
                    totalTextByLayer[tl] = 0;
                    parsedTextByLayer[tl] = 0;
                    sampleParsedByLayer[tl] = new List<string>();
                }

                using (Transaction tr = planDb.TransactionManager.StartOpenCloseTransaction())
                {
                    BlockTable bt = (BlockTable)tr.GetObject(planDb.BlockTableId, OpenMode.ForRead);
                    BlockTableRecord ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

                    foreach (ObjectId objId in ms)
                    {
                        if (objId.IsNull || objId.IsErased) continue;
                        Entity ent = tr.GetObject(objId, OpenMode.ForRead, false) as Entity;
                        if (ent == null || string.IsNullOrWhiteSpace(ent.Layer)) continue;

                        string layer = ent.Layer.Trim();
                        if (!targetTextLayers.Contains(layer)) continue;

                        if (ent is DBText || ent is MText)
                        {
                            totalTextByLayer[layer] = totalTextByLayer.TryGetValue(layer, out int c) ? c + 1 : 1;
                            SpatialAttachmentItem att = PipeLabelParser.CreateAttachmentFromTextEntity(ent, objId, out PipeLabelParseResult parsed);
                            if (att != null && parsed != null && parsed.IsSuccess)
                            {
                                parsedTextByLayer[layer] = parsedTextByLayer.TryGetValue(layer, out int pc) ? pc + 1 : 1;
                                if (sampleParsedByLayer[layer].Count < 5)
                                {
                                    sampleParsedByLayer[layer].Add(
                                        $"{att.Handle}: '{parsed.CleanedText}' -> WIDTH={parsed.Diameter}, PD={parsed.Slope?.ToString() ?? "-"}, LEN={parsed.Length?.ToString() ?? "-"}");
                                }
                                if (parsed.HasIrregularFormat)
                                {
                                    irregularParsedTexts.Add($"[{layer}] Handle={att.Handle}: '{parsed.CleanedText}' ({parsed.IrregularReason})");
                                }
                            }
                            else
                            {
                                string raw = (ent as DBText)?.TextString ?? (ent as MText)?.Text ?? string.Empty;
                                unparsedTexts.Add($"[{layer}] Handle={ent.Handle}: '{raw}'");
                            }
                        }
                    }

                    tr.Commit();
                }

                int totalTextEntities = totalTextByLayer.Values.Sum();
                int totalParsedEntities = parsedTextByLayer.Values.Sum();

                foreach (string tl in targetTextLayers)
                {
                    Logger.Info($"  [图层文字统计] {tl}: 总文字实体={totalTextByLayer[tl]}, 成功解析={parsedTextByLayer[tl]}");
                    foreach (string sample in sampleParsedByLayer[tl])
                    {
                        Logger.Info($"    样例 -> {sample}");
                    }
                }

                Logger.Info($"  [检出不规范文字标注] 共 {irregularParsedTexts.Count} 个: {string.Join(" ; ", irregularParsedTexts)}");

                if (unparsedTexts.Count > 0)
                {
                    Logger.Info($"  [未解析为管径规格的文字] 共 {unparsedTexts.Count} 个: {string.Join("; ", unparsedTexts.Take(10))}");
                }

                AssertTrue(totalTextByLayer.TryGetValue("2-管线规格-现状", out int cntEx) && cntEx > 0 && parsedTextByLayer["2-管线规格-现状"] == cntEx,
                    $"图层 [2-管线规格-现状] 全部 {cntEx} 个文字标注 100% 解析成功");
                AssertTrue(totalTextByLayer.TryGetValue("2-管线名称-2025", out int cntNew) && cntNew > 0 && parsedTextByLayer["2-管线名称-2025"] == cntNew,
                    $"图层 [2-管线名称-2025] 全部 {cntNew} 个文字标注 100% 解析成功");
                AssertTrue(totalTextByLayer.TryGetValue("3-标注-管线标注-规划扩建", out int cntExp) && cntExp > 0 && parsedTextByLayer["3-标注-管线标注-规划扩建"] == cntExp,
                    $"图层 [3-标注-管线标注-规划扩建] 全部 {cntExp} 个文字标注 100% 解析成功");
                AssertTrue(irregularParsedTexts.Count == 8,
                    $"准确检出 Data\\新版数据.dwg 中全部 8 个不规范文字标注（5 个 '2DN1000' + 2 个 'd600-700' + 1 个 'DN400-530'，实际={irregularParsedTexts.Count}）");

                // =========================================================================
                // 场景 3：验证 PipeSpatialMatcher 规划管线与文字标注空间+平行角度配对及 PipeDatasetContext 组装
                // =========================================================================
                Logger.Info("--- 场景 3：验证规划管线与文字标注空间+平行角度配对及 PipeDatasetContext 组装 ---");

                var session = DocumentSessionManager.GetOrCreateSession(planDb);
                session.DatasetContext.ClearSessionData();

                // 3.1 先执行规划数据分类自检（初始化 256 条有效规划管线的类别与几何）
                var planCheckSvc = new PlanDataCheckService(planDb, Ed);
                planCheckSvc.InspectPlanningData(planCfg, session.DatasetContext);

                // 3.2 再执行流向箭头核查（同步 256 条有效规划管线的流向属性 LX）
                var flowSvc = new FlowArrowService(planDb, Ed, false);
                flowSvc.CheckAll();

                // 3.3 执行规划管线文字标注空间+平行角度配对并组装至 PipeDatasetContext
                var matcher = new PipeSpatialMatcher();
                PipeSpatialMatchSummary textMatchSummary = matcher.MatchAndEnrichPlanTextLabels(
                    planDb,
                    session.DatasetContext,
                    planCfg);

                int matchedPipeCount = textMatchSummary.UniqueMatches.Count + textMatchSummary.ConflictMatches.Count;
                Logger.Info(
                    $"  [文字空间配对汇总] 有效规划管线总数={textMatchSummary.TotalPipeCount}, 有效文字标注总数={textMatchSummary.TotalAttachmentCount}, " +
                    $"唯一标准匹配(Unique/ToRecheck)={textMatchSummary.UniqueMatches.Count}, 待核查冲突/一管多标/不规范(Conflict/Pending)={textMatchSummary.ConflictMatches.Count}, " +
                    $"合计配对成功={matchedPipeCount}, 未配对管线(Unmatched)={textMatchSummary.UnmatchedPipes.Count}, 多余/孤立文字(Orphan)={textMatchSummary.OrphanAttachments.Count}");

                // 按管线图层统计配对率与未匹配管线明细
                var layerGroups = session.DatasetContext.PlanPipesById.Values
                    .GroupBy(p => p.LayerName)
                    .OrderBy(g => g.Key);

                foreach (var grp in layerGroups)
                {
                    int totalInLayer = grp.Count();
                    int withWidth = grp.Count(p => p.TextDiameter.HasValue && p.Polyline != null && p.Polyline.Attributes.ContainsKey("WIDTH"));
                    int withSlope = grp.Count(p => p.TextSlope.HasValue && p.Polyline != null && p.Polyline.Attributes.ContainsKey("PD"));
                    int withLen = grp.Count(p => p.TextLength.HasValue && p.Polyline != null && p.Polyline.Attributes.ContainsKey("LEN"));
                    Logger.Info($"  [按图层富化统计] {grp.Key}: 总管线={totalInLayer}, 已提取管径(WIDTH)={withWidth}, 已提取坡度(PD)={withSlope}, 已提取管长(LEN)={withLen}");
                }

                int contextEnrichedWithWidth = session.DatasetContext.PlanPipesById.Values.Count(p =>
                    p.TextDiameter.HasValue &&
                    p.Polyline != null &&
                    p.Polyline.Attributes.ContainsKey("WIDTH") &&
                    p.Polyline.Attributes.ContainsKey("GHZT") &&
                    p.Polyline.Attributes.ContainsKey("LX"));

                Logger.Info($"  [PipeDatasetContext 三阶段汇总] 同时具备 GHZT(类别) + LX(流向) + WIDTH(文字管径) 的规划管线数={contextEnrichedWithWidth}/{session.DatasetContext.PlanPipesById.Count}");

                AssertTrue(textMatchSummary.TotalPipeCount == 256,
                    $"参与文字配对的有效非退化规划管线总数为 256 条 (实际={textMatchSummary.TotalPipeCount})");
                AssertTrue(textMatchSummary.TotalAttachmentCount == 216 && totalParsedEntities == 216,
                    $"参与空间配对的有效文字标注总数为 216 个 (14+194+8，实际={textMatchSummary.TotalAttachmentCount})");
                AssertTrue(
                    matchedPipeCount == 171 &&
                    textMatchSummary.UniqueMatches.Count >= 153 &&
                    textMatchSummary.ConflictMatches.Count <= 18 &&
                    textMatchSummary.UnmatchedPipes.Count == 85 &&
                    textMatchSummary.OrphanAttachments.Count == 4,
                    $"按类别隔离与同径多标归拢后精准匹配 171 条规划管线（标准/同径归拢合规={textMatchSummary.UniqueMatches.Count}, 待核查真冲突/不规范={textMatchSummary.ConflictMatches.Count}），检出 85 条无专属标注管段与 4 个真孤立超距文字 (实际配对={matchedPipeCount})");
                AssertTrue(contextEnrichedWithWidth == matchedPipeCount,
                    $"全部配对成功的 {matchedPipeCount} 条规划管线均已将 WIDTH/PD/LEN 组装写入 PipeDatasetContext 并与 GHZT/LX 汇总 (实际={contextEnrichedWithWidth})");

                // =========================================================================
                // 场景 4（Stage 10 Commit 10.2 & 10.4）：验证规划图 1:1 正常配对及同管径多标注归拢直接通过、
                // 异径多标注按管线唯一聚合全量连线外框（如 265 聚合 118 与 A3 共 6 标）、以及上版同源自动挂接免检
                // =========================================================================
                Logger.Info("--- 场景 4：验证 CHKATTR 同管径多标归拢通过、异径多标全量连线聚合、上版同源免检及 CHKFLOW 同源免箭头 ---");

                // 4.0 先记录未绑定上版数据源时的纯单图 CHKFLOW 与 CHKATTR 问题基线
                session.DatasetContext.PreviousDataSource = new DataSourceDescriptor();
                var flowSvcSingle = new FlowArrowService(planDb, Ed, false) { SuppressBlockingDialog = true };
                var flowIssuesBeforePrev = flowSvcSingle.CheckAll();

                var matchGroupSvc = new MatchGroupService(planDb);
                Dictionary<ObjectId, CheckIssueItem> initialIssues = matchGroupSvc.CheckAll();

                AssertTrue(matchGroupSvc.IsPlanningTextMode,
                    "MatchGroupService 在 Data\\新版数据.dwg 上自动识别为【规划文字标注配对模式】(IsPlanningTextMode=true)");

                var toRecheckList = initialIssues.Values.Where(i => i.Status == IssueReviewStatus.ToRecheck).ToList();
                var pendingList = initialIssues.Values.Where(i => i.Status == IssueReviewStatus.Pending).ToList();

                int irregularPendingCount = pendingList.Count(i => i.Description != null && i.Description.Contains("不规范"));
                int multiDiamConflictCount = pendingList.Count(i => i.Description != null && i.Description.Contains("一管多标管径冲突"));
                int sharedSegmentCount = pendingList.Count(i => i.Description != null && i.Description.Contains("多段共标待核查"));
                int trueOrphanLabelCount = pendingList.Count(i => i.Description != null && i.Description.Contains("孤立/超距标注"));
                int expectedSingleModeIssues = textMatchSummary.ConflictMatches.Count +
                                               textMatchSummary.UnmatchedPipes.Count +
                                               textMatchSummary.OrphanAttachments.Count;

                Logger.Info(
                    $"  [CHKATTR 纯单图模式] 总问题项={initialIssues.Count} (期望={expectedSingleModeIssues}), " +
                    $"待复核(ToRecheck)={toRecheckList.Count} (1:1与同径多标已全部直接通过), 待核查(Pending)={pendingList.Count} " +
                    $"(异径一管多标={multiDiamConflictCount}, 不规范={irregularPendingCount}, 多段共标={sharedSegmentCount}, 真孤立文字={trueOrphanLabelCount})");

                AssertTrue(toRecheckList.Count == 0 && initialIssues.Count == expectedSingleModeIssues,
                    $"规划文字模式下全部 {textMatchSummary.UniqueMatches.Count} 条合规配对管线（含 13 条同径多标长干管）直接通过（ToRecheck={toRecheckList.Count}, 总问题={initialIssues.Count}）");

                AssertTrue(
                    irregularPendingCount > 0 &&
                    multiDiamConflictCount >= 9 &&
                    sharedSegmentCount > 0 &&
                    trueOrphanLabelCount == 4 &&
                    !pendingList.Any(i => i.Description != null && i.Description.Contains("一管多标多余标注")),
                    $"异径一管多标({multiDiamConflictCount} 项)、不规范标注({irregularPendingCount} 项)、多段共标({sharedSegmentCount} 项)及真孤立标注({trueOrphanLabelCount} 项)均精准归入【待核查】，彻底消除拆散的‘一管多标多余标注’碎片行");

                // 验证同管径多标注干管（如 4E0 含 4 个 DN800-L3200、541 含 3 个 DN500、13A 含 2 个 DN600-L2216、187 含 2 个 d400）全部直接通过零误报
                var sameDiamMultiPipeHandles = new[] { "4E0", "541", "13A", "187" };
                bool allSameDiamMultiPassed = sameDiamMultiPipeHandles.All(h =>
                    !initialIssues.Values.Any(i => string.Equals(i.TargetHandle, h, StringComparison.OrdinalIgnoreCase)));
                AssertTrue(allSameDiamMultiPassed,
                    "[同管径多标归拢通过] 4E0(4标DN800)、541(3标DN500)、13A(2标DN600)、187(2标d400) 等同管径多标注干管及沿线标注 100% 合规通过零误报");

                // 验证异径多标注干管 [265]：唯一聚拢全部 6 个关联标注（含 [118]'d800' 与 [A3]'d1000'），全量生成 6 条连线与 6 个外框关联 ID，且图面点选 [118] 或 [A3] 均联动命中 [265]！
                CheckIssueItem issue265 = pendingList.FirstOrDefault(i => string.Equals(i.TargetHandle, "265", StringComparison.OrdinalIgnoreCase));
                bool noFragment118OrA3 = !initialIssues.Values.Any(i =>
                    string.Equals(i.TargetHandle, "118", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(i.TargetHandle, "A3", StringComparison.OrdinalIgnoreCase));
                bool hasAll6LinksOn265 =
                    issue265 != null &&
                    issue265.PossibleMatches != null && issue265.PossibleMatches.Count == 6 &&
                    issue265.RelatedObjectIds != null && issue265.RelatedObjectIds.Count == 6 &&
                    issue265.Description.Contains("一管多标管径冲突") &&
                    issue265.Description.Contains("[118]") &&
                    issue265.Description.Contains("[A3]") &&
                    issue265.Description.Contains("d800") &&
                    issue265.Description.Contains("d1000");

                bool click118AndA3Hit265 = false;
                if (hasAll6LinksOn265 &&
                    planDb.TryGetObjectId(new Handle(Convert.ToInt64("118", 16)), out ObjectId idText118) &&
                    planDb.TryGetObjectId(new Handle(Convert.ToInt64("A3", 16)), out ObjectId idTextA3))
                {
                    var testVm = new process_pipeline.Forms.MainCheckWindowViewModel();
                    testVm.UpdateFromIssueItems(initialIssues.Values, isIncremental: false);
                    var hitBy118 = testVm.ResolveRowsFromCadSelection(new[] { idText118 }, out _);
                    var hitByA3 = testVm.ResolveRowsFromCadSelection(new[] { idTextA3 }, out _);
                    click118AndA3Hit265 =
                        hitBy118.Count == 1 && hitBy118[0].Id == "265" &&
                        hitByA3.Count == 1 && hitByA3[0].Id == "265";
                }

                AssertTrue(
                    noFragment118OrA3 && hasAll6LinksOn265 && click118AndA3Hit265,
                    $"[异径多标唯一聚拢与全量高亮] 干管 [265] 完整聚合 [118]'d800' 与 [A3]'d1000' 等全部 6 个标注及 6 条连线，消除单字碎片行且图面点选 118/A3 精准联动 [265]");

                AssertTrue(
                    pendingList.Where(i => i.Description.Contains("孤立/超距标注")).All(i => i.PossibleMatches != null && i.PossibleMatches.Count == 1),
                    "全部 4 个真孤立/超距文字标注均已生成指向最近参考管线的瞬态辅助连线 (PossibleMatches.Count == 1)");

                // 4.1 关联 Data\上版数据.dwg 执行 1:1 几何同源属性挂接补全，验证 CHKATTR 与 CHKFLOW 大幅消除存量管线假阳性误报
                string prevDwgPath = @"D:\Codes\Tools\process_pipeline\Data\上版数据.dwg";
                if (File.Exists(prevDwgPath))
                {
                    using (Database prevDb = new Database(false, true))
                    {
                        prevDb.ReadDwgFile(prevDwgPath, FileOpenMode.OpenForReadAndAllShare, false, null);
                        prevDb.CloseInput(true);

                        session.DatasetContext.PreviousDataSource = new DataSourceDescriptor
                        {
                            Kind = DataSourceKind.OpenMdiDocument,
                            InMemoryDatabase = prevDb,
                            FilePath = prevDwgPath,
                            DisplayName = "上版数据.dwg"
                        };

                        int homoBoundCount = HomologousPipeBinder.EnsureHomologousPreviousEnriched(
                            planDb,
                            session.DatasetContext,
                            explicitPreviousDb: prevDb,
                            forceRebind: true);
                        int exemptCount = session.DatasetContext.PlanPipesById.Values.Count(p => p != null && p.CanExemptMissingPlanAnnotation);

                        Dictionary<ObjectId, CheckIssueItem> issuesWithPrev = matchGroupSvc.CheckAll();
                        var flowIssuesWithPrev = flowSvcSingle.CheckAll();

                        int reducedAttrIssues = initialIssues.Count - issuesWithPrev.Count;
                        int reducedFlowIssues = (flowIssuesBeforePrev?.Count ?? 0) - (flowIssuesWithPrev?.Count ?? 0);

                        Logger.Info(
                            $"  [1:1 几何同源补全降噪] 同源匹配管线={homoBoundCount} 条 (可免标补全={exemptCount} 条); " +
                            $"CHKATTR 问题数: {initialIssues.Count} -> {issuesWithPrev.Count} (消除 {reducedAttrIssues} 条存量缺标误报); " +
                            $"CHKFLOW 问题数: {flowIssuesBeforePrev?.Count ?? 0} -> {flowIssuesWithPrev?.Count ?? 0} (消除 {reducedFlowIssues} 条存量缺箭头误报)");

                        AssertTrue(
                            homoBoundCount > 0 &&
                            exemptCount > 0 &&
                            reducedAttrIssues > 0 &&
                            reducedFlowIssues > 0 &&
                            issuesWithPrev.Values.All(i => i.Status == IssueReviewStatus.Pending),
                            $"[实测样图同源挂接降噪] 成功挂接 {homoBoundCount} 条上版同源管线属性，消除 CHKATTR {reducedAttrIssues} 条与 CHKFLOW {reducedFlowIssues} 条存量假阳性");

                        // 4.1b 构造覆盖全类别存量延续的确定性沙盒验证：
                        // 将上版数据中 10 条现状管 + 10 条规划新建管 + 5 条规划改建管原样拷入新版图纸（不标文字、不画箭头），
                        // 另加 1 条“原现状改画为规划扩建但漏标字”与 1 条“纯新增无上版对应且漏标字”管线，验证边界 100% 精准！
                        using (Database sandboxPlanDb = new Database(true, true))
                        {
                            var sbPrevPolys = session.DatasetContext.PreviousPolylines;
                            bool IsCleanSinglePrevSample(CadPolyline p)
                            {
                                if (p?.Geometry == null || p.Length <= 5.0 || p.SourceHandles == null || p.SourceHandles.Count == 0)
                                    return false;
                                string h = p.SourceHandles[0];
                                if (session.DatasetContext.PreviousAttributeLinksByHandle == null ||
                                    !session.DatasetContext.PreviousAttributeLinksByHandle.TryGetValue(h, out var lr) ||
                                    lr == null || !lr.IsValidUniqueLink ||
                                    !lr.Attributes.TryGetValue("WIDTH", out string wStr) ||
                                    !double.TryParse(wStr, out double wVal) || wVal <= 0)
                                {
                                    return false;
                                }
                                var env = new NetTopologySuite.Geometries.Envelope(p.Geometry.EnvelopeInternal);
                                env.ExpandBy(0.3);
                                var nearSegs = session.DatasetContext.PreviousSegmentIndex.Query(env);
                                bool hasParallelOther = nearSegs.Any(s =>
                                    s?.SourceHandles != null && s.SourceHandles.Count > 0 &&
                                    !string.Equals(s.SourceHandles[0], h, StringComparison.OrdinalIgnoreCase) &&
                                    p.Segments.Any(ps =>
                                        CadMath.IsCollinear(ps, s, 0.25) &&
                                        CadMath.HasOverlapWithUnitInterval(CadMath.ProjectSegmentToBase(ps, s), 0.25) &&
                                        Math.Abs(CadMath.ClipToUnitInterval(CadMath.ProjectSegmentToBase(ps, s)).End -
                                                 CadMath.ClipToUnitInterval(CadMath.ProjectSegmentToBase(ps, s)).Start) * ps.Length > 0.5));
                                return !hasParallelOther;
                            }

                            var exSamples = sbPrevPolys.Where(p => p.LayerName == "0污水-待补测现状管" && IsCleanSinglePrevSample(p)).Take(11).ToList();
                            var newSamples = sbPrevPolys.Where(p => p.LayerName == "0污水-规划新建" && IsCleanSinglePrevSample(p)).Take(10).ToList();
                            var expSamples = sbPrevPolys.Where(p => p.LayerName == "0污水-规划改建" && IsCleanSinglePrevSample(p)).Take(5).ToList();

                            ObjectId upgradedMissingLabelId = ObjectId.Null;
                            ObjectId brandNewMissingLabelId = ObjectId.Null;

                            using (Transaction trSb = sandboxPlanDb.TransactionManager.StartTransaction())
                            {
                                LayerTable ltSb = (LayerTable)trSb.GetObject(sandboxPlanDb.LayerTableId, OpenMode.ForWrite);
                                ObjectId EnsureSbLayer(string name, short aci)
                                {
                                    if (ltSb.Has(name)) return ltSb[name];
                                    var ltr = new LayerTableRecord
                                    {
                                        Name = name,
                                        Color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(Autodesk.AutoCAD.Colors.ColorMethod.ByAci, aci)
                                    };
                                    ObjectId lid = ltSb.Add(ltr);
                                    trSb.AddNewlyCreatedDBObject(ltr, true);
                                    return lid;
                                }

                                ObjectId lidEx = EnsureSbLayer("3-污水管-现状", 5);
                                ObjectId lidNew = EnsureSbLayer("3-污水管-2025新建", 1);
                                ObjectId lidExp = EnsureSbLayer("3-污水管-规划扩建", 6);
                                ObjectId lidTxt = EnsureSbLayer("2-管线名称-2025", 7);
                                ObjectId lidArr = EnsureSbLayer("3-标注-流向", 7);

                                BlockTable btSb = (BlockTable)trSb.GetObject(sandboxPlanDb.BlockTableId, OpenMode.ForRead);
                                BlockTableRecord msSb = (BlockTableRecord)trSb.GetObject(btSb[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                                ObjectId AddPolyFromCoords(NetTopologySuite.Geometries.Coordinate[] coords, ObjectId layerId)
                                {
                                    var pl = new Polyline(coords.Length);
                                    pl.SetDatabaseDefaults(sandboxPlanDb);
                                    for (int idx = 0; idx < coords.Length; idx++)
                                    {
                                        pl.AddVertexAt(idx, new Point2d(coords[idx].X, coords[idx].Y), 0, 0, 0);
                                    }
                                    pl.LayerId = layerId;
                                    ObjectId oid = msSb.AppendEntity(pl);
                                    trSb.AddNewlyCreatedDBObject(pl, true);
                                    return oid;
                                }

                                // 10 条现状 -> 现状（免检）
                                for (int i = 0; i < 10 && i < exSamples.Count; i++)
                                    AddPolyFromCoords(exSamples[i].Geometry.Coordinates, lidEx);
                                // 10 条规划新建 -> 规划新建（免检）
                                foreach (var np in newSamples)
                                    AddPolyFromCoords(np.Geometry.Coordinates, lidNew);
                                // 5 条规划改建 -> 规划扩建（免检）
                                foreach (var ep in expSamples)
                                    AddPolyFromCoords(ep.Geometry.Coordinates, lidExp);
                                // 1 条原现状 -> 今年改画为规划扩建但漏标新管径（防呆拦截！）
                                if (exSamples.Count >= 11)
                                    upgradedMissingLabelId = AddPolyFromCoords(exSamples[10].Geometry.Coordinates, lidExp);
                                // 1 条上版不存在的纯新增管线且漏标字（必须检出！）
                                brandNewMissingLabelId = AddPolyFromCoords(new[]
                                {
                                    new NetTopologySuite.Geometries.Coordinate(1000.0, 1000.0),
                                    new NetTopologySuite.Geometries.Coordinate(1080.0, 1000.0)
                                }, lidNew);

                                // 放一个远离测试管线的合规箭头实体以满足 CHKFLOW 图层非空预检
                                var dummyArrowLine = new Line(new Point3d(2000, 2000, 0), new Point3d(2005, 2000, 0));
                                dummyArrowLine.SetDatabaseDefaults(sandboxPlanDb);
                                dummyArrowLine.LayerId = lidArr;
                                msSb.AppendEntity(dummyArrowLine);
                                trSb.AddNewlyCreatedDBObject(dummyArrowLine, true);

                                var dummyText = new DBText();
                                dummyText.SetDatabaseDefaults(sandboxPlanDb);
                                dummyText.Position = new Point3d(1040, 1001, 0);
                                dummyText.Height = 2.5;
                                dummyText.TextString = "图名说明"; // 非规格文字，确保规划文字图层有实体但不配对 brandNewMissingLabelId
                                dummyText.LayerId = lidTxt;
                                msSb.AppendEntity(dummyText);
                                trSb.AddNewlyCreatedDBObject(dummyText, true);

                                trSb.Commit();
                            }

                            var sbSession = DocumentSessionManager.GetOrCreateSession(sandboxPlanDb);
                            sbSession.DatasetContext.PreviousDataSource = new DataSourceDescriptor
                            {
                                Kind = DataSourceKind.OpenMdiDocument,
                                InMemoryDatabase = prevDb,
                                FilePath = prevDwgPath,
                                DisplayName = "上版数据.dwg"
                            };

                            int sbBound = HomologousPipeBinder.EnsureHomologousPreviousEnriched(
                                sandboxPlanDb,
                                sbSession.DatasetContext,
                                explicitPreviousDb: prevDb,
                                forceRebind: true);
                            var sbAttrSvc = new MatchGroupService(sandboxPlanDb) { UsePlanningTextMode = true, SuppressBlockingDialog = true };
                            var sbAttrIssues = sbAttrSvc.CheckAll();

                            Logger.Info(
                                $"  [全类别存量延续沙盒] 总管线=27 条 (25条存量同源 + 1条原现状改扩建漏标 + 1条纯新增漏标) -> " +
                                $"同源匹配={sbBound} 条, CHKATTR 最终检出问题={sbAttrIssues.Count} 条");

                            AssertTrue(
                                sbBound == 26 &&
                                sbAttrIssues.Count == 2 &&
                                sbAttrIssues.ContainsKey(upgradedMissingLabelId) &&
                                sbAttrIssues.ContainsKey(brandNewMissingLabelId),
                                $"[全类别同源免检与防呆闭环] 25 条存量现状/新建/扩建管无标字 100% 免检通过，仅精准检出 1 条原现状改扩建漏标与 1 条纯新增漏标 (Issues={sbAttrIssues.Count})");
                        }

                        // 4.2 验证判据 4 防呆保护：若上版原为现状管，而新版改画为规划改扩建管（PlanExpand）且无文字标注，则禁止静默沿用旧管径
                        EnrichedPlanPipeInfo sampleExistingHomo = session.DatasetContext.PlanPipesById.Values.FirstOrDefault(p =>
                            p != null &&
                            p.CanExemptMissingPlanAnnotation &&
                            string.Equals(p.ResolvedCategoryId, "Existing", StringComparison.OrdinalIgnoreCase) &&
                            !p.TextDiameter.HasValue &&
                            p.Inherited19Attributes != null &&
                            (!p.Inherited19Attributes.TryGetValue("GHZT", out string g) || g.IndexOf("规划", StringComparison.OrdinalIgnoreCase) < 0));

                        if (sampleExistingHomo != null)
                        {
                            string origCatId = sampleExistingHomo.ResolvedCategoryId;
                            sampleExistingHomo.ResolvedCategoryId = "PlanExpand";
                            HomologousPipeBinder.EnsureHomologousPreviousEnriched(
                                planDb,
                                session.DatasetContext,
                                explicitPreviousDb: prevDb,
                                forceRebind: true);

                            AssertTrue(
                                sampleExistingHomo.HasHomologousPreviousMatch &&
                                !sampleExistingHomo.CanExemptMissingPlanAnnotation &&
                                !sampleExistingHomo.EffectiveDiameter.HasValue,
                                $"[原现状改扩建防呆] 上版现状管 [{sampleExistingHomo.HomologousPreviousHandle}] 在新版改为改扩建且漏标字时 CanExemptMissingPlanAnnotation=false，不静默掩盖缺标");

                            sampleExistingHomo.ResolvedCategoryId = origCatId;
                        }
                    }

                    session.DatasetContext.PreviousDataSource = new DataSourceDescriptor();
                    HomologousPipeBinder.EnsureHomologousPreviousEnriched(planDb, session.DatasetContext, forceRebind: true);
                }

                // 4.3 验证 BindPipeGroupOperation 在规划文字模式下仍可基于 LastSummary.UniqueMatches 正常执行 Group+XData 绑定与 Undo/Redo
                int expectedBindCount = textMatchSummary.UniqueMatches.Count;
                var workingIssues = new Dictionary<ObjectId, CheckIssueItem>();
                foreach (var u in textMatchSummary.UniqueMatches)
                {
                    if (u?.Pipe != null && !u.Pipe.PipeId.IsNull)
                    {
                        workingIssues[u.Pipe.PipeId] = new CheckIssueItem
                        {
                            IssueId = $"MatchGroup:{u.Pipe.Handle}:0",
                            RuleId = MatchGroupService.DefaultRuleId,
                            TargetObjectId = u.Pipe.PipeId,
                            TargetHandle = u.Pipe.Handle,
                            Status = IssueReviewStatus.ToRecheck
                        };
                    }
                }

                BindPipeGroupOperation bindOp = matchGroupSvc.CreateBatchBindOperationForUniqueMatches(
                    workingIssues,
                    (restoredList, isUndo) =>
                    {
                        foreach (var pair in restoredList)
                        {
                            if (pair.Snapshot != null)
                                workingIssues[pair.PipeId] = pair.Snapshot;
                        }
                    });

                var undoRedoMgr = new HybridUndoRedoManager();
                undoRedoMgr.ExecuteOperation(bindOp);

                int resolvedAfterBind = workingIssues.Values.Count(i => i.Status == IssueReviewStatus.Resolved);
                AssertTrue(bindOp != null && bindOp.LastBoundCount == expectedBindCount && resolvedAfterBind == expectedBindCount,
                    $"BindPipeGroupOperation.Execute 成功将 {expectedBindCount} 组规划管线与 DBText 文字标注绑定为 CAD Group 及 XData (实际={bindOp?.LastBoundCount})");

                // 4.4 验证 Undo 回滚与 Redo 重做
                undoRedoMgr.Undo();
                int toRecheckAfterUndo = workingIssues.Values.Count(i => i.Status == IssueReviewStatus.ToRecheck);
                var afterUndoSummary = matcher.MatchAndEnrichPlanTextLabels(planDb, null, planCfg);
                AssertTrue(
                    afterUndoSummary.ValidGroupPairCount == 0 &&
                    afterUndoSummary.XDataMatchedCount == 0 &&
                    toRecheckAfterUndo == expectedBindCount,
                    $"BindPipeGroupOperation.Undo 完整擦除 {expectedBindCount} 个规划管线-文字 Group、清空 XData 并还原快照状态");

                undoRedoMgr.Redo();
                int resolvedAfterRedo = workingIssues.Values.Count(i => i.Status == IssueReviewStatus.Resolved);
                var afterRedoSummary = matcher.MatchAndEnrichPlanTextLabels(planDb, null, planCfg);
                AssertTrue(
                    afterRedoSummary.ValidGroupPairCount == expectedBindCount &&
                    resolvedAfterRedo == expectedBindCount,
                    $"BindPipeGroupOperation.Redo 成功重建 {expectedBindCount} 个规划管线-文字 Group 与 XData 并恢复 Resolved 状态");

                // 恢复初始未绑定状态
                undoRedoMgr.Undo();

                // =========================================================================
                // 5. 规划文字 N:1 共享关联（右键一键关联 / 多候选右展开子菜单 / 不抢占相邻管线 / Undo & Redo）
                // =========================================================================
                Logger.Info("--- 阶段五：验证规划文字 N:1 共享关联（105/162/102 共标一键关联 + 265 多候选子菜单 + Undo/Redo） ---");
                var shareSession = DocumentSessionManager.GetOrCreateSession(planDb);
                shareSession.ClearAll();

                var shareMgSvc = new MatchGroupService(planDb, null);
                var shareIssuesMap = shareMgSvc.CheckAll();
                var shareVm = new process_pipeline.Forms.MainCheckWindowViewModel();
                shareVm.UpdateFromIssueItems(shareIssuesMap.Values, isIncremental: false);

                var row105 = shareVm.Rows.FirstOrDefault(r => string.Equals(r.Id, "105", StringComparison.OrdinalIgnoreCase));
                bool row105MenuOk = false;
                bool shareLinkAndRecheckOk = false;
                bool shareUndoRedoOk = false;

                if (row105 != null)
                {
                    shareVm.SetSelectedRows(new[] { row105 }, syncCadSelection: false);
                    var cands105 = shareVm.GetSingleRowTextAnnotationCandidates();
                    row105MenuOk =
                        !shareVm.CanBindSelectedGroup() &&
                        shareVm.BindGroupMenuVisibility == System.Windows.Visibility.Collapsed &&
                        cands105.Count == 1 &&
                        string.Equals(cands105[0].Handle, "162", StringComparison.OrdinalIgnoreCase) &&
                        shareVm.SingleDirectTextLinkVisibility == System.Windows.Visibility.Visible &&
                        shareVm.SingleDirectTextLinkHeader.Contains("[162]") &&
                        shareVm.SingleDirectTextLinkHeader.Contains("d800-i2.3-L350") &&
                        shareVm.SubmenuTextLinkVisibility == System.Windows.Visibility.Collapsed &&
                        shareVm.PickTextLinkMenuVisibility == System.Windows.Visibility.Visible;

                    if (cands105.Count == 1)
                    {
                        ObjectId oid162 = cands105[0].AttachmentId;
                        shareVm.LinkSelectedPipesToTextAnnotation(oid162, planDb);

                        string xdata105After = string.Empty;
                        string xdata162After = string.Empty;
                        int groupCountAfter = 0;
                        using (Transaction trChk = planDb.TransactionManager.StartOpenCloseTransaction())
                        {
                            var ent105 = trChk.GetObject(row105.TargetObjectId, OpenMode.ForRead);
                            var ent162 = trChk.GetObject(oid162, OpenMode.ForRead);
                            xdata105After = PipeSpatialMatcher.ReadLinkedHandleFromXData(ent105);
                            xdata162After = PipeSpatialMatcher.ReadLinkedHandleFromXData(ent162);
                            var gd = (DBDictionary)trChk.GetObject(planDb.GroupDictionaryId, OpenMode.ForRead);
                            groupCountAfter = gd.Count;
                        }

                        // 重新全量运行 CHKATTR：验证 105 已合规通过、102 依然合规未被抢走、162 未报孤立，且两者均取得 DN800！
                        var recheckIssues = shareMgSvc.CheckAll();
                        bool noneOf105_102_162InIssues =
                            !recheckIssues.Values.Any(i => string.Equals(i.TargetHandle, "105", StringComparison.OrdinalIgnoreCase)) &&
                            !recheckIssues.Values.Any(i => string.Equals(i.TargetHandle, "102", StringComparison.OrdinalIgnoreCase)) &&
                            !recheckIssues.Values.Any(i => string.Equals(i.TargetHandle, "162", StringComparison.OrdinalIgnoreCase));

                        bool bothGotDN800 =
                            shareSession.DatasetContext.PlanPipesByHandle.TryGetValue("105", out var p105Info) &&
                            p105Info?.TextDiameter.HasValue == true && Math.Abs(p105Info.TextDiameter.Value - 800.0) < 0.1 &&
                            shareSession.DatasetContext.PlanPipesByHandle.TryGetValue("102", out var p102Info) &&
                            p102Info?.TextDiameter.HasValue == true && Math.Abs(p102Info.TextDiameter.Value - 800.0) < 0.1;

                        shareLinkAndRecheckOk =
                            row105.SourceIssue.Status == IssueReviewStatus.Resolved &&
                            string.Equals(xdata105After, "162", StringComparison.OrdinalIgnoreCase) &&
                            string.IsNullOrEmpty(xdata162After) &&
                            groupCountAfter == 0 &&
                            noneOf105_102_162InIssues &&
                            bothGotDN800;

                        // Undo & Redo 验证
                        shareSession.UndoRedoManager.Undo();
                        string xdata105Undo;
                        using (Transaction trU = planDb.TransactionManager.StartOpenCloseTransaction())
                        {
                            xdata105Undo = PipeSpatialMatcher.ReadLinkedHandleFromXData(trU.GetObject(row105.TargetObjectId, OpenMode.ForRead));
                        }
                        bool undoneOk =
                            string.IsNullOrEmpty(xdata105Undo) &&
                            row105.SourceIssue.Status == IssueReviewStatus.Pending;

                        shareSession.UndoRedoManager.Redo();
                        string xdata105Redo;
                        using (Transaction trR = planDb.TransactionManager.StartOpenCloseTransaction())
                        {
                            xdata105Redo = PipeSpatialMatcher.ReadLinkedHandleFromXData(trR.GetObject(row105.TargetObjectId, OpenMode.ForRead));
                        }
                        bool redoneOk =
                            string.Equals(xdata105Redo, "162", StringComparison.OrdinalIgnoreCase) &&
                            row105.SourceIssue.Status == IssueReviewStatus.Resolved;

                        shareUndoRedoOk = undoneOk && redoneOk;

                        // 恢复干净状态
                        shareSession.UndoRedoManager.Undo();
                    }
                }

                AssertTrue(
                    row105MenuOk && shareLinkAndRecheckOk && shareUndoRedoOk,
                    "[规划文字N:1共享关联] 105右键显示一键关联[162]且隐藏1:1编组菜单、关联后105与102双双合规获DN800零Group污染、Undo/Redo完整可逆");

                // 验证多候选右展开子菜单（以 265 一管多标 6 标注冲突为例）
                var row265 = shareVm.Rows.FirstOrDefault(r => string.Equals(r.Id, "265", StringComparison.OrdinalIgnoreCase));
                bool submenu265Ok = false;
                if (row265 != null)
                {
                    shareVm.SetSelectedRows(new[] { row265 }, syncCadSelection: false);
                    bool submenuShown =
                        shareVm.SubmenuTextLinkVisibility == System.Windows.Visibility.Visible &&
                        shareVm.SingleDirectTextLinkVisibility == System.Windows.Visibility.Collapsed &&
                        shareVm.TextAnnotationLinkOptions.Count == 6;

                    if (submenuShown)
                    {
                        var firstOpt = shareVm.TextAnnotationLinkOptions[0];
                        shareVm.LinkSelectedPipesToTextAnnotation(firstOpt.AttachmentId, planDb);
                        bool linked265 = row265.SourceIssue.Status == IssueReviewStatus.Resolved;
                        shareSession.UndoRedoManager.Undo();
                        bool undone265 = row265.SourceIssue.Status == IssueReviewStatus.Pending;
                        submenu265Ok = linked265 && undone265;
                    }
                }

                AssertTrue(
                    submenu265Ok,
                    "[规划文字多候选右展开子菜单] 265(6候选标注)自动切换为右展开子菜单(6项)，选定后立即归档并支持Undo还原");

                // 6. WPF XAML 实例化冒烟验证 + 表头右键列显示控制（BindingProxy / 默认 5 列 / 连续勾选 / 至少保留 1 列防呆 / Config.json 持久化）
                System.Exception xamlLoadEx = null;
                bool xamlWindowInitialized = false;
                bool columnChooserVerified = false;
                var staThread = new System.Threading.Thread(() =>
                {
                    var prevHiddenBackup = process_pipeline.Core.Config.ConfigManager.Current?.Ui?.HiddenGridColumns != null
                        ? new List<string>(process_pipeline.Core.Config.ConfigManager.Current.Ui.HiddenGridColumns)
                        : null;
                    try
                    {
                        // 恢复默认隐藏列配置，验证真实 WPF DataGrid 通过 BindingProxy 自动应用默认 5 列显隐
                        process_pipeline.Core.Config.ConfigManager.SaveHiddenGridColumns(
                            process_pipeline.Core.Config.UiSettings.DefaultHiddenGridColumns,
                            persistToDisk: false);

                        var win = new process_pipeline.Forms.ucMainCheckWindow();
                        var vm = win.DataContext as process_pipeline.Forms.MainCheckWindowViewModel;
                        var dg = win.FindName("dgIssues") as System.Windows.Controls.DataGrid;
                        var headerMenu = win.TryFindResource("DataGridHeaderColumnChooserMenu") as System.Windows.Controls.ContextMenu;

                        xamlWindowInitialized = win != null && vm != null && dg != null && headerMenu != null;

                        if (xamlWindowInitialized && dg.Columns.Count == 7)
                        {
                            // 默认显示：编号(0)、状态(2)、数据源(3)、图层(4)、问题描述(6)；隐藏：核查类型(1)、位置坐标(5)
                            bool defaultVisOk =
                                dg.Columns[0].Visibility == System.Windows.Visibility.Visible &&
                                dg.Columns[1].Visibility == System.Windows.Visibility.Collapsed &&
                                dg.Columns[2].Visibility == System.Windows.Visibility.Visible &&
                                dg.Columns[3].Visibility == System.Windows.Visibility.Visible &&
                                dg.Columns[4].Visibility == System.Windows.Visibility.Visible &&
                                dg.Columns[5].Visibility == System.Windows.Visibility.Collapsed &&
                                dg.Columns[6].Visibility == System.Windows.Visibility.Visible &&
                                string.Equals(dg.Columns[6].Header?.ToString(), "问题描述", StringComparison.Ordinal);

                            // 验证表头右键菜单 7 个列开关均开启 StaysOpenOnClick="True"
                            var toggleMenuItems = headerMenu.Items.OfType<System.Windows.Controls.MenuItem>()
                                .Where(m => m.CommandParameter is string)
                                .ToList();
                            bool staysOpenOk = toggleMenuItems.Count == 7 && toggleMenuItems.All(m => m.StaysOpenOnClick);

                            // 勾选显示“核查类型”和“位置坐标” -> 实际 DataGrid 列立即 Visible
                            vm.ToggleGridColumnCommand.Execute("RuleName");
                            vm.ToggleGridColumnCommand.Execute("Location");
                            bool toggleShowOk =
                                dg.Columns[1].Visibility == System.Windows.Visibility.Visible &&
                                dg.Columns[5].Visibility == System.Windows.Visibility.Visible &&
                                vm.VisibleGridColumnCount == 7;

                            // 连续隐藏 6 列仅留最后 1 列（问题描述）-> 最后 1 列自动锁定不可取消
                            vm.ToggleGridColumnCommand.Execute("Id");
                            vm.ToggleGridColumnCommand.Execute("RuleName");
                            vm.ToggleGridColumnCommand.Execute("Status");
                            vm.ToggleGridColumnCommand.Execute("DataSource");
                            vm.ToggleGridColumnCommand.Execute("Layer");
                            vm.ToggleGridColumnCommand.Execute("Location");
                            bool lastColLockedOk =
                                vm.VisibleGridColumnCount == 1 &&
                                !vm.CanToggleRemarkColumn &&
                                !vm.ToggleGridColumnCommand.CanExecute("Remark");
                            vm.ToggleGridColumn("Remark"); // 强制调用也必须被防呆拦截
                            bool stillOneVisible = vm.VisibleGridColumnCount == 1 && dg.Columns[6].Visibility == System.Windows.Visibility.Visible;

                            // 显示全部列 -> 7 列全显，且内存中 HiddenGridColumns 为空集合 []
                            vm.ShowAllColumnsCommand.Execute(null);
                            bool showAllOk =
                                vm.VisibleGridColumnCount == 7 &&
                                dg.Columns.All(c => c.Visibility == System.Windows.Visibility.Visible) &&
                                process_pipeline.Core.Config.ConfigManager.Current.Ui.HiddenGridColumns.Count == 0;

                            // 恢复默认列 -> 还原默认 5 列可见、2 列隐藏
                            vm.ResetDefaultColumnsCommand.Execute(null);
                            bool resetDefOk =
                                vm.VisibleGridColumnCount == 5 &&
                                dg.Columns[1].Visibility == System.Windows.Visibility.Collapsed &&
                                dg.Columns[5].Visibility == System.Windows.Visibility.Collapsed;

                            // 验证重新实例化新窗口时能自动记忆上次保存的隐藏列（如仅隐藏“图层”）
                            vm.ToggleGridColumnCommand.Execute("RuleName");
                            vm.ToggleGridColumnCommand.Execute("Location");
                            vm.ToggleGridColumnCommand.Execute("Layer");
                            var winReloaded = new process_pipeline.Forms.ucMainCheckWindow();
                            var dgReloaded = winReloaded.FindName("dgIssues") as System.Windows.Controls.DataGrid;
                            bool persistReloadOk =
                                dgReloaded != null &&
                                dgReloaded.Columns[1].Visibility == System.Windows.Visibility.Visible &&
                                dgReloaded.Columns[4].Visibility == System.Windows.Visibility.Collapsed &&
                                dgReloaded.Columns[5].Visibility == System.Windows.Visibility.Visible;

                            columnChooserVerified = defaultVisOk && staysOpenOk && toggleShowOk &&
                                                    lastColLockedOk && stillOneVisible && showAllOk &&
                                                    resetDefOk && persistReloadOk;
                        }
                    }
                    catch (System.Exception ex)
                    {
                        xamlLoadEx = ex;
                    }
                    finally
                    {
                        process_pipeline.Core.Config.ConfigManager.SaveHiddenGridColumns(
                            prevHiddenBackup ?? new List<string>(process_pipeline.Core.Config.UiSettings.DefaultHiddenGridColumns),
                            persistToDisk: false);
                    }
                });
                staThread.SetApartmentState(System.Threading.ApartmentState.STA);
                staThread.Start();
                staThread.Join(15000);

                AssertTrue(
                    xamlLoadEx == null && xamlWindowInitialized,
                    xamlLoadEx == null
                        ? "[WPF XAML 实例化冒烟] STA 线程真实初始化 ucMainCheckWindow 成功，所有 StaticResource 与控件模板零解析异常"
                        : $"[WPF XAML 实例化冒烟] ucMainCheckWindow 初始化失败：{xamlLoadEx.GetBaseException().Message}");

                AssertTrue(
                    columnChooserVerified,
                    "[表头右键列显示控制闭环] 默认5列显示/2列隐藏、StaysOpenOnClick连续勾选、至少保留1列防呆、全部显示/恢复默认及配置记忆100%生效");
            }

            string summaryText = $"[test_match_text] 测试完成：通过 {passedChecks} 项，失败 {failedChecks} 项。";
            if (failedChecks == 0)
            {
                Logger.Info($"========== {summaryText} ==========");
            }
            else
            {
                Logger.Error($"========== {summaryText} ==========");
            }
        }
    }
}
