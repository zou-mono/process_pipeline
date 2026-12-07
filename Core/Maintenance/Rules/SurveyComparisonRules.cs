using System;
using System.Collections.Generic;
using System.Linq;
using process_pipeline.Core.Config;
using process_pipeline.Core.Maintenance.Domain;
using process_pipeline.Models;

namespace process_pipeline.Core.Maintenance.Rules
{
    /// <summary>
    /// 单条动态维护业务案例判定规则接口（零 AutoCAD API 依赖，Stage 8 Commit 8.3）。
    /// </summary>
    public interface IMaintenanceCaseRule
    {
        string CaseId { get; }
        string CaseTitle { get; }

        /// <summary>
        /// 根据已标准化的三方同路由证据评估是否命中当前案例；若命中则返回完整候选与动作计划，否则返回 null。
        /// </summary>
        ReviewCaseCandidate Evaluate(
            RouteMatchContext context,
            MaintenanceRuleSettings settings,
            SpecialtyMaintenanceProfile profile);
    }

    /// <summary>
    /// 规则构建公共辅助方法（统一生成符合年度模板规范的 19 项属性字典与标准动作项）。
    /// </summary>
    internal static class MaintenanceRuleHelper
    {
        public static readonly string[] Standard19Tags =
        {
            "QSBG", "MDBG", "QSMS", "MDMS", "PD", "LEN", "TYPE", "GHZT",
            "WIDTH", "HEITH", "YWIDTH", "YHEITH", "LX", "SJLY", "BZRQ", "BZH",
            "QSDM", "MDDM", "SHAPE_TYPE"
        };

        public static MaintenanceActionItem CreateMovePlanAAction(
            PipeFeature planA,
            string targetLayer,
            string resultCategoryName)
        {
            return new MaintenanceActionItem
            {
                Kind = MaintenanceActionKind.MovePlanAToResultLayer,
                ActionCode = MaintenanceActionItem.ToActionCode(MaintenanceActionKind.MovePlanAToResultLayer),
                TargetRole = PipeSourceRole.PlanA,
                TargetHandle = planA?.Handle ?? string.Empty,
                TargetLayer = targetLayer,
                SummaryText = $"新版管线 [{planA?.Handle}] 移入 [{targetLayer}]（{resultCategoryName}）"
            };
        }

        public static MaintenanceActionItem CreateImplementedAction(
            PipeFeature planA,
            string implementedLayer)
        {
            return new MaintenanceActionItem
            {
                Kind = MaintenanceActionKind.MarkPlanAImplemented,
                ActionCode = MaintenanceActionItem.ToActionCode(MaintenanceActionKind.MarkPlanAImplemented),
                TargetRole = PipeSourceRole.PlanA,
                TargetHandle = planA?.Handle ?? string.Empty,
                TargetLayer = implementedLayer,
                SummaryText = $"新版管线 [{planA?.Handle}] 移入 [{implementedLayer}]（规划已实施，不新建属性块，勘测数据保持只读）"
            };
        }

        public static MaintenanceActionItem CreateUpdateBBlockAction(
            PipeFeature prevB,
            double newWidthMm,
            string sjlyCode)
        {
            double oldW = prevB?.Diameter?.WidthMm ?? prevB?.Diameter?.RawWidth ?? 0;
            var updates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["WIDTH"] = $"{newWidthMm:0}",
                ["SJLY"] = sjlyCode,
                ["_OLD_WIDTH"] = $"{oldW:0}"
            };

            bool widthChanged = Math.Abs(newWidthMm - oldW) > 1e-3;
            string summary = widthChanged
                ? $"更新上版管线 [{prevB?.Handle}] 关联属性块 [{prevB?.AttributeBlockHandle}]（管径 WIDTH: {oldW:0}->{newWidthMm:0}，数据来源 SJLY={sjlyCode}）"
                : $"更新上版管线 [{prevB?.Handle}] 关联属性块 [{prevB?.AttributeBlockHandle}]（数据来源 SJLY={sjlyCode}，管径 WIDTH={oldW:0} 保持不变）";

            return new MaintenanceActionItem
            {
                Kind = MaintenanceActionKind.UpdatePreviousBAttributeBlock,
                ActionCode = MaintenanceActionItem.ToActionCode(MaintenanceActionKind.UpdatePreviousBAttributeBlock),
                TargetRole = PipeSourceRole.PreviousB,
                TargetHandle = prevB?.Handle ?? string.Empty,
                TargetLayer = prevB?.LayerName ?? string.Empty,
                AttributeUpdates = updates,
                SummaryText = summary
            };
        }

        public static MaintenanceActionItem CreateNewPlanABlockAction(
            PipeFeature planA,
            PipeFeature homologousB,
            SpecialtyMaintenanceProfile profile,
            double widthMm,
            double? yWidthMm,
            string ghztChinese,
            string sjlyNumericCode,
            double heightMm = 0.0)
        {
            var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // 1. 初始化默认兜底值（与上版数据模板一致：常规数值默认 "0"，几何类型默认 "LINE"）
            foreach (string tag in Standard19Tags)
            {
                attrs[tag] = string.Equals(tag, "SHAPE_TYPE", StringComparison.OrdinalIgnoreCase) ? "LINE" : "0";
            }

            // 2. 若存在同路由上版 B，优先继承背景属性（如标高、埋深、类型、编制日期等）
            if (homologousB?.Attributes != null)
            {
                foreach (var kvp in homologousB.Attributes)
                {
                    if (!string.IsNullOrWhiteSpace(kvp.Key) && !string.IsNullOrWhiteSpace(kvp.Value))
                    {
                        attrs[kvp.Key.Trim()] = kvp.Value.Trim();
                    }
                }
            }

            // 3. 叠加规划管线 A 自身从图面提取的客观字段（PD、LEN、LX、TYPE）
            if (planA?.Attributes != null)
            {
                foreach (string copyKey in new[] { "PD", "LEN", "LX", "TYPE", "BZRQ", "BZH" })
                {
                    if (planA.Attributes.TryGetValue(copyKey, out string aVal) && !string.IsNullOrWhiteSpace(aVal))
                    {
                        attrs[copyKey] = aVal.Trim();
                    }
                }
            }

            if ((attrs["LEN"] == "0" || string.IsNullOrWhiteSpace(attrs["LEN"])) &&
                planA != null && planA.GeometryLengthMeters > 0)
            {
                attrs["LEN"] = $"{planA.GeometryLengthMeters:F2}";
            }

            if (attrs["TYPE"] == "0" || string.IsNullOrWhiteSpace(attrs["TYPE"]))
            {
                bool isPressure = planA?.LayerName != null && planA.LayerName.IndexOf("压力", StringComparison.OrdinalIgnoreCase) >= 0;
                attrs["TYPE"] = isPressure ? $"污水压力管" : $"{profile.SpecialtyName}管渠";
            }

            // 4. 强制写入业务规则核心控制字段（GHZT 写中文，SJLY 写数字代码 "1"/"2"/"3"）
            attrs["WIDTH"] = $"{widthMm:0}";
            attrs["HEITH"] = heightMm > 1e-3 ? $"{heightMm:0}" : "0";
            if (yWidthMm.HasValue && yWidthMm.Value > 0)
            {
                attrs["YWIDTH"] = $"{yWidthMm.Value:0}";
            }
            attrs["GHZT"] = ghztChinese;
            attrs["SJLY"] = sjlyNumericCode;
            attrs["SHAPE_TYPE"] = "LINE";

            string sizeDesc = heightMm > 1e-3 ? $"WIDTH={widthMm:0}, HEITH={heightMm:0}" : $"WIDTH={widthMm:0}";
            string ywDesc = (yWidthMm.HasValue && yWidthMm.Value > 0) ? $", YWIDTH={yWidthMm.Value:0}" : string.Empty;

            return new MaintenanceActionItem
            {
                Kind = MaintenanceActionKind.CreatePlanAAttributeBlock,
                ActionCode = MaintenanceActionItem.ToActionCode(MaintenanceActionKind.CreatePlanAAttributeBlock),
                TargetRole = PipeSourceRole.PlanA,
                TargetHandle = planA?.Handle ?? string.Empty,
                TargetLayer = profile.AttributeLayer,
                AttributeUpdates = attrs,
                SummaryText = $"为新版管线 [{planA?.Handle}] 新建关联 [{profile.AttributeBlockName}] 属性块（{sizeDesc}{ywDesc}, 规划状态={ghztChinese}, 数据来源={sjlyNumericCode}）"
            };
        }
    }

    /// <summary>
    /// CASE-01：A 为现状管，勘测 C 管径等于或大于 A（dA &lt;= dC）。
    /// - A -> 0污水-已核实无调整（不新增属性块）；
    /// - 若 B 存在且 dB == dA，则 B.SJLY = "1"；若 B 存在且 dB != dA，提示“B/A 冲突”，不覆盖 B；
    /// - C 只读不变。
    /// </summary>
    public sealed class Case01Rule : IMaintenanceCaseRule
    {
        public string CaseId => "CASE-01";
        public string CaseTitle => "现状管且勘测管径≥新版管径（无调整）";

        public ReviewCaseCandidate Evaluate(
            RouteMatchContext context,
            MaintenanceRuleSettings settings,
            SpecialtyMaintenanceProfile profile)
        {
            PipeFeature a = context?.PlanA;
            if (a == null || a.PlanCategory != PlanPipeCategory.Existing)
                return null;

            if (!context.HasResolvedSingleC || context.MatchedC == null)
                return null;

            var cmpAC = DiameterNormalizer.Compare(a.Diameter, context.MatchedC.Diameter, settings.DiameterToleranceMm);
            if (cmpAC != DiameterCompareOutcome.Less && cmpAC != DiameterCompareOutcome.Equal)
                return null;

            var candidate = new ReviewCaseCandidate
            {
                CaseId = CaseId,
                CaseTitle = CaseTitle,
                PlanResultCategory = "无调整",
                TargetPlanLayer = profile.ResultNoChangeLayer
            };

            candidate.Actions.Add(MaintenanceRuleHelper.CreateMovePlanAAction(a, profile.ResultNoChangeLayer, "无调整"));

            if (context.HasResolvedSingleB && context.MatchedB != null)
            {
                var cmpAB = DiameterNormalizer.Compare(a.Diameter, context.MatchedB.Diameter, settings.DiameterToleranceMm);
                if (cmpAB == DiameterCompareOutcome.Equal)
                {
                    candidate.Actions.Add(MaintenanceRuleHelper.CreateUpdateBBlockAction(
                        context.MatchedB,
                        a.Diameter.WidthMm.Value,
                        settings.SjlyCodes.NoChange));
                }
                else
                {
                    candidate.Warnings.Add(
                        $"新版与上版管径冲突提示：同路由上版管线 [{context.MatchedB.Handle}]({context.MatchedB.Diameter.FormatDisplayText()}) 与新版现状管 ({a.Diameter.FormatDisplayText()}) 不一致，本规则不自动覆盖上版管线");
                }
            }

            return candidate;
        }
    }

    /// <summary>
    /// CASE-02：A 为现状管，管径大于勘测 C（dA &gt; dC）。
    /// - A -> 0污水-已核实需新增；新建 A 关联属性块：GHZT="待补测现状管", WIDTH=dA, SJLY="3"；
    /// - 若存在 B，保留 B 原状并附带核对提示，不隐式修改 B；
    /// - C 只读不变。
    /// </summary>
    public sealed class Case02Rule : IMaintenanceCaseRule
    {
        public string CaseId => "CASE-02";
        public string CaseTitle => "现状管且新版管径大于勘测管径（需新增）";

        public ReviewCaseCandidate Evaluate(
            RouteMatchContext context,
            MaintenanceRuleSettings settings,
            SpecialtyMaintenanceProfile profile)
        {
            PipeFeature a = context?.PlanA;
            if (a == null || a.PlanCategory != PlanPipeCategory.Existing)
                return null;

            if (!context.HasResolvedSingleC || context.MatchedC == null)
                return null;

            var cmpAC = DiameterNormalizer.Compare(a.Diameter, context.MatchedC.Diameter, settings.DiameterToleranceMm);
            if (cmpAC != DiameterCompareOutcome.Greater)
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
                context.HasResolvedSingleB ? context.MatchedB : null,
                profile,
                a.Diameter.WidthMm.Value,
                yWidthMm: null,
                ghztChinese: settings.GhztValues.PendingExisting,
                sjlyNumericCode: settings.SjlyCodes.NewlyAdded));

            if (context.HasResolvedSingleB && context.MatchedB != null)
            {
                candidate.Warnings.Add(
                    $"同路由存在上版管线 [{context.MatchedB.Handle}]({context.MatchedB.Diameter.FormatDisplayText()})，CASE-02 保持上版管线原状，如需修改请人工核对");
            }

            return candidate;
        }
    }

    /// <summary>
    /// CASE-03：A 为规划改扩建管，管径大于勘测 C（dA &gt; dC）。
    /// - A -> 0污水-已核实需新增；新建 A 关联属性块：GHZT="规划改建", WIDTH=dA, SJLY="3"（确认 C 为原管时写 YWIDTH=dC）；
    /// - 若存在 B，保留原状并提示检查是否重复规划；
    /// - C 只读不变。
    /// </summary>
    public sealed class Case03Rule : IMaintenanceCaseRule
    {
        public string CaseId => "CASE-03";
        public string CaseTitle => "规划改建管且新版管径大于勘测管径（需新增）";

        public ReviewCaseCandidate Evaluate(
            RouteMatchContext context,
            MaintenanceRuleSettings settings,
            SpecialtyMaintenanceProfile profile)
        {
            PipeFeature a = context?.PlanA;
            if (a == null || a.PlanCategory != PlanPipeCategory.PlanExpand)
                return null;

            if (!context.HasResolvedSingleC || context.MatchedC == null)
                return null;

            var cmpAC = DiameterNormalizer.Compare(a.Diameter, context.MatchedC.Diameter, settings.DiameterToleranceMm);
            if (cmpAC != DiameterCompareOutcome.Greater)
                return null;

            double? yWidth = context.ConfirmSurveyAsOriginalPipeForExpand
                ? context.MatchedC.Diameter.WidthMm
                : null;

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
                context.HasResolvedSingleB ? context.MatchedB : null,
                profile,
                a.Diameter.WidthMm.Value,
                yWidthMm: yWidth,
                ghztChinese: settings.GhztValues.PlanExpand,
                sjlyNumericCode: settings.SjlyCodes.NewlyAdded));

            if (context.HasResolvedSingleB && context.MatchedB != null)
            {
                candidate.Warnings.Add(
                    $"同路由存在上版管线 [{context.MatchedB.Handle}]({context.MatchedB.Diameter.FormatDisplayText()})，请核实是否存在重复规划，本规则不自动覆盖上版管线");
            }

            return candidate;
        }
    }

    /// <summary>
    /// CASE-09（实施方案补充分支）：A 为规划新建或规划改扩建，同路由存在勘测 C 且 dA &lt;= dC（候选规划已实施）。
    /// - A -> 0污水-规划已实施（不新建属性块）；
    /// - B 如存在仅提示人工检查，不自动删除；
    /// - C 只读不变。
    /// </summary>
    public sealed class Case09Rule : IMaintenanceCaseRule
    {
        public string CaseId => "CASE-09";
        public string CaseTitle => "勘测管径已达规划规格（规划已实施）";

        public ReviewCaseCandidate Evaluate(
            RouteMatchContext context,
            MaintenanceRuleSettings settings,
            SpecialtyMaintenanceProfile profile)
        {
            PipeFeature a = context?.PlanA;
            if (a == null || (a.PlanCategory != PlanPipeCategory.PlanNew && a.PlanCategory != PlanPipeCategory.PlanExpand))
                return null;

            if (!context.HasResolvedSingleC || context.MatchedC == null)
                return null;

            var cmpAC = DiameterNormalizer.Compare(a.Diameter, context.MatchedC.Diameter, settings.DiameterToleranceMm);
            if (cmpAC != DiameterCompareOutcome.Less && cmpAC != DiameterCompareOutcome.Equal)
                return null;

            var candidate = new ReviewCaseCandidate
            {
                CaseId = CaseId,
                CaseTitle = CaseTitle,
                PlanResultCategory = "规划已实施",
                TargetPlanLayer = profile.ResultImplementedLayer
            };

            candidate.Actions.Add(MaintenanceRuleHelper.CreateImplementedAction(a, profile.ResultImplementedLayer));

            if (context.HasResolvedSingleB && context.MatchedB != null)
            {
                candidate.Warnings.Add(
                    $"同路由存在上版管线 [{context.MatchedB.Handle}]({context.MatchedB.Diameter.FormatDisplayText()})，请人工核对旧规划记录是否保留，本规则不自动删除上版管线");
            }

            return candidate;
        }
    }
}
