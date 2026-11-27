using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using process_pipeline.Core;
using process_pipeline.Core.Config;
using process_pipeline.Core.DataSource;
using process_pipeline.Core.Maintenance;
using process_pipeline.Forms;
using process_pipeline.Models;
using AcadDb = Autodesk.AutoCAD.DatabaseServices;

namespace process_pipeline.Commands
{
    /// <summary>
    /// 市政管线年度动态维护最终成果质量与长度守恒核查正式命令入口（Stage 11 Commit 11.2，命令：CHKQUAL）。
    /// 未执行 CHKRULE 前置友好拦截；存在异常时摒弃模态报错弹窗，逐条生成问题行进入主核查面板支持点击缩放定位。
    /// </summary>
    public class CheckQualityCommands : CadCommandBase
    {
        [CommandMethod("CHKQUAL", CommandFlags.Modal | CommandFlags.NoUndoMarker)]
        public override void Execute()
        {
            if (Doc == null)
                return;

            var session = DocumentSessionManager.GetOrCreateSession(Doc.Database);
            CheckPipelineCoordinator.TrySilentlyResolveAndAttachReferenceXrefs(
                Doc.Database,
                session?.DatasetContext,
                Doc.Editor);

            var service = new QualityCheckService(Doc.Database, Doc.Editor);
            service.Run(QualityCheckService.DefaultRuleName, bOnlyUpdate: false);
        }
    }

    /// <summary>
    /// 成果质量核验规则服务（实现 <see cref="ICheckRule"/>，集成至工具栏下拉框、CHK 快捷菜单与主核查面板，Stage 11 Commit 11.2）。
    /// </summary>
    public class QualityCheckService : CadBase<Dictionary<ObjectId, CheckIssueItem>>, ICheckRule
    {
        public const string DefaultRuleId = "CheckQuality";
        public const string DefaultRuleName = "成果质量核验";

        private readonly AcadDb.Database _db;
        private readonly Editor _ed;
        private readonly MaintenanceQualityChecker _checker = new MaintenanceQualityChecker();

        public string RuleId => DefaultRuleId;
        public string RuleName => DefaultRuleName;

        public AcadDb.Database OverridePreviousDatabase { get; set; }
        public MaintenanceQualityReport LastReport { get; private set; }
        public bool WasBlockedNotStarted { get; private set; }

        public QualityCheckService(AcadDb.Database db, Editor ed = null) : base(db, ed)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _ed = ed;
        }

        protected override Dictionary<ObjectId, CheckIssueItem> Execute(ProgressContext context)
        {
            return CheckAll(context);
        }

        protected override Dictionary<ObjectId, CheckIssueItem> Execute(ProgressContext context, List<ObjectId> objectIds)
        {
            var session = DocumentSessionManager.GetOrCreateSession(_db);
            var existing = session?.GetRuleIssueDictionary(RuleId) ?? new Dictionary<ObjectId, CheckIssueItem>();
            return CheckIncremental(objectIds, existing, context);
        }

        public Dictionary<ObjectId, CheckIssueItem> CheckAll(ProgressContext context = null)
        {
            WasBlockedNotStarted = false;
            var session = DocumentSessionManager.GetOrCreateSession(_db);

            // 若当前尚未加载上版数据源路径，静默尝试自动嗅探（不弹模态框阻断）
            if (OverridePreviousDatabase == null &&
                session?.DatasetContext != null &&
                (session.DatasetContext.PreviousDataSource == null || !session.DatasetContext.PreviousDataSource.IsValid))
            {
                try
                {
                    new DataSourceService().TryAutoResolveDataSources(
                        _db,
                        session.DatasetContext,
                        needPreviousData: true,
                        needSurveyData: false);
                }
                catch
                {
                    // 静默兜底
                }
            }

            MaintenanceQualityReport report = _checker.VerifyOutcomesWithIssues(
                _db,
                session: session,
                explicitPreviousDb: OverridePreviousDatabase);

            LastReport = report;
            if (session != null)
            {
                session.LastMaintenanceQualityReport = report;
            }

            if (!report.IsMaintenanceStarted)
            {
                WasBlockedNotStarted = true;
                _ed?.WriteMessage($"\n[{RuleName}] {report.SummaryMessage}\n");
                return null;
            }

            session?.MergeRuleIssueItems(RuleId, report.StructuredIssues, isIncremental: false);
            return BuildIssueMap(report.StructuredIssues);
        }

        public Dictionary<ObjectId, CheckIssueItem> CheckIncremental(
            List<ObjectId> targetIds,
            Dictionary<ObjectId, CheckIssueItem> currentIssues = null,
            ProgressContext context = null)
        {
            var merged = currentIssues != null
                ? new Dictionary<ObjectId, CheckIssueItem>(currentIssues)
                : new Dictionary<ObjectId, CheckIssueItem>();

            var session = DocumentSessionManager.GetOrCreateSession(_db);
            var existingByIssueId = new Dictionary<string, CheckIssueItem>(StringComparer.OrdinalIgnoreCase);
            if (session?.IssuesById != null)
            {
                foreach (var kvp in session.IssuesById)
                {
                    if (kvp.Value != null && string.Equals(kvp.Value.RuleId, RuleId, StringComparison.OrdinalIgnoreCase))
                    {
                        existingByIssueId[kvp.Key] = kvp.Value;
                    }
                }
            }

            MaintenanceQualityReport report = _checker.VerifyOutcomesWithIssues(
                _db,
                session: session,
                explicitPreviousDb: OverridePreviousDatabase);

            LastReport = report;
            if (session != null)
            {
                session.LastMaintenanceQualityReport = report;
            }

            if (!report.IsMaintenanceStarted)
            {
                WasBlockedNotStarted = true;
                return merged;
            }

            var latestById = new Dictionary<string, CheckIssueItem>(StringComparer.OrdinalIgnoreCase);
            foreach (CheckIssueItem item in report.StructuredIssues)
            {
                if (item == null) continue;
                string iid = DocumentCheckSession.EnsureIssueId(item, RuleId, 0);
                latestById[iid] = item;
            }

            var updatedAll = new List<CheckIssueItem>();
            foreach (var kvp in existingByIssueId)
            {
                CheckIssueItem oldIssue = kvp.Value;
                if (oldIssue == null) continue;

                if (!latestById.ContainsKey(kvp.Key))
                {
                    oldIssue.Status = IssueReviewStatus.Resolved;
                    oldIssue.Remark = $"{oldIssue.Description}（已修复）";
                    updatedAll.Add(oldIssue);
                    if (!oldIssue.TargetObjectId.IsNull)
                    {
                        merged[oldIssue.TargetObjectId] = oldIssue;
                    }
                }
            }

            foreach (CheckIssueItem latest in report.StructuredIssues)
            {
                if (latest == null) continue;
                updatedAll.Add(latest);
                if (!latest.TargetObjectId.IsNull)
                {
                    merged[latest.TargetObjectId] = latest;
                }
            }

            session?.MergeRuleIssueItems(RuleId, updatedAll, isIncremental: true, incrementalTargetIds: targetIds);
            return merged;
        }

        public IEnumerable<ObjectId> GetAffectedTargetIds(DBObject changedObj)
        {
            var affected = new HashSet<ObjectId>();
            if (changedObj == null)
                return affected;

            try
            {
                if (changedObj is Group grp && !grp.IsErased)
                {
                    ObjectId[] members = grp.GetAllEntityIds();
                    if (members != null)
                    {
                        foreach (ObjectId mid in members)
                        {
                            if (!mid.IsNull && mid.IsValid)
                                affected.Add(mid);
                        }
                    }
                    return affected;
                }

                if (changedObj is AttributeReference att && !att.OwnerId.IsNull && att.OwnerId.IsValid)
                {
                    affected.Add(att.OwnerId);
                    return affected;
                }

                if (changedObj is Entity ent && !string.IsNullOrWhiteSpace(ent.Layer) && !ent.ObjectId.IsNull)
                {
                    SpecialtyMaintenanceProfile profile = (CadConfig.Maintenance ?? new MaintenanceRuleSettings()).GetSpecialtyProfile();
                    var planLayers = CadConfig.PlanningData.GetAllPipeLayers();
                    string layer = ent.Layer.Trim();

                    if (planLayers.Contains(layer) ||
                        string.Equals(layer, profile.ResultNoChangeLayer, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(layer, profile.ResultAdjustedLayer, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(layer, profile.ResultNewlyAddedLayer, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(layer, profile.ResultImplementedLayer, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(layer, profile.AttributeLayer, StringComparison.OrdinalIgnoreCase))
                    {
                        affected.Add(ent.ObjectId);
                    }
                }
            }
            catch
            {
                // 忽略瞬态读取异常
            }

            return affected;
        }

        protected override void OnSuccess(Dictionary<ObjectId, CheckIssueItem> result, bool bOnlyUpdate = false)
        {
            var session = DocumentSessionManager.GetOrCreateSession(_db);
            if (bOnlyUpdate)
            {
                if (session != null && session.IssuesById.Count > 0)
                    palCheckPipe.Instance.UpdateIssueItems(session.GetAllIssueItems(), isIncremental: true);
                else
                    palCheckPipe.Instance.UpdateIncrementalData(result ?? new Dictionary<ObjectId, CheckIssueItem>());
                return;
            }

            if (WasBlockedNotStarted || result == null)
                return;

            session?.RegisterActiveRule(this);
            if (LastReport != null)
            {
                Ed?.WriteMessage($"\n[{RuleName}] {LastReport.SummaryMessage}\n");
            }

            if (session != null && session.IssuesById.Count > 0)
            {
                palCheckPipe.Instance.ShowIssueItems(session.GetAllIssueItems(), RuleId);
            }
            else if (LastReport != null && !ConfigManager.IsHeadlessOrSuppressedUi)
            {
                palCheckPipe.Instance.ShowIssueItems(Array.Empty<CheckIssueItem>(), RuleId);
            }
        }

        private static Dictionary<ObjectId, CheckIssueItem> BuildIssueMap(IEnumerable<CheckIssueItem> issues)
        {
            var map = new Dictionary<ObjectId, CheckIssueItem>();
            if (issues == null)
                return map;

            foreach (CheckIssueItem item in issues)
            {
                if (item != null && !item.TargetObjectId.IsNull && !map.ContainsKey(item.TargetObjectId))
                {
                    map[item.TargetObjectId] = item;
                }
            }
            return map;
        }
    }
}
