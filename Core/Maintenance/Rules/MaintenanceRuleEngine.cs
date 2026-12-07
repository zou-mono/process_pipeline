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
                new Case04Rule(),
                new Case05Rule(),
                new Case06Rule(),
                new Case07Rule(),
                new Case08Rule(),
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
                    $"管线 [{a.Handle}] 来源角色为 [{a.Role}]，不属于待维护新版管线，禁止自动执行规则",
                    "需人工核查数据来源登记是否正确，仅新版数据管线可参与本轮维护");
            }

            SpecialtyMaintenanceProfile profile = _settings.GetSpecialtyProfile(specialtyCode);

            // 1. 校验已修复管线上版管线占用锁、配对歧义与多条新版管线争用同一上版管线（E002）
            if (context.IsBClaimedByResolvedPlan)
            {
                string lockedBHandle = context.MatchedB?.Handle ?? context.CandidatesB?.FirstOrDefault()?.Handle ?? string.Empty;
                return BuildPendingIssue(
                    context,
                    ErrorMatchReviewRequired,
                    $"[{ErrorMatchReviewRequired}] 新版管线 [{a.Handle}] 匹配的上版管线 [{lockedBHandle}] 已被已修复的新版管线 [{context.ClaimedByResolvedPlanHandleOnB}] 关联处置，禁止重复覆盖",
                    $"点击行查看关联高亮；若本管线确不对应上版管线，可在右键菜单点击【确认无对应上版管线】，或先撤销新版管线 [{context.ClaimedByResolvedPlanHandleOnB}] 的维护操作后重新配对");
            }

            if (context.MatchModeB == MatchConfirmationMode.AmbiguousMultipleCandidates ||
                context.MatchModeC == MatchConfirmationMode.AmbiguousMultipleCandidates ||
                context.HasMultiPlanContentionOnB)
            {
                string reason = context.HasMultiPlanContentionOnB
                    ? $"多条新版管线争用同一上版管线 [{context.MatchedB?.Handle}]"
                    : $"同路由存在一对多候选歧义（候选上版={context.CandidatesB?.Count ?? 0}条，候选勘测={context.CandidatesC?.Count ?? 0}条）";
                return BuildPendingIssue(
                    context,
                    ErrorMatchReviewRequired,
                    $"[{ErrorMatchReviewRequired}] 新版管线 [{a.Handle}] {reason}",
                    "点击行查看新版/上版/勘测候选高亮，在右键菜单中指定唯一同路由上版/勘测管线，或确认无对应管线");
            }

            // 2. 校验新版及已关联上版/勘测管线的管径是否为可比较的单一圆管毫米值（E001 / T11）
            if (a.Diameter == null || !a.Diameter.IsComparableCircular || !a.Diameter.WidthMm.HasValue)
            {
                string diag = a.Diameter?.DiagnosticMessage ?? "新版管径缺失或不可比";
                return BuildPendingIssue(
                    context,
                    ErrorUncomparableDiameter,
                    $"[{ErrorUncomparableDiameter}] 新版管线 [{a.Handle}] 管径无法自动比较：{diag}",
                    "需人工核实规格（矩形渠箱等非圆管可右键【指定维护方案】直接选定入库方式；若为缺标或不规范标注请先关联/修正文字标注）");
            }

            if (context.HasResolvedSingleB && context.MatchedB != null)
            {
                if (context.MatchedB.Diameter == null || !context.MatchedB.Diameter.IsComparableCircular)
                {
                    return BuildPendingIssue(
                        context,
                        ErrorUncomparableDiameter,
                        $"[{ErrorUncomparableDiameter}] 同路由上版管线 [{context.MatchedB.Handle}] 管径无法自动比较：{context.MatchedB.Diameter?.DiagnosticMessage}",
                        "矩形渠箱或特殊断面不自动比大小；可在右键菜单【指定维护方案】中选定入库方式，或核对上版 ws 属性块管径 (WIDTH)/断面高度 (HEITH) 后重新核查");
                }
            }

            if (context.HasResolvedSingleC && context.MatchedC != null)
            {
                if (context.MatchedC.Diameter == null || !context.MatchedC.Diameter.IsComparableCircular)
                {
                    return BuildPendingIssue(
                        context,
                        ErrorUncomparableDiameter,
                        $"[{ErrorUncomparableDiameter}] 同路由勘测管线 [{context.MatchedC.Handle}] 规格无法按单圆管比较：{context.MatchedC.Diameter?.DiagnosticMessage}",
                        "矩形渠箱或特殊勘测断面不自动比大小；请在右键菜单【指定维护方案】中人工核实后选定入库方案");
                }
            }

            // 3. 校验新版管线的规划状态映射合法性
            if (a.PlanCategory == PlanPipeCategory.Unknown)
            {
                return BuildPendingIssue(
                    context,
                    ErrorRuleConflictOrUncovered,
                    $"[{ErrorRuleConflictOrUncovered}] 新版管线 [{a.Handle}](图层={a.LayerName}) 无法明确映射为现状/规划新建/规划改建",
                    "请右键将管线移入标准规划图层或明确指定规划状态后再核查");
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
                        $"[{ErrorInvalidPreviousBlock}] 同路由上版管线 [{context.MatchedB.Handle}] 缺失唯一关联 ws 属性块或关联异常",
                        "禁止仅修改图层或重复创建属性块；请先打开上版数据修复该管线的图属 Group/XData 关联后再执行",
                        matchedCandidates);
                }

                if (context.MatchedB.IsReadOnlyTarget)
                {
                    return BuildPendingIssue(
                        context,
                        ErrorReadOnlyTarget,
                        $"[{ErrorReadOnlyTarget}] 同路由上版管线 [{context.MatchedB.Handle}] 所在上版数据文件处于只读状态，无法写回修改",
                        "请解除上版数据 DWG 文件的只读属性或切换至可写副本后再执行维护操作",
                        matchedCandidates);
                }
            }

            // 6. 交由 RuleConflictDetector 执行未确认“无对应B/C”门禁（E002）、三方特化归并（CASE-08）及规则交叉冲突裁决（E005 / T10）
            ConflictResolutionOutcome resolution = RuleConflictDetector.Analyze(
                context,
                matchedCandidates,
                _settings,
                profile);

            if (resolution.HasBlockingGate || resolution.UniqueWinner == null)
            {
                return BuildPendingIssue(
                    context,
                    resolution.ErrorCode,
                    resolution.ObjectiveReason,
                    resolution.HelpSolution,
                    resolution.EffectiveCandidates);
            }

            // 7. 唯一命中无冲突推荐方案 -> 归入【待复核 (ToRecheck)】等待人工一键确认执行
            ReviewCaseCandidate primary = resolution.UniqueWinner;
            string warnSuffix = primary.Warnings.Count > 0
                ? $"（注意：{string.Join("；", primary.Warnings)}）"
                : string.Empty;

            string confirmNote = primary.RequiresSecondaryConfirmation
                ? "执行时需二次确认上版管线转层操作"
                : "右键可一键确认并同步更新新版与上版图纸";

            return new RuleEvaluationResult
            {
                ReviewId = context.ReviewId,
                PlanA = a,
                MatchContext = context,
                RecommendedStatus = IssueReviewStatus.ToRecheck,
                ErrorCode = string.Empty,
                PrimaryRecommendation = primary,
                Candidates = resolution.EffectiveCandidates,
                ObjectiveDescription = $"[{primary.CaseId} 推荐->{primary.PlanResultCategory}] {FormatFactSummary(context)}{warnSuffix}",
                HelpSolution = $"推荐执行 {primary.FormatActionPreview()}；点击行可查看三方高亮对比，{confirmNote}"
            };
        }

        /// <summary>
        /// 为无法自动比大小的 E001（如矩形渠箱 3000x3000）或零候选/三方冲突 E005 记录构建可供人工右键选定的合法处置方案清单（BUG-23）。
        /// 严格遵守红线：绝不生成修改只读勘测管 C 的动作；仅在同路由上版 B 具备唯一合法属性块且非只读时才提供涉及修改 B 的方案。
        /// </summary>
        public List<ReviewCaseCandidate> BuildManualOverrideCandidates(RouteMatchContext context, string specialtyCode = null)
        {
            var result = new List<ReviewCaseCandidate>();
            PipeFeature a = context?.PlanA;
            if (a == null || a.PlanCategory == PlanPipeCategory.Unknown)
                return result;

            double? aWidth = a.Diameter?.WidthMm ?? a.Diameter?.RawWidth;
            double aHeight = (a.Diameter?.RawHeight ?? 0.0) > 1e-3 ? a.Diameter.RawHeight.Value : 0.0;
            if (!aWidth.HasValue || aWidth.Value <= 1e-3)
                return result;

            SpecialtyMaintenanceProfile profile = _settings.GetSpecialtyProfile(specialtyCode);
            string ghztChinese = PipeFeature.MapCategoryToGhztChinese(a.PlanCategory, _settings.GhztValues);
            if (string.IsNullOrWhiteSpace(ghztChinese))
                return result;

            bool hasB = context.HasResolvedSingleB && context.MatchedB != null;
            bool canModifyB = hasB && context.MatchedB.HasValidUniqueAttributeLink && !context.MatchedB.IsReadOnlyTarget;
            bool hasC = context.HasResolvedSingleC && context.MatchedC != null;
            double oldBWidth = context.MatchedB?.Diameter?.WidthMm ?? context.MatchedB?.Diameter?.RawWidth ?? 0.0;

            // 1. 无调整（新版管线移入已核实无调整图层；若存在可写上版管线则同步标记无调整）
            if (canModifyB)
            {
                var c04 = new ReviewCaseCandidate
                {
                    CaseId = "CASE-04",
                    CaseTitle = "归为【无调整】— 移入无调整图层，并标记上版管线无调整",
                    PlanResultCategory = "无调整",
                    TargetPlanLayer = profile.ResultNoChangeLayer
                };
                c04.Actions.Add(MaintenanceRuleHelper.CreateMovePlanAAction(a, profile.ResultNoChangeLayer, "无调整"));
                c04.Actions.Add(MaintenanceRuleHelper.CreateUpdateBBlockAction(
                    context.MatchedB,
                    oldBWidth > 1e-3 ? oldBWidth : aWidth.Value,
                    _settings.SjlyCodes.NoChange));
                result.Add(c04);
            }
            else
            {
                var c01 = new ReviewCaseCandidate
                {
                    CaseId = "CASE-01",
                    CaseTitle = "归为【无调整】— 移入无调整图层（不新建属性块）",
                    PlanResultCategory = "无调整",
                    TargetPlanLayer = profile.ResultNoChangeLayer
                };
                c01.Actions.Add(MaintenanceRuleHelper.CreateMovePlanAAction(a, profile.ResultNoChangeLayer, "无调整"));
                result.Add(c01);
            }

            // 2. 需新增（新版管线移入已核实需新增图层并生成关联属性块，按规划类别匹配 CASE-02 / CASE-03 / CASE-05）
            string addCaseId;
            string addTitle;
            string addGhzt;
            if (a.PlanCategory == PlanPipeCategory.Existing && hasC)
            {
                addCaseId = "CASE-02";
                addTitle = "归为【需新增】— 移入需新增图层并生成待补测现状管属性块";
                addGhzt = _settings.GhztValues.PendingExisting;
            }
            else if (a.PlanCategory == PlanPipeCategory.PlanExpand && hasC)
            {
                addCaseId = "CASE-03";
                addTitle = "归为【需新增】— 移入需新增图层并生成规划改建属性块";
                addGhzt = _settings.GhztValues.PlanExpand;
            }
            else
            {
                addCaseId = "CASE-05";
                addTitle = $"归为【需新增】— 移入需新增图层并生成{ghztChinese}属性块";
                addGhzt = ghztChinese;
            }

            var addCand = new ReviewCaseCandidate
            {
                CaseId = addCaseId,
                CaseTitle = addTitle,
                PlanResultCategory = "需新增",
                TargetPlanLayer = profile.ResultNewlyAddedLayer
            };
            addCand.Actions.Add(MaintenanceRuleHelper.CreateMovePlanAAction(a, profile.ResultNewlyAddedLayer, "需新增"));
            addCand.Actions.Add(MaintenanceRuleHelper.CreateNewPlanABlockAction(
                a,
                homologousB: hasB ? context.MatchedB : null,
                profile: profile,
                widthMm: aWidth.Value,
                yWidthMm: null,
                ghztChinese: addGhzt,
                sjlyNumericCode: _settings.SjlyCodes.NewlyAdded,
                heightMm: aHeight));
            result.Add(addCand);

            // 3. 规划已实施（存在勘测管且新版管线为规划新建/改建）
            if (hasC && (a.PlanCategory == PlanPipeCategory.PlanNew || a.PlanCategory == PlanPipeCategory.PlanExpand))
            {
                var c09 = new ReviewCaseCandidate
                {
                    CaseId = "CASE-09",
                    CaseTitle = "归为【规划已实施】— 移入规划已实施图层（不新建属性块）",
                    PlanResultCategory = "规划已实施",
                    TargetPlanLayer = profile.ResultImplementedLayer
                };
                c09.Actions.Add(MaintenanceRuleHelper.CreateImplementedAction(a, profile.ResultImplementedLayer));
                result.Add(c09);
            }

            // 4. 有调整：更新上版管线管径（仅在存在可写上版管且新版为单圆管时提供）
            if (canModifyB && a.Diameter != null && a.Diameter.IsComparableCircular && a.Diameter.WidthMm.HasValue)
            {
                var c06 = new ReviewCaseCandidate
                {
                    CaseId = "CASE-06",
                    CaseTitle = "归为【有调整】— 移入有调整图层，用新版管径更新上版管线",
                    PlanResultCategory = "有调整",
                    TargetPlanLayer = profile.ResultAdjustedLayer
                };
                c06.Actions.Add(MaintenanceRuleHelper.CreateMovePlanAAction(a, profile.ResultAdjustedLayer, "有调整"));
                c06.Actions.Add(MaintenanceRuleHelper.CreateUpdateBBlockAction(
                    context.MatchedB,
                    a.Diameter.WidthMm.Value,
                    _settings.SjlyCodes.Adjusted));
                result.Add(c06);
            }

            // 5. 有调整：上版旧管转待补测现状管（存在可写上版管，需二次确认）
            if (canModifyB)
            {
                var c07 = new ReviewCaseCandidate
                {
                    CaseId = "CASE-07",
                    CaseTitle = "归为【有调整】— 移入有调整图层并生成属性块，上版旧管转待补测",
                    PlanResultCategory = "有调整",
                    TargetPlanLayer = profile.ResultAdjustedLayer,
                    RequiresSecondaryConfirmation = true
                };
                c07.Actions.Add(MaintenanceRuleHelper.CreateMovePlanAAction(a, profile.ResultAdjustedLayer, "有调整"));
                c07.Actions.Add(MaintenanceRuleHelper.CreateNewPlanABlockAction(
                    a,
                    homologousB: context.MatchedB,
                    profile: profile,
                    widthMm: aWidth.Value,
                    yWidthMm: null,
                    ghztChinese: ghztChinese,
                    sjlyNumericCode: _settings.SjlyCodes.Adjusted,
                    heightMm: aHeight));
                c07.Actions.Add(new MaintenanceActionItem
                {
                    Kind = MaintenanceActionKind.MovePreviousBToPendingSurvey,
                    ActionCode = MaintenanceActionItem.ToActionCode(MaintenanceActionKind.MovePreviousBToPendingSurvey),
                    TargetRole = PipeSourceRole.PreviousB,
                    TargetHandle = context.MatchedB.Handle,
                    TargetLayer = profile.PreviousPendingSurveyLayer,
                    AttributeUpdates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["_PRESERVE_WIDTH"] = $"{oldBWidth:0}"
                    },
                    SummaryText = $"将上版管线 [{context.MatchedB.Handle}] 及关联属性块 [{context.MatchedB.AttributeBlockHandle}] 转入 [{profile.PreviousPendingSurveyLayer}]（保留原管径 WIDTH={oldBWidth:0} 不覆盖）"
                });
                result.Add(c07);
            }

            // 6. 替代新增：上版旧管转删除标记（存在可写上版管且存在勘测管，需二次确认）
            if (canModifyB && hasC)
            {
                var c08 = new ReviewCaseCandidate
                {
                    CaseId = "CASE-08",
                    CaseTitle = "归为【替代新增】— 移入需新增图层并生成属性块，上版旧管转删除标记",
                    PlanResultCategory = "需新增",
                    TargetPlanLayer = profile.ResultNewlyAddedLayer,
                    RequiresSecondaryConfirmation = true
                };
                c08.Actions.Add(MaintenanceRuleHelper.CreateMovePlanAAction(a, profile.ResultNewlyAddedLayer, "需新增"));
                c08.Actions.Add(MaintenanceRuleHelper.CreateNewPlanABlockAction(
                    a,
                    homologousB: context.MatchedB,
                    profile: profile,
                    widthMm: aWidth.Value,
                    yWidthMm: null,
                    ghztChinese: ghztChinese,
                    sjlyNumericCode: _settings.SjlyCodes.NewlyAdded,
                    heightMm: aHeight));
                c08.Actions.Add(new MaintenanceActionItem
                {
                    Kind = MaintenanceActionKind.MovePreviousBToDeletedMark,
                    ActionCode = MaintenanceActionItem.ToActionCode(MaintenanceActionKind.MovePreviousBToDeletedMark),
                    TargetRole = PipeSourceRole.PreviousB,
                    TargetHandle = context.MatchedB.Handle,
                    TargetLayer = profile.PreviousDeletedMarkLayer,
                    AttributeUpdates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["_OLD_WIDTH"] = $"{oldBWidth:0}"
                    },
                    SummaryText = $"将上版管线 [{context.MatchedB.Handle}](DN{oldBWidth:0}) 及关联属性块 [{context.MatchedB.AttributeBlockHandle}] 转入 [{profile.PreviousDeletedMarkLayer}]（严禁物理删图）"
                });
                result.Add(c08);
            }

            return result;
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
            bool isInheritedFromB = a.Attributes != null &&
                a.Attributes.TryGetValue("DIAMETER_SOURCE", out string dSrc) &&
                string.Equals(dSrc, "INHERITED_B", StringComparison.OrdinalIgnoreCase);
            string aDiamText = isInheritedFromB
                ? $"继承上版:{a.Diameter?.FormatDisplayText()}"
                : $"{a.Diameter?.FormatDisplayText()}";
            string bPart = ctx.HasResolvedSingleB && ctx.MatchedB != null
                ? $"上版[{ctx.MatchedB.Handle}]={ctx.MatchedB.Diameter?.FormatDisplayText()}"
                : (ctx.IsConfirmedNoB ? "上版=确认无" : "上版=未配对");
            string cPart = ctx.HasResolvedSingleC && ctx.MatchedC != null
                ? $"勘测[{ctx.MatchedC.Handle}]={ctx.MatchedC.Diameter?.FormatDisplayText()}"
                : (ctx.IsConfirmedNoC ? "勘测=确认无" : "勘测=未配对");

            return $"新版[{a.Handle}]({catText} {aDiamText}) | {bPart} | {cPart}";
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
