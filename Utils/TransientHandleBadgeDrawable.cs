using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;
using Autodesk.AutoCAD.Runtime;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using AcadPolyline = Autodesk.AutoCAD.DatabaseServices.Polyline;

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
    /// 用于管线本体（A/B/C/对照管）与配对辅助连线，在任意缩放级别下保持恒定像素粗细，且底载体使用内存 Polyline 确保局部放大永不被视口裁剪。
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
        private static TransientScreenGeometryOverrule _polyOverrule;
        private static bool _overrulesRegistered;

        public static DBPoint CreateRegisteredBadgePoint(TransientHandleBadgeSpec spec)
        {
            if (spec == null || string.IsNullOrWhiteSpace(spec.LabelText))
                return null;

            EnsureOverrulesRegistered();

            var point = new DBPoint(spec.AnchorPoint);
            if (point.UnmanagedObject != IntPtr.Zero)
            {
                ActiveBadgeSpecs[point.UnmanagedObject] = spec;
            }
            return point;
        }

        public static AcadPolyline CreateRegisteredRectPolyline(TransientScreenRectSpec spec)
        {
            if (spec == null)
                return null;

            EnsureOverrulesRegistered();

            var pl = new AcadPolyline(4);
            pl.AddVertexAt(0, new Point2d(spec.MinPoint.X, spec.MinPoint.Y), 0, 0, 0);
            pl.AddVertexAt(1, new Point2d(spec.MaxPoint.X, spec.MinPoint.Y), 0, 0, 0);
            pl.AddVertexAt(2, new Point2d(spec.MaxPoint.X, spec.MaxPoint.Y), 0, 0, 0);
            pl.AddVertexAt(3, new Point2d(spec.MinPoint.X, spec.MaxPoint.Y), 0, 0, 0);
            pl.Closed = true;
            pl.Elevation = spec.MinPoint.Z;

            if (pl.UnmanagedObject != IntPtr.Zero)
            {
                ActiveRectSpecs[pl.UnmanagedObject] = spec;
            }
            return pl;
        }

        public static AcadPolyline CreateRegisteredScreenPolyline(TransientScreenPolylineSpec spec)
        {
            if (spec == null || spec.Points == null || spec.Points.Count < 2)
                return null;

            EnsureOverrulesRegistered();

            var pl = new AcadPolyline(spec.Points.Count);
            for (int i = 0; i < spec.Points.Count; i++)
            {
                pl.AddVertexAt(i, new Point2d(spec.Points[i].X, spec.Points[i].Y), 0, 0, 0);
            }
            pl.Closed = spec.IsClosed;
            pl.Elevation = spec.Points[0].Z;

            if (pl.UnmanagedObject != IntPtr.Zero)
            {
                ActivePolylineSpecs[pl.UnmanagedObject] = spec;
            }
            return pl;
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

        public static bool HasPolySpec(IntPtr unmanagedPtr)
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

                    _polyOverrule = new TransientScreenGeometryOverrule();
                    Overrule.AddOverrule(RXObject.GetClass(typeof(AcadPolyline)), _polyOverrule, false);

                    Overrule.Overruling = true;
                    _overrulesRegistered = true;
                }
                catch
                {
                    // 在极少数受限无头宿主中若注册失败，不阻断主流程
                }
            }
        }

        internal static EntityColor ResolveRoleBorderColor(short aciColorIndex)
        {
            switch (aciColorIndex)
            {
                case 4: // ArcGIS 亮青 (#00FFFF)：当前选中主目标管线（A / 本图主管线）
                    return new EntityColor(0, 255, 255);
                case 3: // 亮绿 (#00FF66)：关联文字标注/属性块/箭头外框，及 CHKRULE 占锁对照规划管 A1
                    return new EntityColor(0, 255, 102);
                case 30: // 亮橙 (#FF9E2C)：外部上版管线 B 及其 ws 块，及非维护规则对照/占用相邻管线
                    return new EntityColor(255, 158, 44);
                case 2: // 亮黄 (#FFE600)：外部勘测管线 C
                    return new EntityColor(255, 230, 0);
                case 1: // 亮红 (#FF5555)：告警/配对连线锚定
                    return new EntityColor(255, 85, 85);
                case 6: // 洋红（保留兼容）
                    return new EntityColor(255, 95, 255);
                default:
                    return new EntityColor(230, 235, 242);
            }
        }

        internal static EntityColor ResolveRoleTextColor(short aciColorIndex)
        {
            switch (aciColorIndex)
            {
                case 4:
                    return new EntityColor(165, 255, 255);
                case 3:
                    return new EntityColor(155, 255, 190);
                case 30:
                    return new EntityColor(255, 214, 150);
                case 2:
                    return new EntityColor(255, 246, 145);
                case 1:
                    return new EntityColor(255, 175, 175);
                case 6:
                    return new EntityColor(255, 175, 255);
                default:
                    return new EntityColor(245, 248, 252);
            }
        }

        /// <summary>
        /// 用 4 条无缝拼接的填充边框条在指定局部坐标系（origin, right, up）下绘制屏幕恒定像素宽度的矩形边框。
        /// </summary>
        internal static void DrawFilledFrameStrips(
            ViewportDraw vd,
            Point3d origin,
            Vector3d right,
            Vector3d up,
            double boxW,
            double boxH,
            double halfT,
            EntityColor color)
        {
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
                using (var solidPts = new Point3dCollection
                {
                    origin + right * outL + up * outB,
                    origin + right * outR + up * outB,
                    origin + right * outR + up * outT,
                    origin + right * outL + up * outT
                })
                {
                    vd.Geometry.Polygon(solidPts);
                }
                return;
            }

            // 底边条
            using (var bottomStrip = new Point3dCollection
            {
                origin + right * outL + up * outB,
                origin + right * outR + up * outB,
                origin + right * outR + up * inB,
                origin + right * outL + up * inB
            })
            {
                vd.Geometry.Polygon(bottomStrip);
            }

            // 顶边条
            using (var topStrip = new Point3dCollection
            {
                origin + right * outL + up * inT,
                origin + right * outR + up * inT,
                origin + right * outR + up * outT,
                origin + right * outL + up * outT
            })
            {
                vd.Geometry.Polygon(topStrip);
            }

            // 左边条
            using (var leftStrip = new Point3dCollection
            {
                origin + right * outL + up * inB,
                origin + right * inL + up * inB,
                origin + right * inL + up * inT,
                origin + right * outL + up * inT
            })
            {
                vd.Geometry.Polygon(leftStrip);
            }

            // 右边条
            using (var rightStrip = new Point3dCollection
            {
                origin + right * inR + up * inB,
                origin + right * outR + up * inB,
                origin + right * outR + up * inT,
                origin + right * inR + up * inT
            })
            {
                vd.Geometry.Polygon(rightStrip);
            }
        }
    }

    /// <summary>
    /// 针对内存瞬态 Polyline 的屏幕恒定像素宽矩形外框与高亮管线绘制器：
    /// - 仅拦截纯内存瞬态 Polyline（ObjectId.IsNull），图纸数据库实体直接零开销跳过；
    /// - 底层 Polyline 持有完整几何包围盒，放大查看管线端点或外框一角时永不被视口裁剪；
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
            if (overruledSubject == null)
                return false;

            try
            {
                // 图纸数据库里的任何持久化 Polyline 直接纳秒级放行
                if (overruledSubject is DBObject dbo && !dbo.ObjectId.IsNull)
                    return false;

                return TransientHandleBadgeHost.HasPolySpec(overruledSubject.UnmanagedObject);
            }
            catch
            {
                return false;
            }
        }

        public override bool WorldDraw(Drawable drawable, WorldDraw wd)
        {
            if (drawable != null && TransientHandleBadgeHost.HasPolySpec(drawable.UnmanagedObject))
            {
                return false;
            }
            return base.WorldDraw(drawable, wd);
        }

        public override void ViewportDraw(Drawable drawable, ViewportDraw vd)
        {
            if (drawable == null || vd == null)
                return;

            IntPtr ptr = drawable.UnmanagedObject;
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

        private static void DrawScreenConstantRect(ViewportDraw vd, TransientScreenRectSpec spec)
        {
            try
            {
                double x1 = spec.MinPoint.X;
                double y1 = spec.MinPoint.Y;
                double x2 = spec.MaxPoint.X;
                double y2 = spec.MaxPoint.Y;
                double z = spec.MinPoint.Z;

                Point3d center = new Point3d((x1 + x2) * 0.5, (y1 + y2) * 0.5, z);
                Point2d pixelsPerUnit = vd.Viewport.GetNumPixelsInUnitSquare(center);
                double pxPerUnit = Math.Max(pixelsPerUnit.Y, pixelsPerUnit.X);
                if (double.IsNaN(pxPerUnit) || double.IsInfinity(pxPerUnit) || pxPerUnit <= 1e-9)
                {
                    pxPerUnit = 1.0;
                }

                double halfT = (spec.PixelThickness * 0.5) / pxPerUnit;
                Point3d origin = new Point3d(x1, y1, z);
                TransientHandleBadgeHost.DrawFilledFrameStrips(
                    vd,
                    origin,
                    Vector3d.XAxis,
                    Vector3d.YAxis,
                    x2 - x1,
                    y2 - y1,
                    halfT,
                    TransientHandleBadgeHost.ResolveRoleBorderColor(spec.ColorIndex));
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
                Point2d pixelsPerUnit = vd.Viewport.GetNumPixelsInUnitSquare(repPt);
                double pxPerUnit = Math.Max(pixelsPerUnit.Y, pixelsPerUnit.X);
                if (double.IsNaN(pxPerUnit) || double.IsInfinity(pxPerUnit) || pxPerUnit <= 1e-9)
                {
                    pxPerUnit = 1.0;
                }

                double halfT = (spec.PixelThickness * 0.5) / pxPerUnit;

                Matrix3d eyeToWorld = vd.Viewport.EyeToWorldTransform;
                Vector3d normal = Vector3d.ZAxis.TransformBy(eyeToWorld);
                normal = normal.Length < 1e-9 ? Vector3d.ZAxis : normal.GetNormal();

                vd.SubEntityTraits.FillType = FillType.FillAlways;
                vd.SubEntityTraits.Transparency = new Transparency(255);
                vd.SubEntityTraits.TrueColor = TransientHandleBadgeHost.ResolveRoleBorderColor(spec.ColorIndex);

                int segCount = spec.IsClosed ? pts.Count : pts.Count - 1;
                for (int i = 0; i < segCount; i++)
                {
                    Point3d a = pts[i];
                    Point3d b = pts[(i + 1) % pts.Count];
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
                    using (var quad = new Point3dCollection
                    {
                        a - perp,
                        b - perp,
                        b + perp,
                        a + perp
                    })
                    {
                        vd.Geometry.Polygon(quad);
                    }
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
                        using (var capPts = new Point3dCollection())
                        {
                            for (int k = 0; k < CapSides; k++)
                            {
                                double ang = (2.0 * Math.PI * k) / CapSides;
                                capPts.Add(v + right * (Math.Cos(ang) * halfT) + up * (Math.Sin(ang) * halfT));
                            }
                            vd.Geometry.Polygon(capPts);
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
            if (overruledSubject == null)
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
            return base.SetAttributes(drawable, traits);
        }

        public override bool WorldDraw(Drawable drawable, WorldDraw wd)
        {
            if (drawable != null && TransientHandleBadgeHost.HasBadgeSpec(drawable.UnmanagedObject))
            {
                // 返回 false 强制进入 ViewportDraw，按当前视口缩放比例动态渲染屏幕恒定字号
                return false;
            }

            return base.WorldDraw(drawable, wd);
        }

        public override void ViewportDraw(Drawable drawable, ViewportDraw vd)
        {
            if (drawable == null || vd == null)
                return;

            if (!TransientHandleBadgeHost.TryGetBadgeSpec(drawable.UnmanagedObject, out TransientHandleBadgeSpec spec) ||
                spec == null ||
                string.IsNullOrWhiteSpace(spec.LabelText))
            {
                base.ViewportDraw(drawable, vd);
                return;
            }

            try
            {
                Point2d pixelsPerUnit = vd.Viewport.GetNumPixelsInUnitSquare(spec.AnchorPoint);
                double pxPerUnit = Math.Max(pixelsPerUnit.Y, pixelsPerUnit.X);
                if (double.IsNaN(pxPerUnit) || double.IsInfinity(pxPerUnit) || pxPerUnit <= 1e-9)
                {
                    pxPerUnit = 1.0;
                }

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
                EntityColor textColor = TransientHandleBadgeHost.ResolveRoleTextColor(spec.BorderColorIndex);

                // 1. 仅当标签因防重叠抬升错行（slot > 0）时绘制细引导短线，零缝隙贴边角标无需引导线
                if (spec.VerticalSlotOffset > 0)
                {
                    vd.SubEntityTraits.FillType = FillType.FillNever;
                    vd.SubEntityTraits.Transparency = new Transparency(215);
                    vd.SubEntityTraits.TrueColor = borderColor;
                    vd.SubEntityTraits.LineWeight = LineWeight.LineWeight018;

                    using (var leaderPts = new Point3dCollection { spec.AnchorPoint, bottomCenter })
                    {
                        vd.Geometry.Polyline(leaderPts, normal, IntPtr.Zero);
                    }
                }

                // 2. 深炭灰半透明底框（深/浅 CAD 背景下均保持高对比度）
                vd.SubEntityTraits.FillType = FillType.FillAlways;
                vd.SubEntityTraits.TrueColor = new EntityColor(24, 28, 36);
                vd.SubEntityTraits.Transparency = new Transparency(225);
                using (var bgPts = new Point3dCollection { p0, p1, p2, p3 })
                {
                    vd.Geometry.Polygon(bgPts);
                }

                // 3. 角色高亮色 3px 屏幕恒定宽加粗边框（与外包框视觉粗细完全一致，不随缩放变化）
                TransientHandleBadgeHost.DrawFilledFrameStrips(
                    vd,
                    origin,
                    right,
                    up,
                    boxW,
                    boxH,
                    borderHalfT,
                    borderColor);

                // 4. 清晰高对比度句柄文本
                vd.SubEntityTraits.FillType = FillType.FillNever;
                vd.SubEntityTraits.TrueColor = textColor;
                Point3d textPos = origin + right * padX + up * (padY + textHeight * 0.08);
                DrawBadgeText(vd, textPos, normal, right, textHeight, spec.LabelText);
            }
            catch
            {
                // 忽略单帧渲染异常，保证视口绘制稳定
            }
        }

        private static void DrawBadgeText(
            ViewportDraw vd,
            Point3d textPos,
            Vector3d normal,
            Vector3d direction,
            double textHeight,
            string labelText)
        {
            try
            {
                using (var textStyle = new TextStyle())
                {
                    textStyle.Font = new FontDescriptor("Microsoft YaHei", true, false, 134, 0);
                    textStyle.TextSize = textHeight;
                    textStyle.XScale = 1.0;
                    byte _ = textStyle.LoadStyleRec;
                    vd.Geometry.Text(textPos, normal, direction, labelText, false, textStyle);
                    return;
                }
            }
            catch
            {
                // 若系统字体样式初始化失败，自动回退至原生矢量文字渲染
            }

            vd.Geometry.Text(textPos, normal, direction, textHeight, 1.0, 0.0, labelText);
        }

        internal static double EstimateTextWidth(string text, double textHeight)
        {
            if (string.IsNullOrEmpty(text))
                return textHeight;

            double units = 0.0;
            foreach (char ch in text)
            {
                if (ch == ' ' || ch == ',' || ch == '.' || ch == ':' || ch == '[' || ch == ']')
                    units += 0.44;
                else if (ch <= 0x7F)
                    units += 0.66;
                else
                    units += 1.05;
            }

            return Math.Max(textHeight * 1.4, units * textHeight);
        }
    }
}
