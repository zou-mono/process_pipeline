using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;
using Autodesk.AutoCAD.Windows;
using Autodesk.AutoCAD.ApplicationServices;
using process_pipeline.Commands;
using process_pipeline.Core;
using process_pipeline.Core.Maintenance;
using process_pipeline.Core.Maintenance.Domain;
using process_pipeline.Forms;
using process_pipeline.Models;

namespace process_pipeline.Utils
{    
    public static class GraphicManager
    {
        // 全局静态列表，保存所有当前显示的临时图形
        private static List<Drawable> _tempGraphics = new List<Drawable>();
        private static List<TransientHandleBadgeSpec> _activeBadges = new List<TransientHandleBadgeSpec>();

        /// <summary>
        /// 当前活动瞬态图形数量（供诊断与自动化测试断言）。
        /// </summary>
        public static int ActiveTransientCount => _tempGraphics.Count;

        /// <summary>
        /// 当前活动屏幕自适应句柄瞬态标签集合（供诊断与自动化测试断言）。
        /// </summary>
        public static IReadOnlyList<TransientHandleBadgeSpec> ActiveTransientBadges => _activeBadges;

        /// <summary>
        /// 当前活动句柄瞬态标签文本列表（供诊断与自动化测试断言）。
        /// </summary>
        public static IReadOnlyList<string> ActiveTransientLabelTexts => _activeBadges.Select(b => b.LabelText).ToList();

        /// <summary>
        /// 将一个内存中的图形（如 Line）作为临时图形显示在屏幕最顶层
        /// </summary>
        public static void AddGraphic(Drawable drawable)
        {
            if (drawable == null) return;

            try
            {
                // 调用 CAD 底层 API 渲染到屏幕
                TransientManager.CurrentTransientManager.AddTransient(
                    drawable, 
                    TransientDrawingMode.DirectTopmost, // 直接画在最顶层，不会被遮挡
                    128, 
                    new IntegerCollection()
                );

                // 加入全局列表以便后续清理
                _tempGraphics.Add(drawable);
            }
            catch
            {
                try { drawable.Dispose(); } catch { }
            }
        }

        public static void ClearAuxiliaryGraphics()
        {
            if (_tempGraphics.Count == 0 && _activeBadges.Count == 0)
                return;

            foreach (var drawable in _tempGraphics)
            {
                TransientHandleBadgeHost.UnregisterBadgePoint(drawable);

                try
                {
                    // 从屏幕上抹除这个瞬态图形
                    TransientManager.CurrentTransientManager.EraseTransient(
                        drawable, 
                        new IntegerCollection()
                    );
                }
                catch
                {
                }

                try
                {
                    // 释放非托管内存
                    drawable.Dispose();
                }
                catch
                {
                }
            }

            _tempGraphics.Clear();
            _activeBadges.Clear();
            TransientHandleBadgeHost.ClearAllSpecs();
        }

        public static void DrawAuxiliaryLines(List<MatchItem> possibleMatches)
        {
            // 1. 每次画新线之前，先把旧的临时线清掉
            ClearAuxiliaryGraphics();
            AppendAuxiliaryMatchLines(possibleMatches);
        }

        /// <summary>
        /// 追加绘制候选配对的红色瞬态辅助连线与锚定圆圈（当属性块插入点恰好落在直管段上导致距离 &lt; 0.05m 时，自动绘制半径 1.2m 的醒目红色定位圆圈）。
        /// </summary>
        public static void AppendAuxiliaryMatchLines(IEnumerable<MatchItem> possibleMatches)
        {
            if (possibleMatches == null) return;

            foreach (MatchItem match in possibleMatches)
            {
                Point3d arrowPt = match.Position;      // 附属要素（块/文字/箭头）位置
                Point3d closePoint = match.closePoint; // 管线最近投影点
                double dist = arrowPt.DistanceTo(closePoint);

                if (dist >= 0.05)
                {
                    // 在内存中创建红色瞬态连线与管线落点小圆圈（绝不加入数据库）
                    Line auxLine = new Line(arrowPt, closePoint)
                    {
                        ColorIndex = 1, // 1 = 红色
                        LineWeight = LineWeight.LineWeight030
                    };
                    AddGraphic(auxLine);

                    Circle anchorCircle = new Circle(closePoint, Vector3d.ZAxis, 0.8)
                    {
                        ColorIndex = 1,
                        LineWeight = LineWeight.LineWeight030
                    };
                    AddGraphic(anchorCircle);
                }
                else
                {
                    // 当属性块恰好位于直管段中点（距离 < 0.05m，如 B8、CE 等）时，零长度 Line 不可见，绘制半径 1.2m 的醒目红色锚定圆圈
                    Circle onPipeCircle = new Circle(closePoint, Vector3d.ZAxis, 1.2)
                    {
                        ColorIndex = 1,
                        LineWeight = LineWeight.LineWeight030
                    };
                    AddGraphic(onPipeCircle);
                }
            }
        }

        /// <summary>
        /// 针对核查面板选中的一行或多行问题记录，在图面最顶层（DirectTopmost）绘制轻量级瞬态视觉高亮辅助图形：
        /// 1. 目标管线（TargetObjectId）使用纯内存 Line 原语绘制为加粗洋红色（ACI=6，Magenta）；
        /// 2. 配对属性块/文字标注/流向箭头（RelatedObjectIds 及 PossibleMatches）提取其几何包围盒（GeometricExtents），
        ///    在属性块外围绘制同色（洋红色 ACI=6）矩形外框，不克隆块内子文字，兼顾视觉辨识度与多选流畅度；
        /// 3. 配对连线与落点锚定圈（PossibleMatches）绘制为红色（ACI=1，Red）辅助图形，切换行时自动擦除恢复原状；
        /// 4. 仅当选中单行（targetIssues.Count == 1）时，全量叠加屏幕恒定像素句柄瞬态标签（无条数上限，重合锚点自动竖向错行）；
        ///    多选（>= 2 行）时不绘制句柄文字标签，保持图面清爽流畅。
        /// </summary>
        public static void DrawIssueHighlights(Autodesk.AutoCAD.DatabaseServices.Database db, IEnumerable<CheckIssueItem> issues)
        {
            ClearAuxiliaryGraphics();
            if (db == null || issues == null) return;

            var targetIssues = issues.Where(i => i != null).ToList();
            if (targetIssues.Count == 0) return;

            const short HighlightMagentaColor = 6; // 6 = 洋红色 (Magenta)，使目标管线与配对属性块外框保持同色高亮
            var highlightedEntities = new HashSet<ObjectId>();
            bool emitHandleBadges = targetIssues.Count == 1;
            HandleBadgePlacementContext badgePlacer = emitHandleBadges ? new HandleBadgePlacementContext() : null;

            try
            {
                using (OpenCloseTransaction tr = db.TransactionManager.StartOpenCloseTransaction())
                {
                    foreach (CheckIssueItem issue in targetIssues)
                    {
                        bool isMaintenanceIssue =
                            issue.RulePayload is MaintenanceIssuePayload ||
                            string.Equals(issue.RuleId, "MaintainPipe", StringComparison.OrdinalIgnoreCase);

                        // 1. 高亮主目标图元（洋红色 ACI=6）
                        bool drewMainTargetBadge = false;
                        if (!issue.TargetObjectId.IsNull && issue.TargetObjectId.IsValid && !issue.TargetObjectId.IsErased &&
                            highlightedEntities.Add(issue.TargetObjectId))
                        {
                            if (tr.GetObject(issue.TargetObjectId, OpenMode.ForRead, false) is Entity targetEnt)
                            {
                                AddTransientEntityDrawables(targetEnt, HighlightMagentaColor, LineWeight.LineWeight050);
                                if (badgePlacer != null)
                                {
                                    string handleStr = !string.IsNullOrWhiteSpace(issue.TargetHandle)
                                        ? issue.TargetHandle.Trim()
                                        : targetEnt.Handle.ToString();
                                    string mainLabel = isMaintenanceIssue ? $"A[{handleStr}]" : $"[{handleStr}]";
                                    if (TryGetEntityBadgeAnchor(targetEnt, out Point3d mainAnchor))
                                    {
                                        AddHandleBadge(badgePlacer, mainAnchor, mainLabel, HighlightMagentaColor);
                                        drewMainTargetBadge = true;
                                    }
                                }
                            }
                        }

                        if (badgePlacer != null &&
                            !drewMainTargetBadge &&
                            !string.IsNullOrWhiteSpace(issue.TargetHandle) &&
                            (Math.Abs(issue.Location.X) > 1e-3 || Math.Abs(issue.Location.Y) > 1e-3))
                        {
                            string handleStr = issue.TargetHandle.Trim();
                            string mainLabel = isMaintenanceIssue ? $"A[{handleStr}]" : $"[{handleStr}]";
                            AddHandleBadge(badgePlacer, issue.Location, mainLabel, HighlightMagentaColor);
                        }

                        // 2. 收集并高亮关联图元（配对的 ws 属性块、文字标注、流向箭头绘制同色洋红色 ACI=6 矩形包围盒外框）
                        var relIds = new List<ObjectId>();
                        if (issue.RelatedObjectIds != null)
                        {
                            relIds.AddRange(issue.RelatedObjectIds);
                        }
                        if (issue.PossibleMatches != null)
                        {
                            foreach (MatchItem m in issue.PossibleMatches)
                            {
                                if (!m.Id.IsNull)
                                    relIds.Add(m.Id);
                            }
                        }

                        foreach (ObjectId relId in relIds)
                        {
                            if (relId.IsNull || !relId.IsValid || relId.IsErased || !highlightedEntities.Add(relId))
                                continue;

                            if (tr.GetObject(relId, OpenMode.ForRead, false) is Entity relEnt)
                            {
                                AddTransientEntityDrawables(relEnt, HighlightMagentaColor, LineWeight.LineWeight050);
                                if (badgePlacer != null && TryGetEntityBadgeAnchor(relEnt, out Point3d relAnchor))
                                {
                                    AddHandleBadge(badgePlacer, relAnchor, $"[{relEnt.Handle}]", HighlightMagentaColor);
                                }
                            }
                        }

                        // 3. 高亮与标注参考/对照关联图元（如多段共标占用管线 [102]、一管多标已配对标注、CHKRULE 占锁/争用管线 A[A1]）
                        short peerRefColor = isMaintenanceIssue ? (short)3 : (short)4; // 维护规则用绿色(3)区分 A/B/C，其余规则用青色(4)区分洋红主目标
                        var peerRefIds = new List<ObjectId>();
                        if (issue.PeerReferenceObjectIds != null)
                        {
                            peerRefIds.AddRange(issue.PeerReferenceObjectIds);
                        }

                        // 通用兜底解析：提取问题描述中明确提及的本图实体句柄（如“管线 [102]”、“标注 [162]”、“A[12F]”），确保描述提及句柄 100% 均有图面高亮与标签
                        foreach (ObjectId descRefId in ExtractReferencedModelSpaceEntityIdsFromDescription(db, tr, issue))
                        {
                            peerRefIds.Add(descRefId);
                        }

                        foreach (ObjectId peerId in peerRefIds)
                        {
                            if (peerId.IsNull || !peerId.IsValid || peerId.IsErased || !highlightedEntities.Add(peerId))
                                continue;

                            if (tr.GetObject(peerId, OpenMode.ForRead, false) is Entity peerEnt)
                            {
                                AddTransientEntityDrawables(peerEnt, peerRefColor, LineWeight.LineWeight050);
                                if (badgePlacer != null && TryGetEntityBadgeAnchor(peerEnt, out Point3d peerAnchor))
                                {
                                    string peerLabel = isMaintenanceIssue && peerEnt is Curve
                                        ? $"A[{peerEnt.Handle}]"
                                        : $"[{peerEnt.Handle}]";
                                    AddHandleBadge(badgePlacer, peerAnchor, peerLabel, peerRefColor);
                                }
                            }
                        }

                        // 4. 针对业务规则核查（MaintainPipe），在褪色 Xref 底图之上叠加绘制 B(青色 ACI=4) 与 C(黄色 ACI=2) 三方区分色瞬态高亮与句柄标签
                        if (issue.RulePayload is MaintenanceIssuePayload maintPayload)
                        {
                            DrawMaintenanceReferenceHighlights(maintPayload, badgePlacer);
                        }

                        // 5. 绘制红色配对辅助连线与管线落点锚定圆圈
                        if (issue.PossibleMatches != null && issue.PossibleMatches.Count > 0)
                        {
                            AppendAuxiliaryMatchLines(issue.PossibleMatches);
                        }
                    }
                }
            }
            catch
            {
                // 忽略瞬态图形构建异常
            }
        }

        private static void DrawMaintenanceReferenceHighlights(
            MaintenanceIssuePayload payload,
            HandleBadgePlacementContext badgePlacer)
        {
            if (payload == null) return;

            const short PreviousBCyanColor = 4; // 4 = 青色 (Cyan)，高亮上版管线 B 及其 ws 属性块外框
            const short SurveyCYellowColor = 2; // 2 = 黄色 (Yellow)，高亮勘测合并管段 C

            // 构建 B / C 句柄到领域特征的索引表（用于组装 B[handle] DNxxx / C[handle] DNxxx 标签）
            var featureBByHandle = new Dictionary<string, PipeFeature>(StringComparer.OrdinalIgnoreCase);
            if (payload.MatchContext?.MatchedB != null && !string.IsNullOrWhiteSpace(payload.MatchContext.MatchedB.Handle))
            {
                featureBByHandle[payload.MatchContext.MatchedB.Handle] = payload.MatchContext.MatchedB;
            }
            if (payload.MatchContext?.CandidatesB != null)
            {
                foreach (PipeFeature cb in payload.MatchContext.CandidatesB)
                {
                    if (!string.IsNullOrWhiteSpace(cb?.Handle) && !featureBByHandle.ContainsKey(cb.Handle))
                    {
                        featureBByHandle[cb.Handle] = cb;
                    }
                }
            }

            var featureCByHandle = new Dictionary<string, PipeFeature>(StringComparer.OrdinalIgnoreCase);
            if (payload.MatchContext?.MatchedC != null && !string.IsNullOrWhiteSpace(payload.MatchContext.MatchedC.Handle))
            {
                featureCByHandle[payload.MatchContext.MatchedC.Handle] = payload.MatchContext.MatchedC;
            }
            if (payload.MatchContext?.CandidatesC != null)
            {
                foreach (PipeFeature cc in payload.MatchContext.CandidatesC)
                {
                    if (!string.IsNullOrWhiteSpace(cc?.Handle) && !featureCByHandle.ContainsKey(cc.Handle))
                    {
                        featureCByHandle[cc.Handle] = cc;
                    }
                }
            }

            // 1. 高亮已匹配或全部候选上版 B
            var targetBHandles = new List<string>();
            var seenBHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (payload.MatchContext?.HasResolvedSingleB == true && payload.MatchContext.MatchedB != null)
            {
                if (!string.IsNullOrWhiteSpace(payload.MatchContext.MatchedB.Handle) &&
                    seenBHandles.Add(payload.MatchContext.MatchedB.Handle))
                {
                    targetBHandles.Add(payload.MatchContext.MatchedB.Handle);
                }
            }
            else if (payload.MatchContext?.CandidatesB != null)
            {
                foreach (var cb in payload.MatchContext.CandidatesB)
                {
                    if (!string.IsNullOrWhiteSpace(cb?.Handle) && seenBHandles.Add(cb.Handle))
                        targetBHandles.Add(cb.Handle);
                }
            }

            foreach (string bh in targetBHandles)
            {
                if (payload.VisualGeometriesB != null &&
                    payload.VisualGeometriesB.TryGetValue(bh, out CandidateVisualGeometry visB) &&
                    visB != null)
                {
                    AddTransientLineString(visB.CurveGeometry, PreviousBCyanColor, LineWeight.LineWeight050);
                    if (visB.AttachmentMinPoint.HasValue && visB.AttachmentMaxPoint.HasValue)
                    {
                        AddTransientBoundsRect(visB.AttachmentMinPoint.Value, visB.AttachmentMaxPoint.Value, PreviousBCyanColor, LineWeight.LineWeight040);
                    }

                    if (badgePlacer != null)
                    {
                        featureBByHandle.TryGetValue(bh, out PipeFeature featB);
                        if (TryGetLineStringMidpoint(visB.CurveGeometry, out Point3d bAnchor))
                        {
                            string diamSuffix = FormatBadgeDiameter(featB?.Diameter);
                            string bLabel = string.IsNullOrEmpty(diamSuffix)
                                ? $"B[{bh}]"
                                : $"B[{bh}] {diamSuffix}";
                            AddHandleBadge(badgePlacer, bAnchor, bLabel, PreviousBCyanColor);
                        }

                        if (visB.AttachmentMinPoint.HasValue &&
                            visB.AttachmentMaxPoint.HasValue &&
                            !string.IsNullOrWhiteSpace(featB?.AttributeBlockHandle) &&
                            !string.Equals(featB.AttributeBlockHandle.Trim(), bh, StringComparison.OrdinalIgnoreCase))
                        {
                            Point3d minPt = visB.AttachmentMinPoint.Value;
                            Point3d maxPt = visB.AttachmentMaxPoint.Value;
                            Point3d attAnchor = new Point3d((minPt.X + maxPt.X) * 0.5, maxPt.Y + 0.5, minPt.Z);
                            AddHandleBadge(badgePlacer, attAnchor, $"ws[{featB.AttributeBlockHandle.Trim()}]", PreviousBCyanColor);
                        }
                    }
                }
            }

            // 2. 高亮已匹配或全部候选勘测 C（当多段同径勘测管合并为 MatchedC 时，同步展示其全部组成管段句柄）
            var targetCHandles = new List<string>();
            var seenCHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (payload.MatchContext?.HasResolvedSingleC == true && payload.MatchContext.MatchedC != null)
            {
                if (!string.IsNullOrWhiteSpace(payload.MatchContext.MatchedC.Handle) &&
                    seenCHandles.Add(payload.MatchContext.MatchedC.Handle))
                {
                    targetCHandles.Add(payload.MatchContext.MatchedC.Handle);
                }

                if (payload.MatchContext.MatchedC.Attributes != null &&
                    payload.MatchContext.MatchedC.Attributes.TryGetValue("ALL_MATCHED_HANDLES", out string allMergedC) &&
                    !string.IsNullOrWhiteSpace(allMergedC) &&
                    payload.MatchContext.CandidatesC != null)
                {
                    foreach (var cc in payload.MatchContext.CandidatesC)
                    {
                        if (!string.IsNullOrWhiteSpace(cc?.Handle) && seenCHandles.Add(cc.Handle))
                            targetCHandles.Add(cc.Handle);
                    }
                }
            }
            else if (payload.MatchContext?.CandidatesC != null)
            {
                foreach (var cc in payload.MatchContext.CandidatesC)
                {
                    if (!string.IsNullOrWhiteSpace(cc?.Handle) && seenCHandles.Add(cc.Handle))
                        targetCHandles.Add(cc.Handle);
                }
            }

            foreach (string ch in targetCHandles)
            {
                if (payload.VisualGeometriesC != null &&
                    payload.VisualGeometriesC.TryGetValue(ch, out CandidateVisualGeometry visC) &&
                    visC != null)
                {
                    AddTransientLineString(visC.CurveGeometry, SurveyCYellowColor, LineWeight.LineWeight040);

                    if (badgePlacer != null && TryGetLineStringMidpoint(visC.CurveGeometry, out Point3d cAnchor))
                    {
                        featureCByHandle.TryGetValue(ch, out PipeFeature featC);
                        string diamSuffix = FormatBadgeDiameter(featC?.Diameter);
                        string cLabel = string.IsNullOrEmpty(diamSuffix)
                            ? $"C[{ch}]"
                            : $"C[{ch}] {diamSuffix}";
                        AddHandleBadge(badgePlacer, cAnchor, cLabel, SurveyCYellowColor);
                    }
                }
            }
        }

        private static readonly Regex DescriptionEntityHandleRegex = new Regex(
            @"(?<!上版|勘测|上版数据\s*)(?:相邻管线|已修复管线|规划管|管线|文字标注|标注|属性块|箭头|图元|配对|(?<![A-Za-z0-9])A)\s*\[([0-9A-Fa-f]{1,16})\]",
            RegexOptions.Compiled);

        private static IEnumerable<ObjectId> ExtractReferencedModelSpaceEntityIdsFromDescription(
            Autodesk.AutoCAD.DatabaseServices.Database db,
            OpenCloseTransaction tr,
            CheckIssueItem issue)
        {
            var results = new List<ObjectId>();
            if (db == null || tr == null || issue == null)
                return results;

            string text = !string.IsNullOrWhiteSpace(issue.Description)
                ? issue.Description
                : (issue.Remark ?? string.Empty);
            if (string.IsNullOrWhiteSpace(text))
                return results;

            // 排除外部 B/C 参考图纸句柄，避免不同 DWG 间十六进制句柄号偶然撞号导致误高亮
            var externalHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (issue.RulePayload is MaintenanceIssuePayload mp)
            {
                if (mp.VisualGeometriesB != null)
                {
                    foreach (string k in mp.VisualGeometriesB.Keys) externalHandles.Add(k);
                }
                if (mp.VisualGeometriesC != null)
                {
                    foreach (string k in mp.VisualGeometriesC.Keys) externalHandles.Add(k);
                }
            }

            ObjectId modelSpaceId = ObjectId.Null;
            try
            {
                BlockTable bt = tr.GetObject(db.BlockTableId, OpenMode.ForRead, false) as BlockTable;
                if (bt != null && bt.Has(BlockTableRecord.ModelSpace))
                {
                    modelSpaceId = bt[BlockTableRecord.ModelSpace];
                }
            }
            catch
            {
                return results;
            }

            if (modelSpaceId.IsNull)
                return results;

            var seen = new HashSet<ObjectId>();
            foreach (Match m in DescriptionEntityHandleRegex.Matches(text))
            {
                if (!m.Success || m.Groups.Count < 2)
                    continue;

                string token = m.Groups[1].Value?.Trim();
                if (string.IsNullOrWhiteSpace(token) || externalHandles.Contains(token))
                    continue;

                if (!long.TryParse(token, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long handleVal) || handleVal <= 0)
                    continue;

                try
                {
                    if (!db.TryGetObjectId(new Handle(handleVal), out ObjectId oid))
                        continue;

                    if (oid.IsNull || !oid.IsValid || oid.IsErased || !seen.Add(oid))
                        continue;

                    if (tr.GetObject(oid, OpenMode.ForRead, false) is Entity ent &&
                        ent.OwnerId == modelSpaceId &&
                        (ent is Curve || ent is BlockReference || ent is DBText || ent is MText))
                    {
                        results.Add(oid);
                    }
                }
                catch
                {
                    // 忽略非本图或无效句柄
                }
            }

            return results;
        }

        private sealed class HandleBadgePlacementContext
        {
            private const double OverlapProximityMeters = 12.0;
            private readonly List<(Point3d Anchor, int Slot, string LabelText)> _placed =
                new List<(Point3d Anchor, int Slot, string LabelText)>();

            public bool TryAllocateSlot(Point3d anchor, string labelText, out int slot)
            {
                slot = 0;
                if (string.IsNullOrWhiteSpace(labelText))
                    return false;

                var occupiedSlots = new HashSet<int>();
                foreach (var item in _placed)
                {
                    double dist = item.Anchor.DistanceTo(anchor);
                    if (dist < 1.0 && string.Equals(item.LabelText, labelText, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    if (dist <= OverlapProximityMeters)
                    {
                        occupiedSlots.Add(item.Slot);
                    }
                }

                while (occupiedSlots.Contains(slot))
                {
                    slot++;
                }

                _placed.Add((anchor, slot, labelText));
                return true;
            }
        }

        private static void AddHandleBadge(
            HandleBadgePlacementContext placer,
            Point3d anchorPoint,
            string labelText,
            short colorIndex)
        {
            if (placer == null || string.IsNullOrWhiteSpace(labelText))
                return;

            string trimmed = labelText.Trim();
            if (!placer.TryAllocateSlot(anchorPoint, trimmed, out int slot))
                return;

            var spec = new TransientHandleBadgeSpec(
                anchorPoint,
                trimmed,
                colorIndex,
                verticalSlotOffset: slot);

            DBPoint badgePoint = TransientHandleBadgeHost.CreateRegisteredBadgePoint(spec);
            if (badgePoint == null)
                return;

            int beforeCount = _tempGraphics.Count;
            AddGraphic(badgePoint);
            if (_tempGraphics.Count > beforeCount)
            {
                _activeBadges.Add(spec);
            }
            else
            {
                TransientHandleBadgeHost.UnregisterBadgePoint(badgePoint);
            }
        }

        private static string FormatBadgeDiameter(DiameterNormalizationResult diameter)
        {
            if (diameter == null)
                return string.Empty;

            if (diameter.IsComparableCircular && diameter.WidthMm.HasValue && diameter.WidthMm.Value > 0)
            {
                return $"DN{diameter.WidthMm.Value:0}";
            }

            if (!string.IsNullOrWhiteSpace(diameter.RawText))
            {
                string raw = diameter.RawText.Trim();
                return raw.Length <= 16 ? raw : raw.Substring(0, 16);
            }

            return string.Empty;
        }

        private static bool TryGetEntityBadgeAnchor(Entity ent, out Point3d anchor)
        {
            anchor = Point3d.Origin;
            if (ent == null)
                return false;

            try
            {
                if (ent is Curve curve)
                {
                    double totalLen = curve.GetDistanceAtParameter(curve.EndParam);
                    if (totalLen > 1e-6)
                    {
                        anchor = curve.GetPointAtDist(totalLen * 0.5);
                        return true;
                    }
                }
            }
            catch
            {
                // 回退至包围盒或插入点
            }

            try
            {
                Extents3d ext = ent.GeometricExtents;
                if (ent is BlockReference || ent is DBText || ent is MText)
                {
                    double span = Math.Max(ext.MaxPoint.X - ext.MinPoint.X, ext.MaxPoint.Y - ext.MinPoint.Y);
                    double pad = Math.Max(0.4, Math.Min(1.5, span * 0.03));
                    anchor = new Point3d(
                        (ext.MinPoint.X + ext.MaxPoint.X) * 0.5,
                        ext.MaxPoint.Y + pad,
                        ext.MinPoint.Z);
                }
                else
                {
                    anchor = new Point3d(
                        (ext.MinPoint.X + ext.MaxPoint.X) * 0.5,
                        (ext.MinPoint.Y + ext.MaxPoint.Y) * 0.5,
                        ext.MinPoint.Z);
                }
                return true;
            }
            catch
            {
                if (ent is BlockReference br)
                {
                    anchor = br.Position;
                    return true;
                }
                if (ent is DBText txt)
                {
                    anchor = txt.Position;
                    return true;
                }
                if (ent is MText mtxt)
                {
                    anchor = mtxt.Location;
                    return true;
                }
                if (ent is Line ln)
                {
                    anchor = new Point3d(
                        (ln.StartPoint.X + ln.EndPoint.X) * 0.5,
                        (ln.StartPoint.Y + ln.EndPoint.Y) * 0.5,
                        ln.StartPoint.Z);
                    return true;
                }
            }

            return false;
        }

        private static bool TryGetLineStringMidpoint(NetTopologySuite.Geometries.LineString lineString, out Point3d anchor)
        {
            anchor = Point3d.Origin;
            if (lineString == null || lineString.IsEmpty || lineString.Coordinates == null || lineString.Coordinates.Length < 2)
                return false;

            var coords = lineString.Coordinates;
            double totalLength = 0.0;
            for (int i = 0; i < coords.Length - 1; i++)
            {
                double dx = coords[i + 1].X - coords[i].X;
                double dy = coords[i + 1].Y - coords[i].Y;
                totalLength += Math.Sqrt(dx * dx + dy * dy);
            }

            if (totalLength <= 1e-6)
            {
                anchor = new Point3d(coords[0].X, coords[0].Y, 0.0);
                return true;
            }

            double halfLen = totalLength * 0.5;
            double accum = 0.0;
            for (int i = 0; i < coords.Length - 1; i++)
            {
                double dx = coords[i + 1].X - coords[i].X;
                double dy = coords[i + 1].Y - coords[i].Y;
                double segLen = Math.Sqrt(dx * dx + dy * dy);
                if (accum + segLen >= halfLen && segLen > 1e-9)
                {
                    double t = (halfLen - accum) / segLen;
                    anchor = new Point3d(coords[i].X + dx * t, coords[i].Y + dy * t, 0.0);
                    return true;
                }
                accum += segLen;
            }

            var last = coords[coords.Length - 1];
            anchor = new Point3d(last.X, last.Y, 0.0);
            return true;
        }

        private static void AddTransientLineString(NetTopologySuite.Geometries.LineString lineString, short colorIndex, LineWeight weight)
        {
            if (lineString == null || lineString.IsEmpty || lineString.Coordinates == null || lineString.Coordinates.Length < 2)
                return;

            var coords = lineString.Coordinates;
            for (int i = 0; i < coords.Length - 1; i++)
            {
                Point3d p1 = new Point3d(coords[i].X, coords[i].Y, 0.0);
                Point3d p2 = new Point3d(coords[i + 1].X, coords[i + 1].Y, 0.0);
                if (p1.DistanceTo(p2) > 1e-4)
                {
                    AddGraphic(new Line(p1, p2) { ColorIndex = colorIndex, LineWeight = weight });
                }
            }
        }

        private static void AddTransientBoundsRect(Point3d minPt, Point3d maxPt, short colorIndex, LineWeight weight)
        {
            double pad = 0.5;
            Point3d p1 = new Point3d(minPt.X - pad, minPt.Y - pad, minPt.Z);
            Point3d p2 = new Point3d(maxPt.X + pad, minPt.Y - pad, minPt.Z);
            Point3d p3 = new Point3d(maxPt.X + pad, maxPt.Y + pad, minPt.Z);
            Point3d p4 = new Point3d(minPt.X - pad, maxPt.Y + pad, minPt.Z);
            AddGraphic(new Line(p1, p2) { ColorIndex = colorIndex, LineWeight = weight });
            AddGraphic(new Line(p2, p3) { ColorIndex = colorIndex, LineWeight = weight });
            AddGraphic(new Line(p3, p4) { ColorIndex = colorIndex, LineWeight = weight });
            AddGraphic(new Line(p4, p1) { ColorIndex = colorIndex, LineWeight = weight });
        }

        /// <summary>
        /// 在内存中创建不依赖数据库 LayerId / TextStyleId 的纯几何 Line 原语加入 TransientManager：
        /// - 针对管线（Polyline / Line）：按各管段顶点生成洋红色加粗 Line 原语；
        /// - 针对属性块/文字（BlockReference / DBText / MText）：按方案 B 生成包围盒（GeometricExtents）同色洋红色矩形外框。
        /// </summary>
        private static void AddTransientEntityDrawables(Entity ent, short colorIndex, LineWeight lineWeight)
        {
            if (ent == null) return;

            try
            {
                if (ent is Autodesk.AutoCAD.DatabaseServices.Polyline pl && pl.NumberOfVertices >= 2)
                {
                    int segCount = pl.Closed ? pl.NumberOfVertices : pl.NumberOfVertices - 1;
                    for (int i = 0; i < segCount; i++)
                    {
                        SegmentType segType = pl.GetSegmentType(i);
                        if (segType == SegmentType.Line)
                        {
                            LineSegment3d seg = pl.GetLineSegmentAt(i);
                            AddGraphic(new Line(seg.StartPoint, seg.EndPoint)
                            {
                                ColorIndex = colorIndex,
                                LineWeight = lineWeight
                            });
                        }
                        else if (segType == SegmentType.Arc)
                        {
                            CircularArc3d arc = pl.GetArcSegmentAt(i);
                            PointOnCurve3d[] samplePts = arc.GetSamplePoints(13);
                            for (int k = 0; k < samplePts.Length - 1; k++)
                            {
                                AddGraphic(new Line(samplePts[k].Point, samplePts[k + 1].Point)
                                {
                                    ColorIndex = colorIndex,
                                    LineWeight = lineWeight
                                });
                            }
                        }
                    }
                    return;
                }

                if (ent is Line ln)
                {
                    AddGraphic(new Line(ln.StartPoint, ln.EndPoint)
                    {
                        ColorIndex = colorIndex,
                        LineWeight = lineWeight
                    });
                    return;
                }

                if (ent is BlockReference || ent is DBText || ent is MText)
                {
                    AddTransientBoundingBox(ent, colorIndex, lineWeight);
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// 方案 B：提取属性块或文字标注的几何外包框（GeometricExtents），在内存中绘制 4 条纯几何 Line 组成的同色矩形高亮外框。
        /// </summary>
        private static void AddTransientBoundingBox(Entity ent, short colorIndex, LineWeight lineWeight)
        {
            if (ent == null) return;

            double minX, minY, maxX, maxY, z = 0.0;
            try
            {
                Extents3d ext = ent.GeometricExtents;
                minX = ext.MinPoint.X;
                minY = ext.MinPoint.Y;
                maxX = ext.MaxPoint.X;
                maxY = ext.MaxPoint.Y;
                z = ext.MinPoint.Z;
            }
            catch
            {
                Point3d fallbackPt = Point3d.Origin;
                if (ent is BlockReference br) fallbackPt = br.Position;
                else if (ent is DBText txt) fallbackPt = txt.Position;
                else if (ent is MText mtxt) fallbackPt = mtxt.Location;

                minX = fallbackPt.X - 1.5;
                maxX = fallbackPt.X + 1.5;
                minY = fallbackPt.Y - 1.5;
                maxY = fallbackPt.Y + 1.5;
                z = fallbackPt.Z;
            }

            double span = Math.Max(maxX - minX, maxY - minY);
            double pad = Math.Max(0.4, Math.Min(1.5, span * 0.03));

            Point3d p1 = new Point3d(minX - pad, minY - pad, z);
            Point3d p2 = new Point3d(maxX + pad, minY - pad, z);
            Point3d p3 = new Point3d(maxX + pad, maxY + pad, z);
            Point3d p4 = new Point3d(minX - pad, maxY + pad, z);

            AddGraphic(new Line(p1, p2) { ColorIndex = colorIndex, LineWeight = lineWeight });
            AddGraphic(new Line(p2, p3) { ColorIndex = colorIndex, LineWeight = lineWeight });
            AddGraphic(new Line(p3, p4) { ColorIndex = colorIndex, LineWeight = lineWeight });
            AddGraphic(new Line(p4, p1) { ColorIndex = colorIndex, LineWeight = lineWeight });
        }

        public static void RefreshDataGrid(
            Document doc,
            List<ObjectId> idsToProcess,
            Dictionary<string, List<ObjectId>> affectedIdsByRuleId = null)
        {
            GraphicManager.ClearAuxiliaryGraphics();

            if (doc?.Database == null || idsToProcess == null || idsToProcess.Count == 0)
                return;

            List<ObjectId> validIds = idsToProcess
                .Where(id => !id.IsNull && id.Database == doc.Database)
                .Distinct()
                .ToList();
            if (validIds.Count == 0)
                return;

            // Commit 3.3 & 5.4：所有核查命令（MATCHPIPE / MATCHARROW 等）已统一收拢至主核查面板 palCheckPipe，
            // 当面板可见时，复用当前文档会话的已激活规则执行局部增量重算与单行就地刷新
            if (palCheckPipe.Instance.IsVisible)
            {
                var session = DocumentSessionManager.GetOrCreateSession(doc.Database);
                var activeRules = new List<ICheckRule>();
                if (session?.ActiveRules != null && session.ActiveRules.Count > 0)
                {
                    activeRules.AddRange(session.ActiveRules.Values.Where(r => r != null));
                }
                else if (session?.ActiveRule != null)
                {
                    activeRules.Add(session.ActiveRule);
                }

                // 若当前文档尚未执行过任何核查规则，静默跳过后台增量重算，防止凭空伪造 FlowArrowService 弹窗报错
                if (activeRules.Count == 0)
                    return;

                bool hasRuleSpecificFilter = affectedIdsByRuleId != null && affectedIdsByRuleId.Count > 0;
                foreach (ICheckRule activeRule in activeRules)
                {
                    if (activeRule == null)
                        continue;

                    List<ObjectId> ruleTargets = validIds;
                    if (hasRuleSpecificFilter)
                    {
                        string ruleKey = activeRule.RuleId ?? string.Empty;
                        if (!affectedIdsByRuleId.TryGetValue(ruleKey, out List<ObjectId> specificIds) ||
                            specificIds == null ||
                            specificIds.Count == 0)
                        {
                            // 本次 CAD 图元变更未影响该规则，跳过重算以避免无关规则连带全图扫描
                            continue;
                        }
                        ruleTargets = specificIds;
                    }

                    var service = new CheckPipeService(doc.Database, doc.Editor, activeRule);
                    service.Run(activeRule.RuleName ?? CadConfig.TaskNames.FlowArrow, true, ruleTargets);
                }

                foreach (ObjectId oid in validIds)
                {
                    var issuesForOid = session != null
                        ? session.GetIssuesByObjectId(oid)
                        : (palCheckPipe.Instance.CurrentIssues.TryGetValue(oid, out var singleIssue) && singleIssue != null
                            ? (IReadOnlyList<CheckIssueItem>)new[] { singleIssue }
                            : Array.Empty<CheckIssueItem>());

                    foreach (CheckIssueItem issue in issuesForOid)
                    {
                        if (issue != null &&
                            issue.Status != IssueReviewStatus.Resolved &&
                            issue.PossibleMatches != null &&
                            issue.PossibleMatches.Count > 0)
                        {
                            GraphicManager.DrawAuxiliaryLines(issue.PossibleMatches);
                            break;
                        }
                    }
                }
            }
        }

        public static List<ObjectId> CloneObjectIds(
            IEnumerable<ObjectId> ids)
        {
            if (ids == null)
                return new List<ObjectId>();

            return ids
                .Where(x => !x.IsNull)
                .Distinct()
                .ToList();
        }

        public static List<string> CloneHandles(
            IEnumerable<string> handles)
        {
            if (handles == null)
                return new List<string>();

            return handles
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>
    /// 统一管理 Unicode 图标（纯字符串，优雅无依赖）
    /// </summary>
    public static class IconUnicode
    {
        // 成功/完成
        public const string Success = "\u2714";    // ✅ 
        public const string OK = "\u2713";        // ✓
        
        // 错误/失败
        public const string Error = "\u2716";     // ❌
        public const string Fail = "\u2717";      // ✗
    
        // 警告/提示
        public const string Warning = "\u26A0";   // ⚠️
        public const string Info = "\u2139";      // ℹ️
    
        // 其他常用
        public const string Question = "\u2753";  // ❓
        public const string Loading = "\u2699";   // ⚙️
    }
}
