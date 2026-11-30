using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using NetTopologySuite.Geometries;
using process_pipeline.Core.Config;
using process_pipeline.Core.Maintenance;
using process_pipeline.Core.PreCheck;
using process_pipeline.Geometry;
using process_pipeline.Models;

namespace process_pipeline.Core.DataSource
{
    /// <summary>
    /// 新版规划管线与上版数据同源几何匹配及属性自动挂接补全器（Stage 10 Commit 10.2）。
    ///
    /// 核心同源几何等价判据（涵盖现状管与存量规划管）：
    /// 1. 全长共线覆盖：新版管线 A 在共线容差（0.25m）内被上版同路由管线 B 覆盖比例 &gt;= 95%（且未覆盖残差 &lt;= 1.5m），排除局部搭接或向外延伸的新增管段；
    /// 2. 上版属性完备且无歧义：若覆盖 A 的为单条 B，该 B 须具备唯一有效 ws 属性块且 WIDTH &gt; 0；若 A 跨越连续多段共线 B，各段 B 须互不重叠、均具备有效唯一属性块且管径 WIDTH 完全一致；
    /// 3. 原现状改扩建漏标防呆：若上版 B 原为现状管，而新版 A 改画为规划新建/改扩建且图面无文字标注，则不静默豁免缺标检查；
    /// 4. 本图显式标注优先：仅在本图无文字标注/无流向箭头时采用上版补全属性。
    /// </summary>
    public static class HomologousPipeBinder
    {
        public const double HomologousCollinearToleranceMeters = 0.25;
        public const double MinPlanCoverageRatio = 0.95;
        public const double MaxUncoveredPlanLengthMeters = 1.5;
        public const double DiameterEqualityToleranceMm = 1.0;

        private static readonly string[] Standard19Tags =
        {
            "QSBG", "MDBG", "QSMS", "MDMS", "PD", "LEN", "TYPE", "GHZT",
            "WIDTH", "HEITH", "YWIDTH", "YHEITH", "LX", "SJLY", "BZRQ", "BZH",
            "QSDM", "MDDM", "SHAPE_TYPE"
        };

        /// <summary>
        /// 确保当前会话上下文中的新版规划管线已完成与上版数据的同源几何属性挂接补全。
        /// 若当前图纸非规划图或未绑定有效上版数据源，则安全跳过并返回 0。
        /// </summary>
        public static int EnsureHomologousPreviousEnriched(
            Database planDb,
            PipeDatasetContext ctx,
            Database explicitPreviousDb = null,
            bool forceRebind = false,
            IDictionary<string, AttributeLinkResolution> preloadedPreviousLinks = null)
        {
            if (planDb == null || ctx == null)
                return 0;

            var gf = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory();

            // 1. 确保规划管线集合与颜色/图层分类已提取就绪
            if (ctx.PlanPipesById.Count == 0)
            {
                var planCheckSvc = new PlanDataCheckService(planDb);
                planCheckSvc.InspectPlanningData(CadConfig.PlanningData, ctx);
            }

            if (ctx.PlanPipesById.Count == 0)
                return 0;

            bool hasPrevSource = explicitPreviousDb != null ||
                                 (ctx.PreviousDataSource != null && ctx.PreviousDataSource.IsValid);
            if (!hasPrevSource)
            {
                ClearHomologousBindings(ctx);
                return 0;
            }

            if (!forceRebind &&
                explicitPreviousDb == null &&
                preloadedPreviousLinks == null &&
                ctx.IsPreviousDataCacheCurrent() &&
                ctx.IsHomologousBindingValid)
            {
                return ctx.PlanPipesById.Values.Count(p => p != null && p.HasHomologousPreviousMatch);
            }

            // 2. 加载或复用上版数据多段线缓存与唯一属性块关联表
            EnsurePreviousCacheAndLinksLoaded(ctx, explicitPreviousDb, gf, forceReload: forceRebind, preloadedLinks: preloadedPreviousLinks);

            ClearHomologousBindings(ctx);

            if (ctx.PreviousPolylines == null || ctx.PreviousPolylines.Count == 0 || ctx.PreviousSegmentIndex == null)
            {
                ctx.MarkHomologousBindingValid();
                return 0;
            }

            double cfgTol = CadConfig.Algorithms?.PipeCompare?.SegmentCoverageTolerance ?? 0.1;
            double tol = Math.Max(cfgTol > 0 ? cfgTol : 0.1, HomologousCollinearToleranceMeters);

            var planPipes = ctx.PlanPipesById.Values
                .Where(p => p != null && p.Polyline != null && GeometryHelper.IsValidPolylineGeometry(p.Polyline))
                .ToList();

            // 3. 计算每条新版管线 A 在上版管线集合上的总共线覆盖率与各候选 B 覆盖长度
            int boundCount = 0;
            foreach (EnrichedPlanPipeInfo planInfo in planPipes)
            {
                CadPolyline planPoly = planInfo.Polyline;
                if (planPoly?.Segments == null || planPoly.Segments.Count == 0 ||
                    planPoly.Length <= 1e-4 || string.IsNullOrWhiteSpace(planInfo.Handle))
                {
                    continue;
                }

                var overlapByPrevHandle = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                double totalCoveredPlanLength = 0.0;

                foreach (CadSegment planSeg in planPoly.Segments)
                {
                    if (planSeg == null || planSeg.Length <= 1e-4 || planSeg.Geometry == null)
                        continue;

                    var queryEnv = new Envelope(planSeg.Geometry.EnvelopeInternal);
                    queryEnv.ExpandBy(tol);
                    IList<CadSegment> candSegs = ctx.PreviousSegmentIndex.Query(queryEnv);
                    if (candSegs == null || candSegs.Count == 0)
                        continue;

                    var allIntervalsOnSeg = new List<SegmentInterval>();
                    var intervalsByPrevPipe = new Dictionary<string, List<SegmentInterval>>(StringComparer.OrdinalIgnoreCase);

                    foreach (CadSegment prevSeg in candSegs)
                    {
                        if (prevSeg == null || prevSeg.Length <= 1e-4)
                            continue;
                        if (!CadMath.IsCollinear(planSeg, prevSeg, tol))
                            continue;

                        SegmentInterval interval = CadMath.ProjectSegmentToBase(planSeg, prevSeg);
                        if (!CadMath.HasOverlapWithUnitInterval(interval, tol))
                            continue;

                        SegmentInterval clipped = CadMath.ClipToUnitInterval(interval);
                        if (Math.Abs(clipped.End - clipped.Start) <= 1e-12)
                            continue;

                        string prevHandle = prevSeg.SourceHandles != null && prevSeg.SourceHandles.Count > 0
                            ? prevSeg.SourceHandles[0]
                            : string.Empty;
                        if (string.IsNullOrWhiteSpace(prevHandle))
                            continue;

                        allIntervalsOnSeg.Add(clipped);
                        if (!intervalsByPrevPipe.TryGetValue(prevHandle, out var list))
                        {
                            list = new List<SegmentInterval>();
                            intervalsByPrevPipe[prevHandle] = list;
                        }
                        list.Add(clipped);
                    }

                    if (allIntervalsOnSeg.Count > 0)
                    {
                        var mergedTotal = IntervalUtils.MergeIntervals(allIntervalsOnSeg, 1e-4);
                        double segCovRatio = mergedTotal.Sum(iv => Math.Max(0.0, iv.End - iv.Start));
                        totalCoveredPlanLength += Math.Min(1.0, segCovRatio) * planSeg.Length;
                    }

                    foreach (var kvp in intervalsByPrevPipe)
                    {
                        var merged = IntervalUtils.MergeIntervals(kvp.Value, 1e-4);
                        double coveredRatio = merged.Sum(iv => Math.Max(0.0, iv.End - iv.Start));
                        double coveredLen = Math.Min(1.0, coveredRatio) * planSeg.Length;
                        if (coveredLen > 1e-4)
                        {
                            overlapByPrevHandle[kvp.Key] =
                                (overlapByPrevHandle.TryGetValue(kvp.Key, out double acc) ? acc : 0.0) + coveredLen;
                        }
                    }
                }

                if (overlapByPrevHandle.Count == 0)
                    continue;

                double totalPlanCovRatio = Math.Min(1.0, totalCoveredPlanLength / planPoly.Length);
                double uncoveredPlanLen = Math.Max(0.0, planPoly.Length - totalCoveredPlanLength);

                // 判据 1：新版管线 A 本身必须 >= 95% 共线落在上版管线上（且未覆盖残差 <= 1.5m），拒绝局部搭接或向外延伸新增段
                if (totalPlanCovRatio < MinPlanCoverageRatio || uncoveredPlanLen > MaxUncoveredPlanLengthMeters)
                    continue;

                var orderedPrevMatches = overlapByPrevHandle
                    .Where(kv => kv.Value >= Math.Min(0.5, planPoly.Length * 0.2))
                    .OrderByDescending(kv => kv.Value)
                    .ToList();
                if (orderedPrevMatches.Count == 0)
                    continue;

                // 判据 2：校验覆盖 A 的上版管线 B 均具备唯一有效 ws 属性块，且管径 WIDTH 有效且一致（无并行双管或跨段变径歧义）
                double sumIndividualOverlaps = orderedPrevMatches.Sum(x => x.Value);
                if (orderedPrevMatches.Count > 1 && sumIndividualOverlaps > totalCoveredPlanLength * 1.15 + 0.5)
                {
                    // 存在并行重叠的多条上版管线歧义，不自动静默挂接
                    continue;
                }

                string primaryPrevHandle = orderedPrevMatches[0].Key;
                CadPolyline primaryPrevPoly = null;
                AttributeLinkResolution primaryLinkRes = null;
                Dictionary<string, string> primaryAttrs19 = null;
                double? commonWidth = null;
                double? commonHeight = null;
                double? primarySlope = null;
                bool anyPrevOriginallyExisting = false;
                bool allCandidatesValidAndConsistent = true;

                foreach (var match in orderedPrevMatches)
                {
                    if (!ctx.PreviousPolylinesByHandle.TryGetValue(match.Key, out CadPolyline pPoly) || pPoly == null)
                    {
                        allCandidatesValidAndConsistent = false;
                        break;
                    }

                    AttributeLinkResolution lRes = null;
                    ctx.PreviousAttributeLinksByHandle?.TryGetValue(match.Key, out lRes);
                    if (lRes == null || !lRes.IsValidUniqueLink)
                    {
                        allCandidatesValidAndConsistent = false;
                        break;
                    }

                    var attrs = BuildInheritedAttributes(pPoly, lRes);
                    double? w = TryParsePositiveDouble(attrs, "WIDTH") ?? pPoly.GetAttributeDouble("WIDTH");
                    double? h = TryParseNonNegativeDouble(attrs, "HEITH") ?? pPoly.GetAttributeDouble("HEITH") ?? 0.0;
                    if (!w.HasValue || w.Value <= 0)
                    {
                        allCandidatesValidAndConsistent = false;
                        break;
                    }

                    if (!commonWidth.HasValue)
                    {
                        commonWidth = w.Value;
                        commonHeight = h ?? 0.0;
                        primaryPrevPoly = pPoly;
                        primaryLinkRes = lRes;
                        primaryAttrs19 = attrs;
                        primarySlope = TryParseNonNegativeDouble(attrs, "PD") ?? pPoly.GetAttributeDouble("PD");
                    }
                    else
                    {
                        if (Math.Abs(w.Value - commonWidth.Value) > DiameterEqualityToleranceMm ||
                            Math.Abs((h ?? 0.0) - (commonHeight ?? 0.0)) > DiameterEqualityToleranceMm)
                        {
                            // 跨越不同管径或断面规格的多段 B，存在变径歧义，不静默补全
                            allCandidatesValidAndConsistent = false;
                            break;
                        }
                    }

                    if (IsPreviousPipeOriginallyExisting(pPoly.LayerName, attrs))
                    {
                        anyPrevOriginallyExisting = true;
                    }
                }

                if (!allCandidatesValidAndConsistent || !commonWidth.HasValue || primaryPrevPoly == null || primaryLinkRes == null)
                    continue;

                bool isSameDir = CheckGeneralDirectionAlignment(planPoly.Geometry, primaryPrevPoly.Geometry);

                // 判据 3：原现状改扩建漏标防呆（若上版 B 原为现状管，而新版 A 改画为规划新建/改扩建且漏标新管径，保留缺标提示）
                bool planIsNewOrExpand =
                    string.Equals(planInfo.ResolvedCategoryId, "PlanNew", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(planInfo.ResolvedCategoryId, "PlanExpand", StringComparison.OrdinalIgnoreCase);
                bool canExemptMissingLabel = !(anyPrevOriginallyExisting && planIsNewOrExpand);

                planInfo.HasHomologousPreviousMatch = true;
                planInfo.CanExemptMissingPlanAnnotation = canExemptMissingLabel;
                planInfo.HomologousPreviousHandle = orderedPrevMatches.Count == 1
                    ? primaryPrevHandle
                    : string.Join(",", orderedPrevMatches.Select(m => m.Key));
                planInfo.HomologousPreviousBlockHandle = primaryLinkRes.BlockHandle ?? string.Empty;
                planInfo.IsSameDirectionAsHomologousPrevious = isSameDir;
                planInfo.InheritedDiameter = commonWidth;
                planInfo.InheritedHeight = commonHeight;
                planInfo.InheritedSlope = primarySlope;
                planInfo.Inherited19Attributes = primaryAttrs19 ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                planInfo.SyncToPolylineAttributes();

                boundCount++;
            }

            ctx.MarkHomologousBindingValid();
            return boundCount;
        }

        private static void EnsurePreviousCacheAndLinksLoaded(
            PipeDatasetContext ctx,
            Database explicitPreviousDb,
            GeometryFactory gf,
            bool forceReload,
            IDictionary<string, AttributeLinkResolution> preloadedLinks = null)
        {
            if (preloadedLinks != null &&
                ctx.IsPreviousDataCacheCurrent() &&
                ctx.PreviousPolylines != null &&
                ctx.PreviousPolylines.Count > 0)
            {
                var linkDict = preloadedLinks as Dictionary<string, AttributeLinkResolution>
                    ?? new Dictionary<string, AttributeLinkResolution>(preloadedLinks, StringComparer.OrdinalIgnoreCase);
                ctx.UpdatePreviousDataset(ctx.PreviousPolylines, linkDict);
                return;
            }

            if (!forceReload &&
                explicitPreviousDb == null &&
                ctx.IsPreviousDataCacheCurrent() &&
                ctx.PreviousAttributeLinksByHandle != null &&
                ctx.PreviousPolylines != null &&
                ctx.PreviousPolylines.Count > 0)
            {
                return;
            }

            SpecialtyMaintenanceProfile profile = CadConfig.Maintenance?.GetSpecialtyProfile();
            var prevPipeLayers = (ctx.PreviousDataSource?.PipeLayers != null && ctx.PreviousDataSource.PipeLayers.Count > 0)
                ? ctx.PreviousDataSource.PipeLayers
                : (profile?.PreviousPipeLayers ?? CadConfig.PreviousData.PipeLayers ?? new List<string>());
            var prevAttrLayers = (ctx.PreviousDataSource?.AttachmentLayers != null && ctx.PreviousDataSource.AttachmentLayers.Count > 0)
                ? ctx.PreviousDataSource.AttachmentLayers
                : (CadConfig.PreviousData.AttributeLayers ?? new List<string> { profile?.AttributeLayer ?? "0污水-属性" });

            Database prevDb = explicitPreviousDb;
            bool shouldDispose = false;
            try
            {
                if (prevDb == null && ctx.PreviousDataSource != null && ctx.PreviousDataSource.IsValid)
                {
                    prevDb = new DataSourceService().OpenOrReadDatabase(ctx.PreviousDataSource, out shouldDispose);
                }

                if (prevDb == null)
                {
                    ctx.UpdatePreviousDataset(new List<CadPolyline>(), new Dictionary<string, AttributeLinkResolution>(StringComparer.OrdinalIgnoreCase));
                    return;
                }

                var linkAdapter = new CadAttributeLinkAdapter();
                Dictionary<string, AttributeLinkResolution> links =
                    linkAdapter.ResolveAndValidateDatabaseLinks(prevDb, prevPipeLayers, prevAttrLayers);

                List<CadPolyline> prevPolylines = GeometryHelper.CollectPolylinesFromLayers(
                    prevDb,
                    prevPipeLayers,
                    gf,
                    "previous") ?? new List<CadPolyline>();

                ctx.UpdatePreviousDataset(prevPolylines, links);
            }
            finally
            {
                if (shouldDispose && prevDb != null)
                {
                    prevDb.Dispose();
                }
            }
        }

        private static void ClearHomologousBindings(PipeDatasetContext ctx)
        {
            if (ctx?.PlanPipesById == null)
                return;

            foreach (EnrichedPlanPipeInfo info in ctx.PlanPipesById.Values)
            {
                if (info == null) continue;
                info.HasHomologousPreviousMatch = false;
                info.CanExemptMissingPlanAnnotation = false;
                info.HomologousPreviousHandle = string.Empty;
                info.HomologousPreviousBlockHandle = string.Empty;
                info.IsSameDirectionAsHomologousPrevious = true;
                info.InheritedDiameter = null;
                info.InheritedHeight = null;
                info.InheritedSlope = null;
                info.Inherited19Attributes?.Clear();
                info.SyncToPolylineAttributes();
            }
        }

        private static bool CheckGeneralDirectionAlignment(LineString geomA, LineString geomB)
        {
            Coordinate[] coordsA = geomA?.Coordinates;
            Coordinate[] coordsB = geomB?.Coordinates;
            if (coordsA == null || coordsA.Length < 2 || coordsB == null || coordsB.Length < 2)
                return true;

            double ax = coordsA[coordsA.Length - 1].X - coordsA[0].X;
            double ay = coordsA[coordsA.Length - 1].Y - coordsA[0].Y;
            double bx = coordsB[coordsB.Length - 1].X - coordsB[0].X;
            double by = coordsB[coordsB.Length - 1].Y - coordsB[0].Y;

            return (ax * bx + ay * by) >= 0.0;
        }

        private static Dictionary<string, string> BuildInheritedAttributes(
            CadPolyline prevPoly,
            AttributeLinkResolution linkRes)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (prevPoly?.Attributes != null)
            {
                foreach (string tag in Standard19Tags)
                {
                    if (prevPoly.Attributes.TryGetValue(tag, out object val) && val != null)
                    {
                        dict[tag] = val.ToString().Trim();
                    }
                }
            }

            if (linkRes?.Attributes != null)
            {
                foreach (var kvp in linkRes.Attributes)
                {
                    if (!string.IsNullOrWhiteSpace(kvp.Key) && kvp.Value != null)
                    {
                        dict[kvp.Key.Trim()] = kvp.Value.Trim();
                    }
                }
            }

            return dict;
        }

        private static bool IsPreviousPipeOriginallyExisting(
            string prevLayerName,
            IDictionary<string, string> attrs)
        {
            string ghzt = string.Empty;
            if (attrs != null && attrs.TryGetValue("GHZT", out string gVal) && gVal != null)
            {
                ghzt = gVal.Trim();
            }

            if (ghzt.IndexOf("规划", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;

            if (ghzt.IndexOf("现状", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            string layer = prevLayerName ?? string.Empty;
            if (layer.IndexOf("规划", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;

            return layer.IndexOf("现状", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static double? TryParsePositiveDouble(IDictionary<string, string> attrs, string key)
        {
            if (attrs != null &&
                attrs.TryGetValue(key, out string raw) &&
                !string.IsNullOrWhiteSpace(raw) &&
                double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double val) &&
                val > 0)
            {
                return val;
            }
            return null;
        }

        private static double? TryParseNonNegativeDouble(IDictionary<string, string> attrs, string key)
        {
            if (attrs != null &&
                attrs.TryGetValue(key, out string raw) &&
                !string.IsNullOrWhiteSpace(raw) &&
                double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double val) &&
                val >= 0)
            {
                return val;
            }
            return null;
        }
    }
}
