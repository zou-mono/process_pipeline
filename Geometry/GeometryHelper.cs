using Autodesk.AutoCAD.ApplicationServices;
using System.Data.OleDb;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using NetTopologySuite.Geometries;
using process_pipeline.Core;
using process_pipeline.Models;
using NLog;

namespace process_pipeline.Geometry
{
    public static class GeometryHelper
    {
        // 获取管线整体方向（度）：用首尾点向量
        public static double GetPipeDirection(Entity ent)
        {
            Point3d start, end;
            if (ent is Line line)
            {
                start = line.StartPoint;
                end = line.EndPoint;
            }
            else if (ent is Autodesk.AutoCAD.DatabaseServices.Polyline pl)
            {
                start = pl.GetPoint3dAt(0);
                end = pl.GetPoint3dAt(pl.NumberOfVertices - 1);
            }
            else
            {
                return 0.0;  // 默认或抛异常
            }

            double dx = end.X - start.X;
            double dy = end.Y - start.Y;
            return (360 + Math.Atan2(dy, dx) * (180.0 / Math.PI)) % 360.0;
        }

        //矢量的角度，从正东开始，范围【0.360】
        public static double VectorAngle(Vector3d vec)
        {
            double SegAngle = 0.0;
            if (!vec.IsZeroLength())
            {
                double angleRad = Math.Atan2(vec.Y, vec.X);
                SegAngle = (angleRad * (180.0 / Math.PI) + 360.0) % 360.0; //确保角度在0-360之间
            }

            return SegAngle;
        }

        public static double ArrowAngle(BlockReference br)
        {
            return (br.Rotation * (180.0 / Math.PI) + 180.0) % 360.0;
        }

        /// <summary>
        /// 按笛卡尔坐标系四象限划分流向角度（0°=正东，90°=正北，180°=正西，270°=正南，区间左闭右开），
        /// 返回标准流向分类编号：
        /// [-45°, 45°) → "1"（自西向东）；
        /// [45°, 135°) → "3"（自南向北）；
        /// [135°, 225°) → "2"（自东向西）；
        /// [225°, 315°) → "4"（自北向南）。
        /// </summary>
        public static string ClassifyFlowDirectionCode(double angleDeg)
        {
            if (double.IsNaN(angleDeg) || double.IsInfinity(angleDeg))
                return string.Empty;

            double norm = ((angleDeg % 360.0) + 360.0) % 360.0;
            if (norm < 45.0 || norm >= 315.0)
                return "1";
            if (norm < 135.0)
                return "3";
            if (norm < 225.0)
                return "2";
            return "4";
        }

        // 返回 (最小距离, 最近段的方向(度), 是否找到有效段)
        public static (double minDist, double segmentDirectionDeg, Point3d closestPoint) GetClosestSegmentInfo(Entity ent, Point3d arrowPoint)
        {
            double minDist = double.MaxValue;
            double bestSegAngle = double.MaxValue;
            Point3d bestClosestPoint = Point3d.Origin;

            if (ent is Line line)
            {
                Vector3d vec = line.EndPoint - line.StartPoint;
                bestSegAngle = VectorAngle(vec);
                bestClosestPoint = new LineSegment3d(line.StartPoint, line.EndPoint).GetClosestPointTo(arrowPoint).Point;
                //minDist = arrowPoint.DistanceTo(bestClosestPoint);
                minDist = arrowPoint.Distance2dTo(bestClosestPoint);
            }
            else if (ent is Polyline pl)
            {
                // 先用整条 Polyline 快速得到最近点和参数值
                //Curve3d curve3d = pl.GetGeCurve();
                //PointOnCurve3d globalPoc = curve3d.GetClosestPointTo(arrowPoint);  // false = 不延伸
                //minDist = arrowPoint.DistanceTo(globalPoc.Point);
                //Point3d globalClosest = pl.GetClosestPointTo(arrowPoint, false);

                //// 通过 globalPoc.Parameter 估算大概在哪一段
                //double param = globalPoc.Parameter;  // 参数值通常是 [0, NumberOfVertices-1] 范围
                //int subCurveIndex;
                //double localParam = globalPoc.GlobalToLocalParameter(param, out subCurveIndex);

                //int approxSegmentIndex = (int)Math.Floor(param);

                //// 然后只检查 approxSegmentIndex 及其相邻段（通常 1~3 段就够）
                //int startCheck = Math.Max(0, approxSegmentIndex - 1);
                //int endCheck = Math.Min(pl.NumberOfVertices - 2, approxSegmentIndex + 1);

                //for (int i = startCheck; i <= endCheck; i++)
                //{
                //    LineSegment3d seg = pl.GetLineSegmentAt(i);
                //    PointOnCurve3d poc = seg.GetClosestPointTo(arrowPoint);
                //    double dist = arrowPoint.DistanceTo(poc.Point);

                //    if (dist < minDist)
                //    {
                //        minDist = dist;
                //        Vector3d vec = seg.EndPoint - seg.StartPoint;
                //        double segAngleRad = Math.Atan2(vec.Y, vec.X);
                //        bestSegAngle = (segAngleRad * (180.0 / Math.PI) + 360.0) % 360.0;
                //    }
                //}

                for (int i = 0; i < pl.NumberOfVertices - 1; i++)
                {
                    LineSegment3d seg = pl.GetLineSegmentAt(i);
                    PointOnCurve3d poc = seg.GetClosestPointTo(arrowPoint);
                    //double dist = arrowPoint.DistanceTo(poc.Point);
                    double dist = arrowPoint.Distance2dTo(poc.Point);

                    if (dist < minDist)
                    {
                        minDist = dist;

                        // 计算这一段的方向
                        Vector3d vec = seg.EndPoint - seg.StartPoint;
                        bestSegAngle = VectorAngle(vec);
                        bestClosestPoint = poc.Point;
                        //bestSegAngle = SegAngle * (180.0 / Math.PI) % 360.0;
                    }
                }
            }

            return (minDist, bestSegAngle, bestClosestPoint);
        }


        /// <summary>
        /// 忽略 Z 轴，计算两个 3D 点在 XY 平面上的距离
        /// </summary>
        public static double Distance2dTo(this Point3d startPoint, Point3d endPoint)
        {
            return new Point2d(startPoint.X, startPoint.Y)
                    .GetDistanceTo(new Point2d(endPoint.X, endPoint.Y));
        }


        // 计算点到管线的最短距离（遍历所有段）
        public static double GetMinDistanceToPipe(Entity ent, Point3d point)
        {
            double minDist = double.MaxValue;

            if (ent is Line line)
            {
                LineSegment3d seg = new LineSegment3d(line.StartPoint, line.EndPoint);
                Point3d closest = seg.GetClosestPointTo(point).Point;
                minDist = point.DistanceTo(closest);
            }
            else if (ent is Autodesk.AutoCAD.DatabaseServices.Polyline pl)
            {
                for (int i = 0; i < pl.NumberOfVertices - 1; i++)
                {
                    LineSegment3d seg = pl.GetLineSegmentAt(i);
                    Point3d closest = seg.GetClosestPointTo(point).Point;
                    double dist = point.DistanceTo(closest);
                    if (dist < minDist) minDist = dist;
                }
            }
            // 可扩展其他类型

            return minDist;
        }

        public static void ZoomToExtents(this Editor ed, Extents3d ext, double margin = 1.15)
        {
            if (ed == null) return;

            double minX = ext.MinPoint.X;
            double minY = ext.MinPoint.Y;
            double maxX = ext.MaxPoint.X;
            double maxY = ext.MaxPoint.Y;

            // 严格拦截未初始化的空 Extents3d（默认全零或 Min=+1e20, Max=-1e20）或非有限坐标，防止传入负视口宽度引发崩溃；
            // 同时允许非原点的合法单点包围盒（如退化零长度管线 Handle=184），按最小视野跨度平滑定位。
            if (double.IsNaN(minX) || double.IsInfinity(minX) ||
                double.IsNaN(minY) || double.IsInfinity(minY) ||
                double.IsNaN(maxX) || double.IsInfinity(maxX) ||
                double.IsNaN(maxY) || double.IsInfinity(maxY) ||
                maxX < minX || maxY < minY ||
                (ext.MinPoint == Point3d.Origin && ext.MaxPoint == Point3d.Origin))
            {
                return;
            }

            if (double.IsNaN(margin) || double.IsInfinity(margin) || margin <= 0.0)
            {
                margin = 1.15;
            }

            // ViewTableRecord 继承自未入库 DBObject（DisposableWrapper），必须在主线程 using 确定性释放
            using (ViewTableRecord view = ed.GetCurrentView())
            {
                if (view == null) return;

                view.CenterPoint = new Point2d(
                    (minX + maxX) * 0.5,
                    (minY + maxY) * 0.5);
                double rawWidth = maxX - minX;
                double rawHeight = maxY - minY;
                if (rawWidth < 1e-6 && rawHeight < 1e-6)
                {
                    // 单点/退化零长度图元：给予 20m 默认视野跨度，便于同时看清目标点及周边管线上下文
                    view.Width = 20.0;
                    view.Height = 20.0;
                }
                else
                {
                    double width = rawWidth * margin;
                    double height = rawHeight * margin;
                    view.Width = width < 1e-6 ? Math.Max(height, 1.0) : width;
                    view.Height = height < 1e-6 ? Math.Max(width, 1.0) : height;
                }
                ed.SetCurrentView(view);
            }
        }

        public static Point3d RepresentativePoint(Entity entity)
        {
            if (entity is BlockReference br) return br.Position;
            if (entity is Line line)
                return new Point3d(
                    (line.StartPoint.X + line.EndPoint.X) / 2,
                    (line.StartPoint.Y + line.EndPoint.Y) / 2,
                    (line.StartPoint.Z + line.EndPoint.Z) / 2
            );
            if (entity is Polyline pl && pl.NumberOfVertices > 0) return pl.GetPoint3dAt(0);
            if (entity is DBText txt) return txt.Position;
            if (entity is MText mtxt) return mtxt.Location;
            if (entity is Circle c) return c.Center;
            if (entity is Arc a) return a.Center;

            // 兜底：包围盒中心
            var ext = entity.GeometricExtents;
            return new Point3d(
                (ext.MinPoint.X + ext.MaxPoint.X) / 2,
                (ext.MinPoint.Y + ext.MaxPoint.Y) / 2,
                (ext.MinPoint.Z + ext.MaxPoint.Z) / 2
            );
        }

        /// <summary>
        /// 判断两个实体的包围盒是否相交（支持设置容差外扩）
        /// 纯 2D (X, Y) 平面计算，忽略 Z 轴高程差异
        /// </summary>
        /// <param name="ext1">第一个包围盒（例如：箭头的包围盒）</param>
        /// <param name="ext2">第二个包围盒（例如：管线的包围盒）</param>
        /// <param name="tolerance">容差（将 ext1 向外扩张的距离，默认为 0）</param>
        /// <returns>如果相交或包含，返回 true；否则返回 false</returns>
        public static bool IsIntersection2D(Entity ent1, Entity ent2, double tolerance = 0.0)
        {
            Extents3d ext1 = ent1.GeometricExtents;
            Extents3d ext2 = ent2.GeometricExtents;

            // 1. 计算 ext1（箭头）外扩后的边界
            double minX1 = ext1.MinPoint.X - tolerance;
            double minY1 = ext1.MinPoint.Y - tolerance;
            double maxX1 = ext1.MaxPoint.X + tolerance;
            double maxY1 = ext1.MaxPoint.Y + tolerance;

            // 2. 获取 ext2（管线）的边界
            double minX2 = ext2.MinPoint.X;
            double minY2 = ext2.MinPoint.Y;
            double maxX2 = ext2.MaxPoint.X;
            double maxY2 = ext2.MaxPoint.Y;

            // 3. 经典的 AABB 碰撞检测算法 (分离轴定理的简化版)
            // 如果 ext1 的右边界 < ext2 的左边界，说明 ext1 在 ext2 左侧，不可能相交
            // 如果 ext1 的左边界 > ext2 的右边界，说明 ext1 在 ext2 右侧，不可能相交
            // 同理判断上下边界。
            // 只有当这四个“不相交”的条件都不满足时，它们才是相交（或包含）的。

            bool isOutside = (maxX1 < minX2) || // 1在2左边
                             (minX1 > maxX2) || // 1在2右边
                             (maxY1 < minY2) || // 1在2下边
                             (minY1 > maxY2);   // 1在2上边

            return !isOutside; // 如果没有在外面，那就是相交或包含
        }

        /// <summary>
        /// 普适方法 2：点 vs 包围盒 (方法重载)
        /// 判断一个点是否与目标包围盒（外扩容差后）相交/包含
        /// </summary>
        /// <param name="pt">目标点（比如箭头的插入点、管线的端点等）</param>
        /// <param name="ext">目标包围盒（比如管线的包围盒）</param>
        /// <param name="tolerance">搜索半径/容差</param>
        public static bool IsIntersection2D(Point3d pt, Entity ent, double tolerance = 0.0)
        {
            try
            {
                // 1. 获取实体的包围盒（加上 try-catch 防止特殊实体报错）
                Extents3d ext = ent.GeometricExtents;

                // 2. 按照你的思路：直接把实体的包围盒向外扩张 tolerance
                double minX = ext.MinPoint.X - tolerance;
                double minY = ext.MinPoint.Y - tolerance;
                double maxX = ext.MaxPoint.X + tolerance;
                double maxY = ext.MaxPoint.Y + tolerance;

                // 3. 直接判断点 pt 的 X 和 Y 是否落在这个扩张后的矩形范围内
                bool isInside = (pt.X >= minX && pt.X <= maxX) &&
                                (pt.Y >= minY && pt.Y <= maxY);

                return isInside;
            }
            catch
            {
                // 如果实体没有有效的包围盒（获取 GeometricExtents 失败），直接认为不相交
                return false;
            }
        }

        /// <summary>
        /// 反转直线或多段线（支持 Line、Polyline、LWPolyline）
        /// </summary>
        /// <param name="entity">要反转的实体（必须是 Line 或 Polyline 派生类）</param>
        /// <returns>是否成功反转</returns>
        public static bool ReverseLineEntity(Entity entity)
        {
            if (entity == null || entity.IsDisposed) return false;

            using (Transaction tr = entity.Database.TransactionManager.StartTransaction())
            {
                // 以写模式打开实体
                Entity originalEntity = tr.GetObject(entity.ObjectId, OpenMode.ForWrite) as Entity;
                if (originalEntity == null)
                {
                    tr.Commit();
                    return false;
                }

                if (originalEntity is Line originalLine)
                {
                    // Line：直接交换起点和终点
                    Point3d temp = originalLine.StartPoint;
                    originalLine.StartPoint = originalLine.EndPoint;
                    originalLine.EndPoint = temp;
                    tr.Commit();
                    return true;
                }
                else if (originalEntity is Polyline originalPline)  // 支持 Polyline 和 LWPOLYLINE
                {
                    int numVerts = originalPline.NumberOfVertices;
                    if (numVerts < 2)
                    {
                        tr.Commit();
                        return false;
                    }

                    // 步骤1: 克隆原始 Polyline（自动复制所有属性：线型、线宽、颜色、PlotStyleName、XData 等）
                    Polyline clonedPline = originalEntity.Clone() as Polyline;
                    if (clonedPline == null)
                    {
                        tr.Commit();
                        return false;
                    }

                    // 步骤2: 收集原始顶点数据（位置、bulge、宽度）
                    var vertexData = new List<(Point2d Pt, double Bulge, double StartWidth, double EndWidth)>();
                    for (int i = 0; i < numVerts; i++)
                    {
                        Point3d p3d = clonedPline.GetPoint3dAt(i);  // 保留 Z 坐标
                        Point2d pt = new Point2d(p3d.X, p3d.Y);
                        double bulge = clonedPline.GetBulgeAt(i);
                        double startWidth = clonedPline.GetStartWidthAt(i);
                        double endWidth = clonedPline.GetEndWidthAt(i);
                        vertexData.Add((pt, bulge, startWidth, endWidth));
                    }

                    // 步骤3: 安全清空 - 移除到最小有效顶点数（避免 eDegenerateGeometry）
                    int minVerts = clonedPline.Closed ? 3 : 2;  // 闭合至少3，开放至少2
                    while (clonedPline.NumberOfVertices > minVerts)
                    {
                        clonedPline.RemoveVertexAt(clonedPline.NumberOfVertices - 1);  // 从末尾移除，安全
                    }

                    // 步骤4: 添加反转后的顶点（交换宽度，反转 bulge 符号）
                    for (int i = vertexData.Count - 1; i >= 0; i--)
                    {
                        var (pt, bulge, startWidth, endWidth) = vertexData[i];
                        clonedPline.AddVertexAt(clonedPline.NumberOfVertices, pt, -bulge, endWidth, startWidth);  // 支持变宽度
                    }

                    // 步骤5: 移除剩余的原始顶点（现在实体有足够顶点，不会退化）
                    for (int i = minVerts - 1; i >= 0; i--)
                    {
                        clonedPline.RemoveVertexAt(i);
                    }

                    // 步骤6: 恢复闭合状态（如果需要，其他属性已由 Clone 复制）
                    clonedPline.Closed = originalPline.Closed;

                    // 步骤7: 替换原始实体
                    BlockTableRecord btr = tr.GetObject(originalPline.BlockId, OpenMode.ForWrite) as BlockTableRecord;
                    btr.AppendEntity(clonedPline);
                    tr.AddNewlyCreatedDBObject(clonedPline, true);
                    originalPline.Erase();

                    tr.Commit();
                    return true;
                }

                tr.Abort();
                return false;
            }
        }

        /// <summary>
        /// 从指定图层收集 AutoCAD Polyline，并按 GroupDictionary -> XData (PIPE_CHECK_LINK) -> PipeSpatialMatcher
        /// 三级优先级自动提取属性挂载至 CadPolyline.Attributes（Stage 3 Commit 3.2）。
        /// </summary>
        public static List<CadPolyline> CollectPolylinesFromLayer(
            Database db,
            string layerName,
            GeometryFactory geometryFactory,
            string datasetName = null,
            IEnumerable<string> attributeLayerNames = null)
        {
            if (string.IsNullOrWhiteSpace(layerName))
                return new List<CadPolyline>();

            return CollectPolylinesFromLayers(
                db,
                new[] { layerName },
                geometryFactory,
                datasetName,
                attributeLayerNames);
        }

        /// <summary>
        /// 从指定多个图层收集 AutoCAD Polyline，并按 GroupDictionary -> XData (PIPE_CHECK_LINK) -> PipeSpatialMatcher
        /// 三级优先级自动提取属性挂载至 CadPolyline.Attributes（Stage 3 Commit 3.2）。
        /// </summary>
        public static List<CadPolyline> CollectPolylinesFromLayers(
            Database db,
            IEnumerable<string> layerNames,
            GeometryFactory geometryFactory,
            string datasetName = null,
            IEnumerable<string> attributeLayerNames = null)
        {
            var result = new List<CadPolyline>();
            var addedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (db == null)
                return result;

            var layerSet = new HashSet<string>(
                (layerNames ?? Enumerable.Empty<string>())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x.Trim()),
                StringComparer.OrdinalIgnoreCase);

            if (layerSet.Count == 0)
                return result;

            var gf = geometryFactory ?? NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory();
            HashSet<string> attrLayerSet = ResolveCandidateAttributeLayers(layerSet, datasetName, attributeLayerNames);

            // 执行三级优先级（GroupDictionary -> XData -> PipeSpatialMatcher 空间双距离判据）属性配对提取
            var matcher = new PipeSpatialMatcher(gf);
            PipeSpatialMatchSummary matchSummary = matcher.MatchDatabaseBlockAttributes(
                db,
                layerSet,
                attrLayerSet,
                PipeSpatialMatchOptions.FromConfig());

            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                // 1) 先处理 Group 里的 Polyline
                DBDictionary groupDict =
                    tr.GetObject(db.GroupDictionaryId, OpenMode.ForRead) as DBDictionary;

                if (groupDict != null && groupDict.Count > 0)
                {
                    foreach (DBDictionaryEntry entry in groupDict)
                    {
                        Group group = tr.GetObject(entry.Value, OpenMode.ForRead) as Group;
                        if (group == null || group.IsErased)
                            continue;

                        ObjectId[] entityIds = group.GetAllEntityIds();
                        if (entityIds == null || entityIds.Length == 0)
                            continue;

                        Polyline pl = null;
                        BlockReference br = null;

                        // 一个 group 中，找出 polyline 和 block reference
                        foreach (ObjectId id in entityIds)
                        {
                            if (id.IsNull || id.IsErased)
                                continue;

                            Entity ent = tr.GetObject(id, OpenMode.ForRead) as Entity;
                            if (ent == null)
                                continue;

                            if (ent is Polyline foundPolyline)
                            {
                                if (pl == null)
                                    pl = foundPolyline;
                                continue;
                            }

                            if (ent is BlockReference foundBlockRef)
                            {
                                if (br == null)
                                    br = foundBlockRef;
                                continue;
                            }
                        }

                        if (pl == null)
                            continue;

                        if (!layerSet.Contains(pl.Layer))
                            continue;

                        string plHandle = pl.ObjectId.Handle.ToString();
                        Dictionary<string, object> attributes = null;

                        if (!matchSummary.MatchedAttributesByPipeHandle.TryGetValue(plHandle, out attributes) ||
                            attributes == null || attributes.Count == 0)
                        {
                            if (br != null)
                            {
                                attributes = CollectAttributeValuesFromBlockReference(br, tr);
                                PipeSpatialMatcher.NormalizeCanonicalAttributeAliases(attributes);
                            }
                        }

                        var cadPolyline = ConvertAutoCadPolylineToPolyline(
                            pl,
                            pl.ObjectId,
                            gf,
                            datasetName,
                            attributes);

                        if (cadPolyline != null &&
                            cadPolyline.Geometry != null &&
                            cadPolyline.Geometry.Length > 0)
                        {
                            string key = BuildPolylineDedupKey(cadPolyline);
                            if (addedKeys.Add(key))
                            {
                                result.Add(cadPolyline);
                            }
                        }
                    }
                }

                // 2) 再处理 ModelSpace 里的普通 Polyline（通过三级优先级自动挂载 XData 或空间配对提取出的块属性）
                BlockTable bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                BlockTableRecord modelSpace =
                    (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

                foreach (ObjectId id in modelSpace)
                {
                    if (id.IsNull || id.IsErased)
                        continue;

                    Entity ent = tr.GetObject(id, OpenMode.ForRead) as Entity;
                    if (ent == null)
                        continue;

                    if (!layerSet.Contains(ent.Layer))
                        continue;

                    if (!(ent is Polyline pl))
                        continue;

                    string key = BuildPolylineDedupKey(id);
                    if (addedKeys.Contains(key))
                        continue;

                    matchSummary.MatchedAttributesByPipeHandle.TryGetValue(key, out Dictionary<string, object> attributes);

                    var cadPolyline = ConvertAutoCadPolylineToPolyline(
                        pl,
                        id,
                        gf,
                        datasetName,
                        attributes);

                    if (cadPolyline != null &&
                        cadPolyline.Geometry != null &&
                        cadPolyline.Geometry.Length > 0)
                    {
                        string polylineKey = BuildPolylineDedupKey(cadPolyline);
                        if (addedKeys.Add(polylineKey))
                        {
                            result.Add(cadPolyline);
                        }
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// 根据目标管线图层集合与数据集标识，自动推导候选属性块图层集合（兼容上版数据 0污水-属性 与勘测数据同图层块）。
        /// </summary>
        private static HashSet<string> ResolveCandidateAttributeLayers(
            HashSet<string> pipeLayerSet,
            string datasetName,
            IEnumerable<string> explicitAttributeLayers)
        {
            var attrSet = new HashSet<string>(pipeLayerSet, StringComparer.OrdinalIgnoreCase);

            if (explicitAttributeLayers != null)
            {
                foreach (string layer in explicitAttributeLayers)
                {
                    if (!string.IsNullOrWhiteSpace(layer))
                        attrSet.Add(layer.Trim());
                }
            }

            var prevDataCfg = CadConfig.PreviousData;
            var surveyDataCfg = CadConfig.SurveyData;
            var planPipeLayers = CadConfig.PlanningData?.GetAllPipeLayers() ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            bool isPrevDataset = string.Equals(datasetName, "previous", StringComparison.OrdinalIgnoreCase) ||
                                 (prevDataCfg?.PipeLayers != null && prevDataCfg.PipeLayers.Any(l => pipeLayerSet.Contains(l))) ||
                                 pipeLayerSet.Any(l => !planPipeLayers.Contains(l) && l.StartsWith("0", StringComparison.OrdinalIgnoreCase));

            if (isPrevDataset && prevDataCfg?.AttributeLayers != null)
            {
                foreach (string attrLayer in prevDataCfg.AttributeLayers)
                {
                    if (!string.IsNullOrWhiteSpace(attrLayer))
                        attrSet.Add(attrLayer.Trim());
                }
            }

            bool isSurveyDataset = string.Equals(datasetName, "survey", StringComparison.OrdinalIgnoreCase) ||
                                   (surveyDataCfg?.PipeLayers != null && surveyDataCfg.PipeLayers.Any(l => pipeLayerSet.Contains(l)));

            if (isSurveyDataset && surveyDataCfg?.AttributeLayers != null)
            {
                foreach (string attrLayer in surveyDataCfg.AttributeLayers)
                {
                    if (!string.IsNullOrWhiteSpace(attrLayer))
                        attrSet.Add(attrLayer.Trim());
                }
            }

            return attrSet;
        }

        private static string BuildPolylineDedupKey(ObjectId id)
        {
            if (id.IsNull)
                return string.Empty;

            return id.Handle.ToString();
        }

        private static string BuildPolylineDedupKey(CadPolyline polyline)
        {
            if (polyline?.SourceHandles == null || polyline.SourceHandles.Count == 0)
                return string.Empty;

            return string.Join("|",
                polyline.SourceHandles
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x.Trim())
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
        }

        /// <summary>
        /// 将 AutoCAD Polyline 转为 CadPolyline。
        /// 
        /// 注意：
        /// 这版按 polyline 顶点直连处理。
        /// 如果 polyline 有 bulge 圆弧，后续建议先离散圆弧。
        /// </summary>
        public static CadPolyline ConvertAutoCadPolylineToPolyline(
            Polyline pl,
            ObjectId objectId,
            GeometryFactory geometryFactory,
            string datasetName = null,
            Dictionary<string, object> attributes = null)
        {
            if (pl == null || pl.NumberOfVertices < 2)
                return null;

            var coordinates = new List<Coordinate>();

            for (int i = 0; i < pl.NumberOfVertices; i++)
            {
                var p = pl.GetPoint2dAt(i);
                coordinates.Add(new Coordinate(p.X, p.Y));
            }

            if (pl.Closed && coordinates.Count > 0)
            {
                var first = coordinates[0];
                var last = coordinates[coordinates.Count - 1];

                if (!first.Equals2D(last))
                {
                    coordinates.Add(new Coordinate(first.X, first.Y));
                }
            }

            if (coordinates.Count < 2)
                return null;

            var line = geometryFactory.CreateLineString(coordinates.ToArray());

            var cadPolyline = new CadPolyline
            {
                SourceHandles = new List<string> { objectId.Handle.ToString() },
                LayerName = pl.Layer,
                DatasetName = datasetName,
                Geometry = line
            };

            if (attributes != null)
            {
                foreach (var kv in attributes)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key))
                        continue;

                    cadPolyline.Attributes[kv.Key] = kv.Value;
                }
            }

            // 兼容旧逻辑：如果没有 WIDTH，则退回使用 Polyline.ConstantWidth。
            if (!cadPolyline.Attributes.ContainsKey("WIDTH") && pl.ConstantWidth > 0)
            {
                cadPolyline.Attributes["WIDTH"] = pl.ConstantWidth;
            }

            for (int i = 0; i < coordinates.Count - 1; i++)
            {
                Coordinate s = coordinates[i];
                Coordinate e = coordinates[i + 1];

                if (s.Distance(e) <= 0)
                    continue;

                var seg = new CadSegment
                {
                    Start = s,
                    End = e,
                    Geometry = geometryFactory.CreateLineString(new[] { s, e }),
                    SourceHandles = new List<string> { objectId.Handle.ToString() },
                    SourceSegmentIndex = i,
                    LayerName = pl.Layer,
                    DatasetName = datasetName
                };

                cadPolyline.Segments.Add(seg);
            }

            return cadPolyline;
        }

        public static Dictionary<string, object> CollectAttributeValuesFromBlockReference(
            BlockReference br,
            Transaction tr)
        {
            var attributes = new Dictionary<string, object>(
                StringComparer.OrdinalIgnoreCase);

            if (br == null || tr == null)
                return attributes;

            /*
             * 关键点：
             * 
             * 不能从 br.BlockTableRecord 里面读取 AttributeDefinition。
             * AttributeDefinition 是块定义里的默认属性值。
             * 
             * 用户在图纸中修改后的属性值，存在 BlockReference.AttributeCollection
             * 里面的 AttributeReference 上。
             */

            AttributeCollection attrCollection = br.AttributeCollection;

            if (attrCollection == null || attrCollection.Count == 0)
                return attributes;

            foreach (ObjectId attrId in attrCollection)
            {
                if (attrId.IsNull || attrId.IsErased)
                    continue;

                AttributeReference attrRef =
                    tr.GetObject(attrId, OpenMode.ForRead, false) as AttributeReference;

                if (attrRef == null)
                    continue;

                string tag = attrRef.Tag;

                if (string.IsNullOrWhiteSpace(tag))
                    continue;

                object value = attrRef.TextString;

                attributes[tag.Trim()] = value;
            }

            return attributes;
        }

        public static Dictionary<string, object> CollectAttributeDefinitionsFromBlockReference(
            BlockReference br,
            Transaction tr)
        {
            var attributes = new Dictionary<string, object>(
                StringComparer.OrdinalIgnoreCase);

            if (br == null)
                return attributes;

            BlockTableRecord btr =
                tr.GetObject(br.BlockTableRecord, OpenMode.ForRead) as BlockTableRecord;

            if (btr == null)
                return attributes;

            foreach (ObjectId id in btr)
            {
                AttributeDefinition attDef =
                    tr.GetObject(id, OpenMode.ForRead) as AttributeDefinition;

                if (attDef == null)
                    continue;

                string tag = attDef.Tag;

                if (string.IsNullOrWhiteSpace(tag))
                    continue;

                object value = attDef.TextString;

                attributes[tag.Trim()] = value;
            }

            return attributes;
        }
        public static bool IsValidPolylineGeometry(CadPolyline polyline)
        {
            return polyline != null &&
                   polyline.Geometry != null &&
                   !polyline.Geometry.IsEmpty &&
                   polyline.Geometry.Length > 0;
        }
    }
}
