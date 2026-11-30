using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using process_pipeline.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Autodesk.AutoCAD.Geometry;
using System.Security.Cryptography;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;
using process_pipeline.Utils;
using process_pipeline.Forms;
using Autodesk.AutoCAD.ApplicationServices;
using AcadDb = Autodesk.AutoCAD.DatabaseServices;

namespace process_pipeline.Commands
{
    public class ReversePolylineCommands : CadCommandBase
    {
        [CommandMethod("PTFLIP", CommandFlags.UsePickSet | CommandFlags.Redraw)]
        public override void Execute()
        {
            var service = new ReversePolylineService(Doc.Database, Doc.Editor);
            service.Run(CadConfig.TaskNames.ReversePolyline);
        }
    }

    public class ReversePolylineService : CadBase
    {
        private List<ObjectId> _fixedIds = new List<ObjectId>();

        /// <summary>
        /// 由外部分发入口（如 PT 统一菜单）预先捕获传入的图面预选集 ObjectId 数组。
        /// </summary>
        public ObjectId[] PreselectedObjectIds { get; set; }

        public ReversePolylineService(AcadDb.Database db, Editor ed) : base(db, ed) { }

        protected override void ExecuteVoid(ProgressContext context, List<ObjectId> objectids) { }

        protected override void ExecuteVoid(ProgressContext context) { 
                    ObjectId[] targetIds = null;

            using (new SysVarScope(new Dictionary<string, object>
            {
                { "SELECTIONEFFECT", 0 },
                { "PRESELECTIONEFFECT", 0 },
                { "SELECTIONEFFCOLOR", 5 },
            }))
            {
                // 0. 若统一入口 PT 已提前捕获预选集，直接使用无需重选
                if (PreselectedObjectIds != null && PreselectedObjectIds.Length > 0)
                {
                    targetIds = PreselectedObjectIds;
                    Ed?.WriteMessage($"\n检测到 {targetIds.Length} 个已选中对象，将直接反转...");
                }
                else
                {
                    // 1. 优先获取预选集（用户提前选中的对象）
                    PromptSelectionResult impliedRes = Ed.SelectImplied();

                    object selEff = AcadApp.GetSystemVariable("SELECTIONEFFECT");
                    object preSelEff = AcadApp.GetSystemVariable("PRESELECTIONEFFECT");

                    DbgLog.Write(Ed, $"[Inside using] SELECTIONEFFECT={selEff}, PRESELECTIONEFFECT={preSelEff}");

                    using (SelectionSet impliedSs = impliedRes.Value)
                    {
                        if (impliedRes.Status == PromptStatus.OK && impliedSs != null && impliedSs.Count > 0)
                        {
                            targetIds = impliedSs.GetObjectIds();
                            Ed.WriteMessage($"\n检测到 {targetIds.Length} 个已选中对象，将直接反转...");
                        }
                    }

                    if (targetIds == null || targetIds.Length == 0)
                    {
                        // 没有预选，让用户选择
                        PromptSelectionOptions opts = new PromptSelectionOptions
                        {
                            MessageForAdding = "\n请选择要反转的线(直线/多段线/圆弧/样条曲线等, 可多选）",
                            MessageForRemoval = "\n移除对象（Shift+点选）",
                            RejectObjectsOnLockedLayers = true,
                            AllowDuplicates = false
                        };

                        PromptSelectionResult res = Ed.GetSelection(opts, GetReverseFilter());
                        using (SelectionSet pickedSs = res.Value)
                        {
                            if (res.Status != PromptStatus.OK || pickedSs == null)
                            {
                                Ed.WriteMessage("\n*取消* 或未选中对象");
                                return;
                            }

                            targetIds = pickedSs.GetObjectIds();
                        }
                    }
                }

                if (targetIds == null || targetIds.Length == 0)
                {
                    Ed?.WriteMessage("\n没有选到任何 Polyline 或 Line。");
                    return;
                }

                try { Ed?.SetImpliedSelection(targetIds); } catch { }

                int reversedCount = 0;

                bool isActiveDocDb = Doc != null && Core.Maintenance.WorkbenchXrefManager.IsSameDatabase(Doc.Database, Db);
                using (DocumentLock docLock = isActiveDocDb ? Core.Maintenance.WorkbenchXrefManager.AcquireDocumentLockIfNeeded(Db) : null) { 
                    using (Transaction tr = Db.TransactionManager.StartTransaction())
                    {
                        try
                        {
                            foreach (ObjectId objId in targetIds)
                            {
                                if (objId.IsNull || !objId.IsValid || objId.IsErased) continue;
                                Curve cv = tr.GetObject(objId, OpenMode.ForWrite) as Curve;
                                if (cv == null) continue;

                                cv.ReverseCurve();   // 一行搞定
                                reversedCount++;
                            }

                            tr.Commit();
                        }
                        catch (System.Exception ex){ 
                            tr.Abort();
                            if (!Core.Config.ConfigManager.IsHeadlessOrSuppressedUi)
                                Application.ShowAlertDialog(ex.Message);
                        }
                    }
                }

                if (reversedCount > 0)
                {
                    Ed?.WriteMessage($"\n已成功反转 {reversedCount} 个对象。");
                    if (isActiveDocDb)
                        Doc?.Editor?.Regen();  // 刷新显示，确保反转立即可见
                }
                else
                {
                    Ed?.WriteMessage("\n选中的对象中没有可反转的 Polyline 或 Line。");
                }
            }
        }

        // 筛选器：只允许 Polyline 和 Line
        private SelectionFilter GetReverseFilter()
        {
            TypedValue[] tvs = new TypedValue[]
            {
                new TypedValue((int)DxfCode.Operator, "<OR"),
                    new TypedValue((int)DxfCode.Start, "LWPOLYLINE"),
                    new TypedValue((int)DxfCode.Start, "*POLYLINE"),
                    new TypedValue((int)DxfCode.Start, "LINE"),
                    new TypedValue((int)DxfCode.Start, "ARC"),
                    new TypedValue((int)DxfCode.Start, "ELLIPSE"),
                    new TypedValue((int)DxfCode.Start, "CIRCLE"),
                    new TypedValue((int)DxfCode.Start, "SPLINE"),
                    //new TypedValue((int)DxfCode.Start, "POLYLINE2D"),  // 旧式 2D Polyline
                new TypedValue((int)DxfCode.Operator, "OR>")
            };

            return new SelectionFilter(tvs);
        }
    }
}
