using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using process_pipeline.Core.Config;
using process_pipeline.Core.DataSource;
using process_pipeline.Core.Maintenance;
using process_pipeline.Core.Maintenance.Domain;
using process_pipeline.Core.PreCheck;
using process_pipeline.Geometry;
using process_pipeline.Models;

namespace process_pipeline.Core.AttributeEditor
{
    /// <summary>
    /// 全量管线属性汇总与五色来源判定引擎（Stage 12 里程碑 12.7）。
    ///
    /// 核心职责：
    /// 1. 覆盖当前图纸 100% 有效新版管线（无论 1:1 自动匹配通过还是存在缺失/冲突）；
    /// 2. 整合共享数据准备层：CHKCUR（类别/图层）、CHKATTR（1:1 及 XData 关联文字标注）、
    ///    CHKFLOW（流向）、CHKRULE（三源比对推荐属性）、上版数据 1:1 同源 19 项继承属性，以及图纸已有 ws 属性块；
    /// 3. 按统一优先级逐字段判定 5 色状态（直接继承灰 / 人工编辑绿 / 自动识别黄 / 默认待补橙 / 无法匹配红），
    ///    并记录原值对比与来源句柄供悬停提示与一键溯源定位；
    /// 4. 保护用户在当前会话或已保存图纸块中手工修改过的字段不被刷新静默覆盖。
    /// </summary>
    public static class PipeAttributeAggregator
    {
        public static PipeAttributeSnapshot BuildAggregatedSnapshot(
            Database targetDb,
            DocumentCheckSession session = null,
            Database explicitPreviousDb = null,
            string explicitPreviousDwgPath = null,
            IDictionary<string, Dictionary<string, string>> preservedManualEdits = null)
        {
            if (targetDb == null)
                return new PipeAttributeSnapshot();

            session = session ?? DocumentSessionManager.GetOrCreateSession(targetDb);
            var ctx = session?.DatasetContext ?? new PipeDatasetContext();
            var maintSettings = CadConfig.Maintenance ?? new MaintenanceRuleSettings();
            var profile = maintSettings.GetSpecialtyProfile();

            // 1. 解析上版模板路径（仅在传入显式路径或已配置时加载）
            string prevDwgPath = explicitPreviousDwgPath;
            Database prevDb = explicitPreviousDb;
            if (prevDb == null && string.IsNullOrWhiteSpace(prevDwgPath))
            {
                if (ctx.PreviousDataSource?.InMemoryDatabase != null && !ctx.PreviousDataSource.InMemoryDatabase.IsDisposed)
                {
                    prevDb = ctx.PreviousDataSource.InMemoryDatabase;
                }
                prevDwgPath = !string.IsNullOrWhiteSpace(ctx.PreviousDataSource?.FilePath)
                    ? ctx.PreviousDataSource.FilePath
                    : CadConfig.DataSources?.LastPreviousDataDwgPath;
            }

            // 若会话尚未绑定上版数据源且磁盘路径有效，写入只读描述符供 HomologousPipeBinder 复用
            if (prevDb == null &&
                !string.IsNullOrWhiteSpace(prevDwgPath) &&
                File.Exists(prevDwgPath) &&
                (ctx.PreviousDataSource == null || !ctx.PreviousDataSource.IsValid))
            {
                ctx.PreviousDataSource = new DataSourceDescriptor
                {
                    Kind = DataSourceKind.ExternalDwgFile,
                    FilePath = prevDwgPath,
                    DisplayName = Path.GetFileName(prevDwgPath),
                    PipeLayers = profile.PreviousPipeLayers?.ToList() ?? new List<string>(),
                    AttachmentLayers = new List<string> { profile.AttributeLayer }
                };
            }

            // 2. 先加载基础快照（覆盖全部有效管线、ws 块定义原始 19 字段顺序、图纸现有 ws 块值与 XData 状态）
            var snapshot = PipeAttributeBasicLoader.LoadSnapshot(targetDb, prevDb, prevDwgPath);
            if (snapshot.Records.Count == 0)
                return snapshot;

            // 3. 确保共享数据准备层就绪（复用已有会话结果，缺失时按需准备一次）
            EnsureSharedPreparationReady(targetDb, ctx, prevDb);

            // 4. 收集 CHKRULE 推荐属性与前置冲突索引
            var ruleRecommendationByHandle = CollectMaintenanceRecommendations(session);
            var conflictReasonByHandle = CollectUpstreamConflictReasons(ctx, session);

            // 5. 逐管线、逐字段执行合并优先级与五色来源判定
            foreach (var rec in snapshot.Records)
            {
                ctx.PlanPipesByHandle.TryGetValue(rec.PipeHandle, out EnrichedPlanPipeInfo planInfo);
                ruleRecommendationByHandle.TryGetValue(rec.PipeHandle, out Dictionary<string, string> ruleUpdates);
                conflictReasonByHandle.TryGetValue(rec.PipeHandle, out string upstreamConflict);

                Dictionary<string, string> manualOverrides = null;
                preservedManualEdits?.TryGetValue(rec.PipeHandle, out manualOverrides);

                // 读取当前图纸已有 ws 块的原始值及持久化人工编辑标签（用于差异比对及关图重开后保留人工编辑态）
                Dictionary<string, string> existingBlockVals = null;
                HashSet<string> persistedManualTags = null;
                if (rec.HasBoundBlock)
                {
                    existingBlockVals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    persistedManualTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var f in rec.Fields)
                    {
                        existingBlockVals[f.Tag] = f.Value ?? string.Empty;
                        if (f.State == PipeAttributeFieldState.ManuallyEdited)
                        {
                            persistedManualTags.Add(f.Tag);
                        }
                    }
                }

                bool isRectBox = IsRectangularBox(planInfo, existingBlockVals);
                var requiredTags = maintSettings.GetRequiredAttributeTagSet(isRectBox);

                EnrichSingleRecord(
                    rec,
                    planInfo,
                    ruleUpdates,
                    upstreamConflict,
                    existingBlockVals,
                    persistedManualTags,
                    manualOverrides,
                    requiredTags,
                    maintSettings);
            }

            return snapshot;
        }

        /// <summary>
        /// 毫秒级原地局部热刷新（BUG-20）：仅对受影响的少量管线重跑与全量汇总 100% 等价的 <see cref="EnrichSingleRecord"/>，
        /// 避免每次改一个文字标注都全图重扫 ModelSpace 与销毁重建整棵属性树。
        /// 若任意目标句柄不在当前快照中、目标管线已失效、或关联 ws 块状态发生变化，则立即返回 false 交由调用方平滑回退全量刷新（零漏检）。
        /// </summary>
        public static bool TryRefreshRecordsInPlace(
            Database targetDb,
            PipeAttributeSnapshot existingSnapshot,
            IReadOnlyCollection<string> affectedPipeHandles,
            DocumentCheckSession session,
            IDictionary<string, Dictionary<string, string>> preservedManualEdits,
            out bool anyGroupStateChanged,
            out List<PipeAttributeRecord> refreshedRecords)
        {
            anyGroupStateChanged = false;
            refreshedRecords = new List<PipeAttributeRecord>();

            if (targetDb == null || targetDb.IsDisposed ||
                existingSnapshot?.Records == null || existingSnapshot.Records.Count == 0 ||
                affectedPipeHandles == null || affectedPipeHandles.Count == 0)
            {
                return false;
            }

            session = session ?? DocumentSessionManager.TryGetSession(targetDb);
            var ctx = session?.DatasetContext;
            if (ctx == null || ctx.PlanPipesByHandle.Count == 0)
                return false;

            var recordByHandle = new Dictionary<string, PipeAttributeRecord>(existingSnapshot.Records.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var r in existingSnapshot.Records)
            {
                if (r != null && !string.IsNullOrWhiteSpace(r.PipeHandle))
                    recordByHandle[r.PipeHandle] = r;
            }

            var targetRecords = new List<PipeAttributeRecord>(affectedPipeHandles.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawH in affectedPipeHandles)
            {
                string h = rawH?.Trim();
                if (string.IsNullOrEmpty(h) || !seen.Add(h))
                    continue;
                if (!recordByHandle.TryGetValue(h, out PipeAttributeRecord rec) || rec == null)
                    return false; // 存在新管线等快照未收录句柄 -> 回退全量刷新
                if (rec.PipeId.IsNull || !rec.PipeId.IsValid || rec.PipeId.IsErased)
                    return false; // 管线已删除/失效 -> 回退全量刷新
                if (rec.HasBoundBlock && (rec.BlockId.IsNull || !rec.BlockId.IsValid || rec.BlockId.IsErased))
                    return false; // 原绑定 ws 块已失效 -> 回退全量刷新
                targetRecords.Add(rec);
            }

            if (targetRecords.Count == 0)
                return false;

            var maintSettings = CadConfig.Maintenance ?? new MaintenanceRuleSettings();
            var ruleRecommendationByHandle = CollectMaintenanceRecommendations(session);
            var conflictReasonByHandle = CollectUpstreamConflictReasons(ctx, session);

            // 若目标管线绑定有 ws 块，通过极轻量单对象 OpenCloseTransaction 核实最新块属性与持久化人工编辑标签
            var blockValsByHandle = new Dictionary<string, (Dictionary<string, string> Vals, HashSet<string> ManualTags)>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var tr = targetDb.TransactionManager.StartOpenCloseTransaction())
                {
                    foreach (var rec in targetRecords)
                    {
                        if (!rec.HasBoundBlock)
                            continue;

                        if (!(tr.GetObject(rec.BlockId, OpenMode.ForRead, false) is BlockReference br) || br.IsErased)
                            return false;

                        var vals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (ObjectId attId in br.AttributeCollection)
                        {
                            if (attId.IsNull || attId.IsErased) continue;
                            if (tr.GetObject(attId, OpenMode.ForRead, false) is AttributeReference att && !att.IsErased)
                            {
                                string t = att.Tag?.Trim();
                                if (!string.IsNullOrEmpty(t))
                                    vals[t] = PipeAttributeSchemaReader.NormalizeToStoredCode(t, att.TextString ?? string.Empty);
                            }
                        }

                        var manualTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var xdataStates = PipeAttributeStateXDataCodec.ReadFieldStates(br);
                        if (xdataStates != null)
                        {
                            foreach (var kv in xdataStates)
                            {
                                if (kv.Value == PipeAttributeFieldState.ManuallyEdited)
                                    manualTags.Add(kv.Key);
                            }
                        }

                        blockValsByHandle[rec.PipeHandle] = (vals, manualTags);
                    }
                }
            }
            catch
            {
                return false;
            }

            foreach (var rec in targetRecords)
            {
                PipeAttributeGroupState prevGroupState = rec.GroupState;

                ctx.PlanPipesByHandle.TryGetValue(rec.PipeHandle, out EnrichedPlanPipeInfo planInfo);
                ruleRecommendationByHandle.TryGetValue(rec.PipeHandle, out Dictionary<string, string> ruleUpdates);
                conflictReasonByHandle.TryGetValue(rec.PipeHandle, out string upstreamConflict);

                Dictionary<string, string> manualOverrides = null;
                preservedManualEdits?.TryGetValue(rec.PipeHandle, out manualOverrides);

                Dictionary<string, string> existingBlockVals = null;
                HashSet<string> persistedManualTags = null;
                if (blockValsByHandle.TryGetValue(rec.PipeHandle, out var blkInfo))
                {
                    existingBlockVals = blkInfo.Vals;
                    persistedManualTags = blkInfo.ManualTags;
                }

                bool isRectBox = IsRectangularBox(planInfo, existingBlockVals);
                var requiredTags = maintSettings.GetRequiredAttributeTagSet(isRectBox);

                EnrichSingleRecord(
                    rec,
                    planInfo,
                    ruleUpdates,
                    upstreamConflict,
                    existingBlockVals,
                    persistedManualTags,
                    manualOverrides,
                    requiredTags,
                    maintSettings);

                if (rec.GroupState != prevGroupState)
                {
                    anyGroupStateChanged = true;
                }
                refreshedRecords.Add(rec);
            }

            return true;
        }

        private static void EnsureSharedPreparationReady(Database targetDb, PipeDatasetContext ctx, Database explicitPrevDb)
        {
            if (targetDb == null || ctx == null)
                return;

            try
            {
                if (ctx.PlanPipesById.Count == 0)
                {
                    var planCheckSvc = new PlanDataCheckService(targetDb);
                    ctx.LastPlanDataCheckReport = planCheckSvc.InspectPlanningData(CadConfig.PlanningData, ctx);
                }

                if (ctx.PlanPipesById.Count > 0 && ctx.LastPlanTextMatchSummary == null)
                {
                    var matcher = new PipeSpatialMatcher();
                    ctx.LastPlanTextMatchSummary = matcher.MatchAndEnrichPlanTextLabels(targetDb, ctx);
                }

                if (ctx.PlanPipesById.Count > 0 &&
                    (explicitPrevDb != null || (ctx.PreviousDataSource != null && ctx.PreviousDataSource.IsValid)))
                {
                    HomologousPipeBinder.EnsureHomologousPreviousEnriched(targetDb, ctx, explicitPrevDb);
                }

                if (ctx.PlanPipesById.Count > 0 &&
                    !ctx.PlanPipesById.Values.Any(p => p != null && p.IsFlowDirectionConsistent.HasValue))
                {
                    var flowSvc = new process_pipeline.Commands.FlowArrowService(targetDb, null, false)
                    {
                        MaxBufferDistance = CadConfig.MaxBufferDistance,
                        ArrowLayerName = CadConfig.ArrowLayers,
                        AngleTolerance = CadConfig.AngleTolerance,
                        PipeLayerName = CadConfig.PipeLayers,
                        SuppressBlockingDialog = true
                    };
                    flowSvc.CheckAll();
                }
            }
            catch
            {
                // 准备层异常时平滑回退到基础快照，不中断面板打开
            }
        }

        private static void EnrichSingleRecord(
            PipeAttributeRecord rec,
            EnrichedPlanPipeInfo planInfo,
            Dictionary<string, string> ruleUpdates,
            string upstreamConflict,
            Dictionary<string, string> existingBlockVals,
            HashSet<string> persistedManualTags,
            Dictionary<string, string> manualOverrides,
            HashSet<string> requiredTags,
            MaintenanceRuleSettings maintSettings)
        {
            var inheritedMap = planInfo != null && planInfo.HasHomologousPreviousMatch
                ? planInfo.Inherited19Attributes
                : null;
            string prevBlockHandle = planInfo?.HomologousPreviousBlockHandle ?? string.Empty;

            var missingRequiredTags = new List<string>();
            int autoUpdatedCount = 0;
            int diffFromBlockCount = 0;
            int manualCount = 0;

            bool hasUpstreamTextConflict = !string.IsNullOrWhiteSpace(upstreamConflict);

            foreach (var field in rec.Fields)
            {
                string tag = field.Tag;
                bool isRequired = requiredTags.Contains(tag);
                field.IsRequired = isRequired;

                string inheritedVal = null;
                if (inheritedMap != null && inheritedMap.TryGetValue(tag, out string rawInherited))
                {
                    inheritedVal = PipeAttributeSchemaReader.NormalizeToStoredCode(tag, rawInherited);
                }

                // 推导“新版数据自动匹配 / 业务规则推荐值”
                bool hasNewAuto = TryResolveNewVersionAutoValue(
                    tag,
                    rec,
                    planInfo,
                    ruleUpdates,
                    inheritedVal,
                    maintSettings,
                    hasUpstreamTextConflict,
                    out string newAutoVal,
                    out string newSourceHandle,
                    out string newSourceDesc);
                if (hasNewAuto)
                {
                    newAutoVal = PipeAttributeSchemaReader.NormalizeToStoredCode(tag, newAutoVal);
                }

                string autoValue;
                PipeAttributeFieldState autoState;
                string autoSummary;
                string autoSourceHandle = string.Empty;
                string previousValueForDiff = inheritedVal ?? string.Empty;

                // BUG-19：只要 CHKATTR 存在未解决的文字标注冲突（2.3 一管多标管径冲突 / 2.4 不规范标注），
                // 严禁采纳暂取/不规范的 TextDiameter 绕过拦截，必须将 WIDTH 标红并归入【待核查】
                bool isWidthBlockedByConflict =
                    string.Equals(tag, "WIDTH", StringComparison.OrdinalIgnoreCase) &&
                    hasUpstreamTextConflict &&
                    !(planInfo != null && planInfo.CanExemptMissingPlanAnnotation && planInfo.InheritedDiameter.HasValue);

                bool isLxBlockedByConflict =
                    string.Equals(tag, "LX", StringComparison.OrdinalIgnoreCase) &&
                    planInfo != null &&
                    planInfo.HasFlowArrowConflict;

                if (isWidthBlockedByConflict)
                {
                    autoValue = string.Empty;
                    autoState = PipeAttributeFieldState.MissingOrConflict;
                    autoSummary = $"前置核查冲突：{upstreamConflict}";
                }
                else if (isLxBlockedByConflict)
                {
                    autoValue = string.Empty;
                    autoState = PipeAttributeFieldState.MissingOrConflict;
                    autoSummary = "前置核查冲突：一管多箭头方向冲突，无法自动判定流向";
                }
                else if (hasNewAuto)
                {
                    autoValue = newAutoVal;
                    autoSourceHandle = newSourceHandle ?? string.Empty;

                    // 若与上版同源继承值完全等价，归类为低调灰色“直接继承无修改”
                    if (!string.IsNullOrEmpty(inheritedVal) &&
                        ValuesEquivalent(tag, inheritedVal, newAutoVal))
                    {
                        autoState = PipeAttributeFieldState.Inherited;
                        autoSummary = string.IsNullOrEmpty(prevBlockHandle)
                            ? "新版与上版同源数据一致（无修改）"
                            : $"新版与上版 ws 块 [{prevBlockHandle}] 一致（直接继承无修改）";
                        autoSourceHandle = !string.IsNullOrEmpty(newSourceHandle) ? newSourceHandle : prevBlockHandle;
                    }
                    else
                    {
                        autoState = PipeAttributeFieldState.AutoMatched;
                        autoUpdatedCount++;
                        autoSummary = !string.IsNullOrEmpty(inheritedVal) && !IsZeroOrEmpty(inheritedVal)
                            ? $"自动更新：上版 {inheritedVal} → 新版 {newAutoVal}（{newSourceDesc}）"
                            : $"新版自动匹配：{newAutoVal}（{newSourceDesc}）";
                    }
                }
                else if (!string.IsNullOrEmpty(inheritedVal) && !IsZeroOrEmpty(inheritedVal))
                {
                    autoValue = inheritedVal;
                    autoSourceHandle = prevBlockHandle;
                    autoState = PipeAttributeFieldState.Inherited;
                    autoSummary = string.IsNullOrEmpty(prevBlockHandle)
                        ? "直接继承自上版同源数据"
                        : $"直接继承自上版数据 ws 块 [{prevBlockHandle}]";
                }
                else if (isRequired)
                {
                    autoValue = string.Empty;
                    autoState = PipeAttributeFieldState.MissingOrConflict;
                    autoSummary = string.Equals(tag, "WIDTH", StringComparison.OrdinalIgnoreCase)
                        ? "未匹配到新版管径标注，且无符合条件的同源上版数据可继承"
                        : (string.Equals(tag, "LX", StringComparison.OrdinalIgnoreCase)
                            ? "未匹配到流向箭头，且无同源上版流向可继承"
                            : $"必填字段 {tag} 暂无自动匹配结果，请人工补填");
                }
                else
                {
                    autoValue = !string.IsNullOrEmpty(inheritedVal)
                        ? inheritedVal
                        : (string.Equals(tag, "SHAPE_TYPE", StringComparison.OrdinalIgnoreCase)
                            ? "LINE"
                            : (string.Equals(tag, "TYPE", StringComparison.OrdinalIgnoreCase) ? "1" : "0"));
                    autoState = PipeAttributeFieldState.DefaultPending;
                    autoSummary = $"未匹配到新版或上版有效值，已填默认占位值（{PipeAttributeSchemaReader.FormatForUiDisplay(tag, autoValue)}）待补全";
                }

                // 保存自动推荐快照，支持后续一键“恢复该字段为自动匹配值”
                field.OriginalAutoValue = autoValue;
                field.OriginalAutoState = autoState;
                field.PreviousValue = previousValueForDiff;

                // 应用最终展示值（优先级：会话手工编辑 > 图纸属性块已持久化人工编辑 > 自动推荐值）
                if (manualOverrides != null && manualOverrides.TryGetValue(tag, out string manualVal))
                {
                    field.Value = PipeAttributeSchemaReader.NormalizeToStoredCode(tag, manualVal);
                    field.IsManuallyEdited = true;
                    field.SourceHandle = autoSourceHandle;
                    string dispAuto = string.IsNullOrEmpty(autoValue) ? "空" : PipeAttributeSchemaReader.FormatForUiDisplay(tag, autoValue);
                    string autoLabel = autoState == PipeAttributeFieldState.AutoMatched && !string.IsNullOrEmpty(autoValue)
                        ? $"原自动识别值：{dispAuto}"
                        : $"原自动值：{dispAuto}";
                    if (isRequired && IsMissingRequiredValue(tag, field.Value))
                    {
                        field.State = PipeAttributeFieldState.MissingOrConflict;
                        field.SourceSummary = string.IsNullOrEmpty(autoValue)
                            ? "人工已清空该必填项，请补充有效值"
                            : $"人工已清空该必填项（{autoLabel}），请补充有效值";
                    }
                    else
                    {
                        field.State = PipeAttributeFieldState.ManuallyEdited;
                        string dispCur = PipeAttributeSchemaReader.FormatForUiDisplay(tag, field.Value);
                        field.SourceSummary = $"人工编辑值：\"{dispCur}\"（{autoLabel}）";
                    }
                    manualCount++;
                }
                else if (persistedManualTags != null &&
                         persistedManualTags.Contains(tag) &&
                         existingBlockVals != null &&
                         existingBlockVals.TryGetValue(tag, out string persistedManualVal))
                {
                    field.Value = PipeAttributeSchemaReader.NormalizeToStoredCode(tag, persistedManualVal);
                    field.IsManuallyEdited = true;
                    field.SourceHandle = !string.IsNullOrEmpty(autoSourceHandle)
                        ? autoSourceHandle
                        : (rec.BlockHandle ?? string.Empty);
                    string dispAuto = string.IsNullOrEmpty(autoValue) ? "空" : PipeAttributeSchemaReader.FormatForUiDisplay(tag, autoValue);
                    string autoLabel = autoState == PipeAttributeFieldState.AutoMatched && !string.IsNullOrEmpty(autoValue)
                        ? $"原自动识别值：{dispAuto}"
                        : $"原自动值：{dispAuto}";
                    if (isRequired && IsMissingRequiredValue(tag, field.Value))
                    {
                        field.State = PipeAttributeFieldState.MissingOrConflict;
                        field.SourceSummary = $"图纸属性块 [{rec.BlockHandle}] 该人工编辑必填项为空（{autoLabel}），请补充有效值";
                    }
                    else
                    {
                        field.State = PipeAttributeFieldState.ManuallyEdited;
                        string dispCur = PipeAttributeSchemaReader.FormatForUiDisplay(tag, field.Value);
                        field.SourceSummary = $"人工编辑值：\"{dispCur}\"（已保存至属性块 [{rec.BlockHandle}]，{autoLabel}）";
                    }
                    manualCount++;
                }
                else
                {
                    field.Value = autoValue;
                    field.State = autoState;
                    field.SourceHandle = autoSourceHandle;
                    field.SourceSummary = autoSummary;
                    field.IsManuallyEdited = false;
                }

                if (field.State == PipeAttributeFieldState.MissingOrConflict)
                {
                    missingRequiredTags.Add(tag);
                }

                if (existingBlockVals != null &&
                    existingBlockVals.TryGetValue(tag, out string blkVal) &&
                    !ValuesEquivalent(tag, blkVal, field.Value))
                {
                    diffFromBlockCount++;
                }
            }

            // 聚合三态树节点分类（待核查 / 待更新 / 已更新）
            if (missingRequiredTags.Count > 0)
            {
                rec.GroupState = PipeAttributeGroupState.PendingCheck;
                if (hasUpstreamTextConflict && missingRequiredTags.Contains("WIDTH", StringComparer.OrdinalIgnoreCase))
                {
                    rec.SummarySuffix = upstreamConflict.Contains("不规范")
                        ? "标注不规范"
                        : "标注重叠待决";
                }
                else if (planInfo != null && planInfo.HasFlowArrowConflict && missingRequiredTags.Contains("LX", StringComparer.OrdinalIgnoreCase))
                {
                    rec.SummarySuffix = "多箭头冲突";
                }
                else
                {
                    rec.SummarySuffix = missingRequiredTags.Count == 1
                        ? $"缺{missingRequiredTags[0]}"
                        : $"缺{missingRequiredTags[0]}等{missingRequiredTags.Count}项";
                }
            }
            else if (!rec.HasBoundBlock)
            {
                rec.GroupState = PipeAttributeGroupState.PendingUpdate;
                if (manualCount > 0)
                    rec.SummarySuffix = $"已改{manualCount}项";
                else if (autoUpdatedCount > 0)
                    rec.SummarySuffix = $"更新{autoUpdatedCount}项";
                else
                    rec.SummarySuffix = "仅继承";
            }
            else if (diffFromBlockCount > 0)
            {
                rec.GroupState = PipeAttributeGroupState.PendingUpdate;
                rec.SummarySuffix = $"差异{diffFromBlockCount}项";
            }
            else
            {
                rec.GroupState = PipeAttributeGroupState.Updated;
                rec.SummarySuffix = $"块[{rec.BlockHandle}]";
            }
        }

        private static bool TryResolveNewVersionAutoValue(
            string tag,
            PipeAttributeRecord rec,
            EnrichedPlanPipeInfo planInfo,
            Dictionary<string, string> ruleUpdates,
            string inheritedVal,
            MaintenanceRuleSettings maintSettings,
            bool hasUpstreamTextConflict,
            out string value,
            out string sourceHandle,
            out string sourceDesc)
        {
            value = string.Empty;
            sourceHandle = string.Empty;
            sourceDesc = string.Empty;

            string upper = tag.ToUpperInvariant();

            // 0. 流向（LX）优先采用 CHKFLOW 匹配箭头按四象限判定的结果，保留箭头句柄与角度溯源；
            // 若存在一管多箭头冲突，直接中止自动判定交由待核查处理。
            if (string.Equals(upper, "LX", StringComparison.Ordinal))
            {
                if (planInfo != null && planInfo.HasFlowArrowConflict)
                {
                    return false;
                }
                if (planInfo != null && !string.IsNullOrWhiteSpace(planInfo.FlowDirectionCode))
                {
                    value = PipeAttributeSchemaReader.NormalizeToStoredCode("LX", planInfo.FlowDirectionCode);
                    sourceHandle = planInfo.MatchedArrowHandle ?? string.Empty;
                    string uiLabel = PipeAttributeSchemaReader.FormatForUiDisplay("LX", value);
                    string angleText = planInfo.MatchedArrowAngle.HasValue
                        ? $"{planInfo.MatchedArrowAngle.Value:0.#}° → {uiLabel}"
                        : uiLabel;
                    string reverseHint = planInfo.IsFlowDirectionConsistent == false ? "，管线几何反向待核查" : string.Empty;
                    sourceDesc = string.IsNullOrWhiteSpace(sourceHandle)
                        ? $"来源：流向箭头自动识别（{angleText}{reverseHint}）"
                        : $"来源：流向箭头 [{sourceHandle}]（{angleText}{reverseHint}）";
                    return true;
                }
            }

            // 1. 优先采纳 CHKRULE 推导出的明确字段值（GHZT / SJLY / YWIDTH / YHEITH / WIDTH）
            if (ruleUpdates != null &&
                ruleUpdates.TryGetValue(tag, out string ruleVal) &&
                !string.IsNullOrWhiteSpace(ruleVal))
            {
                value = ruleVal.Trim();
                sourceDesc = "来源：CHKRULE 业务规则推导";
                return true;
            }

            switch (upper)
            {
                case "WIDTH":
                    if (!hasUpstreamTextConflict &&
                        planInfo?.TextDiameter.HasValue == true &&
                        planInfo.TextDiameter.Value > 0)
                    {
                        value = planInfo.TextDiameter.Value.ToString("0", CultureInfo.InvariantCulture);
                        sourceHandle = planInfo.MatchedTextHandle ?? string.Empty;
                        sourceDesc = string.IsNullOrWhiteSpace(planInfo.MatchedTextHandle)
                            ? $"来源：新版文字标注 \"{planInfo.RawLabelText}\""
                            : $"来源：新版文字标注 [{planInfo.MatchedTextHandle}] \"{planInfo.RawLabelText}\"";
                        return true;
                    }
                    if (!hasUpstreamTextConflict &&
                        planInfo != null &&
                        planInfo.CanExemptMissingPlanAnnotation &&
                        planInfo.InheritedDiameter.HasValue &&
                        planInfo.InheritedDiameter.Value > 0)
                    {
                        value = planInfo.InheritedDiameter.Value.ToString("0", CultureInfo.InvariantCulture);
                        sourceHandle = planInfo.HomologousPreviousBlockHandle ?? string.Empty;
                        sourceDesc = "来源：上版同源管径继承";
                        return true;
                    }
                    return false;

                case "PD":
                    if (!hasUpstreamTextConflict && planInfo?.TextSlope.HasValue == true)
                    {
                        value = planInfo.TextSlope.Value.ToString("0.##", CultureInfo.InvariantCulture);
                        sourceHandle = planInfo.MatchedTextHandle ?? string.Empty;
                        sourceDesc = $"来源：新版文字标注 [{planInfo.MatchedTextHandle}]";
                        return true;
                    }
                    return false;

                case "LEN":
                    if (!hasUpstreamTextConflict &&
                        planInfo?.TextLength.HasValue == true &&
                        planInfo.TextLength.Value > 0)
                    {
                        value = planInfo.TextLength.Value.ToString("0.##", CultureInfo.InvariantCulture);
                        sourceHandle = planInfo.MatchedTextHandle ?? string.Empty;
                        sourceDesc = $"来源：新版文字标注 [{planInfo.MatchedTextHandle}]";
                        return true;
                    }
                    if (rec.GeometryLengthMeters > 0)
                    {
                        value = rec.GeometryLengthMeters.ToString("0.00", CultureInfo.InvariantCulture);
                        sourceDesc = "来源：新版管线几何长度计算";
                        return true;
                    }
                    return false;

                case "LX":
                    return false;

                case "GHZT":
                {
                    var ghzt = maintSettings?.GhztValues ?? new GhztValueMapping();
                    string catId = planInfo?.ResolvedCategoryId ?? string.Empty;
                    if (string.Equals(catId, "PlanNew", StringComparison.OrdinalIgnoreCase))
                    {
                        value = ghzt.PlanNew;
                        sourceDesc = "来源：新版图层/颜色分类（规划新建）";
                        return true;
                    }
                    if (string.Equals(catId, "PlanExpand", StringComparison.OrdinalIgnoreCase))
                    {
                        value = ghzt.PlanExpand;
                        sourceDesc = "来源：新版图层/颜色分类（规划改建）";
                        return true;
                    }
                    if (string.Equals(catId, "Existing", StringComparison.OrdinalIgnoreCase))
                    {
                        value = !string.IsNullOrWhiteSpace(inheritedVal) ? inheritedVal : ghzt.PendingExisting;
                        sourceDesc = !string.IsNullOrWhiteSpace(inheritedVal)
                            ? "来源：上版同源规划状态继承"
                            : "来源：新版图层/颜色分类（现状管）";
                        return true;
                    }
                    return false;
                }

                case "SJLY":
                {
                    var sjly = maintSettings?.SjlyCodes ?? new SjlyCodeMapping();
                    if (planInfo != null && planInfo.HasHomologousPreviousMatch)
                    {
                        bool widthChanged = !hasUpstreamTextConflict &&
                                            planInfo.TextDiameter.HasValue &&
                                            planInfo.InheritedDiameter.HasValue &&
                                            Math.Abs(planInfo.TextDiameter.Value - planInfo.InheritedDiameter.Value) > 1.0;
                        value = widthChanged ? sjly.Adjusted : sjly.NoChange;
                        sourceDesc = widthChanged ? "来源：较上版管径有调整（代码 2）" : "来源：与上版同源无调整（代码 1）";
                        return true;
                    }
                    value = sjly.NewlyAdded;
                    sourceDesc = "来源：新版新增管段推导（代码 3）";
                    return true;
                }

                default:
                    return false;
            }
        }

        private static Dictionary<string, Dictionary<string, string>> CollectMaintenanceRecommendations(DocumentCheckSession session)
        {
            var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            if (session?.IssuesById == null)
                return result;

            foreach (CheckIssueItem issue in session.IssuesById.Values)
            {
                if (issue == null || string.IsNullOrWhiteSpace(issue.TargetHandle))
                    continue;

                if (!string.Equals(issue.RuleId, RouteCandidateMatcher.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
                    continue;

                var payload = issue.RulePayload as MaintenanceIssuePayload;
                var eval = payload?.Evaluation;
                var candidate = eval?.PrimaryRecommendation ?? eval?.Candidates?.FirstOrDefault();
                if (candidate?.Actions == null)
                    continue;

                var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var act in candidate.Actions)
                {
                    if (act?.AttributeUpdates == null)
                        continue;
                    foreach (var kv in act.AttributeUpdates)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                        {
                            merged[kv.Key.Trim()] = kv.Value.Trim();
                        }
                    }
                }

                if (merged.Count > 0)
                {
                    result[issue.TargetHandle.Trim()] = merged;
                }
            }

            return result;
        }

        private static Dictionary<string, string> CollectUpstreamConflictReasons(PipeDatasetContext ctx, DocumentCheckSession session)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (ctx?.LastPlanTextMatchSummary?.MatchByPipeId != null)
            {
                foreach (var item in ctx.LastPlanTextMatchSummary.MatchByPipeId.Values)
                {
                    if (item?.Pipe == null || string.IsNullOrWhiteSpace(item.Pipe.Handle))
                        continue;

                    if (item.Status == SpatialMatchStatus.OneToManyConflict)
                    {
                        map[item.Pipe.Handle] = item.Description ?? "存在一管多标冲突，需先指定唯一文字标注";
                    }
                }
            }

            return map;
        }

        private static bool IsRectangularBox(EnrichedPlanPipeInfo planInfo, Dictionary<string, string> existingBlockVals)
        {
            if (planInfo?.InheritedHeight.HasValue == true && planInfo.InheritedHeight.Value > 1e-3)
                return true;

            if (existingBlockVals != null &&
                existingBlockVals.TryGetValue("HEITH", out string hStr) &&
                double.TryParse(hStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double hVal) &&
                hVal > 1e-3)
                return true;

            return false;
        }

        private static bool ValuesEquivalent(string tag, string a, string b)
        {
            string sa = PipeAttributeSchemaReader.NormalizeToStoredCode(tag, a);
            string sb = PipeAttributeSchemaReader.NormalizeToStoredCode(tag, b);
            if (string.Equals(sa, sb, StringComparison.OrdinalIgnoreCase))
                return true;

            if (double.TryParse(sa, NumberStyles.Float, CultureInfo.InvariantCulture, out double da) &&
                double.TryParse(sb, NumberStyles.Float, CultureInfo.InvariantCulture, out double db))
            {
                double tol = string.Equals(tag, "LEN", StringComparison.OrdinalIgnoreCase) ? 0.5 : 0.01;
                return Math.Abs(da - db) <= tol;
            }

            return false;
        }

        private static bool IsZeroOrEmpty(string val)
        {
            if (string.IsNullOrWhiteSpace(val))
                return true;
            string t = val.Trim();
            return t == "0" || t == "0.0" || t == "0.00";
        }

        private static bool IsMissingRequiredValue(string tag, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return true;

            if (string.Equals(tag, "WIDTH", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(tag, "LEN", StringComparison.OrdinalIgnoreCase))
            {
                if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
                    return num <= 0;
            }

            return false;
        }
    }
}
