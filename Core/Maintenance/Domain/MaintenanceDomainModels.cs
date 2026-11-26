using System;
using System.Collections.Generic;
using System.Linq;
using process_pipeline.Core.Config;
using process_pipeline.Models;

namespace process_pipeline.Core.Maintenance.Domain
{
    /// <summary>
    /// 待维护规划管线 A 的标准业务规划状态枚举（零 CAD API 依赖，Stage 8 Commit 8.3）。
    /// </summary>
    public enum PlanPipeCategory
    {
        /// <summary>
        /// 无法明确映射的规划状态（触发人工核查）。
        /// </summary>
        Unknown = 0,

        /// <summary>
        /// 现状管（对应新建属性块时 GHZT="待补测现状管"）。
        /// </summary>
        Existing = 1,

        /// <summary>
        /// 规划新建管（对应新建属性块时 GHZT="规划新建"）。
        /// </summary>
        PlanNew = 2,

        /// <summary>
        /// 规划改扩建管（对应新建属性块时 GHZT="规划改建"）。
        /// </summary>
        PlanExpand = 3
    }

    /// <summary>
    /// 同路由候选关联的人工确认状态枚举（Stage 8 Commit 8.3）。
    /// 严格执行《开发实施计划 v1.0》第 3.1 / 6.2 节：“自动搜索未找到”不等同于“不存在”，必须区分自动候选与人工确认。
    /// </summary>
    public enum MatchConfirmationMode
    {
        /// <summary>
        /// 算法未搜索到候选对象，且尚未经人工确认“确无对应 B/C”。
        /// </summary>
        UnconfirmedAutoNone = 0,

        /// <summary>
        /// 算法检索到 1:1 唯一高置信度同路由候选（尚未人工点击确认，允许生成推荐 CASE 进入 ToRecheck 待复核状态）。
        /// </summary>
        AutoSingleCandidate = 1,

        /// <summary>
        /// 存在一对多、多对一争用或跨段变径歧义（触发 E002，挂起于 Pending 待核查状态等待人工指定）。
        /// </summary>
        AmbiguousMultipleCandidates = 2,

        /// <summary>
        /// 业务人员已明确指定/确认唯一同路由对应实体。
        /// </summary>
        ConfirmedSpecificTarget = 3,

        /// <summary>
        /// 业务人员已明确点击确认“对应路由不存在匹配对象（无对应 B / 无对应 C）”。
        /// </summary>
        ConfirmedNoneExists = 4
    }

    /// <summary>
    /// 标准 CAD 动态维护原子动作类型（对应《开发实施计划 v1.0》第 6.3 节 ACT-* 清单）。
    /// </summary>
    public enum MaintenanceActionKind
    {
        /// <summary>
        /// ACT-MOVE-A：调整规划管线 A 的物理图层至目标核查结果层，保持原几何坐标与线长不变。
        /// </summary>
        MovePlanAToResultLayer = 1,

        /// <summary>
        /// ACT-UPDATE-B：修改上版 B 的原关联属性块（更新 WIDTH=dA、SJLY="2" 或无调整时 SJLY="1"，记录旧值）。
        /// </summary>
        UpdatePreviousBAttributeBlock = 2,

        /// <summary>
        /// ACT-NEW-ATTR：在属性图层为 A 创建唯一专业属性块（写入 WIDTH/YWIDTH/GHZT中文/SJLY数字码）并建立 Group+XData 绑定。
        /// </summary>
        CreatePlanAAttributeBlock = 3,

        /// <summary>
        /// ACT-MARK-PENDING：将旧 B 管线及其原关联属性块同步转入待补测图层（0污水-待补测现状管），保留旧 WIDTH 原值。
        /// </summary>
        MovePreviousBToPendingSurvey = 4,

        /// <summary>
        /// ACT-MARK-DELETE：将旧 B 管线及其原关联属性块同步转入删除标记图层（0污水-已入库管线删除），严禁物理删除。
        /// </summary>
        MovePreviousBToDeletedMark = 5,

        /// <summary>
        /// ACT-IMPLEMENTED：人工认定已实施，将 A 移入规划已实施图层（0污水-规划已实施），C 保持只读不变。
        /// </summary>
        MarkPlanAImplemented = 6
    }

    /// <summary>
    /// 零 AutoCAD API 依赖的纯领域管线要素模型（Stage 8 Commit 8.3）。
    /// 可独立在纯内存测试中构造并驱动 CASE-01 ~ CASE-09 规则引擎。
    /// </summary>
    public class PipeFeature
    {
        public string PipeId { get; set; } = string.Empty;
        public PipeSourceRole Role { get; set; } = PipeSourceRole.Unknown;
        public string Handle { get; set; } = string.Empty;
        public string SourceDwgPath { get; set; } = string.Empty;
        public string LayerName { get; set; } = string.Empty;
        public PlanPipeCategory PlanCategory { get; set; } = PlanPipeCategory.Unknown;
        public DiameterNormalizationResult Diameter { get; set; } = new DiameterNormalizationResult();
        public double GeometryLengthMeters { get; set; }

        /// <summary>
        /// 针对角色 B（上版数据）：是否拥有合法唯一的原关联属性块（false 时触发 E003）。
        /// </summary>
        public bool HasValidUniqueAttributeLink { get; set; } = true;

        /// <summary>
        /// 关联属性块句柄（如 B 的原 ws 块 Handle）。
        /// </summary>
        public string AttributeBlockHandle { get; set; } = string.Empty;

        /// <summary>
        /// 目标对象所在文件/参照是否处于操作系统只读不可写状态（true 且需修改 B 时触发 E004）。
        /// </summary>
        public bool IsReadOnlyTarget { get; set; }

        /// <summary>
        /// 挂载的原始属性字典（如上版 19 项字段 QSBG..SHAPE_TYPE，或规划提取的 PD/LEN/LX/TYPE）。
        /// </summary>
        public Dictionary<string, string> Attributes { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 解析标准类别标识字符串（PlanNew / Existing / PlanExpand 或中文）为枚举。
        /// </summary>
        public static PlanPipeCategory ParsePlanCategory(string categoryIdOrName)
        {
            if (string.IsNullOrWhiteSpace(categoryIdOrName))
                return PlanPipeCategory.Unknown;

            string key = categoryIdOrName.Trim();
            if (string.Equals(key, "Existing", StringComparison.OrdinalIgnoreCase) ||
                key.IndexOf("现状", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return PlanPipeCategory.Existing;
            }

            if (string.Equals(key, "PlanNew", StringComparison.OrdinalIgnoreCase) ||
                key.IndexOf("新建", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return PlanPipeCategory.PlanNew;
            }

            if (string.Equals(key, "PlanExpand", StringComparison.OrdinalIgnoreCase) ||
                key.IndexOf("改建", StringComparison.OrdinalIgnoreCase) >= 0 ||
                key.IndexOf("扩建", StringComparison.OrdinalIgnoreCase) >= 0 ||
                key.IndexOf("改扩建", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return PlanPipeCategory.PlanExpand;
            }

            return PlanPipeCategory.Unknown;
        }

        /// <summary>
        /// 将规划管线类别映射为写入 ws 属性块 GHZT 字段的标准中文描述（与上版模板一致）。
        /// </summary>
        public static string MapCategoryToGhztChinese(PlanPipeCategory category, GhztValueMapping mapping = null)
        {
            mapping = mapping ?? new GhztValueMapping();
            switch (category)
            {
                case PlanPipeCategory.PlanNew:
                    return mapping.PlanNew;
                case PlanPipeCategory.PlanExpand:
                    return mapping.PlanExpand;
                case PlanPipeCategory.Existing:
                    return mapping.PendingExisting;
                default:
                    return string.Empty;
            }
        }
    }

    /// <summary>
    /// 单条待维护规划管线 A 与同路由候选 B（上版）、C（勘测）的配对上下文模型。
    /// </summary>
    public class RouteMatchContext
    {
        public string ReviewId { get; set; } = Guid.NewGuid().ToString("N");
        public PipeFeature PlanA { get; set; }

        public MatchConfirmationMode MatchModeB { get; set; } = MatchConfirmationMode.UnconfirmedAutoNone;
        public PipeFeature MatchedB { get; set; }
        public List<PipeFeature> CandidatesB { get; set; } = new List<PipeFeature>();

        public MatchConfirmationMode MatchModeC { get; set; } = MatchConfirmationMode.UnconfirmedAutoNone;
        public PipeFeature MatchedC { get; set; }
        public List<PipeFeature> CandidatesC { get; set; } = new List<PipeFeature>();

        /// <summary>
        /// 在 CASE-03（规划改建 dA &gt; dC）中，人工是否确认 C 即为被改建的原管（确认时写入 YWIDTH=dC，默认 true）。
        /// </summary>
        public bool ConfirmSurveyAsOriginalPipeForExpand { get; set; } = true;

        /// <summary>
        /// 是否存在多个 A 争用同一条 B 的冲突（触发 E002）。
        /// </summary>
        public bool HasMultiPlanContentionOnB { get; set; }

        /// <summary>
        /// 当目标上版管 B 已被另一条已执行入库（Resolved）的规划管线关联处置时，记录占用方规划管句柄（触发 E002 防覆盖锁）。
        /// </summary>
        public string ClaimedByResolvedPlanHandleOnB { get; set; } = string.Empty;

        /// <summary>
        /// 目标上版管 B 是否已被其他已修复规划管线占用锁定。
        /// </summary>
        public bool IsBClaimedByResolvedPlan => !string.IsNullOrWhiteSpace(ClaimedByResolvedPlanHandleOnB);

        /// <summary>
        /// 当前同路由 B 对象是否已唯一可用（自动 1:1 唯一候选或人工已指定唯一对象）。
        /// </summary>
        public bool HasResolvedSingleB =>
            MatchedB != null &&
            (MatchModeB == MatchConfirmationMode.ConfirmedSpecificTarget ||
             MatchModeB == MatchConfirmationMode.AutoSingleCandidate);

        /// <summary>
        /// 当前同路由 C 对象是否已唯一可用（自动 1:1 唯一候选或人工已指定唯一对象）。
        /// </summary>
        public bool HasResolvedSingleC =>
            MatchedC != null &&
            (MatchModeC == MatchConfirmationMode.ConfirmedSpecificTarget ||
             MatchModeC == MatchConfirmationMode.AutoSingleCandidate);

        /// <summary>
        /// 人工是否已明确确认“无对应 B”。
        /// </summary>
        public bool IsConfirmedNoB => MatchModeB == MatchConfirmationMode.ConfirmedNoneExists;

        /// <summary>
        /// 人工是否已明确确认“无对应 C”。
        /// </summary>
        public bool IsConfirmedNoC => MatchModeC == MatchConfirmationMode.ConfirmedNoneExists;
    }

    /// <summary>
    /// 单步原子 CAD 执行动作描述项。
    /// </summary>
    public class MaintenanceActionItem
    {
        public MaintenanceActionKind Kind { get; set; }
        public string ActionCode { get; set; } = string.Empty;
        public PipeSourceRole TargetRole { get; set; }
        public string TargetHandle { get; set; } = string.Empty;
        public string TargetLayer { get; set; } = string.Empty;
        public Dictionary<string, string> AttributeUpdates { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public string SummaryText { get; set; } = string.Empty;

        public static string ToActionCode(MaintenanceActionKind kind)
        {
            switch (kind)
            {
                case MaintenanceActionKind.MovePlanAToResultLayer:
                    return "ACT-MOVE-A";
                case MaintenanceActionKind.UpdatePreviousBAttributeBlock:
                    return "ACT-UPDATE-B";
                case MaintenanceActionKind.CreatePlanAAttributeBlock:
                    return "ACT-NEW-ATTR";
                case MaintenanceActionKind.MovePreviousBToPendingSurvey:
                    return "ACT-MARK-PENDING";
                case MaintenanceActionKind.MovePreviousBToDeletedMark:
                    return "ACT-MARK-DELETE";
                case MaintenanceActionKind.MarkPlanAImplemented:
                    return "ACT-IMPLEMENTED";
                default:
                    return "ACT-UNKNOWN";
            }
        }
    }

    /// <summary>
    /// 单个命中业务案例（CASE-01 ~ CASE-09）的推荐结果与完整执行动作计划。
    /// </summary>
    public class ReviewCaseCandidate
    {
        /// <summary>
        /// 案例标准编号（如 "CASE-01" ~ "CASE-09"）。
        /// </summary>
        public string CaseId { get; set; } = string.Empty;

        /// <summary>
        /// 案例中文简称（如 "现状管与勘测一致或勘测更大"）。
        /// </summary>
        public string CaseTitle { get; set; } = string.Empty;

        /// <summary>
        /// A 的目标结果分类名称（无调整 / 有调整 / 需新增 / 规划已实施）。
        /// </summary>
        public string PlanResultCategory { get; set; } = string.Empty;

        /// <summary>
        /// A 的目标物理结果图层名称（如 "0污水-已核实需新增"）。
        /// </summary>
        public string TargetPlanLayer { get; set; } = string.Empty;

        /// <summary>
        /// 是否需要在执行前弹出二次确认提示框（如 CASE-08 旧 B 转删除标记层、CASE-07 旧 B 转待补测层）。
        /// </summary>
        public bool RequiresSecondaryConfirmation { get; set; }

        /// <summary>
        /// 附带的业务核查警告/提示（如 CASE-01 中 B 与 A 管径不一致时的“B/A 冲突”提示）。
        /// </summary>
        public List<string> Warnings { get; set; } = new List<string>();

        /// <summary>
        /// 确认该方案后需在单一事务内顺序执行的 CAD 修改动作列表。
        /// </summary>
        public List<MaintenanceActionItem> Actions { get; set; } = new List<MaintenanceActionItem>();

        /// <summary>
        /// 生成面向软件帮助卡片的变更预览摘要文案。
        /// </summary>
        public string FormatActionPreview()
        {
            if (Actions == null || Actions.Count == 0)
                return $"{CaseId}：{CaseTitle}";

            return $"{CaseId}（{CaseTitle}）-> " + string.Join("；", Actions.Select(a => a.SummaryText));
        }
    }

    /// <summary>
    /// 规则引擎对单条规划管线 A 的综合推导结论（直接映射至统一四态 IssueReviewStatus）。
    /// </summary>
    public class RuleEvaluationResult
    {
        public string ReviewId { get; set; } = string.Empty;
        public PipeFeature PlanA { get; set; }
        public RouteMatchContext MatchContext { get; set; }

        /// <summary>
        /// 映射至主核查界面的统一四态状态：
        /// - Pending（待核查）：配对未决(E002)、管径不可比(E001)、缺块(E003)、只读(E004)、规则冲突或未覆盖(E005)；
        /// - ToRecheck（待复核）：同路由已唯一明确且唯一命中推荐 CASE，等待人工一键确认执行；
        /// - Ignored（已忽略）：人工驳回或跳过；
        /// - Resolved（已修复）：已完成双图 CAD 事务执行并归档。
        /// </summary>
        public IssueReviewStatus RecommendedStatus { get; set; } = IssueReviewStatus.Pending;

        /// <summary>
        /// 是否已具备唯一推荐方案且允许人工一键确认执行 CAD 修改。
        /// </summary>
        public bool IsReadyForConfirmation =>
            RecommendedStatus == IssueReviewStatus.ToRecheck &&
            PrimaryRecommendation != null &&
            string.IsNullOrEmpty(ErrorCode);

        /// <summary>
        /// 异常或挂起原因标准错误码（E001 ~ E007；无异常时为空字符串）。
        /// </summary>
        public string ErrorCode { get; set; } = string.Empty;

        /// <summary>
        /// 唯一命中的首选推荐案例（存在冲突或未命中时为 null，或由人工手动选定后赋值）。
        /// </summary>
        public ReviewCaseCandidate PrimaryRecommendation { get; set; }

        /// <summary>
        /// 命中的全部候选案例列表（当 Count &gt; 1 且动作互斥时触发 E005 规则交叉）。
        /// </summary>
        public List<ReviewCaseCandidate> Candidates { get; set; } = new List<ReviewCaseCandidate>();

        /// <summary>
        /// 面向表格单元格的紧凑客观事实描述（遵循“问题描述与解决方案分离”规范，不含操作指南套话）。
        /// </summary>
        public string ObjectiveDescription { get; set; } = string.Empty;

        /// <summary>
        /// 面向悬停提示卡的软件帮助式【解决方案】文案。
        /// </summary>
        public string HelpSolution { get; set; } = string.Empty;
    }
}
