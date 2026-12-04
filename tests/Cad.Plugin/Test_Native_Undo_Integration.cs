using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Runtime;
using NLog;
using process_pipeline.Commands;
using process_pipeline.Core;
using process_pipeline.Core.AttributeEditor;
using process_pipeline.Core.Config;
using process_pipeline.Core.PreCheck;
using process_pipeline.Forms;
using process_pipeline.Models;
using process_pipeline.Utils;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Cad.Plugin
{
    /// <summary>
    /// BUG-20 端到端真实 AutoCAD 原生 Undo (`_.U`) / Redo (`_.MREDO 1`) 融合回归测试命令集。
    /// 在 accoreconsole.exe 真实脚本中穿插执行插件操作与多轮原生 `_.U` / `_.MREDO 1`，验证：
    /// 1. 右键修改不规范标注 EB（DN400-530 -> DN400）后，原生 Undo/Redo 连续 3 轮 100% 同步 CHKATTR 与 PIPEATTR；
    /// 2. 纯内存状态标记（107 标为已忽略）通过非持久化 Xrecord 深度融合进原生 Undo/Redo 时间轴，穿插撤销重做绝不错位；
    /// 3. 保存后的 DWG 绝不含 PIPE_PLUGIN_UNDO_JOURNAL 非持久化 Xrecord（零污染）。
    /// </summary>
    public class Test_Native_Undo_Integration
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        private static MainCheckWindowViewModel _mainVm;
        private static PipeAttributeWindowViewModel _attrVm;
        private static ObjectId _ebId;
        private static ObjectId _pipe120Id;
        private static PipeRowVm _row107;
        private static Action<Autodesk.AutoCAD.DatabaseServices.Database, string, IReadOnlyCollection<string>, bool> _detailedHandler;

        private static string ResolvePrevDwgPath()
        {
            string baseDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? AppDomain.CurrentDomain.BaseDirectory;
            string current = baseDir;
            for (int i = 0; i < 6 && !string.IsNullOrEmpty(current); i++)
            {
                string candidate = Path.Combine(current, "Data", "上版数据.dwg");
                if (File.Exists(candidate))
                    return candidate;
                current = Directory.GetParent(current)?.FullName;
            }
            return @"d:\Codes\Tools\process_pipeline\Data\上版数据.dwg";
        }

        private static string ReadTextValue(Autodesk.AutoCAD.DatabaseServices.Database db, ObjectId id)
        {
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                var ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity;
                if (ent is DBText dt) return dt.TextString ?? string.Empty;
                if (ent is MText mt) return mt.Contents ?? string.Empty;
                return string.Empty;
            }
        }

        private static void AssertState(string stage, string expectedEbText, IssueReviewStatus expected120CheckStatus,
            PipeAttributeGroupState expected120AttrGroup, string expected120Width, IssueReviewStatus expected107Status)
        {
            var ed = AcadApp.DocumentManager?.MdiActiveDocument?.Editor;
            try
            {
                ed?.WriteMessage($"\n[TRACE] Enter AssertState: {stage}\n");
                AssertStateCore(stage, expectedEbText, expected120CheckStatus, expected120AttrGroup, expected120Width, expected107Status);
            }
            catch (System.Exception ex)
            {
                ed?.WriteMessage($"\n[FAIL] [NativeUndo-E2E] {ex.Message}\n{ex.StackTrace}\n");
                Logger.Error($"[FAIL] [NativeUndo-E2E] {ex.Message}");
                throw;
            }
        }

        private static void AssertStateCore(string stage, string expectedEbText, IssueReviewStatus expected120CheckStatus,
            PipeAttributeGroupState expected120AttrGroup, string expected120Width, IssueReviewStatus expected107Status)
        {
            Document doc = AcadApp.DocumentManager.MdiActiveDocument;
            var db = doc.Database;
            var session = DocumentSessionManager.GetOrCreateSession(db);

            // 模拟宿主空闲帧结算
            PaletteRefreshManager.FlushPendingIdleForTest();

            // 同步核查面板视图模型（无头模式下 palCheckPipe 未显示，显式从会话拉取验证会话已更新）
            _mainVm.UpdateFromIssueItems(session.GetAllIssueItems(), isIncremental: true);

            string actualEb = ReadTextValue(db, _ebId);
            var row120 = _mainVm.Rows.FirstOrDefault(r =>
                string.Equals(r.Id, "120", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.SourceIssue?.RuleId, MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase));
            var live107 = _mainVm.Rows.FirstOrDefault(r =>
                string.Equals(r.Id, "107", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.SourceIssue?.RuleId, MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase));

            if (!string.Equals(actualEb, expectedEbText, StringComparison.Ordinal))
                throw new InvalidOperationException($"[{stage}] CAD 标注 EB 预期 '{expectedEbText}'，实际 '{actualEb}'");

            if (row120?.SourceIssue == null || row120.SourceIssue.Status != expected120CheckStatus)
                throw new InvalidOperationException($"[{stage}] CHKATTR:120 预期 {expected120CheckStatus}，实际 {row120?.SourceIssue?.Status}");

            if (live107?.SourceIssue == null || live107.SourceIssue.Status != expected107Status)
                throw new InvalidOperationException($"[{stage}] CHKATTR:107 预期 {expected107Status}，实际 {live107?.SourceIssue?.Status}");

            if (!_attrVm.SelectPipeByHandle("120", fromCadSelection: true))
                throw new InvalidOperationException($"[{stage}] PIPEATTR 中未找到 120");
            var rec120 = _attrVm.SelectedTreeNode.Record;
            if (rec120.GroupState != expected120AttrGroup)
                throw new InvalidOperationException($"[{stage}] PIPEATTR:120 GroupState 预期 {expected120AttrGroup}，实际 {rec120.GroupState} ({rec120.SummarySuffix})");

            string actualWidth = rec120.GetField("WIDTH")?.Value ?? string.Empty;
            if (!string.Equals(actualWidth, expected120Width, StringComparison.Ordinal))
                throw new InvalidOperationException($"[{stage}] PIPEATTR:120 WIDTH 预期 '{expected120Width}'，实际 '{actualWidth}'");

            Logger.Info($"[PASS] [NativeUndo-E2E] {stage}: EB='{actualEb}', CHKATTR:120={row120.SourceIssue.Status}, PIPEATTR:120={rec120.GroupState}(WIDTH='{actualWidth}'), CHKATTR:107={live107.SourceIssue.Status}");
        }

        [CommandMethod("NATIVE_UNDO_SETUP", CommandFlags.Modal | CommandFlags.NoUndoMarker | CommandFlags.NoHistory)]
        public void Setup()
        {
            Document doc = AcadApp.DocumentManager.MdiActiveDocument;
            var db = doc.Database;
            string prevDwgPath = ResolvePrevDwgPath();

            CadNativeUndoBridge.ForceEnableInHeadlessTest = true;
            var session = DocumentSessionManager.GetOrCreateSession(db);
            session.ClearAll();

            var planSvc = new PlanDataCheckService(db) { SuppressBlockingDialog = true };
            planSvc.InspectPlanningData(CadConfig.PlanningData, session.DatasetContext);

            var attrSvc = new MatchGroupService(db, null) { SuppressBlockingDialog = true };
            var issues = attrSvc.CheckAll();
            session.RegisterActiveRule(attrSvc);

            _mainVm = new MainCheckWindowViewModel();
            _mainVm.SwitchActiveDatabase(db);
            _mainVm.UpdateFromIssueItems(issues.Values, isIncremental: false);

            _attrVm = new PipeAttributeWindowViewModel();
            _attrVm.LoadFromDatabase(db, null, prevDwgPath);

            if (_detailedHandler != null)
            {
                DocumentSessionManager.SessionDataChangedDetailed -= _detailedHandler;
            }
            _detailedHandler = (changedDb, reason, handles, isStruct) =>
            {
                _attrVm?.HandleExternalSessionDataChanged(changedDb, reason, handles, isStruct);
            };
            DocumentSessionManager.SessionDataChangedDetailed += _detailedHandler;

            PaletteRefreshManager.EnsureSharedListening(doc);

            db.TryGetObjectId(new Handle(Convert.ToInt64("EB", 16)), out _ebId);
            db.TryGetObjectId(new Handle(Convert.ToInt64("120", 16)), out _pipe120Id);
            _row107 = _mainVm.Rows.First(r => string.Equals(r.Id, "107", StringComparison.OrdinalIgnoreCase));

            AssertState("初始核查态", "DN400-530", IssueReviewStatus.Pending, PipeAttributeGroupState.PendingCheck, "", IssueReviewStatus.Pending);
        }

        [CommandMethod("NATIVE_UNDO_STEP_EDIT_EB", CommandFlags.Modal | CommandFlags.NoHistory)]
        public void StepEditEb()
        {
            Document doc = AcadApp.DocumentManager.MdiActiveDocument;
            var db = doc.Database;
            var op = new EditTextAnnotationOperation(
                _ebId,
                "DN400",
                new[] { _pipe120Id },
                (touchedIds, isUndo) =>
                {
                    var session = DocumentSessionManager.TryGetSession(db);
                    if (session != null)
                        _mainVm.UpdateFromIssueItems(session.GetAllIssueItems(), isIncremental: true);
                },
                targetDatabase: db);

            CadNativeUndoBridge.ExecuteInsideCommandContext(doc, op);
        }

        [CommandMethod("NATIVE_UNDO_STEP_MARK_107", CommandFlags.Modal | CommandFlags.NoHistory)]
        public void StepMark107()
        {
            Document doc = AcadApp.DocumentManager.MdiActiveDocument;
            CheckIssueItem before = _row107.SourceIssue.CloneSnapshot();
            CheckIssueItem after = _row107.SourceIssue.CloneSnapshot();
            after.Status = IssueReviewStatus.Ignored;

            var op = new ChangeIssueStatusOperation(
                before,
                after,
                snap =>
                {
                    _row107.ApplyFromIssue(snap);
                    var session = DocumentSessionManager.TryGetSession(doc.Database);
                    if (session != null && !string.IsNullOrWhiteSpace(snap.IssueId))
                    {
                        session.IssuesById[snap.IssueId] = snap;
                    }
                },
                "将 107 标记为已忽略");

            CadNativeUndoBridge.ExecuteInsideCommandContext(doc, op);
        }

        [CommandMethod("NATIVE_UNDO_ASSERT_BOTH_DONE", CommandFlags.Session | CommandFlags.NoUndoMarker | CommandFlags.NoHistory)]
        public void AssertBothDone()
        {
            AssertState("两步执行后", "DN400", IssueReviewStatus.Resolved, PipeAttributeGroupState.PendingUpdate, "400", IssueReviewStatus.Ignored);
        }

        [CommandMethod("NATIVE_UNDO_ASSERT_AFTER_U1", CommandFlags.Session | CommandFlags.NoUndoMarker | CommandFlags.NoHistory)]
        public void AssertAfterU1()
        {
            AssertState("原生 _.U #1（仅撤销 107 内存标记）", "DN400", IssueReviewStatus.Resolved, PipeAttributeGroupState.PendingUpdate, "400", IssueReviewStatus.Pending);
        }

        [CommandMethod("NATIVE_UNDO_ASSERT_AFTER_U2", CommandFlags.Session | CommandFlags.NoUndoMarker | CommandFlags.NoHistory)]
        public void AssertAfterU2()
        {
            AssertState("原生 _.U #2（撤销 EB 修改，120 回待核查）", "DN400-530", IssueReviewStatus.Pending, PipeAttributeGroupState.PendingCheck, "", IssueReviewStatus.Pending);
        }

        [CommandMethod("NATIVE_UNDO_ASSERT_AFTER_R1", CommandFlags.Session | CommandFlags.NoUndoMarker | CommandFlags.NoHistory)]
        public void AssertAfterR1()
        {
            AssertState("原生 _.MREDO #1（重做 EB 修改，120 回已修复/待更新）", "DN400", IssueReviewStatus.Resolved, PipeAttributeGroupState.PendingUpdate, "400", IssueReviewStatus.Pending);
        }

        [CommandMethod("NATIVE_UNDO_ASSERT_AFTER_R2", CommandFlags.Session | CommandFlags.NoUndoMarker | CommandFlags.NoHistory)]
        public void AssertAfterR2()
        {
            AssertState("原生 _.MREDO #2（重做 107 内存标记）", "DN400", IssueReviewStatus.Resolved, PipeAttributeGroupState.PendingUpdate, "400", IssueReviewStatus.Ignored);
        }

        [CommandMethod("NATIVE_UNDO_VERIFY_DWG_CLEAN", CommandFlags.Modal | CommandFlags.NoUndoMarker | CommandFlags.NoHistory)]
        public void VerifyDwgClean()
        {
            Document doc = AcadApp.DocumentManager.MdiActiveDocument;
            var db = doc.Database;
            string tmpPath = Path.Combine(Path.GetTempPath(), $"bug20_clean_{Guid.NewGuid():N}.dwg");
            try
            {
                db.SaveAs(tmpPath, DwgVersion.Current);
                bool hasJournal = false;
                using (var checkDb = new Autodesk.AutoCAD.DatabaseServices.Database(false, true))
                {
                    checkDb.ReadDwgFile(tmpPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                    checkDb.CloseInput(true);
                    using (var tr = checkDb.TransactionManager.StartOpenCloseTransaction())
                    {
                        var nod = (DBDictionary)tr.GetObject(checkDb.NamedObjectsDictionaryId, OpenMode.ForRead);
                        hasJournal = nod.Contains(NativeUndoTimelineState.JournalDictionaryKey);
                    }
                }
                if (hasJournal)
                    throw new InvalidOperationException("保存后的 DWG 不得包含非持久化 PIPE_PLUGIN_UNDO_JOURNAL Xrecord！");

                Logger.Info("[PASS] [NativeUndo-E2E] 存盘 DWG 零污染校验通过（PIPE_PLUGIN_UNDO_JOURNAL 未写入磁盘文件）");
                Logger.Info("========== [test_native_undo] 全部 3 轮原生 Undo/Redo 端到端校验 100% 通过！ ==========");
            }
            finally
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                if (_detailedHandler != null)
                {
                    DocumentSessionManager.SessionDataChangedDetailed -= _detailedHandler;
                    _detailedHandler = null;
                }
                CadNativeUndoBridge.ForceEnableInHeadlessTest = false;
                PaletteRefreshManager.Shared.StopListening(doc);
            }
        }
    }
}
