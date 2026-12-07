using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using process_pipeline.Core;
using process_pipeline.Core.Config;
using process_pipeline.Core.Maintenance;
using process_pipeline.Utils;
using process_pipeline.Geometry;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace process_pipeline.Commands
{
    public class SelectByHandleCommands : CadCommandBase
    {
        [CommandMethod("PTHANDLE", CommandFlags.Modal | CommandFlags.NoUndoMarker)]
        public override void Execute()
        {
            var service = new SelectByHandleService(Doc.Database, Doc.Editor);
            service.Run(CadConfig.TaskNames.SelectByHandle);
        }
    }

    public class SelectByHandleService : CadBase
    {
        short _gripLimit = 100; // 默认夹点上限值

        public SelectByHandleService(Autodesk.AutoCAD.DatabaseServices.Database db, Editor ed) : base(db, ed) {
            _gripLimit = CadConfig.GripLimit;
            // 仅在标准命令上下文中按需同步 GRIPOBJLIMIT，避免从无模式面板（ApplicationContext）无锁写系统变量
            try
            {
                if (!ConfigManager.IsHeadlessOrSuppressedUi &&
                    Application.DocumentManager != null &&
                    !Application.DocumentManager.IsApplicationContext)
                {
                    object curVal = Application.GetSystemVariable("GRIPOBJLIMIT");
                    if (curVal == null || Convert.ToInt32(curVal) != _gripLimit)
                    {
                        Application.SetSystemVariable("GRIPOBJLIMIT", _gripLimit);
                    }
                }
            }
            catch
            {
                // 忽略系统变量读写异常
            }
        }

        protected override void ExecuteVoid(ProgressContext context, List<ObjectId> objectids) { }

        protected override void ExecuteVoid(ProgressContext context)
        {
            try
            {
                // 1. 提示用户输入图元 ID
                PromptStringOptions pso = new PromptStringOptions("\n请输入图元的 ID: ");
                pso.AllowSpaces = false; // ID 无空格，禁止输入空格
                pso.AppendKeywordsToMessage = false; 
                PromptResult pr = Ed.GetString(pso);

                if (pr.Status != PromptStatus.OK || string.IsNullOrEmpty(pr.StringResult))
                {
                    Ed.WriteMessage("\n错误：ID 不能为空！");
                    return;
                }
                string handleStr = pr.StringResult.Trim();

                if (!long.TryParse(handleStr, NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture, out long handleValue) || handleValue == 0)
                {
                    Ed.WriteMessage("\n错误：输入的 ID 格式无效！（必须是有效的十六进制数，不能为 0）");
                    return;
                }

                ObjectId objId = ObjectId.Null;
                try
                {  
                    Handle handle = new Handle(handleValue);
                    objId = Db.GetObjectId(false, handle, 0);
                    SelectByHandles(new[] { objId });
                }
                catch
                {
                    Ed.WriteMessage($"\n错误：未找到 ID 为 [{handleStr}] 的图元！");
                    return;
                }
            }
            catch (System.Exception ex)
            {
                Ed.WriteMessage($"\n操作失败：{ex.Message}");
            }
        }

        public void SelectByHandles(
            IEnumerable<ObjectId> selObjs,
            bool bZoomToExtent = true,
            IEnumerable<ObjectId> additionalZoomObjs = null)
        {
            if (selObjs == null || !selObjs.Any()) return;
            if (Db == null || Db.IsDisposed || Ed == null) return;

            try
            {
                // 严格按归属 Database 过滤，杜绝跨文档 ObjectId 混入当前事务或预选集
                var initialIds = selObjs
                    .Where(id => !id.IsNull && id.IsValid && !id.IsErased && WorkbenchXrefManager.IsSameDatabase(id.Database, Db))
                    .ToArray();
                if (initialIds.Length == 0)
                    return;

                var expandedIds = new List<ObjectId>(initialIds.Length * 2);
                var seenIds = new HashSet<ObjectId>();

                Extents3d totalExtents = new Extents3d();
                bool hasExtents = false;
                bool hasValidEntity = false;

                using (bZoomToExtent
                    ? WorkbenchXrefManager.AcquireDocumentLockIfNeeded(Db)
                    : WorkbenchXrefManager.AcquireReadDocumentLockIfNeeded(Db))
                {
                    using (OpenCloseTransaction tr = Db.TransactionManager.StartOpenCloseTransaction())
                    {
                        // 1. 收集目标实体及其所属可选择 CAD Group 的全部同组成员，并计算联合包围盒
                        foreach (var oid in initialIds)
                        {
                            if (oid.IsNull || !oid.IsValid || oid.IsErased || !WorkbenchXrefManager.IsSameDatabase(oid.Database, Db))
                                continue;

                            Entity ent = tr.GetObject(oid, OpenMode.ForRead) as Entity;
                            if (ent == null) continue;

                            if (seenIds.Add(oid))
                            {
                                expandedIds.Add(oid);
                                if (bZoomToExtent)
                                {
                                    TryAccumulateEntityExtents(ent, ref totalExtents, ref hasExtents);
                                }
                                hasValidEntity = true;
                            }

                            // 若该图元已绑定至 CAD Group（通过 PersistentReactorIds 指向 Group），则将同组其它成员（如配对的 ws 属性块或管线）一并纳入选中集合
                            using (ObjectIdCollection reactorIds = ent.GetPersistentReactorIds())
                            {
                                if (reactorIds != null && reactorIds.Count > 0)
                                {
                                    foreach (ObjectId rId in reactorIds)
                                    {
                                        if (rId.IsNull || !rId.IsValid || rId.IsErased || !WorkbenchXrefManager.IsSameDatabase(rId.Database, Db))
                                            continue;

                                        if (tr.GetObject(rId, OpenMode.ForRead, false) is Group grp && !grp.IsErased && grp.Selectable)
                                        {
                                            ObjectId[] memberIds = grp.GetAllEntityIds();
                                            if (memberIds == null) continue;

                                            foreach (ObjectId mid in memberIds)
                                            {
                                                if (mid.IsNull || !mid.IsValid || mid.IsErased ||
                                                    !WorkbenchXrefManager.IsSameDatabase(mid.Database, Db) ||
                                                    !seenIds.Add(mid))
                                                    continue;

                                                if (tr.GetObject(mid, OpenMode.ForRead, false) is Entity memberEnt)
                                                {
                                                    expandedIds.Add(mid);
                                                    if (bZoomToExtent)
                                                    {
                                                        TryAccumulateEntityExtents(memberEnt, ref totalExtents, ref hasExtents);
                                                    }
                                                    hasValidEntity = true;
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }

                        // 2. 若需要缩放视口且传入了关联图元（如尚未成组的配对属性块/文字），将其几何范围一并纳入缩放视口而不强制加入预选集（避免 CAD 默认蓝色选中特效将未成组属性块染蓝）
                        if (bZoomToExtent && additionalZoomObjs != null)
                        {
                            foreach (ObjectId zId in additionalZoomObjs)
                            {
                                if (zId.IsNull || !zId.IsValid || zId.IsErased ||
                                    !WorkbenchXrefManager.IsSameDatabase(zId.Database, Db) ||
                                    seenIds.Contains(zId))
                                    continue;

                                if (tr.GetObject(zId, OpenMode.ForRead, false) is Entity zoomEnt)
                                {
                                    TryAccumulateEntityExtents(zoomEnt, ref totalExtents, ref hasExtents);
                                }
                            }
                        }
                    }

                    var objectIds = expandedIds.ToArray();

                    if (!hasValidEntity)
                    {
                        Ed.WriteMessage("\n没有找到任何有效的实体");
                        return;
                    }

                    if (objectIds.Length > _gripLimit && _gripLimit > 0)
                    {
                        ObjectId[] limitedIds = objectIds.Take(_gripLimit).ToArray();
                        Ed.SetImpliedSelection(limitedIds);
                        Ed.WriteMessage($"\n提示：选中的对象总数({objectIds.Length})超过了系统夹点限制({_gripLimit})，已为您选中前 {_gripLimit} 个。");
                    }
                    else
                    {
                        Ed.SetImpliedSelection(objectIds);
                    }

                    if (bZoomToExtent && hasExtents)
                    {
                        // 对退化为零长度/单点的图元（如 Handle=184），自动以该点为中心外扩 ±15m 视野框，避免单点被过滤或缩得过近
                        double dx = totalExtents.MaxPoint.X - totalExtents.MinPoint.X;
                        double dy = totalExtents.MaxPoint.Y - totalExtents.MinPoint.Y;
                        if (dx < 1e-4 && dy < 1e-4)
                        {
                            const double DegenerateHalfSpan = 15.0;
                            double cx = (totalExtents.MinPoint.X + totalExtents.MaxPoint.X) * 0.5;
                            double cy = (totalExtents.MinPoint.Y + totalExtents.MaxPoint.Y) * 0.5;
                            double cz = (totalExtents.MinPoint.Z + totalExtents.MaxPoint.Z) * 0.5;
                            totalExtents = new Extents3d(
                                new Point3d(cx - DegenerateHalfSpan, cy - DegenerateHalfSpan, cz),
                                new Point3d(cx + DegenerateHalfSpan, cy + DegenerateHalfSpan, cz));
                        }

                        Ed.ZoomToExtents(totalExtents);
                    }

                    try { Ed.UpdateScreen(); } catch { }
                }
            }
            catch (System.Exception ex)
            {
                Ed.WriteMessage($"\n操作失败：{ex.Message}");
            }
        }

        private static bool TryAccumulateEntityExtents(Entity ent, ref Extents3d totalExtents, ref bool hasExtents)
        {
            if (ent == null)
                return false;

            Extents3d entExt = default;
            bool gotExt = false;

            try
            {
                Extents3d rawExt = ent.GeometricExtents;
                if (IsFiniteExtents(rawExt))
                {
                    entExt = rawExt;
                    gotExt = true;
                }
            }
            catch
            {
                // 单顶点多段线或零长度曲线调用 GeometricExtents 可能抛 eNullExtents，回退提取代表点
            }

            if (!gotExt && TryExtractFallbackPoint(ent, out Point3d pt))
            {
                entExt = new Extents3d(pt, pt);
                gotExt = true;
            }

            if (!gotExt)
                return false;

            if (!hasExtents)
            {
                totalExtents = entExt;
                hasExtents = true;
            }
            else
            {
                totalExtents.AddExtents(entExt);
            }
            return true;
        }

        private static bool IsFiniteExtents(Extents3d ext)
        {
            return !double.IsNaN(ext.MinPoint.X) && !double.IsInfinity(ext.MinPoint.X) &&
                   !double.IsNaN(ext.MinPoint.Y) && !double.IsInfinity(ext.MinPoint.Y) &&
                   !double.IsNaN(ext.MaxPoint.X) && !double.IsInfinity(ext.MaxPoint.X) &&
                   !double.IsNaN(ext.MaxPoint.Y) && !double.IsInfinity(ext.MaxPoint.Y) &&
                   ext.MaxPoint.X >= ext.MinPoint.X &&
                   ext.MaxPoint.Y >= ext.MinPoint.Y;
        }

        private static bool TryExtractFallbackPoint(Entity ent, out Point3d point)
        {
            point = Point3d.Origin;
            if (ent == null)
                return false;

            try
            {
                if (ent is Polyline pl && pl.NumberOfVertices > 0)
                {
                    point = pl.GetPoint3dAt(0);
                    return IsFinitePoint(point);
                }
                if (ent is Curve curve)
                {
                    point = curve.StartPoint;
                    return IsFinitePoint(point);
                }
                if (ent is DBPoint dbPt)
                {
                    point = dbPt.Position;
                    return IsFinitePoint(point);
                }
                if (ent is BlockReference br)
                {
                    point = br.Position;
                    return IsFinitePoint(point);
                }
                if (ent is DBText txt)
                {
                    point = txt.Position;
                    return IsFinitePoint(point);
                }
                if (ent is MText mtxt)
                {
                    point = mtxt.Location;
                    return IsFinitePoint(point);
                }
            }
            catch
            {
                // 忽略异常图元几何提取错误
            }

            return false;
        }

        private static bool IsFinitePoint(Point3d pt)
        {
            return !double.IsNaN(pt.X) && !double.IsInfinity(pt.X) &&
                   !double.IsNaN(pt.Y) && !double.IsInfinity(pt.Y);
        }
    }
}
