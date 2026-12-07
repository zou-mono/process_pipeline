using System;
using System.Collections.Generic;
using process_pipeline.Core.Config;
using process_pipeline.Core.Maintenance.Domain;

namespace process_pipeline.Core.Maintenance.Rules
{
    /// <summary>
    /// CASE-04：同路由存在上版 B，且 A 与 B 管径一致（dA == dB）。
    /// - 不因坡度、标高、流向等其他属性不同产生“有调整”标记；
    /// - A -> 0污水-已核实无调整（不新增属性块）；
    /// - 原 B 线路和 WIDTH 保持不变，仅将原关联属性块 SJLY 记为 "1"。
    /// </summary>
    public sealed class Case04Rule : IMaintenanceCaseRule
    {
        public string CaseId => "CASE-04";
        public string CaseTitle => "新版与上版管径一致（无调整）";

        public ReviewCaseCandidate Evaluate(
            RouteMatchContext context,
            MaintenanceRuleSettings settings,
            SpecialtyMaintenanceProfile profile)
        {
            PipeFeature a = context?.PlanA;
            if (a == null || !context.HasResolvedSingleB || context.MatchedB == null)
                return null;

            var cmpAB = DiameterNormalizer.Compare(a.Diameter, context.MatchedB.Diameter, settings.DiameterToleranceMm);
            if (cmpAB != DiameterCompareOutcome.Equal)
                return null;

            var candidate = new ReviewCaseCandidate
            {
                CaseId = CaseId,
                CaseTitle = CaseTitle,
                PlanResultCategory = "无调整",
                TargetPlanLayer = profile.ResultNoChangeLayer
            };

            candidate.Actions.Add(MaintenanceRuleHelper.CreateMovePlanAAction(a, profile.ResultNoChangeLayer, "无调整"));
            candidate.Actions.Add(MaintenanceRuleHelper.CreateUpdateBBlockAction(
                context.MatchedB,
                context.MatchedB.Diameter.WidthMm.Value,
                settings.SjlyCodes.NoChange));

            return candidate;
        }
    }

    /// <summary>
    /// CASE-05：只有 A，业务人员已明确确认 B 不存在且 C 不存在。
    /// - A -> 0污水-已核实需新增；
    /// - 为 A 新建关联属性块：WIDTH=dA，GHZT 按 A 规划状态写入中文（规划新建/规划改建/待补测现状管），SJLY="3"。
    /// - 注意：“算法未搜索到”不足以直接执行，必须满足 IsConfirmedNoB &amp;&amp; IsConfirmedNoC。
    /// </summary>
    public sealed class Case05Rule : IMaintenanceCaseRule
    {
        public string CaseId => "CASE-05";
        public string CaseTitle => "仅存在新版管线（已确认无对应上版与勘测管线，需新增）";

        public ReviewCaseCandidate Evaluate(
            RouteMatchContext context,
            MaintenanceRuleSettings settings,
            SpecialtyMaintenanceProfile profile)
        {
            PipeFeature a = context?.PlanA;
            if (a == null)
                return null;

            if (!context.IsConfirmedNoB || !context.IsConfirmedNoC)
                return null;

            string ghztChinese = PipeFeature.MapCategoryToGhztChinese(a.PlanCategory, settings.GhztValues);
            if (string.IsNullOrWhiteSpace(ghztChinese))
                return null;

            var candidate = new ReviewCaseCandidate
            {
                CaseId = CaseId,
                CaseTitle = CaseTitle,
                PlanResultCategory = "需新增",
                TargetPlanLayer = profile.ResultNewlyAddedLayer
            };

            candidate.Actions.Add(MaintenanceRuleHelper.CreateMovePlanAAction(a, profile.ResultNewlyAddedLayer, "需新增"));
            candidate.Actions.Add(MaintenanceRuleHelper.CreateNewPlanABlockAction(
                a,
                homologousB: null,
                profile: profile,
                widthMm: a.Diameter.WidthMm.Value,
                yWidthMm: null,
                ghztChinese: ghztChinese,
                sjlyNumericCode: settings.SjlyCodes.NewlyAdded));

            return candidate;
        }
    }

    /// <summary>
    /// CASE-06：同路由存在上版 B，且 A 管径大于 B（dA &gt; dB），采用 A 管径更新 B。
    /// - A -> 0污水-已核实有调整；
    /// - 修改 B 原关联属性块 WIDTH=dA，SJLY="2"，记录旧值 dB，不改变 B 几何与 Handle。
    /// </summary>
    public sealed class Case06Rule : IMaintenanceCaseRule
    {
        public string CaseId => "CASE-06";
        public string CaseTitle => "新版管径大于上版管径（有调整，更新上版管径）";

        public ReviewCaseCandidate Evaluate(
            RouteMatchContext context,
            MaintenanceRuleSettings settings,
            SpecialtyMaintenanceProfile profile)
        {
            PipeFeature a = context?.PlanA;
            if (a == null || !context.HasResolvedSingleB || context.MatchedB == null)
                return null;

            var cmpAB = DiameterNormalizer.Compare(a.Diameter, context.MatchedB.Diameter, settings.DiameterToleranceMm);
            if (cmpAB != DiameterCompareOutcome.Greater)
                return null;

            var candidate = new ReviewCaseCandidate
            {
                CaseId = CaseId,
                CaseTitle = CaseTitle,
                PlanResultCategory = "有调整",
                TargetPlanLayer = profile.ResultAdjustedLayer
            };

            candidate.Actions.Add(MaintenanceRuleHelper.CreateMovePlanAAction(a, profile.ResultAdjustedLayer, "有调整"));
            candidate.Actions.Add(MaintenanceRuleHelper.CreateUpdateBBlockAction(
                context.MatchedB,
                a.Diameter.WidthMm.Value,
                settings.SjlyCodes.Adjusted));

            return candidate;
        }
    }

    /// <summary>
    /// CASE-07：同路由存在上版 B，A 管径小于 B（dA &lt; dB），且人工确认勘测 C 不存在：保留旧 B 待补测。
    /// - A -> 0污水-已核实有调整，保留 A 原管径并创建关联属性块（WIDTH=dA，SJLY="2"）；
    /// - 旧 B 及其原关联属性块转入 0污水-待补测现状管，保留旧 B.WIDTH=dB 原值不静默覆盖；
    /// - 执行前需二次确认旧 B 转待补测层操作。
    /// </summary>
    public sealed class Case07Rule : IMaintenanceCaseRule
    {
        public string CaseId => "CASE-07";
        public string CaseTitle => "新版管径小于上版且无勘测管线（有调整，上版管转待补测）";

        public ReviewCaseCandidate Evaluate(
            RouteMatchContext context,
            MaintenanceRuleSettings settings,
            SpecialtyMaintenanceProfile profile)
        {
            PipeFeature a = context?.PlanA;
            if (a == null || !context.HasResolvedSingleB || context.MatchedB == null)
                return null;

            if (!context.IsConfirmedNoC)
                return null;

            var cmpAB = DiameterNormalizer.Compare(a.Diameter, context.MatchedB.Diameter, settings.DiameterToleranceMm);
            if (cmpAB != DiameterCompareOutcome.Less)
                return null;

            string ghztChinese = PipeFeature.MapCategoryToGhztChinese(a.PlanCategory, settings.GhztValues);
            double oldBWidth = context.MatchedB.Diameter.WidthMm ?? 0;

            var candidate = new ReviewCaseCandidate
            {
                CaseId = CaseId,
                CaseTitle = CaseTitle,
                PlanResultCategory = "有调整",
                TargetPlanLayer = profile.ResultAdjustedLayer,
                RequiresSecondaryConfirmation = true
            };

            candidate.Actions.Add(MaintenanceRuleHelper.CreateMovePlanAAction(a, profile.ResultAdjustedLayer, "有调整"));
            candidate.Actions.Add(MaintenanceRuleHelper.CreateNewPlanABlockAction(
                a,
                homologousB: context.MatchedB,
                profile: profile,
                widthMm: a.Diameter.WidthMm.Value,
                yWidthMm: null,
                ghztChinese: ghztChinese,
                sjlyNumericCode: settings.SjlyCodes.Adjusted));

            candidate.Actions.Add(new MaintenanceActionItem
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

            candidate.Warnings.Add("缺少同路由勘测管线证据，上版管线转入待补测图层留待现场核实");
            return candidate;
        }
    }

    /// <summary>
    /// CASE-08：同路由同时存在 B 与 C，A 管径小于 B（dA &lt; dB）且 A 与勘测 C 相等（dA == dC）：旧 B 删除标记，A 替代新增。
    /// - A -> 0污水-已核实需新增，为 A 创建新关联属性块（WIDTH=dA, GHZT 沿用 A 中文状态, SJLY="3"，严禁复用已转删除的旧块）；
    /// - 旧 B 及其原关联属性块同步转入 0污水-已入库管线删除（保留旧实体及属性供审计，严禁物理删除）；
    /// - C 只读不变；执行前强制要求二次确认。
    /// </summary>
    public sealed class Case08Rule : IMaintenanceCaseRule
    {
        public string CaseId => "CASE-08";
        public string CaseTitle => "新版管径小于上版且与勘测一致（替代新增，上版管转删除标记）";

        public ReviewCaseCandidate Evaluate(
            RouteMatchContext context,
            MaintenanceRuleSettings settings,
            SpecialtyMaintenanceProfile profile)
        {
            PipeFeature a = context?.PlanA;
            if (a == null ||
                !context.HasResolvedSingleB || context.MatchedB == null ||
                !context.HasResolvedSingleC || context.MatchedC == null)
            {
                return null;
            }

            var cmpAB = DiameterNormalizer.Compare(a.Diameter, context.MatchedB.Diameter, settings.DiameterToleranceMm);
            var cmpAC = DiameterNormalizer.Compare(a.Diameter, context.MatchedC.Diameter, settings.DiameterToleranceMm);

            if (cmpAB != DiameterCompareOutcome.Less || cmpAC != DiameterCompareOutcome.Equal)
                return null;

            string ghztChinese = PipeFeature.MapCategoryToGhztChinese(a.PlanCategory, settings.GhztValues);
            double oldBWidth = context.MatchedB.Diameter.WidthMm ?? 0;

            var candidate = new ReviewCaseCandidate
            {
                CaseId = CaseId,
                CaseTitle = CaseTitle,
                PlanResultCategory = "需新增",
                TargetPlanLayer = profile.ResultNewlyAddedLayer,
                RequiresSecondaryConfirmation = true
            };

            candidate.Actions.Add(MaintenanceRuleHelper.CreateMovePlanAAction(a, profile.ResultNewlyAddedLayer, "需新增"));
            candidate.Actions.Add(MaintenanceRuleHelper.CreateNewPlanABlockAction(
                a,
                homologousB: context.MatchedB,
                profile: profile,
                widthMm: a.Diameter.WidthMm.Value,
                yWidthMm: null,
                ghztChinese: ghztChinese,
                sjlyNumericCode: settings.SjlyCodes.NewlyAdded));

            candidate.Actions.Add(new MaintenanceActionItem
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

            return candidate;
        }
    }
}
