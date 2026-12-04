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
        public Point3d PlanARepresentativePoint { get; set; }
        public string ClaimedPreviousBHandle { get; set; } = string.Empty;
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
        private readonly Dictionary<string, MaintenanceExecutionReceipt> _executedByReviewId =
            new Dictionary<string, MaintenanceExecutionReceipt>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 仅供自动化测试（如验收用例 T14）注入主图写阶段模拟异常，以验证 B.dwg + A.dwg 跨库原子回滚。
        /// </summary>
        public Func<string, Exception> SimulatedPlanWriteFaultInjector { get; set; }

        /// <summary>
        /// 是否启用执行前实体状态乐观锁核验（默认 true；检测核查后图元被外部删改篡改并返回 E006）。
        /// </summary>
        public bool EnableOptimisticLockCheck { get; set; } = true;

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
        /// 判断指定 ReviewId 在当前执行器会话中是否已成功执行且尚未撤销（T15 幂等查询）。
        /// </summary>
        public bool IsReviewExecuted(string reviewId)
        {
            return !string.IsNullOrWhiteSpace(reviewId) && _executedByReviewId.ContainsKey(reviewId.Trim());
        }

        /// <summary>
        /// 清空幂等执行记录表（如重新启动新一轮全量核查时调用）。
        /// </summary>
        public void ClearExecutedRegistry()
        {
            _executedByReviewId.Clear();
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

            // 0. 幂等防重保护（覆盖验收用例 T15）：同一 ReviewId 已执行未撤销时直接安全返回，严禁重复建块或二次改写 B
            if (!string.IsNullOrWhiteSpace(context.ReviewId) &&
                _executedByReviewId.TryGetValue(context.ReviewId.Trim(), out MaintenanceExecutionReceipt prevReceipt) &&
                prevReceipt != null &&
                prevReceipt.Succeeded)
            {
                return new MaintenanceExecutionReceipt
                {
                    Succeeded = true,
                    SkippedAsAlreadyExecuted = true,
                    ReviewId = prevReceipt.ReviewId,
                    ExecutedCaseId = prevReceipt.ExecutedCaseId,
                    PlanResultCategory = prevReceipt.PlanResultCategory,
                    PlanAPipeId = prevReceipt.PlanAPipeId,
                    PlanAHandle = prevReceipt.PlanAHandle,
                    PlanAAfterLayer = prevReceipt.PlanAAfterLayer,
                    CreatedPlanABlockId = prevReceipt.CreatedPlanABlockId,
                    CreatedPlanABlockHandle = prevReceipt.CreatedPlanABlockHandle,
                    CreatedPlanAGroupId = prevReceipt.CreatedPlanAGroupId,
                    Message = $"记录 [{context.ReviewId}] 已执行完成，幂等跳过重复操作。"
                };
            }

            // 1. 绝不允许任何动作触碰勘测数据 C（防御性红线保护，覆盖 T18）
            if (candidate.Actions.Any(a => a.TargetRole == PipeSourceRole.SurveyC))
            {
                return FailReceipt(ErrorTransactionFailed, "安全红线拦截：严禁对只读勘测数据(C)执行任何写入动作。");
            }

            // 2. 在主图 A.dwg 中定位目标规划管线 ObjectId 并执行乐观锁前置核验（E006）
            ObjectId planPipeId = TryResolveObjectIdByHandle(planDb, planA.Handle);
            if (planPipeId.IsNull || !planPipeId.IsValid || planPipeId.IsErased)
            {
                return FailReceipt(ErrorTransactionFailed, $"[{ErrorTransactionFailed}] 主图 A.dwg 中未找到句柄为 [{planA.Handle}] 的有效管线实体（可能已被删除）。");
            }

            if (EnableOptimisticLockCheck && !ValidatePlanAOptimisticLock(planDb, planPipeId, planA, out string planLockErr))
            {
                return FailReceipt(ErrorTransactionFailed, $"[{ErrorTransactionFailed} 乐观锁拦截] {planLockErr}");
            }

            string resolvedPrevPath = !string.IsNullOrWhiteSpace(previousDwgPath)
                ? previousDwgPath
                : (context.MatchedB?.SourceDwgPath ?? string.Empty);

            var bActions = candidate.Actions.Where(a => a.TargetRole == PipeSourceRole.PreviousB).ToList();
            var aActions = candidate.Actions.Where(a => a.TargetRole == PipeSourceRole.PlanA).ToList();

            // 2.5 防御性校验上版 B 占用防抢锁：若目标上版 B 已被另一条已入库规划管线关联处置，严禁二次覆盖
            if (bActions.Count > 0 && context.MatchedB != null && !string.IsNullOrWhiteSpace(context.MatchedB.Handle))
            {
                var sessionForCheck = DocumentSessionManager.GetOrCreateSession(planDb);
                var activeReceipts = sessionForCheck?.ExecutedMaintenanceReceipts ?? (IEnumerable<MaintenanceExecutionReceipt>)_executedByReviewId.Values;
                var claimedBMap = SourceRoleRegistry.CollectClaimedPreviousBMap(planDb, activeReceipts);
                if (claimedBMap.TryGetValue(context.MatchedB.Handle, out string existingOwnerA) &&
                    !string.Equals(existingOwnerA, planA.Handle, StringComparison.OrdinalIgnoreCase))
                {
                    return FailReceipt(
                        MaintenanceRuleEngine.ErrorMatchReviewRequired,
                        $"[{MaintenanceRuleEngine.ErrorMatchReviewRequired}] 目标上版管 B[{context.MatchedB.Handle}] 已被已修复管线 A[{existingOwnerA}] 关联处置，禁止重复覆盖。");
                }
            }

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

            // 6. 执行主图 A.dwg 动作（若中途抛异常，自动同步回滚已改动的 A.dwg 与 B.dwg，覆盖 T14 零半成品保证！）
            receipt.ClaimedPreviousBHandle = receipt.TouchedPreviousB && !string.IsNullOrWhiteSpace(receipt.PreviousBHandle)
                ? receipt.PreviousBHandle
                : (context.HasResolvedSingleB ? (context.MatchedB?.Handle ?? string.Empty) : string.Empty);

            try
            {
                ApplyActionsToPlanDb(planDb, planPipeId, planA, candidate, aActions, profile, roleRegistry, receipt);

                if (SimulatedPlanWriteFaultInjector != null)
                {
                    Exception injectedEx = SimulatedPlanWriteFaultInjector(planA.Handle);
                    if (injectedEx != null)
                    {
                        throw injectedEx;
                    }
                }
            }
            catch (Exception ex)
            {
                try
                {
                    RollbackReceipt(planDb, receipt, explicitPreviousDb, roleRegistry);
                }
                catch
                {
                    // 尽力回滚双库状态
                }

                return FailReceipt(ErrorTransactionFailed, $"[{ErrorTransactionFailed}] 更新主图 A.dwg 失败，已同步回滚 A/B 双图修改：{ex.Message}");
            }

            receipt.Succeeded = true;
            receipt.ExecutedAtUtc = DateTime.UtcNow;
            receipt.Message = $"成功执行 {candidate.CaseId}（{candidate.CaseTitle}）";

            if (!string.IsNullOrWhiteSpace(context.ReviewId))
            {
                _executedByReviewId[context.ReviewId.Trim()] = receipt;
            }

            DocumentSessionManager.GetOrCreateSession(planDb)?.RecordCommittedReceipt(receipt);

            return receipt;
        }

        /// <summary>
        /// 原子撤销/回滚单张已执行回执（同时用于 T14 异常回滚与 Ctrl+Z 双库同步 Undo）：
        /// 1. 在主图 A.dwg 中擦除新建的 Group 与 ws 属性块，还原管线 A 的原始图层、PIPE_CHECK_LINK 与 PIPE_MAINT_ROLE XData；
        /// 2. 若修改过上版 B.dwg，自动通过 UnloadXref -> SideDatabase -> ReloadXref（或内存库）还原 B 管线图层、原块图层与全部原始属性值；
        /// 3. 从幂等已执行表中移除 ReviewId，允许后续 Redo 重新执行。
        /// </summary>
        public bool RollbackReceipt(
            Database planDb,
            MaintenanceExecutionReceipt receipt,
            Database explicitPreviousDb = null,
            SourceRoleRegistry roleRegistry = null,
            bool skipPlanDbMutation = false)
        {
            if (planDb == null || receipt == null)
                return false;

            Database prevWorking = HostApplicationServices.WorkingDatabase;
            try
            {
                if (!skipPlanDbMutation)
                {
                    // 1. 回滚主图 A.dwg
                    HostApplicationServices.WorkingDatabase = planDb;

                // 1.1 独立事务擦除新建的 CAD Group（不持有 Entity ForWrite）
                if (!receipt.CreatedPlanAGroupId.IsNull && receipt.CreatedPlanAGroupId.IsValid && !receipt.CreatedPlanAGroupId.IsErased)
                {
                    using (Transaction trGrp = planDb.TransactionManager.StartTransaction())
                    {
                        if (trGrp.GetObject(receipt.CreatedPlanAGroupId, OpenMode.ForWrite, false) is Group grp)
                        {
                            grp.Clear();
                            grp.Erase(true);
                        }
                        trGrp.Commit();
                    }
                }

                // 1.2 擦除新建的 ws 属性块并恢复管线 A 的原始图层与 XData
                ObjectId planPipeId = !receipt.PlanAPipeId.IsNull && receipt.PlanAPipeId.IsValid
                    ? receipt.PlanAPipeId
                    : TryResolveObjectIdByHandle(planDb, receipt.PlanAHandle);

                using (Transaction trA = planDb.TransactionManager.StartTransaction())
                {
                    LayerTable ltA = (LayerTable)trA.GetObject(planDb.LayerTableId, OpenMode.ForRead);

                    ObjectId blkId = !receipt.CreatedPlanABlockId.IsNull && receipt.CreatedPlanABlockId.IsValid
                        ? receipt.CreatedPlanABlockId
                        : TryResolveObjectIdByHandle(planDb, receipt.CreatedPlanABlockHandle);

                    if (!blkId.IsNull && blkId.IsValid && !blkId.IsErased)
                    {
                        if (trA.GetObject(blkId, OpenMode.ForWrite, false) is Entity blkEnt)
                        {
                            blkEnt.Erase(true);
                        }
                    }

                    if (!planPipeId.IsNull && planPipeId.IsValid && !planPipeId.IsErased &&
                        !string.IsNullOrWhiteSpace(receipt.PlanABeforeLayer))
                    {
                        if (trA.GetObject(planPipeId, OpenMode.ForWrite, false) is Entity pipeEnt)
                        {
                            ObjectId origLayerId = EnsureLayerExists(ltA, trA, receipt.PlanABeforeLayer, 7);
                            pipeEnt.LayerId = origLayerId;
                            pipeEnt.RecordGraphicsModified(true);

                            Geometry.PipeSpatialMatcher.EnsureRegAppRegistered(planDb, trA);
                            if (string.IsNullOrWhiteSpace(receipt.PriorPlanALinkXDataHandle))
                                Geometry.PipeSpatialMatcher.ClearLinkedHandleFromXData(pipeEnt);
                            else
                                Geometry.PipeSpatialMatcher.WriteLinkedHandleToXData(pipeEnt, receipt.PriorPlanALinkXDataHandle);

                            if (receipt.HadPriorPlanARoleXData && receipt.PriorPlanARoleRecord != null)
                            {
                                SourceRoleRegistry.WriteRoleToXData(planDb, trA, pipeEnt, receipt.PriorPlanARoleRecord);
                                roleRegistry?.RegisterRole(
                                    planDb,
                                    receipt.PlanAHandle,
                                    receipt.PriorPlanARoleRecord.Role,
                                    pipeId: receipt.PriorPlanARoleRecord.PipeId,
                                    sourceDwgPath: receipt.PriorPlanARoleRecord.SourceDwgPath,
                                    sourcePipeHandle: receipt.PriorPlanARoleRecord.SourcePipeHandle,
                                    sourceAttachmentHandle: receipt.PriorPlanARoleRecord.SourceAttachmentHandle,
                                    originalLayerName: receipt.PriorPlanARoleRecord.OriginalLayerName,
                                    originalSourceName: receipt.PriorPlanARoleRecord.OriginalSourceName,
                                    committedLengthMeters: receipt.PriorPlanARoleRecord.CommittedLengthMeters,
                                    committedLocationX: receipt.PriorPlanARoleRecord.CommittedLocationX,
                                    committedLocationY: receipt.PriorPlanARoleRecord.CommittedLocationY,
                                    committedCaseId: receipt.PriorPlanARoleRecord.CommittedCaseId,
                                    claimedPreviousBHandle: receipt.PriorPlanARoleRecord.ClaimedPreviousBHandle);
                            }
                            else
                            {
                                SourceRoleRegistry.ClearRoleFromXData(pipeEnt);
                                roleRegistry?.RemoveRecord(planDb, receipt.PlanAHandle);
                            }
                        }
                    }

                    trA.Commit();
                    }
                }
                else
                {
                    // 原生 AutoCAD Undo 已直接回滚主图 A.dwg 实体与 XData，此处仅同步内存角色血缘表
                    if (receipt.HadPriorPlanARoleXData && receipt.PriorPlanARoleRecord != null)
                    {
                        roleRegistry?.RegisterRole(
                            planDb,
                            receipt.PlanAHandle,
                            receipt.PriorPlanARoleRecord.Role,
                            pipeId: receipt.PriorPlanARoleRecord.PipeId,
                            sourceDwgPath: receipt.PriorPlanARoleRecord.SourceDwgPath,
                            sourcePipeHandle: receipt.PriorPlanARoleRecord.SourcePipeHandle,
                            sourceAttachmentHandle: receipt.PriorPlanARoleRecord.SourceAttachmentHandle,
                            originalLayerName: receipt.PriorPlanARoleRecord.OriginalLayerName,
                            originalSourceName: receipt.PriorPlanARoleRecord.OriginalSourceName,
                            committedLengthMeters: receipt.PriorPlanARoleRecord.CommittedLengthMeters,
                            committedLocationX: receipt.PriorPlanARoleRecord.CommittedLocationX,
                            committedLocationY: receipt.PriorPlanARoleRecord.CommittedLocationY,
                            committedCaseId: receipt.PriorPlanARoleRecord.CommittedCaseId,
                            claimedPreviousBHandle: receipt.PriorPlanARoleRecord.ClaimedPreviousBHandle);
                    }
                    else
                    {
                        roleRegistry?.RemoveRecord(planDb, receipt.PlanAHandle);
                    }
                }

                // 2. 回滚上版 B.dwg
                if (receipt.TouchedPreviousB && !string.IsNullOrWhiteSpace(receipt.PreviousBHandle))
                {
                    if (explicitPreviousDb != null)
                    {
                        HostApplicationServices.WorkingDatabase = explicitPreviousDb;
                        RestorePreviousDbFromReceipt(explicitPreviousDb, receipt);
                    }
                    else if (!string.IsNullOrWhiteSpace(receipt.PreviousDwgPath) && File.Exists(receipt.PreviousDwgPath))
                    {
                        _xrefManager.ExecuteWithUnloadedXref(planDb, receipt.PreviousDwgPath, sideDbB =>
                        {
                            RestorePreviousDbFromReceipt(sideDbB, receipt);
                        });
                    }
                }

                if (!string.IsNullOrWhiteSpace(receipt.ReviewId))
                {
                    _executedByReviewId.Remove(receipt.ReviewId.Trim());
                }

                DocumentSessionManager.GetOrCreateSession(planDb)?.UnrecordCommittedReceipt(receipt);

                return true;
            }
            finally
            {
                if (prevWorking != null)
                {
                    HostApplicationServices.WorkingDatabase = prevWorking;
                }
            }
        }

        private static void RestorePreviousDbFromReceipt(Database prevDb, MaintenanceExecutionReceipt receipt)
        {
            using (Transaction trB = prevDb.TransactionManager.StartTransaction())
            {
                LayerTable ltB = (LayerTable)trB.GetObject(prevDb.LayerTableId, OpenMode.ForRead);

                ObjectId bPipeId = TryResolveObjectIdByHandle(prevDb, receipt.PreviousBHandle);
                if (!bPipeId.IsNull && bPipeId.IsValid && !bPipeId.IsErased &&
                    !string.IsNullOrWhiteSpace(receipt.PreviousBBeforeLayer))
                {
                    if (trB.GetObject(bPipeId, OpenMode.ForWrite, false) is Entity bPipeEnt)
                    {
                        bPipeEnt.LayerId = EnsureLayerExists(ltB, trB, receipt.PreviousBBeforeLayer, 7);
                    }
                }

                ObjectId bBlkId = TryResolveObjectIdByHandle(prevDb, receipt.PreviousBBlockHandle);
                if (!bBlkId.IsNull && bBlkId.IsValid && !bBlkId.IsErased)
                {
                    if (trB.GetObject(bBlkId, OpenMode.ForWrite, false) is BlockReference bBlkRef)
                    {
                        if (!string.IsNullOrWhiteSpace(receipt.PreviousBBlockBeforeLayer))
                        {
                            bBlkRef.LayerId = EnsureLayerExists(ltB, trB, receipt.PreviousBBlockBeforeLayer, 7);
                        }
                        if (receipt.PreviousBAttributesBefore != null && receipt.PreviousBAttributesBefore.Count > 0)
                        {
                            UpdateBlockAttributesInTransaction(trB, bBlkRef, receipt.PreviousBAttributesBefore);
                        }
                    }
                }

                trB.Commit();
            }
        }

        private static bool ValidatePlanAOptimisticLock(
            Database planDb,
            ObjectId planPipeId,
            PipeFeature expectedPlanA,
            out string errorDetail)
        {
            errorDetail = string.Empty;
            using (OpenCloseTransaction tr = planDb.TransactionManager.StartOpenCloseTransaction())
            {
                Entity ent = tr.GetObject(planPipeId, OpenMode.ForRead, false) as Entity;
                if (ent == null || ent.IsErased)
                {
                    errorDetail = $"规划管线 [{expectedPlanA.Handle}] 已不存在或已被删除。";
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(expectedPlanA.LayerName) &&
                    !string.Equals(ent.Layer, expectedPlanA.LayerName, StringComparison.OrdinalIgnoreCase))
                {
                    errorDetail = $"规划管线 [{expectedPlanA.Handle}] 当前图层 [{ent.Layer}] 与核查快照图层 [{expectedPlanA.LayerName}] 不一致，请先刷新核查。";
                    return false;
                }

                if (expectedPlanA.GeometryLengthMeters > 0)
                {
                    double currentLen = GetEntityCurveLength(ent);
                    if (Math.Abs(currentLen - expectedPlanA.GeometryLengthMeters) > 0.05)
                    {
                        errorDetail = $"规划管线 [{expectedPlanA.Handle}] 当前几何长度 ({currentLen:F2}m) 与核查快照 ({expectedPlanA.GeometryLengthMeters:F2}m) 不一致，请先刷新核查。";
                        return false;
                    }
                }
            }
            return true;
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

                // 乐观锁核验 B 的图层与原管径快照（防止核查后外部篡改 B.dwg 导致误覆盖）
                if (EnableOptimisticLockCheck)
                {
                    if (!string.IsNullOrWhiteSpace(targetB.LayerName) &&
                        !string.Equals(bPipeEnt.Layer, targetB.LayerName, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"上版管线 B[{targetB.Handle}] 当前图层 [{bPipeEnt.Layer}] 与核查快照 [{targetB.LayerName}] 不一致。");
                    }

                    if (targetB.Diameter != null && targetB.Diameter.WidthMm.HasValue &&
                        receipt.PreviousBAttributesBefore.TryGetValue("WIDTH", out string curWidthStr))
                    {
                        var curNorm = DiameterNormalizer.Normalize(curWidthStr,
                            receipt.PreviousBAttributesBefore.TryGetValue("HEITH", out string curH) ? curH : "0");
                        if (DiameterNormalizer.Compare(curNorm, targetB.Diameter, _settings.DiameterToleranceMm) != DiameterCompareOutcome.Equal)
                        {
                            throw new InvalidOperationException(
                                $"上版管线 B[{targetB.Handle}] 属性块当前 WIDTH='{curWidthStr}' 与核查快照 '{targetB.Diameter.WidthMm.Value:0}' 不一致。");
                        }
                    }
                }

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
            ReviewCaseCandidate candidate,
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
                double committedLen = 0.0;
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
                    receipt.PlanARepresentativePoint = insertPt;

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

                    committedLen = GetEntityCurveLength(planEnt);
                    receipt.PlanALengthAfter = committedLen;

                    string origLayer = receipt.PriorPlanARoleRecord != null && !string.IsNullOrWhiteSpace(receipt.PriorPlanARoleRecord.OriginalLayerName)
                        ? receipt.PriorPlanARoleRecord.OriginalLayerName
                        : receipt.PlanABeforeLayer;

                    string caseIdText = candidate?.CaseId ?? string.Empty;
                    string claimedB = receipt.ClaimedPreviousBHandle ?? string.Empty;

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
                            writableEntity: planEnt,
                            committedLengthMeters: committedLen,
                            committedLocationX: insertPt.X,
                            committedLocationY: insertPt.Y,
                            committedCaseId: caseIdText,
                            claimedPreviousBHandle: claimedB);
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
                            OriginalLayerName = origLayer,
                            CommittedLengthMeters = committedLen,
                            CommittedLocationX = insertPt.X,
                            CommittedLocationY = insertPt.Y,
                            CommittedCaseId = caseIdText,
                            ClaimedPreviousBHandle = claimedB
                        });
                    }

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

                    if (committedLen > 0)
                    {
                        cleanAttrs["LEN"] = $"{committedLen:0.##}";
                    }

                    ObjectId newBlockId = _linkAdapter.CreateAndBindAttributeBlock(
                        planDb,
                        planPipeId,
                        profile,
                        insertPt,
                        cleanAttrs,
                        out ObjectId newGroupId);

                    // 同步为新建的已入库属性块写入 PIPE_MAINT_ROLE 入库标记，确保与未标记的手工误置/旧版残留块严格区分
                    if (!newBlockId.IsNull && newBlockId.IsValid)
                    {
                        using (Transaction trMarkBlk = planDb.TransactionManager.StartTransaction())
                        {
                            if (trMarkBlk.GetObject(newBlockId, OpenMode.ForWrite, false) is Entity blkEnt)
                            {
                                SourceRoleRegistry.WriteRoleToXData(planDb, trMarkBlk, blkEnt, new SourceRoleRecord
                                {
                                    Role = PipeSourceRole.PlanA,
                                    PipeId = !string.IsNullOrWhiteSpace(planA.PipeId) ? planA.PipeId : $"A_{planA.Handle}",
                                    LocalHandle = newBlockId.Handle.ToString(),
                                    SourceDwgPath = receipt.PlanDwgPath,
                                    SourcePipeHandle = planA.Handle,
                                    SourceAttachmentHandle = newBlockId.Handle.ToString(),
                                    CommittedLengthMeters = null,
                                    CommittedLocationX = insertPt.X,
                                    CommittedLocationY = insertPt.Y,
                                    CommittedCaseId = candidate?.CaseId ?? string.Empty
                                });
                            }
                            trMarkBlk.Commit();
                        }
                    }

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
