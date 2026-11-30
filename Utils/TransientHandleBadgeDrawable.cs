using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;
using Autodesk.AutoCAD.Runtime;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using AcadSolid = Autodesk.AutoCAD.DatabaseServices.Solid;

namespace process_pipeline.Utils
{
    /// <summary>
    /// 图面屏幕自适应句柄瞬态标签规格（Stage 11 Commit 11.4，方案 A）。
    /// 驻留纯内存，不向 DWG 数据库写入任何图元；通过 DrawableOverrule.ViewportDraw 按视口像素动态换算尺寸。
    /// </summary>
    public sealed class TransientHandleBadgeSpec
    {
        public Point3d AnchorPoint { get; }
        public string LabelText { get; }
        public short BorderColorIndex { get; }
        public int VerticalSlotOffset { get; }
        public double PixelTextHeight { get; }
        public bool AboveAnchor { get; }
        public double BorderPixelThickness { get; }

        public TransientHandleBadgeSpec(
            Point3d anchorPoint,
            string labelText,
            short borderColorIndex,
            int verticalSlotOffset = 0,
            double pixelTextHeight = 13.0,
            bool aboveAnchor = true,
            double borderPixelThickness = 3.0)
        {
            AnchorPoint = anchorPoint;
            LabelText = labelText ?? string.Empty;
            BorderColorIndex = borderColorIndex;
            VerticalSlotOffset = Math.Max(0, verticalSlotOffset);
            PixelTextHeight = pixelTextHeight > 4.0 ? pixelTextHeight : 13.0;
            AboveAnchor = aboveAnchor;
            BorderPixelThickness = borderPixelThickness > 0.5 ? borderPixelThickness : 3.0;
        }
    }

    /// <summary>
    /// 屏幕恒定像素宽度的瞬态矩形外框规格：
    /// 不依赖 CAD LWDISPLAY 线宽开关，也不随视口缩放变粗变细，在任意缩放级别下均保持恒定屏幕像素宽度（默认 3px）。
    /// </summary>
    public sealed class TransientScreenRectSpec
    {
        public Point3d MinPoint { get; }
        public Point3d MaxPoint { get; }
        public short ColorIndex { get; }
        public double PixelThickness { get; }

        public TransientScreenRectSpec(
            Point3d minPoint,
            Point3d maxPoint,
            short colorIndex,
            double pixelThickness = 3.0)
        {
            MinPoint = new Point3d(
                Math.Min(minPoint.X, maxPoint.X),
                Math.Min(minPoint.Y, maxPoint.Y),
                minPoint.Z);
            MaxPoint = new Point3d(
                Math.Max(minPoint.X, maxPoint.X),
                Math.Max(minPoint.Y, maxPoint.Y),
                minPoint.Z);
            ColorIndex = colorIndex;
            PixelThickness = pixelThickness > 0.5 ? pixelThickness : 3.0;
        }
    }

    /// <summary>
    /// 屏幕恒定像素宽度的瞬态高亮折线规格：
    /// 用于管线本体（A/B/C/对照管）与配对辅助连线，在任意缩放级别下保持恒定像素粗细；
    /// 底层载体使用内存 2D Solid（覆盖完整 2D 包围盒），既确保局部放大永不被视口裁剪，又避免向高频实体 Polyline 挂载全局 DrawableOverrule。
    /// </summary>
    public sealed class TransientScreenPolylineSpec
    {
        public IReadOnlyList<Point3d> Points { get; }
        public short ColorIndex { get; }
        public double PixelThickness { get; }
        public bool IsClosed { get; }

        public TransientScreenPolylineSpec(
            IReadOnlyList<Point3d> points,
            short colorIndex,
            double pixelThickness = 3.0,
            bool isClosed = false)
        {
            Points = points ?? Array.Empty<Point3d>();
            ColorIndex = colorIndex;
            PixelThickness = pixelThickness > 0.5 ? pixelThickness : 3.0;
            IsClosed = isClosed;
        }
    }

    /// <summary>
    /// 管理屏幕自适应瞬态标签、恒定像素宽矩形外框与恒定像素宽高亮线的 DrawableOverrule 宿主与内存注册表。
    /// 仅对主动注册的纯内存瞬态图元（ObjectId.IsNull）生效，对图纸数据库中任何常规实体零干扰、零开销。
    /// </summary>
    internal static class TransientHandleBadgeHost
    {
        private static readonly object SyncRoot = new object();
        private static readonly ConcurrentDictionary<IntPtr, TransientHandleBadgeSpec> ActiveBadgeSpecs =
            new ConcurrentDictionary<IntPtr, TransientHandleBadgeSpec>();
        private static readonly ConcurrentDictionary<IntPtr, TransientScreenRectSpec> ActiveRectSpecs =
            new ConcurrentDictionary<IntPtr, TransientScreenRectSpec>();
        private static readonly ConcurrentDictionary<IntPtr, TransientScreenPolylineSpec> ActivePolylineSpecs =
            new ConcurrentDictionary<IntPtr, TransientScreenPolylineSpec>();

        private static TransientHandleBadgeOverrule _pointOverrule;
        private static TransientScreenGeometryOverrule _geomOverrule;
        private static bool _overrulesRegistered;

        public static bool IsSolidGeometryOverruleActive => _overrulesRegistered && _geomOverrule != null;

        public static DBPoint CreateRegisteredBadgePoint(TransientHandleBadgeSpec spec)
        {
            if (spec == null || string.IsNullOrWhiteSpace(spec.LabelText))
                return null;

            EnsureOverrulesRegistered();

            var point = new DBPoint(spec.AnchorPoint)
            {
                ColorIndex = spec.BorderColorIndex
            };
            if (point.UnmanagedObject != IntPtr.Zero)
            {
                ActiveBadgeSpecs[point.UnmanagedObject] = spec;
            }
            return point;
        }

        public static AcadSolid CreateRegisteredRectSolid(TransientScreenRectSpec spec)
        {
            if (spec == null)
                return null;

            EnsureOverrulesRegistered();

            double minX = spec.MinPoint.X;
            double minY = spec.MinPoint.Y;
            double maxX = spec.MaxPoint.X;
            double maxY = spec.MaxPoint.Y;
            if (maxX - minX < 0.05) { minX -= 0.025; maxX += 0.025; }
            if (maxY - minY < 0.05) { minY -= 0.025; maxY += 0.025; }
            double z = spec.MinPoint.Z;

            // AutoCAD 2D Solid 顶点顺序为 BL, BR, TL, TR，形成无自交矩形包围盒，确保局部放大不被视口裁剪
            var solid = new AcadSolid(
                new Point3d(minX, minY, z),
                new Point3d(maxX, minY, z),
                new Point3d(minX, maxY, z),
                new Point3d(maxX, maxY, z))
            {
                ColorIndex = spec.ColorIndex
            };

            if (solid.UnmanagedObject != IntPtr.Zero)
            {
                ActiveRectSpecs[solid.UnmanagedObject] = spec;
            }
            return solid;
        }

        public static AcadSolid CreateRegisteredScreenPolylineSolid(TransientScreenPolylineSpec spec)
        {
            if (spec == null || spec.Points == null || spec.Points.Count < 2)
                return null;

            EnsureOverrulesRegistered();

            double minX = double.MaxValue;
            double minY = double.MaxValue;
            double maxX = double.MinValue;
            double maxY = double.MinValue;
            for (int i = 0; i < spec.Points.Count; i++)
            {
                Point3d pt = spec.Points[i];
                if (pt.X < minX) minX = pt.X;
                if (pt.Y < minY) minY = pt.Y;
                if (pt.X > maxX) maxX = pt.X;
                if (pt.Y > maxY) maxY = pt.Y;
            }
            if (maxX - minX < 0.05) { minX -= 0.025; maxX += 0.025; }
            if (maxY - minY < 0.05) { minY -= 0.025; maxY += 0.025; }
            double z = spec.Points[0].Z;

            var solid = new AcadSolid(
                new Point3d(minX, minY, z),
                new Point3d(maxX, minY, z),
                new Point3d(minX, maxY, z),
                new Point3d(maxX, maxY, z))
            {
                ColorIndex = spec.ColorIndex
            };

            if (solid.UnmanagedObject != IntPtr.Zero)
            {
                ActivePolylineSpecs[solid.UnmanagedObject] = spec;
            }
            return solid;
        }

        public static void UnregisterDrawable(Drawable drawable)
        {
            if (drawable == null)
                return;

            try
            {
                IntPtr ptr = drawable.UnmanagedObject;
                if (ptr != IntPtr.Zero)
                {
                    ActiveBadgeSpecs.TryRemove(ptr, out _);
                    ActiveRectSpecs.TryRemove(ptr, out _);
                    ActivePolylineSpecs.TryRemove(ptr, out _);
                }
            }
            catch
            {
                // 忽略已释放对象的指针访问异常
            }
        }

        public static void ClearAllSpecs()
        {
            ActiveBadgeSpecs.Clear();
            ActiveRectSpecs.Clear();
            ActivePolylineSpecs.Clear();
        }

        public static bool TryGetBadgeSpec(IntPtr unmanagedPtr, out TransientHandleBadgeSpec spec)
        {
            if (unmanagedPtr == IntPtr.Zero)
            {
                spec = null;
                return false;
            }
            return ActiveBadgeSpecs.TryGetValue(unmanagedPtr, out spec);
        }

        public static bool HasBadgeSpec(IntPtr unmanagedPtr)
        {
            return unmanagedPtr != IntPtr.Zero && ActiveBadgeSpecs.ContainsKey(unmanagedPtr);
        }

        public static bool TryGetRectSpec(IntPtr unmanagedPtr, out TransientScreenRectSpec spec)
        {
            if (unmanagedPtr == IntPtr.Zero)
            {
                spec = null;
                return false;
            }
            return ActiveRectSpecs.TryGetValue(unmanagedPtr, out spec);
        }

        public static bool TryGetPolylineSpec(IntPtr unmanagedPtr, out TransientScreenPolylineSpec spec)
        {
            if (unmanagedPtr == IntPtr.Zero)
            {
                spec = null;
                return false;
            }
            return ActivePolylineSpecs.TryGetValue(unmanagedPtr, out spec);
        }

        public static bool HasScreenGeomSpec(IntPtr unmanagedPtr)
        {
            return unmanagedPtr != IntPtr.Zero &&
                   (ActiveRectSpecs.ContainsKey(unmanagedPtr) || ActivePolylineSpecs.ContainsKey(unmanagedPtr));
        }

        private static void EnsureOverrulesRegistered()
        {
            if (_overrulesRegistered)
                return;

            lock (SyncRoot)
            {
                if (_overrulesRegistered)
                    return;

                try
                {
                    _pointOverrule = new TransientHandleBadgeOverrule();
                    Overrule.AddOverrule(RXObject.GetClass(typeof(DBPoint)), _pointOverrule, false);

                    // 方案 A 性能优化：将屏幕恒定宽瞬态几何重写挂载至管网图几乎为零的冷门图元 Solid，
                    // 彻底消除全图 REGEN 时对数千条持久化 Polyline 的 C++ -> C# 跨边界 IsApplicable 回调开销
                    _geomOverrule = new TransientScreenGeometryOverrule();
                    Overrule.AddOverrule(RXObject.GetClass(typeof(AcadSolid)), _geomOverrule, false);

                    Overrule.Overruling = true;
                    _overrulesRegistered = true;
                }
                catch
                {
                    // 在极少数受限无头宿主中若注册失败，不阻断主流程
                }
            }
        }

        /// <summary>
        /// 在插件卸载（IExtensionApplication.Terminate）时主动注销全局 DrawableOverrule 并清空注册表，
        /// 防止 AutoCAD 退出阶段发生卸载顺序冲突。
        /// </summary>
        public static void UnregisterOverrules()
        {
            ClearAllSpecs();

            lock (SyncRoot)
            {
                if (!_overrulesRegistered)
                    return;

                try
                {
                    if (_pointOverrule != null)
                    {
                        Overrule.RemoveOverrule(RXObject.GetClass(typeof(DBPoint)), _pointOverrule);
                        _pointOverrule.Dispose();
                        _pointOverrule = null;
                    }
                }
                catch { }

                try
                {
                    if (_geomOverrule != null)
                    {
                        Overrule.RemoveOverrule(RXObject.GetClass(typeof(AcadSolid)), _geomOverrule);
                        _geomOverrule.Dispose();
                        _geomOverrule = null;
                    }
                }
                catch { }

                _overrulesRegistered = false;
            }
        }

        internal static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value) && Math.Abs(value) < 1e12;
        }

        internal static bool IsFinitePoint(Point3d pt)
        {
            return IsFinite(pt.X) && IsFinite(pt.Y) && IsFinite(pt.Z);
        }

        internal static bool TryResolveSafePixelsPerUnit(ViewportDraw vd, Point3d referencePoint, out double pxPerUnit)
        {
            pxPerUnit = 1.0;
            if (vd?.Viewport == null || !IsFinitePoint(referencePoint))
                return false;

            try
            {
                Point2d pixelsPerUnit = vd.Viewport.GetNumPixelsInUnitSquare(referencePoint);
                double raw = Math.Max(Math.Abs(pixelsPerUnit.Y), Math.Abs(pixelsPerUnit.X));
                if (double.IsNaN(raw) || double.IsInfinity(raw) || raw <= 1e-9)
                    return false;

                // 限制合理像素换算上下界，避免极远缩小或极近放大时世界坐标偏移量溢出或下溢为退化零面积多边形
                if (raw < 1e-5) raw = 1e-5;
                if (raw > 1e6) raw = 1e6;
                pxPerUnit = raw;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 复用局部 Point3dCollection 提交非退化有限四边形至 AcGiViewportGeometry.Polygon，
        /// 杜绝 NaN/Infinity 或共线零面积多边形进入 DirectX 三角剖分器引发非托管崩溃。
        /// </summary>
        internal static void TrySubmitQuadPolygon(
            ViewportGeometry geometry,
            Point3dCollection reusablePts,
            Point3d p0,
            Point3d p1,
            Point3d p2,
            Point3d p3)
        {
            if (geometry == null || reusablePts == null)
                return;

            if (!IsFinitePoint(p0) || !IsFinitePoint(p1) || !IsFinitePoint(p2) || !IsFinitePoint(p3))
                return;

            Vector3d e01 = p1 - p0;
            Vector3d e03 = p3 - p0;
            Vector3d e12 = p2 - p1;
            Vector3d e23 = p3 - p2;

            // 至少有一个三角形面积非零，防止共线退化多边形进入渲染管线
            if (e01.CrossProduct(e03).Length <= 1e-12 && e12.CrossProduct(e23).Length <= 1e-12)
                return;

            reusablePts.Clear();
            reusablePts.Add(p0);
            reusablePts.Add(p1);
            reusablePts.Add(p2);
            reusablePts.Add(p3);
            geometry.Polygon(reusablePts);
        }

        internal static EntityColor ResolveRoleBorderColor(short aciColorIndex)
        {
            switch (aciColorIndex)
            {
                case 4: // ArcGIS 亮青 (#00FFFF)：当前选中主目标管线（A / 本图主管线）
                    return new EntityColor(0, 255, 255);
                case 3: // 醒目亮绿 (#00FF66)：关联文字标注/属性块/箭头外框，及 CHKRULE 占锁对照规划管 A1
                    return new EntityColor(0, 255, 102);
                case 30: // 亮橙 (#FF9E2C)：外部上版管线 B 及其 ws 块，及非维护规则对照/占用相邻管线（如 [102]）
                    return new EntityColor(255, 158, 44);
                case 2: // 亮黄 (#FFE600)：外部勘测管线 C
                    return new EntityColor(255, 230, 0);
                case 6: // 亮洋红 (#FF55FF)
                    return new EntityColor(255, 85, 255);
                case 1: // 亮红 (#FF5555)：告警/配对连线锚定
                    return new EntityColor(255, 85, 85);
                default:
                    return new EntityColor(230, 235, 242);
            }
        }

        internal static EntityColor ResolveRoleTextColor(short aciColorIndex)
        {
            // 句柄编号文字直接使用与外框完全一致的醒目高亮色，在深炭灰底框上高对比度一致呈现
            return ResolveRoleBorderColor(aciColorIndex);
        }

        /// <summary>
        /// 用 4 条无缝拼接的填充边框条在指定局部坐标系（origin, right, up）下绘制屏幕恒定像素宽度的矩形边框（复用局部 Point3dCollection）。
        /// </summary>
        internal static void DrawFilledFrameStrips(
            ViewportDraw vd,
            Point3dCollection reusablePts,
            Point3d origin,
            Vector3d right,
            Vector3d up,
            double boxW,
            double boxH,
            double halfT,
            EntityColor color)
        {
            if (vd == null || reusablePts == null || !IsFinitePoint(origin) || !IsFinite(boxW) || !IsFinite(boxH) || !IsFinite(halfT) || halfT <= 1e-12)
                return;

            vd.SubEntityTraits.FillType = FillType.FillAlways;
            vd.SubEntityTraits.Transparency = new Transparency(255);
            vd.SubEntityTraits.TrueColor = color;

            double outL = -halfT;
            double outR = boxW + halfT;
            double outB = -halfT;
            double outT = boxH + halfT;

            double inL = halfT;
            double inR = boxW - halfT;
            double inB = halfT;
            double inT = boxH - halfT;

            if (inL >= inR || inB >= inT)
            {
                TrySubmitQuadPolygon(
                    vd.Geometry,
                    reusablePts,
                    origin + right * outL + up * outB,
                    origin + right * outR + up * outB,
                    origin + right * outR + up * outT,
                    origin + right * outL + up * outT);
                return;
            }

            // 底边条
            TrySubmitQuadPolygon(
                vd.Geometry,
                reusablePts,
                origin + right * outL + up * outB,
                origin + right * outR + up * outB,
                origin + right * outR + up * inB,
                origin + right * outL + up * inB);

            // 顶边条
            TrySubmitQuadPolygon(
                vd.Geometry,
                reusablePts,
                origin + right * outL + up * inT,
                origin + right * outR + up * inT,
                origin + right * outR + up * outT,
                origin + right * outL + up * outT);

            // 左边条
            TrySubmitQuadPolygon(
                vd.Geometry,
                reusablePts,
                origin + right * outL + up * inB,
                origin + right * inL + up * inB,
                origin + right * inL + up * inT,
                origin + right * outL + up * inT);

            // 右边条
            TrySubmitQuadPolygon(
                vd.Geometry,
                reusablePts,
                origin + right * inR + up * inB,
                origin + right * outR + up * inB,
                origin + right * outR + up * inT,
                origin + right * inR + up * inT);
        }
    }

    /// <summary>
    /// 针对内存瞬态 2D Solid 的屏幕恒定像素宽矩形外框与高亮管线绘制器（方案 A 性能优化）：
    /// - 仅挂载在市政管网图中几乎不存在的 Solid 类型上，全图 REGEN 对持久化 Polyline 零回调、零开销；
    /// - 仅拦截纯内存瞬态 Solid（ObjectId.IsNull），图纸数据库实体直接放行；
    /// - 底层 2D Solid 持有完整 2D 几何包围盒，放大查看管线端点或外框一角时永不被视口裁剪；
    /// - 通过 Viewport.GetNumPixelsInUnitSquare 实时换算 3px 屏幕恒定线宽，不依赖 LWDISPLAY 开关。
    /// </summary>
    internal sealed class TransientScreenGeometryOverrule : DrawableOverrule
    {
        public TransientScreenGeometryOverrule()
        {
            SetCustomFilter();
        }

        public override bool IsApplicable(RXObject overruledSubject)
        {
            if (overruledSubject == null || overruledSubject.IsDisposed)
                return false;

            try
            {
                // 图纸数据库里的任何持久化 Solid 直接纳秒级放行
                if (overruledSubject is DBObject dbo && !dbo.ObjectId.IsNull)
                    return false;

                return TransientHandleBadgeHost.HasScreenGeomSpec(overruledSubject.UnmanagedObject);
            }
            catch
            {
                return false;
            }
        }

        public override int SetAttributes(Drawable drawable, DrawableTraits traits)
        {
            try
            {
                int attrs = base.SetAttributes(drawable, traits);
                if (drawable != null && !drawable.IsDisposed && TransientHandleBadgeHost.HasScreenGeomSpec(drawable.UnmanagedObject))
                {
                    attrs |= (int)(DrawableAttributes.ViewDependentViewportDraw | DrawableAttributes.RegenDraw);
                }
                return attrs;
            }
            catch
            {
                return 0;
            }
        }

        public override bool WorldDraw(Drawable drawable, WorldDraw wd)
        {
            try
            {
                if (drawable != null && !drawable.IsDisposed && TransientHandleBadgeHost.HasScreenGeomSpec(drawable.UnmanagedObject))
                {
                    return false;
                }
                return base.WorldDraw(drawable, wd);
            }
            catch
            {
                return false;
            }
        }

        public override void ViewportDraw(Drawable drawable, ViewportDraw vd)
        {
            if (drawable == null || drawable.IsDisposed || vd == null)
                return;

            try
            {
                IntPtr ptr = drawable.UnmanagedObject;
                if (ptr == IntPtr.Zero)
                    return;

                if (TransientHandleBadgeHost.TryGetRectSpec(ptr, out TransientScreenRectSpec rectSpec) && rectSpec != null)
                {
                    DrawScreenConstantRect(vd, rectSpec);
                    return;
                }

                if (TransientHandleBadgeHost.TryGetPolylineSpec(ptr, out TransientScreenPolylineSpec polySpec) && polySpec != null)
                {
                    DrawScreenConstantPolyline(vd, polySpec);
                    return;
                }

                base.ViewportDraw(drawable, vd);
            }
            catch
            {
                // 严禁任何托管异常穿透回 AcGs C++ 渲染栈
            }
        }

        private static void DrawScreenConstantRect(ViewportDraw vd, TransientScreenRectSpec spec)
        {
            try
            {
                double x1 = spec.MinPoint.X;
                double y1 = spec.MinPoint.Y;
                double x2 = spec.MaxPoint.X;
                double y2 = spec.MaxPoint.Y;
                double z = spec.MinPoint.Z;
                if (!TransientHandleBadgeHost.IsFinite(x1) || !TransientHandleBadgeHost.IsFinite(y1) ||
                    !TransientHandleBadgeHost.IsFinite(x2) || !TransientHandleBadgeHost.IsFinite(y2) ||
                    !TransientHandleBadgeHost.IsFinite(z))
                {
                    return;
                }

                Point3d center = new Point3d((x1 + x2) * 0.5, (y1 + y2) * 0.5, z);
                if (!TransientHandleBadgeHost.TryResolveSafePixelsPerUnit(vd, center, out double pxPerUnit))
                    return;

                double halfT = (spec.PixelThickness * 0.5) / pxPerUnit;
                Point3d origin = new Point3d(x1, y1, z);
                using (var reusablePts = new Point3dCollection())
                {
                    TransientHandleBadgeHost.DrawFilledFrameStrips(
                        vd,
                        reusablePts,
                        origin,
                        Vector3d.XAxis,
                        Vector3d.YAxis,
                        x2 - x1,
                        y2 - y1,
                        halfT,
                        TransientHandleBadgeHost.ResolveRoleBorderColor(spec.ColorIndex));
                }
            }
            catch
            {
                // 忽略单帧渲染异常
            }
        }

        private static void DrawScreenConstantPolyline(ViewportDraw vd, TransientScreenPolylineSpec spec)
        {
            try
            {
                var pts = spec.Points;
                if (pts == null || pts.Count < 2)
                    return;

                Point3d repPt = pts[pts.Count / 2];
                if (!TransientHandleBadgeHost.TryResolveSafePixelsPerUnit(vd, repPt, out double pxPerUnit))
                    return;

                double halfT = (spec.PixelThickness * 0.5) / pxPerUnit;
                if (!TransientHandleBadgeHost.IsFinite(halfT) || halfT <= 1e-12)
                    return;

                Matrix3d eyeToWorld = vd.Viewport.EyeToWorldTransform;
                Vector3d normal = Vector3d.ZAxis.TransformBy(eyeToWorld);
                normal = normal.Length < 1e-9 ? Vector3d.ZAxis : normal.GetNormal();

                vd.SubEntityTraits.FillType = FillType.FillAlways;
                vd.SubEntityTraits.Transparency = new Transparency(255);
                vd.SubEntityTraits.TrueColor = TransientHandleBadgeHost.ResolveRoleBorderColor(spec.ColorIndex);

                using (var reusablePts = new Point3dCollection())
                {
                    int segCount = spec.IsClosed ? pts.Count : pts.Count - 1;
                    for (int i = 0; i < segCount; i++)
                    {
                        Point3d a = pts[i];
                        Point3d b = pts[(i + 1) % pts.Count];
                        if (!TransientHandleBadgeHost.IsFinitePoint(a) || !TransientHandleBadgeHost.IsFinitePoint(b))
                            continue;

                        Vector3d dir = b - a;
                        if (dir.Length <= 1e-6)
                            continue;

                        Vector3d perp = normal.CrossProduct(dir);
                        if (perp.Length <= 1e-9)
                        {
                            perp = Vector3d.ZAxis.CrossProduct(dir);
                        }
                        if (perp.Length <= 1e-9)
                            continue;

                        perp = perp.GetNormal() * halfT;
                        TransientHandleBadgeHost.TrySubmitQuadPolygon(
                            vd.Geometry,
                            reusablePts,
                            a - perp,
                            b - perp,
                            b + perp,
                            a + perp);
                    }

                    // 在折点处补齐八边形圆滑衔接帽，消除 L/U 型急弯折点缺口
                    int jointStart = spec.IsClosed ? 0 : 1;
                    int jointEnd = spec.IsClosed ? pts.Count : pts.Count - 1;
                    if (jointEnd > jointStart && halfT > 1e-7)
                    {
                        Vector3d right = Vector3d.XAxis.TransformBy(eyeToWorld);
                        Vector3d up = Vector3d.YAxis.TransformBy(eyeToWorld);
                        if (right.Length < 1e-9 || up.Length < 1e-9)
                        {
                            right = Vector3d.XAxis;
                            up = Vector3d.YAxis;
                        }
                        else
                        {
                            right = right.GetNormal();
                            up = up.GetNormal();
                        }

                        const int CapSides = 8;
                        for (int j = jointStart; j < jointEnd; j++)
                        {
                            Point3d v = pts[j];
                            if (!TransientHandleBadgeHost.IsFinitePoint(v))
                                continue;

                            reusablePts.Clear();
                            bool capValid = true;
                            for (int k = 0; k < CapSides; k++)
                            {
                                double ang = (2.0 * Math.PI * k) / CapSides;
                                Point3d capPt = v + right * (Math.Cos(ang) * halfT) + up * (Math.Sin(ang) * halfT);
                                if (!TransientHandleBadgeHost.IsFinitePoint(capPt))
                                {
                                    capValid = false;
                                    break;
                                }
                                reusablePts.Add(capPt);
                            }
                            if (capValid && reusablePts.Count == CapSides)
                            {
                                vd.Geometry.Polygon(reusablePts);
                            }
                        }
                    }
                }
            }
            catch
            {
                // 忽略单帧渲染异常
            }
        }
    }

    /// <summary>
    /// 针对内存瞬态 DBPoint 的屏幕恒定像素句柄标签绘制器：
    /// - WorldDraw 返回 false，确保每次缩放/平移均触发 ViewportDraw；
    /// - ViewportDraw 通过 Viewport.GetNumPixelsInUnitSquare 实时将屏幕像素折算为世界坐标尺寸；
    /// - 绘制深炭灰半透明底框 + 角色高亮色 3px 屏幕恒定宽边框 + 清晰可读文本，支持自动竖向错行防重叠。
    /// </summary>
    internal sealed class TransientHandleBadgeOverrule : DrawableOverrule
    {
        public TransientHandleBadgeOverrule()
        {
            SetCustomFilter();
        }

        public override bool IsApplicable(RXObject overruledSubject)
        {
            if (overruledSubject == null || overruledSubject.IsDisposed)
                return false;

            try
            {
                if (overruledSubject is DBObject dbo && !dbo.ObjectId.IsNull)
                    return false;

                return TransientHandleBadgeHost.HasBadgeSpec(overruledSubject.UnmanagedObject);
            }
            catch
            {
                return false;
            }
        }

        public override int SetAttributes(Drawable drawable, DrawableTraits traits)
        {
            try
            {
                int attrs = base.SetAttributes(drawable, traits);
                if (drawable != null && !drawable.IsDisposed &&
                    TransientHandleBadgeHost.TryGetBadgeSpec(drawable.UnmanagedObject, out TransientHandleBadgeSpec spec) && spec != null)
                {
                    attrs |= (int)(DrawableAttributes.ViewDependentViewportDraw | DrawableAttributes.RegenDraw);
                    if (traits is SubEntityTraits subTraits)
                    {
                        subTraits.Color = spec.BorderColorIndex;
                    }
                }
                return attrs;
            }
            catch
            {
                return 0;
            }
        }

        public override bool WorldDraw(Drawable drawable, WorldDraw wd)
        {
            try
            {
                if (drawable != null && !drawable.IsDisposed && TransientHandleBadgeHost.HasBadgeSpec(drawable.UnmanagedObject))
                {
                    // 返回 false 强制进入 ViewportDraw，按当前视口缩放比例动态渲染屏幕恒定字号
                    return false;
                }

                return base.WorldDraw(drawable, wd);
            }
            catch
            {
                return false;
            }
        }

        public override void ViewportDraw(Drawable drawable, ViewportDraw vd)
        {
            if (drawable == null || drawable.IsDisposed || vd == null)
                return;

            try
            {
                IntPtr ptr = drawable.UnmanagedObject;
                if (ptr == IntPtr.Zero ||
                    !TransientHandleBadgeHost.TryGetBadgeSpec(ptr, out TransientHandleBadgeSpec spec) ||
                    spec == null ||
                    string.IsNullOrWhiteSpace(spec.LabelText))
                {
                    base.ViewportDraw(drawable, vd);
                    return;
                }

                if (!TransientHandleBadgeHost.TryResolveSafePixelsPerUnit(vd, spec.AnchorPoint, out double pxPerUnit))
                    return;

                double worldPerPixel = 1.0 / pxPerUnit;

                // 计算屏幕水平/垂直基向量，确保任意旋转视图/UCS 下标签始终水平正向可读
                Matrix3d eyeToWorld = vd.Viewport.EyeToWorldTransform;
                Vector3d right = Vector3d.XAxis.TransformBy(eyeToWorld);
                Vector3d up = Vector3d.YAxis.TransformBy(eyeToWorld);
                Vector3d normal = Vector3d.ZAxis.TransformBy(eyeToWorld);
                if (right.Length < 1e-9 || up.Length < 1e-9 || normal.Length < 1e-9)
                {
                    right = Vector3d.XAxis;
                    up = Vector3d.YAxis;
                    normal = Vector3d.ZAxis;
                }
                else
                {
                    right = right.GetNormal();
                    up = up.GetNormal();
                    normal = normal.GetNormal();
                }

                double textHeight = spec.PixelTextHeight * worldPerPixel;
                double padX = 7.0 * worldPerPixel;
                double padY = 4.5 * worldPerPixel;
                double textWidth = EstimateTextWidth(spec.LabelText, textHeight);
                double boxW = textWidth + padX * 2.0;
                double boxH = textHeight + padY * 2.0;
                double borderHalfT = (spec.BorderPixelThickness * 0.5) * worldPerPixel;

                double baseLiftY = (spec.AboveAnchor ? 6.0 : 0.0) * worldPerPixel;
                double slotPitch = boxH + (spec.BorderPixelThickness + 4.0) * worldPerPixel;
                double offsetY = baseLiftY + spec.VerticalSlotOffset * slotPitch;

                Point3d bottomCenter = spec.AnchorPoint + up * offsetY;
                Point3d origin = bottomCenter - right * (boxW * 0.5);
                Point3d p0 = origin;
                Point3d p1 = origin + right * boxW;
                Point3d p2 = p1 + up * boxH;
                Point3d p3 = origin + up * boxH;

                EntityColor borderColor = TransientHandleBadgeHost.ResolveRoleBorderColor(spec.BorderColorIndex);

                // 单次 ViewportDraw 内全程复用同一个 Point3dCollection，避免每帧产生上百次非托管数组堆分配
                using (var reusablePts = new Point3dCollection())
                {
                    // 1. 仅当标签因防重叠抬升错行（slot > 0）时绘制细引导短线，零缝隙贴边角标无需引导线
                    if (spec.VerticalSlotOffset > 0 &&
                        TransientHandleBadgeHost.IsFinitePoint(spec.AnchorPoint) &&
                        TransientHandleBadgeHost.IsFinitePoint(bottomCenter) &&
                        spec.AnchorPoint.DistanceTo(bottomCenter) > 1e-9)
                    {
                        vd.SubEntityTraits.FillType = FillType.FillNever;
                        vd.SubEntityTraits.Transparency = new Transparency(215);
                        vd.SubEntityTraits.TrueColor = borderColor;
                        vd.SubEntityTraits.LineWeight = LineWeight.LineWeight018;

                        reusablePts.Clear();
                        reusablePts.Add(spec.AnchorPoint);
                        reusablePts.Add(bottomCenter);
                        vd.Geometry.Polyline(reusablePts, normal, IntPtr.Zero);
                    }

                    // 2. 深炭灰半透明底框（深/浅 CAD 背景下均保持高对比度）
                    vd.SubEntityTraits.FillType = FillType.FillAlways;
                    vd.SubEntityTraits.TrueColor = new EntityColor(24, 28, 36);
                    vd.SubEntityTraits.Transparency = new Transparency(225);
                    TransientHandleBadgeHost.TrySubmitQuadPolygon(vd.Geometry, reusablePts, p0, p1, p2, p3);

                    // 3. 角色高亮色 3px 屏幕恒定宽加粗边框（与外包框视觉粗细完全一致，不随缩放变化）
                    TransientHandleBadgeHost.DrawFilledFrameStrips(
                        vd,
                        reusablePts,
                        origin,
                        right,
                        up,
                        boxW,
                        boxH,
                        borderHalfT,
                        borderColor);

                    // 4. 句柄文本：彻底绕开 AutoCAD 2019 DirectTopmost 下 Geometry.Text 忽略颜色固定变蓝的 AcGi 底层缺陷，
                    //    直接使用与外框完全一致的 Polygon 填充笔画矢量字库渲染（1.7px 屏幕恒定粗细、100% 精确与外框同色、零字体加载开销）
                    vd.SubEntityTraits.FillType = FillType.FillAlways;
                    vd.SubEntityTraits.Transparency = new Transparency(255);
                    vd.SubEntityTraits.TrueColor = borderColor;
                    Point3d textPos = origin + right * padX + up * padY;
                    DrawPolygonVectorText(vd, reusablePts, textPos, right, up, textHeight, worldPerPixel, spec.LabelText);
                }
            }
            catch
            {
                // 忽略单帧渲染异常，保证视口绘制稳定
            }
        }

        private static readonly Dictionary<char, (double Advance, double[][][] Polylines)> VectorGlyphs = BuildVectorGlyphs();

        private static void DrawPolygonVectorText(
            ViewportDraw vd,
            Point3dCollection reusablePts,
            Point3d startPos,
            Vector3d right,
            Vector3d up,
            double textHeight,
            double worldPerPixel,
            string labelText)
        {
            if (string.IsNullOrEmpty(labelText) || !TransientHandleBadgeHost.IsFinitePoint(startPos))
                return;

            double halfStroke = 0.85 * worldPerPixel; // 1.7px 清晰加粗屏幕恒定笔画
            if (!TransientHandleBadgeHost.IsFinite(halfStroke) || halfStroke <= 1e-12)
                return;

            double cursorX = 0.0;
            double charSpacing = 0.14 * textHeight;

            foreach (char rawCh in labelText)
            {
                if (rawCh == ' ')
                {
                    cursorX += 0.42 * textHeight;
                    continue;
                }

                char key = VectorGlyphs.ContainsKey(rawCh) ? rawCh : char.ToUpperInvariant(rawCh);
                if (!VectorGlyphs.TryGetValue(key, out var glyph))
                {
                    // 极少数非 ASCII 字符回退至原生 Geometry.Text
                    Point3d chPos = startPos + right * cursorX;
                    if (TransientHandleBadgeHost.IsFinitePoint(chPos))
                    {
                        vd.Geometry.Text(
                            chPos,
                            right.CrossProduct(up).GetNormal(),
                            right,
                            textHeight,
                            0.85,
                            0.0,
                            rawCh.ToString());
                    }
                    cursorX += 0.95 * textHeight;
                    continue;
                }

                Point3d glyphOrigin = startPos + right * cursorX;
                foreach (double[][] stroke in glyph.Polylines)
                {
                    for (int i = 0; i < stroke.Length - 1; i++)
                    {
                        Point3d a = glyphOrigin + right * (stroke[i][0] * textHeight) + up * (stroke[i][1] * textHeight);
                        Point3d b = glyphOrigin + right * (stroke[i + 1][0] * textHeight) + up * (stroke[i + 1][1] * textHeight);
                        DrawStrokeQuad(vd, reusablePts, a, b, right, up, halfStroke);
                    }
                }

                cursorX += glyph.Advance * textHeight + charSpacing;
            }
        }

        private static void DrawStrokeQuad(
            ViewportDraw vd,
            Point3dCollection reusablePts,
            Point3d a,
            Point3d b,
            Vector3d right,
            Vector3d up,
            double halfT)
        {
            if (!TransientHandleBadgeHost.IsFinitePoint(a) || !TransientHandleBadgeHost.IsFinitePoint(b))
                return;

            Vector3d seg = b - a;
            double len = seg.Length;
            if (len <= 1e-8)
            {
                // 点状字符（如小数点）绘制小方块
                TransientHandleBadgeHost.TrySubmitQuadPolygon(
                    vd.Geometry,
                    reusablePts,
                    a - right * halfT - up * halfT,
                    a + right * halfT - up * halfT,
                    a + right * halfT + up * halfT,
                    a - right * halfT + up * halfT);
                return;
            }

            Vector3d dir = seg / len;
            Vector3d normal = right.CrossProduct(up);
            Vector3d perp = normal.CrossProduct(dir);
            if (perp.Length <= 1e-9)
                return;

            perp = perp.GetNormal() * halfT;
            Vector3d cap = dir * (halfT * 0.72);
            Point3d aExt = a - cap;
            Point3d bExt = b + cap;

            TransientHandleBadgeHost.TrySubmitQuadPolygon(
                vd.Geometry,
                reusablePts,
                aExt - perp,
                bExt - perp,
                bExt + perp,
                aExt + perp);
        }

        internal static double EstimateTextWidth(string text, double textHeight)
        {
            if (string.IsNullOrEmpty(text))
                return textHeight;

            double total = 0.0;
            double charSpacing = 0.14 * textHeight;
            for (int i = 0; i < text.Length; i++)
            {
                char rawCh = text[i];
                if (rawCh == ' ')
                {
                    total += 0.42 * textHeight;
                    continue;
                }

                char key = VectorGlyphs.ContainsKey(rawCh) ? rawCh : char.ToUpperInvariant(rawCh);
                if (VectorGlyphs.TryGetValue(key, out var glyph))
                {
                    total += glyph.Advance * textHeight;
                    if (i < text.Length - 1)
                        total += charSpacing;
                }
                else
                {
                    total += 0.95 * textHeight;
                }
            }

            return Math.Max(textHeight * 1.2, total);
        }

        private static Dictionary<char, (double Advance, double[][][] Polylines)> BuildVectorGlyphs()
        {
            double[] P(double x, double y) => new[] { x, y };
            double[][] S(params double[][] pts) => pts;

            return new Dictionary<char, (double, double[][][])>
            {
                // 数字 0-9（标准工程等宽 0.62）
                ['0'] = (0.62, new[] { S(P(0.18, 0.0), P(0.44, 0.0), P(0.58, 0.16), P(0.58, 0.84), P(0.44, 1.0), P(0.18, 1.0), P(0.04, 0.84), P(0.04, 0.16), P(0.18, 0.0)), S(P(0.14, 0.22), P(0.48, 0.78)) }),
                ['1'] = (0.54, new[] { S(P(0.14, 0.80), P(0.32, 1.0), P(0.32, 0.0)), S(P(0.10, 0.0), P(0.52, 0.0)) }),
                ['2'] = (0.62, new[] { S(P(0.06, 0.80), P(0.18, 1.0), P(0.46, 1.0), P(0.58, 0.84), P(0.58, 0.64), P(0.06, 0.0), P(0.60, 0.0)) }),
                ['3'] = (0.62, new[] { S(P(0.06, 0.84), P(0.18, 1.0), P(0.46, 1.0), P(0.58, 0.86), P(0.58, 0.64), P(0.44, 0.52), P(0.24, 0.52)), S(P(0.44, 0.52), P(0.58, 0.38), P(0.58, 0.14), P(0.46, 0.0), P(0.18, 0.0), P(0.06, 0.14)) }),
                ['4'] = (0.64, new[] { S(P(0.46, 0.0), P(0.46, 1.0), P(0.04, 0.32), P(0.60, 0.32)) }),
                ['5'] = (0.62, new[] { S(P(0.56, 1.0), P(0.10, 1.0), P(0.08, 0.54), P(0.44, 0.54), P(0.58, 0.40), P(0.58, 0.14), P(0.44, 0.0), P(0.16, 0.0), P(0.06, 0.14)) }),
                ['6'] = (0.62, new[] { S(P(0.54, 0.88), P(0.42, 1.0), P(0.20, 1.0), P(0.06, 0.82), P(0.06, 0.16), P(0.18, 0.0), P(0.46, 0.0), P(0.58, 0.16), P(0.58, 0.42), P(0.46, 0.54), P(0.18, 0.54), P(0.06, 0.42)) }),
                ['7'] = (0.60, new[] { S(P(0.04, 1.0), P(0.58, 1.0), P(0.22, 0.0)) }),
                ['8'] = (0.62, new[] { S(P(0.18, 0.52), P(0.06, 0.64), P(0.06, 0.86), P(0.18, 1.0), P(0.44, 1.0), P(0.56, 0.86), P(0.56, 0.64), P(0.44, 0.52), P(0.18, 0.52), P(0.04, 0.38), P(0.04, 0.14), P(0.18, 0.0), P(0.44, 0.0), P(0.58, 0.14), P(0.58, 0.38), P(0.44, 0.52)) }),
                ['9'] = (0.62, new[] { S(P(0.08, 0.12), P(0.20, 0.0), P(0.44, 0.0), P(0.58, 0.18), P(0.58, 0.84), P(0.46, 1.0), P(0.18, 1.0), P(0.06, 0.84), P(0.06, 0.58), P(0.18, 0.46), P(0.46, 0.46), P(0.58, 0.58)) }),

                // 大写字母 A-Z（十六进制 A-F、角色前缀 A/B/C、DN 等）
                ['A'] = (0.66, new[] { S(P(0.04, 0.0), P(0.33, 1.0), P(0.62, 0.0)), S(P(0.14, 0.32), P(0.52, 0.32)) }),
                ['B'] = (0.64, new[] { S(P(0.06, 0.0), P(0.06, 1.0), P(0.44, 1.0), P(0.58, 0.88), P(0.58, 0.64), P(0.44, 0.52), P(0.06, 0.52)), S(P(0.44, 0.52), P(0.60, 0.38), P(0.60, 0.14), P(0.44, 0.0), P(0.06, 0.0)) }),
                ['C'] = (0.62, new[] { S(P(0.58, 0.84), P(0.44, 1.0), P(0.20, 1.0), P(0.06, 0.82), P(0.06, 0.18), P(0.20, 0.0), P(0.44, 0.0), P(0.58, 0.16)) }),
                ['D'] = (0.64, new[] { S(P(0.06, 0.0), P(0.06, 1.0), P(0.40, 1.0), P(0.58, 0.80), P(0.58, 0.20), P(0.40, 0.0), P(0.06, 0.0)) }),
                ['E'] = (0.58, new[] { S(P(0.54, 1.0), P(0.06, 1.0), P(0.06, 0.0), P(0.56, 0.0)), S(P(0.06, 0.52), P(0.46, 0.52)) }),
                ['F'] = (0.56, new[] { S(P(0.54, 1.0), P(0.06, 1.0), P(0.06, 0.0)), S(P(0.06, 0.52), P(0.44, 0.52)) }),
                ['G'] = (0.64, new[] { S(P(0.58, 0.84), P(0.44, 1.0), P(0.20, 1.0), P(0.06, 0.82), P(0.06, 0.18), P(0.20, 0.0), P(0.46, 0.0), P(0.58, 0.14), P(0.58, 0.46), P(0.34, 0.46)) }),
                ['H'] = (0.64, new[] { S(P(0.06, 0.0), P(0.06, 1.0)), S(P(0.58, 0.0), P(0.58, 1.0)), S(P(0.06, 0.52), P(0.58, 0.52)) }),
                ['I'] = (0.36, new[] { S(P(0.18, 0.0), P(0.18, 1.0)), S(P(0.04, 1.0), P(0.32, 1.0)), S(P(0.04, 0.0), P(0.32, 0.0)) }),
                ['J'] = (0.56, new[] { S(P(0.50, 1.0), P(0.50, 0.18), P(0.36, 0.0), P(0.16, 0.0), P(0.04, 0.16)) }),
                ['K'] = (0.62, new[] { S(P(0.06, 0.0), P(0.06, 1.0)), S(P(0.58, 1.0), P(0.06, 0.44)), S(P(0.22, 0.60), P(0.58, 0.0)) }),
                ['L'] = (0.56, new[] { S(P(0.06, 1.0), P(0.06, 0.0), P(0.54, 0.0)) }),
                ['M'] = (0.76, new[] { S(P(0.06, 0.0), P(0.06, 1.0), P(0.38, 0.36), P(0.70, 1.0), P(0.70, 0.0)) }),
                ['N'] = (0.64, new[] { S(P(0.06, 0.0), P(0.06, 1.0), P(0.58, 0.0), P(0.58, 1.0)) }),
                ['O'] = (0.64, new[] { S(P(0.20, 0.0), P(0.44, 0.0), P(0.58, 0.18), P(0.58, 0.82), P(0.44, 1.0), P(0.20, 1.0), P(0.06, 0.82), P(0.06, 0.18), P(0.20, 0.0)) }),
                ['P'] = (0.62, new[] { S(P(0.06, 0.0), P(0.06, 1.0), P(0.44, 1.0), P(0.58, 0.86), P(0.58, 0.60), P(0.44, 0.46), P(0.06, 0.46)) }),
                ['Q'] = (0.66, new[] { S(P(0.20, 0.0), P(0.44, 0.0), P(0.58, 0.18), P(0.58, 0.82), P(0.44, 1.0), P(0.20, 1.0), P(0.06, 0.82), P(0.06, 0.18), P(0.20, 0.0)), S(P(0.38, 0.24), P(0.62, -0.06)) }),
                ['R'] = (0.64, new[] { S(P(0.06, 0.0), P(0.06, 1.0), P(0.44, 1.0), P(0.58, 0.86), P(0.58, 0.62), P(0.44, 0.48), P(0.06, 0.48)), S(P(0.36, 0.48), P(0.60, 0.0)) }),
                ['S'] = (0.62, new[] { S(P(0.56, 0.86), P(0.44, 1.0), P(0.18, 1.0), P(0.06, 0.86), P(0.06, 0.66), P(0.18, 0.54), P(0.46, 0.46), P(0.58, 0.34), P(0.58, 0.14), P(0.46, 0.0), P(0.18, 0.0), P(0.04, 0.14)) }),
                ['T'] = (0.60, new[] { S(P(0.04, 1.0), P(0.56, 1.0)), S(P(0.30, 1.0), P(0.30, 0.0)) }),
                ['U'] = (0.64, new[] { S(P(0.06, 1.0), P(0.06, 0.18), P(0.20, 0.0), P(0.44, 0.0), P(0.58, 0.18), P(0.58, 1.0)) }),
                ['V'] = (0.64, new[] { S(P(0.04, 1.0), P(0.32, 0.0), P(0.60, 1.0)) }),
                ['W'] = (0.80, new[] { S(P(0.04, 1.0), P(0.20, 0.0), P(0.40, 0.62), P(0.60, 0.0), P(0.76, 1.0)) }),
                ['X'] = (0.62, new[] { S(P(0.06, 1.0), P(0.56, 0.0)), S(P(0.56, 1.0), P(0.06, 0.0)) }),
                ['Y'] = (0.62, new[] { S(P(0.04, 1.0), P(0.31, 0.52), P(0.58, 1.0)), S(P(0.31, 0.52), P(0.31, 0.0)) }),
                ['Z'] = (0.60, new[] { S(P(0.06, 1.0), P(0.56, 1.0), P(0.06, 0.0), P(0.56, 0.0)) }),

                // 常用小写（ws[...] / d400 等）
                ['w'] = (0.72, new[] { S(P(0.04, 0.68), P(0.18, 0.0), P(0.36, 0.48), P(0.54, 0.0), P(0.68, 0.68)) }),
                ['s'] = (0.52, new[] { S(P(0.48, 0.58), P(0.38, 0.68), P(0.14, 0.68), P(0.06, 0.58), P(0.06, 0.44), P(0.16, 0.36), P(0.38, 0.30), P(0.48, 0.22), P(0.48, 0.10), P(0.38, 0.0), P(0.14, 0.0), P(0.04, 0.10)) }),
                ['d'] = (0.56, new[] { S(P(0.50, 1.0), P(0.50, 0.0)), S(P(0.50, 0.56), P(0.38, 0.68), P(0.18, 0.68), P(0.06, 0.54), P(0.06, 0.14), P(0.18, 0.0), P(0.38, 0.0), P(0.50, 0.14)) }),

                // 标点符号
                ['['] = (0.40, new[] { S(P(0.34, 1.0), P(0.10, 1.0), P(0.10, 0.0), P(0.34, 0.0)) }),
                [']'] = (0.40, new[] { S(P(0.06, 1.0), P(0.30, 1.0), P(0.30, 0.0), P(0.06, 0.0)) }),
                [','] = (0.30, new[] { S(P(0.18, 0.14), P(0.08, -0.14)) }),
                ['.'] = (0.28, new[] { S(P(0.14, 0.06), P(0.14, 0.06)) }),
                ['-'] = (0.50, new[] { S(P(0.06, 0.50), P(0.44, 0.50)) }),
                ['+'] = (0.58, new[] { S(P(0.06, 0.50), P(0.52, 0.50)), S(P(0.29, 0.22), P(0.29, 0.78)) }),
                ['_'] = (0.54, new[] { S(P(0.04, 0.0), P(0.50, 0.0)) }),
                [':'] = (0.28, new[] { S(P(0.14, 0.64), P(0.14, 0.64)), S(P(0.14, 0.16), P(0.14, 0.16)) }),
                ['/'] = (0.50, new[] { S(P(0.06, 0.0), P(0.44, 1.0)) }),
                ['('] = (0.40, new[] { S(P(0.32, 1.0), P(0.14, 0.74), P(0.14, 0.26), P(0.32, 0.0)) }),
                [')'] = (0.40, new[] { S(P(0.08, 1.0), P(0.26, 0.74), P(0.26, 0.26), P(0.08, 0.0)) })
            };
        }
    }
}
