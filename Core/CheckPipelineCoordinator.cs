using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using process_pipeline.Commands;
using process_pipeline.Core.Config;
using process_pipeline.Core.DataSource;
using process_pipeline.Core.Maintenance;
using process_pipeline.Core.PreCheck;
using process_pipeline.Forms;
using process_pipeline.Models;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;
using AcadDb = Autodesk.AutoCAD.DatabaseServices;

namespace process_pipeline.Core
{
    /// <summary>
    /// 单项核查规则下拉选择项模型（供 ucMainCheckWindow 顶部工具栏绑定，Stage 6 Commit 6.3）。
    /// </summary>
    public class CheckRuleOptionItem
    {
        public string RuleId { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string CommandName { get; set; } = string.Empty;
        public bool RequiresPreviousData { get; set; }
        public bool RequiresSurveyData { get; set; }
        public bool IncludeInFullCheck { get; set; } = true;

        public override string ToString() => DisplayName;
    }

    /// <summary>
    /// 一键全量核查执行汇总结果（Stage 6 Commit 6.3）。
    /// </summary>
    public class FullPipelineCheckSummary
    {
        public bool PreCheckBlocked { get; set; }
        public bool DataSourcesReady { get; set; }
        public bool DialogShown { get; set; }
        public DataSourceDescriptor PreviousDataSource { get; set; }
        public DataSourceDescriptor SurveyDataSource { get; set; }
        public List<string> ExecutedRuleIds { get; } = new List<string>();
        public Dictionary<string, int> IssueCountByRuleId { get; } =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<CheckIssueItem> AllMergedIssues { get; set; } = Array.Empty<CheckIssueItem>();
        public long ElapsedMilliseconds { get; set; }
    }

    /// <summary>
    /// 管线核查统一调度协调器（Stage 6 Commit 6.3，MVVM 核心业务编排层）。
    /// 
    /// 职责说明：
    /// 1. 统一收拢 `CHECKPIPE`、`MATCHPIPE`、`COMPARESEGMENT` 以及 `ucMainCheckWindow` 工具栏
    ///    `[数据源]`、`[一键全量核查]`、`[单项核查]` 的业务调度逻辑，实现 UI 表现层与核查算法的彻底解耦。
    /// 2. 执行跨图核查规则前，先走 <see cref="DataSourceService"/> 三级智能嗅探（同图图层 -> 已打开 MDI 文档 -> Config.json 记忆路径）；
    ///    仅当无法自动确定有效数据源（或用户主动点击 `[数据源]` 按钮）时，才弹出 <see cref="DataSourceSettingsWindow"/>。
    /// </summary>
    public static class CheckPipelineCoordinator
    {
        public const string FlowArrowRuleId = "FlowArrow";

        /// <summary>
        /// 供无头测试环境显式开启“确认数据源或执行跨图核查时自动挂载 Overlay Xref”行为验证（Stage 9 Commit 9.3）。
        /// 交互式 AutoCAD 环境下对当前活动文档默认自动开启。
        /// </summary>
        public static bool ForceAutoAttachOverlayXrefsForTesting { get; set; }

        private static readonly IReadOnlyList<CheckRuleOptionItem> _ruleOptions = new List<CheckRuleOptionItem>
        {
            new CheckRuleOptionItem
            {
                RuleId = PlanDataCheckService.DefaultRuleId,
                DisplayName = "1. 新版数据核查 (CHKCUR)",
                CommandName = "CHKCUR",
                RequiresPreviousData = false,
                RequiresSurveyData = false,
                IncludeInFullCheck = true
            },
            new CheckRuleOptionItem
            {
                RuleId = MatchGroupService.DefaultRuleId,
                DisplayName = "2. 图属标注核查 (CHKATTR)",
                CommandName = "CHKATTR",
                RequiresPreviousData = false,
                RequiresSurveyData = false,
                IncludeInFullCheck = true
            },
            new CheckRuleOptionItem
            {
                RuleId = FlowArrowRuleId,
                DisplayName = "3. 流向箭头核查 (CHKFLOW)",
                CommandName = "CHKFLOW",
                RequiresPreviousData = false,
                RequiresSurveyData = false,
                IncludeInFullCheck = true
            },
            new CheckRuleOptionItem
            {
                RuleId = MaintainPipeService.DefaultRuleId,
                DisplayName = "4. 业务规则核查 (CHKRULE)",
                CommandName = "CHKRULE",
                RequiresPreviousData = true,
                RequiresSurveyData = true,
                IncludeInFullCheck = false
            },
            new CheckRuleOptionItem
            {
                RuleId = QualityCheckService.DefaultRuleId,
                DisplayName = "5. 成果质量核验 (CHKQUAL)",
                CommandName = "CHKQUAL",
                RequiresPreviousData = false,
                RequiresSurveyData = false,
                IncludeInFullCheck = false
            }
        };

        /// <summary>
        /// 获取全部单项核查规则候选项。
        /// </summary>
        public static IReadOnlyList<CheckRuleOptionItem> GetAvailableRuleOptions() => _ruleOptions;

        /// <summary>
        /// 生成当前会话数据源状态的简短文本摘要（供工具栏提示与状态栏展示）。
        /// </summary>
        public static string FormatDataSourceSummary(PipeDatasetContext context)
        {
            if (context == null)
                return "数据源: 未初始化";

            string prevText = context.PreviousDataSource != null && context.PreviousDataSource.IsValid
                ? context.PreviousDataSource.DisplayName
                : "未就绪";
            string surveyText = context.SurveyDataSource != null && context.SurveyDataSource.IsValid
                ? context.SurveyDataSource.DisplayName
                : "未就绪";

            return $"数据源: 上版[{prevText}] | 勘测[{surveyText}]";
        }

        /// <summary>
        /// 主动打开多数据源配置窗口（供工具栏 `[数据源]` 按钮调用，支持测试环境注入自定义回调）。
        /// </summary>
        public static bool OpenDataSourceSettings(
            AcadDb.Database planDb = null,
            PipeDatasetContext datasetContext = null,
            Func<DataSourceSettingsViewModel, bool> customDialogLauncher = null)
        {
            AcadDb.Database targetDb = planDb ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (targetDb == null)
                return false;

            var session = DocumentSessionManager.GetOrCreateSession(targetDb);
            var ctx = datasetContext ?? session?.DatasetContext ?? new PipeDatasetContext();
            var dataSourceSvc = new DataSourceService();
            var vm = new DataSourceSettingsViewModel(targetDb, ctx, dataSourceSvc);

            if (customDialogLauncher != null)
            {
                bool customOk = customDialogLauncher(vm);
                if (customOk && ShouldAutoAttachOverlayXrefs(targetDb))
                {
                    TryEnsureOverlayXrefs(targetDb, ctx, includePrevious: true, includeSurvey: true, forceVisible: true);
                }
                return customOk;
            }

            if (ConfigManager.IsHeadlessOrSuppressedUi)
            {
                bool headlessOk = vm.ConfirmAndSave();
                if (headlessOk && ShouldAutoAttachOverlayXrefs(targetDb))
                {
                    TryEnsureOverlayXrefs(targetDb, ctx, includePrevious: true, includeSurvey: true, forceVisible: true);
                }
                return headlessOk;
            }

            var win = new DataSourceSettingsWindow(vm);
            try
            {
                win.SetOwner();
            }
            catch
            {
                // 忽略句柄绑定异常
            }

            bool? dialogResult = AcadApp.ShowModalWindow(win);
            bool confirmed = dialogResult == true || vm.DialogConfirmed;
            if (confirmed && ShouldAutoAttachOverlayXrefs(targetDb))
            {
                TryEnsureOverlayXrefs(targetDb, ctx, includePrevious: true, includeSurvey: true, forceVisible: true);
            }
            return confirmed;
        }

        /// <summary>
        /// 判断指定主图数据库在当前运行环境下是否应当自动挂载覆盖型外部参照底图（Stage 9 Commit 9.3）。
        /// </summary>
        public static bool ShouldAutoAttachOverlayXrefs(AcadDb.Database db)
        {
            if (db == null)
                return false;
            if (ForceAutoAttachOverlayXrefsForTesting)
                return true;
            if (ConfigManager.IsHeadlessOrSuppressedUi)
                return false;

            try
            {
                return WorkbenchXrefManager.IsSameDatabase(AcadApp.DocumentManager?.MdiActiveDocument?.Database, db);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 安全为指定规划主图按需挂载或刷新上版 B / 勘测 C 覆盖型外部参照（异常与告警输出至命令行，不阻断核查算法）。
        /// </summary>
        public static List<ManagedXrefInfo> TryEnsureOverlayXrefs(
            AcadDb.Database planDb,
            PipeDatasetContext datasetContext,
            bool includePrevious,
            bool includeSurvey,
            bool forceVisible = false,
            Editor ed = null)
        {
            if (planDb == null || datasetContext == null || (!includePrevious && !includeSurvey))
                return new List<ManagedXrefInfo>();

            Editor activeEd = ed;
            if (activeEd == null && !ConfigManager.IsHeadlessOrSuppressedUi)
            {
                try { activeEd = AcadApp.DocumentManager?.MdiActiveDocument?.Editor; } catch { }
            }

            try
            {
                var xrefMgr = new WorkbenchXrefManager();
                var attached = xrefMgr.EnsureDataSourceOverlayXrefs(
                    planDb,
                    datasetContext,
                    includePrevious: includePrevious,
                    includeSurvey: includeSurvey,
                    forceVisible: forceVisible);

                if (xrefMgr.LastWarnings.Count > 0)
                {
                    activeEd?.WriteMessage($"\n[参考底图] {string.Join("；", xrefMgr.LastWarnings)}\n");
                }

                if (attached.Count > 0 && !ConfigManager.IsHeadlessOrSuppressedUi)
                {
                    try { palCheckPipe.Instance.SyncReferenceXrefToolbarState(planDb); } catch { }
                }

                return attached;
            }
            catch (Exception ex)
            {
                activeEd?.WriteMessage($"\n[参考底图] 外部参照自动挂载异常：{ex.Message}\n");
                return new List<ManagedXrefInfo>();
            }
        }

        /// <summary>
        /// 静默自动探测并按需挂载两套覆盖型外部参照（REF_上版数据 与 REF_勘测数据，不弹模态框阻断主流程）。
        /// 仅在当前图纸为规划图纸（含至少 1 条标准规划管线）时挂载参考底图，避免直接打开上版/勘测图单图核查时反向挂载外部参照。
        /// </summary>
        public static List<ManagedXrefInfo> TrySilentlyResolveAndAttachReferenceXrefs(
            AcadDb.Database planDb,
            PipeDatasetContext datasetContext = null,
            Editor ed = null,
            bool forceVisible = false)
        {
            if (planDb == null)
                return new List<ManagedXrefInfo>();

            var session = DocumentSessionManager.GetOrCreateSession(planDb);
            var ctx = datasetContext ?? session?.DatasetContext ?? new PipeDatasetContext();
            var dataSourceSvc = new DataSourceService();

            bool prevReady = dataSourceSvc.TryAutoResolveDataSources(planDb, ctx, needPreviousData: true, needSurveyData: false);
            bool surveyReady = dataSourceSvc.TryAutoResolveDataSources(planDb, ctx, needPreviousData: false, needSurveyData: true);

            if (prevReady || surveyReady)
            {
                dataSourceSvc.RememberDataSourcePaths(
                    prevReady ? ctx.PreviousDataSource : null,
                    surveyReady ? ctx.SurveyDataSource : null,
                    saveImmediately: true);

                if (ShouldAutoAttachOverlayXrefs(planDb) && HasAnyPlanningPipeEntity(planDb))
                {
                    return TryEnsureOverlayXrefs(
                        planDb,
                        ctx,
                        includePrevious: prevReady,
                        includeSurvey: surveyReady,
                        forceVisible: forceVisible,
                        ed: ed);
                }
            }

            return new List<ManagedXrefInfo>();
        }

        private static bool HasAnyPlanningPipeEntity(AcadDb.Database db)
        {
            if (db == null)
                return false;

            var planLayers = CadConfig.PlanningData.GetAllPipeLayers();
            if (planLayers == null || planLayers.Count == 0)
                return false;

            return DataSourceService.CountCurveEntitiesOnLayers(db, planLayers, stopAtCount: 1) > 0;
        }

        /// <summary>
        /// 确保跨图核查所需的参考数据源就绪：
        /// 1. 先通过 <see cref="DataSourceService"/> 自动三级嗅探；
        /// 2. 若未能自动确定有效数据源，则按需弹出数据源配置窗口让用户确认或指定路径。
        /// </summary>
        public static bool EnsureDataSourcesReady(
            AcadDb.Database planDb,
            PipeDatasetContext datasetContext,
            bool needPreviousData,
            bool needSurveyData,
            out bool dialogShown,
            bool allowInteractiveDialog = true,
            Func<DataSourceSettingsViewModel, bool> customDialogLauncher = null)
        {
            dialogShown = false;
            if (planDb == null)
                return false;

            if (!needPreviousData && !needSurveyData)
                return true;

            var session = DocumentSessionManager.GetOrCreateSession(planDb);
            var ctx = datasetContext ?? session?.DatasetContext ?? new PipeDatasetContext();
            var dataSourceSvc = new DataSourceService();

            bool autoResolved = dataSourceSvc.TryAutoResolveDataSources(
                planDb,
                ctx,
                needPreviousData: needPreviousData,
                needSurveyData: needSurveyData);

            if (autoResolved)
            {
                dataSourceSvc.RememberDataSourcePaths(
                    needPreviousData ? ctx.PreviousDataSource : null,
                    needSurveyData ? ctx.SurveyDataSource : null,
                    saveImmediately: true);
                if (ShouldAutoAttachOverlayXrefs(planDb))
                {
                    TryEnsureOverlayXrefs(planDb, ctx, includePrevious: needPreviousData, includeSurvey: needSurveyData, forceVisible: false);
                }
                return true;
            }

            if (!allowInteractiveDialog && customDialogLauncher == null)
            {
                return false;
            }

            if (customDialogLauncher != null || !ConfigManager.IsHeadlessOrSuppressedUi)
            {
                dialogShown = true;
                bool confirmed = OpenDataSourceSettings(planDb, ctx, customDialogLauncher);
                if (!confirmed)
                    return false;
            }

            bool prevOk = !needPreviousData || (ctx.PreviousDataSource != null && ctx.PreviousDataSource.IsValid);
            bool surveyOk = !needSurveyData || (ctx.SurveyDataSource != null && ctx.SurveyDataSource.IsValid);
            if (prevOk && surveyOk && ShouldAutoAttachOverlayXrefs(planDb))
            {
                TryEnsureOverlayXrefs(planDb, ctx, includePrevious: needPreviousData, includeSurvey: needSurveyData, forceVisible: false);
            }
            return prevOk && surveyOk;
        }

        /// <summary>
        /// 根据规则 ID 创建对应的 <see cref="ICheckRule"/> 实例。
        /// </summary>
        public static ICheckRule CreateRuleInstance(
            string ruleId,
            AcadDb.Database db,
            Editor ed,
            bool suppressBlockingDialog = false)
        {
            if (db == null)
                return null;

            if (string.Equals(ruleId, PlanDataCheckService.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
            {
                return new PlanDataCheckService(db, ed)
                {
                    SuppressBlockingDialog = suppressBlockingDialog
                };
            }

            if (string.Equals(ruleId, MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
            {
                return new MatchGroupService(db, ed)
                {
                    SuppressBlockingDialog = suppressBlockingDialog
                };
            }

            if (string.Equals(ruleId, FlowArrowRuleId, StringComparison.OrdinalIgnoreCase))
            {
                return new FlowArrowService(db, ed, useEditor: false)
                {
                    SuppressBlockingDialog = suppressBlockingDialog
                };
            }

            if (string.Equals(ruleId, MatchPipeService.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
            {
                return new MatchPipeService(db, ed);
            }

            if (string.Equals(ruleId, CompareSegmentService.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
            {
                var geometryFactory = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory();
                return new CompareSegmentService(db, ed, geometryFactory);
            }

            if (string.Equals(ruleId, MaintainPipeService.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
            {
                return new MaintainPipeService(db, ed);
            }

            if (string.Equals(ruleId, QualityCheckService.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
            {
                return new QualityCheckService(db, ed);
            }

            return null;
        }

        /// <summary>
        /// 执行单项核查规则（支持单文档规则直接运行、跨图规则先自动嗅探再按需弹窗配置）。
        /// </summary>
        public static IReadOnlyList<CheckIssueItem> ExecuteSingleRule(
            AcadDb.Database db,
            Editor ed,
            string ruleId,
            out bool dialogShown,
            bool allowInteractiveDialog = true,
            bool showPalette = true,
            Func<DataSourceSettingsViewModel, bool> customDialogLauncher = null,
            ProgressContext progress = null)
        {
            return ExecuteSingleRule(
                db,
                ed,
                ruleId,
                out dialogShown,
                out _,
                allowInteractiveDialog,
                showPalette,
                customDialogLauncher,
                progress);
        }

        public static IReadOnlyList<CheckIssueItem> ExecuteSingleRule(
            AcadDb.Database db,
            Editor ed,
            string ruleId,
            out bool dialogShown,
            out bool ruleExecuted,
            bool allowInteractiveDialog = true,
            bool showPalette = true,
            Func<DataSourceSettingsViewModel, bool> customDialogLauncher = null,
            ProgressContext progress = null)
        {
            dialogShown = false;
            ruleExecuted = false;
            if (db == null || string.IsNullOrWhiteSpace(ruleId))
                return Array.Empty<CheckIssueItem>();

            var session = DocumentSessionManager.GetOrCreateSession(db);
            var ctx = session?.DatasetContext ?? new PipeDatasetContext();

            CheckRuleOptionItem option = _ruleOptions.FirstOrDefault(r =>
                string.Equals(r.RuleId, ruleId, StringComparison.OrdinalIgnoreCase));

            bool needPrev = option?.RequiresPreviousData ??
                            string.Equals(ruleId, CompareSegmentService.DefaultRuleId, StringComparison.OrdinalIgnoreCase);
            bool needSurvey = option?.RequiresSurveyData ??
                              string.Equals(ruleId, MatchPipeService.DefaultRuleId, StringComparison.OrdinalIgnoreCase);

            if (needPrev || needSurvey)
            {
                // 跨图规则前置拦截：先确认当前主图存在有效规划管线数据，无数据时只弹 1 个预检提示框并直接终止本项规则（保留当前文档已有其他规则会话数据）
                PreCheckSummary planPreCheck = PreCheckService.ValidateFullPipelinePreConditions(
                    db,
                    showDialogOnBlocking: allowInteractiveDialog && !ConfigManager.IsHeadlessOrSuppressedUi);

                if (planPreCheck.HasBlockingIssues)
                {
                    ed?.WriteMessage($"\n[{ruleId}] 当前图纸未检测到有效规划管线数据，已中止核查。\n");
                    return session?.GetAllIssueItems() ?? Array.Empty<CheckIssueItem>();
                }

                bool ready = EnsureDataSourcesReady(
                    db,
                    ctx,
                    needPreviousData: needPrev,
                    needSurveyData: needSurvey,
                    out dialogShown,
                    allowInteractiveDialog: allowInteractiveDialog,
                    customDialogLauncher: customDialogLauncher);

                if (!ready)
                {
                    ed?.WriteMessage($"\n[{ruleId}] 数据源未就绪，已跳过该跨图核查规则。\n");
                    return session?.GetAllIssueItems() ?? Array.Empty<CheckIssueItem>();
                }

                if (!needPrev || !needSurvey)
                {
                    // 仅强制要求单侧数据源的跨图命令（如 CHKSURV / CHKPREV），静默补齐另一套参考底图挂载
                    TrySilentlyResolveAndAttachReferenceXrefs(db, ctx, ed);
                }
            }
            else
            {
                // 所有基础核查与质检命令（CHKCUR / CHKATTR / CHKFLOW / CHKQUAL）执行时，
                // 在规划主图上静默探测并默认加载两套参考底图（REF_上版数据 与 REF_勘测数据），不弹窗阻断
                TrySilentlyResolveAndAttachReferenceXrefs(db, ctx, ed);
            }

            ICheckRule rule = CreateRuleInstance(ruleId, db, ed, suppressBlockingDialog: false);
            if (rule == null)
                return session?.GetAllIssueItems() ?? Array.Empty<CheckIssueItem>();

            string ruleTitle = option?.DisplayName ?? rule.RuleName ?? ruleId;
            using (ProgressContext ownedProgress = progress == null
                ? ProgressContext.StartScope($"正在执行 [{ruleTitle}]")
                : null)
            {
                ProgressContext activeProgress = progress ?? ownedProgress;
                Dictionary<ObjectId, CheckIssueItem> ruleResult;
                try
                {
                    ruleResult = rule.CheckAll(activeProgress);
                }
                catch (OperationCanceledException)
                {
                    ed?.WriteMessage($"\n*** [{ruleTitle}] 已由用户中途取消 ***\n");
                    return session?.GetAllIssueItems() ?? Array.Empty<CheckIssueItem>();
                }

                if (activeProgress != null && activeProgress.IsCancelled)
                {
                    ed?.WriteMessage($"\n*** [{ruleTitle}] 已由用户中途取消 ***\n");
                    return session?.GetAllIssueItems() ?? Array.Empty<CheckIssueItem>();
                }

                if (ruleResult == null)
                {
                    // 子规则因前置数据缺失返回 null 时直接终止（严禁弹出主核查面板或清空当前文档已有的其他规则核查结果）
                    return session?.GetAllIssueItems() ?? Array.Empty<CheckIssueItem>();
                }

                ruleExecuted = true;
                session?.RegisterActiveRule(rule);

                // 单实体单问题字典规则（FlowArrow / MatchGroup / PlanDataCheck）统一合并至 session.IssuesById
                if (session != null && IsDictionaryBasedRule(rule.RuleId))
                {
                    session.MergeRuleIssues(rule.RuleId, ruleResult, isIncremental: false);
                }

                var allIssues = session?.GetAllIssueItems() ??
                                (IReadOnlyList<CheckIssueItem>)(ruleResult.Values.ToList());

                if (showPalette && !ConfigManager.IsHeadlessOrSuppressedUi)
                {
                    palCheckPipe.Instance.ShowIssueItems(allIssues, rule.RuleId);
                }

                return allIssues;
            }
        }

        public static bool IsDictionaryBasedRule(string ruleId)
        {
            return string.Equals(ruleId, FlowArrowRuleId, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(ruleId, MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(ruleId, PlanDataCheckService.DefaultRuleId, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 执行一键全量综合核查（串联规划自检、图属文字配对、流向箭头、规划vs勘测管径匹配、规划vs上版覆盖与19项属性比对）。
        /// </summary>
        public static FullPipelineCheckSummary ExecuteFullPipelineCheck(
            AcadDb.Database db,
            Editor ed,
            bool allowInteractiveDialog = true,
            bool showPalette = true,
            Func<DataSourceSettingsViewModel, bool> customDialogLauncher = null,
            ProgressContext progress = null)
        {
            var summary = new FullPipelineCheckSummary();
            if (db == null)
                return summary;

            var sw = Stopwatch.StartNew();
            var session = DocumentSessionManager.GetOrCreateSession(db);
            var ctx = session?.DatasetContext ?? new PipeDatasetContext();

            // 0. 顶层统一前置预核查（Stage 6 Commit 6.4 & Commit 6.6）：
            // 若当前主图未加载任何有效规划管线，仅弹出 1 个合并提示框并立即中止（Fail-Fast），
            // 清空当前文档会话残留数据且严禁弹出主核查面板 ucMainCheckWindow（若面板此前已停靠打开则清空其表格）
            PreCheckSummary preCheck = PreCheckService.ValidateFullPipelinePreConditions(
                db,
                showDialogOnBlocking: allowInteractiveDialog && !ConfigManager.IsHeadlessOrSuppressedUi);

            if (preCheck.HasBlockingIssues)
            {
                summary.PreCheckBlocked = true;
                session?.ClearAll();
                if (!ConfigManager.IsHeadlessOrSuppressedUi && palCheckPipe.Instance.IsVisible)
                {
                    palCheckPipe.Instance.UpdateIssueItems(Array.Empty<CheckIssueItem>(), isIncremental: false);
                }
                sw.Stop();
                summary.ElapsedMilliseconds = sw.ElapsedMilliseconds;
                ed?.WriteMessage("\n[一键基础核查] 当前图纸未检测到合规的规划管线数据，已中止核查。\n");
                return summary;
            }

            // 1. 静默嗅探已配置的上版数据与勘测数据并按需挂载参考底图（Stage 10 Commit 10.1：未配置外部源亦不弹模态框阻断基础体检）
            var dataSourceSvc = new DataSourceService();
            bool prevReady = dataSourceSvc.TryAutoResolveDataSources(db, ctx, needPreviousData: true, needSurveyData: false);
            bool surveyReady = dataSourceSvc.TryAutoResolveDataSources(db, ctx, needPreviousData: false, needSurveyData: true);

            if (prevReady || surveyReady)
            {
                dataSourceSvc.RememberDataSourcePaths(
                    prevReady ? ctx.PreviousDataSource : null,
                    surveyReady ? ctx.SurveyDataSource : null,
                    saveImmediately: true);

                if (ShouldAutoAttachOverlayXrefs(db))
                {
                    TryEnsureOverlayXrefs(db, ctx, includePrevious: prevReady, includeSurvey: surveyReady, forceVisible: false, ed: ed);
                }
            }

            summary.DataSourcesReady = prevReady || surveyReady;
            summary.DialogShown = false;
            summary.PreviousDataSource = ctx.PreviousDataSource;
            summary.SurveyDataSource = ctx.SurveyDataSource;

            // 2. 依次调度三项纯基础核查规则（CHKCUR 新版数据 + CHKATTR 图属标注 + CHKFLOW 流向箭头）并合并至当前文档会话
            var fullCheckOptions = _ruleOptions.Where(o => o.IncludeInFullCheck).ToList();
            using (ProgressContext ownedProgress = progress == null
                ? ProgressContext.StartScope("正在执行一键基础核查")
                : null)
            {
                ProgressContext activeProgress = progress ?? ownedProgress;
                int totalRuleCount = fullCheckOptions.Count;

                for (int ruleIdx = 0; ruleIdx < totalRuleCount; ruleIdx++)
                {
                    CheckRuleOptionItem opt = fullCheckOptions[ruleIdx];
                    if (activeProgress != null && activeProgress.IsCancelled)
                    {
                        ed?.WriteMessage("\n*** [一键基础核查] 已由用户中途取消 ***\n");
                        break;
                    }

                    if (opt.RequiresSurveyData && (ctx.SurveyDataSource == null || !ctx.SurveyDataSource.IsValid))
                    {
                        ed?.WriteMessage($"\n[一键基础核查] 勘测数据源未就绪，已跳过 [{opt.DisplayName}]。");
                        continue;
                    }

                    if (opt.RequiresPreviousData && (ctx.PreviousDataSource == null || !ctx.PreviousDataSource.IsValid))
                    {
                        ed?.WriteMessage($"\n[一键基础核查] 上版数据源未就绪，已跳过 [{opt.DisplayName}]。");
                        continue;
                    }

                    ICheckRule rule = CreateRuleInstance(opt.RuleId, db, ed, suppressBlockingDialog: true);
                    if (rule == null)
                        continue;

                    activeProgress?.SetStage($"正在执行基础核查 ({ruleIdx + 1}/{totalRuleCount}): {opt.DisplayName}");

                    Dictionary<ObjectId, CheckIssueItem> ruleResult;
                    try
                    {
                        ruleResult = rule.CheckAll(activeProgress);
                    }
                    catch (OperationCanceledException)
                    {
                        ed?.WriteMessage("\n*** [一键基础核查] 已由用户中途取消 ***\n");
                        break;
                    }

                    if (activeProgress != null && activeProgress.IsCancelled)
                    {
                        ed?.WriteMessage("\n*** [一键基础核查] 已由用户中途取消 ***\n");
                        break;
                    }

                    session?.RegisterActiveRule(rule);

                    if (session != null &&
                        IsDictionaryBasedRule(rule.RuleId) &&
                        ruleResult != null)
                    {
                        session.MergeRuleIssues(rule.RuleId, ruleResult, isIncremental: false);
                    }

                    summary.ExecutedRuleIds.Add(rule.RuleId);

                    int ruleIssueCount = session != null
                        ? session.IssuesById.Values.Count(i =>
                            i != null && string.Equals(i.RuleId, rule.RuleId, StringComparison.OrdinalIgnoreCase))
                        : (ruleResult?.Count ?? 0);

                    summary.IssueCountByRuleId[rule.RuleId] = ruleIssueCount;
                }
            }

            summary.AllMergedIssues = session?.GetAllIssueItems() ?? Array.Empty<CheckIssueItem>();
            sw.Stop();
            summary.ElapsedMilliseconds = sw.ElapsedMilliseconds;

            ed?.WriteMessage(
                $"\n[一键基础核查] 执行完成（耗时 {summary.ElapsedMilliseconds} ms）：" +
                $"共运行 {summary.ExecutedRuleIds.Count} 项基础规则，累计检出核查条目 {summary.AllMergedIssues.Count} 项。\n");

            if (showPalette && !ConfigManager.IsHeadlessOrSuppressedUi)
            {
                palCheckPipe.Instance.ShowIssueItems(summary.AllMergedIssues);
            }

            return summary;
        }
    }
}
