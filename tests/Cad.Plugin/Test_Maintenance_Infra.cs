using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using NetTopologySuite.Geometries;
using NLog;
using process_pipeline.Core;
using process_pipeline.Core.Config;
using process_pipeline.Core.Maintenance;
using process_pipeline.Geometry;

namespace Cad.Plugin
{
    /// <summary>
    /// 阶段八 Commit 8.2 无 UI 命令行自动化测试：
    /// 验证多专业动态维护配置（MaintenanceRuleSettings）、角色与图层前缀解耦登记（SourceRoleRegistry / T16）、
    /// 管径标准化与不可比拦截（DiameterNormalizer / E001 / T11）、以及属性块唯一性校验与模板克隆绑定（CadAttributeLinkAdapter / E003 / T13）。
    /// </summary>
    public class Test_Maintenance_Infra : CadCommandBase
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        [CommandMethod("test_maint_infra")]
        public override void Execute()
        {
            Logger.Info("========== 开始执行 [test_maint_infra] 动态维护基础配置、角色血缘与管径/属性块适配器测试 ==========");

            int passed = 0;
            int failed = 0;

            void AssertTrue(bool condition, string name)
            {
                if (condition)
                {
                    passed++;
                    Logger.Info($"  [PASS] {name}");
                }
                else
                {
                    failed++;
                    Logger.Error($"  [FAIL] {name}");
                }
            }

            string dataDir = @"D:\Codes\Tools\process_pipeline\Data";
            string prevDwgPath = Path.Combine(dataDir, "上版数据.dwg");
            string surveyDwgPath = Path.Combine(dataDir, "勘测管.dwg");

            // =========================================================================
            // 1. 验证多专业动态维护配置（MaintenanceRuleSettings）与 GHZT/SJLY 映射
            // =========================================================================
            Logger.Info("--- 场景 1：验证多专业 0{专业}-* 图层模板与 GHZT(中文) / SJLY(数字代码) 配置 ---");
            MaintenanceRuleSettings maintCfg = CadConfig.Maintenance;
            AssertTrue(maintCfg != null && maintCfg.Specialties.Count == 8,
                $"默认预置全部 8 大市政管线专业模板 (ws/gs/ys/zss/dl/tx/rq/gl，实际={maintCfg?.Specialties.Count ?? 0})");

            SpecialtyMaintenanceProfile wsProfile = maintCfg.GetSpecialtyProfile("ws");
            SpecialtyMaintenanceProfile gsProfile = maintCfg.GetSpecialtyProfile("gs");

            AssertTrue(
                wsProfile.AttributeBlockName == "ws" &&
                wsProfile.AttributeLayer == "0污水-属性" &&
                wsProfile.ResultNoChangeLayer == "0污水-已核实无调整" &&
                wsProfile.ResultAdjustedLayer == "0污水-已核实有调整" &&
                wsProfile.ResultNewlyAddedLayer == "0污水-已核实需新增" &&
                wsProfile.ResultImplementedLayer == "0污水-规划已实施" &&
                wsProfile.PreviousPendingSurveyLayer == "0污水-待补测现状管" &&
                wsProfile.PreviousDeletedMarkLayer == "0污水-已入库管线删除" &&
                wsProfile.GetAllPlanResultLayers().Count == 4,
                "污水专业(ws)四类 A 结果图层、B 待补测图层与删除标记图层配置准确完整");

            AssertTrue(
                gsProfile.AttributeBlockName == "gs" &&
                gsProfile.AttributeLayer == "0给水-属性" &&
                gsProfile.ResultNewlyAddedLayer == "0给水-已核实需新增" &&
                gsProfile.PreviousDeletedMarkLayer == "0给水-已入库管线删除",
                "给水专业(gs)按 0{专业}-* 模板动态解析图层与属性块名称准确");

            AssertTrue(
                maintCfg.GhztValues.PlanNew == "规划新建" &&
                maintCfg.GhztValues.PlanExpand == "规划改建" &&
                maintCfg.GhztValues.PendingExisting == "待补测现状管" &&
                maintCfg.SjlyCodes.NoChange == "1" &&
                maintCfg.SjlyCodes.Adjusted == "2" &&
                maintCfg.SjlyCodes.NewlyAdded == "3",
                "GHZT 中文描述值(规划新建/规划改建/待补测现状管)与 SJLY 数字代码(1/2/3)映射对齐年度模板规范");

            // =========================================================================
            // 2. 验证 T16：逻辑角色（A/B/C）与 0污水-* 物理图层前缀严格解耦 + XData 正交隔离
            // =========================================================================
            Logger.Info("--- 场景 2：验证 [T16] 同 0污水-* 图层前缀下靠源登记与 XData 区分 A/B 角色且不干扰 PIPE_CHECK_LINK ---");
            using (var freshDb = new Database(true, true))
            {
                var registry = new SourceRoleRegistry();
                ObjectId polyAId, polyBId, polyUnregId;
                string handleA, handleB, handleUnreg;

                using (Transaction tr = freshDb.TransactionManager.StartTransaction())
                {
                    LayerTable lt = (LayerTable)tr.GetObject(freshDb.LayerTableId, OpenMode.ForWrite);
                    ObjectId sharedLayerId;
                    if (!lt.Has("0污水-已核实需新增"))
                    {
                        var ltr = new LayerTableRecord { Name = "0污水-已核实需新增" };
                        sharedLayerId = lt.Add(ltr);
                        tr.AddNewlyCreatedDBObject(ltr, true);
                    }
                    else
                    {
                        sharedLayerId = lt["0污水-已核实需新增"];
                    }

                    BlockTable bt = (BlockTable)tr.GetObject(freshDb.BlockTableId, OpenMode.ForRead);
                    BlockTableRecord ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                    Polyline plA = CreateSimplePolyline(freshDb, 0, 0, 100, 0, sharedLayerId);
                    Polyline plB = CreateSimplePolyline(freshDb, 0, 20, 100, 20, sharedLayerId);
                    Polyline plU = CreateSimplePolyline(freshDb, 0, 40, 100, 40, sharedLayerId);

                    polyAId = ms.AppendEntity(plA);
                    tr.AddNewlyCreatedDBObject(plA, true);
                    polyBId = ms.AppendEntity(plB);
                    tr.AddNewlyCreatedDBObject(plB, true);
                    polyUnregId = ms.AppendEntity(plU);
                    tr.AddNewlyCreatedDBObject(plU, true);

                    handleA = polyAId.Handle.ToString();
                    handleB = polyBId.Handle.ToString();
                    handleUnreg = polyUnregId.Handle.ToString();

                    // 同时向 plA 写入既有的 PIPE_CHECK_LINK XData（模拟绑定了属性块 FAKE_ATT_99）
                    PipeSpatialMatcher.EnsureRegAppRegistered(freshDb, tr);
                    PipeSpatialMatcher.WriteLinkedHandleToXData(plA, "FAKE_ATT_99");

                    // 登记 plA 为角色 A、plB 为角色 B（两者均位于同名 "0污水-已核实需新增" 图层！）
                    registry.RegisterRole(
                        freshDb,
                        handleA,
                        PipeSourceRole.PlanA,
                        pipeId: "GUID_PLAN_A_001",
                        sourceDwgPath: @"D:\新版数据.dwg",
                        originalLayerName: "3-污水管-2025新建",
                        originalSourceName: "2025片区污水专项规划",
                        writeTr: tr,
                        writableEntity: plA);

                    registry.RegisterRole(
                        freshDb,
                        handleB,
                        PipeSourceRole.PreviousB,
                        pipeId: "GUID_PREV_B_001",
                        sourceDwgPath: @"D:\上版数据.dwg",
                        sourcePipeHandle: "ORIG_B_88",
                        sourceAttachmentHandle: "ORIG_WS_99",
                        originalLayerName: "0污水-已核实需新增",
                        writeTr: tr,
                        writableEntity: plB);

                    tr.Commit();
                }

                // 清空内存缓存，模拟关闭重开图纸后纯粹从实体 XData 恢复角色映射
                var reopenedRegistry = new SourceRoleRegistry();
                PipeSourceRole roleA = reopenedRegistry.ResolveRole(freshDb, handleA);
                PipeSourceRole roleB = reopenedRegistry.ResolveRole(freshDb, handleB);
                PipeSourceRole roleUnreg = reopenedRegistry.ResolveRole(freshDb, handleUnreg);
                SourceRoleRecord recB = reopenedRegistry.ResolveRecord(freshDb, handleB);

                string preservedLinkHandle;
                using (OpenCloseTransaction trRead = freshDb.TransactionManager.StartOpenCloseTransaction())
                {
                    DBObject entA = trRead.GetObject(polyAId, OpenMode.ForRead);
                    preservedLinkHandle = PipeSpatialMatcher.ReadLinkedHandleFromXData(entA);
                }

                AssertTrue(
                    roleA == PipeSourceRole.PlanA &&
                    roleB == PipeSourceRole.PreviousB &&
                    roleUnreg == PipeSourceRole.Unknown &&
                    recB != null && recB.SourcePipeHandle == "ORIG_B_88" && recB.SourceAttachmentHandle == "ORIG_WS_99",
                    "[T16] 同一 '0污水-已核实需新增' 图层下准确通过源登记/XData 区分角色 A、角色 B 与未登记图元，不靠图层前缀误判");

                AssertTrue(
                    preservedLinkHandle == "FAKE_ATT_99",
                    $"PIPE_MAINT_ROLE 与 PIPE_CHECK_LINK 两个 XData 应用名完全隔离、互不覆盖 (读取配对句柄={preservedLinkHandle})");
            }

            // =========================================================================
            // 3. 验证 T11 / E001：管径标准化解析与非单一圆管拦截（含勘测样图 128 条渠箱实测）
            // =========================================================================
            Logger.Info("--- 场景 3：验证 [T11 / E001] 管径标准化（mm）与缺失/单位不明/渠箱/复合规格拦截 ---");
            var normDn700 = DiameterNormalizer.Normalize("DN700");
            var normD400 = DiameterNormalizer.Normalize("d400");
            var normRaw500 = DiameterNormalizer.Normalize("500", "0");
            var normLabel = DiameterNormalizer.Normalize("d600-i5.6-L1080");

            AssertTrue(
                normDn700.IsComparableCircular && normDn700.WidthMm == 700 &&
                normD400.IsComparableCircular && normD400.WidthMm == 400 &&
                normRaw500.IsComparableCircular && normRaw500.WidthMm == 500 &&
                normLabel.IsComparableCircular && normLabel.WidthMm == 600 &&
                DiameterNormalizer.Compare(normDn700, normLabel) == DiameterCompareOutcome.Greater,
                "标准圆管规格 (DN700 / d400 / 500 / d600-i5.6-L1080) 统一标准化为 mm 数值并准确比较大小");

            var errEmpty = DiameterNormalizer.Normalize("");
            var errZero = DiameterNormalizer.Normalize("0");
            var errUnitMeter = DiameterNormalizer.Normalize("0.6m");
            var errSmallAmbiguous = DiameterNormalizer.Normalize("0.6");
            var errBoxAttr = DiameterNormalizer.Normalize("3000", "2100");
            var errBoxLabel = DiameterNormalizer.Normalize("1200x1000");
            var errMultiPipe = DiameterNormalizer.Normalize("2DN1000");
            var errVarRange = DiameterNormalizer.Normalize("d600-700");

            var allInvalidCases = new[]
            {
                errEmpty, errZero, errUnitMeter, errSmallAmbiguous,
                errBoxAttr, errBoxLabel, errMultiPipe, errVarRange
            };
            AssertTrue(
                allInvalidCases.All(x => !x.IsComparableCircular && x.ErrorCode == DiameterNormalizer.ErrorUncomparableDiameter) &&
                DiameterNormalizer.Compare(errEmpty, normRaw500) == DiameterCompareOutcome.Uncomparable,
                "[T11 / E001] 空管径、0、非毫米单位(0.6m/0.6)、矩形渠箱(3000x2100 / 1200x1000)、多管(2DN1000)及变径(d600-700) 100% 产出 E001 禁止自动比大小");

            if (File.Exists(surveyDwgPath))
            {
                using (var surveyDb = new Database(false, true))
                {
                    surveyDb.ReadDwgFile(surveyDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                    surveyDb.CloseInput(true);

                    var gf = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory();
                    var surveyPolys = GeometryHelper.CollectPolylinesFromLayers(surveyDb, new[] { "勘测管" }, gf, "survey");
                    int circularComparableCount = 0;
                    int boxE001Count = 0;
                    foreach (var sp in surveyPolys)
                    {
                        var norm = DiameterNormalizer.NormalizeFromAttributes(sp.Attributes);
                        if (norm.IsComparableCircular) circularComparableCount++;
                        else if (norm.ErrorCode == "E001") boxE001Count++;
                    }

                    Logger.Info($"  [勘测管.dwg 规格分类] 总数={surveyPolys.Count}, 可比圆管={circularComparableCount}, 渠箱/异常(E001)={boxE001Count}");
                    AssertTrue(
                        circularComparableCount == 5695 && boxE001Count == 128,
                        $"实测 [勘测管.dwg] 5,695 条圆管(HEITH=0)可比，128 条渠箱(HEITH>0)准确拦截为 E001 (实际={circularComparableCount}/{boxE001Count})");
                }
            }

            // =========================================================================
            // 4. 验证 T13 / E003：属性块唯一性校验、缺块/共享块拦截与 B -> A 模板克隆建块
            // =========================================================================
            Logger.Info("--- 场景 4：验证 [T13 / E003] 上版数据 317 条属性块关联解析、缺块拦截与 ws 模板克隆建块 ---");
            var linkAdapter = new CadAttributeLinkAdapter();

            if (File.Exists(prevDwgPath))
            {
                using (var prevDb = new Database(false, true))
                {
                    prevDb.ReadDwgFile(prevDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                    prevDb.CloseInput(true);

                    var prevLinks = linkAdapter.ResolveAndValidateDatabaseLinks(
                        prevDb,
                        wsProfile.PreviousPipeLayers,
                        new[] { wsProfile.AttributeLayer });

                    int validUniqueCount = prevLinks.Values.Count(r => r.IsValidUniqueLink);
                    Logger.Info($"  [上版数据.dwg 关联校验] 总管线数={prevLinks.Count}, 唯一有效关联数={validUniqueCount}");
                    AssertTrue(
                        prevLinks.Count == 317 && validUniqueCount >= 310,
                        $"成功解析 [上版数据.dwg] 全部 317 条管线的 ws 属性块关联 (唯一有效={validUniqueCount}/317)");

                    // 4.2 测试从上版模板库 B.dwg 向全新空白工作图 A.dwg 自动克隆 "ws" 块表定义（19 项字段）与 0污水-* 图层，并创建绑定新块
                    using (var workDbA = new Database(true, true))
                    {
                        bool templateReady = linkAdapter.EnsureSpecialtyTemplateReady(workDbA, prevDb, wsProfile);
                        AssertTrue(templateReady, "成功从 B.dwg 向空白主图 A.dwg 自动克隆 'ws' 专业属性块表定义与 0污水-* 标准图层");

                        ObjectId newPipeAId;
                        using (Transaction tr = workDbA.TransactionManager.StartTransaction())
                        {
                            LayerTable lt = (LayerTable)tr.GetObject(workDbA.LayerTableId, OpenMode.ForRead);
                            ObjectId newlyAddedLayerId = lt[wsProfile.ResultNewlyAddedLayer];
                            ObjectId prevPlanNewLayerId = lt["0污水-规划新建"];

                            BlockTable bt = (BlockTable)tr.GetObject(workDbA.BlockTableId, OpenMode.ForRead);
                            BlockTableRecord ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                            Polyline plNewA = CreateSimplePolyline(workDbA, 1000, 2000, 1080, 2000, newlyAddedLayerId);
                            newPipeAId = ms.AppendEntity(plNewA);
                            tr.AddNewlyCreatedDBObject(plNewA, true);

                            // 同时构造一条没有配对属性块的孤立管线模拟 T13 缺块场景
                            Polyline plMissingBlockB = CreateSimplePolyline(workDbA, 5000, 5000, 5050, 5000, prevPlanNewLayerId);
                            ms.AppendEntity(plMissingBlockB);
                            tr.AddNewlyCreatedDBObject(plMissingBlockB, true);

                            tr.Commit();
                        }

                        var newBlockAttrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["WIDTH"] = "500",
                            ["YWIDTH"] = "0",
                            ["GHZT"] = maintCfg.GhztValues.PlanNew, // 中文 "规划新建"
                            ["SJLY"] = maintCfg.SjlyCodes.NewlyAdded, // 数字代码 "3"
                            ["LEN"] = "80.00",
                            ["TYPE"] = "污水管渠",
                            ["SHAPE_TYPE"] = "LINE"
                        };

                        ObjectId createdWsId = linkAdapter.CreateAndBindAttributeBlock(
                            workDbA,
                            newPipeAId,
                            wsProfile,
                            new Point3d(1040, 2000, 0),
                            newBlockAttrs,
                            out ObjectId createdGroupId);

                        AssertTrue(!createdWsId.IsNull && !createdGroupId.IsNull,
                            "成功在 A.dwg 的 0污水-属性 图层创建 ws 属性块并建立 1:1 CAD Group + PIPE_CHECK_LINK XData 绑定");

                        // 重新用适配器扫描 workDbA：新建的 newPipeAId 必须 1:1 唯一有效且包含全部 19 项字段，而无块管线必须报 E003！
                        var workLinks = linkAdapter.ResolveAndValidateDatabaseLinks(
                            workDbA,
                            new[] { wsProfile.ResultNewlyAddedLayer, "0污水-规划新建" },
                            new[] { wsProfile.AttributeLayer });

                        string newPipeHandle = newPipeAId.Handle.ToString();
                        bool newPipeValid = workLinks.TryGetValue(newPipeHandle, out AttributeLinkResolution newLink) &&
                                            newLink.IsValidUniqueLink &&
                                            newLink.Channel == SpatialMatchChannel.CadGroup &&
                                            newLink.Attributes.Count == 19 &&
                                            newLink.Attributes["WIDTH"] == "500" &&
                                            newLink.Attributes["GHZT"] == "规划新建" &&
                                            newLink.Attributes["SJLY"] == "3";

                        var missingLink = workLinks.Values.FirstOrDefault(x => x.PipeHandle != newPipeHandle);
                        bool missingCaughtAsE003 = missingLink != null &&
                                                   !missingLink.IsValidUniqueLink &&
                                                   missingLink.ErrorCode == CadAttributeLinkAdapter.ErrorInvalidAttributeLink;

                        AssertTrue(newPipeValid,
                            $"新建 A 的 ws 属性块具备完整 {newLink?.Attributes.Count ?? 0} 项标准属性 (WIDTH=500, GHZT='规划新建', SJLY='3') 且通过 Group 1:1 校验");
                        AssertTrue(missingCaughtAsE003,
                            $"[T13 / E003] 缺失关联属性块的管线准确返回 IsValidUniqueLink=false 与错误码 {missingLink?.ErrorCode}");
                    }
                }
            }

            // =========================================================================
            // 5. 验证 Commit 8.6：WorkbenchXrefManager 覆盖型外部参照挂载、无污染隔离、卸载写回重载与归档卸载闭环
            // =========================================================================
            Logger.Info("--- 场景 5：验证 [Commit 8.6 WorkbenchXrefManager] Overlay Xref 挂载、Unload写回Reload与一键卸载 ---");
            {
                string planDwgSrc = Path.Combine(dataDir, "新版数据.dwg");
                if (File.Exists(planDwgSrc) && File.Exists(prevDwgPath))
                {
                    string tempSandbox = Path.Combine(Path.GetTempPath(), $"maint_xref_test_{Guid.NewGuid():N}");
                    Directory.CreateDirectory(tempSandbox);
                    string sandboxA = Path.Combine(tempSandbox, "A_主图.dwg");
                    string sandboxB = Path.Combine(tempSandbox, "B_上版.dwg");

                    try
                    {
                        File.Copy(planDwgSrc, sandboxA, overwrite: true);
                        File.Copy(prevDwgPath, sandboxB, overwrite: true);

                        var xrefMgr = new WorkbenchXrefManager();
                        using (var hostDbA = new Database(false, true))
                        {
                            hostDbA.ReadDwgFile(sandboxA, FileOpenMode.OpenForReadAndAllShare, true, "");
                            hostDbA.CloseInput(true);

                            var gf = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory();
                            int beforePlanNewCount = GeometryHelper.CollectPolylinesFromLayer(hostDbA, "3-污水管-规划新建", gf, "plan").Count;
                            int beforeOwnZeroPrevCount = GeometryHelper.CollectPolylinesFromLayer(hostDbA, "0污水-规划新建", gf, "prev").Count;

                            // 5.1 挂载 B_上版.dwg 为覆盖型外部参照 REF_上版数据
                            ManagedXrefInfo attachedInfo = xrefMgr.AttachOrUpdateOverlayXref(
                                hostDbA,
                                sandboxB,
                                WorkbenchXrefManager.DefaultPreviousXrefName);

                            int afterOwnZeroPrevCount = GeometryHelper.CollectPolylinesFromLayer(hostDbA, "0污水-规划新建", gf, "prev").Count;
                            int afterPlanNewCount = GeometryHelper.CollectPolylinesFromLayer(hostDbA, "3-污水管-规划新建", gf, "plan").Count;
                            var managedList = xrefMgr.GetAttachedManagedXrefs(hostDbA);

                            AssertTrue(
                                attachedInfo != null &&
                                !attachedInfo.BlockTableRecordId.IsNull &&
                                managedList.Count == 1 &&
                                managedList[0].IsOverlay &&
                                afterOwnZeroPrevCount == beforeOwnZeroPrevCount &&
                                afterPlanNewCount == beforePlanNewCount,
                                "[Overlay Xref 零污染挂载] 成功挂载 REF_上版数据 覆盖型外部参照，A 主图自身图层与多段线实体 100% 零污染");

                            // 5.2 在已挂载 Xref 的状态下调用 ExecuteWithUnloadedXref 实时修改磁盘上的 sandboxB 并自动重载
                            string mutatedLayerName = "0污水-待补测现状管";
                            string targetBHandle = string.Empty;

                            xrefMgr.ExecuteWithUnloadedXref(hostDbA, sandboxB, sideDbB =>
                            {
                                using (Transaction trB = sideDbB.TransactionManager.StartTransaction())
                                {
                                    LayerTable ltB = (LayerTable)trB.GetObject(sideDbB.LayerTableId, OpenMode.ForRead);
                                    ObjectId targetLayerId = ltB[mutatedLayerName];
                                    BlockTable btB = (BlockTable)trB.GetObject(sideDbB.BlockTableId, OpenMode.ForRead);
                                    BlockTableRecord msB = (BlockTableRecord)trB.GetObject(btB[BlockTableRecord.ModelSpace], OpenMode.ForRead);

                                    foreach (ObjectId eid in msB)
                                    {
                                        if (eid.IsNull || eid.IsErased) continue;
                                        if (trB.GetObject(eid, OpenMode.ForRead, false) is Polyline pl &&
                                            pl.Layer == "0污水-规划新建")
                                        {
                                            pl.UpgradeOpen();
                                            pl.LayerId = targetLayerId;
                                            targetBHandle = eid.Handle.ToString();
                                            break;
                                        }
                                    }
                                    trB.Commit();
                                }
                            });

                            // 重新独立打开磁盘上的 sandboxB，校验修改已真实持久化且 hostDbA 的 Xref 已恢复重载状态
                            string persistedLayerInB = string.Empty;
                            using (var verifyDbB = new Database(false, true))
                            {
                                verifyDbB.ReadDwgFile(sandboxB, FileOpenMode.OpenForReadAndAllShare, true, "");
                                verifyDbB.CloseInput(true);
                                long hVal = Convert.ToInt64(targetBHandle, 16);
                                if (verifyDbB.TryGetObjectId(new Handle(hVal), out ObjectId oid))
                                {
                                    using (OpenCloseTransaction trV = verifyDbB.TransactionManager.StartOpenCloseTransaction())
                                    {
                                        persistedLayerInB = ((Entity)trV.GetObject(oid, OpenMode.ForRead)).Layer;
                                    }
                                }
                            }

                            var reloadedList = xrefMgr.GetAttachedManagedXrefs(hostDbA);
                            AssertTrue(
                                !string.IsNullOrEmpty(targetBHandle) &&
                                persistedLayerInB == mutatedLayerName &&
                                reloadedList.Count == 1 &&
                                !reloadedList[0].IsUnloaded,
                                $"[Unload -> 磁盘写回 -> Reload] 成功实时更新 B_上版.dwg 管线[{targetBHandle}] 图层至 '{persistedLayerInB}' 并自动重载 Xref");

                            // 5.3 验证一键卸载外部参照归档
                            int detached = xrefMgr.DetachReferenceXrefs(hostDbA);
                            var postDetachList = xrefMgr.GetAttachedManagedXrefs(hostDbA);
                            AssertTrue(
                                detached == 1 && postDetachList.Count == 0,
                                "[一键卸载归档] DetachReferenceXrefs 彻底清理外部参照块引用与 Xref 表记录，主图恢复独立状态");
                        }
                    }
                    finally
                    {
                        try { Directory.Delete(tempSandbox, recursive: true); } catch { }
                    }
                }
            }

            string summary = $"[test_maint_infra] 测试完成：通过 {passed} 项，失败 {failed} 项。";
            if (failed == 0)
                Logger.Info($"========== {summary} ==========");
            else
                Logger.Error($"========== {summary} ==========");
        }

        private static Polyline CreateSimplePolyline(Database db, double x1, double y1, double x2, double y2, ObjectId layerId)
        {
            var pl = new Polyline(2);
            pl.SetDatabaseDefaults(db);
            pl.AddVertexAt(0, new Point2d(x1, y1), 0, 0, 0);
            pl.AddVertexAt(1, new Point2d(x2, y2), 0, 0, 0);
            pl.LayerId = layerId;
            return pl;
        }
    }
}
