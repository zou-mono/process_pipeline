using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.Runtime;
using NLog;
using process_pipeline.Core;
using process_pipeline.Core.Config;
using process_pipeline.Core.Maintenance;
using process_pipeline.Core.Maintenance.Domain;
using process_pipeline.Core.Maintenance.Rules;
using process_pipeline.Geometry;
using process_pipeline.Models;

namespace Cad.Plugin
{
    /// <summary>
    /// 阶段八 Commit 8.3 无 UI 命令行自动化测试：
    /// 验证零 CAD 依赖纯领域模型、四态映射以及“规划 vs 勘测”业务规则族（CASE-01 / 02 / 03 / 09）与异常阻断（T01, T02, T03, T09, T11, T13, T16）。
    /// </summary>
    public class Test_Maintenance_Rules : CadCommandBase
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        [CommandMethod("test_maint_rules")]
        public override void Execute()
        {
            Logger.Info("========== 开始执行 [test_maint_rules] 动态维护纯领域规则引擎自动化测试 (Commit 8.3) ==========");

            int passed = 0;
            int failed = 0;

            void AssertTrue(bool condition, string name)
            {
                if (condition)
                {
                    passed++;
                    Logger.Info($"  [PASS] {name}");
                }
                else
                {
                    failed++;
                    Logger.Error($"  [FAIL] {name}");
                }
            }

            var settings = new MaintenanceRuleSettings();
            var engine = new MaintenanceRuleEngine(settings);

            // =========================================================================
            // 1. T01 / CASE-01：A 现状 400，C 400（及 C 500；含 B=400 同步 SJLY=1 与 B=600 冲突提示）
            // =========================================================================
            Logger.Info("--- 验证 [T01 / CASE-01]：A 为现状管，勘测管径 >= A ---");
            {
                var ctxEqualWithSameB = BuildContext(
                    MakePlanA("A01", PlanPipeCategory.Existing, "d400"),
                    MakePrevB("B01", "400"),
                    MatchConfirmationMode.ConfirmedSpecificTarget,
                    MakeSurveyC("C01", "400"),
                    MatchConfirmationMode.ConfirmedSpecificTarget);

                RuleEvaluationResult r1 = engine.Evaluate(ctxEqualWithSameB);
                bool t01Pass =
                    r1.RecommendedStatus == IssueReviewStatus.ToRecheck &&
                    r1.IsReadyForConfirmation &&
                    r1.PrimaryRecommendation?.CaseId == "CASE-01" &&
                    r1.PrimaryRecommendation.TargetPlanLayer == "0污水-已核实无调整" &&
                    r1.PrimaryRecommendation.Actions.Count == 2 &&
                    r1.PrimaryRecommendation.Actions[0].Kind == MaintenanceActionKind.MovePlanAToResultLayer &&
                    r1.PrimaryRecommendation.Actions[1].Kind == MaintenanceActionKind.UpdatePreviousBAttributeBlock &&
                    r1.PrimaryRecommendation.Actions[1].AttributeUpdates["SJLY"] == "1" &&
                    !r1.PrimaryRecommendation.Actions.Any(a => a.Kind == MaintenanceActionKind.CreatePlanAAttributeBlock);
                AssertTrue(t01Pass, "[T01 / CASE-01] A现状400 + C400 + B400 -> 推荐 CASE-01(待复核)，A入已核实无调整，不建A块，B.SJLY='1'");

                // C=500 (> A=400) 且存在不一致的 B=600：验证仅提示 B/A 冲突，绝不覆盖 B
                var ctxGreaterWithDiffB = BuildContext(
                    MakePlanA("A01_2", PlanPipeCategory.Existing, "d400"),
                    MakePrevB("B01_DIFF", "600"),
                    MatchConfirmationMode.ConfirmedSpecificTarget,
                    MakeSurveyC("C01_2", "500"),
                    MatchConfirmationMode.ConfirmedSpecificTarget);

                RuleEvaluationResult r1DiffB = engine.Evaluate(ctxGreaterWithDiffB);
                bool diffBSafe =
                    r1DiffB.PrimaryRecommendation?.CaseId == "CASE-01" &&
                    r1DiffB.PrimaryRecommendation.Actions.Count == 1 &&
                    !r1DiffB.PrimaryRecommendation.Actions.Any(a => a.TargetRole == PipeSourceRole.PreviousB) &&
                    r1DiffB.PrimaryRecommendation.Warnings.Any(w => w.Contains("B/A 冲突"));
                AssertTrue(diffBSafe, "[CASE-01 边界] A现状400 < C500 但 B=600 不一致时，仅移动 A 并提示 B/A 冲突，严禁覆盖 B");
            }

            // =========================================================================
            // 2. T02 / CASE-02：A 现状 400，C 200 -> 需新增，新块 GHZT='待补测现状管' / WIDTH=400 / SJLY='3'
            // =========================================================================
            Logger.Info("--- 验证 [T02 / CASE-02]：A 为现状管，管径 > 勘测 C ---");
            {
                var ctx02 = BuildContext(
                    MakePlanA("A02", PlanPipeCategory.Existing, "d400"),
                    null,
                    MatchConfirmationMode.ConfirmedNoneExists,
                    MakeSurveyC("C02", "200"),
                    MatchConfirmationMode.ConfirmedSpecificTarget);

                RuleEvaluationResult r2 = engine.Evaluate(ctx02);
                var newAttrAct = r2.PrimaryRecommendation?.Actions.FirstOrDefault(a => a.Kind == MaintenanceActionKind.CreatePlanAAttributeBlock);
                bool t02Pass =
                    r2.RecommendedStatus == IssueReviewStatus.ToRecheck &&
                    r2.PrimaryRecommendation?.CaseId == "CASE-02" &&
                    r2.PrimaryRecommendation.TargetPlanLayer == "0污水-已核实需新增" &&
                    newAttrAct != null &&
                    newAttrAct.AttributeUpdates["GHZT"] == "待补测现状管" &&
                    newAttrAct.AttributeUpdates["WIDTH"] == "400" &&
                    newAttrAct.AttributeUpdates["SJLY"] == "3" &&
                    !r2.PrimaryRecommendation.Actions.Any(a => a.TargetRole == PipeSourceRole.SurveyC);
                AssertTrue(t02Pass, "[T02 / CASE-02] A现状400 > C200 -> A入已核实需新增，新建 ws 块(GHZT='待补测现状管', WIDTH='400', SJLY='3')，C不变");
            }

            // =========================================================================
            // 3. T03 / CASE-03：A 规划改建 700，C 500 -> 需新增，新块 GHZT='规划改建' / WIDTH=700 / YWIDTH=500 / SJLY='3'
            // =========================================================================
            Logger.Info("--- 验证 [T03 / CASE-03]：A 为规划改扩建管，管径 > 勘测 C（含规划新建 dA > dC 转人工边界） ---");
            {
                var ctx03 = BuildContext(
                    MakePlanA("A03", PlanPipeCategory.PlanExpand, "d700-i2.0-L900"),
                    null,
                    MatchConfirmationMode.ConfirmedNoneExists,
                    MakeSurveyC("C03", "500"),
                    MatchConfirmationMode.ConfirmedSpecificTarget);

                RuleEvaluationResult r3 = engine.Evaluate(ctx03);
                var newAttrAct = r3.PrimaryRecommendation?.Actions.FirstOrDefault(a => a.Kind == MaintenanceActionKind.CreatePlanAAttributeBlock);
                bool t03Pass =
                    r3.RecommendedStatus == IssueReviewStatus.ToRecheck &&
                    r3.PrimaryRecommendation?.CaseId == "CASE-03" &&
                    r3.PrimaryRecommendation.TargetPlanLayer == "0污水-已核实需新增" &&
                    newAttrAct != null &&
                    newAttrAct.AttributeUpdates["GHZT"] == "规划改建" &&
                    newAttrAct.AttributeUpdates["WIDTH"] == "700" &&
                    newAttrAct.AttributeUpdates["YWIDTH"] == "500" &&
                    newAttrAct.AttributeUpdates["SJLY"] == "3" &&
                    newAttrAct.AttributeUpdates["PD"] == "2";
                AssertTrue(t03Pass, "[T03 / CASE-03] A改建700 > C500 -> A入已核实需新增，新建块(GHZT='规划改建', WIDTH='700', YWIDTH='500', SJLY='3')");

                // 核查重点边界：若 A 为“规划新建”且 dA(700) > dC(500)，绝不能自动写成规划改建，必须转待核查(Pending, E005)
                var ctxPlanNewGtC = BuildContext(
                    MakePlanA("A03_NEW", PlanPipeCategory.PlanNew, "DN700"),
                    null,
                    MatchConfirmationMode.ConfirmedNoneExists,
                    MakeSurveyC("C03", "500"),
                    MatchConfirmationMode.ConfirmedSpecificTarget);

                RuleEvaluationResult rNewGtC = engine.Evaluate(ctxPlanNewGtC);
                AssertTrue(
                    rNewGtC.RecommendedStatus == IssueReviewStatus.Pending &&
                    rNewGtC.ErrorCode == MaintenanceRuleEngine.ErrorRuleConflictOrUncovered &&
                    rNewGtC.PrimaryRecommendation == null,
                    "[CASE-03 核查重点] A为规划新建且 dA > dC 时提示‘规划未实施或未完全实施’(Pending/E005)，绝不自动改写为规划改建");
            }

            // =========================================================================
            // 4. T09 / CASE-09：A 规划改建 400（或规划新建 400），C 500 -> 规划已实施
            // =========================================================================
            Logger.Info("--- 验证 [T09 / CASE-09]：A 为规划新建/改建且勘测管径 >= A -> 候选规划已实施 ---");
            {
                var ctx09 = BuildContext(
                    MakePlanA("A09", PlanPipeCategory.PlanExpand, "d400"),
                    MakePrevB("B09", "400"),
                    MatchConfirmationMode.ConfirmedSpecificTarget,
                    MakeSurveyC("C09", "500"),
                    MatchConfirmationMode.ConfirmedSpecificTarget);

                RuleEvaluationResult r9 = engine.Evaluate(ctx09);
                bool t09Pass =
                    r9.RecommendedStatus == IssueReviewStatus.ToRecheck &&
                    r9.PrimaryRecommendation?.CaseId == "CASE-09" &&
                    r9.PrimaryRecommendation.PlanResultCategory == "规划已实施" &&
                    r9.PrimaryRecommendation.TargetPlanLayer == "0污水-规划已实施" &&
                    r9.PrimaryRecommendation.Actions.Count == 1 &&
                    r9.PrimaryRecommendation.Actions[0].Kind == MaintenanceActionKind.MarkPlanAImplemented &&
                    !r9.PrimaryRecommendation.Actions.Any(a => a.TargetRole == PipeSourceRole.PreviousB);
                AssertTrue(t09Pass, "[T09 / CASE-09] A规划改建400 <= C500 -> A入 '0污水-规划已实施'，不新建属性块，B仅提示检查不自动删除，C不变");
            }

            // =========================================================================
            // 5. 验证异常阻断：T11(E001 无管径/渠箱)、T13(E003 B缺块)、E004(B只读)、T16(0污水-*前缀角色保护)
            // =========================================================================
            Logger.Info("--- 验证异常阻断门禁 [T11/E001, T13/E003, E004, T16] ---");
            {
                // T11: A WIDTH 为空
                var ctxNoWidth = BuildContext(
                    MakePlanA("A_NOWIDTH", PlanPipeCategory.PlanNew, ""),
                    MakePrevB("B_500", "500"),
                    MatchConfirmationMode.ConfirmedSpecificTarget,
                    null,
                    MatchConfirmationMode.ConfirmedNoneExists);
                RuleEvaluationResult rNoWidth = engine.Evaluate(ctxNoWidth);
                AssertTrue(
                    rNoWidth.RecommendedStatus == IssueReviewStatus.Pending &&
                    rNoWidth.ErrorCode == "E001" &&
                    !rNoWidth.IsReadyForConfirmation,
                    "[T11 / E001] A 管径为空时输出 E001 并挂起为 Pending(待核查)，禁止进入可执行状态");

                // T13: B 缺失关联属性块
                PipeFeature bMissingBlock = MakePrevB("B_NOBLOCK", "400");
                bMissingBlock.HasValidUniqueAttributeLink = false;
                var ctxMissingBlock = BuildContext(
                    MakePlanA("A_500", PlanPipeCategory.Existing, "d400"),
                    bMissingBlock,
                    MatchConfirmationMode.ConfirmedSpecificTarget,
                    MakeSurveyC("C_400", "400"),
                    MatchConfirmationMode.ConfirmedSpecificTarget);
                RuleEvaluationResult rNoBlock = engine.Evaluate(ctxMissingBlock);
                AssertTrue(
                    rNoBlock.RecommendedStatus == IssueReviewStatus.Pending &&
                    rNoBlock.ErrorCode == "E003" &&
                    !rNoBlock.IsReadyForConfirmation,
                    "[T13 / E003] 同路由 B 缺失唯一属性块时输出 E003 并挂起为 Pending，禁止仅改图层");

                // E004: B 位于只读外部文件
                PipeFeature bReadOnly = MakePrevB("B_RO", "400");
                bReadOnly.IsReadOnlyTarget = true;
                var ctxReadOnly = BuildContext(
                    MakePlanA("A_RO", PlanPipeCategory.Existing, "d400"),
                    bReadOnly,
                    MatchConfirmationMode.ConfirmedSpecificTarget,
                    MakeSurveyC("C_400", "400"),
                    MatchConfirmationMode.ConfirmedSpecificTarget);
                RuleEvaluationResult rReadOnly = engine.Evaluate(ctxReadOnly);
                AssertTrue(
                    rReadOnly.RecommendedStatus == IssueReviewStatus.Pending &&
                    rReadOnly.ErrorCode == "E004",
                    "[E004] 需修改的上版 B 处于只读状态时输出 E004 拦截");

                // T16: A 与 B 均采用 "0污水-*" 图层名，靠 Role 字段而非图层前缀正常驱动规则
                PipeFeature aOnZeroPrefix = MakePlanA("A_ZERO", PlanPipeCategory.Existing, "d400");
                aOnZeroPrefix.LayerName = "0污水-规划新建";
                PipeFeature bOnZeroPrefix = MakePrevB("B_ZERO", "400");
                bOnZeroPrefix.LayerName = "0污水-规划新建";
                var ctxZeroPrefix = BuildContext(
                    aOnZeroPrefix,
                    bOnZeroPrefix,
                    MatchConfirmationMode.ConfirmedSpecificTarget,
                    MakeSurveyC("C_ZERO", "400"),
                    MatchConfirmationMode.ConfirmedSpecificTarget);
                RuleEvaluationResult rZeroPrefix = engine.Evaluate(ctxZeroPrefix);
                AssertTrue(
                    rZeroPrefix.RecommendedStatus == IssueReviewStatus.ToRecheck &&
                    rZeroPrefix.PrimaryRecommendation?.CaseId == "CASE-01",
                    "[T16] 即使 A、B 均位于 '0污水-*' 图层，规则引擎依靠 Role 登记正常识别执行");
            }

            string summary = $"[test_maint_rules] 测试完成：通过 {passed} 项，失败 {failed} 项。";
            if (failed == 0)
                Logger.Info($"========== {summary} ==========");
            else
                Logger.Error($"========== {summary} ==========");
        }

        private static PipeFeature MakePlanA(string handle, PlanPipeCategory category, string rawLabel)
        {
            PipeLabelParseResult parsed = process_pipeline.Geometry.PipeLabelParser.Parse(rawLabel);
            var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (parsed != null && parsed.Slope.HasValue)
                attrs["PD"] = $"{parsed.Slope.Value:0.##}";
            if (parsed != null && parsed.Length.HasValue)
                attrs["LEN"] = $"{parsed.Length.Value:0.##}";

            return new PipeFeature
            {
                PipeId = $"A_{handle}",
                Role = PipeSourceRole.PlanA,
                Handle = handle,
                LayerName = category == PlanPipeCategory.Existing ? "3-污水管-现状" : "3-污水管-规划扩建",
                PlanCategory = category,
                Diameter = DiameterNormalizer.Normalize(rawLabel),
                GeometryLengthMeters = 120.0,
                Attributes = attrs
            };
        }

        private static PipeFeature MakePrevB(string handle, string widthMm, string heightMm = "0")
        {
            return new PipeFeature
            {
                PipeId = $"B_{handle}",
                Role = PipeSourceRole.PreviousB,
                Handle = handle,
                LayerName = "0污水-规划新建",
                AttributeBlockHandle = $"WS_{handle}",
                HasValidUniqueAttributeLink = true,
                Diameter = DiameterNormalizer.Normalize(widthMm, heightMm),
                GeometryLengthMeters = 120.0,
                Attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["WIDTH"] = widthMm,
                    ["HEITH"] = heightMm,
                    ["GHZT"] = "规划新建",
                    ["SJLY"] = "上版专项规划"
                }
            };
        }

        private static PipeFeature MakeSurveyC(string handle, string widthMm, string heightMm = "0")
        {
            return new PipeFeature
            {
                PipeId = $"C_{handle}",
                Role = PipeSourceRole.SurveyC,
                Handle = handle,
                LayerName = "勘测管",
                Diameter = DiameterNormalizer.Normalize(widthMm, heightMm),
                GeometryLengthMeters = 120.0
            };
        }

        private static RouteMatchContext BuildContext(
            PipeFeature planA,
            PipeFeature matchedB,
            MatchConfirmationMode modeB,
            PipeFeature matchedC,
            MatchConfirmationMode modeC)
        {
            return new RouteMatchContext
            {
                PlanA = planA,
                MatchedB = matchedB,
                MatchModeB = modeB,
                CandidatesB = matchedB != null ? new List<PipeFeature> { matchedB } : new List<PipeFeature>(),
                MatchedC = matchedC,
                MatchModeC = modeC,
                CandidatesC = matchedC != null ? new List<PipeFeature> { matchedC } : new List<PipeFeature>()
            };
        }
    }
}
