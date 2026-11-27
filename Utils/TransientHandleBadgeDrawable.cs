using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;
using Autodesk.AutoCAD.Runtime;
using System;
using System.Collections.Concurrent;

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

        public TransientHandleBadgeSpec(
            Point3d anchorPoint,
            string labelText,
            short borderColorIndex,
            int verticalSlotOffset = 0,
            double pixelTextHeight = 13.0,
            bool aboveAnchor = true)
        {
            AnchorPoint = anchorPoint;
            LabelText = labelText ?? string.Empty;
            BorderColorIndex = borderColorIndex;
            VerticalSlotOffset = Math.Max(0, verticalSlotOffset);
            PixelTextHeight = pixelTextHeight > 4.0 ? pixelTextHeight : 13.0;
            AboveAnchor = aboveAnchor;
        }
    }

    /// <summary>
    /// 管理屏幕自适应瞬态标签的 DrawableOverrule 宿主与内存 DBPoint 注册表。
    /// 仅对主动注册的瞬态 DBPoint 实例生效，对图纸数据库中任何常规点图元零干扰、零开销。
    /// </summary>
    internal static class TransientHandleBadgeHost
    {
        private static readonly object SyncRoot = new object();
        private static readonly ConcurrentDictionary<IntPtr, TransientHandleBadgeSpec> ActiveSpecs =
            new ConcurrentDictionary<IntPtr, TransientHandleBadgeSpec>();

        private static TransientHandleBadgeOverrule _overrule;
        private static bool _overruleRegistered;

        public static DBPoint CreateRegisteredBadgePoint(TransientHandleBadgeSpec spec)
        {
            if (spec == null || string.IsNullOrWhiteSpace(spec.LabelText))
                return null;

            EnsureOverruleRegistered();

            var point = new DBPoint(spec.AnchorPoint);
            if (point.UnmanagedObject != IntPtr.Zero)
            {
                ActiveSpecs[point.UnmanagedObject] = spec;
            }
            return point;
        }

        public static void UnregisterBadgePoint(Drawable drawable)
        {
            if (drawable == null)
                return;

            try
            {
                IntPtr ptr = drawable.UnmanagedObject;
                if (ptr != IntPtr.Zero)
                {
                    ActiveSpecs.TryRemove(ptr, out _);
                }
            }
            catch
            {
                // 忽略已释放对象的指针访问异常
            }
        }

        public static void ClearAllSpecs()
        {
            ActiveSpecs.Clear();
        }

        public static bool TryGetSpec(IntPtr unmanagedPtr, out TransientHandleBadgeSpec spec)
        {
            if (unmanagedPtr == IntPtr.Zero)
            {
                spec = null;
                return false;
            }

            return ActiveSpecs.TryGetValue(unmanagedPtr, out spec);
        }

        public static bool HasSpec(IntPtr unmanagedPtr)
        {
            return unmanagedPtr != IntPtr.Zero && ActiveSpecs.ContainsKey(unmanagedPtr);
        }

        private static void EnsureOverruleRegistered()
        {
            if (_overruleRegistered)
                return;

            lock (SyncRoot)
            {
                if (_overruleRegistered)
                    return;

                try
                {
                    _overrule = new TransientHandleBadgeOverrule();
                    Overrule.AddOverrule(RXObject.GetClass(typeof(DBPoint)), _overrule, false);
                    Overrule.Overruling = true;
                    _overruleRegistered = true;
                }
                catch
                {
                    // 在极少数受限无头宿主中若注册失败，不阻断主流程
                }
            }
        }
    }

    /// <summary>
    /// 针对内存瞬态 DBPoint 的屏幕恒定像素句柄标签绘制器：
    /// - WorldDraw 返回 false，确保每次缩放/平移均触发 ViewportDraw；
    /// - ViewportDraw 通过 Viewport.GetNumPixelsInUnitSquare 实时将屏幕像素折算为世界坐标尺寸；
    /// - 绘制深炭灰半透明底框 + 角色高亮色 1px 细边框 + 清晰可读文本，支持自动竖向错行防重叠。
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
                return TransientHandleBadgeHost.HasSpec(overruledSubject.UnmanagedObject);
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
            if (drawable != null && TransientHandleBadgeHost.HasSpec(drawable.UnmanagedObject))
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

            if (!TransientHandleBadgeHost.TryGetSpec(drawable.UnmanagedObject, out TransientHandleBadgeSpec spec) ||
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
                double padX = 6.0 * worldPerPixel;
                double padY = 3.5 * worldPerPixel;
                double textWidth = EstimateTextWidth(spec.LabelText, textHeight);
                double boxW = textWidth + padX * 2.0;
                double boxH = textHeight + padY * 2.0;

                double baseLiftY = (spec.AboveAnchor ? 10.0 : 0.0) * worldPerPixel;
                double slotPitch = boxH + 4.0 * worldPerPixel;
                double offsetY = baseLiftY + spec.VerticalSlotOffset * slotPitch;

                Point3d bottomCenter = spec.AnchorPoint + up * offsetY;
                Point3d origin = bottomCenter - right * (boxW * 0.5);
                Point3d p0 = origin;
                Point3d p1 = origin + right * boxW;
                Point3d p2 = p1 + up * boxH;
                Point3d p3 = origin + up * boxH;

                EntityColor borderColor = ResolveRoleBorderColor(spec.BorderColorIndex);
                EntityColor textColor = ResolveRoleTextColor(spec.BorderColorIndex);

                // 1. 错行抬升或距锚点较远时绘制细引导短线，直观指示归属点位
                if (offsetY > 12.0 * worldPerPixel)
                {
                    vd.SubEntityTraits.FillType = FillType.FillNever;
                    vd.SubEntityTraits.Transparency = new Transparency(210);
                    vd.SubEntityTraits.TrueColor = borderColor;
                    vd.SubEntityTraits.LineWeight = LineWeight.LineWeight013;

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

                // 3. 角色高亮色 1px 细边框
                vd.SubEntityTraits.FillType = FillType.FillNever;
                vd.SubEntityTraits.Transparency = new Transparency(255);
                vd.SubEntityTraits.TrueColor = borderColor;
                vd.SubEntityTraits.LineWeight = LineWeight.LineWeight018;
                using (var borderPts = new Point3dCollection { p0, p1, p2, p3, p0 })
                {
                    vd.Geometry.Polyline(borderPts, normal, IntPtr.Zero);
                }

                // 4. 清晰高对比度句柄文本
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

        private static EntityColor ResolveRoleBorderColor(short aciColorIndex)
        {
            switch (aciColorIndex)
            {
                case 6: // 洋红：主目标管线 A 及本图直接关联图元
                    return new EntityColor(255, 70, 255);
                case 4: // 青色：上版候选管线 B，或非维护规则中的对照/占用相邻图元
                    return new EntityColor(40, 235, 255);
                case 3: // 绿色：业务规则核查中已修复占用锁/争用对照规划管线 A
                    return new EntityColor(70, 235, 110);
                case 2: // 黄色：勘测候选管线 C
                    return new EntityColor(255, 225, 45);
                case 1: // 红色：告警/锚定
                    return new EntityColor(255, 85, 85);
                default:
                    return new EntityColor(230, 235, 242);
            }
        }

        private static EntityColor ResolveRoleTextColor(short aciColorIndex)
        {
            switch (aciColorIndex)
            {
                case 6:
                    return new EntityColor(255, 175, 255);
                case 4:
                    return new EntityColor(150, 248, 255);
                case 3:
                    return new EntityColor(165, 255, 185);
                case 2:
                    return new EntityColor(255, 244, 145);
                case 1:
                    return new EntityColor(255, 175, 175);
                default:
                    return new EntityColor(245, 248, 252);
            }
        }
    }
}
