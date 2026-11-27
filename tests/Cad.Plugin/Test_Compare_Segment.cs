using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using NetTopologySuite.Geometries;
using NLog;
using process_pipeline.Commands;
using process_pipeline.Core;
using process_pipeline.Core.DataSource;
using process_pipeline.Core.PreCheck;
using process_pipeline.Geometry;
using process_pipeline.Models;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Cad.Plugin
{
    /// <summary>
    /// 阶段六 Commit 6.2：规划数据与可编辑上版数据同源覆盖、19 项业务属性对比及双向编辑增量感知无 UI 自动化测试。
    /// 命令：test_compare_segment
    /// </summary>
    public class Test_Compare_Segment : CadCommandBase
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        private int _passCount;
        private int _failCount;

        [CommandMethod("test_compare_segment")]
        public override void Execute()
        {
            _passCount = 0;
            _failCount = 0;

            Logger.Info("========== 开始执行 [test_compare_segment] 规划与可编辑上版数据同源覆盖及 19 项属性双向增量核查测试 ==========");

            string projectRoot = FindProjectRoot();
            string prevDwgPath = Path.Combine(projectRoot, "Data", "上版数据.dwg");
            string planDwgPath = Path.Combine(projectRoot, "Data", "新版数据.dwg");

            AssertTrue(File.Exists(prevDwgPath), $"上版数据图纸文件存在: {prevDwgPath}");
            AssertTrue(File.Exists(planDwgPath), $"规划数据图纸文件存在: {planDwgPath}");

            if (!File.Exists(prevDwgPath) || !File.Exists(planDwgPath))
            {
                Logger.Error("测试图纸缺失，中止 test_compare_segment。");
                return;
            }

            try
            {
                using (Database prevDb = new Database(false, true))
                using (Database planDb = new Database(false, true))
                {
                    prevDb.ReadDwgFile(prevDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                    prevDb.CloseInput(true);

                    planDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                    planDb.CloseInput(true);

                    var session = DocumentSessionManager.GetOrCreateSession(planDb);
                    session.DatasetContext.ClearSessionData();
                    var datasetContext = session.DatasetContext;

                    datasetContext.PreviousDataSource = new DataSourceDescriptor
                    {
                        Kind = DataSourceKind.OpenMdiDocument,
                        InMemoryDatabase = prevDb,
                        FilePath = prevDwgPath,
                        DisplayName = "上版数据.dwg"
                    };

                    var compareSvc = new CompareSegmentService(planDb)
                    {
                        OverridePreviousDatabase = prevDb
                    };

                    // =========================================================================
                    // 场景 1 & 2：验证双向同源折线段覆盖 (CompareCoverage) 与 19 项属性提取/对比
                    // =========================================================================
                    Logger.Info("--- 场景 1 & 2：验证规划数据与上版数据同源覆盖比较及 19 项业务属性继承/对比 ---");

                    var swCheck = Stopwatch.StartNew();
                    Dictionary<ObjectId, CheckIssueItem> initialIssues = compareSvc.CheckAll();
                    swCheck.Stop();

                    CompareSegmentCheckReport report = compareSvc.LastReport;
                    AssertTrue(report != null, $"CompareSegmentService.CheckAll 成功生成结构化核查报告 (耗时={swCheck.ElapsedMilliseconds}ms)");

                    if (report != null)
                    {
                        Logger.Info(
                            $"  [数据集规模统计] 规划多段线={report.TotalPlanPolylines} 条 ({report.TotalPlanSegments} 折线段), " +
                            $"上版多段线={report.TotalPreviousPolylines} 条 ({report.TotalPreviousSegments} 折线段, " +
                            $"具备完整19项属性={report.PreviousPolylinesWithAll19Attrs} 条)");

                        Logger.Info(
                            $"  [双向同源覆盖统计] " +
                            $"Compare(Plan,Prev): 同源覆盖段={report.PlanToPreviousCoverage.CoveredSegments.Count}, 规划新增/改线段={report.PlanToPreviousCoverage.MissingSegments.Count}; " +
                            $"Compare(Prev,Plan): 上版被保留段={report.PreviousToPlanCoverage.CoveredSegments.Count}, 上版缺失/删减段={report.PreviousToPlanCoverage.MissingSegments.Count}");

                        Logger.Info(
                            $"  [同源管线与19项属性对比] 同源配对总数={report.HomologousPairs.Count}, " +
                            $"属性一致={report.ConsistentHomologousPairs.Count}, 属性不符(WIDTH/PD)={report.AttributeMismatchPairs.Count}, " +
                            $"规划新增管段问题={report.PlanUncoveredSegmentIssues.Count}, 上版缺失管段问题={report.PreviousMissingSegmentIssues.Count}, " +
                            $"总问题项(AllIssueItems)={report.AllIssueItems.Count}");

                        foreach (var mm in report.AttributeMismatchPairs.Take(10))
                        {
                            Logger.Info(
                                $"    [同源属性差异明细] 规划管=[{mm.PlanHandle}]({mm.PlanCategoryName}, '{mm.PlanRawLabel}') <-> " +
                                $"上版管=[{mm.PreviousHandle}]({mm.PreviousLayerName}, 重合={mm.OverlapLength:F1}m) -> " +
                                $"{string.Join("；", mm.AttributeDifferences)}");
                        }

                        AssertTrue(report.TotalPlanPolylines == 256 && report.TotalPreviousPolylines == 317,
                            $"准确加载 256 条规划管线与 317 条上版管线 (Plan={report.TotalPlanPolylines}, Prev={report.TotalPreviousPolylines})");

                        AssertTrue(report.PreviousPolylinesWithAll19Attrs == 317,
                            $"全部 317 条上版管线均完整提取并挂载 ws 块的 19 项业务属性 (实际={report.PreviousPolylinesWithAll19Attrs})");

                        AssertTrue(
                            report.PlanToPreviousCoverage.CoveredSegments.Count > 0 &&
                            report.PlanToPreviousCoverage.MissingSegments.Count > 0 &&
                            report.PreviousToPlanCoverage.CoveredSegments.Count > 0 &&
                            report.PreviousToPlanCoverage.MissingSegments.Count > 0,
                            "正向 Compare(Plan,Prev) 与反向 Compare(Prev,Plan) 均准确识别同源覆盖段与新增/缺失折线段");

                        AssertTrue(
                            report.HomologousPairs.Count > 0 &&
                            report.HomologousPairs.All(h => h.Inherited19Attributes != null && h.Inherited19Attributes.Count == 19),
                            $"全部 {report.HomologousPairs.Count} 组同源配对管线均完整继承上版 19 项标准属性 (QSBG..SHAPE_TYPE)");

                        AssertTrue(report.ConsistentHomologousPairs.Count > 0 && report.AttributeMismatchPairs.Count > 0,
                            $"准确区分同源管径一致管线 ({report.ConsistentHomologousPairs.Count} 组) 与同源管径差异管线 ({report.AttributeMismatchPairs.Count} 组)");

                        // Stage 8 Commit 8.1：验证仅比较管径 WIDTH，所有同源差异项 100% 均为管径差异且不含坡度 PD 报错
                        bool allMismatchesAreDiameterOnly = report.AttributeMismatchPairs.All(m =>
                            !m.IsDiameterConsistent &&
                            m.AttributeDifferences.Count == 1 &&
                            m.AttributeDifferences.All(d => d.Contains("管径WIDTH") && !d.Contains("坡度PD")));
                        AssertTrue(allMismatchesAreDiameterOnly,
                            $"严格执行‘只比较管径 WIDTH’规范：全部 {report.AttributeMismatchPairs.Count} 组同源属性差异项均为纯管径差异，不含坡度 PD 报错");

                        AssertTrue(
                            report.PreviousMissingSegmentIssues.Count > 0 &&
                            report.PreviousMissingSegmentIssues.All(i =>
                                i.TargetObjectId.IsNull &&
                                (Math.Abs(i.Location.X) > 1.0 || Math.Abs(i.Location.Y) > 1.0)),
                            $"全部 {report.PreviousMissingSegmentIssues.Count} 条上版缺失管段问题均支持 TargetObjectId == ObjectId.Null 跨图存储并具备有效定位坐标");

                        AssertTrue(session.IssuesById.Count == report.AllIssueItems.Count,
                            $"DocumentCheckSession.IssuesById 完整保存全部 {report.AllIssueItems.Count} 条核查问题（含同管线多子项及 ObjectId.Null 上版缺失项，零键冲突）");
                    }

                    // =========================================================================
                    // 场景 3：验证双向编辑增量感知（方向 A：修改规划文字；方向 B：修改上版 ws 属性块字段）
                    // =========================================================================
                    Logger.Info("--- 场景 3：验证 CompareSegmentService 双向编辑增量感知（修改规划数据 & 修改可编辑上版数据） ---");

                    HomologousPipeComparisonItem testMismatch = report?.AttributeMismatchPairs.FirstOrDefault(m =>
                        !m.IsDiameterConsistent &&
                        m.PlanDiameter.HasValue &&
                        m.PreviousDiameter.HasValue &&
                        datasetContext.PlanPipesByHandle.TryGetValue(m.PlanHandle, out var pInfo) &&
                        !string.IsNullOrWhiteSpace(pInfo.MatchedTextHandle));

                    AssertTrue(testMismatch != null,
                        $"找到用于双向增量验证的同源属性差异管线对: 规划管=[{testMismatch?.PlanHandle}](DN{testMismatch?.PlanDiameter:0}) <-> 上版管=[{testMismatch?.PreviousHandle}](DN{testMismatch?.PreviousDiameter:0})");

                    if (testMismatch != null &&
                        datasetContext.PlanPipesByHandle.TryGetValue(testMismatch.PlanHandle, out EnrichedPlanPipeInfo planInfo))
                    {
                        string targetIssueId = $"CompareSegment:{testMismatch.PlanHandle}:ATTR_0";
                        ObjectId planTextId = FindObjectIdByHandle(planDb, planInfo.MatchedTextHandle);

                        // ---------------------------------------------------------------------
                        // 3.1 方向 A：修改【规划数据】的管径文字标注使其管径与上版一致，但故意附带巨大坡度差异 (-i99.9)
                        //             验证“只比较管径 WIDTH、坡度差异绝不报错”且问题自动归档为 Resolved
                        // ---------------------------------------------------------------------
                        string origPlanText = string.Empty;
                        string alignedPlanText = $"d{testMismatch.PreviousDiameter.Value:0}-i99.9";

                        using (Transaction tr = planDb.TransactionManager.StartTransaction())
                        {
                            Entity txtEnt = tr.GetObject(planTextId, OpenMode.ForWrite) as Entity;
                            if (txtEnt is DBText dbTxt)
                            {
                                origPlanText = dbTxt.TextString;
                                dbTxt.TextString = alignedPlanText;
                            }
                            else if (txtEnt is MText mTxt)
                            {
                                origPlanText = mTxt.Contents;
                                mTxt.Contents = alignedPlanText;
                            }

                            var affectedFromPlanEdit = compareSvc.GetAffectedTargetIds(txtEnt).ToList();
                            AssertTrue(affectedFromPlanEdit.Contains(testMismatch.PlanPipeId),
                                $"[方向 A - 规划端编辑] GetAffectedTargetIds 准确追踪到修改规划文字 [{planInfo.MatchedTextHandle}] 受影响的规划管 [{testMismatch.PlanHandle}]");

                            tr.Commit();
                        }

                        var afterPlanEditIssues = compareSvc.CheckIncremental(
                            new List<ObjectId> { testMismatch.PlanPipeId },
                            initialIssues);

                        bool resolvedByPlanEdit =
                            session.IssuesById.TryGetValue(targetIssueId, out CheckIssueItem itemAfterPlanEdit) &&
                            itemAfterPlanEdit != null &&
                            itemAfterPlanEdit.Status == IssueReviewStatus.Resolved;

                        Logger.Info(
                            $"  [方向 A 增量验证] 修改规划文字 '{origPlanText}' -> '{alignedPlanText}' 后, " +
                            $"问题 [{targetIssueId}] 状态={itemAfterPlanEdit?.Status}, 备注={itemAfterPlanEdit?.Remark}");

                        AssertTrue(resolvedByPlanEdit,
                            $"[方向 A - 规划端编辑] 修改规划文字使管径对齐上版后，CheckIncremental 自动将 [{targetIssueId}] 归档为 Resolved");

                        // 还原规划文字，恢复 Pending 状态
                        using (Transaction tr = planDb.TransactionManager.StartTransaction())
                        {
                            Entity txtEnt = tr.GetObject(planTextId, OpenMode.ForWrite) as Entity;
                            if (txtEnt is DBText dbTxt)
                                dbTxt.TextString = origPlanText;
                            else if (txtEnt is MText mTxt)
                                mTxt.Contents = origPlanText;
                            tr.Commit();
                        }

                        compareSvc.CheckIncremental(new List<ObjectId> { testMismatch.PlanPipeId }, afterPlanEditIssues);
                        AssertTrue(
                            session.IssuesById.TryGetValue(targetIssueId, out CheckIssueItem restoredItem) &&
                            restoredItem?.Status == IssueReviewStatus.Pending,
                            $"[方向 A - 还原验证] 还原规划文字为 '{origPlanText}' 后，问题 [{targetIssueId}] 准确恢复为 Pending");

                        // ---------------------------------------------------------------------
                        // 3.2 方向 B：修改【可编辑上版数据】ws 属性块内的 AttributeReference (WIDTH / PD)
                        // ---------------------------------------------------------------------
                        var prevMatcher = new PipeSpatialMatcher();
                        var prevMatchSummary = prevMatcher.MatchDatabaseBlockAttributes(
                            prevDb,
                            new[] { "0污水-待补测现状管", "0污水-规划新建", "0污水-规划改建", "0污水-已核实需新增" },
                            new[] { "0污水-属性" });

                        ObjectId prevPipeObjId = FindObjectIdByHandle(prevDb, testMismatch.PreviousHandle);
                        PipeAttachmentMatchItem prevBlockMatch = null;
                        if (!prevPipeObjId.IsNull)
                        {
                            prevMatchSummary.MatchByPipeId.TryGetValue(prevPipeObjId, out prevBlockMatch);
                        }

                        ObjectId wsBlockId = prevBlockMatch?.MatchedAttachment?.AttachmentId ?? ObjectId.Null;
                        AssertTrue(!wsBlockId.IsNull && wsBlockId.IsValid,
                            $"[方向 B - 上版端编辑] 定位上版管 [{testMismatch.PreviousHandle}] 配对的 ws 属性块 Handle=[{prevBlockMatch?.MatchedAttachment?.Handle}]");

                        if (!wsBlockId.IsNull && wsBlockId.IsValid)
                        {
                            string origPrevWidthStr = string.Empty;
                            string origPrevSlopeStr = string.Empty;
                            string newPrevWidthStr = $"{testMismatch.PlanDiameter.Value:0}";
                            string newPrevSlopeStr = testMismatch.PlanSlope.HasValue ? $"{testMismatch.PlanSlope.Value:0.##}" : null;

                            using (Transaction tr = prevDb.TransactionManager.StartTransaction())
                            {
                                BlockReference wsBr = tr.GetObject(wsBlockId, OpenMode.ForRead) as BlockReference;
                                AttributeReference widthAttrRef = null;
                                AttributeReference pdAttrRef = null;

                                if (wsBr != null)
                                {
                                    foreach (ObjectId attId in wsBr.AttributeCollection)
                                    {
                                        AttributeReference ar = tr.GetObject(attId, OpenMode.ForWrite) as AttributeReference;
                                        if (ar == null) continue;
                                        if (string.Equals(ar.Tag, "WIDTH", StringComparison.OrdinalIgnoreCase))
                                        {
                                            widthAttrRef = ar;
                                            origPrevWidthStr = ar.TextString;
                                            ar.TextString = newPrevWidthStr;
                                        }
                                        else if (newPrevSlopeStr != null && string.Equals(ar.Tag, "PD", StringComparison.OrdinalIgnoreCase))
                                        {
                                            pdAttrRef = ar;
                                            origPrevSlopeStr = ar.TextString;
                                            ar.TextString = newPrevSlopeStr;
                                        }
                                    }
                                }

                                AssertTrue(widthAttrRef != null,
                                    $"[方向 B - 上版端编辑] 成功修改上版 ws 属性块内 WIDTH 字段 ('{origPrevWidthStr}' -> '{newPrevWidthStr}')");

                                // 验证修改上版 ws 块内 AttributeReference 时：
                                // 1. 自动使 PipeDatasetContext 的上版动态缓存失效 (IsPreviousDataCacheValid = false)
                                // 2. 反向查出同源关联的规划管线 ObjectId
                                var affectedFromPrevEdit = compareSvc.GetAffectedTargetIds(widthAttrRef).ToList();

                                AssertTrue(!datasetContext.IsPreviousDataCacheValid,
                                    "[方向 B - 上版端编辑] 修改上版 ws 属性块字段后，自动触发 PipeDatasetContext.InvalidatePreviousData() 使缓存失效");

                                AssertTrue(affectedFromPrevEdit.Contains(testMismatch.PlanPipeId),
                                    $"[方向 B - 上版端编辑] GetAffectedTargetIds 通过上版 ws 块反向追踪到同源规划管 [{testMismatch.PlanHandle}]");

                                tr.Commit();
                            }

                            var swPrevInc = Stopwatch.StartNew();
                            compareSvc.CheckIncremental(new List<ObjectId> { testMismatch.PlanPipeId }, initialIssues);
                            swPrevInc.Stop();

                            session.IssuesById.TryGetValue(targetIssueId, out CheckIssueItem itemAfterPrevEdit);
                            bool resolvedByPrevEdit =
                                datasetContext.IsPreviousDataCacheValid &&
                                itemAfterPrevEdit != null &&
                                itemAfterPrevEdit.Status == IssueReviewStatus.Resolved;

                            Logger.Info(
                                $"  [方向 B 增量验证] 修改上版 ws 块 WIDTH='{newPrevWidthStr}' 后, " +
                                $"上版缓存已重建={datasetContext.IsPreviousDataCacheValid}, 问题 [{targetIssueId}] 状态={itemAfterPrevEdit?.Status}, " +
                                $"耗时={swPrevInc.ElapsedMilliseconds}ms, 备注={itemAfterPrevEdit?.Remark}");

                            AssertTrue(resolvedByPrevEdit,
                                $"[方向 B - 上版端编辑] 修改上版 ws 属性块字段后，CheckIncremental 自动重载上版数据并将 [{targetIssueId}] 归档为 Resolved");

                            // 还原上版 ws 块字段
                            using (Transaction tr = prevDb.TransactionManager.StartTransaction())
                            {
                                BlockReference wsBr = tr.GetObject(wsBlockId, OpenMode.ForRead) as BlockReference;
                                if (wsBr != null)
                                {
                                    foreach (ObjectId attId in wsBr.AttributeCollection)
                                    {
                                        AttributeReference ar = tr.GetObject(attId, OpenMode.ForWrite) as AttributeReference;
                                        if (ar == null) continue;
                                        if (string.Equals(ar.Tag, "WIDTH", StringComparison.OrdinalIgnoreCase))
                                        {
                                            ar.TextString = origPrevWidthStr;
                                            compareSvc.GetAffectedTargetIds(ar);
                                        }
                                        else if (newPrevSlopeStr != null && string.Equals(ar.Tag, "PD", StringComparison.OrdinalIgnoreCase))
                                        {
                                            ar.TextString = origPrevSlopeStr;
                                        }
                                    }
                                }
                                tr.Commit();
                            }

                            compareSvc.CheckIncremental(new List<ObjectId> { testMismatch.PlanPipeId }, initialIssues);
                            AssertTrue(
                                session.IssuesById.TryGetValue(targetIssueId, out CheckIssueItem restoredAfterPrev) &&
                                restoredAfterPrev?.Status == IssueReviewStatus.Pending,
                                $"[方向 B - 还原验证] 还原上版 ws 属性块字段为 '{origPrevWidthStr}' 后，问题 [{targetIssueId}] 准确恢复为 Pending");
                        }

                        // ============================================================
                        // 场景 4：测试 DataSourceSettingsViewModel 多数据源配置与 ucMainCheckWindow 工具栏核查调度（Commit 6.3）
                        // ============================================================
                        Logger.Info("--- 场景 4：测试 DataSourceSettingsViewModel 与 ucMainCheckWindow 工具栏 [数据源]/[单项核查]/[一键全量核查] (Commit 6.3) ---");

                        string surveyDwgPath = Path.Combine(projectRoot, "Data", "勘测管.dwg");
                        var mockMdiList = new List<process_pipeline.Forms.MdiDocumentOptionItem>
                        {
                            new process_pipeline.Forms.MdiDocumentOptionItem
                            {
                                DisplayName = "上版数据.dwg (内存标签页)",
                                FilePath = prevDwgPath,
                                Database = prevDb,
                                PreviousLayerCurveCount = 317,
                                SurveyLayerCurveCount = 0
                            }
                        };

                        var dsVm = new process_pipeline.Forms.DataSourceSettingsViewModel(
                            planDb,
                            datasetContext,
                            new DataSourceService(),
                            mockMdiList);

                        AssertTrue(dsVm.PlanningCurveCount >= 256,
                            $"[DataSourceSettingsViewModel] 自动识别当前激活主图规划管线曲线数量 >= 256 (实际={dsVm.PlanningCurveCount})");

                        // 切换上版数据为 MDI 已打开文档模式，勘测数据为外部 DWG 文件模式并执行 ConfirmCommand
                        dsVm.SelectedPreviousMdiDoc = mockMdiList[0];
                        dsVm.IsPreviousOpenMdi = true;
                        dsVm.SurveyExternalFilePath = surveyDwgPath;
                        dsVm.IsSurveyExternalFile = true;
                        dsVm.ConfirmCommand.Execute(null);

                        AssertTrue(
                            dsVm.DialogConfirmed &&
                            datasetContext.PreviousDataSource.Kind == DataSourceKind.OpenMdiDocument &&
                            datasetContext.SurveyDataSource.Kind == DataSourceKind.ExternalDwgFile &&
                            string.Equals(CadConfig.DataSources.LastSurveyDataDwgPath, Path.GetFullPath(surveyDwgPath), StringComparison.OrdinalIgnoreCase),
                            "[DataSourceSettingsViewModel] 支持 MDI 文档与外部 DWG 模式切换，ConfirmCommand 同步更新会话上下文与 Config.json 记忆路径");

                        // 验证 MainCheckWindowViewModel 顶部工具栏命令绑定：[数据源]、[单项核查]、[一键全量核查]
                        var mainVm = new process_pipeline.Forms.MainCheckWindowViewModel();
                        AssertTrue(mainVm.Rows.Count == 0,
                            $"[MainCheckWindowViewModel 初始状态] 已清理 Mock 假数据 (PL001~PL003)，初始表格行数={mainVm.Rows.Count} (期望=0)");

                        int dialogLaunchCount = 0;
                        mainVm.CustomDataSourceDialogLauncher = vm =>
                        {
                            dialogLaunchCount++;
                            vm.PreviousExternalFilePath = prevDwgPath;
                            vm.SurveyExternalFilePath = surveyDwgPath;
                            return vm.ConfirmAndSave();
                        };

                        mainVm.ExecuteOpenDataSourceSettings(planDb);
                        AssertTrue(dialogLaunchCount == 1,
                            "[ucMainCheckWindow 工具栏] 点击 [数据源] 按钮正常触发 DataSourceSettingsViewModel 配置流程");

                        // 测试 [单项核查]：选择 PlanDataCheck 单项执行（会话保留已有 CompareSegment 记录，新增合入的 CheckPlan 记录精确为 13 条：4 颜色冲突 + 3 退化零长度线 + 6 无入库标记 0污水-* 残留图元）
                        mainVm.SelectedSingleRule = mainVm.AvailableSingleRules.FirstOrDefault(r =>
                            string.Equals(r.RuleId, PlanDataCheckService.DefaultRuleId, StringComparison.OrdinalIgnoreCase));
                        var singleRuleIssues = mainVm.ExecuteRunSingleCheck(planDb, null, showPalette: false);
                        int checkPlanCountInSingleRun = singleRuleIssues?.Count(i =>
                            i != null && string.Equals(i.RuleId, PlanDataCheckService.DefaultRuleId, StringComparison.OrdinalIgnoreCase)) ?? 0;
                        AssertTrue(
                            singleRuleIssues != null && checkPlanCountInSingleRun == 13 && singleRuleIssues.Count > 13,
                            $"[ucMainCheckWindow 工具栏] 执行 [单项核查 - 规划数据自检] 成功合入 {checkPlanCountInSingleRun} 条自检记录并保留原会话共 {singleRuleIssues?.Count ?? 0} 条记录");

                        // 测试 [一键基础核查 (CHKBASE)]：顺序执行 3 项纯基础核查规则（CHKCUR + CHKATTR + CHKFLOW），同时保留会话已有 CompareSegment 记录
                        var fullSummary = mainVm.ExecuteRunFullCheck(planDb, null, showPalette: false);
                        Logger.Info(
                            $"  [一键基础核查汇总] 执行规则数={fullSummary.ExecutedRuleIds.Count} ({string.Join(", ", fullSummary.ExecutedRuleIds)}), " +
                            $"总问题条目数={fullSummary.AllMergedIssues.Count}, 面板表格行数={mainVm.Rows.Count}, 耗时={fullSummary.ElapsedMilliseconds}ms");

                        AssertTrue(
                            fullSummary.ExecutedRuleIds.Count == 3 &&
                            session.ActiveRules.Count == 3 &&
                            mainVm.Rows.Count == fullSummary.AllMergedIssues.Count &&
                            mainVm.Rows.Count > 100,
                            $"[ucMainCheckWindow 工具栏] 执行 [一键基础核查 (CHKBASE)] 成功串联全部 3 项纯基础核查规则并汇聚 {mainVm.Rows.Count} 条记录至主核查面板");

                        int fullRowCountBeforeCheckPlan = mainVm.Rows.Count;
                        var planCheckCmdSvc = new PlanDataCheckService(planDb, null) { SuppressBlockingDialog = true };
                        var planCheckCmdResult = planCheckCmdSvc.CheckAll();
                        session.MergeRuleIssues(planCheckCmdSvc.RuleId, planCheckCmdResult, isIncremental: false);
                        mainVm.UpdateFromIssueItems(session.GetAllIssueItems(), isIncremental: false);
                        mainVm.ActivateRuleInView(planCheckCmdSvc.RuleId);
                        AssertTrue(
                            mainVm.Rows.Count == fullRowCountBeforeCheckPlan &&
                            string.Equals(mainVm.SelectedTreeNode?.RuleNameFilter, PlanDataCheckService.DefaultRuleName, StringComparison.OrdinalIgnoreCase),
                            $"[多规则并存保护] 基础核查后再单独执行 CHKCUR，全表 {mainVm.Rows.Count} 条记录 100% 完整保留，且导航树自动聚焦 [{mainVm.SelectedTreeNode?.Name}]");

                        // 9.4 验证多规则并存时单管线增量重算隔离（Case 5：修复管线 139 颜色合规后 CheckPlan:139:0 自动归档为 Resolved，同时不覆盖 139 的 CompareSegment 记录、不伪造 FlowArrow:139:0）
                        ObjectId pipe139Id = ObjectId.Null;
                        if (session.IssuesById.TryGetValue("CheckPlan:139:0", out var checkPlan139Issue) && checkPlan139Issue != null)
                        {
                            pipe139Id = checkPlan139Issue.TargetObjectId;
                        }
                        AssertTrue(
                            !pipe139Id.IsNull && checkPlan139Issue.Status == IssueReviewStatus.Pending,
                            $"[多规则增量前置] 管线 [139] 初始存在 CheckPlan:139:0 (Status={checkPlan139Issue?.Status})");

                        using (Transaction trFixColor = planDb.TransactionManager.StartTransaction())
                        {
                            var ent139 = trFixColor.GetObject(pipe139Id, OpenMode.ForWrite) as Entity;
                            if (ent139 != null)
                            {
                                ent139.ColorIndex = 256; // ByLayer 合规颜色
                            }
                            trFixColor.Commit();
                        }

                        var affectedPipe139List = new List<ObjectId> { pipe139Id };
                        foreach (ICheckRule activeRule in session.ActiveRules.Values.Where(r => r != null).ToList())
                        {
                            var sameRuleDict = session.GetRuleIssueDictionary(activeRule.RuleId);
                            var incResult = activeRule.CheckIncremental(affectedPipe139List, sameRuleDict);
                            if (incResult != null && CheckPipelineCoordinator.IsDictionaryBasedRule(activeRule.RuleId))
                            {
                                session.MergeRuleIssues(activeRule.RuleId, incResult, isIncremental: true);
                            }
                        }
                        mainVm.UpdateFromIssueItems(session.GetAllIssueItems(), isIncremental: true);

                        bool checkPlan139Resolved =
                            session.IssuesById.TryGetValue("CheckPlan:139:0", out var updatedCheckPlan139) &&
                            updatedCheckPlan139 != null &&
                            updatedCheckPlan139.Status == IssueReviewStatus.Resolved;
                        bool compareSeg139Intact =
                            session.IssuesById.Values.Any(i =>
                                i != null &&
                                string.Equals(i.RuleId, CompareSegmentService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(i.TargetHandle, "139", StringComparison.OrdinalIgnoreCase) &&
                                i.Status == IssueReviewStatus.Pending);
                        bool noPhantomFlowArrow139 = !session.IssuesById.ContainsKey("FlowArrow:139:0");

                        AssertTrue(
                            checkPlan139Resolved && compareSeg139Intact && noPhantomFlowArrow139,
                            $"[多规则增量重算隔离] 修改管线 [139] 为 ByLayer 后：CheckPlan:139:0 Status={updatedCheckPlan139?.Status}，CompareSegment(139) 保持 Pending={compareSeg139Intact}，无伪造 FlowArrow:139:0={noPhantomFlowArrow139}");

                        // 恢复管线 139 原始颜色（ACI=3）以便后续测试环境干净
                        using (Transaction trRestoreColor = planDb.TransactionManager.StartTransaction())
                        {
                            var ent139 = trRestoreColor.GetObject(pipe139Id, OpenMode.ForWrite) as Entity;
                            if (ent139 != null)
                            {
                                ent139.ColorIndex = 3;
                            }
                            trRestoreColor.Commit();
                        }

                        // ──────────────────────────────────────────────────
                        // 10. Commit 6.4：空图纸顶层统一预核查拦截（Fail-Fast）与多弹窗合并验证
                        // ──────────────────────────────────────────────────
                        Logger.Info("[测试阶段 10] 验证空图纸顶层统一预核查拦截（Fail-Fast）与单次合并提示...");
                        using (Database emptyDb = new Database(true, true))
                        {
                            var emptySessionBefore = DocumentSessionManager.GetOrCreateSession(emptyDb);
                            mainVm.SwitchActiveDatabase(emptyDb);
                            AssertTrue(
                                mainVm.Rows.Count == 0 &&
                                mainVm.TreeNodes.Count == 1 &&
                                mainVm.TreeNodes[0].Name == "暂未执行核查" &&
                                mainVm.TreeNodes[0].Children.Count == 0 &&
                                mainVm.StatusText == "当前文档尚未执行核查，请点击工具栏【一键基础核查】或【单项核查】",
                                $"[多文档切换未核查占位状态] 切换至未执行过核查的图纸时，左侧树仅显示单行无子节点占位项 [{mainVm.TreeNodes.FirstOrDefault()?.Name}] (TreeNodes.Count={mainVm.TreeNodes.Count})，状态栏提示={mainVm.StatusText}");

                            mainVm.RefreshByRule(emptyDb);
                            AssertTrue(
                                emptySessionBefore.ActiveRules.Count == 0 &&
                                emptySessionBefore.ActiveRule == null &&
                                mainVm.StatusText != null &&
                                mainVm.StatusText.Contains("尚未执行过核查规则"),
                                $"[空会话刷新保护] 未执行过核查的文档调用 RefreshByRule 不伪造默认规则 (ActiveRules={emptySessionBefore.ActiveRules.Count}，StatusText={mainVm.StatusText})");

                            mainVm.SwitchActiveDatabase(planDb);
                            var emptyPreCheck = PreCheckService.ValidateFullPipelinePreConditions(emptyDb, showDialogOnBlocking: false);
                            AssertTrue(
                                emptyPreCheck != null &&
                                emptyPreCheck.HasBlockingIssues &&
                                emptyPreCheck.BlockingItems.Count == 1 &&
                                emptyPreCheck.BlockingItems[0].Code == "FULL_CHECK_PLAN_DATA_EMPTY",
                                "[顶层统一预核查] 空图纸触发唯一一条合并预核查阻断项 (FULL_CHECK_PLAN_DATA_EMPTY)，避免连续弹出 3 个对话框");

                            var emptyFullSummary = CheckPipelineCoordinator.ExecuteFullPipelineCheck(
                                emptyDb,
                                ed: null,
                                allowInteractiveDialog: false,
                                showPalette: false);

                            AssertTrue(
                                emptyFullSummary != null &&
                                emptyFullSummary.PreCheckBlocked &&
                                emptyFullSummary.ExecutedRuleIds.Count == 0 &&
                                emptyFullSummary.AllMergedIssues.Count == 0,
                                "[顶层统一预核查] 空图纸执行 ExecuteFullPipelineCheck 立即触发 Fail-Fast 阻断，后续子规则执行数=0");

                            // ──────────────────────────────────────────────────
                            // 11. Commit 6.5：CadMessageDialog 的 AutoCAD 2019 Dark / Light 双主题适配验证
                            // ──────────────────────────────────────────────────
                            Logger.Info("[测试阶段 11] 验证 CadMessageDialog 在 AutoCAD 2019 Dark / Light 两种主题下的样式与资源切换...");
                            string mergedMsg = emptyPreCheck.FormatBlockingDialogMessage();
                            var msgDialog = new process_pipeline.Forms.CadMessageDialog(
                                "管线综合核查 - 数据预检提示",
                                mergedMsg,
                                process_pipeline.Forms.DialogConfig.Get(process_pipeline.Utils.MessageBoxType.Warning));

                            msgDialog.ApplyTheme("Dark");
                            var darkWinBg = msgDialog.TryFindResource("Brush.Dialog.WindowBackground") as System.Windows.Media.SolidColorBrush;
                            var darkCardBg = msgDialog.TryFindResource("Brush.Dialog.HintCardBackground") as System.Windows.Media.SolidColorBrush;
                            AssertTrue(
                                msgDialog.ActiveThemeName == "Dark" &&
                                darkWinBg != null && darkWinBg.Color.ToString().Equals("#FF4A4A4A", StringComparison.OrdinalIgnoreCase) &&
                                darkCardBg != null && darkCardBg.Color.ToString().Equals("#FF525252", StringComparison.OrdinalIgnoreCase),
                                $"[CadMessageDialog 深色主题] COLORTHEME=0(Dark) 下窗口背景={darkWinBg?.Color} (#FF4A4A4A)，内嵌卡片背景={darkCardBg?.Color} (#FF525252)");

                            msgDialog.ApplyTheme("Light");
                            var lightWinBg = msgDialog.TryFindResource("Brush.Dialog.WindowBackground") as System.Windows.Media.SolidColorBrush;
                            var lightCardBg = msgDialog.TryFindResource("Brush.Dialog.HintCardBackground") as System.Windows.Media.SolidColorBrush;
                            AssertTrue(
                                msgDialog.ActiveThemeName == "Light" &&
                                lightWinBg != null && lightWinBg.Color.ToString().Equals("#FFE6E6E6", StringComparison.OrdinalIgnoreCase) &&
                                lightCardBg != null && lightCardBg.Color.ToString().Equals("#FFF7F7F7", StringComparison.OrdinalIgnoreCase),
                                $"[CadMessageDialog 浅色主题] COLORTHEME=1(Light) 下窗口背景={lightWinBg?.Color} (#FFE6E6E6)，内嵌卡片背景={lightCardBg?.Color} (#FFF7F7F7)");

                            msgDialog.Close();

                            // ──────────────────────────────────────────────────
                            // 12. Commit 6.6：空图纸阻断跨图比对（杜绝 316 条上版缺失假阳性）与面板残留清空验证
                            // ──────────────────────────────────────────────────
                            Logger.Info("[测试阶段 12] 验证空图纸下 CompareSegment / MatchPipe 短路阻断与主面板残留清空...");
                            var emptyCompareSvc = new CompareSegmentService(emptyDb, null)
                            {
                                OverridePreviousDatabase = prevDb
                            };
                            var emptyCompareMap = emptyCompareSvc.CheckAll();
                            AssertTrue(
                                emptyCompareMap != null &&
                                emptyCompareMap.Count == 0 &&
                                emptyCompareSvc.LastReport != null &&
                                emptyCompareSvc.LastReport.AllIssueItems.Count == 0,
                                "[空图纸跨图比对阻断] 空主图下 CompareSegmentService 立即短路返回 0 条问题，杜绝把 316 条上版管线误报为缺失");

                            var emptyMatchPipeSvc = new MatchPipeService(emptyDb, null);
                            var emptyMatchPipeMap = emptyMatchPipeSvc.CheckAll();
                            AssertTrue(
                                emptyMatchPipeMap != null &&
                                emptyMatchPipeMap.Count == 0 &&
                                emptyMatchPipeSvc.LastReport != null &&
                                emptyMatchPipeSvc.LastReport.AllIssueItems.Count == 0,
                                "[空图纸跨图匹配阻断] 空主图下 MatchPipeService 立即短路返回 0 条问题");

                            var emptyVmSummary = mainVm.ExecuteRunFullCheck(emptyDb, null, showPalette: false);
                            AssertTrue(
                                emptyVmSummary.PreCheckBlocked &&
                                mainVm.Rows.Count == 0,
                                $"[主面板空图纸清空] 在空图纸上执行全量核查后，主核查面板残留记录已清空 (Rows.Count={mainVm.Rows.Count})");
                        }
                    }
                }
            }
            catch (System.Exception ex)
            {
                _failCount++;
                Logger.Error(ex, "[test_compare_segment] 执行过程中发生未捕获异常");
            }

            if (_failCount == 0)
            {
                Logger.Info($"========== [test_compare_segment] 测试全部通过：通过 {_passCount} 项，失败 0 项。 ==========");
            }
            else
            {
                Logger.Error($"========== [test_compare_segment] 测试完成：通过 {_passCount} 项，失败 {_failCount} 项。 ==========");
            }
        }

        private static ObjectId FindObjectIdByHandle(Database db, string handleStr)
        {
            if (db == null || string.IsNullOrWhiteSpace(handleStr))
                return ObjectId.Null;

            try
            {
                long val = Convert.ToInt64(handleStr.Trim(), 16);
                Handle h = new Handle(val);
                if (db.TryGetObjectId(h, out ObjectId id))
                {
                    return id;
                }
            }
            catch
            {
                // 忽略非法句柄
            }
            return ObjectId.Null;
        }

        private void AssertTrue(bool condition, string message)
        {
            if (condition)
            {
                _passCount++;
                Logger.Info($"  [PASS] {message}");
            }
            else
            {
                _failCount++;
                Logger.Error($"  [FAIL] {message}");
            }
        }

        private static string FindProjectRoot()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            for (int i = 0; i < 6; i++)
            {
                if (File.Exists(Path.Combine(dir, "process_pipeline.csproj")) ||
                    Directory.Exists(Path.Combine(dir, "Data")))
                {
                    return dir;
                }
                DirectoryInfo parent = Directory.GetParent(dir);
                if (parent == null) break;
                dir = parent.FullName;
            }
            return @"D:\Codes\Tools\process_pipeline";
        }
    }
}
