using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using process_pipeline.Core;
using AcadDb = Autodesk.AutoCAD.DatabaseServices;

namespace process_pipeline.Commands
{
    /// <summary>
    /// 统一命令行关键字菜单入口（Stage 9 Commit 9.2 &amp; Stage 10 Commit 10.1）：
    /// 1. <c>CHK</c>：管线核查统一入口（基础核查 / 业务规则 / 新版数据 / 图属标注 / 流向箭头）；
    /// 2. <c>PT</c> ：管线辅助工具统一入口（反转管线 / 句柄定位 / 清空图层，完整支持 UsePickSet 预选集透传）。
    /// 在保留各独立子命令（CHKBASE、CHKRULE、CHKCUR、CHKSURV、CHKPREV、PTFLIP 等）直达能力的同时，实现“只记 CHK 和 PT 两个短命令即可点选/单字母触发核心功能”。
    /// </summary>
    public class UnifiedMenuCommands : CadCommandBase
    {
        public const string KeyBase = "Base";
        public const string KeyRule = "Rule";
        public const string KeyQual = "Qual";
        public const string KeyCur = "Cur";
        public const string KeyAttr = "Attr";
        public const string KeyFlow = "Flow";
        public const string KeySurv = "Surv";
        public const string KeyPrev = "Prev";

        public const string KeyFlip = "Flip";
        public const string KeyHandle = "Handle";
        public const string KeyClear = "Clear";

        private static string _lastCheckKeyword = KeyBase;
        private static string _lastToolKeyword = KeyFlip;

        /// <summary>
        /// 最近一次在 CHK 菜单中选择的全局关键字（会话内自动记忆默认项）。
        /// </summary>
        public static string LastCheckKeyword
        {
            get => _lastCheckKeyword;
            set => _lastCheckKeyword = NormalizeCheckKeyword(value) ?? KeyBase;
        }

        /// <summary>
        /// 最近一次在 PT 菜单中选择的全局关键字（会话内自动记忆默认项）。
        /// </summary>
        public static string LastToolKeyword
        {
            get => _lastToolKeyword;
            set => _lastToolKeyword = NormalizeToolKeyword(value) ?? KeyFlip;
        }

        /// <summary>
        /// 统一管线核查菜单命令：输入 CHK 回车后，通过命令行胶囊按钮、动态输入下拉框或单字母触发 7 项核查功能。
        /// </summary>
        [CommandMethod("CHK", CommandFlags.Modal | CommandFlags.NoUndoMarker)]
        public void ExecuteCheckMenu()
        {
            if (Doc == null || Doc.Editor == null)
                return;

            PromptKeywordOptions pko = CreateCheckKeywordOptions(_lastCheckKeyword);
            PromptResult pr = Doc.Editor.GetKeywords(pko);

            string chosen;
            if (pr.Status == PromptStatus.None)
            {
                chosen = _lastCheckKeyword;
            }
            else if (pr.Status == PromptStatus.OK && !string.IsNullOrWhiteSpace(pr.StringResult))
            {
                chosen = pr.StringResult.Trim();
            }
            else
            {
                return;
            }

            string normalized = NormalizeCheckKeyword(chosen);
            if (string.IsNullOrEmpty(normalized))
                return;

            _lastCheckKeyword = normalized;
            DispatchCheckKeyword(
                Doc.Database,
                Doc.Editor,
                normalized,
                allowInteractiveDialog: true,
                showPalette: true);
        }

        /// <summary>
        /// 统一管线辅助工具菜单命令：输入 PT 回车后，通过命令行胶囊按钮、动态输入下拉框或单字母触发 3 项辅助工具。
        /// 开启 CommandFlags.UsePickSet 并在菜单提示前捕获图面预选集，确保“先框选管线 -> 敲 PT -> 选反转管线(F)”无需重选。
        /// </summary>
        [CommandMethod("PT", CommandFlags.Modal | CommandFlags.UsePickSet | CommandFlags.Redraw)]
        public override void Execute()
        {
            if (Doc == null || Doc.Editor == null)
                return;

            ObjectId[] preselectedIds = CaptureImpliedSelectionIds(Doc.Editor);

            PromptKeywordOptions pko = CreateToolKeywordOptions(_lastToolKeyword);
            PromptResult pr = Doc.Editor.GetKeywords(pko);

            string chosen;
            if (pr.Status == PromptStatus.None)
            {
                chosen = _lastToolKeyword;
            }
            else if (pr.Status == PromptStatus.OK && !string.IsNullOrWhiteSpace(pr.StringResult))
            {
                chosen = pr.StringResult.Trim();
            }
            else
            {
                return;
            }

            string normalized = NormalizeToolKeyword(chosen);
            if (string.IsNullOrEmpty(normalized))
                return;

            _lastToolKeyword = normalized;
            DispatchToolKeyword(Doc.Database, Doc.Editor, normalized, preselectedIds);
        }

        /// <summary>
        /// 构建 CHK 统一核查菜单的原生关键字选项集合（精简为 6 个核心核查入口；CHKSURV/CHKPREV 仅保留命令行直达）。
        /// </summary>
        public static PromptKeywordOptions CreateCheckKeywordOptions(string defaultKeyword = KeyBase)
        {
            string normalized = NormalizeCheckKeyword(defaultKeyword);
            string validDefault = (normalized == KeyBase || normalized == KeyRule || normalized == KeyQual ||
                                   normalized == KeyCur || normalized == KeyAttr || normalized == KeyFlow)
                ? normalized
                : KeyBase;

            var pko = new PromptKeywordOptions("\n[管线核查] 请选择核查功能 ")
            {
                AllowNone = true,
                AppendKeywordsToMessage = true,
                AllowArbitraryInput = false
            };

            pko.Keywords.Add(KeyBase, "B", "基础核查(B)");
            pko.Keywords.Add(KeyRule, "R", "业务规则(R)");
            pko.Keywords.Add(KeyQual, "Q", "成果核验(Q)");
            pko.Keywords.Add(KeyCur,  "C", "新版数据(C)");
            pko.Keywords.Add(KeyAttr, "T", "图属标注(T)");
            pko.Keywords.Add(KeyFlow, "F", "流向箭头(F)");
            pko.Keywords.Default = validDefault;

            return pko;
        }

        /// <summary>
        /// 构建 PT 统一辅助工具菜单的原生关键字选项集合。
        /// </summary>
        public static PromptKeywordOptions CreateToolKeywordOptions(string defaultKeyword = KeyFlip)
        {
            string validDefault = NormalizeToolKeyword(defaultKeyword) ?? KeyFlip;
            var pko = new PromptKeywordOptions("\n[管线工具] 请选择辅助工具 ")
            {
                AllowNone = true,
                AppendKeywordsToMessage = true,
                AllowArbitraryInput = false
            };

            pko.Keywords.Add(KeyFlip,   "F", "反转管线(F)");
            pko.Keywords.Add(KeyHandle, "H", "按ID定位(H)");
            pko.Keywords.Add(KeyClear,  "C", "清空图层(C)");
            pko.Keywords.Default = validDefault;

            return pko;
        }

        /// <summary>
        /// 根据 CHK 菜单关键字分发执行对应的核查功能（统一走 CheckPipelineCoordinator，保持多规则会话并存与数据源自动嗅探一致）。
        /// </summary>
        public static IReadOnlyList<Models.CheckIssueItem> DispatchCheckKeyword(
            AcadDb.Database db,
            Editor ed,
            string keyword,
            bool allowInteractiveDialog = true,
            bool showPalette = true)
        {
            if (db == null)
                return Array.Empty<Models.CheckIssueItem>();

            string normalized = NormalizeCheckKeyword(keyword);
            if (string.IsNullOrEmpty(normalized))
                return Array.Empty<Models.CheckIssueItem>();

            if (string.Equals(normalized, KeyBase, StringComparison.OrdinalIgnoreCase))
            {
                FullPipelineCheckSummary summary = CheckPipelineCoordinator.ExecuteFullPipelineCheck(
                    db,
                    ed,
                    allowInteractiveDialog: allowInteractiveDialog,
                    showPalette: showPalette);
                return summary?.AllMergedIssues ?? Array.Empty<Models.CheckIssueItem>();
            }

            string targetRuleId = ResolveRuleIdFromCheckKeyword(normalized);
            if (string.IsNullOrEmpty(targetRuleId))
                return Array.Empty<Models.CheckIssueItem>();

            return CheckPipelineCoordinator.ExecuteSingleRule(
                db,
                ed,
                targetRuleId,
                out _,
                allowInteractiveDialog: allowInteractiveDialog,
                showPalette: showPalette);
        }

        /// <summary>
        /// 根据 PT 菜单关键字分发执行对应的管线辅助工具。
        /// </summary>
        public static bool DispatchToolKeyword(
            AcadDb.Database db,
            Editor ed,
            string keyword,
            ObjectId[] preselectedIds = null)
        {
            if (db == null)
                return false;

            string normalized = NormalizeToolKeyword(keyword);
            switch (normalized)
            {
                case KeyFlip:
                {
                    var svc = new ReversePolylineService(db, ed)
                    {
                        PreselectedObjectIds = preselectedIds
                    };
                    svc.Run(CadConfig.TaskNames.ReversePolyline);
                    return true;
                }
                case KeyHandle:
                {
                    ClearImpliedSelectionSafe(ed);
                    var svc = new SelectByHandleService(db, ed);
                    svc.Run(CadConfig.TaskNames.SelectByHandle);
                    return true;
                }
                case KeyClear:
                {
                    ClearImpliedSelectionSafe(ed);
                    var svc = new ClearLayerService(db, ed);
                    svc.Run("清空图层图元");
                    return true;
                }
                default:
                    return false;
            }
        }

        public static string ResolveRuleIdFromCheckKeyword(string keyword)
        {
            switch (NormalizeCheckKeyword(keyword))
            {
                case KeyRule:
                    return MaintainPipeService.DefaultRuleId;
                case KeyQual:
                    return QualityCheckService.DefaultRuleId;
                case KeyCur:
                    return Core.PreCheck.PlanDataCheckService.DefaultRuleId;
                case KeyAttr:
                    return MatchGroupService.DefaultRuleId;
                case KeyFlow:
                    return CheckPipelineCoordinator.FlowArrowRuleId;
                case KeySurv:
                    return MatchPipeService.DefaultRuleId;
                case KeyPrev:
                    return CompareSegmentService.DefaultRuleId;
                default:
                    return null;
            }
        }

        public static string NormalizeCheckKeyword(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return null;

            switch (input.Trim().ToUpperInvariant())
            {
                case "B":
                case "BASE":
                case "CHKBASE":
                case "A":
                case "ALL":
                case "CHKALL":
                    return KeyBase;
                case "R":
                case "RULE":
                case "CHKRULE":
                    return KeyRule;
                case "Q":
                case "QUAL":
                case "CHKQUAL":
                    return KeyQual;
                case "C":
                case "CUR":
                case "CHKCUR":
                case "L":
                case "LAYER":
                case "CHKLAYER":
                    return KeyCur;
                case "T":
                case "ATTR":
                case "CHKATTR":
                    return KeyAttr;
                case "F":
                case "FLOW":
                case "CHKFLOW":
                    return KeyFlow;
                case "S":
                case "SURV":
                case "CHKSURV":
                    return KeySurv;
                case "P":
                case "PREV":
                case "CHKPREV":
                    return KeyPrev;
                default:
                    return null;
            }
        }

        public static string NormalizeToolKeyword(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return null;

            switch (input.Trim().ToUpperInvariant())
            {
                case "F":
                case "FLIP":
                case "PTFLIP":
                    return KeyFlip;
                case "H":
                case "HANDLE":
                case "PTHANDLE":
                    return KeyHandle;
                case "C":
                case "CLEAR":
                case "PTCLR":
                    return KeyClear;
                default:
                    return null;
            }
        }

        private static ObjectId[] CaptureImpliedSelectionIds(Editor ed)
        {
            if (ed == null)
                return null;

            try
            {
                PromptSelectionResult res = ed.SelectImplied();
                using (SelectionSet ss = res.Value)
                {
                    if (res.Status == PromptStatus.OK && ss != null && ss.Count > 0)
                    {
                        return ss.GetObjectIds();
                    }
                }
            }
            catch
            {
                // 忽略预选集读取异常
            }
            return null;
        }

        private static void ClearImpliedSelectionSafe(Editor ed)
        {
            if (ed == null)
                return;

            try
            {
                ed.SetImpliedSelection(Array.Empty<ObjectId>());
            }
            catch
            {
                // 忽略清空预选集异常
            }
        }
    }
}
