using System;
using System.Collections.Generic;
using System.Linq;
using process_pipeline.Core.Config;
using process_pipeline.Core.Maintenance.Domain;

namespace process_pipeline.Core.Maintenance.Rules
{
    /// <summary>
    /// 规则交叉重叠、三方条件冲突与未确认“不存在”门禁裁决结果（Stage 8 Commit 8.4）。
    /// </summary>
    public class ConflictResolutionOutcome
    {
        public bool HasBlockingGate { get; set; }
        public string ErrorCode { get; set; } = string.Empty;
        public string ObjectiveReason { get; set; } = string.Empty;
        public string HelpSolution { get; set; } = string.Empty;
        public ReviewCaseCandidate UniqueWinner { get; set; }
        public List<ReviewCaseCandidate> EffectiveCandidates { get; set; } = new List<ReviewCaseCandidate>();
    }

    /// <summary>
    /// 动态维护业务规则交叉与未覆盖边界裁决器（Stage 8 Commit 8.4，覆盖《开发实施计划 v1.0》第 5.2、6.2、8.3 节及 T10/T12）。
    /// 
    /// 核心裁决逻辑：
    /// 1. 人工确认门禁（E002）：“自动未搜到 B/C”不等同于“不存在”——
    ///    - 当 B 与 C 均处于 UnconfirmedAutoNone 时，挂起为 E002（附带 CASE-05 预览），要求人工确认“无对应 B/C”；
    ///    - 当存在 B 且 dA &lt; dB、同时 C 处于 UnconfirmedAutoNone 时，挂起为 E002（附带 CASE-07 预览），要求人工确认“无对应 C”；
    /// 2. 专用三方规则归并：
    ///    - 当同时存在 B 和 C 且满足 dA &lt; dB &amp;&amp; dA == dC（即 T08 / CASE-08 专用三方退出条件）时，
    ///      CASE-08 作为三方精确特化规则优先收敛，消除与二元规则 CASE-01 / CASE-09 的伪冲突；
    ///    - 当 A=现状 且 dA == dB &amp;&amp; dA &lt;= dC（即 T01 中同时存在等径 B）时，CASE-01 已包含 B.SJLY="1" 动作，与 CASE-04 语义完全等价，自动归并为 CASE-01；
    /// 3. 三方非覆盖冲突拦截（E005 / T10）：
    ///    - 当存在 B 和 C，dA &lt; dB 但 dA != dC（如 T10: A=700, B=1000, C=800）时，强制拦截输出 E005 人工问题单；
    ///    - 当存在 B（dA == dB）但同时 C 触发互斥结论（如 CASE-04 无调整 vs CASE-02 需新增 / CASE-09 规划已实施），
    ///      或 CASE-06（更新B）与 C 规则同时触发时，保留全部互斥候选并输出 E005“规则交叉”，由人工唯一选定最终方案。
    /// </summary>
    public static class RuleConflictDetector
    {
        public static ConflictResolutionOutcome Analyze(
            RouteMatchContext context,
            IReadOnlyList<ReviewCaseCandidate> rawCandidates,
            MaintenanceRuleSettings settings,
            SpecialtyMaintenanceProfile profile)
        {
            PipeFeature a = context.PlanA;
            var candidates = rawCandidates != null
                ? new List<ReviewCaseCandidate>(rawCandidates)
                : new List<ReviewCaseCandidate>();

            // 1. 门禁 A：B 与 C 均未搜到且未经人工确认“无对应 B/C” -> 挂起 E002（禁止静默当成 CASE-05 自动执行）
            bool noBAtAll = !context.HasResolvedSingleB;
            bool noCAtAll = !context.HasResolvedSingleC;
            if (noBAtAll && noCAtAll && (!context.IsConfirmedNoB || !context.IsConfirmedNoC))
            {
                var previewCtx = CloneContextWithConfirmedNone(context, confirmNoB: true, confirmNoC: true);
                ReviewCaseCandidate previewCase05 = new Case05Rule().Evaluate(previewCtx, settings, profile);
                var previewList = previewCase05 != null
                    ? new List<ReviewCaseCandidate> { previewCase05 }
                    : new List<ReviewCaseCandidate>();

                return new ConflictResolutionOutcome
                {
                    HasBlockingGate = true,
                    ErrorCode = MaintenanceRuleEngine.ErrorMatchReviewRequired,
                    ObjectiveReason =
                        $"[{MaintenanceRuleEngine.ErrorMatchReviewRequired} 待确认无对应上版与勘测管线] {MaintenanceRuleEngine.FormatFactSummary(context)}：自动检索未匹配到同路由对象，需人工确认后方可按需新增入库",
                    HelpSolution = "双击定位核实周边是否存在漏配对的上版管线或勘测管线；若确无对应管线，右键点击【确认无对应上版与勘测管线】即可进入待复核（CASE-05）",
                    EffectiveCandidates = previewList
                };
            }

            // 2. 门禁 B：存在 B 且 dA < dB，但 C 处于“自动未搜到、尚未人工确认无对应 C” -> 挂起 E002（CASE-07 要求人工确认 C 不存在）
            if (context.HasResolvedSingleB && context.MatchedB != null &&
                context.MatchModeC == MatchConfirmationMode.UnconfirmedAutoNone &&
                DiameterNormalizer.Compare(a.Diameter, context.MatchedB.Diameter, settings.DiameterToleranceMm) == DiameterCompareOutcome.Less)
            {
                var previewCtx07 = CloneContextWithConfirmedNone(context, confirmNoB: false, confirmNoC: true);
                ReviewCaseCandidate previewCase07 = new Case07Rule().Evaluate(previewCtx07, settings, profile);
                var previewList = previewCase07 != null
                    ? new List<ReviewCaseCandidate> { previewCase07 }
                    : new List<ReviewCaseCandidate>();

                return new ConflictResolutionOutcome
                {
                    HasBlockingGate = true,
                    ErrorCode = MaintenanceRuleEngine.ErrorMatchReviewRequired,
                    ObjectiveReason =
                        $"[{MaintenanceRuleEngine.ErrorMatchReviewRequired} 待确认无对应勘测管线] {MaintenanceRuleEngine.FormatFactSummary(context)}：新版管径小于上版管径且未搜到勘测管线，需人工确认无对应勘测管线后方可按 CASE-07 将上版管线转待补测",
                    HelpSolution = "核实图面确无同路由勘测管线后，右键点击【确认无对应勘测管线】以启用 CASE-07（上版管线保留原管径转入待补测图层）",
                    EffectiveCandidates = previewList
                };
            }

            // 3. 必检冲突 C（对应文档 5.2 节与验收用例 T10）：A < B 且 C 存在但 C 与 A 不一致（dA < dB && dC != dA）-> 强制转 E005 人工问题单！
            if (context.HasResolvedSingleB && context.MatchedB != null &&
                context.HasResolvedSingleC && context.MatchedC != null)
            {
                var cmpAB = DiameterNormalizer.Compare(a.Diameter, context.MatchedB.Diameter, settings.DiameterToleranceMm);
                var cmpAC = DiameterNormalizer.Compare(a.Diameter, context.MatchedC.Diameter, settings.DiameterToleranceMm);

                if (cmpAB == DiameterCompareOutcome.Less && cmpAC != DiameterCompareOutcome.Equal)
                {
                    return new ConflictResolutionOutcome
                    {
                        HasBlockingGate = true,
                        ErrorCode = MaintenanceRuleEngine.ErrorRuleConflictOrUncovered,
                        ObjectiveReason =
                            $"[{MaintenanceRuleEngine.ErrorRuleConflictOrUncovered} 三方管径冲突] {MaintenanceRuleEngine.FormatFactSummary(context)}：新版管径小于上版管径，且勘测管径与新版不一致，不满足 CASE-08 替代新增条件",
                        HelpSolution = "三方管径互不吻合，禁止自动更改或转移上版管线；请人工核实规划依据与现场勘测后，在右键菜单【指定维护方案】中选定入库方案",
                        EffectiveCandidates = candidates
                    };
                }
            }

            // 4. 特化规则收敛 1（T08 / CASE-08）：当同时满足 dA < dB && dA == dC 命中三方特化规则 CASE-08 时，移除二元子集规则 CASE-01 / CASE-09
            ReviewCaseCandidate case08 = candidates.FirstOrDefault(c => c.CaseId == "CASE-08");
            if (case08 != null)
            {
                candidates.RemoveAll(c => c.CaseId == "CASE-01" || c.CaseId == "CASE-09");
            }

            // 5. 等价动作归并 2（T01 + CASE-04）：当 A=现状 且 dA == dB && dA <= dC 时，CASE-01 与 CASE-04 产出的 CAD 动作完全等价（A->无调整，B.SJLY=1），归并为 CASE-01
            ReviewCaseCandidate case01 = candidates.FirstOrDefault(c => c.CaseId == "CASE-01");
            ReviewCaseCandidate case04 = candidates.FirstOrDefault(c => c.CaseId == "CASE-04");
            if (case01 != null && case04 != null &&
                string.Equals(case01.TargetPlanLayer, case04.TargetPlanLayer, StringComparison.OrdinalIgnoreCase) &&
                case01.Actions.Count == case04.Actions.Count)
            {
                candidates.Remove(case04);
            }

            // 6. 特殊未覆盖提示：A 为规划新建，C 存在且 dA > dC，同时无其他规则命中（提示未实施或未完全实施）
            if (candidates.Count == 0 &&
                a.PlanCategory == PlanPipeCategory.PlanNew &&
                context.HasResolvedSingleC && context.MatchedC != null &&
                DiameterNormalizer.Compare(a.Diameter, context.MatchedC.Diameter, settings.DiameterToleranceMm) == DiameterCompareOutcome.Greater)
            {
                return new ConflictResolutionOutcome
                {
                    HasBlockingGate = true,
                    ErrorCode = MaintenanceRuleEngine.ErrorRuleConflictOrUncovered,
                    ObjectiveReason =
                        $"[{MaintenanceRuleEngine.ErrorRuleConflictOrUncovered}] 新版规划新建管 [{a.Handle}]({a.Diameter.FormatDisplayText()}) 管径大于同路由勘测管线 [{context.MatchedC.Handle}]({context.MatchedC.Diameter.FormatDisplayText()})：规划未实施或未完全实施",
                    HelpSolution = "系统不自动将其改写为规划改建；请人工核实该新建管与现状勘测管关系，在右键菜单【指定维护方案】中选定入库方案",
                    EffectiveCandidates = candidates
                };
            }

            // 7. 无任何候选命中 -> E005
            if (candidates.Count == 0)
            {
                return new ConflictResolutionOutcome
                {
                    HasBlockingGate = true,
                    ErrorCode = MaintenanceRuleEngine.ErrorRuleConflictOrUncovered,
                    ObjectiveReason =
                        $"[{MaintenanceRuleEngine.ErrorRuleConflictOrUncovered}] {MaintenanceRuleEngine.FormatFactSummary(context)}，未命中九类标准规则",
                    HelpSolution = "点击行查看三方属性对比详情，可在右键菜单确认配对关系或通过【指定维护方案】选定入库方案",
                    EffectiveCandidates = candidates
                };
            }

            // 8. 仍存在 >= 2 条互斥候选（如 CASE-04 无调整 vs CASE-09 规划已实施，或 CASE-06 更新B vs CASE-02/03 需新增） -> E005 规则交叉！
            if (candidates.Count > 1)
            {
                string caseIds = string.Join(" / ", candidates.Select(c => c.CaseId));
                return new ConflictResolutionOutcome
                {
                    HasBlockingGate = true,
                    ErrorCode = MaintenanceRuleEngine.ErrorRuleConflictOrUncovered,
                    ObjectiveReason =
                        $"[{MaintenanceRuleEngine.ErrorRuleConflictOrUncovered} 规则交叉] {MaintenanceRuleEngine.FormatFactSummary(context)} 同时命中互斥规则 [{caseIds}]",
                    HelpSolution = "点击行查看各候选方案的图层与属性块变更预览，在右键菜单中人工唯一选定最终执行方案",
                    EffectiveCandidates = candidates
                };
            }

            // 9. 唯一无冲突胜出方案
            return new ConflictResolutionOutcome
            {
                HasBlockingGate = false,
                UniqueWinner = candidates[0],
                EffectiveCandidates = candidates
            };
        }

        private static RouteMatchContext CloneContextWithConfirmedNone(
            RouteMatchContext src,
            bool confirmNoB,
            bool confirmNoC)
        {
            return new RouteMatchContext
            {
                ReviewId = src.ReviewId,
                PlanA = src.PlanA,
                MatchedB = confirmNoB ? null : src.MatchedB,
                MatchModeB = confirmNoB ? MatchConfirmationMode.ConfirmedNoneExists : src.MatchModeB,
                MatchedC = confirmNoC ? null : src.MatchedC,
                MatchModeC = confirmNoC ? MatchConfirmationMode.ConfirmedNoneExists : src.MatchModeC,
                ConfirmSurveyAsOriginalPipeForExpand = src.ConfirmSurveyAsOriginalPipeForExpand
            };
        }
    }
}
