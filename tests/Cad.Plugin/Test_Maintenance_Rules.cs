using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using NLog;
using process_pipeline.Core;
using process_pipeline.Core.Config;
using process_pipeline.Core.DataSource;
using process_pipeline.Core.Maintenance;
using process_pipeline.Core.Maintenance.Domain;
using process_pipeline.Core.Maintenance.Rules;
using process_pipeline.Geometry;
using process_pipeline.Models;

namespace Cad.Plugin
{
    /// <summary>
    /// 阶段八 Commit 8.3 &amp; 8.4 无 UI 命令行自动化测试：
    /// 验证零 CAD 依赖纯领域模型、四态映射、九大业务规则（CASE-01 ~ CASE-09）、规则交叉冲突裁决器与异常阻断（T01~T13, T16）。
    /// </summary>
    public class Test_Maintenance_Rules : CadCommandBase
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        [CommandMethod("test_maint_rules")]
        public override void Execute()
        {
            Logger.Info("========== 开始执行 [test_maint_rules] 动态维护纯领域规则引擎自动化测试 (Commit 8.3 & 8.4) ==========");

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

                // C=500 (> A=400) 且存在不一致的 B=600（dA < dB && dC != dA）：
                // 验证三方冲突拦截为 E005，且候选 CASE-01 仅移动 A 并提示 B/A 冲突，绝不覆盖 B
                var ctxGreaterWithDiffB = BuildContext(
                    MakePlanA("A01_2", PlanPipeCategory.Existing, "d400"),
                    MakePrevB("B01_DIFF", "600"),
                    MatchConfirmationMode.ConfirmedSpecificTarget,
                    MakeSurveyC("C01_2", "500"),
                    MatchConfirmationMode.ConfirmedSpecificTarget);

                RuleEvaluationResult r1DiffB = engine.Evaluate(ctxGreaterWithDiffB);
                ReviewCaseCandidate c01Cand = r1DiffB.Candidates.FirstOrDefault(c => c.CaseId == "CASE-01");
                bool diffBSafe =
                    r1DiffB.RecommendedStatus == IssueReviewStatus.Pending &&
                    r1DiffB.ErrorCode == "E005" &&
                    c01Cand != null &&
                    c01Cand.Actions.Count == 1 &&
                    !c01Cand.Actions.Any(a => a.TargetRole == PipeSourceRole.PreviousB) &&
                    c01Cand.Warnings.Any(w => w.Contains("新版与上版管径冲突"));
                AssertTrue(diffBSafe, "[CASE-01 边界] A现状400 < C500 且 B=600 不一致时，拦截为 E005 且候选 CASE-01 仅移动 A、提示新版与上版管径冲突、严禁覆盖 B");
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
                    null,
                    MatchConfirmationMode.ConfirmedNoneExists,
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
                AssertTrue(t09Pass, "[T09 / CASE-09] A规划改建400 <= C500 -> A入 '0污水-规划已实施'，不新建属性块，C不变");
            }

            // =========================================================================
            // 5. 验证 T04 ~ T08：规划 vs 上版及三方联合规则族（Commit 8.4）
            // =========================================================================
            Logger.Info("--- 验证 [T04 ~ T08]：CASE-04 ~ CASE-08 上版对比与三方联合规则族 ---");
            {
                // T04 / CASE-04: A=500, B=500, C未匹配 -> 无调整，B.WIDTH=500 不变，B.SJLY='1'
                var ctx04 = BuildContext(
                    MakePlanA("A04", PlanPipeCategory.PlanNew, "DN500"),
                    MakePrevB("B04", "500"),
                    MatchConfirmationMode.ConfirmedSpecificTarget,
                    null,
                    MatchConfirmationMode.UnconfirmedAutoNone);
                RuleEvaluationResult r4 = engine.Evaluate(ctx04);
                var actUpdB04 = r4.PrimaryRecommendation?.Actions.FirstOrDefault(a => a.Kind == MaintenanceActionKind.UpdatePreviousBAttributeBlock);
                bool t04Pass =
                    r4.RecommendedStatus == IssueReviewStatus.ToRecheck &&
                    r4.PrimaryRecommendation?.CaseId == "CASE-04" &&
                    r4.PrimaryRecommendation.TargetPlanLayer == "0污水-已核实无调整" &&
                    actUpdB04 != null &&
                    actUpdB04.AttributeUpdates["WIDTH"] == "500" &&
                    actUpdB04.AttributeUpdates["SJLY"] == "1";
                AssertTrue(t04Pass, "[T04 / CASE-04] A500 == B500 -> A入已核实无调整，B.WIDTH='500'不变，B.SJLY='1'");

                // T05 / CASE-05: A规划新建500，B无(未确认时拦截 E002，人工确认无对应B/C后命中 CASE-05)
                var ctx05Unconfirmed = BuildContext(
                    MakePlanA("A05", PlanPipeCategory.PlanNew, "DN500"),
                    null,
                    MatchConfirmationMode.UnconfirmedAutoNone,
                    null,
                    MatchConfirmationMode.UnconfirmedAutoNone);
                RuleEvaluationResult r5Gate = engine.Evaluate(ctx05Unconfirmed);
                AssertTrue(
                    r5Gate.RecommendedStatus == IssueReviewStatus.Pending &&
                    r5Gate.ErrorCode == "E002" &&
                    !r5Gate.IsReadyForConfirmation &&
                    r5Gate.Candidates.Any(c => c.CaseId == "CASE-05"),
                    "[CASE-05 门禁] 算法未搜到 B/C 但尚未人工确认‘无对应 B/C’时，挂起为 Pending(E002) 禁止静默新增");

                var ctx05Confirmed = BuildContext(
                    MakePlanA("A05", PlanPipeCategory.PlanNew, "DN500"),
                    null,
                    MatchConfirmationMode.ConfirmedNoneExists,
                    null,
                    MatchConfirmationMode.ConfirmedNoneExists);
                RuleEvaluationResult r5 = engine.Evaluate(ctx05Confirmed);
                var actNewA05 = r5.PrimaryRecommendation?.Actions.FirstOrDefault(a => a.Kind == MaintenanceActionKind.CreatePlanAAttributeBlock);
                bool t05Pass =
                    r5.RecommendedStatus == IssueReviewStatus.ToRecheck &&
                    r5.PrimaryRecommendation?.CaseId == "CASE-05" &&
                    r5.PrimaryRecommendation.TargetPlanLayer == "0污水-已核实需新增" &&
                    actNewA05 != null &&
                    actNewA05.AttributeUpdates["GHZT"] == "规划新建" &&
                    actNewA05.AttributeUpdates["WIDTH"] == "500" &&
                    actNewA05.AttributeUpdates["SJLY"] == "3";
                AssertTrue(t05Pass, "[T05 / CASE-05] 人工确认 B无、C无后 -> A入已核实需新增，新块 GHZT='规划新建'/WIDTH='500'/SJLY='3'");

                // T06 / CASE-06: A=500, B=300, C无 -> 有调整，B.WIDTH 300->500, B.SJLY='2'
                var ctx06 = BuildContext(
                    MakePlanA("A06", PlanPipeCategory.PlanNew, "DN500"),
                    MakePrevB("B06", "300"),
                    MatchConfirmationMode.ConfirmedSpecificTarget,
                    null,
                    MatchConfirmationMode.ConfirmedNoneExists);
                RuleEvaluationResult r6 = engine.Evaluate(ctx06);
                var actUpdB06 = r6.PrimaryRecommendation?.Actions.FirstOrDefault(a => a.Kind == MaintenanceActionKind.UpdatePreviousBAttributeBlock);
                bool t06Pass =
                    r6.RecommendedStatus == IssueReviewStatus.ToRecheck &&
                    r6.PrimaryRecommendation?.CaseId == "CASE-06" &&
                    r6.PrimaryRecommendation.TargetPlanLayer == "0污水-已核实有调整" &&
                    actUpdB06 != null &&
                    actUpdB06.AttributeUpdates["WIDTH"] == "500" &&
                    actUpdB06.AttributeUpdates["_OLD_WIDTH"] == "300" &&
                    actUpdB06.AttributeUpdates["SJLY"] == "2";
                AssertTrue(t06Pass, "[T06 / CASE-06] A500 > B300 -> A入已核实有调整，更新原 B 块 WIDTH: 300->500, SJLY='2'");

                // T07 / CASE-07: A=700, B=1000, 确认 C无 -> A有调整(保留700)，旧B及块->待补测层(保留原WIDTH=1000)
                var ctx07 = BuildContext(
                    MakePlanA("A07", PlanPipeCategory.PlanExpand, "d700"),
                    MakePrevB("B07", "1000"),
                    MatchConfirmationMode.ConfirmedSpecificTarget,
                    null,
                    MatchConfirmationMode.ConfirmedNoneExists);
                RuleEvaluationResult r7 = engine.Evaluate(ctx07);
                var actPendB07 = r7.PrimaryRecommendation?.Actions.FirstOrDefault(a => a.Kind == MaintenanceActionKind.MovePreviousBToPendingSurvey);
                var actNewA07 = r7.PrimaryRecommendation?.Actions.FirstOrDefault(a => a.Kind == MaintenanceActionKind.CreatePlanAAttributeBlock);
                bool t07Pass =
                    r7.RecommendedStatus == IssueReviewStatus.ToRecheck &&
                    r7.PrimaryRecommendation?.CaseId == "CASE-07" &&
                    r7.PrimaryRecommendation.RequiresSecondaryConfirmation &&
                    r7.PrimaryRecommendation.TargetPlanLayer == "0污水-已核实有调整" &&
                    actNewA07 != null && actNewA07.AttributeUpdates["WIDTH"] == "700" && actNewA07.AttributeUpdates["SJLY"] == "2" &&
                    actPendB07 != null && actPendB07.TargetLayer == "0污水-待补测现状管" && actPendB07.AttributeUpdates["_PRESERVE_WIDTH"] == "1000";
                AssertTrue(t07Pass, "[T07 / CASE-07] A700 < B1000 且确认无C -> A入已核实有调整(WIDTH=700/SJLY=2)，旧B转待补测现状管(保留旧WIDTH=1000)");

                // T08 / CASE-08: A=700, B=1000, C=700 -> A需新增(新块WIDTH=700/SJLY=3)，旧B及块->0污水-已入库管线删除（需二次确认）
                var ctx08 = BuildContext(
                    MakePlanA("A08", PlanPipeCategory.PlanExpand, "d700"),
                    MakePrevB("B08", "1000"),
                    MatchConfirmationMode.ConfirmedSpecificTarget,
                    MakeSurveyC("C08", "700"),
                    MatchConfirmationMode.ConfirmedSpecificTarget);
                RuleEvaluationResult r8 = engine.Evaluate(ctx08);
                var actDelB08 = r8.PrimaryRecommendation?.Actions.FirstOrDefault(a => a.Kind == MaintenanceActionKind.MovePreviousBToDeletedMark);
                var actNewA08 = r8.PrimaryRecommendation?.Actions.FirstOrDefault(a => a.Kind == MaintenanceActionKind.CreatePlanAAttributeBlock);
                bool t08Pass =
                    r8.RecommendedStatus == IssueReviewStatus.ToRecheck &&
                    r8.PrimaryRecommendation?.CaseId == "CASE-08" &&
                    r8.PrimaryRecommendation.RequiresSecondaryConfirmation &&
                    r8.PrimaryRecommendation.TargetPlanLayer == "0污水-已核实需新增" &&
                    actNewA08 != null && actNewA08.AttributeUpdates["WIDTH"] == "700" && actNewA08.AttributeUpdates["SJLY"] == "3" &&
                    actDelB08 != null && actDelB08.TargetLayer == "0污水-已入库管线删除";
                AssertTrue(t08Pass, "[T08 / CASE-08] A700 < B1000 且 A==C(700) -> 旧B及块转‘0污水-已入库管线删除’，A入已核实需新增并建新块(WIDTH=700/SJLY=3)");
            }

            // =========================================================================
            // 6. 验证 T10(E005 三方冲突 / 规则交叉) 与 T12(E002 一对多匹配拦截)
            // =========================================================================
            Logger.Info("--- 验证 [T10 / E005] 规则冲突拦截与 [T12 / E002] 一对多候选拦截 ---");
            {
                // T10: A=700, B=1000, C=800 (A<B 且 C!=A) -> 待核查 Pending，出 E005，禁止执行
                var ctx10 = BuildContext(
                    MakePlanA("A10", PlanPipeCategory.PlanExpand, "d700"),
                    MakePrevB("B10", "1000"),
                    MatchConfirmationMode.ConfirmedSpecificTarget,
                    MakeSurveyC("C10", "800"),
                    MatchConfirmationMode.ConfirmedSpecificTarget);
                RuleEvaluationResult r10 = engine.Evaluate(ctx10);
                AssertTrue(
                    r10.RecommendedStatus == IssueReviewStatus.Pending &&
                    r10.ErrorCode == "E005" &&
                    !r10.IsReadyForConfirmation,
                    "[T10 / E005] A700, B1000, C800 (A<B 且 C!=A) -> 准确拦截为待核查(Pending)并输出 E005，禁止自动执行");

                // 规则交叉: A=规划改建400, B=400(命中CASE-04 无调整), C=500(命中CASE-09 规划已实施) -> E005 并保留两条冲突候选供人工选定
                var ctxCross = BuildContext(
                    MakePlanA("A_CROSS", PlanPipeCategory.PlanExpand, "d400"),
                    MakePrevB("B_CROSS", "400"),
                    MatchConfirmationMode.ConfirmedSpecificTarget,
                    MakeSurveyC("C_CROSS", "500"),
                    MatchConfirmationMode.ConfirmedSpecificTarget);
                RuleEvaluationResult rCross = engine.Evaluate(ctxCross);
                AssertTrue(
                    rCross.RecommendedStatus == IssueReviewStatus.Pending &&
                    rCross.ErrorCode == "E005" &&
                    rCross.Candidates.Count == 2 &&
                    rCross.Candidates.Any(c => c.CaseId == "CASE-04") &&
                    rCross.Candidates.Any(c => c.CaseId == "CASE-09"),
                    "[E005 规则交叉] A规划改建400 + B400 + C500 同时命中 CASE-04 与 CASE-09 时，输出 E005 并保留全部候选供人工唯一选定");

                // T12: A=500 匹配 2 条候选 B -> 待核查 Pending，出 E002
                var ctx12 = new RouteMatchContext
                {
                    PlanA = MakePlanA("A12", PlanPipeCategory.PlanNew, "DN500"),
                    MatchModeB = MatchConfirmationMode.AmbiguousMultipleCandidates,
                    CandidatesB = new List<PipeFeature> { MakePrevB("B12_1", "300"), MakePrevB("B12_2", "500") },
                    MatchModeC = MatchConfirmationMode.UnconfirmedAutoNone
                };
                RuleEvaluationResult r12 = engine.Evaluate(ctx12);
                AssertTrue(
                    r12.RecommendedStatus == IssueReviewStatus.Pending &&
                    r12.ErrorCode == "E002" &&
                    !r12.IsReadyForConfirmation,
                    "[T12 / E002] A500 匹配 2 条候选 B 时输出 E002 并挂起为 Pending，要求人工指定唯一有效对象");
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

            // =========================================================================
            // 8. 验证 Commit 8.5：RouteCandidateMatcher 实测三份样图（新版数据 + 上版数据 + 勘测管）全量空间聚合与单条重评
            // =========================================================================
            Logger.Info("--- 验证 [Commit 8.5 RouteCandidateMatcher]：实测样图 A/B/C 三方同路由聚合与人工确认单行重评 ---");
            {
                string dataDir = @"D:\Codes\Tools\process_pipeline\Data";
                string planPath = Path.Combine(dataDir, "新版数据.dwg");
                string prevPath = Path.Combine(dataDir, "上版数据.dwg");
                string surveyPath = Path.Combine(dataDir, "勘测管.dwg");

                AssertTrue(
                    File.Exists(planPath) && File.Exists(prevPath) && File.Exists(surveyPath),
                    "[样图检查] Data 目录下存在新版数据.dwg、上版数据.dwg 与勘测管.dwg");

                if (File.Exists(planPath) && File.Exists(prevPath) && File.Exists(surveyPath))
                {
                    using (var planDb = new Database(false, true))
                    using (var prevDb = new Database(false, true))
                    using (var surveyDb = new Database(false, true))
                    {
                        planDb.ReadDwgFile(planPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                        planDb.CloseInput(true);
                        prevDb.ReadDwgFile(prevPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                        prevDb.CloseInput(true);
                        surveyDb.ReadDwgFile(surveyPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                        surveyDb.CloseInput(true);

                        var dsCtx = new PipeDatasetContext
                        {
                            PreviousDataSource = new DataSourceDescriptor
                            {
                                Kind = DataSourceKind.ExternalDwgFile,
                                FilePath = prevPath,
                                PipeLayers = new List<string>(CadConfig.PreviousData.PipeLayers),
                                AttachmentLayers = new List<string>(CadConfig.PreviousData.AttributeLayers)
                            },
                            SurveyDataSource = new DataSourceDescriptor
                            {
                                Kind = DataSourceKind.ExternalDwgFile,
                                FilePath = surveyPath,
                                PipeLayers = new List<string>(CadConfig.SurveyData.PipeLayers),
                                AttachmentLayers = new List<string>(CadConfig.SurveyData.AttributeLayers)
                            }
                        };

                        var roleRegistry = new SourceRoleRegistry();
                        var matcher = new RouteCandidateMatcher(settings, engine);
                        RouteAggregationReport aggReport = matcher.AggregateAndEvaluate(
                            planDb,
                            dsCtx,
                            explicitPreviousDb: prevDb,
                            explicitSurveyDb: surveyDb,
                            roleRegistry: roleRegistry);

                        Logger.Info(
                            $"  [实测统计] A={aggReport.TotalPlanPipeCount} 条 (初始总长={aggReport.InitialTotalPlanLengthMeters:F2}m), " +
                            $"B={aggReport.TotalPreviousPipeCount} 条, C={aggReport.TotalSurveyRawCount}->{aggReport.TotalSurveyMergedCount} 条; " +
                            $"待复核(ToRecheck)={aggReport.AutoReadyToRecheckCount} 条, 待核查(Pending)={aggReport.PendingManualReviewCount} 条");

                        AssertTrue(
                            aggReport.TotalPlanPipeCount == 256 &&
                            aggReport.AllReviewItems.Count == 256 &&
                            aggReport.TotalPreviousPipeCount == 317 &&
                            aggReport.TotalSurveyRawCount == 5823,
                            $"[三方全图聚合] 成功聚合 256 条规划管 A、317 条上版管 B、5823 条勘测管 C，每条 A 均产出唯一动态维护记录");

                        AssertTrue(
                            aggReport.AutoReadyToRecheckCount + aggReport.PendingManualReviewCount == 256 &&
                            aggReport.AutoReadyToRecheckCount > 0 &&
                            aggReport.PendingManualReviewCount > 0,
                            $"[四态分流闭环] 256 条记录全部分流至待复核({aggReport.AutoReadyToRecheckCount})与待核查({aggReport.PendingManualReviewCount})");

                        AssertTrue(
                            roleRegistry.GetRecordsByRole(planDb, PipeSourceRole.PlanA).Count == 256 &&
                            roleRegistry.GetRecordsByRole(prevDb, PipeSourceRole.PreviousB).Count == 317,
                            "[角色血缘登记] SourceRoleRegistry 已准确登记 256 条 PlanA 与 317 条 PreviousB 角色记录");

                        // 验证人工确认无对应 B/C 后单条重评从 Pending(E002) -> ToRecheck(CASE-05)
                        CheckIssueItem unconfirmedNoneItem = aggReport.AllReviewItems.FirstOrDefault(i =>
                            i.Status == IssueReviewStatus.Pending &&
                            i.RulePayload is MaintenanceIssuePayload mp &&
                            mp.MatchContext.MatchModeB == MatchConfirmationMode.UnconfirmedAutoNone &&
                            mp.MatchContext.MatchModeC == MatchConfirmationMode.UnconfirmedAutoNone &&
                            mp.MatchContext.PlanA.Diameter.IsComparableCircular);

                        if (unconfirmedNoneItem != null)
                        {
                            var mp = (MaintenanceIssuePayload)unconfirmedNoneItem.RulePayload;
                            mp.UserOverride.ConfirmNoB = true;
                            mp.UserOverride.ConfirmNoC = true;
                            RuleEvaluationResult reeval = matcher.ReevaluateSingleIssue(unconfirmedNoneItem);

                            AssertTrue(
                                unconfirmedNoneItem.Status == IssueReviewStatus.ToRecheck &&
                                reeval?.PrimaryRecommendation?.CaseId == "CASE-05",
                                $"[单条人工确认重评] 规划管 [{unconfirmedNoneItem.TargetHandle}] 确认无 B/C 后毫秒级重评进入待复核(CASE-05)");
                        }

                        // 验证 Stage 10 Commit 10.3：实测样图中无标字同源管线自动消费上版挂接属性，零 E001 误报
                        var inheritedOnRealItems = aggReport.AllReviewItems
                            .Where(i => i.RulePayload is MaintenanceIssuePayload mp &&
                                        mp.MatchContext?.PlanA?.Attributes != null &&
                                        mp.MatchContext.PlanA.Attributes.TryGetValue("DIAMETER_SOURCE", out string ds) &&
                                        string.Equals(ds, "INHERITED_B", StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        bool noInheritedHitE001 = inheritedOnRealItems.All(i =>
                            !(i.RulePayload is MaintenanceIssuePayload mp && mp.Evaluation?.ErrorCode == "E001"));

                        AssertTrue(
                            inheritedOnRealItems.Count > 0 && noInheritedHitE001,
                            $"[实测样图继承属性消费] {inheritedOnRealItems.Count} 条无标字同源管线成功消费上版补全管径(INHERITED_B)，0 条误触发 E001");

                        // 构造独立三图确定性沙盒验证 Stage 10 Commit 10.3 四类核心边界：
                        // 1) 无标字存量现状管 A1(现状) == B1(现状 DN400) == C1(DN400) -> 自动继承 B1 管径进入待复核 ToRecheck (CASE-01，含 '继承B:DN400')
                        // 2) 无标字存量规划新建管 A2(新建) == B2(规划新建 DN500)，无 C -> 自动继承 B2 管径进入待复核 ToRecheck (CASE-04，含 '继承B:DN500')
                        // 3) 原现状改扩建防呆 A3(规划扩建，无标字) <-> B3(现状 DN400) -> 禁止静默继承旧管径，拦截为待核查 Pending (E001)
                        // 4) 显式文字优先 A4(规划新建，显式标 'DN800') <-> B4(规划新建 DN500) -> 显式文字优先，进入待复核 ToRecheck (CASE-06 更新B: 500->800)
                        string sbDir = Path.Combine(Path.GetTempPath(), $"maint_homo_rules_{Guid.NewGuid():N}");
                        Directory.CreateDirectory(sbDir);
                        try
                        {
                            string sbPathB = Path.Combine(sbDir, "Homo_B.dwg");
                            string sbPathC = Path.Combine(sbDir, "Homo_C.dwg");
                            var linkAdapter = new CadAttributeLinkAdapter();
                            SpecialtyMaintenanceProfile wsProf = settings.GetSpecialtyProfile("ws");

                            string hA1, hA2, hA3, hA4;
                            Database prevW = HostApplicationServices.WorkingDatabase;
                            try
                            {
                                using (var dbB = new Database(true, true))
                                {
                                    HostApplicationServices.WorkingDatabase = dbB;
                                    linkAdapter.EnsureSpecialtyTemplateReady(dbB, prevDb, wsProf);
                                    AddSbPipeWithWsBlock(dbB, linkAdapter, wsProf, 0, 100, "0污水-待补测现状管", "400", "待补测现状管", "上版现状");
                                    AddSbPipeWithWsBlock(dbB, linkAdapter, wsProf, 0, 200, "0污水-规划新建", "500", "规划新建", "上版规划");
                                    AddSbPipeWithWsBlock(dbB, linkAdapter, wsProf, 0, 300, "0污水-待补测现状管", "400", "待补测现状管", "上版现状");
                                    AddSbPipeWithWsBlock(dbB, linkAdapter, wsProf, 0, 400, "0污水-规划新建", "500", "规划新建", "上版规划");
                                    dbB.SaveAs(sbPathB, DwgVersion.Current);
                                }

                                using (var dbC = new Database(true, true))
                                {
                                    HostApplicationServices.WorkingDatabase = dbC;
                                    AddSbSurveyPipe(dbC, 0, 100, 100, 100, "400");
                                    dbC.SaveAs(sbPathC, DwgVersion.Current);
                                }

                                using (var dbA = new Database(true, true))
                                using (var readB = new Database(false, true))
                                using (var readC = new Database(false, true))
                                {
                                    HostApplicationServices.WorkingDatabase = dbA;
                                    hA1 = AddSbPlanPipe(dbA, 0, 100, 100, 100, "3-污水管-现状", 5);
                                    hA2 = AddSbPlanPipe(dbA, 0, 200, 100, 200, "3-污水管-2025新建", 1);
                                    hA3 = AddSbPlanPipe(dbA, 0, 300, 100, 300, "3-污水管-规划扩建", 6);
                                    hA4 = AddSbPlanPipe(dbA, 0, 400, 100, 400, "3-污水管-2025新建", 1);
                                    AddSbPlanLabel(dbA, 50, 401.0, "DN800", "2-管线名称-2025");

                                    readB.ReadDwgFile(sbPathB, FileOpenMode.OpenForReadAndAllShare, true, "");
                                    readB.CloseInput(true);
                                    readC.ReadDwgFile(sbPathC, FileOpenMode.OpenForReadAndAllShare, true, "");
                                    readC.CloseInput(true);

                                    PipeDatasetContext.ClearGlobalSurveyCache();
                                    var sbCtx = new PipeDatasetContext
                                    {
                                        PreviousDataSource = new DataSourceDescriptor
                                        {
                                            Kind = DataSourceKind.ExternalDwgFile,
                                            FilePath = sbPathB,
                                            PipeLayers = new List<string>(wsProf.PreviousPipeLayers),
                                            AttachmentLayers = new List<string> { wsProf.AttributeLayer }
                                        },
                                        SurveyDataSource = new DataSourceDescriptor
                                        {
                                            Kind = DataSourceKind.ExternalDwgFile,
                                            FilePath = sbPathC,
                                            PipeLayers = new List<string> { "勘测管" }
                                        }
                                    };

                                    RouteAggregationReport sbAgg = matcher.AggregateAndEvaluate(
                                        dbA,
                                        sbCtx,
                                        explicitPreviousDb: readB,
                                        explicitSurveyDb: readC);

                                    CheckIssueItem item1 = sbAgg.AllReviewItems.FirstOrDefault(x => x.TargetHandle == hA1);
                                    CheckIssueItem item2 = sbAgg.AllReviewItems.FirstOrDefault(x => x.TargetHandle == hA2);
                                    CheckIssueItem item3 = sbAgg.AllReviewItems.FirstOrDefault(x => x.TargetHandle == hA3);
                                    CheckIssueItem item4 = sbAgg.AllReviewItems.FirstOrDefault(x => x.TargetHandle == hA4);

                                    var p1 = item1?.RulePayload as MaintenanceIssuePayload;
                                    var p2 = item2?.RulePayload as MaintenanceIssuePayload;
                                    var p3 = item3?.RulePayload as MaintenanceIssuePayload;
                                    var p4 = item4?.RulePayload as MaintenanceIssuePayload;

                                    AssertTrue(
                                        item1 != null &&
                                        item1.Status == IssueReviewStatus.ToRecheck &&
                                        p1?.SelectedCandidate?.CaseId == "CASE-01" &&
                                        item1.Description.Contains("继承上版:DN400"),
                                        $"[CHKRULE 无标字同源现状管] A1 自动继承 B1(DN400) 进入待复核(ToRecheck, CASE-01)，描述={item1?.Description}");

                                    AssertTrue(
                                        item2 != null &&
                                        item2.Status == IssueReviewStatus.ToRecheck &&
                                        p2?.SelectedCandidate?.CaseId == "CASE-04" &&
                                        item2.Description.Contains("继承上版:DN500"),
                                        $"[CHKRULE 无标字存量规划管] A2 自动继承 B2(DN500) 进入待复核(ToRecheck, CASE-04)，描述={item2?.Description}");

                                    AssertTrue(
                                        item3 != null &&
                                        item3.Status == IssueReviewStatus.Pending &&
                                        p3?.Evaluation?.ErrorCode == "E001",
                                        $"[CHKRULE 原现状改扩建防呆] A3(原现状改画为规划扩建且漏标字) 严格保留为待核查(Pending, E001)");

                                    // A4 显式标注 DN800 > B4(DN500) 且无 C -> 确认无 C 或未搜到 C 时 CASE-06 直接命中进入待复核(ToRecheck)
                                    AssertTrue(
                                        item4 != null &&
                                        item4.Status == IssueReviewStatus.ToRecheck &&
                                        p4?.SelectedCandidate?.CaseId == "CASE-06" &&
                                        !item4.Description.Contains("继承上版:"),
                                        $"[CHKRULE 本图显式标注优先] A4 显式标注 'DN800' 优先于 B4(DN500)，准确命中 CASE-06(待复核)");
                                }
                            }
                            finally
                            {
                                if (prevW != null) HostApplicationServices.WorkingDatabase = prevW;
                            }
                        }
                        finally
                        {
                            try { Directory.Delete(sbDir, recursive: true); } catch { }
                        }
                    }
                }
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

        private static string AddSbPlanPipe(Database db, double x1, double y1, double x2, double y2, string layerName, short aci)
        {
            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                LayerTable lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForWrite);
                ObjectId lid;
                if (!lt.Has(layerName))
                {
                    var ltr = new LayerTableRecord
                    {
                        Name = layerName,
                        Color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(Autodesk.AutoCAD.Colors.ColorMethod.ByAci, aci)
                    };
                    lid = lt.Add(ltr);
                    tr.AddNewlyCreatedDBObject(ltr, true);
                }
                else
                {
                    lid = lt[layerName];
                }

                BlockTable bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                BlockTableRecord ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                var pl = new Polyline(2);
                pl.SetDatabaseDefaults(db);
                pl.AddVertexAt(0, new Point2d(x1, y1), 0, 0, 0);
                pl.AddVertexAt(1, new Point2d(x2, y2), 0, 0, 0);
                pl.LayerId = lid;
                ObjectId oid = ms.AppendEntity(pl);
                tr.AddNewlyCreatedDBObject(pl, true);
                tr.Commit();
                return oid.Handle.ToString();
            }
        }

        private static void AddSbPlanLabel(Database db, double x, double y, string text, string layerName)
        {
            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                LayerTable lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForWrite);
                ObjectId lid;
                if (!lt.Has(layerName))
                {
                    var ltr = new LayerTableRecord { Name = layerName };
                    lid = lt.Add(ltr);
                    tr.AddNewlyCreatedDBObject(ltr, true);
                }
                else
                {
                    lid = lt[layerName];
                }

                BlockTable bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                BlockTableRecord ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                var txt = new DBText();
                txt.SetDatabaseDefaults(db);
                txt.Position = new Point3d(x, y, 0);
                txt.Height = 2.5;
                txt.TextString = text;
                txt.LayerId = lid;
                ms.AppendEntity(txt);
                tr.AddNewlyCreatedDBObject(txt, true);
                tr.Commit();
            }
        }

        private static void AddSbPipeWithWsBlock(
            Database db,
            CadAttributeLinkAdapter adapter,
            SpecialtyMaintenanceProfile profile,
            double x1,
            double y,
            string pipeLayer,
            string widthMm,
            string ghzt,
            string sjly)
        {
            string h = AddSbPlanPipe(db, x1, y, x1 + 100.0, y, pipeLayer, 7);
            ObjectId pid = CadMaintenanceExecutor.TryResolveObjectIdByHandle(db, h);
            var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["WIDTH"] = widthMm,
                ["HEITH"] = "0",
                ["GHZT"] = ghzt,
                ["SJLY"] = sjly,
                ["LEN"] = "100.00",
                ["TYPE"] = "污水管渠",
                ["SHAPE_TYPE"] = "LINE"
            };
            adapter.CreateAndBindAttributeBlock(db, pid, profile, new Point3d(x1 + 50.0, y, 0), attrs, out _);
        }

        private static void AddSbSurveyPipe(Database db, double x1, double y1, double x2, double y2, string widthMm)
        {
            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                LayerTable lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForWrite);
                ObjectId lid;
                if (!lt.Has("勘测管"))
                {
                    var ltr = new LayerTableRecord { Name = "勘测管" };
                    lid = lt.Add(ltr);
                    tr.AddNewlyCreatedDBObject(ltr, true);
                }
                else
                {
                    lid = lt["勘测管"];
                }

                BlockTable bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                ObjectId blkDefId;
                if (!bt.Has("1"))
                {
                    bt.UpgradeOpen();
                    var btr = new BlockTableRecord { Name = "1" };
                    blkDefId = bt.Add(btr);
                    tr.AddNewlyCreatedDBObject(btr, true);

                    var adW = new AttributeDefinition(Point3d.Origin, widthMm, "WIDTH", "WIDTH", db.Textstyle);
                    var adH = new AttributeDefinition(Point3d.Origin, "0", "HEITH", "HEITH", db.Textstyle);
                    btr.AppendEntity(adW);
                    tr.AddNewlyCreatedDBObject(adW, true);
                    btr.AppendEntity(adH);
                    tr.AddNewlyCreatedDBObject(adH, true);
                }
                else
                {
                    blkDefId = bt["1"];
                }

                BlockTableRecord ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                var pl = new Polyline(2);
                pl.SetDatabaseDefaults(db);
                pl.AddVertexAt(0, new Point2d(x1, y1), 0, 0, 0);
                pl.AddVertexAt(1, new Point2d(x2, y2), 0, 0, 0);
                pl.LayerId = lid;
                ObjectId pid = ms.AppendEntity(pl);
                tr.AddNewlyCreatedDBObject(pl, true);

                var br = new BlockReference(new Point3d((x1 + x2) * 0.5, (y1 + y2) * 0.5, 0), blkDefId);
                br.SetDatabaseDefaults(db);
                br.LayerId = lid;
                ObjectId bid = ms.AppendEntity(br);
                tr.AddNewlyCreatedDBObject(br, true);

                BlockTableRecord defBtr = (BlockTableRecord)tr.GetObject(blkDefId, OpenMode.ForRead);
                foreach (ObjectId eid in defBtr)
                {
                    if (tr.GetObject(eid, OpenMode.ForRead) is AttributeDefinition ad && !ad.Constant)
                    {
                        var ar = new AttributeReference();
                        ar.SetAttributeFromBlock(ad, br.BlockTransform);
                        ar.TextString = ad.Tag == "WIDTH" ? widthMm : "0";
                        br.AttributeCollection.AppendAttribute(ar);
                        tr.AddNewlyCreatedDBObject(ar, true);
                    }
                }

                DBDictionary gd = (DBDictionary)tr.GetObject(db.GroupDictionaryId, OpenMode.ForWrite);
                var grp = new Group("SURV_GRP", true);
                gd.SetAt($"G_{pid.Handle}", grp);
                tr.AddNewlyCreatedDBObject(grp, true);
                grp.Append(new ObjectIdCollection(new[] { pid, bid }));

                tr.Commit();
            }
        }
    }
}
