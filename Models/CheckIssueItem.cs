using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using process_pipeline.Utils;
using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace process_pipeline.Models
{
    /// <summary>
    /// 核查问题的人机交互状态枚举。
    /// 
    /// 设计意图：
    /// 原有的 ProblemItem 仅有一个布尔值 IsFixed，无法表达“人工确认忽略（误报）”、
    /// “人工已修改属性”、“待复核”等丰富的人机交互生命周期。
    /// 引入此状态机后，既能支撑主界面（ucMainCheckWindow）的“状态”列展示，
    /// 也能在局部增量刷新和 Undo/Redo 时准确还原人工判读结果。
    /// </summary>
    public enum IssueReviewStatus
    {
        [Description("待核查")]
        Pending = 0,

        [Description("已修改")]
        Modified = 1,

        [Description("待复核")]
        ToRecheck = 2,

        [Description("已忽略")]
        Ignored = 3,

        [Description("已修复")]
        Resolved = 4
    }

    /// <summary>
    /// 统一的管线核查问题领域模型。
    /// 
    /// 架构设计说明（Commit 1.1）：
    /// 1. 解决多算法模型割裂问题：
    ///    将早期的 ProblemItem（流向箭头专用）、CompareResult（管线对比专用）以及
    ///    ucMainCheckWindow 中的 PipeRowVm 字段需求统一收敛到本模型中。
    /// 2. 解决字典 Key 冲突问题：
    ///    不再强依赖单一管线 ObjectId 作为唯一键，而是通过 IssueId（规则ID + 实体Handle + 子序号）
    ///    允许同一根管线同时挂载多条不同规则的核查问题。
    /// 3. 兼顾运行时性能与跨会话/Undo安全性：
    ///    同时保留 TargetObjectId（用于当前图纸极速高亮/定位）和 TargetHandle（用于跨图对比、
    ///    持久化以及 CAD 原生 Undo 后 ObjectId 变化时的稳定追踪）。
    /// </summary>
    public class CheckIssueItem
    {
        // ============================================================
        // 1. 唯一标识与规则归属
        // ============================================================

        /// <summary>
        /// 问题全局唯一标识。
        /// 推荐格式："{RuleId}:{TargetHandle}:{SubIndex}"，例如 "FlowArrow:511D:0"。
        /// </summary>
        public string IssueId { get; set; }

        /// <summary>
        /// 产出该问题的核查规则标识。
        /// 例如："FlowArrow"（流向箭头核查）、"MatchPipe"（管线匹配核查）、"CompareSegment"（线段覆盖核查）。
        /// </summary>
        public string RuleId { get; set; }

        /// <summary>
        /// 产出该问题的核查规则中文名称（Commit 5.1）。
        /// 例如："流向箭头核查"、"管段匹配核查"、"管线标注核查"，用于主窗口左侧一级导航树及表格“核查类型”列展示。
        /// </summary>
        public string RuleName { get; set; }

        /// <summary>
        /// 问题分类/细分类型枚举（兼容原有的 ProblemType）。
        /// </summary>
        public ProblemType Type { get; set; }

        /// <summary>
        /// 问题严重等级（Error / Warning）。
        /// </summary>
        public ProblemLevel Level { get; set; } = ProblemLevel.Warning;

        // ============================================================
        // 2. CAD 实体定位信息
        // ============================================================

        /// <summary>
        /// 主管线在当前激活文档中的运行时 ObjectId。
        /// 注意：如果数据来源于后台 Side Database，此属性可能为 ObjectId.Null，此时应使用 TargetHandle。
        /// </summary>
        public ObjectId TargetObjectId { get; set; } = ObjectId.Null;

        /// <summary>
        /// 主管线的十六进制句柄字符串（如 "511D"）。
        /// 相比于内存级的 ObjectId，Handle 在图纸保存重开、跨图核查和 Undo/Redo 版本管理中保持稳定。
        /// </summary>
        public string TargetHandle { get; set; }

        /// <summary>
        /// 问题所属数据源名称（统一口径："新版数据" / "上版数据" / "勘测数据"）。
        /// 用于左侧【图层】树按“数据源 -> 图层”两级分组筛选及右侧表格【数据源】列展示，防止新版与上版同名图层混淆。
        /// </summary>
        public string DataSourceName { get; set; } = "新版数据";

        /// <summary>
        /// 管线所属图层或业务分类名称（如 "给水"、"排水"、"3-污水管-现状"）。
        /// 对应主核查窗口（ucMainCheckWindow）左侧图层树节点与表格的“类型/图层”列。
        /// </summary>
        public string LayerName { get; set; }

        /// <summary>
        /// 关联的次要 CAD 实体 ID 列表（如流向核查中关联的一个或多个箭头块 ObjectId）。
        /// </summary>
        public List<ObjectId> RelatedObjectIds { get; set; } = new List<ObjectId>();

        /// <summary>
        /// 仅用于图面瞬态参考高亮与句柄标签展示的关联/对照实体 ID 列表（如多段共标中占用标注的相邻管线、
        /// 业务规则中已占用同一上版管的已修复/争用管线等）。不参与 CAD 图面点选反查，避免误关联正常管线。
        /// </summary>
        public List<ObjectId> PeerReferenceObjectIds { get; set; } = new List<ObjectId>();

        /// <summary>
        /// 问题在 CAD 图面上的代表点坐标（用于双击缩放定位及坐标展示）。
        /// </summary>
        public Point3d Location { get; set; }

        /// <summary>
        /// 格式化后的二维代表点坐标文本（Commit 5.1，如 "12543.20, 38410.55"），供主窗口表格“位置坐标”列直接绑定。
        /// </summary>
        public string LocationText =>
            (Math.Abs(Location.X) < 1e-6 && Math.Abs(Location.Y) < 1e-6)
                ? "-"
                : $"{Location.X:F2}, {Location.Y:F2}";

        // ============================================================
        // 3. 业务属性与核查描述（对接主界面表格列）
        // ============================================================

        /// <summary>
        /// 管径（对应主窗口“管径”列，支持人工核查修改）。
        /// </summary>
        public double Diameter { get; set; }

        /// <summary>
        /// 离地高/高程（对应主窗口“离地高”列，支持人工核查修改）。
        /// </summary>
        public double Height { get; set; }

        /// <summary>
        /// 算法生成的客观问题描述（如 "无匹配箭头"、"管线和箭头方向不一致"）。
        /// </summary>
        public string Description { get; set; }

        /// <summary>
        /// 备注信息（对应主窗口“备注”列）。
        /// 初始可填入算法简要提示，人机交互过程中允许人工直接编辑补充说明。
        /// </summary>
        public string Remark { get; set; }

        /// <summary>
        /// 针对该问题的推荐解决方案或修复操作说明（与客观问题描述分离，供悬停提示卡片展示）。
        /// </summary>
        public string Solution { get; set; }

        // ============================================================
        // 4. 人机交互状态与扩展载荷
        // ============================================================

        /// <summary>
        /// 当前核查问题的人机交互状态（默认：待核查 Pending）。
        /// </summary>
        public IssueReviewStatus Status { get; set; } = IssueReviewStatus.Pending;

        /// <summary>
        /// 问题是否已消除或无需继续作为异常展示（兼容旧版 ProblemItem.IsFixed 语义）。
        /// 当状态为 Resolved（已解决）或 Ignored（人工忽略）时，视为 true。
        /// </summary>
        public bool IsFixed
        {
            get => Status == IssueReviewStatus.Resolved || Status == IssueReviewStatus.Ignored;
            set
            {
                if (value)
                {
                    if (Status != IssueReviewStatus.Ignored)
                        Status = IssueReviewStatus.Resolved;
                }
                else
                {
                    if (Status == IssueReviewStatus.Resolved || Status == IssueReviewStatus.Ignored)
                        Status = IssueReviewStatus.Pending;
                }
            }
        }

        /// <summary>
        /// 候选匹配项集合（保留自 ProblemItem，供 GraphicManager.DrawAuxiliaryLines 绘制一对多瞬态辅助线）。
        /// </summary>
        public List<MatchItem> PossibleMatches { get; set; } = new List<MatchItem>();

        /// <summary>
        /// 规则专属扩展载荷。
        /// 例如：MatchPipe 规则可挂载 CompareResult，避免未来新增算法时频繁修改本基础类。
        /// </summary>
        public object RulePayload { get; set; }

        // ============================================================
        // 5. 辅助方法（状态展示、旧模型适配与 Undo 快照克隆）
        // ============================================================

        /// <summary>
        /// 获取当前 Status 对应的中文显示文本（如 "待核查"、"已修改"）。
        /// </summary>
        public string GetStatusDisplayText()
        {
            switch (Status)
            {
                case IssueReviewStatus.Pending:
                    return "待核查";
                case IssueReviewStatus.Modified:
                    return "已修改";
                case IssueReviewStatus.ToRecheck:
                    return "待复核";
                case IssueReviewStatus.Ignored:
                    return "已忽略";
                case IssueReviewStatus.Resolved:
                    return "已修复";
                default:
                    return Status.ToString();
            }
        }

        /// <summary>
        /// 获取规范化的数据源显示名称（默认 "新版数据"）。
        /// </summary>
        public string GetDataSourceDisplayName()
        {
            return !string.IsNullOrWhiteSpace(DataSourceName) ? DataSourceName.Trim() : "新版数据";
        }

        /// <summary>
        /// 获取当前问题所属核查类型的中文显示名称（Commit 5.1）。
        /// </summary>
        public string GetRuleDisplayName()
        {
            if (!string.IsNullOrWhiteSpace(RuleName))
                return RuleName;

            switch (RuleId)
            {
                case "FlowArrow":
                    return "流向箭头核查";
                case "MatchGroup":
                    return "图属标注核查";
                case "CheckPlan":
                    return "新版数据核查";
                case "MatchPipe":
                    return "勘测管径核查";
                case "CompareSegment":
                    return "上版数据核查";
                case "MaintainPipe":
                    return "业务规则核查";
                default:
                    return !string.IsNullOrWhiteSpace(RuleId) ? RuleId : "常规管线核查";
            }
        }

        /// <summary>
        /// 获取当前问题的推荐解决方案/操作指南（若未显式指定 Solution，则按规则与问题状态自动推导）。
        /// 统一遵循软件帮助式描述规范：说明查看/定位方式、核查要点与可执行工具；无自动修复工具时明确提示“需人工核查和编辑”。
        /// </summary>
        public string GetEffectiveSolution()
        {
            if (Status == IssueReviewStatus.Resolved)
                return "该问题已完成修复归档，无需额外处理（可按 Ctrl+Z 撤销操作）";

            if (Status == IssueReviewStatus.Ignored)
                return "该问题已标记为忽略（可通过右键菜单恢复为待核查）";

            if (!string.IsNullOrWhiteSpace(Solution))
                return Solution.Trim();

            string desc = !string.IsNullOrWhiteSpace(Remark) ? Remark : (Description ?? string.Empty);

            if (string.Equals(RuleId, "MatchGroup", StringComparison.OrdinalIgnoreCase))
            {
                if (Status == IssueReviewStatus.ToRecheck)
                    return "点击行可查看配对连线，右键可一键绑定 Group 与 XData";

                if (desc.Contains("不规范"))
                {
                    const string standardLabelFormatGuide =
                        "\n标准标注写法：\n" +
                        "• 圆管：d400、D500、DN600、φ800（50~10000mm，可附坡度 -i1.5、管长 -L350，如 d600-i2.0-L350、DN800-L220）\n" +
                        "• 渠箱：1200x1000、2000×1500（宽×高，100~20000mm，可附坡度与管长）\n" +
                        "• 避免：并排多管前缀（如 2DN1000）及变径/范围写法（如 d600-700、DN400-530、DN600/800）";

                    if (desc.Contains("管径冲突") || desc.Contains("一管多标"))
                        return "点击行可查看全部关联标注外框与连线；可右键“修改标注文字...”修正不规范标注，或在 CAD 图面直接编辑该标注（修改后自动重新核查），亦可右键改关联其他合规标注（沿线变径未打断时请在变径点打断管线）。" + standardLabelFormatGuide;

                    return "点击行可查看配对连线；可右键“修改标注文字...”就地修正，或在 CAD 图面直接编辑该标注（修改后自动重新核查），亦可右键改关联其他合规标注。" + standardLabelFormatGuide;
                }

                if (desc.Contains("管径冲突"))
                    return "点击行可查看全部关联标注外框与连线；若属沿线变径未打断请在变径点打断管线，若可确定适用标注可在右键菜单直接关联指定标注";

                if (desc.Contains("孤立/超距标注"))
                    return "点击行可查看最近参考管线连线；可在右键菜单【关联至最近管线】、【图面拾取管线关联...】或【删除该多余标注】（支持 Ctrl+Z 撤销），亦可先右键【修改标注文字...】或在图面移动/旋转标注";

                if (desc.Contains("孤立/超距属性块") || desc.Contains("多余属性块") || desc.Contains("属性要素"))
                    return "点击行可查看该属性块与邻近管线的连线；确认冗余后可右键【删除该多余属性块】，或右键【绑定至最近管线】/【图面拾取管线绑定...】（支持 Ctrl+Z 撤销）";

                if (desc.Contains("一管多标多余"))
                    return "点击行可查看该多余文字标注与邻近管线的连线；确认冗余后可右键【删除该多余标注】，或右键【关联至最近管线】/【图面拾取管线关联...】（支持 Ctrl+Z 撤销）";

                if (desc.Contains("一管多标"))
                    return "点击行可查看关联标注连线，可在右键菜单指定关联标注，或按需打断管线、清理重复标注";

                if (desc.Contains("多段共标"))
                    return "点击行可查看邻近共用标注及占用管线；若肉眼确认可共用该标注，可在右键菜单直接一键关联，或按需补充标注";

                if (desc.Contains("无配对"))
                    return "双击行可定位到该管段；若附近有可用标注或属性块，可在右键菜单直接图面拾取关联/绑定，否则需在管线旁补充绘制";

                if (desc.Contains("Group") && (desc.Contains("结构异常") || desc.Contains("重复引用")))
                    return "双击行可定位到异常编组图元；可在右键菜单一键【解散异常编组】（支持 Ctrl+Z 撤销），解散后将自动重新核查配对";

                return "点击行可查看候选连线；可在右键菜单【绑定指定属性块】选择目标属性块、【图面拾取属性块绑定...】或直接一键绑定 Group 与 XData";
            }

            if (string.Equals(RuleId, "FlowArrow", StringComparison.OrdinalIgnoreCase))
            {
                if (Type == ProblemType.DirectionConflict)
                    return "点击行可查看全部关联流向箭头，右键可一键翻转管线流向";

                if (Type == ProblemType.OneToMany)
                    return "点击行可查看全部关联流向箭头外框与连线，右键可选择采用同向箭头或采用反向箭头并翻转管线以指定最终流向";

                if (Type == ProblemType.NoAdjacentItems)
                    return "双击行可定位到该管段；若附近有可用流向箭头，可在右键菜单点击【图面拾取流向箭头关联...】（支持批量关联并按需自动翻转），否则请在管线旁补充绘制流向箭头";

                return "点击行可查看管线与流向箭头，需人工核查和编辑箭头角度，或右键一键翻转管线流向";
            }

            if (string.Equals(RuleId, "CheckPlan", StringComparison.OrdinalIgnoreCase))
            {
                var stdLayers = process_pipeline.Core.CadConfig.PlanningData?.GetAllPipeLayers();
                string stdLayerHint = (stdLayers != null && stdLayers.Count > 0)
                    ? $"\n新版数据标准管线图层：{string.Join("、", stdLayers)}"
                    : string.Empty;

                if (desc.Contains("退化") || desc.Contains("零长度"))
                    return "双击行可定位到该退化管线，确认后可在右键菜单一键删除清理（支持 Ctrl+Z 撤销）";

                if (desc.Contains("缺少已入库标记") || desc.Contains("未标记入库"))
                    return $"双击行可定位到该图元；若为待核查新版管线可右键一键移入标准图层，若为上版残留图元可确认后右键一键删除清理（支持 Ctrl+Z 撤销）{stdLayerHint}";

                if (desc.Contains("图层名称不合规") || desc.Contains("非标准专业图层"))
                    return $"双击行可定位到该管线，确认属于本专业管线后可在右键菜单一键移入标准图层（支持 Ctrl+Z 撤销）{stdLayerHint}";

                if (desc.Contains("颜色与图层不一致"))
                    return "双击行可定位到该管线，可在右键菜单一键修正颜色为随层 ByLayer，或一键移入对应标准图层（支持 Ctrl+Z 撤销）";

                return "双击行可定位到该图元，可在右键菜单一键修正图层/颜色或清理异常图元";
            }

            if (string.Equals(RuleId, "MatchPipe", StringComparison.OrdinalIgnoreCase))
            {
                return "双击行可定位到对应管段，需人工核查和编辑（核对勘测管径与新版数据管径文字标注并修正）";
            }

            if (string.Equals(RuleId, "CompareSegment", StringComparison.OrdinalIgnoreCase))
            {
                return "双击行可定位到偏移或缺失位置，需人工核查和编辑（按需调整新版数据管线走向，或右键标记忽略）";
            }

            return "双击行可定位到目标图元，需人工核查和编辑图面数据，或通过右键菜单更新状态";
        }

        /// <summary>
        /// 创建当前问题项的浅表状态快照。
        /// 用于后续 Undo/Redo 管理器在人工修改属性或状态前保存历史版本。
        /// </summary>
        public CheckIssueItem CloneSnapshot()
        {
            return new CheckIssueItem
            {
                IssueId = this.IssueId,
                RuleId = this.RuleId,
                RuleName = this.RuleName,
                Type = this.Type,
                Level = this.Level,
                TargetObjectId = this.TargetObjectId,
                TargetHandle = this.TargetHandle,
                DataSourceName = this.DataSourceName,
                LayerName = this.LayerName,
                RelatedObjectIds = this.RelatedObjectIds != null
                    ? new List<ObjectId>(this.RelatedObjectIds)
                    : new List<ObjectId>(),
                PeerReferenceObjectIds = this.PeerReferenceObjectIds != null
                    ? new List<ObjectId>(this.PeerReferenceObjectIds)
                    : new List<ObjectId>(),
                Location = this.Location,
                Diameter = this.Diameter,
                Height = this.Height,
                Description = this.Description,
                Remark = this.Remark,
                Solution = this.Solution,
                Status = this.Status,
                PossibleMatches = this.PossibleMatches != null
                    ? new List<MatchItem>(this.PossibleMatches)
                    : new List<MatchItem>(),
                RulePayload = this.RulePayload
            };
        }

        /// <summary>
        /// 适配器方法：将现有的 ProblemItem 无损转换为统一的 CheckIssueItem。
        /// 用于在过渡期保证现有 FlowArrowService 与新架构平滑衔接。
        /// </summary>
        public static CheckIssueItem FromProblemItem(
            ProblemItem problem,
            string ruleId = "FlowArrow",
            string layerName = null,
            string ruleName = "流向箭头核查")
        {
            if (problem == null)
                return null;

            string handleStr = (!problem.PipeId.IsNull && problem.PipeId.IsValid)
                ? problem.PipeId.Handle.ToString()
                : "UNKNOWN";

            var relatedIds = new List<ObjectId>();
            if (!problem.ArrowId.IsNull && problem.ArrowId.IsValid)
            {
                relatedIds.Add(problem.ArrowId);
            }
            if (problem.PossibleMatches != null)
            {
                foreach (MatchItem match in problem.PossibleMatches)
                {
                    if (!match.Id.IsNull && match.Id.IsValid && !relatedIds.Contains(match.Id))
                    {
                        relatedIds.Add(match.Id);
                    }
                }
            }

            return new CheckIssueItem
            {
                IssueId = $"{ruleId}:{handleStr}:0",
                RuleId = ruleId,
                RuleName = ruleName,
                Type = problem.Type,
                Level = problem.Level,
                TargetObjectId = problem.PipeId,
                TargetHandle = handleStr,
                LayerName = layerName ?? string.Empty,
                RelatedObjectIds = relatedIds,
                Location = problem.Location,
                Description = problem.Description,
                Remark = problem.Description,
                Status = problem.IsFixed ? IssueReviewStatus.Resolved : IssueReviewStatus.Pending,
                PossibleMatches = problem.PossibleMatches != null
                    ? new List<MatchItem>(problem.PossibleMatches)
                    : new List<MatchItem>()
            };
        }
    }
}

