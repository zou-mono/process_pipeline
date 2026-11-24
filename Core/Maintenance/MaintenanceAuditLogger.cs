using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using process_pipeline.Core.Maintenance.Domain;
using process_pipeline.Models;
using process_pipeline.Utils;

namespace process_pipeline.Core.Maintenance
{
    /// <summary>
    /// 单条动态维护全链路 24 项标准审计快照记录（对应《开发实施计划 v1.0》第 8.2 节审计字段规范）。
    /// </summary>
    public class MaintenanceAuditRecord
    {
        public string TaskId { get; set; } = string.Empty;
        public string ReviewId { get; set; } = string.Empty;
        public string RuleCaseId { get; set; } = string.Empty;
        public string ReviewStatusText { get; set; } = string.Empty;
        public string PlanAHandle { get; set; } = string.Empty;
        public string PlanACategoryText { get; set; } = string.Empty;
        public string PreviousBHandle { get; set; } = string.Empty;
        public string SurveyCHandle { get; set; } = string.Empty;
        public string DiameterAMm { get; set; } = string.Empty;
        public string DiameterBMm { get; set; } = string.Empty;
        public string DiameterCMm { get; set; } = string.Empty;
        public string PlanALengthMeters { get; set; } = string.Empty;
        public string PlanABeforeLayer { get; set; } = string.Empty;
        public string PlanAAfterLayer { get; set; } = string.Empty;
        public string CreatedPlanABlockHandle { get; set; } = string.Empty;
        public string WrittenPlanAGhzt { get; set; } = string.Empty;
        public string WrittenPlanASjly { get; set; } = string.Empty;
        public string PreviousBBeforeLayer { get; set; } = string.Empty;
        public string PreviousBAfterLayer { get; set; } = string.Empty;
        public string PreviousBWidthChange { get; set; } = string.Empty;
        public string PreviousBSjlyChange { get; set; } = string.Empty;
        public string ExecutedTimestamp { get; set; } = string.Empty;
        public string ErrorCode { get; set; } = string.Empty;
        public string Remark { get; set; } = string.Empty;

        public static readonly string[] Standard24Headers =
        {
            "任务批次(task_id)",
            "复核单号(review_id)",
            "规则编号(rule_id)",
            "当前状态",
            "规划管句柄(A_ID)",
            "A规划类别",
            "上版管句柄(B_ID)",
            "勘测管句柄(C_ID)",
            "dA(mm)",
            "dB(mm)",
            "dC(mm)",
            "A长度(m)",
            "A修改前图层",
            "A修改后图层",
            "A新建块句柄",
            "A写入GHZT(中文)",
            "A写入SJLY(代码)",
            "B修改前图层",
            "B修改后图层",
            "B管径变更(前->后)",
            "B来源码变更(前->后)",
            "执行时间",
            "错误码(error_code)",
            "备注说明"
        };

        public string[] ToRowCells()
        {
            return new[]
            {
                TaskId, ReviewId, RuleCaseId, ReviewStatusText,
                PlanAHandle, PlanACategoryText, PreviousBHandle, SurveyCHandle,
                DiameterAMm, DiameterBMm, DiameterCMm, PlanALengthMeters,
                PlanABeforeLayer, PlanAAfterLayer, CreatedPlanABlockHandle,
                WrittenPlanAGhzt, WrittenPlanASjly,
                PreviousBBeforeLayer, PreviousBAfterLayer,
                PreviousBWidthChange, PreviousBSjlyChange,
                ExecutedTimestamp, ErrorCode, Remark
            };
        }
    }

    /// <summary>
    /// 动态维护会话级审计日志记录器与报表工作表构建服务（Stage 8 Commit 8.9）。
    /// </summary>
    public class MaintenanceAuditLogger
    {
        public string TaskId { get; }
        private readonly List<MaintenanceAuditRecord> _records = new List<MaintenanceAuditRecord>();

        public MaintenanceAuditLogger(string taskId = null)
        {
            TaskId = !string.IsNullOrWhiteSpace(taskId)
                ? taskId.Trim()
                : $"MAINT_{DateTime.Now:yyyyMMdd_HHmmss}";
        }

        public IReadOnlyList<MaintenanceAuditRecord> Records => _records;

        public void Clear()
        {
            _records.Clear();
        }

        /// <summary>
        /// 记录一次规则事务执行回执（含成功落盘或异常拦截）。
        /// </summary>
        public MaintenanceAuditRecord LogExecution(CheckIssueItem issueItem, MaintenanceExecutionReceipt receipt)
        {
            var payload = issueItem?.RulePayload as MaintenanceIssuePayload;
            RouteMatchContext ctx = payload?.MatchContext;
            PipeFeature a = ctx?.PlanA;
            PipeFeature b = ctx?.MatchedB;
            PipeFeature c = ctx?.MatchedC;

            string ghzt = string.Empty;
            string sjly = string.Empty;
            if (receipt?.WrittenPlanAAttributes != null)
            {
                receipt.WrittenPlanAAttributes.TryGetValue("GHZT", out ghzt);
                receipt.WrittenPlanAAttributes.TryGetValue("SJLY", out sjly);
            }

            string bWidthChange = "-";
            string bSjlyChange = "-";
            if (receipt != null && receipt.TouchedPreviousB)
            {
                string wBefore = receipt.PreviousBAttributesBefore != null && receipt.PreviousBAttributesBefore.TryGetValue("WIDTH", out string wb) ? wb : "";
                string wAfter = receipt.PreviousBAttributesAfter != null && receipt.PreviousBAttributesAfter.TryGetValue("WIDTH", out string wa) ? wa : "";
                bWidthChange = $"{wBefore} -> {wAfter}";

                string sBefore = receipt.PreviousBAttributesBefore != null && receipt.PreviousBAttributesBefore.TryGetValue("SJLY", out string sb) ? sb : "";
                string sAfter = receipt.PreviousBAttributesAfter != null && receipt.PreviousBAttributesAfter.TryGetValue("SJLY", out string sa) ? sa : "";
                bSjlyChange = $"{sBefore} -> {sAfter}";
            }

            var record = new MaintenanceAuditRecord
            {
                TaskId = TaskId,
                ReviewId = receipt?.ReviewId ?? payload?.ReviewId ?? issueItem?.IssueId ?? string.Empty,
                RuleCaseId = receipt?.ExecutedCaseId ?? payload?.ResolveSelectedCandidate()?.CaseId ?? "-",
                ReviewStatusText = issueItem?.GetStatusDisplayText() ?? (receipt?.Succeeded == true ? "已修复" : "待核查"),
                PlanAHandle = receipt?.PlanAHandle ?? a?.Handle ?? issueItem?.TargetHandle ?? string.Empty,
                PlanACategoryText = FormatCategory(a?.PlanCategory ?? PlanPipeCategory.Unknown),
                PreviousBHandle = !string.IsNullOrWhiteSpace(receipt?.PreviousBHandle) ? receipt.PreviousBHandle : (b?.Handle ?? "-"),
                SurveyCHandle = !string.IsNullOrWhiteSpace(receipt?.SurveyCHandle) ? receipt.SurveyCHandle : (c?.Handle ?? "-"),
                DiameterAMm = a?.Diameter?.WidthMm?.ToString("0", CultureInfo.InvariantCulture) ?? "-",
                DiameterBMm = b?.Diameter?.WidthMm?.ToString("0", CultureInfo.InvariantCulture) ?? "-",
                DiameterCMm = c?.Diameter?.WidthMm?.ToString("0", CultureInfo.InvariantCulture) ?? "-",
                PlanALengthMeters = (receipt != null && receipt.PlanALengthAfter > 0
                    ? receipt.PlanALengthAfter
                    : (a?.GeometryLengthMeters ?? 0.0)).ToString("F2", CultureInfo.InvariantCulture),
                PlanABeforeLayer = receipt?.PlanABeforeLayer ?? a?.LayerName ?? string.Empty,
                PlanAAfterLayer = receipt?.PlanAAfterLayer ?? issueItem?.LayerName ?? string.Empty,
                CreatedPlanABlockHandle = receipt?.CreatedPlanABlockHandle ?? "-",
                WrittenPlanAGhzt = ghzt ?? "-",
                WrittenPlanASjly = sjly ?? "-",
                PreviousBBeforeLayer = receipt?.PreviousBBeforeLayer ?? "-",
                PreviousBAfterLayer = receipt?.PreviousBAfterLayer ?? "-",
                PreviousBWidthChange = bWidthChange,
                PreviousBSjlyChange = bSjlyChange,
                ExecutedTimestamp = (receipt?.ExecutedAtUtc ?? DateTime.UtcNow).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                ErrorCode = !string.IsNullOrWhiteSpace(receipt?.ErrorCode) ? receipt.ErrorCode : (payload?.Evaluation?.ErrorCode ?? string.Empty),
                Remark = receipt?.Message ?? issueItem?.Description ?? string.Empty
            };

            _records.Add(record);
            return record;
        }

        /// <summary>
        /// 基于当前全部动态维护问题列表与已记录的执行日志，构建完整的 24 列“动态维护审计日志”表格数据（包含已执行项与未执行待核查快照）。
        /// </summary>
        public GenericTabularSheetData BuildAuditSheetData(IEnumerable<CheckIssueItem> allMaintIssues = null)
        {
            var rows = new List<string[]>();
            var loggedHandles = new HashSet<string>(
                _records.Select(r => r.PlanAHandle).Where(h => !string.IsNullOrWhiteSpace(h)),
                StringComparer.OrdinalIgnoreCase);

            foreach (MaintenanceAuditRecord rec in _records)
            {
                rows.Add(rec.ToRowCells());
            }

            if (allMaintIssues != null)
            {
                foreach (CheckIssueItem item in allMaintIssues)
                {
                    if (item == null || !(item.RulePayload is MaintenanceIssuePayload mp))
                        continue;

                    string hA = item.TargetHandle ?? mp.MatchContext?.PlanA?.Handle ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(hA) && loggedHandles.Contains(hA))
                        continue;

                    PipeFeature a = mp.MatchContext?.PlanA;
                    PipeFeature b = mp.MatchContext?.MatchedB;
                    PipeFeature c = mp.MatchContext?.MatchedC;
                    ReviewCaseCandidate cand = mp.ResolveSelectedCandidate();

                    var snapshotRec = new MaintenanceAuditRecord
                    {
                        TaskId = TaskId,
                        ReviewId = mp.ReviewId,
                        RuleCaseId = cand?.CaseId ?? "未决",
                        ReviewStatusText = item.GetStatusDisplayText(),
                        PlanAHandle = hA,
                        PlanACategoryText = FormatCategory(a?.PlanCategory ?? PlanPipeCategory.Unknown),
                        PreviousBHandle = b?.Handle ?? "-",
                        SurveyCHandle = c?.Handle ?? "-",
                        DiameterAMm = a?.Diameter?.WidthMm?.ToString("0", CultureInfo.InvariantCulture) ?? "-",
                        DiameterBMm = b?.Diameter?.WidthMm?.ToString("0", CultureInfo.InvariantCulture) ?? "-",
                        DiameterCMm = c?.Diameter?.WidthMm?.ToString("0", CultureInfo.InvariantCulture) ?? "-",
                        PlanALengthMeters = (a?.GeometryLengthMeters ?? 0.0).ToString("F2", CultureInfo.InvariantCulture),
                        PlanABeforeLayer = a?.LayerName ?? item.LayerName ?? string.Empty,
                        PlanAAfterLayer = cand?.TargetPlanLayer ?? "(待执行)",
                        CreatedPlanABlockHandle = "-",
                        WrittenPlanAGhzt = "-",
                        WrittenPlanASjly = "-",
                        PreviousBBeforeLayer = b?.LayerName ?? "-",
                        PreviousBAfterLayer = "-",
                        PreviousBWidthChange = "-",
                        PreviousBSjlyChange = "-",
                        ExecutedTimestamp = "-",
                        ErrorCode = mp.Evaluation?.ErrorCode ?? string.Empty,
                        Remark = item.Description ?? string.Empty
                    };
                    rows.Add(snapshotRec.ToRowCells());
                }
            }

            return new GenericTabularSheetData
            {
                SheetName = "动态维护审计日志",
                ColumnHeaders = MaintenanceAuditRecord.Standard24Headers,
                Rows = rows
            };
        }

        /// <summary>
        /// 将质量校验生成的四类结果图层长度守恒核算表转换为通用导出 Sheet 模型。
        /// </summary>
        public static GenericTabularSheetData BuildLengthAccountingSheetData(MaintenanceQualityReport qualityReport)
        {
            if (qualityReport == null)
                return null;

            string[] headers =
            {
                "结果分类",
                "目标图层 / 守恒结论",
                "管线条数",
                "合计长度(m)",
                "占初始总长比例",
                "规则与核验说明"
            };

            var rows = new List<string[]>();
            foreach (LayerLengthAccountingRow r in qualityReport.AccountingRows)
            {
                rows.Add(new[]
                {
                    r.CategoryName,
                    r.LayerName,
                    r.PipeCount.ToString(CultureInfo.InvariantCulture),
                    r.TotalLengthMeters.ToString("F2", CultureInfo.InvariantCulture),
                    r.PercentageText,
                    r.Note
                });
            }

            return new GenericTabularSheetData
            {
                SheetName = "四类A结果长度核算",
                ColumnHeaders = headers,
                Rows = rows
            };
        }

        private static string FormatCategory(PlanPipeCategory cat)
        {
            switch (cat)
            {
                case PlanPipeCategory.Existing:
                    return "现状管";
                case PlanPipeCategory.PlanNew:
                    return "规划新建";
                case PlanPipeCategory.PlanExpand:
                    return "规划改建";
                default:
                    return "未知";
            }
        }
    }
}
