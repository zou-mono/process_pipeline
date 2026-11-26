using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using process_pipeline.Core.Config;
using Database = Autodesk.AutoCAD.DatabaseServices.Database;

namespace process_pipeline.Core.Maintenance
{
    /// <summary>
    /// 四类 A 结果图层及未处理层的长度核算明细行（供质量校验与 Excel“四类A结果长度核算”工作表使用）。
    /// </summary>
    public class LayerLengthAccountingRow
    {
        public string CategoryName { get; set; } = string.Empty;
        public string LayerName { get; set; } = string.Empty;
        public int PipeCount { get; set; }
        public double TotalLengthMeters { get; set; }
        public string PercentageText { get; set; } = "0.00%";
        public string Note { get; set; } = string.Empty;
    }

    /// <summary>
    /// 年度动态维护成果六项必检质量与长度守恒核验报告（Stage 8 Commit 8.9，覆盖《开发实施计划 v1.0》第 8.1 节与 T17）。
    /// </summary>
    public class MaintenanceQualityReport
    {
        public bool IsAllPassed =>
            IsAllPlanAttributed &&
            IsLengthConserved &&
            IsAttributeLinkValid &&
            AreAttributeValuesValid &&
            NoConflictingEditsOnSameB;

        public string PrimaryErrorCode { get; set; } = string.Empty;

        // 必检 1：全量归属核验
        public bool IsAllPlanAttributed { get; set; } = true;
        public int InitialPlanCount { get; set; }
        public int FourResultLayersCount { get; set; }
        public int UnprocessedPlanCount { get; set; }
        public List<string> MissingOrUnaccountedHandles { get; set; } = new List<string>();

        // 必检 2：四类 A 结果图层长度守恒核验（E007 / T17）
        public bool IsLengthConserved { get; set; } = true;
        public double InitialTotalPlanLengthMeters { get; set; }
        public double ResultNoChangeLengthMeters { get; set; }
        public double ResultAdjustedLengthMeters { get; set; }
        public double ResultNewlyAddedLengthMeters { get; set; }
        public double ResultImplementedLengthMeters { get; set; }
        public double FourResultLayersTotalLengthMeters =>
            ResultNoChangeLengthMeters +
            ResultAdjustedLengthMeters +
            ResultNewlyAddedLengthMeters +
            ResultImplementedLengthMeters;
        public double UnprocessedPlanLengthMeters { get; set; }
        public double AccountedTotalLengthMeters => FourResultLayersTotalLengthMeters + UnprocessedPlanLengthMeters;
        public double LengthDeltaMeters => AccountedTotalLengthMeters - InitialTotalPlanLengthMeters;
        public double ToleranceMeters { get; set; }
        public List<string> LengthAnomalyHandles { get; set; } = new List<string>();
        public List<LayerLengthAccountingRow> AccountingRows { get; set; } = new List<LayerLengthAccountingRow>();

        // 必检 3：1线:1块 图属关联完整性
        public bool IsAttributeLinkValid { get; set; } = true;
        public List<string> InvalidLinkMessages { get; set; } = new List<string>();

        // 必检 4：核心属性值（WIDTH/GHZT中文/SJLY数字码）准确性
        public bool AreAttributeValuesValid { get; set; } = true;
        public List<string> InvalidValueMessages { get; set; } = new List<string>();

        // 必检 5：同一条 B 无多重冲突修改
        public bool NoConflictingEditsOnSameB { get; set; } = true;
        public List<string> ConflictingBHandles { get; set; } = new List<string>();

        public string SummaryMessage { get; set; } = string.Empty;
    }

    /// <summary>
    /// 年度动态维护成果质量与长度守恒核验服务（Stage 8 Commit 8.9）。
    /// 
    /// 六项核心必检：
    /// 1. 全量归属核验：初始规划管线 A 100% 落入四类结果图层或保留在未处理/已忽略清单中，无遗漏蒸发；
    /// 2. 长度守恒核验（E007 / T17）：∑(四类结果层 A 长度) + ∑(未处理层 A 长度) == ∑(初始 A 总长度)，超容差输出 E007 与异常句柄明细；
    /// 3. 图属 1:1 关联核验：A.dwg 需新增/CASE-07 管线及 B.dwg 有效管线均具备唯一合法专业属性块；
    /// 4. 字段值规范核验：WIDTH > 0、GHZT 为合法中文描述、SJLY 为合法数字代码("1"/"2"/"3"，严禁写入中文)；
    /// 5. 上版 B 防冲突核验：同一条 B 未被多条规则执行相互矛盾的图层/属性改写；
    /// 6. 提供 SJLY 数字代码 -> 业务含义/原始规划名称的还原辅助映射（支撑 GIS 属性表导出）。
    /// </summary>
    public class MaintenanceQualityChecker
    {
        public const string ErrorLengthConservationFailed = "E007";

        private readonly MaintenanceRuleSettings _settings;
        private readonly IAttributeLinkAdapter _linkAdapter;

        public MaintenanceQualityChecker(
            MaintenanceRuleSettings settings = null,
            IAttributeLinkAdapter linkAdapter = null)
        {
            _settings = settings ?? CadConfig.Maintenance ?? new MaintenanceRuleSettings();
            _linkAdapter = linkAdapter ?? new CadAttributeLinkAdapter();
        }

        /// <summary>
        /// 对当前主图 A.dwg 及同步更新后的 B.dwg 执行完整六项质量与长度守恒核验。
        /// </summary>
        public MaintenanceQualityReport VerifyOutcomes(
            Database planDb,
            IDictionary<string, double> initialPlanLengthsByHandle,
            IEnumerable<MaintenanceExecutionReceipt> executedReceipts = null,
            string previousDwgPath = null,
            Database explicitPreviousDb = null,
            string specialtyCode = null)
        {
            if (planDb == null)
                throw new ArgumentNullException(nameof(planDb));

            SpecialtyMaintenanceProfile profile = _settings.GetSpecialtyProfile(specialtyCode);
            double tol = _settings.LengthConservationToleranceMeters > 0
                ? _settings.LengthConservationToleranceMeters
                : 0.05;

            var initialMap = initialPlanLengthsByHandle != null
                ? new Dictionary<string, double>(initialPlanLengthsByHandle, StringComparer.OrdinalIgnoreCase)
                : CollectTrackedPlanLengthsFromRoleXData(planDb);

            var receipts = (executedReceipts ?? Enumerable.Empty<MaintenanceExecutionReceipt>())
                .Where(r => r != null && r.Succeeded && !r.SkippedAsAlreadyExecuted)
                .ToList();

            var report = new MaintenanceQualityReport
            {
                InitialPlanCount = initialMap.Count,
                InitialTotalPlanLengthMeters = initialMap.Values.Sum(),
                ToleranceMeters = tol
            };

            var validGhztSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                _settings.GhztValues.PlanNew,
                _settings.GhztValues.PlanExpand,
                _settings.GhztValues.PendingExisting
            };
            var validSjlySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                _settings.SjlyCodes.NoChange,
                _settings.SjlyCodes.Adjusted,
                _settings.SjlyCodes.NewlyAdded
            };

            int cntNoChange = 0, cntAdjusted = 0, cntNewlyAdded = 0, cntImpl = 0, cntUnproc = 0;

            // 1 & 2. 扫描主图 A.dwg 中所有受控规划管线句柄，核算四类结果图层归属与几何长度守恒（T17 / E007）
            using (OpenCloseTransaction tr = planDb.TransactionManager.StartOpenCloseTransaction())
            {
                foreach (var kvp in initialMap)
                {
                    string handle = kvp.Key;
                    double expectedLen = kvp.Value;

                    ObjectId oid = CadMaintenanceExecutor.TryResolveObjectIdByHandle(planDb, handle);
                    if (oid.IsNull || !oid.IsValid || oid.IsErased)
                    {
                        report.IsAllPlanAttributed = false;
                        report.MissingOrUnaccountedHandles.Add(handle);
                        report.LengthAnomalyHandles.Add($"{handle}(已丢失/删除, 初始={expectedLen:F2}m)");
                        continue;
                    }

                    Entity ent = tr.GetObject(oid, OpenMode.ForRead, false) as Entity;
                    if (ent == null || ent.IsErased)
                    {
                        report.IsAllPlanAttributed = false;
                        report.MissingOrUnaccountedHandles.Add(handle);
                        report.LengthAnomalyHandles.Add($"{handle}(已删除, 初始={expectedLen:F2}m)");
                        continue;
                    }

                    double curLen = ReadCurveLength(ent);
                    if (Math.Abs(curLen - expectedLen) > tol)
                    {
                        report.LengthAnomalyHandles.Add($"{handle}(初始={expectedLen:F2}m, 当前={curLen:F2}m)");
                    }

                    string layer = (ent.Layer ?? string.Empty).Trim();
                    if (string.Equals(layer, profile.ResultNoChangeLayer, StringComparison.OrdinalIgnoreCase))
                    {
                        cntNoChange++;
                        report.ResultNoChangeLengthMeters += curLen;
                    }
                    else if (string.Equals(layer, profile.ResultAdjustedLayer, StringComparison.OrdinalIgnoreCase))
                    {
                        cntAdjusted++;
                        report.ResultAdjustedLengthMeters += curLen;
                    }
                    else if (string.Equals(layer, profile.ResultNewlyAddedLayer, StringComparison.OrdinalIgnoreCase))
                    {
                        cntNewlyAdded++;
                        report.ResultNewlyAddedLengthMeters += curLen;
                    }
                    else if (string.Equals(layer, profile.ResultImplementedLayer, StringComparison.OrdinalIgnoreCase))
                    {
                        cntImpl++;
                        report.ResultImplementedLengthMeters += curLen;
                    }
                    else
                    {
                        cntUnproc++;
                        report.UnprocessedPlanLengthMeters += curLen;
                    }
                }
            }

            report.FourResultLayersCount = cntNoChange + cntAdjusted + cntNewlyAdded + cntImpl;
            report.UnprocessedPlanCount = cntUnproc;

            if (Math.Abs(report.LengthDeltaMeters) > tol || report.LengthAnomalyHandles.Count > 0)
            {
                report.IsLengthConserved = false;
                report.PrimaryErrorCode = ErrorLengthConservationFailed;
            }

            BuildAccountingTable(report, profile, cntNoChange, cntAdjusted, cntNewlyAdded, cntImpl, cntUnproc);

            // 3 & 4. 校验 A.dwg 新建属性块的 1:1 唯一关联与字段值合法性
            var planLinks = _linkAdapter.ResolveAndValidateDatabaseLinks(
                planDb,
                new[] { profile.ResultNewlyAddedLayer, profile.ResultAdjustedLayer },
                new[] { profile.AttributeLayer });

            var case06Handles = new HashSet<string>(
                receipts.Where(r => string.Equals(r.ExecutedCaseId, "CASE-06", StringComparison.OrdinalIgnoreCase))
                        .Select(r => r.PlanAHandle),
                StringComparer.OrdinalIgnoreCase);

            foreach (string trackedHandle in initialMap.Keys)
            {
                if (!planLinks.TryGetValue(trackedHandle, out AttributeLinkResolution linkRes))
                    continue;

                // CASE-06 更新的是 B.dwg 中的属性块，不在 A.dwg 中建块
                if (case06Handles.Contains(trackedHandle))
                    continue;

                if (!linkRes.IsValidUniqueLink)
                {
                    report.IsAttributeLinkValid = false;
                    report.InvalidLinkMessages.Add($"A[{trackedHandle}] 缺少唯一属性块关联：{linkRes.DiagnosticMessage}");
                    continue;
                }

                ValidateWrittenBlockAttributes($"A[{trackedHandle}]", linkRes.Attributes, validGhztSet, validSjlySet, report);
            }

            // 校验 B.dwg 有效管线图层的 1:1 图属关联完整性
            Database prevDb = explicitPreviousDb;
            bool disposePrev = false;
            try
            {
                if (prevDb == null && !string.IsNullOrWhiteSpace(previousDwgPath) && File.Exists(previousDwgPath))
                {
                    prevDb = new Database(false, true);
                    prevDb.ReadDwgFile(Path.GetFullPath(previousDwgPath), FileOpenMode.OpenForReadAndAllShare, true, "");
                    prevDb.CloseInput(true);
                    disposePrev = true;
                }

                if (prevDb != null)
                {
                    var prevLinks = _linkAdapter.ResolveAndValidateDatabaseLinks(
                        prevDb,
                        profile.PreviousPipeLayers,
                        new[] { profile.AttributeLayer });

                    foreach (var kvp in prevLinks)
                    {
                        if (!kvp.Value.IsValidUniqueLink)
                        {
                            report.IsAttributeLinkValid = false;
                            report.InvalidLinkMessages.Add($"B[{kvp.Key}] 图属关联异常：{kvp.Value.DiagnosticMessage}");
                        }
                    }
                }
            }
            finally
            {
                if (disposePrev && prevDb != null)
                {
                    prevDb.Dispose();
                }
            }

            // 校验回执中更新过 B 的字段值与同一 B 冲突修改检测（必检 4 & 5）
            var actionsPerB = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (MaintenanceExecutionReceipt rec in receipts)
            {
                if (!rec.TouchedPreviousB || string.IsNullOrWhiteSpace(rec.PreviousBHandle))
                    continue;

                if (!actionsPerB.TryGetValue(rec.PreviousBHandle, out var caseSet))
                {
                    caseSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    actionsPerB[rec.PreviousBHandle] = caseSet;
                }
                caseSet.Add(rec.ExecutedCaseId);

                if (rec.PreviousBAttributesAfter != null &&
                    rec.PreviousBAttributesAfter.TryGetValue("SJLY", out string bSjly) &&
                    validSjlySet.Contains(bSjly))
                {
                    if (rec.PreviousBAttributesAfter.TryGetValue("WIDTH", out string bW) &&
                        (!double.TryParse(bW, out double parsedBW) || parsedBW <= 0))
                    {
                        report.AreAttributeValuesValid = false;
                        report.InvalidValueMessages.Add($"B[{rec.PreviousBHandle}] 更新后 WIDTH='{bW}' 非法");
                    }
                }
            }

            foreach (var kvp in actionsPerB)
            {
                if (kvp.Value.Count > 1)
                {
                    report.NoConflictingEditsOnSameB = false;
                    report.ConflictingBHandles.Add($"{kvp.Key}({string.Join("/", kvp.Value)})");
                }
            }

            if (string.IsNullOrEmpty(report.PrimaryErrorCode) && !report.IsAllPassed)
            {
                report.PrimaryErrorCode = !report.IsAttributeLinkValid
                    ? CadAttributeLinkAdapter.ErrorInvalidAttributeLink
                    : CadMaintenanceExecutor.ErrorTransactionFailed;
            }

            report.SummaryMessage = BuildSummaryText(report);
            return report;
        }

        /// <summary>
        /// 将属性块中的 SJLY 数字代码（"1"/"2"/"3"）还原为业务中文含义或原始规划来源名称（支撑 GIS 导出表展示）。
        /// </summary>
        public string MapSjlyCodeToDisplayName(string sjlyCode, string originalPlanningSourceName = null)
        {
            string prefix;
            if (string.Equals(sjlyCode, _settings.SjlyCodes.NoChange, StringComparison.OrdinalIgnoreCase))
                prefix = "已核实无调整";
            else if (string.Equals(sjlyCode, _settings.SjlyCodes.Adjusted, StringComparison.OrdinalIgnoreCase))
                prefix = "已核实有调整";
            else if (string.Equals(sjlyCode, _settings.SjlyCodes.NewlyAdded, StringComparison.OrdinalIgnoreCase))
                prefix = "已核实需新增";
            else
                return sjlyCode ?? string.Empty;

            return string.IsNullOrWhiteSpace(originalPlanningSourceName)
                ? prefix
                : $"{prefix}（{originalPlanningSourceName}）";
        }

        private static void ValidateWrittenBlockAttributes(
            string entityLabel,
            IDictionary<string, string> attrs,
            HashSet<string> validGhzt,
            HashSet<string> validSjly,
            MaintenanceQualityReport report)
        {
            if (attrs == null)
            {
                report.AreAttributeValuesValid = false;
                report.InvalidValueMessages.Add($"{entityLabel} 属性字典为空");
                return;
            }

            if (!attrs.TryGetValue("WIDTH", out string wStr) || !double.TryParse(wStr, out double wVal) || wVal <= 0)
            {
                report.AreAttributeValuesValid = false;
                report.InvalidValueMessages.Add($"{entityLabel} WIDTH='{wStr}' 非正数");
            }

            if (!attrs.TryGetValue("GHZT", out string ghzt) || !validGhzt.Contains(ghzt.Trim()))
            {
                report.AreAttributeValuesValid = false;
                report.InvalidValueMessages.Add($"{entityLabel} GHZT='{ghzt}' 不符合标准中文值");
            }

            if (!attrs.TryGetValue("SJLY", out string sjly) || !validSjly.Contains(sjly.Trim()))
            {
                report.AreAttributeValuesValid = false;
                report.InvalidValueMessages.Add($"{entityLabel} SJLY='{sjly}' 必须为数字代码 1/2/3");
            }
        }

        private static void BuildAccountingTable(
            MaintenanceQualityReport report,
            SpecialtyMaintenanceProfile profile,
            int cntNoChange,
            int cntAdjusted,
            int cntNewlyAdded,
            int cntImpl,
            int cntUnproc)
        {
            double initTotal = report.InitialTotalPlanLengthMeters;
            string Pct(double val) => initTotal > 1e-6 ? $"{(val / initTotal * 100.0):F2}%" : "0.00%";

            report.AccountingRows.Add(new LayerLengthAccountingRow
            {
                CategoryName = "已核实无调整",
                LayerName = profile.ResultNoChangeLayer,
                PipeCount = cntNoChange,
                TotalLengthMeters = report.ResultNoChangeLengthMeters,
                PercentageText = Pct(report.ResultNoChangeLengthMeters),
                Note = "CASE-01 / CASE-04（不新建A属性块）"
            });
            report.AccountingRows.Add(new LayerLengthAccountingRow
            {
                CategoryName = "已核实有调整",
                LayerName = profile.ResultAdjustedLayer,
                PipeCount = cntAdjusted,
                TotalLengthMeters = report.ResultAdjustedLengthMeters,
                PercentageText = Pct(report.ResultAdjustedLengthMeters),
                Note = "CASE-06（更新B原块）/ CASE-07（A建块+旧B待补测）"
            });
            report.AccountingRows.Add(new LayerLengthAccountingRow
            {
                CategoryName = "已核实需新增",
                LayerName = profile.ResultNewlyAddedLayer,
                PipeCount = cntNewlyAdded,
                TotalLengthMeters = report.ResultNewlyAddedLengthMeters,
                PercentageText = Pct(report.ResultNewlyAddedLengthMeters),
                Note = "CASE-02 / 03 / 05 / 08（A新建19项属性块）"
            });
            report.AccountingRows.Add(new LayerLengthAccountingRow
            {
                CategoryName = "规划已实施",
                LayerName = profile.ResultImplementedLayer,
                PipeCount = cntImpl,
                TotalLengthMeters = report.ResultImplementedLengthMeters,
                PercentageText = Pct(report.ResultImplementedLengthMeters),
                Note = "CASE-09（现状勘测已达标实施）"
            });
            report.AccountingRows.Add(new LayerLengthAccountingRow
            {
                CategoryName = "未处理/待核查保留",
                LayerName = "原规划图层",
                PipeCount = cntUnproc,
                TotalLengthMeters = report.UnprocessedPlanLengthMeters,
                PercentageText = Pct(report.UnprocessedPlanLengthMeters),
                Note = "待人工确认或已忽略项"
            });
            report.AccountingRows.Add(new LayerLengthAccountingRow
            {
                CategoryName = "核算总计 vs 初始规划总长",
                LayerName = report.IsLengthConserved ? "守恒通过" : $"失衡异常 ({ErrorLengthConservationFailed})",
                PipeCount = report.FourResultLayersCount + report.UnprocessedPlanCount,
                TotalLengthMeters = report.AccountedTotalLengthMeters,
                PercentageText = Pct(report.AccountedTotalLengthMeters),
                Note = $"初始总长={initTotal:F2}m，偏差 ΔL={report.LengthDeltaMeters:+0.00;-0.00;0.00}m（容差 ±{report.ToleranceMeters:F2}m）"
            });
        }

        private static Dictionary<string, double> CollectTrackedPlanLengthsFromRoleXData(Database planDb)
        {
            var dict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            using (OpenCloseTransaction tr = planDb.TransactionManager.StartOpenCloseTransaction())
            {
                BlockTable bt = (BlockTable)tr.GetObject(planDb.BlockTableId, OpenMode.ForRead);
                BlockTableRecord ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                foreach (ObjectId oid in ms)
                {
                    if (oid.IsNull || oid.IsErased) continue;
                    if (tr.GetObject(oid, OpenMode.ForRead, false) is Entity ent)
                    {
                        SourceRoleRecord rec = SourceRoleRegistry.ReadRoleFromXData(ent);
                        if (rec != null && rec.Role == PipeSourceRole.PlanA)
                        {
                            double baselineLen = rec.CommittedLengthMeters.HasValue && rec.CommittedLengthMeters.Value > 0
                                ? rec.CommittedLengthMeters.Value
                                : ReadCurveLength(ent);
                            dict[oid.Handle.ToString()] = baselineLen;
                        }
                    }
                }
            }
            return dict;
        }

        private static double ReadCurveLength(Entity ent)
        {
            if (ent is Polyline pl) return pl.Length;
            if (ent is Line ln) return ln.Length;
            if (ent is Curve cv)
            {
                try { return cv.GetDistanceAtParameter(cv.EndParam) - cv.GetDistanceAtParameter(cv.StartParam); }
                catch { return 0.0; }
            }
            return 0.0;
        }

        private static string BuildSummaryText(MaintenanceQualityReport r)
        {
            if (r.IsAllPassed)
            {
                return $"质量与长度守恒核验通过：初始规划 {r.InitialPlanCount} 条 ({r.InitialTotalPlanLengthMeters:F2}m)，" +
                       $"已归入四类结果层 {r.FourResultLayersCount} 条 ({r.FourResultLayersTotalLengthMeters:F2}m)，" +
                       $"未处理 {r.UnprocessedPlanCount} 条 ({r.UnprocessedPlanLengthMeters:F2}m)，长度偏差 ΔL={r.LengthDeltaMeters:+0.00;-0.00;0.00}m。";
            }

            var reasons = new List<string>();
            if (!r.IsLengthConserved)
                reasons.Add($"[{ErrorLengthConservationFailed}] 长度不守恒(ΔL={r.LengthDeltaMeters:+0.00;-0.00;0.00}m，异常管线={string.Join(",", r.LengthAnomalyHandles.Take(5))})");
            if (!r.IsAllPlanAttributed)
                reasons.Add($"丢失管线 {r.MissingOrUnaccountedHandles.Count} 条");
            if (!r.IsAttributeLinkValid)
                reasons.Add($"图属关联异常 {r.InvalidLinkMessages.Count} 处");
            if (!r.AreAttributeValuesValid)
                reasons.Add($"字段值不合规 {r.InvalidValueMessages.Count} 处");
            if (!r.NoConflictingEditsOnSameB)
                reasons.Add($"B 冲突修改 {r.ConflictingBHandles.Count} 处");

            return "质量核验发现异常：" + string.Join("；", reasons);
        }
    }
}
