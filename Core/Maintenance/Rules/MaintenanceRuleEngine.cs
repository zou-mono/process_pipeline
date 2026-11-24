using System;
using System.Collections.Generic;
using System.Linq;
using process_pipeline.Core.Config;
using process_pipeline.Core.Maintenance.Domain;
using process_pipeline.Models;

namespace process_pipeline.Core.Maintenance.Rules
{
    /// <summary>
    /// 市政管线“一张图”动态维护核心规则评估引擎（零 CAD API 依赖，Stage 8 Commit 8.3 &amp; 8.4）。
    /// 
    /// 职责说明：
    /// 1. 前置阻断检查：来源角色合法性、规划状态映射校验、一对多/争用配对未决拦截（E002）、
    ///    单一圆管管径可比性校验（E001）、原 B 属性块唯一关联校验（E003）、目标 B 只读文件校验（E004）；
    /// 2. 逐条执行已注册的业务案例规则（Commit 8.3 先行挂载 CASE-01/02/03/09 勘测规则族，Commit 8.4 补齐 CASE-04~08 与冲突裁决 E005）；
    /// 3. 将评估结果直接映射至现有主界面统一的四态体系（Pending / ToRecheck / Ignored / Resolved），
    ///    并严格分离面向表格单元格的【客观事实描述】与面向悬停提示卡的软件帮助式【解决方案】。
    /// </summary>
    public class MaintenanceRuleEngine
    {
        public const string ErrorUncomparableDiameter = "E001";
        public const string ErrorMatchReviewRequired = "E002";
        public const string ErrorInvalidPreviousBlock = "E003";
        public const string ErrorReadOnlyTarget = "E004";
        public const string ErrorRuleConflictOrUncovered = "E005";

        private readonly List<IMaintenanceCaseRule> _rules;
        private readonly MaintenanceRuleSettings _settings;

        public MaintenanceRuleEngine(
            MaintenanceRuleSettings settings = null,
            IEnumerable<IMaintenanceCaseRule> customRules = null)
        {
            _settings = settings ?? CadConfig.Maintenance ?? new MaintenanceRuleSettings();
            _rules = customRules != null
                ? new List<IMaintenanceCaseRule>(customRules)
                : CreateDefaultRules();
        }

        public IReadOnlyList<IMaintenanceCaseRule> RegisteredRules => _rules;

        public static List<IMaintenanceCaseRule> CreateDefaultRules()
        {
            return new List<IMaintenanceCaseRule>
            {
                new Case01Rule(),
                new Case02Rule(),
                new Case03Rule(),
                new Case09Rule()
            };
        }

        /// <summary>
        /// 评估单条待维护规划管线 A 及其同路由上下文，输出推荐规则与四态状态（核查阶段绝不修改 CAD）。
        /// </summary>
        public RuleEvaluationResult Evaluate(RouteMatchContext context, string specialtyCode = null)
        {
            if (context == null || context.PlanA == null)
                throw new ArgumentNullException(nameof(context), "待核查规划管线上下文不能为空。");

            PipeFeature a = context.PlanA;
            if (a.Role != PipeSourceRole.PlanA)
            {
                return BuildPendingIssue(
                    context,
                    ErrorRuleConflictOrUncovered,
                    $"实体 [{a.Handle}] 来源角色为 [{a.Role}]，不属于待维护规划管线(A)，禁止自动执行规则",
                    "需人工核查数据来源登记是否正确，仅角色为 A 的最新规划管线可参与本轮维护");
            }

            SpecialtyMaintenanceProfile profile = _settings.GetSpecialtyProfile(specialtyCode);

            // 1. 校验配对歧义与多条 A 争用同一 B（E002）
            if (context.MatchModeB == MatchConfirmationMode.AmbiguousMultipleCandidates ||
                context.MatchModeC == MatchConfirmationMode.AmbiguousMultipleCandidates ||
                context.HasMultiPlanContentionOnB)
            {
                string reason = context.HasMultiPlanContentionOnB
                    ? $"多条规划管线争用同一上版管线 B[{context.MatchedB?.Handle}]"
                    : $"同路由存在一对多候选歧义（候选B={context.CandidatesB?.Count ?? 0}条，候选C={context.CandidatesC?.Count ?? 0}条）";
                return BuildPendingIssue(
                    context,
                    ErrorMatchReviewRequired,
                    $"[{ErrorMatchReviewRequired}] 规划管 [{a.Handle}] {reason}",
                    "点击行查看 A/B/C 候选高亮，在右键菜单中指定唯一同路由 B/C 对象或确认无对应对象");
            }

            // 2. 校验 A 及已关联 B / C 的管径是否为可比较的单一圆管毫米值（E001 / T11）
            if (a.Diameter == null || !a.Diameter.IsComparableCircular || !a.Diameter.WidthMm.HasValue)
            {
                string diag = a.Diameter?.DiagnosticMessage ?? "规划管径缺失或不可比";
                return BuildPendingIssue(
                    context,
                    ErrorUncomparableDiameter,
                    $"[{ErrorUncomparableDiameter}] 规划管 [{a.Handle}] 管径无法自动比较：{diag}",
                    "需人工核查和编辑（核实规划管径标注单位或非圆管断面规格，手工选定处置方式）");
            }

            if (context.HasResolvedSingleB && context.MatchedB != null)
            {
                if (context.MatchedB.Diameter == null || !context.MatchedB.Diameter.IsComparableCircular)
                {
                    return BuildPendingIssue(
                        context,
                        ErrorUncomparableDiameter,
                        $"[{ErrorUncomparableDiameter}] 同路由上版管 B[{context.MatchedB.Handle}] 管径无法比较：{context.MatchedB.Diameter?.DiagnosticMessage}",
                        "需人工核查和编辑（核对上版属性块 WIDTH/HEITH 字段规格后重新核查）");
                }
            }

            if (context.HasResolvedSingleC && context.MatchedC != null)
            {
                if (context.MatchedC.Diameter == null || !context.MatchedC.Diameter.IsComparableCircular)
                {
                    return BuildPendingIssue(
                        context,
                        ErrorUncomparableDiameter,
                        $"[{ErrorUncomparableDiameter}] 同路由勘测管 C[{context.MatchedC.Handle}] 规格无法按单圆管比较：{context.MatchedC.Diameter?.DiagnosticMessage}",
                        "需人工核查和编辑（矩形渠箱或特殊勘测断面不自动比大小，请人工核实后选择处置方案）");
                }
            }

            // 3. 校验 A 的规划状态映射合法性
            if (a.PlanCategory == PlanPipeCategory.Unknown)
            {
                return BuildPendingIssue(
                    context,
                    ErrorRuleConflictOrUncovered,
                    $"[{ErrorRuleConflictOrUncovered}] 规划管 [{a.Handle}](图层={a.LayerName}) 无法明确映射为现状/规划新建/规划改建",
                    "需人工核查和编辑（将管线移至标准规划图层或明确指定规划状态后再核查）");
            }

            // 4. 逐条评估已注册的 CASE 规则
            var matchedCandidates = new List<ReviewCaseCandidate>();
            foreach (IMaintenanceCaseRule rule in _rules)
            {
                ReviewCaseCandidate cand = rule.Evaluate(context, _settings, profile);
                if (cand != null)
                {
                    matchedCandidates.Add(cand);
                }
            }

            // 5. 检查涉及修改 B 的候选是否受到 B 缺属性块（E003 / T13）或只读文件（E004）阻断
            bool anyActionTouchesB = matchedCandidates.Any(c =>
                c.Actions.Any(act => act.TargetRole == PipeSourceRole.PreviousB)) ||
                (context.HasResolvedSingleB && context.MatchedB != null &&
                 DiameterNormalizer.Compare(a.Diameter, context.MatchedB.Diameter, _settings.DiameterToleranceMm) != DiameterCompareOutcome.Uncomparable);

            if (context.HasResolvedSingleB && context.MatchedB != null && anyActionTouchesB)
            {
                if (!context.MatchedB.HasValidUniqueAttributeLink)
                {
                    return BuildPendingIssue(
                        context,
                        ErrorInvalidPreviousBlock,
                        $"[{ErrorInvalidPreviousBlock}] 同路由上版管 B[{context.MatchedB.Handle}] 缺失唯一关联属性块或关联异常",
                        "禁止仅修改图层或重复创建块充当 B 原块；请先修复上版 B 的图属 Group/XData 关联后再执行",
                        matchedCandidates);
                }

                if (context.MatchedB.IsReadOnlyTarget)
                {
                    return BuildPendingIssue(
                        context,
                        ErrorReadOnlyTarget,
                        $"[{ErrorReadOnlyTarget}] 同路由上版管 B[{context.MatchedB.Handle}] 所在数据源处于只读状态，无法写回修改",
                        "请解除上版数据 DWG 文件的只读属性或切换至可写副本后再执行维护操作",
                        matchedCandidates);
                }
            }

            // 6. 特殊人工核查分支：A 为“规划新建”且已确认 C 但 dA > dC（文档 CASE-03 核查重点：提示未实施或未完全实施，不自动写成改建）
            if (matchedCandidates.Count == 0 &&
                a.PlanCategory == PlanPipeCategory.PlanNew &&
                context.HasResolvedSingleC && context.MatchedC != null &&
                DiameterNormalizer.Compare(a.Diameter, context.MatchedC.Diameter, _settings.DiameterToleranceMm) == DiameterCompareOutcome.Greater)
            {
                return BuildPendingIssue(
                    context,
                    ErrorRuleConflictOrUncovered,
                    $"[{ErrorRuleConflictOrUncovered}] 规划新建管 A[{a.Handle}]({a.Diameter.FormatDisplayText()}) > 同路由勘测 C[{context.MatchedC.Handle}]({context.MatchedC.Diameter.FormatDisplayText()})：规划未实施或未完全实施",
                    "系统不自动将其改写为规划改建；请人工核实该新建管与现状勘测管关系，手工选择是否按需新增入库");
            }

            // 7. 未命中任何规则或存在多规则互斥冲突
            if (matchedCandidates.Count == 0)
            {
                string summaryFact = FormatFactSummary(context);
                return BuildPendingIssue(
                    context,
                    ErrorRuleConflictOrUncovered,
                    $"[{ErrorRuleConflictOrUncovered}] {summaryFact}，未命中自动推荐规则或需人工确认无对应对象",
                    "点击行查看三方对比详情，确认同路由对应关系或人工指定最终处置方案");
            }

            if (matchedCandidates.Count > 1 && AreCandidatesConflicting(matchedCandidates))
            {
                string caseList = string.Join(" / ", matchedCandidates.Select(c => c.CaseId));
                return BuildPendingIssue(
                    context,
                    ErrorRuleConflictOrUncovered,
                    $"[{ErrorRuleConflictOrUncovered} 规则交叉] {FormatFactSummary(context)} 同时触发 [{caseList}]",
                    "点击行对比各候选方案变更预览，在右键菜单中人工唯一选定最终执行的 CASE 方案",
                    matchedCandidates);
            }

            // 8. 唯一命中无冲突推荐方案 -> 归入【待复核 (ToRecheck)】等待人工一键确认执行
            ReviewCaseCandidate primary = matchedCandidates[0];
            string warnSuffix = primary.Warnings.Count > 0
                ? $"（注意：{string.Join("；", primary.Warnings)}）"
                : string.Empty;

            string confirmNote = primary.RequiresSecondaryConfirmation
                ? "执行时需二次确认旧 B 转层操作"
                : "右键可一键确认并同步更新 A/B 图纸";

            return new RuleEvaluationResult
            {
                ReviewId = context.ReviewId,
                PlanA = a,
                MatchContext = context,
                RecommendedStatus = IssueReviewStatus.ToRecheck,
                ErrorCode = string.Empty,
                PrimaryRecommendation = primary,
                Candidates = matchedCandidates,
                ObjectiveDescription = $"[{primary.CaseId} 推荐->{primary.PlanResultCategory}] {FormatFactSummary(context)}{warnSuffix}",
                HelpSolution = $"推荐执行 {primary.FormatActionPreview()}；点击行可查看三方高亮对比，{confirmNote}"
            };
        }

        public static bool AreCandidatesConflicting(IReadOnlyList<ReviewCaseCandidate> candidates)
        {
            if (candidates == null || candidates.Count <= 1)
                return false;

            string firstLayer = candidates[0].TargetPlanLayer;
            string firstCat = candidates[0].PlanResultCategory;

            for (int i = 1; i < candidates.Count; i++)
            {
                if (!string.Equals(candidates[i].TargetPlanLayer, firstLayer, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(candidates[i].PlanResultCategory, firstCat, StringComparison.OrdinalIgnoreCase) ||
                    candidates[i].Actions.Count != candidates[0].Actions.Count)
                {
                    return true;
                }
            }

            return true;
        }

        public static string FormatFactSummary(RouteMatchContext ctx)
        {
            PipeFeature a = ctx.PlanA;
            string catText = a.PlanCategory == PlanPipeCategory.Existing
                ? "现状"
                : (a.PlanCategory == PlanPipeCategory.PlanNew ? "规划新建" : "规划改建");
            string bPart = ctx.HasResolvedSingleB && ctx.MatchedB != null
                ? $"B[{ctx.MatchedB.Handle}]={ctx.MatchedB.Diameter?.FormatDisplayText()}"
                : (ctx.IsConfirmedNoB ? "B=确认无" : "B=未配对");
            string cPart = ctx.HasResolvedSingleC && ctx.MatchedC != null
                ? $"C[{ctx.MatchedC.Handle}]={ctx.MatchedC.Diameter?.FormatDisplayText()}"
                : (ctx.IsConfirmedNoC ? "C=确认无" : "C=未配对");

            return $"A[{a.Handle}]({catText} {a.Diameter?.FormatDisplayText()}) | {bPart} | {cPart}";
        }

        private static RuleEvaluationResult BuildPendingIssue(
            RouteMatchContext context,
            string errorCode,
            string objectiveDesc,
            string helpSolution,
            List<ReviewCaseCandidate> candidates = null)
        {
            return new RuleEvaluationResult
            {
                ReviewId = context.ReviewId,
                PlanA = context.PlanA,
                MatchContext = context,
                RecommendedStatus = IssueReviewStatus.Pending,
                ErrorCode = errorCode ?? string.Empty,
                PrimaryRecommendation = null,
                Candidates = candidates ?? new List<ReviewCaseCandidate>(),
                ObjectiveDescription = objectiveDesc,
                HelpSolution = helpSolution
            };
        }
    }
}
