using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using NLog;
using process_pipeline.Core;
using process_pipeline.Core.Config;
using process_pipeline.Core.Maintenance;
using process_pipeline.Core.Maintenance.Domain;
using process_pipeline.Core.Maintenance.Rules;
using process_pipeline.Geometry;
using process_pipeline.Models;

namespace Cad.Plugin
{
    /// <summary>
    /// 阶段八 Commit 8.7 无 UI 双图实时事务执行自动化测试：
    /// 基于临时沙盒 DWG 副本全面验证 CASE-01 ~ CASE-09 正向执行、A.dwg 图层迁移与 19 项 ws 属性块创建绑定、
    /// B.dwg 卸载写回与 Xref 重载（ACT-UPDATE-B / CASE-07 待补测 / CASE-08 删除标记严禁物理删图）、
    /// E004 只读文件拦截以及 T18 勘测数据 C 全程零改动只读保护。
    /// </summary>
    public class Test_Maintenance_Execute : CadCommandBase
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        [CommandMethod("test_maint_exec")]
        public override void Execute()
        {
            Logger.Info("========== 开始执行 [test_maint_exec] 双图实时正向事务执行自动化测试 (Commit 8.7) ==========");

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
            string templatePrevDwg = Path.Combine(dataDir, "上版数据.dwg");
            string tempDir = Path.Combine(Path.GetTempPath(), $"maint_exec_sandbox_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                string sandboxA = Path.Combine(tempDir, "Sandbox_A.dwg");
                string sandboxB = Path.Combine(tempDir, "Sandbox_B.dwg");
                string sandboxC = Path.Combine(tempDir, "Sandbox_C.dwg");

                var settings = new MaintenanceRuleSettings();
                SpecialtyMaintenanceProfile wsProfile = settings.GetSpecialtyProfile("ws");
                var engine = new MaintenanceRuleEngine(settings);
                var linkAdapter = new CadAttributeLinkAdapter();
                var xrefMgr = new WorkbenchXrefManager();
                var executor = new CadMaintenanceExecutor(settings, linkAdapter, xrefMgr);

                // =========================================================================
                // 构造独立纯净的沙盒三图环境（克隆真实上版数据.dwg 的 "ws" 19 项属性块模板）
                // 包含 9 组一一对应的测试管段，覆盖 CASE-01 ~ CASE-09 与 T18 只读校验
                // =========================================================================
                var handlesA = new Dictionary<string, string>();
                var handlesB = new Dictionary<string, (string PipeH, string BlockH)>();
                string handleC;

                using (var tplDb = new Database(false, true))
                {
                    tplDb.ReadDwgFile(templatePrevDwg, FileOpenMode.OpenForReadAndAllShare, true, "");
                    tplDb.CloseInput(true);

                    // 1. 生成 Sandbox_B.dwg（含 B01=400, B04=500, B06=300, B07=1000, B08=1000 及其 1:1 ws 属性块）
                    using (var dbB = new Database(true, true))
                    {
                        linkAdapter.EnsureSpecialtyTemplateReady(dbB, tplDb, wsProfile);
                        handlesB["B01"] = CreatePipeWithWsBlock(dbB, linkAdapter, wsProfile, 0, 100, "0污水-规划新建", "400", "规划新建", "上版规划");
                        handlesB["B04"] = CreatePipeWithWsBlock(dbB, linkAdapter, wsProfile, 0, 200, "0污水-规划新建", "500", "规划新建", "上版规划");
                        handlesB["B06"] = CreatePipeWithWsBlock(dbB, linkAdapter, wsProfile, 0, 300, "0污水-规划新建", "300", "规划新建", "上版规划");
                        handlesB["B07"] = CreatePipeWithWsBlock(dbB, linkAdapter, wsProfile, 0, 400, "0污水-规划新建", "1000", "规划新建", "上版规划");
                        handlesB["B08"] = CreatePipeWithWsBlock(dbB, linkAdapter, wsProfile, 0, 500, "0污水-规划新建", "1000", "规划新建", "上版规划");
                        dbB.SaveAs(sandboxB, DwgVersion.Current);
                    }

                    // 2. 生成只读参考 Sandbox_C.dwg
                    using (var dbC = new Database(true, true))
                    {
                        handleC = CreatePlanPolyline(dbC, 0, 100, 100, 100, "勘测管");
                        dbC.SaveAs(sandboxC, DwgVersion.Current);
                    }

                    // 3. 生成主图 Sandbox_A.dwg（含 A01..A09 九条待维护规划管线）
                    using (var dbA = new Database(true, true))
                    {
                        handlesA["A01"] = CreatePlanPolyline(dbA, 0, 100, 100, 100, "3-污水管-现状");
                        handlesA["A02"] = CreatePlanPolyline(dbA, 0, 120, 100, 120, "3-污水管-现状");
                        handlesA["A03"] = CreatePlanPolyline(dbA, 0, 140, 100, 140, "3-污水管-规划扩建");
                        handlesA["A04"] = CreatePlanPolyline(dbA, 0, 200, 100, 200, "3-污水管-规划新建");
                        handlesA["A05"] = CreatePlanPolyline(dbA, 0, 250, 100, 250, "3-污水管-规划新建");
                        handlesA["A06"] = CreatePlanPolyline(dbA, 0, 300, 100, 300, "3-污水管-规划新建");
                        handlesA["A07"] = CreatePlanPolyline(dbA, 0, 400, 100, 400, "3-污水管-规划扩建");
                        handlesA["A08"] = CreatePlanPolyline(dbA, 0, 500, 100, 500, "3-污水管-规划扩建");
                        handlesA["A09"] = CreatePlanPolyline(dbA, 0, 600, 100, 600, "3-污水管-规划扩建");
                        dbA.SaveAs(sandboxA, DwgVersion.Current);
                    }
                }

                byte[] initialBytesC = File.ReadAllBytes(sandboxC);

                // =========================================================================
                // 打开主图 A.dwg，挂载 B.dwg 与 C.dwg 作为 Overlay Xref，逐案执行 CASE-01 ~ CASE-09！
                // =========================================================================
                using (var hostDbA = new Database(false, true))
                {
                    hostDbA.ReadDwgFile(sandboxA, FileOpenMode.OpenForReadAndAllShare, true, "");
                    hostDbA.CloseInput(true);

                    xrefMgr.AttachOrUpdateOverlayXref(hostDbA, sandboxB, WorkbenchXrefManager.DefaultPreviousXrefName);
                    xrefMgr.AttachOrUpdateOverlayXref(hostDbA, sandboxC, WorkbenchXrefManager.DefaultSurveyXrefName);

                    var roleRegistry = new SourceRoleRegistry();

                    // --- 测试 E004：当 B.dwg 被操作系统标记为只读时，前置拦截返回 E004 且不弄脏 A.dwg ---
                    File.SetAttributes(sandboxB, FileAttributes.ReadOnly);
                    try
                    {
                        var roCtx = MakeExecContext(handlesA["A04"], PlanPipeCategory.PlanNew, "500", handlesB["B04"], "500", sandboxB, null, null);
                        RuleEvaluationResult roEval = engine.Evaluate(roCtx);
                        MaintenanceExecutionReceipt roReceipt = executor.ExecuteCandidate(
                            hostDbA, roCtx, roEval.PrimaryRecommendation, sandboxB, roleRegistry: roleRegistry);
                        AssertTrue(
                            !roReceipt.Succeeded && roReceipt.ErrorCode == "E004" &&
                            ReadEntityLayer(hostDbA, handlesA["A04"]) == "3-污水管-规划新建",
                            "[E004 只读拦截] B.dwg 处于操作系统只读时准确返回 E004，且主图 A.dwg 保持原状零污染");
                    }
                    finally
                    {
                        File.SetAttributes(sandboxB, FileAttributes.Normal);
                    }

                    // --- 执行 CASE-01 (A现状400, B400, C400 -> A无调整不建块, B.SJLY='1') ---
                    var ctx01 = MakeExecContext(handlesA["A01"], PlanPipeCategory.Existing, "400", handlesB["B01"], "400", sandboxB, handleC, "400");
                    var rec01 = executor.ExecuteCandidate(hostDbA, ctx01, engine.Evaluate(ctx01).PrimaryRecommendation, sandboxB, roleRegistry: roleRegistry, surveyDwgPath: sandboxC);
                    AssertTrue(
                        rec01.Succeeded &&
                        ReadEntityLayer(hostDbA, handlesA["A01"]) == "0污水-已核实无调整" &&
                        rec01.CreatedPlanABlockId.IsNull &&
                        Math.Abs(rec01.PlanALengthAfter - 100.0) < 1e-6,
                        "[CASE-01 执行] A01 移入 0污水-已核实无调整(线长100m不变、不建新块)，同步更新 B01.SJLY='1'");

                    // --- 执行 CASE-02 (A现状400 > C200 -> A需新增 + 新建 ws 块 GHZT='待补测现状管'/WIDTH=400/SJLY='3') ---
                    var ctx02 = MakeExecContext(handlesA["A02"], PlanPipeCategory.Existing, "400", null, null, sandboxB, handleC, "200");
                    var rec02 = executor.ExecuteCandidate(hostDbA, ctx02, engine.Evaluate(ctx02).PrimaryRecommendation, sandboxB, roleRegistry: roleRegistry, surveyDwgPath: sandboxC);
                    AssertTrue(
                        rec02.Succeeded &&
                        ReadEntityLayer(hostDbA, handlesA["A02"]) == "0污水-已核实需新增" &&
                        !rec02.CreatedPlanABlockId.IsNull &&
                        rec02.WrittenPlanAAttributes["GHZT"] == "待补测现状管" &&
                        rec02.WrittenPlanAAttributes["WIDTH"] == "400" &&
                        rec02.WrittenPlanAAttributes["SJLY"] == "3",
                        "[CASE-02 执行] A02 移入 0污水-已核实需新增，克隆模板新建 ws 块(GHZT='待补测现状管', WIDTH='400', SJLY='3')");

                    // --- 执行 CASE-03 (A规划改建700 > C500 -> A需新增 + 新建 ws 块 GHZT='规划改建'/WIDTH=700/YWIDTH=500/SJLY='3') ---
                    var ctx03 = MakeExecContext(handlesA["A03"], PlanPipeCategory.PlanExpand, "700", null, null, sandboxB, handleC, "500");
                    var rec03 = executor.ExecuteCandidate(hostDbA, ctx03, engine.Evaluate(ctx03).PrimaryRecommendation, sandboxB, roleRegistry: roleRegistry, surveyDwgPath: sandboxC);
                    AssertTrue(
                        rec03.Succeeded &&
                        ReadEntityLayer(hostDbA, handlesA["A03"]) == "0污水-已核实需新增" &&
                        rec03.WrittenPlanAAttributes["GHZT"] == "规划改建" &&
                        rec03.WrittenPlanAAttributes["WIDTH"] == "700" &&
                        rec03.WrittenPlanAAttributes["YWIDTH"] == "500" &&
                        rec03.WrittenPlanAAttributes["SJLY"] == "3",
                        "[CASE-03 执行] A03 移入 0污水-已核实需新增，新建 ws 块准确写入 YWIDTH='500', GHZT='规划改建', SJLY='3'");

                    // --- 执行 CASE-04 (A500 == B500 -> A无调整, B.WIDTH=500 不变, B.SJLY='1') ---
                    var ctx04 = MakeExecContext(handlesA["A04"], PlanPipeCategory.PlanNew, "500", handlesB["B04"], "500", sandboxB, null, null);
                    var rec04 = executor.ExecuteCandidate(hostDbA, ctx04, engine.Evaluate(ctx04).PrimaryRecommendation, sandboxB, roleRegistry: roleRegistry);
                    AssertTrue(
                        rec04.Succeeded &&
                        ReadEntityLayer(hostDbA, handlesA["A04"]) == "0污水-已核实无调整" &&
                        rec04.PreviousBAttributesAfter["WIDTH"] == "500" &&
                        rec04.PreviousBAttributesAfter["SJLY"] == "1",
                        "[CASE-04 执行] A04 移入 0污水-已核实无调整，B04 原块 WIDTH='500' 保持不变且 SJLY='1'");

                    // --- 执行 CASE-05 (确认无 B 无 C -> A需新增, 新建块 GHZT='规划新建'/WIDTH=500/SJLY='3') ---
                    var ctx05 = MakeExecContext(handlesA["A05"], PlanPipeCategory.PlanNew, "500", null, null, sandboxB, null, null);
                    var rec05 = executor.ExecuteCandidate(hostDbA, ctx05, engine.Evaluate(ctx05).PrimaryRecommendation, sandboxB, roleRegistry: roleRegistry);
                    AssertTrue(
                        rec05.Succeeded &&
                        ReadEntityLayer(hostDbA, handlesA["A05"]) == "0污水-已核实需新增" &&
                        rec05.WrittenPlanAAttributes["GHZT"] == "规划新建" &&
                        rec05.WrittenPlanAAttributes["WIDTH"] == "500" &&
                        rec05.WrittenPlanAAttributes["SJLY"] == "3",
                        "[CASE-05 执行] A05 移入 0污水-已核实需新增，新建 ws 块(GHZT='规划新建', WIDTH='500', SJLY='3')");

                    // --- 执行 CASE-06 (A500 > B300 -> A有调整, 更新 B06 块 WIDTH: 300->500, SJLY='2') ---
                    var ctx06 = MakeExecContext(handlesA["A06"], PlanPipeCategory.PlanNew, "500", handlesB["B06"], "300", sandboxB, null, null);
                    var rec06 = executor.ExecuteCandidate(hostDbA, ctx06, engine.Evaluate(ctx06).PrimaryRecommendation, sandboxB, roleRegistry: roleRegistry);
                    AssertTrue(
                        rec06.Succeeded &&
                        ReadEntityLayer(hostDbA, handlesA["A06"]) == "0污水-已核实有调整" &&
                        rec06.PreviousBAttributesBefore["WIDTH"] == "300" &&
                        rec06.PreviousBAttributesAfter["WIDTH"] == "500" &&
                        rec06.PreviousBAttributesAfter["SJLY"] == "2",
                        "[CASE-06 执行] A06 移入 0污水-已核实有调整，实时写回 B06 原 ws 块 WIDTH: 300->500, SJLY='2'");

                    // --- 执行 CASE-07 (A700 < B1000 且确认无 C -> A有调整+新块700/SJLY=2，旧 B07 转 0污水-待补测现状管且保留原 WIDTH=1000) ---
                    var ctx07 = MakeExecContext(handlesA["A07"], PlanPipeCategory.PlanExpand, "700", handlesB["B07"], "1000", sandboxB, null, null);
                    var rec07 = executor.ExecuteCandidate(hostDbA, ctx07, engine.Evaluate(ctx07).PrimaryRecommendation, sandboxB, roleRegistry: roleRegistry);
                    AssertTrue(
                        rec07.Succeeded &&
                        ReadEntityLayer(hostDbA, handlesA["A07"]) == "0污水-已核实有调整" &&
                        rec07.WrittenPlanAAttributes["WIDTH"] == "700" &&
                        rec07.WrittenPlanAAttributes["SJLY"] == "2" &&
                        rec07.PreviousBAfterLayer == "0污水-待补测现状管" &&
                        rec07.PreviousBAttributesAfter["WIDTH"] == "1000",
                        "[CASE-07 执行] A07 移入 0污水-已核实有调整并建新块(700/SJLY=2)，旧 B07 转待补测现状管且原块 WIDTH=1000 不被覆盖");

                    // --- 执行 CASE-08 (A700 < B1000 且 A==C(700) -> A需新增+新块700/SJLY=3，旧 B08 及原块转 0污水-已入库管线删除且不物理删图) ---
                    var ctx08 = MakeExecContext(handlesA["A08"], PlanPipeCategory.PlanExpand, "700", handlesB["B08"], "1000", sandboxB, handleC, "700");
                    var rec08 = executor.ExecuteCandidate(hostDbA, ctx08, engine.Evaluate(ctx08).PrimaryRecommendation, sandboxB, roleRegistry: roleRegistry, surveyDwgPath: sandboxC);
                    AssertTrue(
                        rec08.Succeeded &&
                        ReadEntityLayer(hostDbA, handlesA["A08"]) == "0污水-已核实需新增" &&
                        rec08.WrittenPlanAAttributes["WIDTH"] == "700" &&
                        rec08.WrittenPlanAAttributes["SJLY"] == "3" &&
                        rec08.PreviousBAfterLayer == "0污水-已入库管线删除" &&
                        rec08.PreviousBBlockAfterLayer == "0污水-已入库管线删除",
                        "[CASE-08 执行] A08 移入 0污水-已核实需新增并建新块，旧 B08 管线及原块同步转入 '0污水-已入库管线删除'");

                    // --- 执行 CASE-09 (A规划改建400 <= C500 -> A入 0污水-规划已实施，不建新块) ---
                    var ctx09 = MakeExecContext(handlesA["A09"], PlanPipeCategory.PlanExpand, "400", null, null, sandboxB, handleC, "500");
                    var rec09 = executor.ExecuteCandidate(hostDbA, ctx09, engine.Evaluate(ctx09).PrimaryRecommendation, sandboxB, roleRegistry: roleRegistry, surveyDwgPath: sandboxC);
                    AssertTrue(
                        rec09.Succeeded &&
                        ReadEntityLayer(hostDbA, handlesA["A09"]) == "0污水-规划已实施" &&
                        rec09.CreatedPlanABlockId.IsNull,
                        "[CASE-09 执行] A09 移入 '0污水-规划已实施' 且不新建属性块");

                    // 卸载外部参照并将最新 A.dwg 保存落盘，模拟交付两份独立更新成果
                    xrefMgr.DetachReferenceXrefs(hostDbA);
                    string outFinalA = Path.Combine(tempDir, "Final_A.dwg");
                    hostDbA.SaveAs(outFinalA, DwgVersion.Current);

                    // --- 重新独立打开磁盘上的 Final_A.dwg、Sandbox_B.dwg、Sandbox_C.dwg 进行终态落盘核验 ---
                    using (var verifyA = new Database(false, true))
                    using (var verifyB = new Database(false, true))
                    {
                        verifyA.ReadDwgFile(outFinalA, FileOpenMode.OpenForReadAndAllShare, true, "");
                        verifyA.CloseInput(true);
                        verifyB.ReadDwgFile(sandboxB, FileOpenMode.OpenForReadAndAllShare, true, "");
                        verifyB.CloseInput(true);

                        var aNewLinks = linkAdapter.ResolveAndValidateDatabaseLinks(
                            verifyA,
                            new[] { "0污水-已核实需新增", "0污水-已核实有调整" },
                            new[] { "0污水-属性" });

                        var expectedNewBlockHandles = new[]
                        {
                            handlesA["A02"], handlesA["A03"], handlesA["A05"], handlesA["A07"], handlesA["A08"]
                        };
                        bool all5NewBlocksValid = expectedNewBlockHandles.All(h =>
                            aNewLinks.TryGetValue(h, out AttributeLinkResolution lr) &&
                            lr.IsValidUniqueLink &&
                            lr.Attributes.Count == 19);
                        bool case06NoDuplicateBlockInA =
                            aNewLinks.TryGetValue(handlesA["A06"], out AttributeLinkResolution lr06) &&
                            !lr06.IsValidUniqueLink;

                        AssertTrue(
                            aNewLinks.Count == 6 && all5NewBlocksValid && case06NoDuplicateBlockInA,
                            $"[Final_A.dwg 成果核验] A02/A03/A05/A07/A08 共 5 条建块管线 100% 满足 1线:1块 与 19 项属性，A06(CASE-06)不重复建块");

                        // 校验 B.dwg 中 B08 管线及原块确实保留在数据库中（IsErased=false）且位于删除标记层
                        ObjectId b08PipeId = CadMaintenanceExecutor.TryResolveObjectIdByHandle(verifyB, handlesB["B08"].PipeH);
                        ObjectId b08BlkId = CadMaintenanceExecutor.TryResolveObjectIdByHandle(verifyB, handlesB["B08"].BlockH);
                        bool b08PreservedNotErased;
                        using (OpenCloseTransaction trV = verifyB.TransactionManager.StartOpenCloseTransaction())
                        {
                            var pEnt = (Entity)trV.GetObject(b08PipeId, OpenMode.ForRead);
                            var bEnt = (BlockReference)trV.GetObject(b08BlkId, OpenMode.ForRead);
                            var b06Blk = (BlockReference)trV.GetObject(CadMaintenanceExecutor.TryResolveObjectIdByHandle(verifyB, handlesB["B06"].BlockH), OpenMode.ForRead);
                            var b06Attrs = GetBlockAttrs(trV, b06Blk);

                            b08PreservedNotErased =
                                !pEnt.IsErased && pEnt.Layer == "0污水-已入库管线删除" &&
                                !bEnt.IsErased && bEnt.Layer == "0污水-已入库管线删除" &&
                                b06Attrs["WIDTH"] == "500" && b06Attrs["SJLY"] == "2";
                        }
                        AssertTrue(
                            b08PreservedNotErased,
                            "[Sandbox_B.dwg 成果核验] B06 属性已更新落盘(500/SJLY=2)，B08 管线与原块均完整保留在删除标记层(未物理删除)");
                    }

                    // --- T18：校验勘测数据 C.dwg 二进制字节流与核查前 100% 一致（零写入只读保护） ---
                    byte[] afterBytesC = File.ReadAllBytes(sandboxC);
                    AssertTrue(
                        initialBytesC.SequenceEqual(afterBytesC),
                        "[T18 只读红线核验] 全流程执行后勘测数据 Sandbox_C.dwg 字节流 100% 零改动");

                    // =========================================================================
                    // Commit 8.8 专项验证：T15 幂等保护、乐观锁篡改拦截(E006)、T14 中途失败双库原子回滚、双库同步 Undo/Redo
                    // =========================================================================
                    Logger.Info("--- 验证 [Commit 8.8]：T15 幂等保护、乐观锁 E006、T14 异常原子回滚与双库同步 Undo/Redo ---");

                    // 1. T15 幂等保护：对已执行的 ctx05 再次触发执行，必须安全跳过且不产生第 2 个重复 ws 属性块
                    int groupCountBeforeRepeat = CountGroupsInDb(hostDbA);
                    var repeat05 = executor.ExecuteCandidate(hostDbA, ctx05, engine.Evaluate(ctx05).PrimaryRecommendation, sandboxB, roleRegistry: roleRegistry);
                    int groupCountAfterRepeat = CountGroupsInDb(hostDbA);
                    AssertTrue(
                        repeat05.Succeeded &&
                        repeat05.SkippedAsAlreadyExecuted &&
                        groupCountAfterRepeat == groupCountBeforeRepeat,
                        "[T15 幂等防重] 重复触发同一 ReviewId 时安全跳过，严禁重复创建第 2 个 ws 属性块或 Group");

                    // 2. 构造新测试对 A_UNDO(规划改建700) + B_UNDO(1000) + C(700) -> CASE-08，验证 T14 模拟异常回滚与完整 Undo/Redo
                    string hAUndo = CreatePlanPolyline(hostDbA, 0, 800, 100, 800, "3-污水管-规划扩建");
                    (string PipeH, string BlockH) pairBUndo = default;
                    xrefMgr.ExecuteWithUnloadedXref(hostDbA, sandboxB, sideDbB =>
                    {
                        pairBUndo = CreatePipeWithWsBlock(sideDbB, linkAdapter, wsProfile, 0, 800, "0污水-规划新建", "1000", "规划新建", "上版规划");
                    });

                    var ctxUndo = MakeExecContext(hAUndo, PlanPipeCategory.PlanExpand, "700", pairBUndo, "1000", sandboxB, handleC, "700");
                    ctxUndo.PlanA.LayerName = "3-污水管-规划扩建";
                    RuleEvaluationResult evalUndo = engine.Evaluate(ctxUndo);

                    // 2.1 T14 模拟主图写阶段中途抛异常：B.dwg 已完成修改后 A.dwg 注入异常，验证 A.dwg 与磁盘 B.dwg 100% 同步回滚！
                    executor.SimulatedPlanWriteFaultInjector = h => new InvalidOperationException("模拟主图写阶段故障");
                    MaintenanceExecutionReceipt failedMidReceipt;
                    try
                    {
                        failedMidReceipt = executor.ExecuteCandidate(hostDbA, ctxUndo, evalUndo.PrimaryRecommendation, sandboxB, roleRegistry: roleRegistry);
                    }
                    finally
                    {
                        executor.SimulatedPlanWriteFaultInjector = null;
                    }

                    string layerAAfterFault = ReadEntityLayer(hostDbA, hAUndo);
                    string layerBAfterFault = ReadExternalEntityLayer(sandboxB, pairBUndo.PipeH);
                    string layerBBlkAfterFault = ReadExternalEntityLayer(sandboxB, pairBUndo.BlockH);
                    AssertTrue(
                        !failedMidReceipt.Succeeded &&
                        failedMidReceipt.ErrorCode == "E006" &&
                        layerAAfterFault == "3-污水管-规划扩建" &&
                        layerBAfterFault == "0污水-规划新建" &&
                        layerBBlkAfterFault == "0污水-属性",
                        "[T14 / E006 跨库原子回滚] 模拟执行中途异常时输出 E006，A.dwg 与磁盘 B.dwg 100% 同步回滚无半成品残留");

                    // 2.2 乐观锁篡改检测：若快照记录图层与实际不符，前置拦截返回 E006
                    var staleCtx = MakeExecContext(hAUndo, PlanPipeCategory.PlanExpand, "700", pairBUndo, "1000", sandboxB, handleC, "700");
                    staleCtx.PlanA.LayerName = "3-污水管-现状"; // 与实际图层 "3-污水管-规划扩建" 不一致
                    var staleReceipt = executor.ExecuteCandidate(hostDbA, staleCtx, evalUndo.PrimaryRecommendation, sandboxB, roleRegistry: roleRegistry);
                    AssertTrue(
                        !staleReceipt.Succeeded && staleReceipt.ErrorCode == "E006",
                        "[乐观锁 E006] 核查后实体状态发生外部漂移时前置拦截返回 E006");

                    // 2.3 双库同步 Undo / Redo 往返闭环验证（通过 HybridUndoRedoManager + ExecuteMaintenanceCaseOperation）
                    var undoMgr = new HybridUndoRedoManager();
                    var issueUndo = new CheckIssueItem
                    {
                        IssueId = $"MaintainPipe:{hAUndo}:0",
                        RuleId = "MaintainPipe",
                        RuleName = "业务规则核查",
                        TargetObjectId = CadMaintenanceExecutor.TryResolveObjectIdByHandle(hostDbA, hAUndo),
                        TargetHandle = hAUndo,
                        LayerName = "3-污水管-规划扩建",
                        Status = IssueReviewStatus.ToRecheck,
                        Description = evalUndo.ObjectiveDescription,
                        Remark = evalUndo.ObjectiveDescription,
                        Solution = evalUndo.HelpSolution,
                        RulePayload = new MaintenanceIssuePayload
                        {
                            ReviewId = ctxUndo.ReviewId,
                            SpecialtyCode = "ws",
                            PreviousDwgPath = sandboxB,
                            SurveyDwgPath = sandboxC,
                            MatchContext = ctxUndo,
                            Evaluation = evalUndo
                        }
                    };

                    var maintOp = new ExecuteMaintenanceCaseOperation(
                        hostDbA,
                        new[] { issueUndo },
                        executor,
                        roleRegistry: roleRegistry);

                    // 正向执行
                    undoMgr.ExecuteOperation(maintOp);
                    bool afterExecOk =
                        issueUndo.Status == IssueReviewStatus.Resolved &&
                        ReadEntityLayer(hostDbA, hAUndo) == "0污水-已核实需新增" &&
                        ReadExternalEntityLayer(sandboxB, pairBUndo.PipeH) == "0污水-已入库管线删除" &&
                        ReadExternalEntityLayer(sandboxB, pairBUndo.BlockH) == "0污水-已入库管线删除";

                    // Ctrl+Z 撤销：A.dwg 回到原图层且擦除新块/Group，B.dwg 恢复至 0污水-规划新建 与 0污水-属性，面板行恢复为 ToRecheck
                    undoMgr.Undo();
                    bool afterUndoOk =
                        issueUndo.Status == IssueReviewStatus.ToRecheck &&
                        ReadEntityLayer(hostDbA, hAUndo) == "3-污水管-规划扩建" &&
                        ReadExternalEntityLayer(sandboxB, pairBUndo.PipeH) == "0污水-规划新建" &&
                        ReadExternalEntityLayer(sandboxB, pairBUndo.BlockH) == "0污水-属性" &&
                        !executor.IsReviewExecuted(ctxUndo.ReviewId);

                    // Ctrl+Y 重做：双库再次同步进入完成态
                    undoMgr.Redo();
                    bool afterRedoOk =
                        issueUndo.Status == IssueReviewStatus.Resolved &&
                        ReadEntityLayer(hostDbA, hAUndo) == "0污水-已核实需新增" &&
                        ReadExternalEntityLayer(sandboxB, pairBUndo.PipeH) == "0污水-已入库管线删除" &&
                        executor.IsReviewExecuted(ctxUndo.ReviewId);

                    AssertTrue(
                        afterExecOk && afterUndoOk && afterRedoOk,
                        "[双库同步 Undo/Redo] Execute -> Undo(Ctrl+Z) -> Redo(Ctrl+Y) 跨 A.dwg、磁盘 B.dwg 与四态面板 100% 可逆往返");

                    // =========================================================================
                    // Commit 8.9 专项验证：MaintenanceQualityChecker 六项必检、T17 长度守恒(含失衡 E007 捕获) 与 24 列审计报表导出
                    // =========================================================================
                    Logger.Info("--- 验证 [Commit 8.9]：T17 四类结果图层长度守恒校验(含 E007 失衡检测) 与 24 列审计 Excel/CSV 导出 ---");
                    {
                        var initialLengths = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                        foreach (string h in handlesA.Values)
                        {
                            initialLengths[h] = 100.0; // A01..A09 共 9 条 * 100m = 900m
                        }
                        initialLengths[hAUndo] = 100.0; // A_UNDO 100m -> 初始总长 1000.00m

                        var allExecReceipts = new[] { rec01, rec02, rec03, rec04, rec05, rec06, rec07, rec08, rec09 }
                            .Concat(maintOp.LastReceipts)
                            .ToList();

                        var qualityChecker = new MaintenanceQualityChecker(settings, linkAdapter);
                        MaintenanceQualityReport passReport = qualityChecker.VerifyOutcomes(
                            hostDbA,
                            initialLengths,
                            allExecReceipts,
                            previousDwgPath: sandboxB);

                        AssertTrue(
                            passReport.IsAllPassed &&
                            passReport.IsLengthConserved &&
                            Math.Abs(passReport.FourResultLayersTotalLengthMeters - 1000.0) < 1e-4 &&
                            Math.Abs(passReport.LengthDeltaMeters) < 1e-4,
                            $"[T17 长度守恒通过] 10 条规划管全量归入四类结果层，总长={passReport.FourResultLayersTotalLengthMeters:F2}m == 初始总长 1000.00m，六项必检全绿");

                        // 模拟初始长度预期不一致（如某管线被截短丢失 15m），验证必检器精准捕获 E007
                        var tamperedInitialLengths = new Dictionary<string, double>(initialLengths, StringComparer.OrdinalIgnoreCase)
                        {
                            [handlesA["A01"]] = 115.0
                        };
                        MaintenanceQualityReport failReport = qualityChecker.VerifyOutcomes(
                            hostDbA,
                            tamperedInitialLengths,
                            allExecReceipts,
                            previousDwgPath: sandboxB);

                        AssertTrue(
                            !failReport.IsLengthConserved &&
                            failReport.PrimaryErrorCode == "E007" &&
                            failReport.LengthAnomalyHandles.Any(x => x.StartsWith(handlesA["A01"])),
                            "[T17 / E007 长度失衡拦截] 当结果层累计长度与初始总长超容差时，精准返回 E007 并定位异常管线句柄");

                        // 验证 24 列审计日志构建与免弹窗 Excel(.xlsx) + UTF-8 BOM CSV(.csv) 报表导出
                        var auditLogger = new MaintenanceAuditLogger("TEST_BATCH_2026");
                        foreach (MaintenanceExecutionReceipt r in allExecReceipts)
                        {
                            auditLogger.LogExecution(null, r);
                        }

                        var extraSheets = new List<process_pipeline.Utils.GenericTabularSheetData>
                        {
                            MaintenanceAuditLogger.BuildLengthAccountingSheetData(passReport),
                            auditLogger.BuildAuditSheetData(new[] { issueUndo })
                        };

                        string xlsxPath = Path.Combine(tempDir, "维护成果审计报表.xlsx");
                        string csvPath = Path.Combine(tempDir, "维护成果审计报表.csv");

                        process_pipeline.Utils.CheckReportExporter.ExportToExcelXlsx(
                            xlsxPath,
                            Array.Empty<process_pipeline.Utils.CheckReportSheetData>(),
                            progress: null,
                            extraTabularSheets: extraSheets);

                        process_pipeline.Utils.CheckReportExporter.ExportToCsv(
                            csvPath,
                            Array.Empty<process_pipeline.Utils.CheckReportSheetData>(),
                            progress: null,
                            extraTabularSheets: extraSheets);

                        byte[] csvBytes = File.Exists(csvPath) ? File.ReadAllBytes(csvPath) : Array.Empty<byte>();
                        string csvContent = File.Exists(csvPath) ? File.ReadAllText(csvPath, System.Text.Encoding.UTF8) : string.Empty;
                        bool hasUtf8Bom = csvBytes.Length >= 3 && csvBytes[0] == 0xEF && csvBytes[1] == 0xBB && csvBytes[2] == 0xBF;

                        AssertTrue(
                            File.Exists(xlsxPath) && new FileInfo(xlsxPath).Length > 1000 &&
                            File.Exists(csvPath) && hasUtf8Bom &&
                            csvContent.Contains("四类A结果长度核算") &&
                            csvContent.Contains("动态维护审计日志") &&
                            auditLogger.Records.Count == 10 &&
                            MaintenanceAuditRecord.Standard24Headers.Length == 24,
                            "[24列审计与双格式报表导出] 成功无弹窗导出含长度守恒核算表与 24 列审计日志的 .xlsx 工作簿及 UTF-8 BOM .csv 文件");
                    }

                    // =========================================================================
                    // Commit 8.10 专项验证：MAINTAINPIPE 调度、三方瞬态高亮、MainCheckWindowViewModel 人机确认/二次确认/批量执行/质量核验闭环
                    // =========================================================================
                    Logger.Info("--- 验证 [Commit 8.10]：MAINTAINPIPE 正式规则调度与 MainCheckWindowViewModel 人机交互全链路闭环 ---");
                    {
                        string vmSandboxA = Path.Combine(tempDir, "VM_A.dwg");
                        string vmSandboxB = Path.Combine(tempDir, "VM_B.dwg");
                        string vmSandboxC = Path.Combine(tempDir, "VM_C.dwg");

                        using (var tplDb = new Database(false, true))
                        {
                            tplDb.ReadDwgFile(templatePrevDwg, FileOpenMode.OpenForReadAndAllShare, true, "");
                            tplDb.CloseInput(true);

                            using (var dbB = new Database(true, true))
                            {
                                linkAdapter.EnsureSpecialtyTemplateReady(dbB, tplDb, wsProfile);
                                CreatePipeWithWsBlock(dbB, linkAdapter, wsProfile, 0, 0, "0污水-规划新建", "1000", "规划新建", "上版规划");
                                // Stage 10 Commit 10.3 新增：1 条存量规划管 B(y=400, DN600) + 1 条原现状管 B(y=600, DN400)
                                CreatePipeWithWsBlock(dbB, linkAdapter, wsProfile, 0, 400, "0污水-规划新建", "600", "规划新建", "上版规划");
                                CreatePipeWithWsBlock(dbB, linkAdapter, wsProfile, 0, 600, "0污水-待补测现状管", "400", "待补测现状管", "上版现状");
                                dbB.SaveAs(vmSandboxB, DwgVersion.Current);
                            }

                            using (var dbC = new Database(true, true))
                            {
                                // C 为空（模拟无同路由勘测管）
                                CreatePlanPolyline(dbC, 5000, 5000, 5100, 5000, "勘测管");
                                dbC.SaveAs(vmSandboxC, DwgVersion.Current);
                            }

                            using (var dbA = new Database(true, true))
                            {
                                // 1 条 A(y=0): 规划扩建 d700，与 B(1000) 同路由且无 C -> 确认无 C 后命中 CASE-07（需二次确认）
                                // 1 条 A(y=200): 规划新建 DN500，无 B 无 C -> 确认无 B 与 C 后命中 CASE-05
                                // 1 条 A(y=400): 存量规划新建管（无文字标注！），与 B(y=400, DN600) 1:1 同源 -> 自动继承 DN600 命中 CASE-04 进入待复核！
                                // 1 条 A(y=600): 原现状改画为规划扩建但漏标字 -> 防呆拦截为 Pending(E001)，补标 'd800' 增量重算后转入 ToRecheck(CASE-06)！
                                CreatePlanPolyline(dbA, 0, 0, 100, 0, "3-污水管-规划扩建", layerColorAci: 6);
                                AddPlanTextLabel(dbA, 50, 1.0, "d700", "3-标注-管线标注-规划扩建");
                                CreatePlanPolyline(dbA, 0, 200, 100, 200, "3-污水管-2025新建", layerColorAci: 1);
                                AddPlanTextLabel(dbA, 50, 201.0, "DN500", "2-管线名称-2025");
                                CreatePlanPolyline(dbA, 0, 400, 100, 400, "3-污水管-2025新建", layerColorAci: 1);
                                CreatePlanPolyline(dbA, 0, 600, 100, 600, "3-污水管-规划扩建", layerColorAci: 6);
                                dbA.SaveAs(vmSandboxA, DwgVersion.Current);
                            }
                        }

                        using (var vmDbA = new Database(false, true))
                        {
                            vmDbA.ReadDwgFile(vmSandboxA, FileOpenMode.OpenForReadAndAllShare, true, "");
                            vmDbA.CloseInput(true);

                            var session = DocumentSessionManager.GetOrCreateSession(vmDbA);
                            session.ClearAll();
                            session.DatasetContext.PreviousDataSource = new process_pipeline.Core.DataSource.DataSourceDescriptor
                            {
                                Kind = process_pipeline.Core.DataSource.DataSourceKind.ExternalDwgFile,
                                FilePath = vmSandboxB,
                                PipeLayers = new List<string>(wsProfile.PreviousPipeLayers),
                                AttachmentLayers = new List<string> { wsProfile.AttributeLayer }
                            };
                            session.DatasetContext.SurveyDataSource = new process_pipeline.Core.DataSource.DataSourceDescriptor
                            {
                                Kind = process_pipeline.Core.DataSource.DataSourceKind.ExternalDwgFile,
                                FilePath = vmSandboxC,
                                PipeLayers = new List<string> { "勘测管" }
                            };

                            var mainVm = new process_pipeline.Forms.MainCheckWindowViewModel();
                            var maintOption = mainVm.AvailableSingleRules.FirstOrDefault(r => r.RuleId == "MaintainPipe");
                            var qualOption = mainVm.AvailableSingleRules.FirstOrDefault(r => r.RuleId == "CheckQuality");
                            var curOption = mainVm.AvailableSingleRules.FirstOrDefault(r => r.RuleId == "CheckPlan");
                            bool noSurvPrevInUi = !mainVm.AvailableSingleRules.Any(r => r.RuleId == "MatchPipe" || r.RuleId == "CompareSegment");
                            AssertTrue(
                                mainVm.AvailableSingleRules.Count == 5 &&
                                noSurvPrevInUi &&
                                curOption != null &&
                                curOption.CommandName == "CHKCUR" &&
                                curOption.DisplayName == "1. 新版数据核查 (CHKCUR)" &&
                                maintOption != null &&
                                maintOption.CommandName == "CHKRULE" &&
                                maintOption.DisplayName == "4. 业务规则核查 (CHKRULE)" &&
                                !maintOption.IncludeInFullCheck &&
                                qualOption != null &&
                                qualOption.CommandName == "CHKQUAL" &&
                                qualOption.DisplayName == "5. 成果质量核验 (CHKQUAL)" &&
                                !qualOption.IncludeInFullCheck,
                                "[规则注册与UI精简] 工具栏下拉框包含 5 项带阶段序号 (1.CHKCUR ~ 5.CHKQUAL)，移出 CHKSURV/CHKPREV 并与 CHKBASE 解耦");

                            mainVm.SelectedSingleRule = maintOption;
                            var checkItems = mainVm.ExecuteRunSingleCheck(vmDbA, null, showPalette: false);
                            AssertTrue(checkItems.Count == 4 && mainVm.Rows.Count == 4,
                                $"[CHKRULE 单项核查] 成功扫描并加载 4 条动态维护记录至主核查面板");

                            // 0. 验证 Stage 10 Commit 10.3：
                            // - y=400 的无标字存量规划新建管已自动继承 B(DN600) 命中 CASE-04 进入【待复核(ToRecheck)】！
                            // - y=600 的原现状改扩建漏标管保留在【待核查(Pending, E001)】，补标 'd800' 并触发增量复核后自动升级进入【待复核(CASE-06)】！
                            var rowHomoCase04 = mainVm.Rows.First(r =>
                                r.SourceIssue.Status == IssueReviewStatus.ToRecheck &&
                                r.SourceIssue.Description.Contains("CASE-04") &&
                                r.SourceIssue.Description.Contains("继承上版:DN600"));
                            var rowUpgradedE001 = mainVm.Rows.First(r =>
                                r.SourceIssue.Status == IssueReviewStatus.Pending &&
                                r.SourceIssue.Description.Contains("[E001]"));

                            AssertTrue(
                                rowHomoCase04 != null && rowUpgradedE001 != null,
                                "[CHKRULE 同源继承与防呆分流] 无标字存量管直接进入【待复核(CASE-04, 继承B:DN600)】，原现状改扩建漏标拦截为【待核查(E001)】");

                            // 在主图 y=600 处补加文字标注 'd800'，验证 MaintainPipeService.GetAffectedTargetIds + CheckIncremental 实时刷新至 ToRecheck(CASE-06)
                            AddPlanTextLabel(vmDbA, 50, 601.0, "d800", "3-标注-管线标注-规划扩建");
                            var maintSvcForInc = session.ActiveRules.Values.OfType<process_pipeline.Commands.MaintainPipeService>().FirstOrDefault()
                                ?? new process_pipeline.Commands.MaintainPipeService(vmDbA);
                            using (OpenCloseTransaction trFindTxt = vmDbA.TransactionManager.StartOpenCloseTransaction())
                            {
                                BlockTable btT = (BlockTable)trFindTxt.GetObject(vmDbA.BlockTableId, OpenMode.ForRead);
                                BlockTableRecord msT = (BlockTableRecord)trFindTxt.GetObject(btT[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                                foreach (ObjectId oid in msT)
                                {
                                    if (trFindTxt.GetObject(oid, OpenMode.ForRead) is DBText dt && dt.TextString == "d800")
                                    {
                                        ObjectId[] affectedByTxt = maintSvcForInc.GetAffectedTargetIds(dt).ToArray();
                                        AssertTrue(
                                            affectedByTxt.Contains(rowUpgradedE001.SourceIssue.TargetObjectId),
                                            "[CHKRULE 文字增量追踪] MaintainPipeService.GetAffectedTargetIds 准确追踪到补加文字 'd800' 影响的规划管");
                                        break;
                                    }
                                }
                            }
                            maintSvcForInc.CheckIncremental(new List<ObjectId> { rowUpgradedE001.SourceIssue.TargetObjectId });
                            mainVm.UpdateFromIssueItems(session.GetAllIssueItems(), isIncremental: true);
                            var rowUpgradedCase06 = mainVm.Rows.First(r => r.SourceIssue.IssueId == rowUpgradedE001.SourceIssue.IssueId);
                            AssertTrue(
                                rowUpgradedCase06.SourceIssue.Status == IssueReviewStatus.ToRecheck &&
                                rowUpgradedCase06.SourceIssue.Description.Contains("CASE-06"),
                                "[CHKRULE 补标增量升级] 补齐规划扩建文字 'd800' 后，增量重算实时将 E001 待核查行升级为【待复核(CASE-06)】");

                            // 1. 选中无 B 无 C 的行，执行“确认无对应 B 与 C”，验证菜单上下文感知与状态自动转入 ToRecheck(CASE-05)
                            var rowCase05 = mainVm.Rows.First(r => r.Type == "3-污水管-2025新建" && r.SourceIssue.Status == IssueReviewStatus.Pending);
                            var rowCase07 = mainVm.Rows.First(r => r.Type == "3-污水管-规划扩建" && r.SourceIssue.Status == IssueReviewStatus.Pending);

                            mainVm.SetSelectedRows(new[] { rowCase05 }, syncCadSelection: false);
                            AssertTrue(
                                mainVm.ConfirmNoBAndNoCMenuVisibility == System.Windows.Visibility.Visible &&
                                mainVm.ReversePipeMenuVisibility == System.Windows.Visibility.Collapsed &&
                                mainVm.BindGroupMenuVisibility == System.Windows.Visibility.Collapsed,
                                "[右键菜单上下文感知] 选中 MaintainPipe 待核查行时仅展示动态维护配对项，彻底隐藏翻转流向与绑定Group等无关项");

                            mainVm.ConfirmNoBAndNoCCommand.Execute(null);
                            AssertTrue(
                                rowCase05.SourceIssue.Status == IssueReviewStatus.ToRecheck &&
                                mainVm.ExecuteMaintenanceMenuVisibility == System.Windows.Visibility.Visible &&
                                mainVm.ExecuteMaintenanceMenuHeader.Contains("CASE-05"),
                                $"[人工确认无 B/C -> 待复核] 确认后实时重评进入待复核，右键菜单动态显示 '{mainVm.ExecuteMaintenanceMenuHeader}'");

                            // 2. 选中 d700 < B(1000) 的行，确认无对应勘测 C -> 进入 ToRecheck(CASE-07，需二次确认)
                            mainVm.SetSelectedRows(new[] { rowCase07 }, syncCadSelection: false);
                            mainVm.ConfirmNoSurveyCCommand.Execute(null);
                            AssertTrue(
                                rowCase07.SourceIssue.Status == IssueReviewStatus.ToRecheck &&
                                mainVm.ExecuteMaintenanceMenuHeader.Contains("CASE-07"),
                                "[人工确认无 C -> CASE-07] 确认无对应勘测 C 后实时重评命中 CASE-07(待复核)");

                            // 3. 验证二次确认取消拦截与确认批量执行闭环
                            int secondaryPromptCount = 0;
                            mainVm.CustomMaintenanceConfirmationLauncher = (title, msg) =>
                            {
                                secondaryPromptCount++;
                                return false; // 第一次模拟点击“取消”
                            };

                            mainVm.SetSelectedRows(new[] { rowCase05, rowCase07 }, syncCadSelection: false);
                            mainVm.ExecuteSelectedMaintenanceCommand.Execute(null);
                            AssertTrue(
                                secondaryPromptCount == 1 &&
                                rowCase05.SourceIssue.Status == IssueReviewStatus.ToRecheck &&
                                rowCase07.SourceIssue.Status == IssueReviewStatus.ToRecheck,
                                "[二次确认取消保护] 包含 CASE-07/08 时触发二次确认弹窗，点击‘取消’后整批安全中止不改动任何数据");

                            // 第二次模拟点击“确定”，验证多选批量一次执行 CASE-04(同源无标字) + CASE-06(补标扩建) + CASE-05 + CASE-07 双图落盘！
                            mainVm.CustomMaintenanceConfirmationLauncher = (title, msg) =>
                            {
                                secondaryPromptCount++;
                                return true;
                            };
                            mainVm.SetSelectedRows(new[] { rowHomoCase04, rowUpgradedCase06, rowCase05, rowCase07 }, syncCadSelection: false);
                            mainVm.ExecuteSelectedMaintenanceCommand.Execute(null);

                            AssertTrue(
                                secondaryPromptCount == 2 &&
                                rowHomoCase04.SourceIssue.Status == IssueReviewStatus.Resolved &&
                                rowUpgradedCase06.SourceIssue.Status == IssueReviewStatus.Resolved &&
                                rowCase05.SourceIssue.Status == IssueReviewStatus.Resolved &&
                                rowCase07.SourceIssue.Status == IssueReviewStatus.Resolved,
                                "[多选批量确认执行] 二次确认通过后，含无标字同源管(CASE-04)在内的全部 4 行同步完成 A/B 双图修改并归档至【已修复】");

                            // 4. 验证主面板触发成果质量与长度守恒核验 + 附加工作表报表导出
                            var vmQuality = mainVm.ExecuteVerifyMaintenanceQuality(vmDbA);
                            string vmExportXlsx = Path.Combine(tempDir, "VM_完整核查与维护审计报表.xlsx");
                            bool vmExportOk = mainVm.ExecuteExportReport(vmExportXlsx);

                            AssertTrue(
                                vmQuality != null && vmQuality.IsAllPassed && vmQuality.IsLengthConserved &&
                                Math.Abs(vmQuality.FourResultLayersTotalLengthMeters - 400.0) < 1e-4 &&
                                vmExportOk && File.Exists(vmExportXlsx),
                                "[面板质量核验与一键导出闭环] 主面板质量与长度守恒核验通过(400.00m == 400.00m)，并成功导出含维护审计页的完整工作簿");

                            // =========================================================================
                            // 测试 13：验证 Stage 10 & Stage 11 统一命令行关键字菜单入口 CHK(6项核心含成果核验Q) + 后台保留 CHKSURV/CHKPREV + PT(3项)
                            // =========================================================================
                            var chkOpts = process_pipeline.Commands.UnifiedMenuCommands.CreateCheckKeywordOptions("Rule");
                            string chkDisplay = chkOpts.Keywords.GetDisplayString(true);
                            AssertTrue(
                                chkOpts.Keywords.Count == 6 &&
                                chkOpts.Keywords.Default == "Rule" &&
                                chkDisplay.Contains("基础核查(B)") &&
                                chkDisplay.Contains("业务规则(R)") &&
                                chkDisplay.Contains("成果核验(Q)") &&
                                chkDisplay.Contains("新版数据(C)") &&
                                chkDisplay.Contains("图属标注(T)") &&
                                chkDisplay.Contains("流向箭头(F)") &&
                                !chkDisplay.Contains("勘测管径") &&
                                !chkDisplay.Contains("上版管线"),
                                $"[CHK 统一核查菜单] 成功构建 6 项核心原生关键字菜单且记忆默认项 'Rule' ({chkDisplay})");

                            var ptOpts = process_pipeline.Commands.UnifiedMenuCommands.CreateToolKeywordOptions("Flip");
                            string ptDisplay = ptOpts.Keywords.GetDisplayString(true);
                            AssertTrue(
                                ptOpts.Keywords.Count == 3 &&
                                ptOpts.Keywords.Default == "Flip" &&
                                ptDisplay.Contains("反转管线(F)") &&
                                ptDisplay.Contains("按ID定位(H)") &&
                                ptDisplay.Contains("清空图层(C)"),
                                $"[PT 统一工具菜单] 成功构建 3 项原生关键字菜单且记忆默认项 'Flip' ({ptDisplay})");

                            // 验证 CHK 路由分发（单字母 'C' -> CHKCUR 新版数据核查）及后台命令 CHKSURV / CHKPREV 命令行保留
                            string flipTestHandle = CreatePlanPolyline(vmDbA, 500, 0, 620, 0, "3-污水管-2025新建", 1);
                            ObjectId flipTestId = CadMaintenanceExecutor.TryResolveObjectIdByHandle(vmDbA, flipTestHandle);
                            var dispatchedLayerIssues = process_pipeline.Commands.UnifiedMenuCommands.DispatchCheckKeyword(
                                vmDbA, null, "C", allowInteractiveDialog: false, showPalette: false);
                            bool hasCliChkSurv = typeof(process_pipeline.Commands.MatchPipe).GetMethods()
                                .SelectMany(m => m.GetCustomAttributes(typeof(CommandMethodAttribute), false).Cast<CommandMethodAttribute>())
                                .Any(a => string.Equals(a.GlobalName, "CHKSURV", StringComparison.OrdinalIgnoreCase));
                            bool hasCliChkPrev = typeof(process_pipeline.Commands.CompareSegment).GetMethods()
                                .SelectMany(m => m.GetCustomAttributes(typeof(CommandMethodAttribute), false).Cast<CommandMethodAttribute>())
                                .Any(a => string.Equals(a.GlobalName, "CHKPREV", StringComparison.OrdinalIgnoreCase));
                            bool hasCliChkBase = typeof(process_pipeline.Commands.CheckPipeCommands).GetMethods()
                                .SelectMany(m => m.GetCustomAttributes(typeof(CommandMethodAttribute), false).Cast<CommandMethodAttribute>())
                                .Any(a => string.Equals(a.GlobalName, "CHKBASE", StringComparison.OrdinalIgnoreCase));
                            bool hasCliChkCur = typeof(process_pipeline.Commands.CheckPlanDataCommands).GetMethods()
                                .SelectMany(m => m.GetCustomAttributes(typeof(CommandMethodAttribute), false).Cast<CommandMethodAttribute>())
                                .Any(a => string.Equals(a.GlobalName, "CHKCUR", StringComparison.OrdinalIgnoreCase));
                            AssertTrue(
                                dispatchedLayerIssues != null &&
                                hasCliChkBase && hasCliChkCur && hasCliChkSurv && hasCliChkPrev &&
                                process_pipeline.Commands.UnifiedMenuCommands.ResolveRuleIdFromCheckKeyword("C") == "CheckPlan" &&
                                process_pipeline.Commands.UnifiedMenuCommands.ResolveRuleIdFromCheckKeyword("R") == "MaintainPipe" &&
                                process_pipeline.Commands.UnifiedMenuCommands.ResolveRuleIdFromCheckKeyword("S") == "MatchPipe" &&
                                process_pipeline.Commands.UnifiedMenuCommands.ResolveRuleIdFromCheckKeyword("P") == "CompareSegment",
                                "[CHK 路由与后台命令保留] 快捷键 B/R/C/T/F 准确分发，且命令行保留 CHKBASE/CHKCUR/CHKSURV/CHKPREV 直达入口");

                            // 验证 PT -> 反转管线(F) 预选集透传（无需二次框选直接反转多段线起终点）
                            Point3d beforeStart, beforeEnd, afterStart, afterEnd;
                            using (OpenCloseTransaction trRead1 = vmDbA.TransactionManager.StartOpenCloseTransaction())
                            {
                                var cv = (Curve)trRead1.GetObject(flipTestId, OpenMode.ForRead);
                                beforeStart = cv.StartPoint;
                                beforeEnd = cv.EndPoint;
                            }

                            Database prevWorkingForPt = HostApplicationServices.WorkingDatabase;
                            try
                            {
                                HostApplicationServices.WorkingDatabase = vmDbA;
                                bool ptDispatched = process_pipeline.Commands.UnifiedMenuCommands.DispatchToolKeyword(
                                    vmDbA, null, "F", new[] { flipTestId });
                                AssertTrue(ptDispatched, "[PT 路由分发] 单字母 'F' 成功分发至 ReversePolylineService");
                            }
                            finally
                            {
                                if (prevWorkingForPt != null)
                                    HostApplicationServices.WorkingDatabase = prevWorkingForPt;
                            }

                            using (OpenCloseTransaction trRead2 = vmDbA.TransactionManager.StartOpenCloseTransaction())
                            {
                                var cv = (Curve)trRead2.GetObject(flipTestId, OpenMode.ForRead);
                                afterStart = cv.StartPoint;
                                afterEnd = cv.EndPoint;
                            }

                            AssertTrue(
                                beforeStart.DistanceTo(afterEnd) < 1e-4 && beforeEnd.DistanceTo(afterStart) < 1e-4,
                                "[PT 预选集透传] 先选管线再执行 PT -> 反转管线(F) 成功直接翻转多段线起终点");

                            // =========================================================================
                            // 测试 14：验证 Stage 9 Commit 9.3 确认数据源/跨图核查自动挂载 Overlay Xref 及工具栏底图快捷显隐切换
                            // =========================================================================
                            // 14.0 回归校验：Document.Database 每次访问均创建新托管包装实例（ReferenceEquals 恒为 false），
                            // 必须通过 WorkbenchXrefManager.IsSameDatabase 比较底层 UnmanagedObject 指针以保证实机自动挂载与 DocumentLock 100% 生效
                            Database docDbWrap1 = Doc?.Database;
                            Database docDbWrap2 = Doc?.Database;
                            if (docDbWrap1 != null && docDbWrap2 != null)
                            {
                                AssertTrue(
                                    !ReferenceEquals(docDbWrap1, docDbWrap2) &&
                                    WorkbenchXrefManager.IsSameDatabase(docDbWrap1, docDbWrap2) &&
                                    !WorkbenchXrefManager.IsSameDatabase(docDbWrap1, vmDbA),
                                    "[底层指针等价性防漏锁] Document.Database 双次包装实例通过 IsSameDatabase 精确识别同一 AcDbDatabase* 指针且与后台库严格区分");
                            }

                            CheckPipelineCoordinator.ForceAutoAttachOverlayXrefsForTesting = true;
                            try
                            {
                                var xrefTestVm = new process_pipeline.Forms.MainCheckWindowViewModel();
                                xrefTestVm.CustomDataSourceDialogLauncher = dsVm =>
                                {
                                    dsVm.PreviousExternalFilePath = vmSandboxB;
                                    dsVm.SurveyExternalFilePath = vmSandboxC;
                                    return dsVm.ConfirmAndSave();
                                };

                                // 14.1 点击【数据源】确认后立即自动挂载 REF_上版数据 与 REF_勘测数据，且工具栏状态为可见 (IsReferenceXrefVisible = true)
                                xrefTestVm.ExecuteOpenDataSourceSettings(vmDbA);
                                var xrefMgr93 = new WorkbenchXrefManager();
                                var sumAfterDs = xrefMgr93.GetReferenceXrefVisibilitySummary(vmDbA);
                                AssertTrue(
                                    sumAfterDs.AttachedCount == 2 &&
                                    sumAfterDs.VisibleCount == 2 &&
                                    xrefTestVm.IsReferenceXrefVisible &&
                                    xrefTestVm.ReferenceXrefToolTipText.Contains("已显示"),
                                    $"[数据源确认自动挂载] 确认数据源后立即自动挂载并显示 2 个 Overlay Xref ({string.Join(",", sumAfterDs.AttachedNames)})");

                                // 14.2 点击工具栏【参考底图】按钮：基于原生 LAYER 图层开关 (LayerTableRecord.IsOff) 切换显隐，且始终保持 BlockReference.Visible = true 不锁死 LAYER
                                bool afterHide = xrefTestVm.ExecuteToggleReferenceXrefs(vmDbA);
                                bool vmVisibleAfterHide = xrefTestVm.IsReferenceXrefVisible;
                                var sumAfterHide = xrefMgr93.GetReferenceXrefVisibilitySummary(vmDbA);

                                bool allXrefBlockRefsRemainVisible = true;
                                bool allXrefLayersTurnedOff = true;
                                ObjectId onePrevDepLayerId = ObjectId.Null;
                                ObjectId onePrevAttrDepLayerId = ObjectId.Null;
                                using (OpenCloseTransaction trInspect = vmDbA.TransactionManager.StartOpenCloseTransaction())
                                {
                                    BlockTable btInsp = (BlockTable)trInspect.GetObject(vmDbA.BlockTableId, OpenMode.ForRead);
                                    BlockTableRecord msInsp = (BlockTableRecord)trInspect.GetObject(btInsp[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                                    foreach (ObjectId eid in msInsp)
                                    {
                                        if (eid.IsNull || eid.IsErased) continue;
                                        if (trInspect.GetObject(eid, OpenMode.ForRead, false) is BlockReference brInsp)
                                        {
                                            BlockTableRecord refBtr = (BlockTableRecord)trInspect.GetObject(brInsp.BlockTableRecord, OpenMode.ForRead);
                                            if ((refBtr.IsFromExternalReference || refBtr.IsFromOverlayReference) && !brInsp.Visible)
                                            {
                                                allXrefBlockRefsRemainVisible = false;
                                            }
                                        }
                                    }

                                    LayerTable ltInsp = (LayerTable)trInspect.GetObject(vmDbA.LayerTableId, OpenMode.ForRead);
                                    foreach (ObjectId lid in ltInsp)
                                    {
                                        if (lid.IsNull || lid.IsErased) continue;
                                        var ltrInsp = (LayerTableRecord)trInspect.GetObject(lid, OpenMode.ForRead);
                                        if (WorkbenchXrefManager.IsXrefDependentLayerName(ltrInsp.Name))
                                        {
                                            if (!ltrInsp.IsOff)
                                                allXrefLayersTurnedOff = false;
                                            if (ltrInsp.Name.StartsWith(WorkbenchXrefManager.DefaultPreviousXrefName + "|", StringComparison.OrdinalIgnoreCase))
                                            {
                                                if (ltrInsp.Name.IndexOf("属性", StringComparison.OrdinalIgnoreCase) >= 0)
                                                    onePrevAttrDepLayerId = lid;
                                                else if (onePrevDepLayerId.IsNull)
                                                    onePrevDepLayerId = lid;
                                            }
                                        }
                                    }
                                }

                                // 模拟用户在隐藏状态下打开原生 LAYER 管理器局部点亮 1 个子图层：按钮状态自动联动变为已显示 (IsReferenceXrefVisible = true)
                                if (!onePrevDepLayerId.IsNull)
                                {
                                    Database prevWLayer = HostApplicationServices.WorkingDatabase;
                                    try
                                    {
                                        HostApplicationServices.WorkingDatabase = vmDbA;
                                        using (Transaction trManualLayer = vmDbA.TransactionManager.StartTransaction())
                                        {
                                            var ltrSingle = (LayerTableRecord)trManualLayer.GetObject(onePrevDepLayerId, OpenMode.ForWrite);
                                            ltrSingle.IsOff = false;
                                            trManualLayer.Commit();
                                        }
                                    }
                                    finally
                                    {
                                        if (prevWLayer != null) HostApplicationServices.WorkingDatabase = prevWLayer;
                                    }
                                }
                                xrefTestVm.RefreshReferenceXrefState(vmDbA);
                                bool vmVisibleAfterPartialLayerOn = xrefTestVm.IsReferenceXrefVisible;
                                var sumAfterSingleLayerOn = xrefMgr93.GetReferenceXrefVisibilitySummary(vmDbA);

                                // 模拟用户在全开状态下通过 LAYER 单独关掉 1 个图层（不影响按钮保持显示态），随后通过弹窗按钮执行“隐藏 -> 显示”，验证全部外部参照图层均被重新全部打开
                                xrefMgr93.SetReferenceXrefsVisibility(vmDbA, visible: true);
                                if (!onePrevAttrDepLayerId.IsNull)
                                {
                                    Database prevWLayer2 = HostApplicationServices.WorkingDatabase;
                                    try
                                    {
                                        HostApplicationServices.WorkingDatabase = vmDbA;
                                        using (Transaction trManualOff = vmDbA.TransactionManager.StartTransaction())
                                        {
                                            var ltrAttr = (LayerTableRecord)trManualOff.GetObject(onePrevAttrDepLayerId, OpenMode.ForWrite);
                                            ltrAttr.IsOff = true;
                                            trManualOff.Commit();
                                        }
                                    }
                                    finally
                                    {
                                        if (prevWLayer2 != null) HostApplicationServices.WorkingDatabase = prevWLayer2;
                                    }
                                }

                                xrefTestVm.RefreshReferenceXrefState(vmDbA);
                                bool vmStaysVisibleOnPartialOff = xrefTestVm.IsReferenceXrefVisible;
                                xrefTestVm.ExecuteToggleReferenceXrefs(vmDbA); // 弹窗按钮全部隐藏
                                bool afterShowAgain = xrefTestVm.ExecuteToggleReferenceXrefs(vmDbA); // 弹窗按钮全部显示（所有外部参考图层全部打开）
                                bool vmVisibleAfterShow = xrefTestVm.IsReferenceXrefVisible;
                                var sumAfterShow = xrefMgr93.GetReferenceXrefVisibilitySummary(vmDbA);

                                bool allXrefLayersTurnedBackOn = true;
                                Database prevWLayer3 = HostApplicationServices.WorkingDatabase;
                                try
                                {
                                    HostApplicationServices.WorkingDatabase = vmDbA;
                                    using (Transaction trTurnAllOffInLayer = vmDbA.TransactionManager.StartTransaction())
                                    {
                                        LayerTable ltVerify = (LayerTable)trTurnAllOffInLayer.GetObject(vmDbA.LayerTableId, OpenMode.ForRead);
                                        foreach (ObjectId lid in ltVerify)
                                        {
                                            if (lid.IsNull || lid.IsErased) continue;
                                            var ltrV = (LayerTableRecord)trTurnAllOffInLayer.GetObject(lid, OpenMode.ForRead);
                                            if (WorkbenchXrefManager.IsXrefDependentLayerName(ltrV.Name))
                                            {
                                                if (ltrV.IsOff)
                                                {
                                                    allXrefLayersTurnedBackOn = false;
                                                }
                                                ltrV.UpgradeOpen();
                                                ltrV.IsOff = true; // 模拟用户在 LAYER 管理器中手动把所有外部参照图层全部关闭
                                            }
                                        }
                                        trTurnAllOffInLayer.Commit();
                                    }
                                }
                                finally
                                {
                                    if (prevWLayer3 != null) HostApplicationServices.WorkingDatabase = prevWLayer3;
                                }
                                xrefTestVm.RefreshReferenceXrefState(vmDbA);
                                bool vmAutoTurnsOffWhenAllLayerClosed = !xrefTestVm.IsReferenceXrefVisible;
                                xrefMgr93.SetReferenceXrefsVisibility(vmDbA, visible: true);
                                xrefTestVm.RefreshReferenceXrefState(vmDbA);

                                AssertTrue(
                                    !afterHide && !vmVisibleAfterHide && sumAfterHide.AttachedCount == 2 && sumAfterHide.VisibleCount == 0 &&
                                    allXrefBlockRefsRemainVisible && allXrefLayersTurnedOff &&
                                    (onePrevDepLayerId.IsNull || (sumAfterSingleLayerOn.VisibleCount == 1 && vmVisibleAfterPartialLayerOn)) &&
                                    vmStaysVisibleOnPartialOff &&
                                    afterShowAgain && vmVisibleAfterShow && sumAfterShow.VisibleCount == 2 &&
                                    allXrefLayersTurnedBackOn && vmAutoTurnsOffWhenAllLayerClosed,
                                    "[工具栏底图全开全关与原生LAYER联动] 按钮严格控制全部打开/全部隐藏，LAYER 局部开关不影响按钮，LAYER 全关或从全关局部打开时按钮精准联动");

                                // 14.3 卸载外部参照后，再跑单项跨图核查 CHKSURV 自动挂载两套参考底图（REF_上版数据 + REF_勘测数据）
                                int detached93 = xrefTestVm.ExecuteDetachMaintenanceXrefs(vmDbA);
                                AssertTrue(detached93 == 2 && !xrefTestVm.IsReferenceXrefVisible,
                                    "[卸载外部参照状态同步] 卸载后工具栏底图按钮自动复位为未挂载态");

                                CheckPipelineCoordinator.ExecuteSingleRule(
                                    vmDbA,
                                    null,
                                    process_pipeline.Commands.MatchPipeService.DefaultRuleId,
                                    out _,
                                    allowInteractiveDialog: false,
                                    showPalette: false);
                                var sumAfterSurvOnly = xrefMgr93.GetReferenceXrefVisibilitySummary(vmDbA);
                                AssertTrue(
                                    sumAfterSurvOnly.AttachedCount == 2 &&
                                    sumAfterSurvOnly.VisibleCount == 2 &&
                                    sumAfterSurvOnly.AttachedNames.Contains(WorkbenchXrefManager.DefaultPreviousXrefName) &&
                                    sumAfterSurvOnly.AttachedNames.Contains(WorkbenchXrefManager.DefaultSurveyXrefName),
                                    "[跨图核查自动挂载双底图] 单跑 CHKSURV(勘测管径核查) 时自动挂载 REF_上版数据 与 REF_勘测数据 两套底图");

                                // 14.4 回归测试：当外部参考 DWG 内部自身带有断链嵌套 Attach Xref（复现 盐田初始.dwg 触发 OverlayXref 抛 eFileAccessErr 场景）时，自动净化挂载不报错
                                string brokenNestedHolderPath = Path.Combine(tempDir, "VM_含断链嵌套参照_上版.dwg");
                                File.Copy(vmSandboxB, brokenNestedHolderPath, overwrite: true);
                                string missingChildPath = Path.Combine(tempDir, "临时子参照_随后删除.dwg");
                                File.Copy(vmSandboxC, missingChildPath, overwrite: true);
                                using (var holderDb = new Database(false, true))
                                {
                                    holderDb.ReadDwgFile(brokenNestedHolderPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                                    holderDb.CloseInput(true);
                                    Database prevW = HostApplicationServices.WorkingDatabase;
                                    try
                                    {
                                        HostApplicationServices.WorkingDatabase = holderDb;
                                        holderDb.AttachXref(missingChildPath, "BROKEN_CHILD_ATTACH");
                                        string tmpSave = brokenNestedHolderPath + ".tmp";
                                        holderDb.SaveAs(tmpSave, DwgVersion.Current);
                                        File.Copy(tmpSave, brokenNestedHolderPath, overwrite: true);
                                        File.Delete(tmpSave);
                                    }
                                    finally
                                    {
                                        if (prevW != null) HostApplicationServices.WorkingDatabase = prevW;
                                    }
                                }
                                File.Delete(missingChildPath); // 删除子参照，制造真实断链嵌套 Attach Xref

                                xrefTestVm.ExecuteDetachMaintenanceXrefs(vmDbA);
                                session.DatasetContext.PreviousDataSource.FilePath = brokenNestedHolderPath;
                                bool toggleOnBrokenNestedOk = xrefTestVm.ExecuteToggleReferenceXrefs(vmDbA);
                                var sumAfterBrokenNested = xrefMgr93.GetReferenceXrefVisibilitySummary(vmDbA);
                                AssertTrue(
                                    toggleOnBrokenNestedOk &&
                                    sumAfterBrokenNested.AttachedCount == 2 &&
                                    sumAfterBrokenNested.VisibleCount == 2 &&
                                    xrefMgr93.LastWarnings.Count == 0,
                                    "[含断链嵌套参照防 eFileAccessErr] 外部 DWG 含丢失嵌套附着参照时自动剥离净化并成功挂载双底图，零未处理异常");
                            }
                            finally
                            {
                                CheckPipelineCoordinator.ForceAutoAttachOverlayXrefsForTesting = false;
                            }
                        }
                    }

                    // =========================================================================
                    // Stage 11 Commit 11.1 专项验证：入库前自由改形长度同步、已修复管线上版 B 占用防抢锁与 XData 入库基准持久化
                    // =========================================================================
                    Logger.Info("--- 验证 [Commit 11.1]：入库前自由改形长度同步、已修复管线上版 B 占用防抢锁与 XData 入库基准持久化 ---");
                    {
                        string s11SandboxA = Path.Combine(tempDir, "S11_A.dwg");
                        string s11SandboxB = Path.Combine(tempDir, "S11_B.dwg");
                        string s11SandboxC = Path.Combine(tempDir, "S11_C.dwg");

                        using (var tplDb = new Database(false, true))
                        {
                            tplDb.ReadDwgFile(templatePrevDwg, FileOpenMode.OpenForReadAndAllShare, true, "");
                            tplDb.CloseInput(true);

                            string b1Handle;
                            using (var dbB = new Database(true, true))
                            {
                                linkAdapter.EnsureSpecialtyTemplateReady(dbB, tplDb, wsProfile);
                                var b1Pair = CreatePipeWithWsBlock(dbB, linkAdapter, wsProfile, 0, 0, "0污水-规划新建", "500", "规划新建", "上版规划");
                                b1Handle = b1Pair.PipeH;
                                dbB.SaveAs(s11SandboxB, DwgVersion.Current);
                            }

                            using (var dbC = new Database(true, true))
                            {
                                CreatePlanPolyline(dbC, 8000, 8000, 8100, 8000, "勘测管");
                                dbC.SaveAs(s11SandboxC, DwgVersion.Current);
                            }

                            string hA1, hA2, hA3Stretch;
                            using (var dbA = new Database(true, true))
                            {
                                // A1(y=0): 与 B1(y=0, DN500) 1:1 同路由且标注 DN500 -> CASE-04 待复核
                                hA1 = CreatePlanPolyline(dbA, 0, 0, 100, 0, "3-污水管-2025新建", layerColorAci: 1);
                                AddPlanTextLabel(dbA, 50, 1.0, "DN500", "2-管线名称-2025");

                                // A2(y=120): 初始偏离 B1，标注 DN800 -> 未确认无 B/C 挂起 Pending(E002)
                                hA2 = CreatePlanPolyline(dbA, 0, 120, 100, 120, "3-污水管-2025新建", layerColorAci: 1);
                                AddPlanTextLabel(dbA, 50, 121.0, "DN800", "2-管线名称-2025");

                                // A3(y=300): 初始长 100m，入库前将被拉长至 140m 并打断新增一段 40m
                                hA3Stretch = CreatePlanPolyline(dbA, 0, 300, 100, 300, "3-污水管-2025新建", layerColorAci: 1);
                                AddPlanTextLabel(dbA, 50, 301.0, "DN600", "2-管线名称-2025");

                                dbA.SaveAs(s11SandboxA, DwgVersion.Current);
                            }

                            using (var workDbA = new Database(false, true))
                            {
                                workDbA.ReadDwgFile(s11SandboxA, FileOpenMode.OpenForReadAndAllShare, true, "");
                                workDbA.CloseInput(true);

                                var s11Session = DocumentSessionManager.GetOrCreateSession(workDbA);
                                s11Session.ClearAll();
                                s11Session.DatasetContext.PreviousDataSource = new process_pipeline.Core.DataSource.DataSourceDescriptor
                                {
                                    Kind = process_pipeline.Core.DataSource.DataSourceKind.ExternalDwgFile,
                                    FilePath = s11SandboxB,
                                    PipeLayers = new List<string>(wsProfile.PreviousPipeLayers),
                                    AttachmentLayers = new List<string> { wsProfile.AttributeLayer }
                                };
                                s11Session.DatasetContext.SurveyDataSource = new process_pipeline.Core.DataSource.DataSourceDescriptor
                                {
                                    Kind = process_pipeline.Core.DataSource.DataSourceKind.ExternalDwgFile,
                                    FilePath = s11SandboxC,
                                    PipeLayers = new List<string> { "勘测管" }
                                };

                                var s11Vm = new process_pipeline.Forms.MainCheckWindowViewModel();
                                var maintOpt11 = s11Vm.AvailableSingleRules.First(r => r.RuleId == "MaintainPipe");
                                s11Vm.SelectedSingleRule = maintOpt11;
                                s11Vm.ExecuteRunSingleCheck(workDbA, null, showPalette: false);
                                var s11Svc = s11Session.ActiveRules.Values.OfType<process_pipeline.Commands.MaintainPipeService>().FirstOrDefault()
                                    ?? new process_pipeline.Commands.MaintainPipeService(workDbA, null);

                                // 1. 验证入库前修改几何形状（将未入库的 A3 从 100m 拉长至 140m，并模拟打断新增一段 A4 长 40m）
                                string hA4Split;
                                Database prevW = HostApplicationServices.WorkingDatabase;
                                ObjectId oidA3 = CadMaintenanceExecutor.TryResolveObjectIdByHandle(workDbA, hA3Stretch);
                                try
                                {
                                    HostApplicationServices.WorkingDatabase = workDbA;
                                    using (Transaction trEdit = workDbA.TransactionManager.StartTransaction())
                                    {
                                        var plA3 = (Polyline)trEdit.GetObject(oidA3, OpenMode.ForWrite);
                                        plA3.SetPointAt(1, new Point2d(140.0, 300.0));
                                        trEdit.Commit();
                                    }
                                    hA4Split = CreatePlanPolyline(workDbA, 140, 300, 180, 300, "3-污水管-2025新建", layerColorAci: 1);
                                    AddPlanTextLabel(workDbA, 160, 301.0, "DN600", "2-管线名称-2025");
                                }
                                finally
                                {
                                    if (prevW != null) HostApplicationServices.WorkingDatabase = prevW;
                                }

                                ObjectId oidA4 = CadMaintenanceExecutor.TryResolveObjectIdByHandle(workDbA, hA4Split);
                                s11Svc.CheckIncremental(new List<ObjectId> { oidA3, oidA4 }, s11Session.GetRuleIssueDictionary(process_pipeline.Commands.MaintainPipeService.DefaultRuleId));
                                s11Vm.UpdateFromIssueItems(s11Session.GetAllIssueItems(), isIncremental: true);

                                bool preCommitBaselineSynced =
                                    s11Session.InitialPlanLengthsByHandle.TryGetValue(hA3Stretch, out double syncedLenA3) &&
                                    Math.Abs(syncedLenA3 - 140.0) < 1e-3 &&
                                    s11Session.InitialPlanLengthsByHandle.TryGetValue(hA4Split, out double syncedLenA4) &&
                                    Math.Abs(syncedLenA4 - 40.0) < 1e-3;

                                // 确认 A3、A4 无对应 B/C 并一键执行入库，验证 LEN 字段写入 140m/40m 且长度守恒零假性 E007
                                var rowA3 = s11Vm.Rows.First(r => r.Id == hA3Stretch);
                                var rowA4 = s11Vm.Rows.First(r => r.Id == hA4Split);
                                s11Vm.SetSelectedRows(new[] { rowA3, rowA4 }, syncCadSelection: false);
                                s11Vm.ConfirmMaintenanceNoPeer(confirmNoB: true, confirmNoC: true);
                                s11Vm.ExecuteSelectedMaintenanceCommand.Execute(null);
                                var recA3Exec = s11Session.ExecutedMaintenanceReceipts.FirstOrDefault(r => r.PlanAHandle == hA3Stretch);
                                string writtenLenA3 = string.Empty;
                                bool hasWrittenLenA3 = recA3Exec != null && recA3Exec.WrittenPlanAAttributes.TryGetValue("LEN", out writtenLenA3);

                                var qChecker11 = new MaintenanceQualityChecker(settings, linkAdapter);
                                var qReportAfterEdit = qChecker11.VerifyOutcomes(
                                    workDbA,
                                    s11Session.InitialPlanLengthsByHandle,
                                    s11Session.ExecutedMaintenanceReceipts,
                                    previousDwgPath: s11SandboxB);

                                AssertTrue(
                                    preCommitBaselineSynced &&
                                    s11Session.ExecutedMaintenanceReceipts.Count == 2 &&
                                    rowA3.SourceIssue.Status == IssueReviewStatus.Resolved &&
                                    rowA4.SourceIssue.Status == IssueReviewStatus.Resolved &&
                                    hasWrittenLenA3 &&
                                    Math.Abs(double.Parse(writtenLenA3) - 140.0) < 0.05 &&
                                    qReportAfterEdit.IsAllPassed &&
                                    qReportAfterEdit.IsLengthConserved,
                                    "[入库前自由改形长度同步] 未入库管线拉伸至140m及打断新增40m后增量同步基准，正常入库写入LEN且零假性E007");

                                // 2. 验证已修复管线上版 B 占用防抢锁：先执行 A1(CASE-04, 关联处置 B1) 归入已修复，再把待核查管线 A2 拉到 B1 同路由(y=0)
                                var rowA1 = s11Vm.Rows.First(r => r.Id == hA1);
                                s11Vm.SetSelectedRows(new[] { rowA1 }, syncCadSelection: false);
                                s11Vm.ExecuteSelectedMaintenanceCommand.Execute(null);
                                AssertTrue(
                                    s11Session.ExecutedMaintenanceReceipts.Any(r => r.PlanAHandle == hA1 && r.Succeeded) &&
                                    rowA1.SourceIssue.Status == IssueReviewStatus.Resolved,
                                    "[前置入库] A1 成功执行 CASE-04 关联处置 B1 并归入已修复");

                                ObjectId oidA2 = CadMaintenanceExecutor.TryResolveObjectIdByHandle(workDbA, hA2);
                                prevW = HostApplicationServices.WorkingDatabase;
                                try
                                {
                                    HostApplicationServices.WorkingDatabase = workDbA;
                                    using (Transaction trMoveA2 = workDbA.TransactionManager.StartTransaction())
                                    {
                                        var plA2 = (Polyline)trMoveA2.GetObject(oidA2, OpenMode.ForWrite);
                                        plA2.SetPointAt(0, new Point2d(0.0, 0.05));
                                        plA2.SetPointAt(1, new Point2d(100.0, 0.05));
                                        trMoveA2.Commit();
                                    }
                                    AddPlanTextLabel(workDbA, 50, 0.8, "DN800", "2-管线名称-2025");
                                }
                                finally
                                {
                                    if (prevW != null) HostApplicationServices.WorkingDatabase = prevW;
                                }

                                s11Svc.CheckIncremental(new List<ObjectId> { oidA2 }, s11Session.GetRuleIssueDictionary(process_pipeline.Commands.MaintainPipeService.DefaultRuleId));
                                s11Vm.UpdateFromIssueItems(s11Session.GetAllIssueItems(), isIncremental: true);

                                var rowA2AfterMove = s11Vm.Rows.First(r => r.Id == hA2);
                                var mpA2 = rowA2AfterMove.SourceIssue.RulePayload as MaintenanceIssuePayload;
                                bool blockedByClaimedBLock =
                                    rowA2AfterMove.SourceIssue.Status == IssueReviewStatus.Pending &&
                                    mpA2?.Evaluation?.ErrorCode == "E002" &&
                                    mpA2.MatchContext.IsBClaimedByResolvedPlan &&
                                    string.Equals(mpA2.MatchContext.ClaimedByResolvedPlanHandleOnB, hA1, StringComparison.OrdinalIgnoreCase) &&
                                    rowA2AfterMove.Remark.Contains($"已被已修复的新版管线 [{hA1}] 关联处置");

                                // 验证右键确认无对应上版 B（及无对应 C）后可安全解除与 B1 的抢占并按 CASE-05 新增，绝不覆盖 B1
                                s11Vm.SetSelectedRows(new[] { rowA2AfterMove }, syncCadSelection: false);
                                bool canConfirmNoBOnLocked = s11Vm.CanConfirmNoPreviousB();
                                s11Vm.ConfirmMaintenanceNoPeer(confirmNoB: true, confirmNoC: true);
                                bool unlockedAfterConfirmNoB =
                                    rowA2AfterMove.SourceIssue.Status == IssueReviewStatus.ToRecheck &&
                                    (rowA2AfterMove.SourceIssue.RulePayload as MaintenanceIssuePayload)?.SelectedCandidate?.CaseId == "CASE-05";

                                // 验证若对 A1 执行 Undo 撤销，B1 占用锁自动释放
                                s11Session.UndoRedoManager.Undo();
                                bool lockClearedOnUndo = !SourceRoleRegistry.CollectClaimedPreviousBMap(workDbA, s11Session.ExecutedMaintenanceReceipts).ContainsKey(b1Handle);
                                s11Session.UndoRedoManager.Redo();
                                bool lockRestoredOnRedo = SourceRoleRegistry.CollectClaimedPreviousBMap(workDbA, s11Session.ExecutedMaintenanceReceipts).TryGetValue(b1Handle, out string ownerAfterRedo) &&
                                                          string.Equals(ownerAfterRedo, hA1, StringComparison.OrdinalIgnoreCase);

                                AssertTrue(
                                    blockedByClaimedBLock && canConfirmNoBOnLocked && unlockedAfterConfirmNoB && lockClearedOnUndo && lockRestoredOnRedo,
                                    "[已修复管线上版B占用防抢锁] A2 移至已修复 A1 所占用的 B1 路由时精准拦截 E002 禁止二次覆盖，且支持确认无B或 Undo 解锁");

                                // 3. 验证 XData 入库基准持久化：保存图纸并用全新 Database 重新打开，不传内存字典也能还原入库锁定长度并检出入库后漂移
                                s11Vm.SetSelectedRows(new[] { rowA2AfterMove }, syncCadSelection: false);
                                s11Vm.ExecuteSelectedMaintenanceCommand.Execute(null);

                                string reopenedDwgPath = Path.Combine(tempDir, "S11_A_SavedAndReopened.dwg");
                                prevW = HostApplicationServices.WorkingDatabase;
                                try
                                {
                                    HostApplicationServices.WorkingDatabase = workDbA;
                                    workDbA.SaveAs(reopenedDwgPath, DwgVersion.Current);
                                }
                                finally
                                {
                                    if (prevW != null) HostApplicationServices.WorkingDatabase = prevW;
                                }

                                using (var reopenedDb = new Database(false, true))
                                {
                                    reopenedDb.ReadDwgFile(reopenedDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                                    reopenedDb.CloseInput(true);

                                    var committedFromXData = SourceRoleRegistry.CollectCommittedPlanRecordsFromDatabase(reopenedDb);
                                    bool xdataRestoredAll4 =
                                        committedFromXData.Count == 4 &&
                                        committedFromXData.TryGetValue(hA3Stretch, out var recA3XData) &&
                                        recA3XData.CommittedLengthMeters.HasValue &&
                                        Math.Abs(recA3XData.CommittedLengthMeters.Value - 140.0) < 1e-3 &&
                                        recA3XData.CommittedLocationX.HasValue &&
                                        committedFromXData.TryGetValue(hA1, out var recA1XData) &&
                                        string.Equals(recA1XData.ClaimedPreviousBHandle, b1Handle, StringComparison.OrdinalIgnoreCase);

                                    // 模拟在重开图纸后误拉动已入库管线 A3 顶点（从 140m 拽到 165m），不传内存 initialLengths 依然能检出 E007！
                                    ObjectId reOidA3 = CadMaintenanceExecutor.TryResolveObjectIdByHandle(reopenedDb, hA3Stretch);
                                    prevW = HostApplicationServices.WorkingDatabase;
                                    try
                                    {
                                        HostApplicationServices.WorkingDatabase = reopenedDb;
                                        using (Transaction trTamper = reopenedDb.TransactionManager.StartTransaction())
                                        {
                                            var plTamper = (Polyline)trTamper.GetObject(reOidA3, OpenMode.ForWrite);
                                            plTamper.SetPointAt(1, new Point2d(165.0, 300.0));
                                            trTamper.Commit();
                                        }
                                    }
                                    finally
                                    {
                                        if (prevW != null) HostApplicationServices.WorkingDatabase = prevW;
                                    }

                                    var reopenReport = qChecker11.VerifyOutcomes(reopenedDb, initialPlanLengthsByHandle: null, executedReceipts: null, previousDwgPath: s11SandboxB);
                                    AssertTrue(
                                        xdataRestoredAll4 &&
                                        !reopenReport.IsLengthConserved &&
                                        reopenReport.PrimaryErrorCode == "E007" &&
                                        reopenReport.LengthAnomalyHandles.Any(x => x.StartsWith(hA3Stretch, StringComparison.OrdinalIgnoreCase)),
                                        "[XData入库基准持久化] 重开图纸免内存状态完整还原 CommittedLengthMeters 与上版B占用锁，并精准捕获入库后拉伸漂移(E007)");

                                    // =========================================================================
                                    // Stage 11 Commit 11.2 专项验证：CHKQUAL 命令前置拦截、重开直跑与异常列表化定位闭环
                                    // =========================================================================
                                    Logger.Info("--- 验证 [Commit 11.2]：CHKQUAL 命令未执行前置拦截与异常列表化定位闭环 ---");
                                    bool hasCliChkQual = typeof(process_pipeline.Commands.CheckQualityCommands).GetMethods()
                                        .SelectMany(m => m.GetCustomAttributes(typeof(CommandMethodAttribute), false).Cast<CommandMethodAttribute>())
                                        .Any(a => string.Equals(a.GlobalName, "CHKQUAL", StringComparison.OrdinalIgnoreCase));
                                    AssertTrue(
                                        hasCliChkQual &&
                                        process_pipeline.Commands.UnifiedMenuCommands.ResolveRuleIdFromCheckKeyword("Q") == "CheckQuality" &&
                                        process_pipeline.Commands.UnifiedMenuCommands.NormalizeCheckKeyword("CHKQUAL") == "Qual",
                                        "[CHKQUAL 命令注册与路由] 命令行保留 CHKQUAL 且 CHK 菜单快捷键 Q 精准路由至 CheckQuality");

                                    // 1. 未执行 CHKRULE 的全新规划图直接执行 CHKQUAL -> 前置拦截不假报通过、零模态弹窗
                                    using (var unstartedDb = new Database(true, true))
                                    {
                                        CreatePlanPolyline(unstartedDb, 0, 0, 100, 0, "3-污水管-2025新建", layerColorAci: 1);
                                        var unstartedSession = DocumentSessionManager.GetOrCreateSession(unstartedDb);
                                        unstartedSession.ClearAll();

                                        var unstartedVm = new process_pipeline.Forms.MainCheckWindowViewModel();
                                        unstartedVm.SelectedSingleRule = unstartedVm.AvailableSingleRules.First(r => r.RuleId == "CheckQuality");
                                        unstartedVm.ExecuteRunSingleCheck(unstartedDb, null, showPalette: false);

                                        AssertTrue(
                                            unstartedSession.LastMaintenanceQualityReport != null &&
                                            !unstartedSession.LastMaintenanceQualityReport.IsMaintenanceStarted &&
                                            !unstartedSession.LastMaintenanceQualityReport.IsAllPassed &&
                                            unstartedVm.Rows.Count == 0 &&
                                            unstartedVm.StatusText.Contains("尚未执行【业务规则核查 (CHKRULE)】"),
                                            "[CHKQUAL 未执行前置拦截] 未跑 CHKRULE 时精准拦截至状态栏引导，杜绝 0m==0m 假通过且零模态弹窗");
                                    }

                                    // 2. 在重开图纸 reopenedDb 上（含入库后拽长至165m的 A3），再补加 1 条未入库管线 + 1 条结果层打断裸线（缺 ws 块），直接跑 CHKQUAL
                                    string hUnprocQual = CreatePlanPolyline(reopenedDb, 0, 900, 80, 900, "3-污水管-2025新建", layerColorAci: 1);
                                    string hBareSplitQual = CreatePlanPolyline(reopenedDb, 0, 1100, 60, 1100, "0污水-已核实需新增", layerColorAci: 7);

                                    var reopenSession = DocumentSessionManager.GetOrCreateSession(reopenedDb);
                                    reopenSession.ClearAll();
                                    reopenSession.DatasetContext.PreviousDataSource = new process_pipeline.Core.DataSource.DataSourceDescriptor
                                    {
                                        Kind = process_pipeline.Core.DataSource.DataSourceKind.ExternalDwgFile,
                                        FilePath = s11SandboxB,
                                        PipeLayers = new List<string>(wsProfile.PreviousPipeLayers),
                                        AttachmentLayers = new List<string> { wsProfile.AttributeLayer }
                                    };

                                    var qualVm = new process_pipeline.Forms.MainCheckWindowViewModel();
                                    qualVm.SelectedSingleRule = qualVm.AvailableSingleRules.First(r => r.RuleId == "CheckQuality");
                                    qualVm.ExecuteRunSingleCheck(reopenedDb, null, showPalette: false);

                                    bool foundUnprocIssue = qualVm.Rows.Any(r => r.SourceIssue.IssueId == $"CheckQuality:{hUnprocQual}:UNPROC" && !r.SourceIssue.TargetObjectId.IsNull);
                                    bool foundLenDriftIssue = qualVm.Rows.Any(r => r.SourceIssue.IssueId == $"CheckQuality:{hA3Stretch}:LEN_DRIFT" && !r.SourceIssue.TargetObjectId.IsNull);
                                    bool foundBareLinkIssue = qualVm.Rows.Any(r => r.SourceIssue.IssueId == $"CheckQuality:{hBareSplitQual}:LINK" && !r.SourceIssue.TargetObjectId.IsNull);

                                    AssertTrue(
                                        foundUnprocIssue && foundLenDriftIssue && foundBareLinkIssue && qualVm.Rows.Count == 3,
                                        $"[CHKQUAL 异常列表化定位] 免重跑 CHKRULE 精准检出未入库(UNPROC)+入库后漂移(LEN_DRIFT)+缺块裸线(LINK)共 {qualVm.Rows.Count} 项结构化问题行");

                                    // 3. 修复全部 3 项异常后，验证增量自动归档与全量复检 0 问题通过提示
                                    prevW = HostApplicationServices.WorkingDatabase;
                                    try
                                    {
                                        HostApplicationServices.WorkingDatabase = reopenedDb;
                                        using (Transaction trFixQual = reopenedDb.TransactionManager.StartTransaction())
                                        {
                                            var plFixA3 = (Polyline)trFixQual.GetObject(reOidA3, OpenMode.ForWrite);
                                            plFixA3.SetPointAt(1, new Point2d(140.0, 300.0));

                                            ObjectId oidUnprocFix = CadMaintenanceExecutor.TryResolveObjectIdByHandle(reopenedDb, hUnprocQual);
                                            ((Entity)trFixQual.GetObject(oidUnprocFix, OpenMode.ForWrite)).Erase(true);

                                            ObjectId oidBareFix = CadMaintenanceExecutor.TryResolveObjectIdByHandle(reopenedDb, hBareSplitQual);
                                            ((Entity)trFixQual.GetObject(oidBareFix, OpenMode.ForWrite)).Erase(true);
                                            trFixQual.Commit();
                                        }
                                    }
                                    finally
                                    {
                                        if (prevW != null) HostApplicationServices.WorkingDatabase = prevW;
                                    }

                                    var qualSvcInc = reopenSession.ActiveRules.Values.OfType<process_pipeline.Commands.QualityCheckService>().First();
                                    qualSvcInc.CheckIncremental(new List<ObjectId> { reOidA3 });
                                    bool all3ResolvedOnInc = reopenSession.IssuesById.Values
                                        .Where(i => i.RuleId == "CheckQuality")
                                        .All(i => i.Status == IssueReviewStatus.Resolved);

                                    qualVm.ExecuteRunSingleCheck(reopenedDb, null, showPalette: false);
                                    bool qualNoActiveIssuesAndPreservedResolved =
                                        qualVm.Rows.Count == 3 &&
                                        qualVm.Rows.All(r => r.SourceIssue?.Status == IssueReviewStatus.Resolved) &&
                                        qualVm.GetVisibleRows().Count == 0;
                                    AssertTrue(
                                        all3ResolvedOnInc &&
                                        qualNoActiveIssuesAndPreservedResolved &&
                                        reopenSession.LastMaintenanceQualityReport.IsAllPassed &&
                                        qualVm.StatusText.Contains("成果质量核验全部通过"),
                                        "[CHKQUAL 修复增量归档与全绿通过] 修复 3 项异常后增量归档为 Resolved，复检 0 活动问题且 3 条保留在已修复节点，状态栏显示全绿通过摘要");

                                    // =========================================================================
                                    // Stage 11 Commit 11.3 专项验证：参考底图分项管理（左勾加载/卸载 + 右灯显隐 + 底部全部卸载）与行右键瘦身
                                    // =========================================================================
                                    Logger.Info("--- 验证 [Commit 11.3]：参考底图分项加载/卸载与灯泡显隐双向同步及行右键瘦身 ---");
                                    {
                                        reopenSession.DatasetContext.SurveyDataSource = new process_pipeline.Core.DataSource.DataSourceDescriptor
                                        {
                                            Kind = process_pipeline.Core.DataSource.DataSourceKind.ExternalDwgFile,
                                            FilePath = s11SandboxC,
                                            PipeLayers = new List<string> { "勘测管" }
                                        };

                                        var refVm = new process_pipeline.Forms.MainCheckWindowViewModel();
                                        refVm.RefreshReferenceXrefState(reopenedDb);
                                        bool initAllDetached =
                                            !refVm.IsPreviousXrefAttached && !refVm.IsPreviousXrefVisible &&
                                            !refVm.IsSurveyXrefAttached && !refVm.IsSurveyXrefVisible &&
                                            !refVm.HasAnyAttachedReferenceXref &&
                                            !refVm.DetachMaintenanceXrefsCommand.CanExecute(null);

                                        // 1. 单独勾选加载【上版数据】（左勾）：仅挂载 REF_上版数据 并点亮灯泡，绝不连带挂载 REF_勘测数据
                                        refVm.ExecuteToggleSingleReferenceXrefAttach(isPreviousData: true, explicitPlanDb: reopenedDb);
                                        bool prevOnlyAttachedAndLit =
                                            refVm.IsPreviousXrefAttached && refVm.IsPreviousXrefVisible &&
                                            !refVm.IsSurveyXrefAttached && !refVm.IsSurveyXrefVisible &&
                                            refVm.HasAnyAttachedReferenceXref &&
                                            refVm.IsReferenceXrefVisible &&
                                            refVm.DetachMaintenanceXrefsCommand.CanExecute(null);

                                        // 2. 点击【上版数据】右侧灯泡：仅隐藏图层（灭灯），左侧勾选 IsPreviousXrefAttached 必须保持 True！
                                        refVm.ExecuteToggleSingleReferenceXrefVisibility(isPreviousData: true, explicitPlanDb: reopenedDb);
                                        bool prevHiddenButStillAttached =
                                            refVm.IsPreviousXrefAttached && !refVm.IsPreviousXrefVisible &&
                                            !refVm.IsReferenceXrefVisible &&
                                            refVm.HasAnyAttachedReferenceXref;

                                        // 3. 在未加载态直接点击【勘测管】右侧灯泡：便捷自动单独挂载并点亮勘测管（上版保持已挂载但灭灯态）
                                        refVm.ExecuteToggleSingleReferenceXrefVisibility(isPreviousData: false, explicitPlanDb: reopenedDb);
                                        bool surveyLitIndependently =
                                            refVm.IsPreviousXrefAttached && !refVm.IsPreviousXrefVisible &&
                                            refVm.IsSurveyXrefAttached && refVm.IsSurveyXrefVisible &&
                                            refVm.IsReferenceXrefVisible;

                                        // 4. 取消勾选【上版数据】左侧复选框：单独拆离 REF_上版数据，不影响 REF_勘测数据
                                        refVm.ExecuteToggleSingleReferenceXrefAttach(isPreviousData: true, explicitPlanDb: reopenedDb);
                                        bool prevDetachedSurveyIntact =
                                            !refVm.IsPreviousXrefAttached && !refVm.IsPreviousXrefVisible &&
                                            refVm.IsSurveyXrefAttached && refVm.IsSurveyXrefVisible;

                                        // 5. 模拟在 CAD 原生 LAYER 面板将 REF_勘测数据 全部依赖图层关闭 -> 灯泡自动熄灭但左勾保持 True
                                        prevW = HostApplicationServices.WorkingDatabase;
                                        try
                                        {
                                            HostApplicationServices.WorkingDatabase = reopenedDb;
                                            using (Transaction trOffSurv = reopenedDb.TransactionManager.StartTransaction())
                                            {
                                                LayerTable ltSurv = (LayerTable)trOffSurv.GetObject(reopenedDb.LayerTableId, OpenMode.ForRead);
                                                foreach (ObjectId lid in ltSurv)
                                                {
                                                    if (lid.IsNull || lid.IsErased) continue;
                                                    var ltrS = (LayerTableRecord)trOffSurv.GetObject(lid, OpenMode.ForRead);
                                                    if (ltrS.Name.StartsWith(WorkbenchXrefManager.DefaultSurveyXrefName + "|", StringComparison.OrdinalIgnoreCase))
                                                    {
                                                        ltrS.UpgradeOpen();
                                                        ltrS.IsOff = true;
                                                    }
                                                }
                                                trOffSurv.Commit();
                                            }
                                        }
                                        finally
                                        {
                                            if (prevW != null) HostApplicationServices.WorkingDatabase = prevW;
                                        }
                                        refVm.RefreshReferenceXrefState(reopenedDb);
                                        bool layerOffSyncsBulbOnly = refVm.IsSurveyXrefAttached && !refVm.IsSurveyXrefVisible;

                                        // 6. 点击底部【卸载全部参考底图】：彻底拆离全部外部参照并复位状态且关闭菜单
                                        refVm.IsReferenceXrefMenuOpen = true;
                                        int detachedAll11 = refVm.ExecuteDetachMaintenanceXrefs(reopenedDb);
                                        bool allClearedAfterDetach =
                                            detachedAll11 == 1 &&
                                            !refVm.IsPreviousXrefAttached && !refVm.IsSurveyXrefAttached &&
                                            !refVm.HasAnyAttachedReferenceXref &&
                                            !refVm.IsReferenceXrefMenuOpen &&
                                            !refVm.DetachMaintenanceXrefsCommand.CanExecute(null);

                                        // 7. 验证表格行右键菜单（MaintenanceSeparatorVisibility）不再因已挂参照而强制展示全局收尾项
                                        bool rowMenuCleanWhenNoRowSelected =
                                            refVm.MaintenanceSeparatorVisibility == System.Windows.Visibility.Collapsed;

                                        AssertTrue(
                                            initAllDetached &&
                                            prevOnlyAttachedAndLit &&
                                            prevHiddenButStillAttached &&
                                            surveyLitIndependently &&
                                            prevDetachedSurveyIntact &&
                                            layerOffSyncsBulbOnly &&
                                            allClearedAfterDetach &&
                                            rowMenuCleanWhenNoRowSelected,
                                            "[参考底图分项下拉与行右键瘦身] 左勾独立加载/卸载、右灯独立显隐且与LAYER联动、底部一键全部卸载及行右键去除全局项全部闭环");

                                        // 8. 验证执行 CHKATTR / CHKCUR / CHKRULE 时均默认静默挂载两套外部参照（REF_上版数据 + REF_勘测数据）
                                        bool prevForceAttach = process_pipeline.Core.CheckPipelineCoordinator.ForceAutoAttachOverlayXrefsForTesting;
                                        try
                                        {
                                            process_pipeline.Core.CheckPipelineCoordinator.ForceAutoAttachOverlayXrefsForTesting = true;
                                            using (var autoXrefDb = new Database(true, true))
                                            {
                                                CreatePlanPolyline(autoXrefDb, 0, 0, 100, 0, "3-污水管-2025新建", layerColorAci: 1);
                                                AddPlanTextLabel(autoXrefDb, 50, 4, "d500", "2-管线名称-2025");

                                                var autoSess = process_pipeline.Core.DocumentSessionManager.GetOrCreateSession(autoXrefDb);
                                                autoSess.DatasetContext.PreviousDataSource = new process_pipeline.Core.DataSource.DataSourceDescriptor
                                                {
                                                    Kind = process_pipeline.Core.DataSource.DataSourceKind.ExternalDwgFile,
                                                    FilePath = s11SandboxB,
                                                    PipeLayers = new List<string> { "0污水-规划新建", "0污水-待补测现状管" },
                                                    AttachmentLayers = new List<string> { "0污水-属性" }
                                                };
                                                autoSess.DatasetContext.SurveyDataSource = new process_pipeline.Core.DataSource.DataSourceDescriptor
                                                {
                                                    Kind = process_pipeline.Core.DataSource.DataSourceKind.ExternalDwgFile,
                                                    FilePath = s11SandboxC,
                                                    PipeLayers = new List<string> { "勘测管" }
                                                };

                                                // 8a) 执行 CHKATTR (MatchGroup) -> 自动挂载两套参考底图
                                                process_pipeline.Core.CheckPipelineCoordinator.ExecuteSingleRule(
                                                    autoXrefDb,
                                                    null,
                                                    process_pipeline.Commands.MatchGroupService.DefaultRuleId,
                                                    out _,
                                                    allowInteractiveDialog: false,
                                                    showPalette: false);

                                                var xrefMgrCheck = new WorkbenchXrefManager();
                                                var afterAttrPrev = xrefMgrCheck.GetSingleReferenceXrefState(autoXrefDb, WorkbenchXrefManager.DefaultPreviousXrefName);
                                                var afterAttrSurv = xrefMgrCheck.GetSingleReferenceXrefState(autoXrefDb, WorkbenchXrefManager.DefaultSurveyXrefName);
                                                bool chkAttrAutoAttachedBoth =
                                                    afterAttrPrev.IsAttached && afterAttrPrev.IsVisible &&
                                                    afterAttrSurv.IsAttached && afterAttrSurv.IsVisible;

                                                // 8b) 全部卸载后执行 CHKRULE (MaintainPipe) -> 自动重新挂载两套参考底图
                                                xrefMgrCheck.DetachReferenceXrefs(autoXrefDb);
                                                process_pipeline.Core.CheckPipelineCoordinator.ExecuteSingleRule(
                                                    autoXrefDb,
                                                    null,
                                                    process_pipeline.Commands.MaintainPipeService.DefaultRuleId,
                                                    out _,
                                                    allowInteractiveDialog: false,
                                                    showPalette: false);

                                                var afterRulePrev = xrefMgrCheck.GetSingleReferenceXrefState(autoXrefDb, WorkbenchXrefManager.DefaultPreviousXrefName);
                                                var afterRuleSurv = xrefMgrCheck.GetSingleReferenceXrefState(autoXrefDb, WorkbenchXrefManager.DefaultSurveyXrefName);
                                                bool chkRuleAutoAttachedBoth =
                                                    afterRulePrev.IsAttached && afterRulePrev.IsVisible &&
                                                    afterRuleSurv.IsAttached && afterRuleSurv.IsVisible;

                                                AssertTrue(
                                                    chkAttrAutoAttachedBoth && chkRuleAutoAttachedBoth,
                                                    "[核查命令默认挂载双外部参照] 执行 CHKATTR 与 CHKRULE 后均默认自动挂载并显示 REF_上版数据 与 REF_勘测数据 两套外部参照");
                                            }
                                        }
                                        finally
                                        {
                                            process_pipeline.Core.CheckPipelineCoordinator.ForceAutoAttachOverlayXrefsForTesting = prevForceAttach;
                                        }
                                    }

                                    // =========================================================================
                                    // Stage 11 Commit 11.4 专项验证：单选问题行图面句柄瞬态标签全量展示、重合错行与多选隐藏
                                    // =========================================================================
                                    Logger.Info("--- 验证 [Commit 11.4]：单选句柄瞬态标签全量展示、重合锚点自动错行与多选隐藏 ---");
                                    {
                                        using (var badgeDb = new Database(true, true))
                                        {
                                            string hMainA = CreatePlanPolyline(badgeDb, 0, 0, 100, 0, "3-污水管-2025新建", layerColorAci: 1);
                                            ObjectId oidMainA = CadMaintenanceExecutor.TryResolveObjectIdByHandle(badgeDb, hMainA);

                                            string hPipe2 = CreatePlanPolyline(badgeDb, 0, 200, 100, 200, "3-污水管-现状", layerColorAci: 5);
                                            ObjectId oidPipe2 = CadMaintenanceExecutor.TryResolveObjectIdByHandle(badgeDb, hPipe2);

                                            // 构造 12 个关联文字标注（验证单选时不设句柄数量上限，1+12=13 个标签全部渲染）
                                            var labelIds = new List<ObjectId>();
                                            var labelHandles = new List<string>();
                                            Database prevBadgeW = HostApplicationServices.WorkingDatabase;
                                            try
                                            {
                                                HostApplicationServices.WorkingDatabase = badgeDb;
                                                using (Transaction trLbl = badgeDb.TransactionManager.StartTransaction())
                                                {
                                                    LayerTable ltLbl = (LayerTable)trLbl.GetObject(badgeDb.LayerTableId, OpenMode.ForRead);
                                                    ObjectId lblLayerId = ltLbl["0"];
                                                    BlockTable btLbl = (BlockTable)trLbl.GetObject(badgeDb.BlockTableId, OpenMode.ForRead);
                                                    BlockTableRecord msLbl = (BlockTableRecord)trLbl.GetObject(btLbl[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                                                    for (int k = 0; k < 12; k++)
                                                    {
                                                        var txt = new DBText();
                                                        txt.SetDatabaseDefaults(badgeDb);
                                                        txt.Position = new Point3d(k * 20.0, 204.0, 0);
                                                        txt.Height = 2.0;
                                                        txt.TextString = k % 2 == 0 ? "DN500" : "DN600";
                                                        txt.LayerId = lblLayerId;
                                                        ObjectId tid = msLbl.AppendEntity(txt);
                                                        trLbl.AddNewlyCreatedDBObject(txt, true);
                                                        labelIds.Add(tid);
                                                        labelHandles.Add(tid.Handle.ToString());
                                                    }
                                                    trLbl.Commit();
                                                }
                                            }
                                            finally
                                            {
                                                if (prevBadgeW != null) HostApplicationServices.WorkingDatabase = prevBadgeW;
                                            }

                                            // 1. 单选业务规则核查（CHKRULE）行：A、B、C 中点重合于 (50,0) -> 验证三色标签均输出且竖向槽位自动错开 (0,1,2)
                                            var gf = NetTopologySuite.Geometries.GeometryFactory.Default;
                                            var coincidentLine = gf.CreateLineString(new[]
                                            {
                                                new NetTopologySuite.Geometries.Coordinate(0, 0),
                                                new NetTopologySuite.Geometries.Coordinate(100, 0)
                                            });
                                            var farLineC2 = gf.CreateLineString(new[]
                                            {
                                                new NetTopologySuite.Geometries.Coordinate(100, 0),
                                                new NetTopologySuite.Geometries.Coordinate(180, 0)
                                            });

                                            var featB = new PipeFeature
                                            {
                                                Role = PipeSourceRole.PreviousB,
                                                Handle = "1B31",
                                                AttributeBlockHandle = "4EA",
                                                Diameter = DiameterNormalizer.Normalize("1000", "0")
                                            };
                                            var featC1 = new PipeFeature
                                            {
                                                Role = PipeSourceRole.SurveyC,
                                                Handle = "1F80,3378",
                                                Diameter = DiameterNormalizer.Normalize("600", "0")
                                            };
                                            var featC2 = new PipeFeature
                                            {
                                                Role = PipeSourceRole.SurveyC,
                                                Handle = "3420,33AE",
                                                Diameter = DiameterNormalizer.Normalize("500", "0")
                                            };

                                            var maintPayload = new MaintenanceIssuePayload
                                            {
                                                MatchContext = new RouteMatchContext
                                                {
                                                    PlanA = new PipeFeature { Role = PipeSourceRole.PlanA, Handle = hMainA },
                                                    MatchModeB = MatchConfirmationMode.AutoSingleCandidate,
                                                    MatchedB = featB,
                                                    CandidatesB = new List<PipeFeature> { featB },
                                                    MatchModeC = MatchConfirmationMode.AmbiguousMultipleCandidates,
                                                    CandidatesC = new List<PipeFeature> { featC1, featC2 }
                                                }
                                            };
                                            maintPayload.VisualGeometriesB["1B31"] = new CandidateVisualGeometry
                                            {
                                                Handle = "1B31",
                                                Role = PipeSourceRole.PreviousB,
                                                CurveGeometry = coincidentLine,
                                                AttachmentMinPoint = new Point3d(48, -18, 0),
                                                AttachmentMaxPoint = new Point3d(52, -14, 0)
                                            };
                                            maintPayload.VisualGeometriesC["1F80,3378"] = new CandidateVisualGeometry
                                            {
                                                Handle = "1F80,3378",
                                                Role = PipeSourceRole.SurveyC,
                                                CurveGeometry = coincidentLine
                                            };
                                            maintPayload.VisualGeometriesC["3420,33AE"] = new CandidateVisualGeometry
                                            {
                                                Handle = "3420,33AE",
                                                Role = PipeSourceRole.SurveyC,
                                                CurveGeometry = farLineC2
                                            };

                                            var maintIssue = new CheckIssueItem
                                            {
                                                IssueId = $"MaintainPipe:{hMainA}:0",
                                                RuleId = "MaintainPipe",
                                                TargetObjectId = oidMainA,
                                                TargetHandle = hMainA,
                                                RulePayload = maintPayload
                                            };

                                            process_pipeline.Utils.GraphicManager.DrawIssueHighlights(badgeDb, new[] { maintIssue });
                                            var maintBadges = process_pipeline.Utils.GraphicManager.ActiveTransientBadges.ToList();
                                            var badgeA = maintBadges.FirstOrDefault(b => b.LabelText == $"A[{hMainA}]");
                                            var badgeB = maintBadges.FirstOrDefault(b => b.LabelText == "B[1B31] DN1000");
                                            var badgeBAtt = maintBadges.FirstOrDefault(b => b.LabelText == "ws[4EA]");
                                            var badgeC1 = maintBadges.FirstOrDefault(b => b.LabelText == "C[1F80,3378] DN600");
                                            var badgeC2 = maintBadges.FirstOrDefault(b => b.LabelText == "C[3420,33AE] DN500");

                                            bool singleMaintBadgesOk =
                                                process_pipeline.Utils.GraphicManager.ActiveViewResponsiveCount > 0 &&
                                                badgeA != null && badgeA.BorderColorIndex == 4 &&
                                                badgeB != null && badgeB.BorderColorIndex == 30 &&
                                                badgeBAtt != null && badgeBAtt.BorderColorIndex == 30 && !badgeBAtt.AboveAnchor &&
                                                badgeC1 != null && badgeC1.BorderColorIndex == 2 &&
                                                badgeC2 != null && badgeC2.BorderColorIndex == 2 &&
                                                badgeA.VerticalSlotOffset == 0 &&
                                                badgeB.VerticalSlotOffset == 1 &&
                                                badgeC1.VerticalSlotOffset == 2 &&
                                                badgeC2.VerticalSlotOffset == 0;

                                            // 2. 单选多关联图元（1 管 + 12 文字标注 = 13 个句柄）：验证无数量上限全部渲染
                                            var multiLabelIssue = new CheckIssueItem
                                            {
                                                IssueId = $"MatchGroup:{hPipe2}:0",
                                                RuleId = "MatchGroup",
                                                TargetObjectId = oidPipe2,
                                                TargetHandle = hPipe2,
                                                RelatedObjectIds = labelIds
                                            };

                                            process_pipeline.Utils.GraphicManager.DrawIssueHighlights(badgeDb, new[] { multiLabelIssue });
                                            var labelTexts = process_pipeline.Utils.GraphicManager.ActiveTransientLabelTexts;
                                            bool singleAll13Rendered =
                                                process_pipeline.Utils.GraphicManager.ActiveViewResponsiveCount > 0 &&
                                                labelTexts.Count == 13 &&
                                                labelTexts.Contains($"[{hPipe2}]") &&
                                                labelHandles.All(h => labelTexts.Contains($"[{h}]"));

                                            // 3. 多选（2 条问题行）：验证方案 A 自动降级原生轻量图元（零句柄标签、零视口缩放重绘、保留纯原生高亮）
                                            process_pipeline.Utils.GraphicManager.DrawIssueHighlights(badgeDb, new[] { maintIssue, multiLabelIssue });
                                            bool multiSelectSkipsBadges =
                                                process_pipeline.Utils.GraphicManager.ActiveTransientBadges.Count == 0 &&
                                                process_pipeline.Utils.GraphicManager.ActiveTransientLabelTexts.Count == 0 &&
                                                process_pipeline.Utils.GraphicManager.ActiveViewResponsiveCount == 0 &&
                                                process_pipeline.Utils.GraphicManager.ActiveTransientCount > 0;

                                            // 4. 清空瞬态高亮后计数归零（且验证跨数据库清理不误伤当前活动文档瞬态、延迟擦除队列为 0）
                                            process_pipeline.Utils.GraphicManager.ClearAuxiliaryGraphicsForDatabase(badgeDb);
                                            bool crossDbClearIsolated = process_pipeline.Utils.GraphicManager.ActiveTransientCount > 0;
                                            process_pipeline.Utils.GraphicManager.ClearAuxiliaryGraphics();
                                            bool clearedCleanly =
                                                crossDbClearIsolated &&
                                                process_pipeline.Utils.GraphicManager.ActiveTransientCount == 0 &&
                                                process_pipeline.Utils.GraphicManager.ActiveViewResponsiveCount == 0 &&
                                                process_pipeline.Utils.GraphicManager.ActiveTransientBadges.Count == 0 &&
                                                process_pipeline.Utils.GraphicManager.PendingDeferredEraseCount == 0;

                                            AssertTrue(
                                                singleMaintBadgesOk && singleAll13Rendered && multiSelectSkipsBadges && clearedCleanly,
                                                "[单选句柄瞬态标签与方案A分级降级] 单选CHKRULE全量输出A/B/ws/C标签且重合错行(0/1/2)、单选13句柄全量无上限、多选自动降级原生线零ViewChanged重绘且清空归零");

                                            // 5. 验证“描述中涉及的全部本图句柄均高亮并标出”：
                                            //    5a) 真实 新版数据.dwg 上 CHKATTR 的 105（多段共标，标注 [162] 已被相邻管线 [102] 占用）-> 105(洋红)+162(洋红)+102(青色) 全标出，且 102 不污染 RelatedObjectIds
                                            string realPlanPath = Path.Combine(dataDir, "新版数据.dwg");
                                            bool real105SharedOk = false;
                                            if (File.Exists(realPlanPath))
                                            {
                                                using (var realPlanDb = new Database(false, true))
                                                {
                                                    realPlanDb.ReadDwgFile(realPlanPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                                                    realPlanDb.CloseInput(true);
                                                    var mgSvc = new process_pipeline.Commands.MatchGroupService(realPlanDb, null);
                                                    var mgIssues = mgSvc.CheckAll();
                                                    var issue105 = mgIssues.Values.FirstOrDefault(i =>
                                                        string.Equals(i.TargetHandle, "105", StringComparison.OrdinalIgnoreCase));
                                                    if (issue105 != null &&
                                                        issue105.Description != null &&
                                                        issue105.Description.Contains("[102]") &&
                                                        issue105.Description.Contains("[162]"))
                                                    {
                                                        process_pipeline.Utils.GraphicManager.DrawIssueHighlights(realPlanDb, new[] { issue105 });
                                                        var b105List = process_pipeline.Utils.GraphicManager.ActiveTransientBadges.ToList();
                                                        var b105 = b105List.FirstOrDefault(b => b.LabelText == "[105]");
                                                        var b162 = b105List.FirstOrDefault(b => b.LabelText == "[162]");
                                                        var b102 = b105List.FirstOrDefault(b => b.LabelText == "[102]");
                                                        bool notInRelated = !issue105.RelatedObjectIds.Any(id =>
                                                            !id.IsNull && string.Equals(id.Handle.ToString(), "102", StringComparison.OrdinalIgnoreCase));

                                                        real105SharedOk =
                                                            b105 != null && b105.BorderColorIndex == 4 && b105.AboveAnchor &&
                                                            b162 != null && b162.BorderColorIndex == 3 && !b162.AboveAnchor &&
                                                            b102 != null && b102.BorderColorIndex == 30 && b102.AboveAnchor &&
                                                            notInRelated;
                                                        process_pipeline.Utils.GraphicManager.ClearAuxiliaryGraphics();
                                                    }
                                                }
                                            }

                                            //    5b) CHKRULE E002 占锁管线 A[A1] + 描述兜底提取验证
                                            string hPeerA1 = CreatePlanPolyline(badgeDb, 0, 400, 100, 400, "0污水-已核实无调整", layerColorAci: 7);
                                            ObjectId oidPeerA1 = CadMaintenanceExecutor.TryResolveObjectIdByHandle(badgeDb, hPeerA1);
                                            string hDescFallback = CreatePlanPolyline(badgeDb, 0, 500, 100, 500, "3-污水管-现状", layerColorAci: 5);

                                            var claimedLockIssue = new CheckIssueItem
                                            {
                                                IssueId = $"MaintainPipe:{hMainA}:LOCK",
                                                RuleId = "MaintainPipe",
                                                TargetObjectId = oidMainA,
                                                TargetHandle = hMainA,
                                                PeerReferenceObjectIds = new List<ObjectId> { oidPeerA1 },
                                                Description = $"[E002] 规划管 [{hMainA}] 匹配的上版管 B[1B31] 已被已修复管线 A[{hPeerA1}] 关联处置，禁止重复覆盖",
                                                RulePayload = maintPayload
                                            };
                                            process_pipeline.Utils.GraphicManager.DrawIssueHighlights(badgeDb, new[] { claimedLockIssue });
                                            var lockBadges = process_pipeline.Utils.GraphicManager.ActiveTransientBadges.ToList();
                                            var bLockA1 = lockBadges.FirstOrDefault(b => b.LabelText == $"A[{hPeerA1}]");
                                            bool claimedLockBadgeOk = bLockA1 != null && bLockA1.BorderColorIndex == 3;

                                            var descFallbackIssue = new CheckIssueItem
                                            {
                                                IssueId = $"MatchGroup:{hPipe2}:FALLBACK",
                                                RuleId = "MatchGroup",
                                                TargetObjectId = oidPipe2,
                                                TargetHandle = hPipe2,
                                                Description = $"测试兜底：管线 [{hPipe2}] 与相邻管线 [{hDescFallback}] 存在关联冲突"
                                            };
                                            process_pipeline.Utils.GraphicManager.DrawIssueHighlights(badgeDb, new[] { descFallbackIssue });
                                            var fbBadges = process_pipeline.Utils.GraphicManager.ActiveTransientBadges.ToList();
                                            var bFbExtra = fbBadges.FirstOrDefault(b => b.LabelText == $"[{hDescFallback}]");
                                            bool descFallbackOk = bFbExtra != null && bFbExtra.BorderColorIndex == 30;

                                            //    5c) 外部参考 CHKSURV (勘测管 C) 与 CHKPREV (上版管 B) 瞬态句柄标签验证
                                            var survIssue = new CheckIssueItem
                                            {
                                                IssueId = $"MatchPipe:{hMainA}:0",
                                                RuleId = "MatchPipe",
                                                TargetObjectId = oidMainA,
                                                TargetHandle = hMainA,
                                                RulePayload = new process_pipeline.Commands.MatchPipeSegmentCheckItem
                                                {
                                                    SurveyHandles = new List<string> { "3420", "33AE" },
                                                    SurveyDiameter = 500,
                                                    RepresentativeLocation = new Point3d(50, 0, 0),
                                                    RawCompareResult = new process_pipeline.Models.CompareResult
                                                    {
                                                        BestBasePolyline = new process_pipeline.Models.CadPolyline { Geometry = coincidentLine }
                                                    }
                                                }
                                            };
                                            process_pipeline.Utils.GraphicManager.DrawIssueHighlights(badgeDb, new[] { survIssue });
                                            var survBadges = process_pipeline.Utils.GraphicManager.ActiveTransientBadges.ToList();
                                            bool externalCOk = survBadges.Any(b => b.LabelText == "C[3420,33AE] DN500" && b.BorderColorIndex == 2);

                                            var prevCompIssue = new CheckIssueItem
                                            {
                                                IssueId = $"CompareSegment:{hMainA}:ATTR_0",
                                                RuleId = "CompareSegment",
                                                TargetObjectId = oidMainA,
                                                TargetHandle = hMainA,
                                                RulePayload = new process_pipeline.Commands.HomologousPipeComparisonItem
                                                {
                                                    PreviousHandle = "1B31",
                                                    PreviousDiameter = 1000,
                                                    PreviousGeometry = coincidentLine,
                                                    RepresentativeLocation = new Point3d(50, 0, 0)
                                                }
                                            };
                                            process_pipeline.Utils.GraphicManager.DrawIssueHighlights(badgeDb, new[] { prevCompIssue });
                                            var prevBadges = process_pipeline.Utils.GraphicManager.ActiveTransientBadges.ToList();
                                            bool externalBOk = prevBadges.Any(b => b.LabelText == "B[1B31] DN1000" && b.BorderColorIndex == 30);
                                            process_pipeline.Utils.GraphicManager.ClearAuxiliaryGraphics();

                                            AssertTrue(
                                                real105SharedOk && claimedLockBadgeOk && descFallbackOk && externalCOk && externalBOk,
                                                "[描述提及与外部参考句柄全量高亮] 实图105亮青+162亮绿贴边+102亮橙不污染反查、CHKRULE占锁A1亮绿、CHKSURV外部C亮黄与CHKPREV外部B亮橙全部标出");

                                            // 55. [BUG-11 步骤3回归] 多文档切换方案 A：切离文档 A 前自动保存树节点、选中行与“仅显示选中行”状态，切至文档 B 再切回文档 A 时原样恢复
                                            using (var docDbA = new Database(true, true))
                                            using (var docDbB = new Database(true, true))
                                            {
                                                var sessA = DocumentSessionManager.GetOrCreateSession(docDbA);
                                                var sessB = DocumentSessionManager.GetOrCreateSession(docDbB);

                                                var issueA1 = new CheckIssueItem
                                                {
                                                    IssueId = "RULE_PLAN:A1:0",
                                                    RuleId = "RULE_PLAN",
                                                    RuleName = "规划数据核查",
                                                    TargetHandle = "A1",
                                                    LayerName = "0污水-规划新建",
                                                    Status = IssueReviewStatus.Pending,
                                                    Description = "文档A问题1"
                                                };
                                                var issueA2 = new CheckIssueItem
                                                {
                                                    IssueId = "RULE_PLAN:A2:0",
                                                    RuleId = "RULE_PLAN",
                                                    RuleName = "规划数据核查",
                                                    TargetHandle = "A2",
                                                    LayerName = "0污水-规划新建",
                                                    Status = IssueReviewStatus.ToRecheck,
                                                    Description = "文档A问题2"
                                                };
                                                var issueB1 = new CheckIssueItem
                                                {
                                                    IssueId = "RULE_MATCH:B1:0",
                                                    RuleId = "RULE_MATCH",
                                                    RuleName = "管段匹配核查",
                                                    TargetHandle = "B1",
                                                    LayerName = "0雨水-规划新建",
                                                    Status = IssueReviewStatus.Pending,
                                                    Description = "文档B问题1"
                                                };

                                                sessA.MergeRuleIssueItems("RULE_PLAN", new[] { issueA1, issueA2 });
                                                sessB.MergeRuleIssueItems("RULE_MATCH", new[] { issueB1 });

                                                var multiVm = new process_pipeline.Forms.MainCheckWindowViewModel();
                                                multiVm.SwitchActiveDatabase(docDbA);

                                                var toRecheckNodeA = multiVm.TreeNodes
                                                    .SelectMany(n => n.Children)
                                                    .FirstOrDefault(c => c.FilterKind == process_pipeline.Forms.TreeFilterKind.RuleStatus &&
                                                                         c.StatusFilter == IssueReviewStatus.ToRecheck);
                                                if (toRecheckNodeA != null)
                                                {
                                                    multiVm.SelectedTreeNode = toRecheckNodeA;
                                                }
                                                var rowA2 = multiVm.Rows.FirstOrDefault(r => r.SourceIssue?.IssueId == "RULE_PLAN:A2:0");
                                                multiVm.SetSelectedRows(new[] { rowA2 }, syncCadSelection: false);
                                                multiVm.SetShowSelectedOnlyMode(true);

                                                // 切往文档 B：面板应清空 A 的选中状态并展示 B 的行且退出“仅显示选中行”
                                                multiVm.SwitchActiveDatabase(docDbB);
                                                bool switchedToBOk = multiVm.Rows.Count == 1 &&
                                                                     multiVm.Rows[0].SourceIssue?.IssueId == "RULE_MATCH:B1:0" &&
                                                                     !multiVm.IsShowSelectedOnly;

                                                // 再切回文档 A：应完整恢复 A 原先选中的“待复核”子节点、选中行 A2 以及“仅显示选中行”模式
                                                multiVm.SwitchActiveDatabase(docDbA);
                                                bool restoredTreeOk = multiVm.SelectedTreeNode != null &&
                                                                      multiVm.SelectedTreeNode.FilterKind == process_pipeline.Forms.TreeFilterKind.RuleStatus &&
                                                                      multiVm.SelectedTreeNode.StatusFilter == IssueReviewStatus.ToRecheck;
                                                bool restoredRowOk = multiVm.SelectedRow != null &&
                                                                     string.Equals(multiVm.SelectedRow.SourceIssue?.IssueId, "RULE_PLAN:A2:0", StringComparison.OrdinalIgnoreCase);
                                                bool restoredModeOk = multiVm.IsShowSelectedOnly;

                                                DocumentSessionManager.RemoveSession(docDbA);
                                                DocumentSessionManager.RemoveSession(docDbB);

                                                AssertTrue(
                                                    switchedToBOk && restoredTreeOk && restoredRowOk && restoredModeOk,
                                                    $"[BUG-11 步骤3回归-多文档切回状态原样恢复] switchedB={switchedToBOk}, tree={restoredTreeOk}, row={restoredRowOk}, selectedOnly={restoredModeOk}");
                                            }

                                            // 56. [BUG-13 回归] CHKRULE 先运行检出 105 缺管径 -> CHKATTR 右键关联 105 至 162 -> 无需手动刷新，CHKRULE 的 105 立即联动重算为 DN800，且 Ctrl+Z/Y 同步回滚与重做
                                            string realPrevPath13 = Path.Combine(dataDir, "上版数据.dwg");
                                            string realSurveyPath13 = Path.Combine(dataDir, "勘测管.dwg");
                                            if (File.Exists(realPlanPath) && File.Exists(realPrevPath13) && File.Exists(realSurveyPath13))
                                            {
                                                using (var planDb13 = new Database(false, true))
                                                {
                                                    planDb13.ReadDwgFile(realPlanPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                                                    planDb13.CloseInput(true);

                                                    var sess13 = DocumentSessionManager.GetOrCreateSession(planDb13);
                                                    sess13.DatasetContext.PreviousDataSource = new process_pipeline.Core.DataSource.DataSourceDescriptor
                                                    {
                                                        Kind = process_pipeline.Core.DataSource.DataSourceKind.ExternalDwgFile,
                                                        FilePath = realPrevPath13,
                                                        PipeLayers = new List<string>(CadConfig.PreviousData.PipeLayers),
                                                        AttachmentLayers = new List<string>(CadConfig.PreviousData.AttributeLayers)
                                                    };
                                                    sess13.DatasetContext.SurveyDataSource = new process_pipeline.Core.DataSource.DataSourceDescriptor
                                                    {
                                                        Kind = process_pipeline.Core.DataSource.DataSourceKind.ExternalDwgFile,
                                                        FilePath = realSurveyPath13,
                                                        PipeLayers = new List<string>(CadConfig.SurveyData.PipeLayers),
                                                        AttachmentLayers = new List<string>(CadConfig.SurveyData.AttributeLayers)
                                                    };

                                                    var vm13 = new process_pipeline.Forms.MainCheckWindowViewModel();
                                                    vm13.SwitchActiveDatabase(planDb13);

                                                    CheckPipelineCoordinator.ExecuteSingleRule(planDb13, null, process_pipeline.Commands.MaintainPipeService.DefaultRuleId, out _, out _, false, false);
                                                    CheckPipelineCoordinator.ExecuteSingleRule(planDb13, null, process_pipeline.Commands.MatchGroupService.DefaultRuleId, out _, out _, false, false);
                                                    vm13.UpdateFromIssueItems(sess13.GetAllIssueItems(), isIncremental: false);
                                                    vm13.ActivateRuleInView(process_pipeline.Commands.MatchGroupService.DefaultRuleId);

                                                    var attrRow105 = vm13.Rows.FirstOrDefault(r =>
                                                        string.Equals(r.Id, "105", StringComparison.OrdinalIgnoreCase) &&
                                                        string.Equals(r.SourceIssue?.RuleId, process_pipeline.Commands.MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase));
                                                    var maintRow105 = vm13.Rows.FirstOrDefault(r =>
                                                        string.Equals(r.Id, "105", StringComparison.OrdinalIgnoreCase) &&
                                                        string.Equals(r.SourceIssue?.RuleId, process_pipeline.Commands.MaintainPipeService.DefaultRuleId, StringComparison.OrdinalIgnoreCase));

                                                    bool beforeE001 = maintRow105 != null &&
                                                                      maintRow105.SourceIssue?.RulePayload is MaintenanceIssuePayload mp13 &&
                                                                      string.Equals(mp13.Evaluation?.ErrorCode, "E001", StringComparison.OrdinalIgnoreCase) &&
                                                                      maintRow105.SourceIssue?.Description != null &&
                                                                      maintRow105.SourceIssue.Description.Contains("前置-图属标注核查");

                                                    bool instantSyncOk = false;
                                                    bool undoSyncOk = false;
                                                    bool redoSyncOk = false;

                                                    if (attrRow105 != null && maintRow105 != null)
                                                    {
                                                        vm13.SetSelectedRows(new[] { attrRow105 }, syncCadSelection: false);
                                                        var cands13 = vm13.GetSingleRowTextAnnotationCandidates();
                                                        if (cands13.Count == 1)
                                                        {
                                                            vm13.LinkSelectedPipesToTextAnnotation(cands13[0].AttachmentId, planDb13);
                                                            instantSyncOk =
                                                                attrRow105.SourceIssue.Status == IssueReviewStatus.Resolved &&
                                                                maintRow105.SourceIssue.Description != null &&
                                                                maintRow105.SourceIssue.Description.Contains("DN800") &&
                                                                !maintRow105.SourceIssue.Description.Contains("前置-图属标注核查");

                                                            sess13.UndoRedoManager.Undo();
                                                            undoSyncOk =
                                                                attrRow105.SourceIssue.Status == IssueReviewStatus.Pending &&
                                                                maintRow105.SourceIssue.Description != null &&
                                                                maintRow105.SourceIssue.Description.Contains("前置-图属标注核查");

                                                            sess13.UndoRedoManager.Redo();
                                                            redoSyncOk =
                                                                attrRow105.SourceIssue.Status == IssueReviewStatus.Resolved &&
                                                                maintRow105.SourceIssue.Description != null &&
                                                                maintRow105.SourceIssue.Description.Contains("DN800");

                                                            // 全量刷新后：105 已修复且复查通过，应继续保留在 CHKATTR【已修复】节点下不消失
                                                            vm13.RefreshByRule(planDb13);
                                                            var attr105AfterRefresh = vm13.Rows.FirstOrDefault(r =>
                                                                string.Equals(r.Id, "105", StringComparison.OrdinalIgnoreCase) &&
                                                                string.Equals(r.SourceIssue?.RuleId, process_pipeline.Commands.MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase));
                                                            bool preservedResolvedOnRefresh =
                                                                attr105AfterRefresh != null &&
                                                                attr105AfterRefresh.SourceIssue.Status == IssueReviewStatus.Resolved;

                                                            // 若外部清除 105 的 XData 导致复查再次检出问题，全量刷新应打回 Pending（待核查）
                                                            using (Transaction trBreak = planDb13.TransactionManager.StartTransaction())
                                                            {
                                                                var ent105Break = trBreak.GetObject(attr105AfterRefresh.TargetObjectId, OpenMode.ForWrite);
                                                                process_pipeline.Geometry.PipeSpatialMatcher.ClearTextLinkedHandleFromXData(ent105Break, planDb13, trBreak);
                                                                process_pipeline.Geometry.PipeSpatialMatcher.ClearLinkedHandleFromXData(ent105Break);
                                                                trBreak.Commit();
                                                            }
                                                            vm13.RefreshByRule(planDb13);
                                                            var attr105AfterRegress = vm13.Rows.FirstOrDefault(r =>
                                                                string.Equals(r.Id, "105", StringComparison.OrdinalIgnoreCase) &&
                                                                string.Equals(r.SourceIssue?.RuleId, process_pipeline.Commands.MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase));
                                                            bool regressedBackToPending =
                                                                attr105AfterRegress != null &&
                                                                attr105AfterRegress.SourceIssue.Status == IssueReviewStatus.Pending;

                                                            redoSyncOk = redoSyncOk && preservedResolvedOnRefresh && regressedBackToPending;
                                                        }
                                                    }

                                                    DocumentSessionManager.RemoveSession(planDb13);

                                                    AssertTrue(
                                                        beforeE001 && instantSyncOk && undoSyncOk && redoSyncOk,
                                                        $"[BUG-13 回归-CHKATTR关联标注实时联动重评CHKRULE] beforeE001={beforeE001}, instantSync={instantSyncOk}, undoSync={undoSyncOk}, redoSync={redoSyncOk}");
                                                }

                                                // 57. [阶段序号与CHKRULE单管线前置短路就地修复闭环] 未跑 CHKATTR 直接跑 CHKRULE：
                                                //     105 自动透传前置 [162]/[102] 诊断且右键直接显示关联 [162]，点击关联后原地重算为 DN800，正常行则隐藏前置菜单
                                                using (var planDb14 = new Database(false, true))
                                                {
                                                    planDb14.ReadDwgFile(realPlanPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                                                    planDb14.CloseInput(true);

                                                    var sess14 = DocumentSessionManager.GetOrCreateSession(planDb14);
                                                    sess14.DatasetContext.PreviousDataSource = new process_pipeline.Core.DataSource.DataSourceDescriptor
                                                    {
                                                        Kind = process_pipeline.Core.DataSource.DataSourceKind.ExternalDwgFile,
                                                        FilePath = realPrevPath13,
                                                        PipeLayers = new List<string>(CadConfig.PreviousData.PipeLayers),
                                                        AttachmentLayers = new List<string>(CadConfig.PreviousData.AttributeLayers)
                                                    };
                                                    sess14.DatasetContext.SurveyDataSource = new process_pipeline.Core.DataSource.DataSourceDescriptor
                                                    {
                                                        Kind = process_pipeline.Core.DataSource.DataSourceKind.ExternalDwgFile,
                                                        FilePath = realSurveyPath13,
                                                        PipeLayers = new List<string>(CadConfig.SurveyData.PipeLayers),
                                                        AttachmentLayers = new List<string>(CadConfig.SurveyData.AttributeLayers)
                                                    };

                                                    var vm14 = new process_pipeline.Forms.MainCheckWindowViewModel();
                                                    vm14.SwitchActiveDatabase(planDb14);

                                                    // 直接执行 CHKRULE（不先执行 CHKATTR）
                                                    CheckPipelineCoordinator.ExecuteSingleRule(planDb14, null, process_pipeline.Commands.MaintainPipeService.DefaultRuleId, out _, out _, false, false);
                                                    vm14.UpdateFromIssueItems(sess14.GetAllIssueItems(), isIncremental: false);
                                                    vm14.ActivateRuleInView(process_pipeline.Commands.MaintainPipeService.DefaultRuleId);

                                                    var direct105 = vm14.Rows.FirstOrDefault(r => string.Equals(r.Id, "105", StringComparison.OrdinalIgnoreCase));
                                                    var normalRow = vm14.Rows.FirstOrDefault(r =>
                                                        r.SourceIssue?.Status == IssueReviewStatus.ToRecheck &&
                                                        !string.Equals(r.Id, "105", StringComparison.OrdinalIgnoreCase));

                                                    bool preDiagOk = direct105 != null &&
                                                                     direct105.SourceIssue?.Description != null &&
                                                                     direct105.SourceIssue.Description.Contains("前置-图属标注核查") &&
                                                                     direct105.SourceIssue.Description.Contains("[162]") &&
                                                                     direct105.SourceIssue.Description.Contains("[102]");

                                                    bool normalMenuHidden = false;
                                                    if (normalRow != null)
                                                    {
                                                        vm14.SetSelectedRows(new[] { normalRow }, syncCadSelection: false);
                                                        normalMenuHidden = vm14.PickTextLinkMenuVisibility == System.Windows.Visibility.Collapsed;
                                                    }

                                                    bool directMenuAndFixOk = false;
                                                    bool directUndoOk = false;
                                                    if (direct105 != null)
                                                    {
                                                        vm14.SetSelectedRows(new[] { direct105 }, syncCadSelection: false);
                                                        var cands14 = vm14.GetSingleRowTextAnnotationCandidates();
                                                        bool menuShown =
                                                            cands14.Count == 1 &&
                                                            string.Equals(cands14[0].Handle, "162", StringComparison.OrdinalIgnoreCase) &&
                                                            vm14.SingleDirectTextLinkVisibility == System.Windows.Visibility.Visible &&
                                                            vm14.PickTextLinkMenuVisibility == System.Windows.Visibility.Visible;

                                                        if (menuShown)
                                                        {
                                                            vm14.LinkSelectedPipesToTextAnnotation(cands14[0].AttachmentId, planDb14);
                                                            directMenuAndFixOk =
                                                                direct105.SourceIssue.Description != null &&
                                                                direct105.SourceIssue.Description.Contains("DN800") &&
                                                                !direct105.SourceIssue.Description.Contains("前置-图属标注核查") &&
                                                                vm14.PickTextLinkMenuVisibility == System.Windows.Visibility.Collapsed;

                                                            sess14.UndoRedoManager.Undo();
                                                            directUndoOk =
                                                                direct105.SourceIssue.Description != null &&
                                                                direct105.SourceIssue.Description.Contains("前置-图属标注核查");
                                                        }
                                                    }

                                                    DocumentSessionManager.RemoveSession(planDb14);

                                                    AssertTrue(
                                                        preDiagOk && normalMenuHidden && directMenuAndFixOk && directUndoOk,
                                                        $"[CHKRULE单管线前置短路与右键就地修复闭环] preDiag={preDiagOk}, normalHidden={normalMenuHidden}, inPlaceFix={directMenuAndFixOk}, undo={directUndoOk}");
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }

            string summary = $"[test_maint_exec] 测试完成：通过 {passed} 项，失败 {failed} 项。";
            if (failed == 0)
                Logger.Info($"========== {summary} ==========");
            else
                Logger.Error($"========== {summary} ==========");
        }

        private static string CreatePlanPolyline(Database db, double x1, double y1, double x2, double y2, string layerName, short layerColorAci = 7)
        {
            Database prev = HostApplicationServices.WorkingDatabase;
            try
            {
                HostApplicationServices.WorkingDatabase = db;
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    LayerTable lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                    ObjectId lid;
                    if (!lt.Has(layerName))
                    {
                        lt.UpgradeOpen();
                        var ltr = new LayerTableRecord
                        {
                            Name = layerName,
                            Color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(Autodesk.AutoCAD.Colors.ColorMethod.ByAci, layerColorAci)
                        };
                        lid = lt.Add(ltr);
                        tr.AddNewlyCreatedDBObject(ltr, true);
                    }
                    else
                    {
                        lid = lt[layerName];
                    }

                    BlockTable bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    BlockTableRecord ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                    var pl = new Polyline(2);
                    pl.SetDatabaseDefaults(db);
                    pl.AddVertexAt(0, new Point2d(x1, y1), 0, 0, 0);
                    pl.AddVertexAt(1, new Point2d(x2, y2), 0, 0, 0);
                    pl.LayerId = lid;

                    ObjectId id = ms.AppendEntity(pl);
                    tr.AddNewlyCreatedDBObject(pl, true);
                    tr.Commit();
                    return id.Handle.ToString();
                }
            }
            finally
            {
                if (prev != null) HostApplicationServices.WorkingDatabase = prev;
            }
        }

        private static void AddPlanTextLabel(Database db, double x, double y, string text, string layerName)
        {
            Database prev = HostApplicationServices.WorkingDatabase;
            try
            {
                HostApplicationServices.WorkingDatabase = db;
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    LayerTable lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                    ObjectId lid;
                    if (!lt.Has(layerName))
                    {
                        lt.UpgradeOpen();
                        var ltr = new LayerTableRecord { Name = layerName };
                        lid = lt.Add(ltr);
                        tr.AddNewlyCreatedDBObject(ltr, true);
                    }
                    else
                    {
                        lid = lt[layerName];
                    }

                    BlockTable bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    BlockTableRecord ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                    var dbText = new DBText();
                    dbText.SetDatabaseDefaults(db);
                    dbText.Position = new Point3d(x, y, 0);
                    dbText.Height = 2.5;
                    dbText.TextString = text;
                    dbText.LayerId = lid;

                    ms.AppendEntity(dbText);
                    tr.AddNewlyCreatedDBObject(dbText, true);
                    tr.Commit();
                }
            }
            finally
            {
                if (prev != null) HostApplicationServices.WorkingDatabase = prev;
            }
        }

        private static (string PipeH, string BlockH) CreatePipeWithWsBlock(
            Database db,
            CadAttributeLinkAdapter adapter,
            SpecialtyMaintenanceProfile profile,
            double x1,
            double y,
            string pipeLayer,
            string widthMm,
            string ghzt,
            string sjly)
        {
            string pipeH = CreatePlanPolyline(db, x1, y, x1 + 100.0, y, pipeLayer);
            ObjectId pipeId = CadMaintenanceExecutor.TryResolveObjectIdByHandle(db, pipeH);
            var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["WIDTH"] = widthMm,
                ["HEITH"] = "0",
                ["GHZT"] = ghzt,
                ["SJLY"] = sjly,
                ["LEN"] = "100.00",
                ["TYPE"] = "污水管渠",
                ["SHAPE_TYPE"] = "LINE"
            };
            ObjectId blkId = adapter.CreateAndBindAttributeBlock(
                db, pipeId, profile, new Point3d(x1 + 50.0, y, 0), attrs, out _);
            return (pipeH, blkId.Handle.ToString());
        }

        private static RouteMatchContext MakeExecContext(
            string handleA,
            PlanPipeCategory catA,
            string widthA,
            (string PipeH, string BlockH)? pairB,
            string widthB,
            string pathB,
            string handleC,
            string widthC)
        {
            var featA = new PipeFeature
            {
                PipeId = $"A_{handleA}",
                Role = PipeSourceRole.PlanA,
                Handle = handleA,
                LayerName = catA == PlanPipeCategory.Existing
                    ? "3-污水管-现状"
                    : (catA == PlanPipeCategory.PlanExpand ? "3-污水管-规划扩建" : "3-污水管-规划新建"),
                PlanCategory = catA,
                Diameter = DiameterNormalizer.Normalize(widthA),
                GeometryLengthMeters = 100.0
            };

            PipeFeature featB = null;
            if (pairB.HasValue)
            {
                featB = new PipeFeature
                {
                    PipeId = $"B_{pairB.Value.PipeH}",
                    Role = PipeSourceRole.PreviousB,
                    Handle = pairB.Value.PipeH,
                    AttributeBlockHandle = pairB.Value.BlockH,
                    SourceDwgPath = pathB,
                    LayerName = "0污水-规划新建",
                    HasValidUniqueAttributeLink = true,
                    Diameter = DiameterNormalizer.Normalize(widthB, "0"),
                    GeometryLengthMeters = 100.0,
                    Attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["WIDTH"] = widthB,
                        ["GHZT"] = "规划新建",
                        ["SJLY"] = "上版规划"
                    }
                };
            }

            PipeFeature featC = null;
            if (!string.IsNullOrEmpty(handleC) && !string.IsNullOrEmpty(widthC))
            {
                featC = new PipeFeature
                {
                    PipeId = $"C_{handleC}",
                    Role = PipeSourceRole.SurveyC,
                    Handle = handleC,
                    LayerName = "勘测管",
                    Diameter = DiameterNormalizer.Normalize(widthC, "0"),
                    GeometryLengthMeters = 100.0
                };
            }

            return new RouteMatchContext
            {
                ReviewId = $"REV_{handleA}",
                PlanA = featA,
                MatchedB = featB,
                MatchModeB = featB != null ? MatchConfirmationMode.ConfirmedSpecificTarget : MatchConfirmationMode.ConfirmedNoneExists,
                MatchedC = featC,
                MatchModeC = featC != null ? MatchConfirmationMode.ConfirmedSpecificTarget : MatchConfirmationMode.ConfirmedNoneExists
            };
        }

        private static string ReadEntityLayer(Database db, string hexHandle)
        {
            ObjectId oid = CadMaintenanceExecutor.TryResolveObjectIdByHandle(db, hexHandle);
            using (OpenCloseTransaction tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                return ((Entity)tr.GetObject(oid, OpenMode.ForRead)).Layer;
            }
        }

        private static string ReadExternalEntityLayer(string dwgPath, string hexHandle)
        {
            using (var db = new Database(false, true))
            {
                db.ReadDwgFile(dwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                db.CloseInput(true);
                return ReadEntityLayer(db, hexHandle);
            }
        }

        private static int CountGroupsInDb(Database db)
        {
            using (OpenCloseTransaction tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                DBDictionary gd = (DBDictionary)tr.GetObject(db.GroupDictionaryId, OpenMode.ForRead);
                int c = 0;
                foreach (DBDictionaryEntry entry in gd)
                {
                    if (!entry.Value.IsErased && tr.GetObject(entry.Value, OpenMode.ForRead) is Group g && !g.IsErased)
                        c++;
                }
                return c;
            }
        }

        private static Dictionary<string, string> GetBlockAttrs(Transaction tr, BlockReference br)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (ObjectId attId in br.AttributeCollection)
            {
                if (tr.GetObject(attId, OpenMode.ForRead) is AttributeReference ar)
                {
                    dict[ar.Tag] = ar.TextString;
                }
            }
            return dict;
        }
    }
}
