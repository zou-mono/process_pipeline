using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using process_pipeline.Core.Config;
using process_pipeline.Core.Maintenance.Domain;
using process_pipeline.Core.Maintenance.Rules;
using process_pipeline.Models;
using Database = Autodesk.AutoCAD.DatabaseServices.Database;

namespace process_pipeline.Core.Maintenance
{
    /// <summary>
    /// 单条动态维护规则执行结果回执与前后完整快照（贯穿 Commit 8.7 正向执行、Commit 8.8 双库 Undo/Redo 与 Commit 8.9 审计报表）。
    /// </summary>
    public class MaintenanceExecutionReceipt
    {
        public bool Succeeded { get; set; }
        public bool SkippedAsAlreadyExecuted { get; set; }
        public string ErrorCode { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;

        public string ReviewId { get; set; } = string.Empty;
        public string ExecutedCaseId { get; set; } = string.Empty;
        public string PlanResultCategory { get; set; } = string.Empty;
        public DateTime ExecutedAtUtc { get; set; } = DateTime.UtcNow;

        // A.dwg 快照
        public ObjectId PlanAPipeId { get; set; } = ObjectId.Null;
        public string PlanAHandle { get; set; } = string.Empty;
        public string PlanDwgPath { get; set; } = string.Empty;
        public double PlanALengthBefore { get; set; }
        public double PlanALengthAfter { get; set; }
        public string PlanABeforeLayer { get; set; } = string.Empty;
        public string PlanAAfterLayer { get; set; } = string.Empty;
        public bool HadPriorPlanARoleXData { get; set; }
        public SourceRoleRecord PriorPlanARoleRecord { get; set; }
        public string PriorPlanALinkXDataHandle { get; set; } = string.Empty;
        public ObjectId CreatedPlanABlockId { get; set; } = ObjectId.Null;
        public string CreatedPlanABlockHandle { get; set; } = string.Empty;
        public ObjectId CreatedPlanAGroupId { get; set; } = ObjectId.Null;
        public Point3d CreatedPlanABlockPosition { get; set; }
        public Dictionary<string, string> WrittenPlanAAttributes { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // B.dwg 快照
        public bool TouchedPreviousB { get; set; }
        public string PreviousDwgPath { get; set; } = string.Empty;
        public string PreviousBHandle { get; set; } = string.Empty;
        public string PreviousBBlockHandle { get; set; } = string.Empty;
        public string PreviousBBeforeLayer { get; set; } = string.Empty;
        public string PreviousBAfterLayer { get; set; } = string.Empty;
        public string PreviousBBlockBeforeLayer { get; set; } = string.Empty;
        public string PreviousBBlockAfterLayer { get; set; } = string.Empty;
        public Dictionary<string, string> PreviousBAttributesBefore { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> PreviousBAttributesAfter { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // C.dwg 只读核对记录
        public string SurveyCHandle { get; set; } = string.Empty;
        public string SurveyDwgPath { get; set; } = string.Empty;
    }

    /// <summary>
    /// A.dwg 与 B.dwg 双图实时正向事务执行器（Stage 8 Commit 8.7）。
    /// 
    /// 核心职责：
    /// 1. 在主图 A.dwg 实时执行：
    ///    - ACT-MOVE-A / ACT-IMPLEMENTED：将规划管线 A 移入四类 0{专业}-* 结果图层，保持原几何坐标与长度 100% 不变，
    ///      并向实体写入 PIPE_MAINT_ROLE XData 记录逻辑角色 A 与原始规划图层；
    ///    - ACT-NEW-ATTR：自动从上版模板 B.dwg 克隆专业块定义（如 "ws" 19 项字段），在 0{专业}-属性 图层创建唯一属性块，
    ///      写入中文 GHZT、数字代码 SJLY("1"/"2"/"3")、WIDTH、YWIDTH 等全部 19 项属性，并绑定 1:1 CAD Group + PIPE_CHECK_LINK XData；
    /// 2. 在上版图 B.dwg 实时写回（通过 <see cref="WorkbenchXrefManager.ExecuteWithUnloadedXref"/> 卸载写回并自动重载 Xref）：
    ///    - ACT-UPDATE-B：按原属性块 Handle 更新 WIDTH 与 SJLY（"1" 或 "2"），保持原几何与图层不变；
    ///    - ACT-MARK-PENDING（CASE-07）：将旧 B 管线移入 0{专业}-待补测现状管，原 ws 块保留原 WIDTH 不静默覆盖；
    ///    - ACT-MARK-DELETE（CASE-08）：将旧 B 管线连同其原 ws 属性块一并移入 0{专业}-已入库管线删除（严禁物理删图 Erase）；
    /// 3. 勘测数据 C 全程严格只读不变（覆盖 T18），操作系统只读 B.dwg 前置拦截返回 E004。
    /// </summary>
    public class CadMaintenanceExecutor
    {
        public const string ErrorTransactionFailed = "E006";

        private readonly MaintenanceRuleSettings _settings;
        private readonly IAttributeLinkAdapter _linkAdapter;
        private readonly WorkbenchXrefManager _xrefManager;

        public CadMaintenanceExecutor(
            MaintenanceRuleSettings settings = null,
            IAttributeLinkAdapter linkAdapter = null,
            WorkbenchXrefManager xrefManager = null)
        {
            _settings = settings ?? CadConfig.Maintenance ?? new MaintenanceRuleSettings();
            _linkAdapter = linkAdapter ?? new CadAttributeLinkAdapter();
            _xrefManager = xrefManager ?? new WorkbenchXrefManager();
        }

        /// <summary>
        /// 执行核查面板单行问题项已确认的动态维护方案，并同步将行状态更新为已修复（Resolved）。
        /// </summary>
        public MaintenanceExecutionReceipt ExecuteIssueItem(
            Database planDb,
            CheckIssueItem issueItem,
            Database explicitPreviousDb = null,
            SourceRoleRegistry roleRegistry = null)
        {
            if (planDb == null)
                throw new ArgumentNullException(nameof(planDb));
            if (issueItem == null || !(issueItem.RulePayload is MaintenanceIssuePayload payload))
            {
                return FailReceipt(ErrorTransactionFailed, "目标核查项缺少动态维护载荷 MaintenanceIssuePayload。");
            }

            ReviewCaseCandidate candidate = payload.ResolveSelectedCandidate();
            if (candidate == null)
            {
                return FailReceipt(
                    !string.IsNullOrWhiteSpace(payload.Evaluation?.ErrorCode)
                        ? payload.Evaluation.ErrorCode
                        : MaintenanceRuleEngine.ErrorRuleConflictOrUncovered,
                    "当前记录尚未确定唯一可执行规则方案，请先完成人工配对确认或选定方案。");
            }

            MaintenanceExecutionReceipt receipt = ExecuteCandidate(
                planDb,
                payload.MatchContext,
                candidate,
                previousDwgPath: payload.PreviousDwgPath,
                explicitPreviousDb: explicitPreviousDb,
                specialtyCode: payload.SpecialtyCode,
                roleRegistry: roleRegistry,
                surveyDwgPath: payload.SurveyDwgPath);

            if (receipt.Succeeded && !receipt.SkippedAsAlreadyExecuted)
            {
                issueItem.Status = IssueReviewStatus.Resolved;
                issueItem.LayerName = receipt.PlanAAfterLayer;
                issueItem.Remark = $"[已执行 {candidate.CaseId}->{candidate.PlanResultCategory}] {issueItem.Description}";
                if (!receipt.CreatedPlanABlockId.IsNull && !issueItem.RelatedObjectIds.Contains(receipt.CreatedPlanABlockId))
                {
                    issueItem.RelatedObjectIds.Add(receipt.CreatedPlanABlockId);
                }
            }

            return receipt;
        }

        /// <summary>
        /// 核心正向事务执行入口：原子协调 B.dwg 写回与主图 A.dwg 修改。
        /// </summary>
        public MaintenanceExecutionReceipt ExecuteCandidate(
            Database planDb,
            RouteMatchContext context,
            ReviewCaseCandidate candidate,
            string previousDwgPath = null,
            Database explicitPreviousDb = null,
            string specialtyCode = null,
            SourceRoleRegistry roleRegistry = null,
            string surveyDwgPath = null)
        {
            if (planDb == null)
                throw new ArgumentNullException(nameof(planDb));
            if (context?.PlanA == null)
                return FailReceipt(ErrorTransactionFailed, "规划管线上下文 PlanA 为空。");
            if (candidate == null || candidate.Actions == null || candidate.Actions.Count == 0)
                return FailReceipt(ErrorTransactionFailed, "待执行的规则动作列表为空。");

            SpecialtyMaintenanceProfile profile = _settings.GetSpecialtyProfile(specialtyCode);
            PipeFeature planA = context.PlanA;

            // 1. 绝不允许任何动作触碰勘测数据 C（防御性红线保护，覆盖 T18）
            if (candidate.Actions.Any(a => a.TargetRole == PipeSourceRole.SurveyC))
            {
                return FailReceipt(ErrorTransactionFailed, "安全红线拦截：严禁对只读勘测数据(C)执行任何写入动作。");
            }

            // 2. 在主图 A.dwg 中定位目标规划管线 ObjectId 并验证存在性
            ObjectId planPipeId = TryResolveObjectIdByHandle(planDb, planA.Handle);
            if (planPipeId.IsNull || !planPipeId.IsValid || planPipeId.IsErased)
            {
                return FailReceipt(ErrorTransactionFailed, $"主图 A.dwg 中未找到句柄为 [{planA.Handle}] 的有效管线实体。");
            }

            string resolvedPrevPath = !string.IsNullOrWhiteSpace(previousDwgPath)
                ? previousDwgPath
                : (context.MatchedB?.SourceDwgPath ?? string.Empty);

            var bActions = candidate.Actions.Where(a => a.TargetRole == PipeSourceRole.PreviousB).ToList();
            var aActions = candidate.Actions.Where(a => a.TargetRole == PipeSourceRole.PlanA).ToList();

            // 3. 若涉及修改 B.dwg 且走外部文件模式，前置检查文件存在性与只读标志（E004）
            if (bActions.Count > 0 && explicitPreviousDb == null)
            {
                if (string.IsNullOrWhiteSpace(resolvedPrevPath) || !File.Exists(resolvedPrevPath))
                {
                    return FailReceipt(ErrorTransactionFailed, $"需同步修改上版 B[{context.MatchedB?.Handle}]，但未找到有效的上版 DWG 文件路径。");
                }

                FileAttributes fileAttr = File.GetAttributes(resolvedPrevPath);
                if ((fileAttr & FileAttributes.ReadOnly) == FileAttributes.ReadOnly)
                {
                    return FailReceipt(
                        MaintenanceRuleEngine.ErrorReadOnlyTarget,
                        $"[{MaintenanceRuleEngine.ErrorReadOnlyTarget}] 上版数据文件处于操作系统只读状态，已拦截写入：{resolvedPrevPath}");
                }
            }

            var receipt = new MaintenanceExecutionReceipt
            {
                ReviewId = context.ReviewId,
                ExecutedCaseId = candidate.CaseId,
                PlanResultCategory = candidate.PlanResultCategory,
                PlanAPipeId = planPipeId,
                PlanAHandle = planA.Handle,
                PlanDwgPath = SafeGetDbPath(planDb),
                PreviousDwgPath = resolvedPrevPath,
                SurveyCHandle = context.MatchedC?.Handle ?? string.Empty,
                SurveyDwgPath = surveyDwgPath ?? context.MatchedC?.SourceDwgPath ?? string.Empty
            };

            // 4. 若需要在 A.dwg 中新建专业属性块，确保模板块定义（如 "ws"）与标准图层已就绪
            bool needsNewPlanBlock = aActions.Any(a => a.Kind == MaintenanceActionKind.CreatePlanAAttributeBlock);
            EnsurePlanTemplateAndLayersReady(planDb, explicitPreviousDb, resolvedPrevPath, profile, needsNewPlanBlock);

            // 5. 先执行上版图 B.dwg 修改（若 B 修改抛异常，主图 A 尚未改动，天然保持零半成品）
            if (bActions.Count > 0)
            {
                PipeFeature targetB = context.MatchedB;
                if (targetB == null)
                {
                    return FailReceipt(ErrorTransactionFailed, "规则动作要求修改上版 B，但上下文中 MatchedB 为空。");
                }

                try
                {
                    if (explicitPreviousDb != null)
                    {
                        Database prevWork = HostApplicationServices.WorkingDatabase;
                        try
                        {
                            HostApplicationServices.WorkingDatabase = explicitPreviousDb;
                            ApplyActionsToPreviousDb(explicitPreviousDb, targetB, bActions, profile, receipt);
                        }
                        finally
                        {
                            if (prevWork != null)
                                HostApplicationServices.WorkingDatabase = prevWork;
                        }
                    }
                    else
                    {
                        _xrefManager.ExecuteWithUnloadedXref(planDb, resolvedPrevPath, sideDbB =>
                        {
                            ApplyActionsToPreviousDb(sideDbB, targetB, bActions, profile, receipt);
                        });
                    }
                }
                catch (UnauthorizedAccessException ex)
                {
                    return FailReceipt(MaintenanceRuleEngine.ErrorReadOnlyTarget, ex.Message);
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("E003"))
                {
                    return FailReceipt(MaintenanceRuleEngine.ErrorInvalidPreviousBlock, ex.Message);
                }
                catch (Exception ex)
                {
                    return FailReceipt(ErrorTransactionFailed, $"写回上版 B.dwg 失败：{ex.Message}");
                }
            }

            // 6. 执行主图 A.dwg 动作（移动结果图层、记录角色血缘 XData、按需新建并绑定 ws 属性块）
            try
            {
                ApplyActionsToPlanDb(planDb, planPipeId, planA, aActions, profile, roleRegistry, receipt);
            }
            catch (Exception ex)
            {
                return FailReceipt(ErrorTransactionFailed, $"更新主图 A.dwg 失败：{ex.Message}");
            }

            receipt.Succeeded = true;
            receipt.ExecutedAtUtc = DateTime.UtcNow;
            receipt.Message = $"成功执行 {candidate.CaseId}（{candidate.CaseTitle}）";
            return receipt;
        }

        private void EnsurePlanTemplateAndLayersReady(
            Database planDb,
            Database explicitPrevDb,
            string prevDwgPath,
            SpecialtyMaintenanceProfile profile,
            bool needsBlockDef)
        {
            bool hasBlock = CadAttributeLinkAdapter.HasBlockDefinition(planDb, profile.AttributeBlockName);
            if (!needsBlockDef && hasBlock)
            {
                _linkAdapter.EnsureSpecialtyTemplateReady(planDb, null, profile);
                return;
            }

            if (explicitPrevDb != null)
            {
                _linkAdapter.EnsureSpecialtyTemplateReady(planDb, explicitPrevDb, profile);
                return;
            }

            if (!hasBlock && !string.IsNullOrWhiteSpace(prevDwgPath) && File.Exists(prevDwgPath))
            {
                using (var tplDb = new Database(false, true))
                {
                    tplDb.ReadDwgFile(Path.GetFullPath(prevDwgPath), FileOpenMode.OpenForReadAndAllShare, true, "");
                    tplDb.CloseInput(true);
                    _linkAdapter.EnsureSpecialtyTemplateReady(planDb, tplDb, profile);
                }
                return;
            }

            _linkAdapter.EnsureSpecialtyTemplateReady(planDb, null, profile);
        }

        private void ApplyActionsToPreviousDb(
            Database prevDb,
            PipeFeature targetB,
            IList<MaintenanceActionItem> bActions,
            SpecialtyMaintenanceProfile profile,
            MaintenanceExecutionReceipt receipt)
        {
            ObjectId bPipeId = TryResolveObjectIdByHandle(prevDb, targetB.Handle);
            if (bPipeId.IsNull || !bPipeId.IsValid || bPipeId.IsErased)
            {
                throw new InvalidOperationException($"上版 B.dwg 中未找到管线实体 [{targetB.Handle}]。");
            }

            string blockHandle = targetB.AttributeBlockHandle;
            ObjectId bBlockId = TryResolveObjectIdByHandle(prevDb, blockHandle);
            if (bBlockId.IsNull || !bBlockId.IsValid || bBlockId.IsErased)
            {
                AttributeLinkResolution resolved = _linkAdapter.ResolveSinglePipeLink(
                    prevDb,
                    targetB.Handle,
                    profile.PreviousPipeLayers,
                    new[] { profile.AttributeLayer });
                if (!resolved.IsValidUniqueLink || resolved.BlockId.IsNull)
                {
                    throw new InvalidOperationException($"[E003] 上版管线 B[{targetB.Handle}] 缺失唯一有效的关联属性块。");
                }
                bBlockId = resolved.BlockId;
                blockHandle = resolved.BlockHandle;
            }

            using (Transaction tr = prevDb.TransactionManager.StartTransaction())
            {
                LayerTable lt = (LayerTable)tr.GetObject(prevDb.LayerTableId, OpenMode.ForRead);
                Entity bPipeEnt = (Entity)tr.GetObject(bPipeId, OpenMode.ForWrite);
                BlockReference bBlockRef = tr.GetObject(bBlockId, OpenMode.ForWrite) as BlockReference;
                if (bBlockRef == null)
                {
                    throw new InvalidOperationException($"[E003] 句柄 [{blockHandle}] 不是有效的属性块参照。");
                }

                receipt.TouchedPreviousB = true;
                receipt.PreviousBHandle = targetB.Handle;
                receipt.PreviousBBlockHandle = blockHandle;
                receipt.PreviousBBeforeLayer = bPipeEnt.Layer;
                receipt.PreviousBAfterLayer = bPipeEnt.Layer;
                receipt.PreviousBBlockBeforeLayer = bBlockRef.Layer;
                receipt.PreviousBBlockAfterLayer = bBlockRef.Layer;
                receipt.PreviousBAttributesBefore = ReadBlockAttributesSnapshot(tr, bBlockRef);

                foreach (MaintenanceActionItem act in bActions)
                {
                    switch (act.Kind)
                    {
                        case MaintenanceActionKind.UpdatePreviousBAttributeBlock:
                            UpdateBlockAttributesInTransaction(tr, bBlockRef, act.AttributeUpdates);
                            break;

                        case MaintenanceActionKind.MovePreviousBToPendingSurvey:
                        {
                            // CASE-07：旧 B 管线转入 0污水-待补测现状管，原 ws 块保留在属性图层且保留原 WIDTH 不覆盖
                            string pendingLayer = !string.IsNullOrWhiteSpace(act.TargetLayer)
                                ? act.TargetLayer.Trim()
                                : profile.PreviousPendingSurveyLayer;
                            ObjectId pendingLayerId = EnsureLayerExists(lt, tr, pendingLayer, 4);
                            bPipeEnt.LayerId = pendingLayerId;
                            receipt.PreviousBAfterLayer = pendingLayer;
                            break;
                        }

                        case MaintenanceActionKind.MovePreviousBToDeletedMark:
                        {
                            // CASE-08：旧 B 管线与原 ws 属性块同步转入 0污水-已入库管线删除（严禁物理删除 Erase！）
                            string deletedLayer = !string.IsNullOrWhiteSpace(act.TargetLayer)
                                ? act.TargetLayer.Trim()
                                : profile.PreviousDeletedMarkLayer;
                            ObjectId deletedLayerId = EnsureLayerExists(lt, tr, deletedLayer, 8);
                            bPipeEnt.LayerId = deletedLayerId;
                            bBlockRef.LayerId = deletedLayerId;
                            receipt.PreviousBAfterLayer = deletedLayer;
                            receipt.PreviousBBlockAfterLayer = deletedLayer;
                            break;
                        }
                    }
                }

                receipt.PreviousBAttributesAfter = ReadBlockAttributesSnapshot(tr, bBlockRef);
                tr.Commit();
            }
        }

        private void ApplyActionsToPlanDb(
            Database planDb,
            ObjectId planPipeId,
            PipeFeature planA,
            IList<MaintenanceActionItem> aActions,
            SpecialtyMaintenanceProfile profile,
            SourceRoleRegistry roleRegistry,
            MaintenanceExecutionReceipt receipt)
        {
            Database prevWorking = HostApplicationServices.WorkingDatabase;
            try
            {
                HostApplicationServices.WorkingDatabase = planDb;

                Point3d insertPt = Point3d.Origin;
                MaintenanceActionItem createBlockAct = null;

                // 阶段 1：移动规划管线 A 至目标结果图层并写入 PIPE_MAINT_ROLE XData（严禁改变几何坐标与长度）
                using (Transaction tr = planDb.TransactionManager.StartTransaction())
                {
                    LayerTable lt = (LayerTable)tr.GetObject(planDb.LayerTableId, OpenMode.ForRead);
                    Entity planEnt = (Entity)tr.GetObject(planPipeId, OpenMode.ForWrite);

                    receipt.PlanABeforeLayer = planEnt.Layer ?? string.Empty;
                    receipt.PlanAAfterLayer = receipt.PlanABeforeLayer;
                    receipt.PlanALengthBefore = GetEntityCurveLength(planEnt);
                    receipt.PriorPlanARoleRecord = SourceRoleRegistry.ReadRoleFromXData(planEnt);
                    receipt.HadPriorPlanARoleXData = receipt.PriorPlanARoleRecord != null;
                    receipt.PriorPlanALinkXDataHandle = Geometry.PipeSpatialMatcher.ReadLinkedHandleFromXData(planEnt) ?? string.Empty;
                    insertPt = ComputeRepresentativeInsertPoint(planEnt);

                    foreach (MaintenanceActionItem act in aActions)
                    {
                        if (act.Kind == MaintenanceActionKind.MovePlanAToResultLayer ||
                            act.Kind == MaintenanceActionKind.MarkPlanAImplemented)
                        {
                            string targetLayer = !string.IsNullOrWhiteSpace(act.TargetLayer)
                                ? act.TargetLayer.Trim()
                                : profile.ResultNoChangeLayer;
                            ObjectId targetLayerId = EnsureLayerExists(lt, tr, targetLayer, 7);
                            planEnt.LayerId = targetLayerId;
                            planEnt.RecordGraphicsModified(true);
                            receipt.PlanAAfterLayer = targetLayer;
                        }
                        else if (act.Kind == MaintenanceActionKind.CreatePlanAAttributeBlock)
                        {
                            createBlockAct = act;
                        }
                    }

                    string origLayer = receipt.PriorPlanARoleRecord != null && !string.IsNullOrWhiteSpace(receipt.PriorPlanARoleRecord.OriginalLayerName)
                        ? receipt.PriorPlanARoleRecord.OriginalLayerName
                        : receipt.PlanABeforeLayer;

                    if (roleRegistry != null)
                    {
                        roleRegistry.RegisterRole(
                            planDb,
                            planA.Handle,
                            PipeSourceRole.PlanA,
                            pipeId: planA.PipeId,
                            sourceDwgPath: receipt.PlanDwgPath,
                            sourcePipeHandle: planA.Handle,
                            originalLayerName: origLayer,
                            writeTr: tr,
                            writableEntity: planEnt);
                    }
                    else
                    {
                        SourceRoleRegistry.WriteRoleToXData(planDb, tr, planEnt, new SourceRoleRecord
                        {
                            Role = PipeSourceRole.PlanA,
                            PipeId = !string.IsNullOrWhiteSpace(planA.PipeId) ? planA.PipeId : $"A_{planA.Handle}",
                            LocalHandle = planA.Handle,
                            SourceDwgPath = receipt.PlanDwgPath,
                            SourcePipeHandle = planA.Handle,
                            OriginalLayerName = origLayer
                        });
                    }

                    receipt.PlanALengthAfter = GetEntityCurveLength(planEnt);
                    tr.Commit();
                }

                // 阶段 2：按需在 A.dwg 的 0污水-属性 图层创建唯一 ws 属性块并建立 1:1 Group + PIPE_CHECK_LINK XData 绑定
                if (createBlockAct != null)
                {
                    var cleanAttrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (createBlockAct.AttributeUpdates != null)
                    {
                        foreach (var kvp in createBlockAct.AttributeUpdates)
                        {
                            if (!string.IsNullOrWhiteSpace(kvp.Key) && !kvp.Key.StartsWith("_", StringComparison.Ordinal))
                            {
                                cleanAttrs[kvp.Key.Trim()] = kvp.Value ?? "0";
                            }
                        }
                    }

                    ObjectId newBlockId = _linkAdapter.CreateAndBindAttributeBlock(
                        planDb,
                        planPipeId,
                        profile,
                        insertPt,
                        cleanAttrs,
                        out ObjectId newGroupId);

                    receipt.CreatedPlanABlockId = newBlockId;
                    receipt.CreatedPlanABlockHandle = !newBlockId.IsNull && newBlockId.IsValid ? newBlockId.Handle.ToString() : string.Empty;
                    receipt.CreatedPlanAGroupId = newGroupId;
                    receipt.CreatedPlanABlockPosition = insertPt;
                    receipt.WrittenPlanAAttributes = cleanAttrs;
                }
            }
            finally
            {
                if (prevWorking != null)
                {
                    HostApplicationServices.WorkingDatabase = prevWorking;
                }
            }
        }

        public static ObjectId TryResolveObjectIdByHandle(Database db, string hexHandle)
        {
            if (db == null || string.IsNullOrWhiteSpace(hexHandle))
                return ObjectId.Null;

            try
            {
                string clean = hexHandle.Trim();
                int commaIdx = clean.IndexOf(',');
                if (commaIdx > 0)
                    clean = clean.Substring(0, commaIdx).Trim();

                long val = Convert.ToInt64(clean, 16);
                if (db.TryGetObjectId(new Handle(val), out ObjectId oid))
                {
                    return oid;
                }
            }
            catch
            {
                // Ignore invalid hex
            }
            return ObjectId.Null;
        }

        internal static Dictionary<string, string> ReadBlockAttributesSnapshot(Transaction tr, BlockReference br)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (tr == null || br?.AttributeCollection == null)
                return dict;

            foreach (ObjectId attId in br.AttributeCollection)
            {
                if (attId.IsNull || attId.IsErased) continue;
                if (tr.GetObject(attId, OpenMode.ForRead, false) is AttributeReference attRef &&
                    !string.IsNullOrWhiteSpace(attRef.Tag))
                {
                    dict[attRef.Tag.Trim()] = attRef.TextString ?? string.Empty;
                }
            }
            return dict;
        }

        internal static void UpdateBlockAttributesInTransaction(
            Transaction tr,
            BlockReference br,
            IDictionary<string, string> updates)
        {
            if (tr == null || br?.AttributeCollection == null || updates == null || updates.Count == 0)
                return;

            foreach (ObjectId attId in br.AttributeCollection)
            {
                if (attId.IsNull || attId.IsErased) continue;
                if (tr.GetObject(attId, OpenMode.ForRead, false) is AttributeReference attRef &&
                    !string.IsNullOrWhiteSpace(attRef.Tag))
                {
                    string tag = attRef.Tag.Trim();
                    if (!tag.StartsWith("_", StringComparison.Ordinal) &&
                        updates.TryGetValue(tag, out string newVal) &&
                        newVal != null)
                    {
                        attRef.UpgradeOpen();
                        attRef.TextString = newVal;
                    }
                }
            }
        }

        internal static ObjectId EnsureLayerExists(LayerTable lt, Transaction tr, string layerName, short defaultAci)
        {
            if (lt.Has(layerName))
                return lt[layerName];

            if (!lt.IsWriteEnabled)
                lt.UpgradeOpen();

            var ltr = new LayerTableRecord
            {
                Name = layerName,
                Color = Color.FromColorIndex(ColorMethod.ByAci, defaultAci)
            };
            ObjectId id = lt.Add(ltr);
            tr.AddNewlyCreatedDBObject(ltr, true);
            return id;
        }

        private static double GetEntityCurveLength(Entity ent)
        {
            if (ent is Polyline pl)
                return pl.Length;
            if (ent is Line ln)
                return ln.Length;
            if (ent is Curve cv)
            {
                try
                {
                    return cv.GetDistanceAtParameter(cv.EndParam) - cv.GetDistanceAtParameter(cv.StartParam);
                }
                catch
                {
                    return 0.0;
                }
            }
            return 0.0;
        }

        private static Point3d ComputeRepresentativeInsertPoint(Entity ent)
        {
            try
            {
                if (ent is Curve cv)
                {
                    double totalDist = cv.GetDistanceAtParameter(cv.EndParam) - cv.GetDistanceAtParameter(cv.StartParam);
                    if (totalDist > 1e-4)
                    {
                        return cv.GetPointAtDist(totalDist * 0.5);
                    }
                }
                Extents3d ext = ent.GeometricExtents;
                return new Point3d(
                    (ext.MinPoint.X + ext.MaxPoint.X) * 0.5,
                    (ext.MinPoint.Y + ext.MaxPoint.Y) * 0.5,
                    0.0);
            }
            catch
            {
                return Point3d.Origin;
            }
        }

        private static string SafeGetDbPath(Database db)
        {
            if (db == null)
                return string.Empty;
            try
            {
                return db.Filename ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static MaintenanceExecutionReceipt FailReceipt(string errorCode, string message)
        {
            return new MaintenanceExecutionReceipt
            {
                Succeeded = false,
                ErrorCode = errorCode ?? ErrorTransactionFailed,
                Message = message ?? string.Empty
            };
        }
    }
}
