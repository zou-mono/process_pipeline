using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using NLog;
using process_pipeline.Commands;
using process_pipeline.Core;
using process_pipeline.Core.AttributeEditor;
using process_pipeline.Core.Config;
using process_pipeline.Forms;

namespace Cad.Plugin
{
    /// <summary>
    /// Stage 12 管线属性编辑侧边面板（PIPEATTR）无界面自动化回归测试。
    /// 里程碑 12.1 覆盖：
    /// 1. PIPEATTR 命令与 AssemblyInfo CommandClass 注册校验；
    /// 2. ucPipeAttributeWindow WPF STA 真实实例化冒烟测试（验证全部 StaticResource 键无缺失）；
    /// 3. 上版数据 ws 块表定义原始从上到下 19 字段顺序提取校验；
    /// 4. 新版数据基础管线加载、三态树归类、按图层筛选与关键字搜索校验。
    /// </summary>
    public class Test_Pipe_Attribute_Editor
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        [CommandMethod("test_pipe_attr")]
        public void RunPipeAttributeEditorTests()
        {
            int passed = 0;
            int failed = 0;

            void RunCase(string name, Action body)
            {
                try
                {
                    body();
                    passed++;
                    Logger.Info($"[PASS] {name}");
                }
                catch (System.Exception ex)
                {
                    failed++;
                    Logger.Error($"[FAIL] {name}: {ex.Message}\n{ex.StackTrace}");
                }
            }

            Logger.Info("========== 开始执行 test_pipe_attr (Stage 12.1) ==========");

            RunCase("12.1-01 PIPEATTR 命令注册与 AssemblyInfo CommandClass 声明校验", TestCommandRegistration);
            RunCase("12.1-02 ucPipeAttributeWindow WPF STA 真实实例化与交互筛选冒烟", TestWpfStaInstantiationAndFiltering);
            RunCase("12.1-03 上版数据 ws 块定义原始从上到下 19 字段顺序提取校验", TestWsOriginalFieldOrderFromPreviousDwg);
            RunCase("12.1-04 新版数据基础台账加载、图层筛选与关键字搜索校验", TestBasicLoaderOnRealPlanDrawing);
            RunCase("12.2-01 左侧树点击管线编号自动定位与开关控制校验", TestTreeClickAutoZoomAndToggle);
            RunCase("12.2-02 CAD 图面点选管线及绑定块双向同步与自动放宽筛选校验", TestCadSelectionBidirectionalSync);
            RunCase("12.3-01 左侧树 Ctrl/Shift 多选与 CAD 框选多管联动校验", TestTreeCtrlShiftMultiSelect);
            RunCase("12.3-02 右侧属性表 <多种> 合并展示、枚举候选与批量赋值校验", TestMultiSelectBatchEditAndEnumSuggestions);
            RunCase("12.3-03 右侧属性表双模式复制（仅属性值 / 属性名+属性值）校验", TestDualModeCopyFormatting);
            RunCase("12.4-01 强制生成 ws 属性块（19字段+Group+XData+不改管线图层）及 Undo/Redo 校验", TestForceCreateWsBlockAndUndoRedo);
            RunCase("12.4-02 策略 A 已有 ws 块改值即时同步写回图纸及 Undo/Redo 校验", TestStrategyAImmediateSyncOnBoundBlock);
            RunCase("12.5-01 CAD 图纸 ws 块双层五色 ACI 着色（块级聚合+19字段级）及 ByBlock 适配校验", TestDualLayerFourColorCadBlockColoring);
            RunCase("12.5-02 扩展数据 PIPE_ATTR_STATE 持久化与关图重开五色状态（含人工编辑）还原校验", TestXDataStatePersistenceAcrossSaveReopen);
            RunCase("12.6-01 交付前一键恢复 ws 块标准随层色（ByLayer）及 Undo/Redo 恢复高亮色校验", TestResetBlockColorsToByLayerAndUndoRedo);
            RunCase("12.7-01 前置核查全量汇总引擎（1:1自动匹配+上版继承+缺项待核查）真实样图校验", TestFullCheckDrivenAggregationOnRealDrawings);
            RunCase("12.7-02 刷新保护用户手填字段不被覆盖及恢复自动匹配值校验", TestManualEditPreservationAndResetToAuto);
            RunCase("12.8-01 核查窗口修复标注后跨窗口会话事件实时联动及手填保护校验", TestCrossWindowRealTimeSyncOnAnnotationLink);
            RunCase("12.8-02 主核查窗口与侧边属性面板双控件 WPF STA 实例化冒烟校验", TestDualWindowWpfStaSmoke);
            RunCase("12.9-01 配置文件 Ui.PipeAttributeTreePageSize 默认值/自定义值/非法值边界与持久化校验", TestTreePageSizeConfigPersistenceAndClamping);
            RunCase("12.9-02 千级管线默认收拢、分批渐进加载、收起回收、搜索自动展开与跨批次跳转校验", TestProgressiveLazyLoadingOnLargeDataset);
            RunCase("12.9-03 真实样图父节点批量建块全量覆盖（不受默认收拢与单批条数截断）校验", TestParentGroupFullBatchTargetUnderPaging);
            RunCase("12.9-04 改值补全与重置自动匹配后左侧树三态分组即时流转回流校验", TestGroupStateReflowOnEditAndResetToAuto);
            RunCase("12.9-05 核查窗口与属性表双面板程序化选中屏蔽作用域隔离校验", TestDualPaletteProgrammaticSelectionIsolation);
            RunCase("12.9-06 分类字段三态映射（内存存编号/ws块显示中文/下拉编号-中文）与字段显示名配置持久化校验", TestCategoryCodeStorageCadLabelAndDisplayNamesConfig);
            RunCase("12.9-07 流向箭头四象限自动识别 LX（含反向选项A/多箭头冲突/缺失待核查）与全量核查联动校验", TestFlowArrowFourQuadrantLxMatchingAndFullCheckPipeline);
            RunCase("12.9-08 工具栏图层下拉默认选中全部图层（无空项）与显示所有/仅显示选中管线切换校验", TestToolbarLayerComboNoBlankAndShowSelectedOnlyToggle);
            RunCase("12.9-09 搜索分类中文大量命中自动展开分批加载、排除固定英文Tag误命中与空格多词交集校验", TestSearchCategoryChineseAutoExpandAndMultiTokenFilter);
            RunCase("12.10-01 通用结构化搜索引擎（表达式/同义词/拼音首字母与编辑距离容错/性能基准）与内存历史缓冲校验", TestStructuredSearchEngineAndHistoryBuffer);
            RunCase("12.10-02 属性面板通用搜索历史控件 WPF STA 冒烟、表达式筛选、命中单元格高亮与最近10条历史校验", TestPipeAttributeSearchHighlightAndHistoryUi);
            RunCase("12.10-03 主核查窗口复用统一搜索引擎与 SearchHistoryBox（WPF STA + 表达式/容错/历史）校验", TestMainCheckWindowUnifiedSearchReuse);
            RunCase("12.10-04 CHKFLOW 一管多箭头方向冲突(含25C)右键二选一裁定、防死循环重检、存盘重开与Undo/Redo校验", TestResolveMultiArrowFlowConflictNoLoopAndUndoRedo);
            RunCase("12.10-05 数值/坐标精确前缀匹配、编号严格全匹配与主核查窗口单元格搜索高亮校验", TestNumericPrefixExactIdAndMainCheckCellHighlight);
            RunCase("12.11-01 标准成果 DWG 导出（2004～2019全版本、严格5业务图层、待更新/待核查仅导出强绑且零侵入源图）校验", TestExportStandardDwgAllVersionsAndZeroSourceMutation);
            RunCase("12.11-02 后台异步导出阈值配置（默认2000）与独立 accoreconsole.exe 进程端到端导出及进度回传校验", TestBackgroundStandardDwgExportThresholdAndWorkerProcess);
            RunCase("12.12-01 GIS Shapefile 合并导出（UTF-8/GBK双编码、强类型数值NULL与MISS_FLDS缺值列、中文无乱码及源图零侵入）校验", TestExportShapefileRealDrawingUtf8AndGbkAndUi);
            RunCase("12.12-02 GIS Shapefile 边界防坑（Bulge/Arc曲线平滑离散、超254字节中文截断不劈半字、退化过滤、PRJ与取消清理）校验", TestShapefileEdgeCasesBulgeArcByteTruncationPrjAndCancel);
            RunCase("BUG-16 跨会话回显已关联标注/流向箭头、PIPE_TEXT_LINK与ws块隔离及双UI解除与Undo/Redo校验", TestBug16CrossSessionRelinkAndUnlinkTextAndFlowArrow);
            RunCase("BUG-17 跨核查规则节点（CHKFLOW与CHKATTR同管120）选中状态与瞬态高亮严格隔离校验", TestBug17CrossRuleNodeSelectionAndHighlightIsolation);
            RunCase("BUG-18 CAD 原生编辑标注后增量核查归档、缓存更新与监听状态校验", TestBug18NativeEditIncrementalRecheckAndListenerState);
            RunCase("2.4 不规范标注标准写法悬停提示、右键修改标注文字与弹窗 WPF STA 冒烟校验", TestIrregularTextTooltipAndRightClickEditAnnotationWithUndoRedo);
            RunCase("BUG-19 CHKATTR 不规范标注(120)与多标冲突(259)在 PIPEATTR 严禁自动识别 WIDTH 必须归入待核查校验", TestBug19PipeAttrBlocksIrregularAndConflictWidthUntilResolved);
            RunCase("BUG-20 原生 Undo 序号树分支回放、增量缓存零重读与 PIPEATTR 原地热刷新等价性校验", TestBug20UnifiedUndoJournalAndFastIncrementalRefresh);
            RunCase("BUG-21 CHKFLOW 已修复行与 CHKQUAL 行严格禁止误露翻转管线流向菜单校验", TestBug21ReverseFlowMenuPositiveWhitelist);
            RunCase("BUG-22 孤立/超距文字标注(13E/AD)一键删除、关联最近管线与完整 Undo/Redo 校验", TestBug22OrphanTextDeleteAndLinkWithUndoRedo);
            RunCase("BUG-23 CHKRULE E001 非圆管(1D1)与 E005 零候选三方冲突手工指定处置方案执行及 Undo/Redo 校验", TestBug23ManualMaintCaseForNonCircularE001AndZeroCandE005);
            RunCase("CHKFLOW 3.4 无匹配及超距超角管线(134/126)右键拾取流向箭头关联、自动翻转与 Undo/Redo 校验", TestChkFlowPickArrowLinkForNoMatchAndOutOfTolWithUndoRedo);
            RunCase("CHKATTR 2.7 异常 CAD Group 成员结构异常一键解散、重检恢复与 Undo/Redo 校验", TestChkAttrUngroupInvalidGroupWithUndoRedo);
            RunCase("CHKATTR 2.10/2.11 属性块模式多候选指定绑定、无配对拾取绑定与孤立属性块删除/反绑 Undo/Redo 校验", TestChkAttrBlockModeAmbiguityUnmatchedAndOrphanFixesWithUndoRedo);
            RunCase("CHKQUAL 5.3 入库管线长度漂移右键一键同步更新 ws 属性块 LEN 与入库基准及 Undo/Redo 校验", TestChkQualSyncLengthDriftAndWsBlockLenWithUndoRedo);

            Logger.Info($"========== test_pipe_attr 完成：通过 {passed} / {passed + failed} ==========");
            if (failed > 0)
            {
                throw new InvalidOperationException($"test_pipe_attr 存在 {failed} 项失败用例。");
            }
        }

        private static void TestCommandRegistration()
        {
            MethodInfo executeMethod = typeof(PipeAttributeEditorCommands).GetMethod("Execute", BindingFlags.Public | BindingFlags.Instance);
            AssertTrue(executeMethod != null, "未找到 PipeAttributeEditorCommands.Execute 方法");

            var cmdAttr = executeMethod.GetCustomAttribute<CommandMethodAttribute>();
            AssertTrue(cmdAttr != null, "PipeAttributeEditorCommands.Execute 缺少 [CommandMethod] 特性");
            AssertTrue(string.Equals(cmdAttr.GlobalName, "PIPEATTR", StringComparison.OrdinalIgnoreCase),
                $"命令名预期 PIPEATTR，实际为 {cmdAttr.GlobalName}");

            Assembly pluginAsm = typeof(PipeAttributeEditorCommands).Assembly;
            var cmdClassAttrs = pluginAsm.GetCustomAttributes<CommandClassAttribute>();
            bool registered = cmdClassAttrs.Any(a => a.Type == typeof(PipeAttributeEditorCommands));
            AssertTrue(registered, "Properties/AssemblyInfo.cs 中缺少 PipeAttributeEditorCommands 的 [assembly: CommandClass] 注册");
        }

        private static void TestWpfStaInstantiationAndFiltering()
        {
            System.Exception threadException = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    var control = new ucPipeAttributeWindow();
                    AssertTrue(control.ViewModel != null, "ucPipeAttributeWindow.ViewModel 为空");
                    AssertTrue(control.ViewModel.TreeNodes.Count == 3,
                        $"默认三态树一级节点数预期 3，实际为 {control.ViewModel.TreeNodes.Count}");
                    AssertTrue(Equals(control.ViewModel.TreeNodes[0].IndicatorBrush, StatusColorPalette.GetBrush(process_pipeline.Models.IssueReviewStatus.Pending)),
                        "待核查圆点颜色应与主窗口待核查一致");
                    AssertTrue(Equals(control.ViewModel.TreeNodes[1].IndicatorBrush, StatusColorPalette.GetBrush(process_pipeline.Models.IssueReviewStatus.ToRecheck)),
                        "待更新圆点颜色应与主窗口待复核一致");
                    AssertTrue(Equals(control.ViewModel.TreeNodes[2].IndicatorBrush, StatusColorPalette.GetBrush(process_pipeline.Models.IssueReviewStatus.Resolved)),
                        "已更新圆点颜色应与主窗口已修复一致");

                    var schemas = PipeAttributeSchemaReader.CreateDefaultSchemas();
                    var sampleSnapshot = new PipeAttributeSnapshot
                    {
                        BlockName = "ws",
                        SchemaSourceDescription = "测试快照",
                        FieldSchemas = schemas,
                        AvailableLayers = new List<string> { "3-污水管-现状", "3-污水管-2025新建" },
                        Records = new List<PipeAttributeRecord>
                        {
                            new PipeAttributeRecord
                            {
                                PipeHandle = "105",
                                LayerName = "3-污水管-现状",
                                GeometryLengthMeters = 88.5,
                                GroupState = PipeAttributeGroupState.PendingCheck,
                                SummarySuffix = "缺WIDTH",
                                Fields = schemas.Select(s => new PipeAttributeFieldEntry
                                {
                                    Tag = s.Tag,
                                    DisplayName = s.DisplayLabel,
                                    Value = string.Equals(s.Tag, "LEN", StringComparison.OrdinalIgnoreCase) ? "88.50" : string.Empty,
                                    State = string.Equals(s.Tag, "WIDTH", StringComparison.OrdinalIgnoreCase)
                                        ? PipeAttributeFieldState.MissingOrConflict
                                        : PipeAttributeFieldState.DefaultPending,
                                    OrderIndex = s.OrderIndex
                                }).ToList()
                            },
                            new PipeAttributeRecord
                            {
                                PipeHandle = "102",
                                LayerName = "3-污水管-2025新建",
                                GeometryLengthMeters = 120.0,
                                GroupState = PipeAttributeGroupState.PendingUpdate,
                                SummarySuffix = "未建块",
                                Fields = schemas.Select(s => new PipeAttributeFieldEntry
                                {
                                    Tag = s.Tag,
                                    DisplayName = s.DisplayLabel,
                                    Value = string.Equals(s.Tag, "WIDTH", StringComparison.OrdinalIgnoreCase) ? "600" : "1",
                                    State = PipeAttributeFieldState.AutoMatched,
                                    OrderIndex = s.OrderIndex
                                }).ToList()
                            }
                        }
                    };

                    control.LoadSnapshot(sampleSnapshot);

                    var vm = control.ViewModel;
                    AssertTrue(vm.LayerFilterOptions.Count == 3, $"图层下拉项预期 3（含全部图层），实际 {vm.LayerFilterOptions.Count}");
                    AssertTrue(vm.TreeNodes[0].TotalRecordCount == 1 && vm.TreeNodes[1].TotalRecordCount == 1 && vm.TreeNodes[2].TotalRecordCount == 0,
                        "三态树分组全量计数与预期不符");
                    AssertTrue(!vm.TreeNodes[0].IsExpanded && !vm.TreeNodes[1].IsExpanded && !vm.TreeNodes[2].IsExpanded,
                        "初始打开时左侧三个状态分组应全部默认收拢");
                    AssertTrue(vm.TreeNodes[0].LoadedCount == 0 && vm.TreeNodes[1].LoadedCount == 0,
                        "初始默认收拢时不应预先实例化任何叶子管线节点");
                    AssertTrue(vm.CurrentAttributeRows.Count == 0,
                        "初始未点击具体管线时右侧属性表应为空并显示引导文案");

                    // 展开待核查并点击 105 查看完整 19 项属性
                    vm.TreeNodes[0].IsExpanded = true;
                    AssertTrue(vm.TreeNodes[0].LoadedCount == 1 && vm.TreeNodes[0].Children[0].Record.PipeHandle == "105",
                        "展开待核查后应加载管线 105");
                    vm.HandleTreeNodeClick(vm.TreeNodes[0].Children[0], ctrlPressed: false, shiftPressed: false, userInitiated: false);
                    AssertTrue(vm.CurrentAttributeRows.Count == 19,
                        $"点击具体管线后右侧属性行数预期 19，实际 {vm.CurrentAttributeRows.Count}");

                    // 按图层筛选
                    vm.SelectedLayerFilter = "3-污水管-2025新建";
                    AssertTrue(vm.TreeNodes[0].TotalRecordCount == 0 && vm.TreeNodes[1].TotalRecordCount == 1,
                        "按图层筛选后三态树未精确过滤");
                    vm.TreeNodes[1].IsExpanded = true;
                    AssertTrue(vm.TreeNodes[1].Children[0].Record.PipeHandle == "102",
                        "按图层筛选后展开待更新应展示 102");

                    // 关键字精确搜索（命中 <= 50 条应自动展开命中分组）
                    vm.SelectedLayerFilter = PipeAttributeWindowViewModel.AllLayersOption;
                    vm.SearchKeyword = "105";
                    AssertTrue(vm.TreeNodes[0].TotalRecordCount == 1 && vm.TreeNodes[1].TotalRecordCount == 0,
                        "关键字搜索 '105' 后过滤结果不符");
                    AssertTrue(vm.TreeNodes[0].IsExpanded && vm.TreeNodes[0].Children[0].Record.PipeHandle == "105",
                        "关键字少量命中时应自动展开对应分组");

                    // 清除搜索后恢复默认收拢全量态
                    vm.ClearSearchCommand.Execute(null);
                    AssertTrue(string.IsNullOrEmpty(vm.SearchKeyword), "清除搜索命令未清空关键字");
                    AssertTrue(vm.TreeNodes[0].TotalRecordCount == 1 && vm.TreeNodes[1].TotalRecordCount == 1,
                        "清除搜索后未恢复全量节点计数");
                    AssertTrue(!vm.TreeNodes[0].IsExpanded && !vm.TreeNodes[1].IsExpanded,
                        "清除搜索后应恢复默认收拢状态");
                }
                catch (System.Exception ex)
                {
                    threadException = ex;
                }
            });

            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join();

            if (threadException != null)
            {
                throw threadException;
            }
        }

        private static void TestWsOriginalFieldOrderFromPreviousDwg()
        {
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");
            AssertTrue(File.Exists(prevDwgPath), $"未找到样例文件: {prevDwgPath}");

            using (var sideDb = new Database(false, true))
            {
                sideDb.ReadDwgFile(prevDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                sideDb.CloseInput(true);

                var schemas = PipeAttributeSchemaReader.ReadFieldOrder(
                    null,
                    sideDb,
                    null,
                    "ws",
                    out string sourceDesc);

                AssertTrue(schemas != null && schemas.Count == 19,
                    $"上版数据 ws 块定义预期包含 19 个属性字段，实际为 {schemas?.Count ?? 0}");
                AssertTrue(sourceDesc.IndexOf("上版数据", StringComparison.OrdinalIgnoreCase) >= 0,
                    $"来源说明异常: {sourceDesc}");

                string orderList = string.Join(", ", schemas.Select(s => s.Tag));
                Logger.Info($"[12.1-03] 上版数据 ws 块原始从上到下顺序 ({schemas.Count}): {orderList}");

                // 校验 OrderIndex 连续且无重复 Tag
                for (int i = 0; i < schemas.Count; i++)
                {
                    AssertTrue(schemas[i].OrderIndex == i, $"字段 {schemas[i].Tag} OrderIndex 预期 {i}，实际 {schemas[i].OrderIndex}");
                }
            }
        }

        private static void TestBasicLoaderOnRealPlanDrawing()
        {
            string planDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");
            AssertTrue(File.Exists(planDwgPath), $"未找到样例文件: {planDwgPath}");
            AssertTrue(File.Exists(prevDwgPath), $"未找到样例文件: {prevDwgPath}");

            using (var planDb = new Database(false, true))
            {
                planDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                planDb.CloseInput(true);

                var snapshot = PipeAttributeBasicLoader.LoadSnapshot(planDb, null, prevDwgPath);
                AssertTrue(snapshot != null, "LoadSnapshot 返回空");
                AssertTrue(snapshot.FieldSchemas.Count == 19, $"字段定义数预期 19，实际 {snapshot.FieldSchemas.Count}");
                AssertTrue(snapshot.Records.Count >= 250, $"新版数据有效管线数预期 >= 250，实际 {snapshot.Records.Count}");
                AssertTrue(snapshot.AvailableLayers.Count >= 3, $"可用管线图层数预期 >= 3，实际 {snapshot.AvailableLayers.Count}");

                // 校验每条记录都严格包含与 ws 原序一致的 19 个字段且包含几何管长
                var sampleRec = snapshot.Records[0];
                AssertTrue(sampleRec.Fields.Count == 19, $"单条管线字段数预期 19，实际 {sampleRec.Fields.Count}");
                var lenField = sampleRec.GetField("LEN");
                AssertTrue(lenField != null && !string.IsNullOrWhiteSpace(lenField.Value),
                    $"管线 [{sampleRec.PipeHandle}] LEN 字段应自动计算几何长度");

                Logger.Info($"[12.1-04] 新版数据基础台账加载完成：共 {snapshot.Records.Count} 条管线，{snapshot.AvailableLayers.Count} 个图层，字段来源：{snapshot.SchemaSourceDescription}");
            }
        }

        private static void TestTreeClickAutoZoomAndToggle()
        {
            System.Exception threadException = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    var control = new ucPipeAttributeWindow();
                    var vm = control.ViewModel;
                    var locatedCalls = new List<(string Handle, bool Zoom)>();
                    vm.LocateInCadHook = (rec, zoom) => locatedCalls.Add((rec.PipeHandle, zoom));

                    var schemas = PipeAttributeSchemaReader.CreateDefaultSchemas();
                    var snapshot = new PipeAttributeSnapshot
                    {
                        BlockName = "ws",
                        FieldSchemas = schemas,
                        AvailableLayers = new List<string> { "3-污水管-现状" },
                        Records = new List<PipeAttributeRecord>
                        {
                            new PipeAttributeRecord
                            {
                                PipeHandle = "105",
                                LayerName = "3-污水管-现状",
                                GroupState = PipeAttributeGroupState.PendingCheck,
                                Fields = schemas.Select(s => new PipeAttributeFieldEntry { Tag = s.Tag, DisplayName = s.DisplayLabel, OrderIndex = s.OrderIndex }).ToList()
                            },
                            new PipeAttributeRecord
                            {
                                PipeHandle = "106",
                                LayerName = "3-污水管-现状",
                                GroupState = PipeAttributeGroupState.PendingUpdate,
                                Fields = schemas.Select(s => new PipeAttributeFieldEntry { Tag = s.Tag, DisplayName = s.DisplayLabel, OrderIndex = s.OrderIndex }).ToList()
                            }
                        }
                    };

                    vm.LoadSnapshot(snapshot);
                    // 真实触发 WPF TreeView 布局与容器生成，验证异步 SelectedItemChanged 绝不会在打开 PIPEATTR 时误跳转 CAD 视图
                    control.Measure(new System.Windows.Size(430, 620));
                    control.Arrange(new System.Windows.Rect(0, 0, 430, 620));
                    control.UpdateLayout();
                    AssertTrue(locatedCalls.Count == 0, "初始加载及 WPF 容器生成后不应主动跳转用户 CAD 视口");
                    AssertTrue(vm.AutoZoomOnSelect, "点击编号自动定位开关应默认开启");

                    // 模拟用户展开分组并点击节点 106 -> 应触发 zoom = true
                    vm.TreeNodes[0].IsExpanded = true;
                    vm.TreeNodes[1].IsExpanded = true;
                    var node106 = vm.TreeNodes[1].Children[0];
                    vm.OnTreeSelectionChanged(node106, userInitiated: true);
                    AssertTrue(locatedCalls.Count == 1 && locatedCalls[0].Handle == "106" && locatedCalls[0].Zoom,
                        "开启自动定位时点击树节点应触发缩放跳转定位");

                    // 关闭自动定位后点击节点 105 -> 高亮但不缩放 (zoom = false)
                    vm.ToggleAutoZoomCommand.Execute(null);
                    AssertTrue(!vm.AutoZoomOnSelect, "切换自动定位开关应变为关闭");
                    var node105 = vm.TreeNodes[0].Children[0];
                    vm.OnTreeSelectionChanged(node105, userInitiated: true);
                    AssertTrue(locatedCalls.Count == 2 && locatedCalls[1].Handle == "105" && !locatedCalls[1].Zoom,
                        "关闭自动定位时点击树节点应仅高亮不强制缩放");

                    // 手动执行定位命令 -> 强制 zoom = true
                    vm.LocateSelectedPipeCommand.Execute(null);
                    AssertTrue(locatedCalls.Count == 3 && locatedCalls[2].Handle == "105" && locatedCalls[2].Zoom,
                        "手动执行定位命令应强制缩放跳转");
                }
                catch (System.Exception ex)
                {
                    threadException = ex;
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join();
            if (threadException != null) throw threadException;
        }

        private static void TestCadSelectionBidirectionalSync()
        {
            string planDwgPath = ResolveDataFilePath("新版数据.dwg");
            using (var planDb = new Database(false, true))
            {
                planDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                planDb.CloseInput(true);

                var snapshot = PipeAttributeBasicLoader.LoadSnapshot(planDb);
                AssertTrue(snapshot.Records.Count >= 2, "测试图纸至少需包含 2 条管线");

                var recA = snapshot.Records[0];
                var recB = snapshot.Records.FirstOrDefault(r => !string.Equals(r.LayerName, recA.LayerName, StringComparison.OrdinalIgnoreCase))
                    ?? snapshot.Records[1];

                // 为 recB 附加模拟绑定块 ObjectId 验证点击块也能反查定位
                recB.BlockId = recA.PipeId == recB.PipeId ? ObjectId.Null : snapshot.Records[snapshot.Records.Count - 1].PipeId;
                ObjectId simulatedBlockId = recB.BlockId;
                // 避免与最后一条管线的 PipeId 碰撞，从记录表移除最后一条用于独立测试块反查
                if (!simulatedBlockId.IsNull)
                {
                    snapshot.Records.RemoveAt(snapshot.Records.Count - 1);
                }

                var vm = new PipeAttributeWindowViewModel();
                int cadLocateCallCount = 0;
                vm.LocateInCadHook = (_, __) => cadLocateCallCount++;

                vm.LoadSnapshot(snapshot);
                // 先限定只看 recA 的图层，隐藏 recB
                vm.SelectedLayerFilter = recA.LayerName;

                // 模拟在 CAD 图面直接点击 recB 的管线 -> 应自动放宽图层筛选并选中 recB，且不反跳回 CAD
                bool okByPipe = vm.SelectByCadObjectIds(new[] { recB.PipeId });
                AssertTrue(okByPipe, "图面选中 recB 管线应成功同步至属性面板");
                AssertTrue(string.Equals(vm.SelectedTreeNode?.Record?.PipeHandle, recB.PipeHandle, StringComparison.OrdinalIgnoreCase),
                    "面板应同步选中 recB 句柄");
                AssertTrue(cadLocateCallCount == 0, "来自 CAD 图面的选择同步不应反向触发自动缩放");

                // 模拟在 CAD 图面直接点击 recB 绑定的 ws 块 -> 同样应定位到 recB
                vm.SelectPipeByHandle(recA.PipeHandle, fromCadSelection: true);
                if (!simulatedBlockId.IsNull)
                {
                    bool okByBlock = vm.SelectByCadObjectIds(new[] { simulatedBlockId });
                    AssertTrue(okByBlock && string.Equals(vm.SelectedTreeNode?.Record?.PipeHandle, recB.PipeHandle, StringComparison.OrdinalIgnoreCase),
                        "图面点击已绑定 ws 属性块时应同步定位至对应管线");
                }
            }
        }

        private static PipeAttributeSnapshot CreateThreePipeTestSnapshot()
        {
            var schemas = PipeAttributeSchemaReader.CreateDefaultSchemas();
            PipeAttributeRecord MakeRec(string handle, string width, string typeVal, PipeAttributeGroupState state)
            {
                return new PipeAttributeRecord
                {
                    PipeHandle = handle,
                    LayerName = "3-污水管-现状",
                    GeometryLengthMeters = 50.0,
                    GroupState = state,
                    Fields = schemas.Select(s => new PipeAttributeFieldEntry
                    {
                        Tag = s.Tag,
                        DisplayName = s.DisplayLabel,
                        Value = string.Equals(s.Tag, "WIDTH", StringComparison.OrdinalIgnoreCase) ? width
                              : string.Equals(s.Tag, "TYPE", StringComparison.OrdinalIgnoreCase) ? typeVal
                              : string.Equals(s.Tag, "LEN", StringComparison.OrdinalIgnoreCase) ? "50.00"
                              : string.Empty,
                        State = string.IsNullOrEmpty(width) && string.Equals(s.Tag, "WIDTH", StringComparison.OrdinalIgnoreCase)
                            ? PipeAttributeFieldState.MissingOrConflict
                            : PipeAttributeFieldState.Inherited,
                        IsRequired = PipeAttributeSchemaReader.DefaultRequiredFieldTags.Contains(s.Tag),
                        OrderIndex = s.OrderIndex
                    }).ToList()
                };
            }

            return new PipeAttributeSnapshot
            {
                BlockName = "ws",
                FieldSchemas = schemas,
                AvailableLayers = new List<string> { "3-污水管-现状" },
                Records = new List<PipeAttributeRecord>
                {
                    MakeRec("101", "400", "HDPE", PipeAttributeGroupState.PendingUpdate),
                    MakeRec("102", "600", "HDPE", PipeAttributeGroupState.PendingUpdate),
                    MakeRec("103", "800", "混凝土", PipeAttributeGroupState.PendingUpdate)
                }
            };
        }

        private static void TestTreeCtrlShiftMultiSelect()
        {
            System.Exception threadException = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    var control = new ucPipeAttributeWindow();
                    var vm = control.ViewModel;
                    vm.LocateInCadHook = (_, __) => { };
                    control.LoadSnapshot(CreateThreePipeTestSnapshot());
                    vm.TreeNodes[1].IsExpanded = true;

                    // 真实触发布局与 TreeViewItem 容器生成，验证原生 TreeViewItem.Focus() 绝不会冲掉 Ctrl/Shift 多选与右键多选
                    control.Measure(new System.Windows.Size(430, 620));
                    control.Arrange(new System.Windows.Rect(0, 0, 430, 620));
                    control.UpdateLayout();

                    var leaves = vm.TreeNodes[1].Children;
                    AssertTrue(leaves.Count == 3, "待更新组应包含 3 条管线");

                    var tvi0 = control.GetTreeViewItemContainer(leaves[0]);
                    var tvi2 = control.GetTreeViewItemContainer(leaves[2]);
                    AssertTrue(tvi0 != null && tvi2 != null, "应成功生成真实 WPF TreeViewItem 容器");

                    // 1. 单选 101（走真实 Focus + Click 路径）
                    control.HandleTreeItemLeftClick(tvi0, leaves[0], ctrlPressed: false, shiftPressed: false);
                    AssertTrue(vm.SelectedPipeNodes.Count == 1 && vm.SelectedPipeNodes[0].Record.PipeHandle == "101", "单选应仅选中 101");

                    // 2. Ctrl 加选 103 -> 101 与 103 均保持选中，不会因 Focus() 同步触发 SelectedItemChanged 而被清掉或反选
                    control.HandleTreeItemLeftClick(tvi2, leaves[2], ctrlPressed: true, shiftPressed: false);
                    AssertTrue(vm.SelectedPipeNodes.Count == 2 && leaves[0].IsMultiSelected && leaves[2].IsMultiSelected && !leaves[1].IsMultiSelected,
                        "Ctrl 加选后应同时选中 101 与 103");

                    // 3. 对已多选的 101 点击右键 -> 应保留 2 条多选集合不被 Focus() 冲掉
                    control.HandleTreeItemRightClick(tvi0, leaves[0]);
                    AssertTrue(vm.SelectedPipeNodes.Count == 2 && leaves[0].IsMultiSelected && leaves[2].IsMultiSelected,
                        "右键点击已多选节点时应保持当前多选集合不被清空");

                    // 4. 再次 Ctrl 点击 103 取消选中 -> 103 应彻底取消高亮 (IsSelected=false & IsMultiSelected=false)，仅剩 101
                    control.HandleTreeItemLeftClick(tvi2, leaves[2], ctrlPressed: true, shiftPressed: false);
                    AssertTrue(vm.SelectedPipeNodes.Count == 1 && leaves[0].IsMultiSelected && !leaves[2].IsMultiSelected && !leaves[2].IsSelected,
                        "Ctrl 再次点击已选节点应干净取消该节点选中与高亮");

                    // 5. Shift 从 101 到 103 范围全选（锚点不被 Focus() 覆盖）
                    control.HandleTreeItemLeftClick(tvi0, leaves[0], ctrlPressed: false, shiftPressed: false);
                    control.HandleTreeItemLeftClick(tvi2, leaves[2], ctrlPressed: false, shiftPressed: true);
                    AssertTrue(vm.SelectedPipeNodes.Count == 3 && leaves.All(l => l.IsMultiSelected),
                        "Shift 范围选应选中全部 3 条管线");

                    // 6. 验证超长节点点击与 BringIntoView 绝不触发左侧树自动横向滚动（水平偏移保持 0）
                    leaves[0].Record.SummarySuffix = "这是一段用于测试横向不自动滚动的超长状态提示文本_0123456789_ABCDEFG";
                    tvi0.BringIntoView();
                    control.UpdateLayout();
                    double hOffset = control.GetTreeScrollViewerHorizontalOffset();
                    AssertTrue(Math.Abs(hOffset) < 0.1, $"左侧树点击与 BringIntoView 不应自动横向滚动，实际 HorizontalOffset={hOffset}");
                }
                catch (System.Exception ex)
                {
                    threadException = ex;
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join();
            if (threadException != null) throw threadException;
        }

        private static void TestMultiSelectBatchEditAndEnumSuggestions()
        {
            var vm = new PipeAttributeWindowViewModel();
            vm.LoadSnapshot(CreateThreePipeTestSnapshot());
            vm.TreeNodes[1].IsExpanded = true;

            var leaves = vm.TreeNodes[1].Children;
            // 模拟 101 的 WIDTH 原本为程序自动识别的 400
            var width101 = leaves[0].Record.GetField("WIDTH");
            width101.State = PipeAttributeFieldState.AutoMatched;
            width101.OriginalAutoValue = "400";
            width101.OriginalAutoState = PipeAttributeFieldState.AutoMatched;

            // 多选 101 (WIDTH=400, TYPE=HDPE) 和 102 (WIDTH=600, TYPE=HDPE)
            vm.HandleTreeNodeClick(leaves[0], ctrlPressed: false, shiftPressed: false, userInitiated: false);
            vm.HandleTreeNodeClick(leaves[1], ctrlPressed: true, shiftPressed: false, userInitiated: false);

            var widthRow = vm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "WIDTH", StringComparison.OrdinalIgnoreCase));
            var typeRow = vm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "TYPE", StringComparison.OrdinalIgnoreCase));
            var ghztRow = vm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "GHZT", StringComparison.OrdinalIgnoreCase));

            AssertTrue(widthRow.IsMultipleValues && widthRow.DisplayValue == PipeAttrFieldRowVm.MultipleValuesPlaceholder,
                "不同管径多选时应显示 <多种>");
            AssertTrue(!typeRow.IsMultipleValues && typeRow.DisplayValue == "HDPE",
                "相同类型多选时应直接显示公共值 HDPE");
            AssertTrue(ghztRow.HasEnumSuggestions && ghztRow.EnumSuggestions.Contains("1 - 规划新建"),
                "GHZT 应提供标准“编号 - 中文”枚举下拉候选");
            ghztRow.SelectedEnumOption = "2 - 规划改建";
            AssertTrue(leaves[0].Record.GetField("GHZT").Value == "2" && leaves[1].Record.GetField("GHZT").Value == "2",
                "下拉单击选定 '2 - 规划改建' 后内部应仅存储编号 '2' 并同步到选中管线");

            // 批量赋值 WIDTH=500 -> 101 与 102 同步更新为 500，且标记为手工修改 + 人工编辑绿色态
            widthRow.EditValue = "500";
            AssertTrue(leaves[0].Record.GetField("WIDTH").Value == "500" && leaves[1].Record.GetField("WIDTH").Value == "500",
                "批量赋值后 101 与 102 的 WIDTH 均应更新为 500");
            AssertTrue(leaves[0].Record.GetField("WIDTH").IsManuallyEdited && leaves[1].Record.GetField("WIDTH").IsManuallyEdited,
                "批量赋值后应标记 IsManuallyEdited=true");
            AssertTrue(leaves[0].Record.GetField("WIDTH").State == PipeAttributeFieldState.ManuallyEdited &&
                       leaves[1].Record.GetField("WIDTH").State == PipeAttributeFieldState.ManuallyEdited,
                "人工修改为有效值后字段状态应切换为 ManuallyEdited（绿色）");
            // 单选 101 验证悬停弹窗信息保留标注“原自动识别值：400”
            vm.HandleTreeNodeClick(leaves[0], ctrlPressed: false, shiftPressed: false, userInitiated: false);
            var singleWidthRow = vm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "WIDTH", StringComparison.OrdinalIgnoreCase));
            AssertTrue(singleWidthRow.RowToolTipText.Contains("人工编辑") && singleWidthRow.RowToolTipText.Contains("原自动识别值：400"),
                $"人工修改原自动识别管径后悬停提示应保留标注原自动识别值，实际：\n{singleWidthRow.RowToolTipText}");
            // 恢复双选继续校验清空与重置
            vm.HandleTreeNodeClick(leaves[1], ctrlPressed: true, shiftPressed: false, userInitiated: false);
            AssertTrue(leaves[2].Record.GetField("WIDTH").Value == "800",
                "未选中的 103 不应被批量修改影响");

            // 手动清空必填项 WIDTH -> 应立即标红 MissingOrConflict；再恢复自动值应还原原状态
            vm.ApplyFieldEdit("WIDTH", "");
            AssertTrue(leaves[0].Record.GetField("WIDTH").State == PipeAttributeFieldState.MissingOrConflict,
                "手动清空必填项 WIDTH 应转为 MissingOrConflict（红色）");
            vm.ResetFieldToAuto("WIDTH");
            AssertTrue(!leaves[0].Record.GetField("WIDTH").IsManuallyEdited &&
                       leaves[0].Record.GetField("WIDTH").State == leaves[0].Record.GetField("WIDTH").OriginalAutoState,
                "恢复该字段为自动匹配值后应还原 OriginalAutoState 并清除 IsManuallyEdited");
        }

        private static void TestDualModeCopyFormatting()
        {
            var vm = new PipeAttributeWindowViewModel();
            vm.LoadSnapshot(CreateThreePipeTestSnapshot());
            vm.TreeNodes[1].IsExpanded = true;
            vm.HandleTreeNodeClick(vm.TreeNodes[1].Children[0], ctrlPressed: false, shiftPressed: false, userInitiated: false);

            var widthRow = vm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "WIDTH", StringComparison.OrdinalIgnoreCase));
            var typeRow = vm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "TYPE", StringComparison.OrdinalIgnoreCase));

            string valsText = PipeAttributeCopyHelper.FormatValues(new[] { widthRow, typeRow });
            AssertTrue(valsText == $"400{Environment.NewLine}HDPE", $"仅复制属性值格式异常: '{valsText}'");

            string rowsText = PipeAttributeCopyHelper.FormatRows(new[] { widthRow, typeRow });
            AssertTrue(rowsText == $"管径（宽度） (WIDTH)\t400{Environment.NewLine}类型 (TYPE)\tHDPE",
                $"复制整行格式异常: '{rowsText}'");
        }

        private static Dictionary<string, string> ReadWsBlockAttributesFromDb(Database db, ObjectId blockId)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                var br = tr.GetObject(blockId, OpenMode.ForRead, false) as BlockReference;
                AssertTrue(br != null && !br.IsErased, "目标 ws 块不存在或已被删除");
                foreach (ObjectId attId in br.AttributeCollection)
                {
                    if (tr.GetObject(attId, OpenMode.ForRead, false) is AttributeReference att)
                    {
                        dict[att.Tag.Trim()] = att.TextString ?? string.Empty;
                    }
                }
            }
            return dict;
        }

        private static string ReadEntityLayerFromDb(Database db, ObjectId entityId)
        {
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                var ent = tr.GetObject(entityId, OpenMode.ForRead, false) as Entity;
                return ent?.Layer ?? string.Empty;
            }
        }

        private static void TestForceCreateWsBlockAndUndoRedo()
        {
            string planDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");

            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                workDb.CloseInput(true);

                var vm = new PipeAttributeWindowViewModel();
                vm.LoadFromDatabase(workDb, null, prevDwgPath);

                // 取第一条待核查（缺必填项、尚未建块）管线执行强制建块
                vm.TreeNodes[0].IsExpanded = true;
                var pendingNode = vm.TreeNodes[0].Children.FirstOrDefault();
                AssertTrue(pendingNode != null && pendingNode.Record != null && !pendingNode.Record.HasBoundBlock,
                    "新版数据应包含尚未建块的待核查管线");

                var targetRec = pendingNode.Record;
                string originalLayer = ReadEntityLayerFromDb(workDb, targetRec.PipeId);

                vm.HandleTreeNodeClick(pendingNode, ctrlPressed: false, shiftPressed: false, userInitiated: false);
                AssertTrue(vm.UpsertBlocksMenuHeader.Contains("强制"), $"待核查未建块菜单文案应包含'强制'，实际为：{vm.UpsertBlocksMenuHeader}");

                bool ok = vm.ExecuteUpsertSelectedBlocks();
                AssertTrue(ok, "强制生成 ws 块应成功执行");
                AssertTrue(targetRec.HasBoundBlock, "强制建块后管线应绑定有效 ws 块句柄");
                AssertTrue(vm.TreeNodes[0].IsExpanded, "强制生成 ws 块后原本展开的【待核查】顶层分组应保持展开状态");

                // 严格校验管线原图层未被改动
                string layerAfter = ReadEntityLayerFromDb(workDb, targetRec.PipeId);
                AssertTrue(string.Equals(originalLayer, layerAfter, StringComparison.OrdinalIgnoreCase),
                    $"建块不应修改管线图层：原 [{originalLayer}]，现 [{layerAfter}]");

                // 校验 19 个 AttributeReference 存在，且 ws 块位于管线外包框中心、0污水-属性图层已自动打开解冻
                var attrs = ReadWsBlockAttributesFromDb(workDb, targetRec.BlockId);
                AssertTrue(attrs.Count == 19, $"新建 ws 块属性数预期 19，实际 {attrs.Count}");

                using (var trCheck = workDb.TransactionManager.StartOpenCloseTransaction())
                {
                    var pipeEnt = (Entity)trCheck.GetObject(targetRec.PipeId, OpenMode.ForRead);
                    var pipeExt = pipeEnt.GeometricExtents;
                    var expectedCenter = new Autodesk.AutoCAD.Geometry.Point3d(
                        (pipeExt.MinPoint.X + pipeExt.MaxPoint.X) * 0.5,
                        (pipeExt.MinPoint.Y + pipeExt.MaxPoint.Y) * 0.5,
                        (pipeExt.MinPoint.Z + pipeExt.MaxPoint.Z) * 0.5);

                    var createdBr = (BlockReference)trCheck.GetObject(targetRec.BlockId, OpenMode.ForRead);
                    double distToCenter = createdBr.Position.DistanceTo(expectedCenter);
                    AssertTrue(distToCenter < 1e-4,
                        $"新建 ws 块应位于管线外包框中心 {expectedCenter}，实际位于 {createdBr.Position}（偏差 {distToCenter:0.0000}）");

                    var lt = (LayerTable)trCheck.GetObject(workDb.LayerTableId, OpenMode.ForRead);
                    AssertTrue(lt.Has("0污水-属性"), "应存在 0污水-属性 图层");
                    var attrLtr = (LayerTableRecord)trCheck.GetObject(lt["0污水-属性"], OpenMode.ForRead);
                    AssertTrue(!attrLtr.IsOff && !attrLtr.IsFrozen,
                        $"建块后 0污水-属性 图层应处于打开且解冻状态（当前 IsOff={attrLtr.IsOff}, IsFrozen={attrLtr.IsFrozen}）");
                }

                // Undo 撤销应清除新建块并解绑
                var session = process_pipeline.Core.DocumentSessionManager.GetOrCreateSession(workDb);
                AssertTrue(session.UndoRedoManager.CanUndo, "强制建块后应可 Undo");
                ObjectId createdBlockId = targetRec.BlockId;
                session.UndoRedoManager.Undo();
                AssertTrue(createdBlockId.IsErased, "Undo 后新建的 ws 块应被擦除");

                // Redo 重做应重新建块成功
                AssertTrue(session.UndoRedoManager.CanRedo, "Undo 后应可 Redo");
                session.UndoRedoManager.Redo();
                AssertTrue(targetRec.HasBoundBlock && !targetRec.BlockId.IsErased, "Redo 后应重新生成有效 ws 块");
            }
        }

        private static void TestStrategyAImmediateSyncOnBoundBlock()
        {
            string planDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");

            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                workDb.CloseInput(true);

                var vm = new PipeAttributeWindowViewModel();
                vm.LoadFromDatabase(workDb, null, prevDwgPath);

                vm.TreeNodes[0].IsExpanded = true;
                var node = vm.TreeNodes[0].Children[0];
                var rec = node.Record;
                vm.HandleTreeNodeClick(node, ctrlPressed: false, shiftPressed: false, userInitiated: false);

                // 先建块
                AssertTrue(vm.ExecuteUpsertSelectedBlocks(), "前置建块应成功");
                ObjectId boundBlockId = rec.BlockId;
                AssertTrue(!boundBlockId.IsNull && !boundBlockId.IsErased, "前置建块应产出有效 BlockId");

                // 选中该已有 ws 块的管线，在右侧属性表直接改 WIDTH=900 -> 策略 A 应立即写回图纸 ws 块！
                vm.SelectPipeByHandle(rec.PipeHandle, fromCadSelection: true);
                var widthRow = vm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "WIDTH", StringComparison.OrdinalIgnoreCase));
                widthRow.EditValue = "900";

                var attrsAfterEdit = ReadWsBlockAttributesFromDb(workDb, boundBlockId);
                AssertTrue(attrsAfterEdit.TryGetValue("WIDTH", out string cadWidth) && cadWidth == "900",
                    $"策略 A 已有块改值应立即同步至 CAD ws 块，预期 900，实际 '{cadWidth}'");

                // Undo 应把图纸 ws 块里的 WIDTH 还原回修改前的值
                var session = process_pipeline.Core.DocumentSessionManager.GetOrCreateSession(workDb);
                session.UndoRedoManager.Undo();
                var attrsAfterUndo = ReadWsBlockAttributesFromDb(workDb, boundBlockId);
                AssertTrue(attrsAfterUndo.TryGetValue("WIDTH", out string widthUndone) && widthUndone != "900",
                    $"Undo 后图纸 ws 块 WIDTH 应回滚，当前仍为 '{widthUndone}'");

                // Redo 应再次同步为 900
                session.UndoRedoManager.Redo();
                var attrsAfterRedo = ReadWsBlockAttributesFromDb(workDb, boundBlockId);
                AssertTrue(attrsAfterRedo.TryGetValue("WIDTH", out string widthRedone) && widthRedone == "900",
                    $"Redo 后图纸 ws 块 WIDTH 应恢复为 900，实际为 '{widthRedone}'");
            }
        }

        private static void TestDualLayerFourColorCadBlockColoring()
        {
            string planDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");

            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                workDb.CloseInput(true);

                var snapshot = PipeAttributeBasicLoader.LoadSnapshot(workDb, null, prevDwgPath);
                var rec = snapshot.Records[0];

                // 手工配置 5 种字段状态混合场景
                foreach (var f in rec.Fields)
                {
                    f.Value = "10";
                    f.State = PipeAttributeFieldState.Inherited;
                }
                rec.GetField("WIDTH").State = PipeAttributeFieldState.MissingOrConflict;
                rec.GetField("WIDTH").Value = string.Empty;
                rec.GetField("PD").State = PipeAttributeFieldState.DefaultPending;
                rec.GetField("PD").Value = "0";
                rec.GetField("LEN").State = PipeAttributeFieldState.AutoMatched;
                rec.GetField("LEN").Value = "123.45";
                rec.GetField("BZH").State = PipeAttributeFieldState.ManuallyEdited;
                rec.GetField("BZH").Value = "人工核改备注";
                rec.GetField("BZH").IsManuallyEdited = true;

                var receipt = PipeAttributeBlockService.UpsertPipeBlock(workDb, rec, null, null, prevDwgPath);
                AssertTrue(receipt.WasCreatedNewBlock && !receipt.BlockId.IsNull, "应成功新建带双层着色的 ws 块");

                using (var tr = workDb.TransactionManager.StartOpenCloseTransaction())
                {
                    var br = tr.GetObject(receipt.BlockId, OpenMode.ForRead) as BlockReference;
                    AssertTrue(br != null, "新建 BlockReference 无效");
                    // 存在 MissingOrConflict -> 整块最高优先级聚合色应为红 ACI 1
                    AssertTrue(br.ColorIndex == PipeAttributeColorCodec.AciMissing,
                        $"存在缺项时整块颜色应为 ACI 1，实际为 ACI {br.ColorIndex}");

                    // 校验逐字段 AttributeReference ACI 颜色
                    var attColorByTag = new Dictionary<string, short>(StringComparer.OrdinalIgnoreCase);
                    foreach (ObjectId attId in br.AttributeCollection)
                    {
                        if (tr.GetObject(attId, OpenMode.ForRead) is AttributeReference att)
                        {
                            attColorByTag[att.Tag.Trim()] = (short)att.ColorIndex;
                        }
                    }
                    AssertTrue(PipeAttributeColorCodec.AciAutoMatched == 2, "自动识别状态 ACI 应为 2（黄色）");
                    AssertTrue(PipeAttributeColorCodec.AciManuallyEdited == 3, "人工编辑状态 ACI 应为 3（绿色）");
                    AssertTrue(PipeAttributeVisualPalette.GetStateDisplayName(PipeAttributeFieldState.Inherited) == "继承上版数据",
                        "继承状态中文文案应为'继承上版数据'");
                    AssertTrue(PipeAttributeVisualPalette.GetStateDisplayName(PipeAttributeFieldState.ManuallyEdited) == "人工编辑",
                        "人工编辑状态中文文案应为'人工编辑'");
                    AssertTrue(PipeAttributeVisualPalette.GetStateDisplayName(PipeAttributeFieldState.AutoMatched) == "自动识别待核查",
                        "自动识别状态中文文案应为'自动识别待核查'");
                    AssertTrue(ReferenceEquals(PipeAttributeVisualPalette.GetAccentBrush(PipeAttributeFieldState.ManuallyEdited), PipeAttributeVisualPalette.ManuallyEditedAccentBrush),
                        "人工编辑状态 UI 色条应返回 ManuallyEditedAccentBrush");
                    AssertTrue(attColorByTag["WIDTH"] == PipeAttributeColorCodec.AciMissing, $"WIDTH 应为 ACI 1，实际 {attColorByTag["WIDTH"]}");
                    AssertTrue(attColorByTag["PD"] == PipeAttributeColorCodec.AciDefaultPending, $"PD 应为 ACI 30，实际 {attColorByTag["PD"]}");
                    AssertTrue(attColorByTag["LEN"] == PipeAttributeColorCodec.AciAutoMatched, $"LEN 应为 ACI 2，实际 {attColorByTag["LEN"]}");
                    AssertTrue(attColorByTag["BZH"] == PipeAttributeColorCodec.AciManuallyEdited, $"BZH 应为 ACI 3，实际 {attColorByTag["BZH"]}");
                    AssertTrue(attColorByTag["TYPE"] == PipeAttributeColorCodec.AciInherited, $"TYPE 应为 ACI 8，实际 {attColorByTag["TYPE"]}");

                    // 校验 ws 块定义内非文字几何图元已适配 ByBlock
                    var btr = tr.GetObject(br.BlockTableRecord, OpenMode.ForRead) as BlockTableRecord;
                    foreach (ObjectId entId in btr)
                    {
                        if (tr.GetObject(entId, OpenMode.ForRead) is Entity ent && !(ent is AttributeDefinition))
                        {
                            AssertTrue(ent.Color.IsByBlock, $"ws 块定义内几何图元 [{ent.GetType().Name}] 应为 ByBlock");
                        }
                    }
                }

                // 消除缺项 -> 整块应降级为橙 ACI 30；消除默认项 -> 黄 ACI 2；消除自动项 -> 绿 ACI 3；全部继承 -> 灰 ACI 8
                rec.GetField("WIDTH").Value = "600";
                rec.GetField("WIDTH").State = PipeAttributeFieldState.AutoMatched;
                PipeAttributeBlockService.UpsertPipeBlock(workDb, rec);
                using (var tr = workDb.TransactionManager.StartOpenCloseTransaction())
                {
                    var br = (BlockReference)tr.GetObject(rec.BlockId, OpenMode.ForRead);
                    AssertTrue(br.ColorIndex == PipeAttributeColorCodec.AciDefaultPending,
                        $"仅剩默认待补项时整块颜色应为 ACI 30，实际为 ACI {br.ColorIndex}");
                }

                rec.GetField("PD").Value = "2.5";
                rec.GetField("PD").State = PipeAttributeFieldState.AutoMatched;
                PipeAttributeBlockService.UpsertPipeBlock(workDb, rec);
                using (var tr = workDb.TransactionManager.StartOpenCloseTransaction())
                {
                    var br = (BlockReference)tr.GetObject(rec.BlockId, OpenMode.ForRead);
                    AssertTrue(br.ColorIndex == PipeAttributeColorCodec.AciAutoMatched,
                        $"仅剩自动识别待核查项时整块颜色应为 ACI 2，实际为 ACI {br.ColorIndex}");
                }

                rec.GetField("WIDTH").State = PipeAttributeFieldState.ManuallyEdited;
                rec.GetField("PD").State = PipeAttributeFieldState.ManuallyEdited;
                rec.GetField("LEN").State = PipeAttributeFieldState.Inherited;
                PipeAttributeBlockService.UpsertPipeBlock(workDb, rec);
                using (var tr = workDb.TransactionManager.StartOpenCloseTransaction())
                {
                    var br = (BlockReference)tr.GetObject(rec.BlockId, OpenMode.ForRead);
                    AssertTrue(br.ColorIndex == PipeAttributeColorCodec.AciManuallyEdited,
                        $"仅剩人工编辑+继承项时整块颜色应为 ACI 3，实际为 ACI {br.ColorIndex}");
                }

                foreach (var f in rec.Fields) f.State = PipeAttributeFieldState.Inherited;
                PipeAttributeBlockService.UpsertPipeBlock(workDb, rec);
                using (var tr = workDb.TransactionManager.StartOpenCloseTransaction())
                {
                    var br = (BlockReference)tr.GetObject(rec.BlockId, OpenMode.ForRead);
                    AssertTrue(br.ColorIndex == PipeAttributeColorCodec.AciInherited,
                        $"全部为继承上版数据无修改时整块颜色应为 ACI 8，实际为 ACI {br.ColorIndex}");
                }
            }
        }

        private static void TestXDataStatePersistenceAcrossSaveReopen()
        {
            string planDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");
            string tempDwgPath = Path.Combine(Path.GetTempPath(), $"pipe_attr_state_test_{Guid.NewGuid():N}.dwg");

            try
            {
                string targetHandle;
                using (var workDb = new Database(false, true))
                {
                    workDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                    workDb.CloseInput(true);

                    var snapshot = PipeAttributeBasicLoader.LoadSnapshot(workDb, null, prevDwgPath);
                    var rec = snapshot.Records[0];
                    targetHandle = rec.PipeHandle;

                    foreach (var f in rec.Fields)
                    {
                        f.Value = "10";
                        f.State = PipeAttributeFieldState.Inherited;
                    }
                    rec.GetField("WIDTH").Value = "800";
                    rec.GetField("WIDTH").State = PipeAttributeFieldState.AutoMatched;
                    rec.GetField("PD").Value = "0";
                    rec.GetField("PD").State = PipeAttributeFieldState.DefaultPending;
                    rec.GetField("BZH").Value = "人工手改持久化验证";
                    rec.GetField("BZH").State = PipeAttributeFieldState.ManuallyEdited;

                    PipeAttributeBlockService.UpsertPipeBlock(workDb, rec, null, null, prevDwgPath);
                    workDb.SaveAs(tempDwgPath, DwgVersion.Current);
                }

                // 模拟关闭图纸后重新打开
                using (var reopenedDb = new Database(false, true))
                {
                    reopenedDb.ReadDwgFile(tempDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                    reopenedDb.CloseInput(true);

                    var reloadedSnapshot = PipeAttributeBasicLoader.LoadSnapshot(reopenedDb, null, prevDwgPath);
                    var reloadedRec = reloadedSnapshot.Records.FirstOrDefault(r =>
                        string.Equals(r.PipeHandle, targetHandle, StringComparison.OrdinalIgnoreCase));

                    AssertTrue(reloadedRec != null && reloadedRec.HasBoundBlock, "重开图纸后应能识别已绑定 ws 块");
                    AssertTrue(reloadedRec.GetField("WIDTH").State == PipeAttributeFieldState.AutoMatched,
                        $"重开图纸后 WIDTH 状态应保留为 AutoMatched，实际为 {reloadedRec.GetField("WIDTH").State}");
                    AssertTrue(reloadedRec.GetField("PD").State == PipeAttributeFieldState.DefaultPending,
                        $"重开图纸后 PD 状态应保留为 DefaultPending，实际为 {reloadedRec.GetField("PD").State}");
                    AssertTrue(reloadedRec.GetField("BZH").State == PipeAttributeFieldState.ManuallyEdited &&
                               reloadedRec.GetField("BZH").IsManuallyEdited &&
                               reloadedRec.GetField("BZH").Value == "人工手改持久化验证",
                        $"重开图纸后 BZH 应完整保留 ManuallyEdited 与人工值，实际 State={reloadedRec.GetField("BZH").State}, Val='{reloadedRec.GetField("BZH").Value}'");
                    AssertTrue(reloadedRec.GetField("TYPE").State == PipeAttributeFieldState.Inherited,
                        $"重开图纸后 TYPE 状态应保留为 Inherited，实际为 {reloadedRec.GetField("TYPE").State}");

                    // 校验汇总引擎重新聚合时同样保留已持久化的 ManuallyEdited 值与绿色状态
                    var aggSnapshot = PipeAttributeAggregator.BuildAggregatedSnapshot(reopenedDb, null, null, prevDwgPath);
                    var aggRec = aggSnapshot.Records.FirstOrDefault(r =>
                        string.Equals(r.PipeHandle, targetHandle, StringComparison.OrdinalIgnoreCase));
                    AssertTrue(aggRec != null &&
                               aggRec.GetField("BZH").State == PipeAttributeFieldState.ManuallyEdited &&
                               aggRec.GetField("BZH").IsManuallyEdited &&
                               aggRec.GetField("BZH").Value == "人工手改持久化验证",
                        $"汇总引擎重开聚合后 BZH 应保留 ManuallyEdited 与人工值，实际 State={aggRec?.GetField("BZH")?.State}, Val='{aggRec?.GetField("BZH")?.Value}'");

                    // 校验原自动识别字段人工修改后，即使跨会话汇总，RowToolTipText 仍标注“原自动识别值”
                    var autoWidthRec = aggSnapshot.Records.FirstOrDefault(r =>
                        r.GetField("WIDTH")?.OriginalAutoState == PipeAttributeFieldState.AutoMatched &&
                        !string.IsNullOrWhiteSpace(r.GetField("WIDTH")?.OriginalAutoValue));
                    if (autoWidthRec != null)
                    {
                        string origAutoWidth = autoWidthRec.GetField("WIDTH").OriginalAutoValue;
                        var tipVm = new PipeAttributeWindowViewModel();
                        tipVm.LoadSnapshot(aggSnapshot);
                        AssertTrue(tipVm.SelectPipeByHandle(autoWidthRec.PipeHandle, fromCadSelection: true), "应能选中带自动识别管径的管线");
                        tipVm.ApplyFieldEdit("WIDTH", "1200");
                        var editedWidthRow = tipVm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "WIDTH", StringComparison.OrdinalIgnoreCase));
                        AssertTrue(editedWidthRow.State == PipeAttributeFieldState.ManuallyEdited &&
                                   editedWidthRow.RowToolTipText.Contains($"原自动识别值：{origAutoWidth}"),
                            $"自动识别管径手改后弹窗信息应保留原自动识别值({origAutoWidth})，实际：\n{editedWidthRow.RowToolTipText}");
                    }
                    process_pipeline.Core.DocumentSessionManager.RemoveSession(reopenedDb);
                }
            }
            finally
            {
                try { if (File.Exists(tempDwgPath)) File.Delete(tempDwgPath); } catch { }
            }
        }

        private static void TestResetBlockColorsToByLayerAndUndoRedo()
        {
            string planDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");

            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                workDb.CloseInput(true);

                var vm = new PipeAttributeWindowViewModel();
                vm.LoadFromDatabase(workDb, null, prevDwgPath);

                // 为首条管线强制生成带 4 色高亮的 ws 块
                vm.TreeNodes[0].IsExpanded = true;
                var node = vm.TreeNodes[0].Children[0];
                var rec = node.Record;
                vm.HandleTreeNodeClick(node, ctrlPressed: false, shiftPressed: false, userInitiated: false);
                AssertTrue(vm.ExecuteUpsertSelectedBlocks(), "前置建块应成功");
                ObjectId blkId = rec.BlockId;

                short blockAciBefore;
                using (var tr = workDb.TransactionManager.StartOpenCloseTransaction())
                {
                    var br = (BlockReference)tr.GetObject(blkId, OpenMode.ForRead);
                    blockAciBefore = (short)br.ColorIndex;
                    AssertTrue(!br.Color.IsByLayer, $"还原前 ws 块应处于作业状态高亮色，当前为 {br.Color}");
                }

                // 一键恢复全图全部 ws 块为标准随层色 (ByLayer)
                AssertTrue(vm.ExecuteResetAllBlockColors(), "一键恢复标准随层色应成功执行");
                using (var tr = workDb.TransactionManager.StartOpenCloseTransaction())
                {
                    var br = (BlockReference)tr.GetObject(blkId, OpenMode.ForRead);
                    AssertTrue(br.Color.IsByLayer, $"还原后 BlockReference 应为 ByLayer，实际 {br.Color}");
                    foreach (ObjectId attId in br.AttributeCollection)
                    {
                        if (tr.GetObject(attId, OpenMode.ForRead) is AttributeReference att)
                        {
                            AssertTrue(att.Color.IsByLayer, $"还原后属性 [{att.Tag}] 应为 ByLayer，实际 {att.Color}");
                        }
                    }
                }

                // Undo 应精准恢复原来的作业高亮色
                var session = process_pipeline.Core.DocumentSessionManager.GetOrCreateSession(workDb);
                session.UndoRedoManager.Undo();
                using (var tr = workDb.TransactionManager.StartOpenCloseTransaction())
                {
                    var br = (BlockReference)tr.GetObject(blkId, OpenMode.ForRead);
                    AssertTrue(!br.Color.IsByLayer && br.ColorIndex == blockAciBefore,
                        $"Undo 后应恢复原状态色 ACI {blockAciBefore}，实际 {br.Color}");
                }

                // Redo 应再次还原为 ByLayer
                session.UndoRedoManager.Redo();
                using (var tr = workDb.TransactionManager.StartOpenCloseTransaction())
                {
                    var br = (BlockReference)tr.GetObject(blkId, OpenMode.ForRead);
                    AssertTrue(br.Color.IsByLayer, "Redo 后应再次恢复为 ByLayer");
                }
            }
        }

        private static void TestFullCheckDrivenAggregationOnRealDrawings()
        {
            string planDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");

            using (var planDb = new Database(false, true))
            {
                planDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                planDb.CloseInput(true);

                var snapshot = PipeAttributeAggregator.BuildAggregatedSnapshot(planDb, null, null, prevDwgPath);
                AssertTrue(snapshot.Records.Count >= 250, $"全量汇总应覆盖全部新版有效管线 (>=250)，实际 {snapshot.Records.Count}");

                int pendingCheckCount = snapshot.Records.Count(r => r.GroupState == PipeAttributeGroupState.PendingCheck);
                int pendingUpdateCount = snapshot.Records.Count(r => r.GroupState == PipeAttributeGroupState.PendingUpdate);

                Logger.Info($"[12.7-01] 全量汇总结果：共 {snapshot.Records.Count} 条，待核查 {pendingCheckCount}，待更新 {pendingUpdateCount}");

                AssertTrue(pendingUpdateCount > 100, $"应有大量 1:1 自动匹配/上版同源继承管线归入【待更新】，实际仅 {pendingUpdateCount} 条");
                AssertTrue(pendingCheckCount > 0, $"应有无法自动匹配的管线归入【待核查】，实际为 {pendingCheckCount} 条");

                // 验证存在携带新版标注来源句柄与 AutoMatched 状态的管径字段
                bool hasAutoMatchedWidthWithSource = snapshot.Records.Any(r =>
                {
                    var w = r.GetField("WIDTH");
                    return w != null &&
                           !string.IsNullOrWhiteSpace(w.Value) &&
                           !string.IsNullOrWhiteSpace(w.SourceHandle) &&
                           (w.State == PipeAttributeFieldState.AutoMatched || w.State == PipeAttributeFieldState.Inherited);
                });
                AssertTrue(hasAutoMatchedWidthWithSource, "应存在由新版文字标注或上版同源自动匹配的管径及来源句柄");

                // 验证存在上版直接继承字段（如 TYPE/QSBG/MDBG 标为 Inherited 灰色）
                bool hasInheritedFromPrev = snapshot.Records.Any(r =>
                    r.Fields.Any(f => f.State == PipeAttributeFieldState.Inherited && !string.IsNullOrWhiteSpace(f.Value)));
                AssertTrue(hasInheritedFromPrev, "应存在直接继承自上版数据的灰色 Inherited 字段");

                // 验证 105 号管线（与 102 共标 162 未关联前）正确落入待核查且 WIDTH 标红
                var rec105 = snapshot.Records.FirstOrDefault(r => string.Equals(r.PipeHandle, "105", StringComparison.OrdinalIgnoreCase));
                if (rec105 != null)
                {
                    AssertTrue(rec105.GroupState == PipeAttributeGroupState.PendingCheck,
                        $"未关联标注前 105 应归入待核查，实际为 {rec105.GroupState}");
                    AssertTrue(rec105.GetField("WIDTH").State == PipeAttributeFieldState.MissingOrConflict,
                        "未关联标注前 105 的 WIDTH 应为 MissingOrConflict");
                }
            }
        }

        private static void TestManualEditPreservationAndResetToAuto()
        {
            string planDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");

            using (var planDb = new Database(false, true))
            {
                planDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                planDb.CloseInput(true);

                var vm = new PipeAttributeWindowViewModel();
                vm.LoadFromDatabase(planDb, null, prevDwgPath);

                // 选一条待更新管线手工改 TYPE="球墨铸铁"，再刷新，应保护手填值不被覆盖
                vm.TreeNodes[1].IsExpanded = true;
                var targetNode = vm.TreeNodes[1].Children.First();
                string handle = targetNode.Record.PipeHandle;
                string autoTypeBefore = targetNode.Record.GetField("TYPE").OriginalAutoValue;

                vm.HandleTreeNodeClick(targetNode, ctrlPressed: false, shiftPressed: false, userInitiated: false);
                var typeRow = vm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "TYPE", StringComparison.OrdinalIgnoreCase));
                typeRow.EditValue = "球墨铸铁";

                // 模拟外部刷新：刷新后原本展开的【待更新】顶层分组应保持展开状态，且手填值不被覆盖
                vm.RefreshCurrentDatabase();
                AssertTrue(vm.TreeNodes[1].IsExpanded, "刷新后原本展开的【待更新】顶层分组应保持展开状态");
                vm.SelectPipeByHandle(handle, fromCadSelection: true);
                var typeRowAfterRefresh = vm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "TYPE", StringComparison.OrdinalIgnoreCase));
                AssertTrue(typeRowAfterRefresh.RawValue == "球墨铸铁" && typeRowAfterRefresh.CanResetToAuto,
                    "刷新后应保护用户已手工修改的 TYPE='球墨铸铁' 不被静默覆盖");

                // 恢复该字段为自动匹配值 -> 应还原为 autoTypeBefore 且清除人工修改标记
                vm.ResetFieldToAuto("TYPE");
                var typeRowAfterReset = vm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "TYPE", StringComparison.OrdinalIgnoreCase));
                AssertTrue(typeRowAfterReset.RawValue == autoTypeBefore && !typeRowAfterReset.CanResetToAuto,
                    $"恢复自动匹配值后 TYPE 应还原为 '{autoTypeBefore}'，实际为 '{typeRowAfterReset.RawValue}'");
            }
        }

        private static void TestCrossWindowRealTimeSyncOnAnnotationLink()
        {
            string planDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");

            using (var planDb = new Database(false, true))
            {
                planDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                planDb.CloseInput(true);

                var session = process_pipeline.Core.DocumentSessionManager.GetOrCreateSession(planDb);
                var vm = new PipeAttributeWindowViewModel();
                vm.LoadFromDatabase(planDb, null, prevDwgPath);

                // 订阅会话变更事件模拟已打开的侧边属性面板
                Action<Database, string> handler = (db, reason) => vm.HandleExternalSessionDataChanged(db, reason);
                process_pipeline.Core.DocumentSessionManager.SessionDataChanged += handler;
                try
                {
                    // 定位 105（初始缺少文字标注关联 -> 处于【待核查】）
                    AssertTrue(vm.SelectPipeByHandle("105", fromCadSelection: true), "应找到 105 号管线");
                    var node105Before = vm.SelectedTreeNode;
                    AssertTrue(node105Before.Record.GroupState == PipeAttributeGroupState.PendingCheck,
                        "初始状态 105 应在【待核查】节点下");

                    // 先在属性面板手工填写 TYPE="HDPE" 验证跨窗口联动不会覆盖手填值
                    var typeRow = vm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "TYPE", StringComparison.OrdinalIgnoreCase));
                    typeRow.EditValue = "HDPE";

                    // 模拟底部 CHKATTR 核查窗口为 105 关联 162 文字标注（更新共享准备层并广播会话变更）
                    if (session.DatasetContext.PlanPipesByHandle.TryGetValue("105", out var info105))
                    {
                        info105.TextDiameter = 800;
                        info105.RawLabelText = "d800";
                        info105.MatchedTextHandle = "162";
                        info105.SyncToPolylineAttributes();
                    }
                    session.NotifyDataChanged("CHKATTR:LinkText:105->162");

                    // 验证属性面板已自动联动更新：105 填入 WIDTH=800、移入【待更新】、同时保留手填 TYPE="HDPE"
                    AssertTrue(vm.SelectPipeByHandle("105", fromCadSelection: true), "联动刷新后应仍可定位 105");
                    var rec105After = vm.SelectedTreeNode.Record;
                    AssertTrue(rec105After.GroupState == PipeAttributeGroupState.PendingUpdate,
                        $"关联 162 后 105 应自动流转至【待更新】，实际为 {rec105After.GroupState}");
                    AssertTrue(rec105After.GetField("WIDTH").Value == "800",
                        $"联动刷新后 105 的 WIDTH 应自动更新为 800，实际为 '{rec105After.GetField("WIDTH").Value}'");
                    AssertTrue(rec105After.GetField("TYPE").Value == "HDPE" &&
                               rec105After.GetField("TYPE").IsManuallyEdited &&
                               rec105After.GetField("TYPE").State == PipeAttributeFieldState.ManuallyEdited,
                        "跨窗口联动刷新不应覆盖用户手工填写的 TYPE='HDPE' 且应保留 ManuallyEdited 绿色状态");
                }
                finally
                {
                    process_pipeline.Core.DocumentSessionManager.SessionDataChanged -= handler;
                    process_pipeline.Core.DocumentSessionManager.RemoveSession(planDb);
                }
            }
        }

        private static void TestDualWindowWpfStaSmoke()
        {
            System.Exception threadException = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    var mainWin = new ucMainCheckWindow();
                    var attrWin = new ucPipeAttributeWindow();
                    AssertTrue(mainWin.DataContext is MainCheckWindowViewModel mainVm &&
                               mainVm.TogglePipeAttributePaletteCommand != null &&
                               mainVm.EditSelectedInAttributePaletteCommand != null,
                        "ucMainCheckWindow 应正确暴露管线属性编辑工具栏与右键直达命令");
                    AssertTrue(attrWin.ViewModel != null &&
                               attrWin.ViewModel.UpsertSelectedBlocksCommand != null &&
                               attrWin.ViewModel.ResetAllBlockColorsCommand != null &&
                               attrWin.ViewModel.ResetSelectedPipeToAutoCommand != null,
                        "ucPipeAttributeWindow 应正确暴露全套编辑、建块与还原命令");
                }
                catch (System.Exception ex)
                {
                    threadException = ex;
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join();
            if (threadException != null) throw threadException;
        }

        private static void TestTreePageSizeConfigPersistenceAndClamping()
        {
            var defaultUi = new UiSettings();
            AssertTrue(defaultUi.PipeAttributeTreePageSize == 100 && defaultUi.GetEffectivePipeAttributeTreePageSize() == 100,
                "UiSettings.PipeAttributeTreePageSize 默认值应为 100");

            defaultUi.PipeAttributeTreePageSize = 50;
            AssertTrue(defaultUi.GetEffectivePipeAttributeTreePageSize() == 50, "自定义 50 应原样生效");
            defaultUi.PipeAttributeTreePageSize = 200;
            AssertTrue(defaultUi.GetEffectivePipeAttributeTreePageSize() == 200, "自定义 200 应原样生效");
            defaultUi.PipeAttributeTreePageSize = 0;
            AssertTrue(defaultUi.GetEffectivePipeAttributeTreePageSize() == 100, "配置为 0 时应回退默认 100");
            defaultUi.PipeAttributeTreePageSize = -25;
            AssertTrue(defaultUi.GetEffectivePipeAttributeTreePageSize() == 100, "配置为负数时应回退默认 100");
            defaultUi.PipeAttributeTreePageSize = 3;
            AssertTrue(defaultUi.GetEffectivePipeAttributeTreePageSize() == UiSettings.MinPipeAttributeTreePageSize,
                $"低于最小阈值应约束为 {UiSettings.MinPipeAttributeTreePageSize}");
            defaultUi.PipeAttributeTreePageSize = 99999;
            AssertTrue(defaultUi.GetEffectivePipeAttributeTreePageSize() == UiSettings.MaxPipeAttributeTreePageSize,
                $"超过最大阈值应约束为 {UiSettings.MaxPipeAttributeTreePageSize}");

            string originalConfigPath = ConfigManager.ActiveConfigFilePath;
            string tempDir = Path.Combine(Path.GetTempPath(), $"pipe_attr_cfg_test_{Guid.NewGuid():N}");
            string tempConfigPath = Path.Combine(tempDir, "Config.json");
            try
            {
                Directory.CreateDirectory(tempDir);
                var cfg = AppConfig.CreateDefault();
                cfg.Ui.PipeAttributeTreePageSize = 200;
                AssertTrue(ConfigManager.TryWriteCommentedConfigFile(tempConfigPath, cfg), "应成功写入带注释的 Config.json");

                string jsonText = File.ReadAllText(tempConfigPath);
                AssertTrue(jsonText.Contains("PipeAttributeTreePageSize") && jsonText.Contains("200"),
                    "生成的 Config.json 应包含 PipeAttributeTreePageSize 参数");

                var loaded = ConfigManager.Load(tempConfigPath, suppressUiAlerts: true);
                AssertTrue(loaded.Ui.PipeAttributeTreePageSize == 200,
                    $"重新加载 Config.json 后 PipeAttributeTreePageSize 预期 200，实际 {loaded.Ui.PipeAttributeTreePageSize}");

                var vm = new PipeAttributeWindowViewModel();
                AssertTrue(vm.TreePageSize == 200, $"ViewModel.TreePageSize 应读取当前配置 200，实际 {vm.TreePageSize}");

                // 验证旧版 Config.json 缺失新增字段（如 PipeAttributeTreePageSize）时，加载会自动补写回磁盘且完整保留用户自定义参数
                string legacyConfigPath = Path.Combine(tempDir, "LegacyConfig.json");
                var legacyCfg = AppConfig.CreateDefault();
                legacyCfg.General.GripLimit = 360;
                AssertTrue(ConfigManager.TryWriteCommentedConfigFile(legacyConfigPath, legacyCfg), "应成功生成旧版测试配置");
                string strippedText = File.ReadAllText(legacyConfigPath);
                int idxKey = strippedText.IndexOf("\"PipeAttributeTreePageSize\"", StringComparison.Ordinal);
                AssertTrue(idxKey > 0, "模板中应存在 PipeAttributeTreePageSize 键");
                string legacyWithoutNewKey = System.Text.RegularExpressions.Regex.Replace(
                    strippedText,
                    @",\s*""PipeAttributeTreePageSize""\s*:\s*\d+",
                    string.Empty);
                File.WriteAllText(legacyConfigPath, legacyWithoutNewKey);
                AssertTrue(!File.ReadAllText(legacyConfigPath).Contains("\"PipeAttributeTreePageSize\""), "前置旧版文件不应含 PipeAttributeTreePageSize 配置键");

                var upgraded = ConfigManager.Load(legacyConfigPath, suppressUiAlerts: true);
                AssertTrue(!ConfigManager.LastLoadHadError, "加载缺失新增字段的旧版 Config.json 不应触发错误回退");
                AssertTrue(upgraded.General.GripLimit == 360 && upgraded.Ui.PipeAttributeTreePageSize == 100,
                    $"自动升级后应保留用户参数 GripLimit=360 且补齐默认 PipeAttributeTreePageSize=100，实际 ({upgraded.General.GripLimit}, {upgraded.Ui.PipeAttributeTreePageSize})");
                string upgradedText = File.ReadAllText(legacyConfigPath);
                AssertTrue(upgradedText.Contains("\"PipeAttributeTreePageSize\": 100") && upgradedText.Contains("\"GripLimit\": 360"),
                    "旧版 Config.json 加载后应自动将缺失的新增字段补写回磁盘文件并保留原参数");
            }
            finally
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(originalConfigPath))
                    {
                        ConfigManager.Load(originalConfigPath, suppressUiAlerts: true);
                    }
                    if (Directory.Exists(tempDir))
                    {
                        Directory.Delete(tempDir, true);
                    }
                }
                catch
                {
                    // 忽略临时目录清理异常
                }
            }
        }

        private static void TestProgressiveLazyLoadingOnLargeDataset()
        {
            System.Exception threadException = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    var schemas = PipeAttributeSchemaReader.CreateDefaultSchemas();
                    var records = new List<PipeAttributeRecord>(1250);
                    for (int i = 1; i <= 1250; i++)
                    {
                        records.Add(new PipeAttributeRecord
                        {
                            PipeHandle = $"P{i:D4}",
                            LayerName = (i % 2 == 0) ? "3-污水管-现状" : "3-污水管-2025新建",
                            GeometryLengthMeters = 30.0 + (i % 50),
                            GroupState = PipeAttributeGroupState.PendingUpdate,
                            SummarySuffix = "未建块",
                            Fields = schemas.Select(s => new PipeAttributeFieldEntry
                            {
                                Tag = s.Tag,
                                DisplayName = s.DisplayLabel,
                                Value = string.Equals(s.Tag, "WIDTH", StringComparison.OrdinalIgnoreCase) ? "600" : "1",
                                State = PipeAttributeFieldState.AutoMatched,
                                OrderIndex = s.OrderIndex
                            }).ToList()
                        });
                    }

                    var snapshot = new PipeAttributeSnapshot
                    {
                        BlockName = "ws",
                        FieldSchemas = schemas,
                        AvailableLayers = new List<string> { "3-污水管-现状", "3-污水管-2025新建" },
                        Records = records
                    };

                    var control = new ucPipeAttributeWindow();
                    var vm = control.ViewModel;
                    vm.TreePageSize = 100;
                    int locateCalls = 0;
                    vm.LocateInCadHook = (_, __) => locateCalls++;

                    control.LoadSnapshot(snapshot);
                    control.Measure(new System.Windows.Size(430, 620));
                    control.Arrange(new System.Windows.Rect(0, 0, 430, 620));
                    control.UpdateLayout();

                    var pendingUpdateGroup = vm.TreeNodes[1];
                    AssertTrue(!pendingUpdateGroup.IsExpanded, "1250 条管线初始打开时分组应默认收拢");
                    AssertTrue(pendingUpdateGroup.TotalRecordCount == 1250 && pendingUpdateGroup.CountText == "(1250)",
                        $"分组应显示完整数量 (1250)，实际 {pendingUpdateGroup.CountText}");
                    AssertTrue(pendingUpdateGroup.LoadedCount == 0 && pendingUpdateGroup.Children.Count == 1 && pendingUpdateGroup.Children[0].IsPlaceholder,
                        "收拢状态应零叶子节点实例化，仅保留 1 个轻量占位节点");
                    AssertTrue(locateCalls == 0, "打开时不应触发 CAD 定位");

                    // 首次展开：仅加载前 100 条 + 1 个加载更多哨兵
                    pendingUpdateGroup.IsExpanded = true;
                    AssertTrue(pendingUpdateGroup.LoadedCount == 100, $"首次展开预期加载 100 条，实际 {pendingUpdateGroup.LoadedCount}");
                    AssertTrue(pendingUpdateGroup.Children.Count == 101 && pendingUpdateGroup.Children[100].IsLoadMoreSentinel,
                        "首次展开末尾应包含加载更多哨兵节点");
                    AssertTrue(pendingUpdateGroup.Children[100].Title.Contains("100") && pendingUpdateGroup.Children[100].Title.Contains("1250"),
                        $"哨兵节点文案异常：{pendingUpdateGroup.Children[100].Title}");

                    // 点击哨兵节点应立即追加下一批（100 -> 200），且不会选中哨兵或触发 CAD 定位
                    var sentinel = pendingUpdateGroup.Children[100];
                    vm.HandleTreeNodeClick(sentinel, ctrlPressed: false, shiftPressed: false, userInitiated: true);
                    AssertTrue(pendingUpdateGroup.LoadedCount == 200 && pendingUpdateGroup.Children.Count == 201,
                        $"点击加载更多后预期已加载 200 条，实际 {pendingUpdateGroup.LoadedCount}");
                    AssertTrue(vm.SelectedTreeNode == null && locateCalls == 0,
                        "点击加载更多哨兵不应触发节点选中或 CAD 跳转");

                    // 跨未加载批次跳转定位 #650（第 7 批）：自动加载至 700 并选中 P0650
                    AssertTrue(vm.SelectPipeByHandle("P0650", fromCadSelection: true), "应成功定位尚未加载的 P0650");
                    AssertTrue(pendingUpdateGroup.LoadedCount == 700,
                        $"定位 P0650 后预期已加载至 700 条，实际 {pendingUpdateGroup.LoadedCount}");
                    AssertTrue(vm.SelectedTreeNode?.Record?.PipeHandle == "P0650",
                        "定位后当前选中节点应为 P0650");

                    // 收起分组：自动回收内存至 1 个轻量占位节点
                    pendingUpdateGroup.IsExpanded = false;
                    AssertTrue(pendingUpdateGroup.LoadedCount == 0 && pendingUpdateGroup.Children.Count == 1 && pendingUpdateGroup.Children[0].IsPlaceholder,
                        "收起分组后应回收已加载叶子节点并恢复轻量占位");

                    // 自定义每批 50 条展开验证
                    vm.TreePageSize = 50;
                    pendingUpdateGroup.IsExpanded = true;
                    AssertTrue(pendingUpdateGroup.LoadedCount == 50 && pendingUpdateGroup.Children.Count == 51,
                        $"配置单批 50 条后首次展开应加载 50 条，实际 {pendingUpdateGroup.LoadedCount}");

                    // 关键字搜索命中 > 50 条（例如搜索 '3-污水管-现状' 命中 625 条）应自动展开并按 TreePageSize 分批加载首批 50 条，避免全收拢误以为无结果
                    vm.SearchKeyword = "3-污水管-现状";
                    AssertTrue(vm.TreeNodes[1].TotalRecordCount == 625 &&
                               vm.TreeNodes[1].IsExpanded &&
                               vm.TreeNodes[1].LoadedCount == 50 &&
                               vm.TreeNodes[1].HasMoreRecords,
                        $"关键字搜索大量命中时应自动展开并仅分批加载首批 50 条，实际 IsExpanded={vm.TreeNodes[1].IsExpanded}, LoadedCount={vm.TreeNodes[1].LoadedCount}");

                    // 关键字精确搜索命中 <= 50 条（例如搜索 'P0650' 命中 1 条）应自动展开
                    vm.SearchKeyword = "P0650";
                    AssertTrue(vm.TreeNodes[1].TotalRecordCount == 1 && vm.TreeNodes[1].IsExpanded && vm.TreeNodes[1].LoadedCount == 1,
                        "关键字精确搜索少量命中时应自动展开对应分组");
                }
                catch (System.Exception ex)
                {
                    threadException = ex;
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join();
            if (threadException != null) throw threadException;
        }

        private static void TestParentGroupFullBatchTargetUnderPaging()
        {
            string planDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");

            using (var planDb = new Database(false, true))
            {
                planDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                planDb.CloseInput(true);

                var vm = new PipeAttributeWindowViewModel();
                vm.TreePageSize = 50;
                vm.LoadFromDatabase(planDb, null, prevDwgPath);

                // 找到记录数超过 50 的分组（真实新版样图待更新或待核查通常 > 100 条）
                var largeGroup = vm.TreeNodes.FirstOrDefault(g => g.TotalRecordCount > 50);
                AssertTrue(largeGroup != null, "真实新版样图应至少存在一个超过 50 条记录的分组");

                // 场景 1：分组完全收拢（LoadedCount == 0）时选中父节点，批量目标必须覆盖全部 BackingRecords
                AssertTrue(!largeGroup.IsExpanded && largeGroup.LoadedCount == 0, "初始该分组应处于收拢且未加载状态");
                vm.HandleTreeNodeClick(largeGroup, ctrlPressed: false, shiftPressed: false, userInitiated: false);
                var targetsCollapsed = vm.GetTargetRecordsForUpsert();
                AssertTrue(targetsCollapsed.Count == largeGroup.TotalRecordCount,
                    $"收拢态父节点批量目标数应为全量 {largeGroup.TotalRecordCount}，实际仅 {targetsCollapsed.Count}");
                AssertTrue(vm.UpsertBlocksMenuHeader.Contains($"({largeGroup.TotalRecordCount} 条)"),
                    $"父节点右键菜单应显示全量条数 ({largeGroup.TotalRecordCount} 条)，实际：{vm.UpsertBlocksMenuHeader}");

                // 场景 2：仅展开加载首批 50 条时选中父节点，批量目标仍必须覆盖全部 BackingRecords
                largeGroup.IsExpanded = true;
                AssertTrue(largeGroup.LoadedCount == 50, $"首批展开应仅加载 50 条，实际 {largeGroup.LoadedCount}");
                vm.HandleTreeNodeClick(largeGroup, ctrlPressed: false, shiftPressed: false, userInitiated: false);
                var targetsPartial = vm.GetTargetRecordsForUpsert();
                AssertTrue(targetsPartial.Count == largeGroup.TotalRecordCount,
                    $"仅加载 50 条时父节点批量目标数仍应为全量 {largeGroup.TotalRecordCount}，实际仅 {targetsPartial.Count}");
            }
        }

        private static void TestGroupStateReflowOnEditAndResetToAuto()
        {
            string planDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");

            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                workDb.CloseInput(true);

                var vm = new PipeAttributeWindowViewModel();
                vm.LoadFromDatabase(workDb, null, prevDwgPath);

                // 1. 定位 105 号管线（初始缺 WIDTH -> 位于【待核查】）
                AssertTrue(vm.SelectPipeByHandle("105", fromCadSelection: true), "应找到 105 号管线");
                var rec105 = vm.SelectedTreeNode.Record;
                AssertTrue(rec105.GroupState == PipeAttributeGroupState.PendingCheck, "初始 105 应在【待核查】分组");
                AssertTrue(vm.TreeNodes[0].ContainsBackingHandle("105"), "待核查节点应包含 105");

                // 2. 手动更新管径 WIDTH=400 -> 105 应即时流转至【待更新】
                var widthRow = vm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "WIDTH", StringComparison.OrdinalIgnoreCase));
                widthRow.EditValue = "400";
                AssertTrue(rec105.GroupState == PipeAttributeGroupState.PendingUpdate,
                    $"补填 WIDTH=400 后 105 应流转至【待更新】，实际为 {rec105.GroupState}");
                AssertTrue(vm.TreeNodes[1].ContainsBackingHandle("105") && !vm.TreeNodes[0].ContainsBackingHandle("105"),
                    "左侧树应即时将 105 从待核查迁移至待更新");

                // 3. 生成 ws 块 -> 105 应进入【已更新】
                AssertTrue(vm.ExecuteUpsertSelectedBlocks(), "为 105 生成 ws 块应成功");
                AssertTrue(rec105.HasBoundBlock && rec105.GroupState == PipeAttributeGroupState.Updated,
                    $"建块后 105 应进入【已更新】，实际为 {rec105.GroupState}");
                AssertTrue(vm.TreeNodes[2].ContainsBackingHandle("105"), "已更新节点应包含 105");

                // 4. 在【已更新】下右键执行“重置全部字段为自动匹配值” -> WIDTH 恢复缺失，105 应立刻回流至【待核查】且同步图纸块
                vm.ResetSelectedPipesToAuto();
                AssertTrue(rec105.GroupState == PipeAttributeGroupState.PendingCheck,
                    $"重置为自动匹配值后 105 应立即回流至【待核查】，实际仍为 {rec105.GroupState}");
                AssertTrue(vm.TreeNodes[0].ContainsBackingHandle("105") && !vm.TreeNodes[2].ContainsBackingHandle("105"),
                    "左侧树应将 105 从已更新立即迁回待核查");
                AssertTrue(vm.SelectedTreeNode?.Record?.PipeHandle == "105", "迁回待核查后应继续保持 105 选中状态");

                var attrsAfterReset = ReadWsBlockAttributesFromDb(workDb, rec105.BlockId);
                AssertTrue(attrsAfterReset.TryGetValue("WIDTH", out string cadWidthAfterReset) && string.IsNullOrEmpty(cadWidthAfterReset),
                    $"重置自动匹配值后图纸 ws 块 WIDTH 应同步清空，实际为 '{cadWidthAfterReset}'");

                // 5. 再次填写 WIDTH=500 -> 因已有绑定块应即时回到【已更新】；单字段 ResetFieldToAuto("WIDTH") -> 再次即时回流【待核查】
                var widthRow2 = vm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "WIDTH", StringComparison.OrdinalIgnoreCase));
                widthRow2.EditValue = "500";
                AssertTrue(rec105.GroupState == PipeAttributeGroupState.Updated && vm.TreeNodes[2].ContainsBackingHandle("105"),
                    "已有绑定块时重新填回 WIDTH=500 应即时进入【已更新】");

                vm.ResetFieldToAuto("WIDTH");
                AssertTrue(rec105.GroupState == PipeAttributeGroupState.PendingCheck && vm.TreeNodes[0].ContainsBackingHandle("105"),
                    "单字段恢复自动匹配值后 105 应即时回流至【待核查】");
            }
        }

        private static void TestDualPaletteProgrammaticSelectionIsolation()
        {
            AssertTrue(!process_pipeline.Core.CadSelectionSyncBehavior.IsSyncSuppressed,
                "初始状态不应处于程序化选中屏蔽态");

            using (process_pipeline.Core.CadSelectionSyncBehavior.SuppressSyncScope(trailingCooldownMs: 40))
            {
                AssertTrue(process_pipeline.Core.CadSelectionSyncBehavior.IsSyncSuppressed,
                    "进入 SuppressSyncScope 后 IsSyncSuppressed 应为 true");

                using (process_pipeline.Core.CadSelectionSyncBehavior.SuppressSyncScope(trailingCooldownMs: 0))
                {
                    AssertTrue(process_pipeline.Core.CadSelectionSyncBehavior.IsSyncSuppressed,
                        "嵌套作用域内 IsSyncSuppressed 应保持 true");
                }

                AssertTrue(process_pipeline.Core.CadSelectionSyncBehavior.IsSyncSuppressed,
                    "内层作用域退出后外层尚未退出，IsSyncSuppressed 仍应为 true");
            }

            // 退出瞬间应处于尾随冷却窗口内以吸收 AutoCAD 延迟派发的 ImpliedSelectionChanged
            AssertTrue(process_pipeline.Core.CadSelectionSyncBehavior.IsSyncSuppressed,
                "退出后短暂冷却窗口内应继续屏蔽程序化选中回响");

            Thread.Sleep(60);
            AssertTrue(!process_pipeline.Core.CadSelectionSyncBehavior.IsSyncSuppressed,
                "冷却窗口结束后应自动恢复正常图面点选同步");
        }

        private static void TestCategoryCodeStorageCadLabelAndDisplayNamesConfig()
        {
            // 1. 校验 16 项字段中文显示名称与用户规范表逐一对齐
            var expectedLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["QSBG"] = "起始标高 (QSBG)",
                ["MDBG"] = "终点标高 (MDBG)",
                ["QSMS"] = "起始埋深 (QSMS)",
                ["MDMS"] = "终点埋深 (MDMS)",
                ["PD"] = "坡度 (PD)",
                ["LEN"] = "管线长度 (LEN)",
                ["TYPE"] = "类型 (TYPE)",
                ["GHZT"] = "规划状态 (GHZT)",
                ["WIDTH"] = "管径（宽度） (WIDTH)",
                ["HEITH"] = "高度 (HEITH)",
                ["YWIDTH"] = "原管径（宽度） (YWIDTH)",
                ["YHEITH"] = "原高度 (YHEITH)",
                ["LX"] = "流向 (LX)",
                ["SJLY"] = "数据来源 (SJLY)",
                ["BZRQ"] = "编制日期 (BZRQ)",
                ["BZH"] = "备注 (BZH)"
            };
            foreach (var kv in expectedLabels)
            {
                string actual = PipeAttributeSchemaReader.FormatDisplayLabel(kv.Key);
                AssertTrue(string.Equals(actual, kv.Value, StringComparison.Ordinal),
                    $"字段 {kv.Key} 中文显示名预期 '{kv.Value}'，实际 '{actual}'");
            }

            // 2. 校验 4 个分类字段下拉项格式为“编号 - 中文名”
            var typeOpts = PipeAttributeSchemaReader.GetFieldSuggestions("TYPE");
            var ghztOpts = PipeAttributeSchemaReader.GetFieldSuggestions("GHZT");
            var lxOpts = PipeAttributeSchemaReader.GetFieldSuggestions("LX");
            var sjlyOpts = PipeAttributeSchemaReader.GetFieldSuggestions("SJLY");

            AssertTrue(typeOpts != null && typeOpts.SequenceEqual(new[] { "1 - 污水管渠", "2 - 污水压力管" }),
                $"TYPE 默认下拉项预期 ['1 - 污水管渠', '2 - 污水压力管']，实际 [{string.Join(", ", typeOpts ?? Array.Empty<string>())}]");
            AssertTrue(ghztOpts != null && ghztOpts.SequenceEqual(new[] { "1 - 规划新建", "2 - 规划改建", "3 - 待补测现状管" }),
                $"GHZT 下拉项不符：{string.Join(", ", ghztOpts ?? Array.Empty<string>())}");
            AssertTrue(lxOpts != null && lxOpts.SequenceEqual(new[] { "1 - 自西向东", "2 - 自东向西", "3 - 自南向北", "4 - 自北向南" }),
                $"LX 下拉项不符：{string.Join(", ", lxOpts ?? Array.Empty<string>())}");
            AssertTrue(sjlyOpts != null && sjlyOpts.SequenceEqual(new[] { "1 - 无任何调整", "2 - 改属性", "3 - 新增入库" }),
                $"SJLY 下拉项不符：{string.Join(", ", sjlyOpts ?? Array.Empty<string>())}");

            // 3. 真实图纸端到端校验：默认 TYPE=1，下拉选 "编号 - 中文" -> 内部存编号 -> 图纸 ws 块写中文 -> 关图重读还原为内部编号
            string planDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");
            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                workDb.CloseInput(true);

                var vm = new PipeAttributeWindowViewModel();
                vm.LoadFromDatabase(workDb, null, prevDwgPath);
                AssertTrue(vm.SelectPipeByHandle("105", fromCadSelection: true), "应找到 105 号管线");
                var rec105 = vm.SelectedTreeNode.Record;
                AssertTrue(rec105.GetField("TYPE").Value == "1", $"新建/默认管线 TYPE 应默认为 '1'（污水管渠），实际 '{rec105.GetField("TYPE").Value}'");

                vm.CurrentAttributeRows.First(r => r.Tag == "WIDTH").EditValue = "600";
                vm.CurrentAttributeRows.First(r => r.Tag == "TYPE").SelectedEnumOption = "2 - 污水压力管";
                vm.CurrentAttributeRows.First(r => r.Tag == "GHZT").SelectedEnumOption = "2 - 规划改建";
                vm.CurrentAttributeRows.First(r => r.Tag == "LX").SelectedEnumOption = "4 - 自北向南";
                vm.CurrentAttributeRows.First(r => r.Tag == "SJLY").SelectedEnumOption = "3 - 新增入库";

                // 内存中只存编号
                AssertTrue(rec105.GetField("TYPE").Value == "2", $"TYPE 内部应存编号 '2'，实际 '{rec105.GetField("TYPE").Value}'");
                AssertTrue(rec105.GetField("GHZT").Value == "2", $"GHZT 内部应存编号 '2'，实际 '{rec105.GetField("GHZT").Value}'");
                AssertTrue(rec105.GetField("LX").Value == "4", $"LX 内部应存编号 '4'，实际 '{rec105.GetField("LX").Value}'");
                AssertTrue(rec105.GetField("SJLY").Value == "3", $"SJLY 内部应存编号 '3'，实际 '{rec105.GetField("SJLY").Value}'");

                // UI 属性表显示“编号 - 中文名”
                AssertTrue(vm.CurrentAttributeRows.First(r => r.Tag == "TYPE").DisplayValue == "2 - 污水压力管",
                    "属性表 TYPE 单元格应显示 '2 - 污水压力管'");
                AssertTrue(vm.CurrentAttributeRows.First(r => r.Tag == "SJLY").DisplayValue == "3 - 新增入库",
                    "属性表 SJLY 单元格应显示 '3 - 新增入库'");
                AssertTrue(vm.CurrentAttributeRows.First(r => r.Tag == "LX").DisplayValue == "4 - 自北向南",
                    "属性表 LX 单元格应显示 '4 - 自北向南'");

                // 生成 ws 块 -> CAD 图面 ws 块属性应显示对应中文
                AssertTrue(vm.ExecuteUpsertSelectedBlocks(), "为 105 生成 ws 块应成功");
                var cadAttrs = ReadWsBlockAttributesFromDb(workDb, rec105.BlockId);
                AssertTrue(cadAttrs["TYPE"] == "污水压力管", $"图纸 ws 块 TYPE 应显示 '污水压力管'，实际 '{cadAttrs["TYPE"]}'");
                AssertTrue(cadAttrs["GHZT"] == "规划改建", $"图纸 ws 块 GHZT 应显示 '规划改建'，实际 '{cadAttrs["GHZT"]}'");
                AssertTrue(cadAttrs["LX"] == "自北向南", $"图纸 ws 块 LX 应显示 '自北向南'，实际 '{cadAttrs["LX"]}'");
                AssertTrue(cadAttrs["SJLY"] == "新增入库", $"图纸 ws 块 SJLY 应显示 '新增入库'，实际 '{cadAttrs["SJLY"]}'");

                // 从图纸重新加载 -> 中文属性块值自动归一化回内部编号
                var reloadedSnap = PipeAttributeBasicLoader.LoadSnapshot(workDb, null, prevDwgPath);
                var reloaded105 = reloadedSnap.Records.First(r => string.Equals(r.PipeHandle, "105", StringComparison.OrdinalIgnoreCase));
                AssertTrue(reloaded105.GetField("TYPE").Value == "2" &&
                           reloaded105.GetField("GHZT").Value == "2" &&
                           reloaded105.GetField("LX").Value == "4" &&
                           reloaded105.GetField("SJLY").Value == "3",
                    "重读图纸 ws 块中文值后应自动归一化回内部编号 (2, 2, 4, 3)");
            }

            // 4. Config.json 持久化配置校验（验证写入后包含 AttributeFieldDisplayNames 与 AttributeFieldCategories 及自定义扩展）
            string tempDir = Path.Combine(Path.GetTempPath(), $"pipe_attr_dict_cfg_{Guid.NewGuid():N}");
            string tempCfgPath = Path.Combine(tempDir, "Config.json");
            string originalCfgPath = ConfigManager.ActiveConfigFilePath;
            try
            {
                Directory.CreateDirectory(tempDir);
                var cfg = AppConfig.CreateDefault();
                cfg.Maintenance.AttributeFieldCategories["TYPE"]["3"] = "截流干管";
                AssertTrue(ConfigManager.TryWriteCommentedConfigFile(tempCfgPath, cfg), "应成功写入含字段名与分类字典的 Config.json");

                var loaded = ConfigManager.Load(tempCfgPath, suppressUiAlerts: true);
                AssertTrue(loaded.Maintenance.AttributeFieldDisplayNames["MDBG"] == "终点标高" &&
                           loaded.Maintenance.AttributeFieldDisplayNames["LEN"] == "管线长度" &&
                           loaded.Maintenance.AttributeFieldDisplayNames["TYPE"] == "类型",
                    "Config.json 应正确持久化字段中文显示名称");
                var customTypeOpts = PipeAttributeSchemaReader.GetFieldSuggestions("TYPE");
                AssertTrue(customTypeOpts != null &&
                           customTypeOpts.Contains("1 - 污水管渠") &&
                           customTypeOpts.Contains("2 - 污水压力管") &&
                           customTypeOpts.Contains("3 - 截流干管"),
                    "在 Config.json 中扩展 TYPE 分类字典后，下拉列表应实时生效");
            }
            finally
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(originalCfgPath))
                    {
                        ConfigManager.Load(originalCfgPath, suppressUiAlerts: true);
                    }
                    if (Directory.Exists(tempDir))
                    {
                        Directory.Delete(tempDir, true);
                    }
                }
                catch { }
            }

            // 5. 真实 WPF STA 视觉树冒烟：验证 AttrCellComboBoxStyle 加载无异常且 4 个分类字段均为常驻可见 ComboBox
            System.Exception wpfEx = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    var ctrl = new ucPipeAttributeWindow();
                    ctrl.LoadSnapshot(CreateThreePipeTestSnapshot());
                    ctrl.ViewModel.TreeNodes[1].IsExpanded = true;
                    ctrl.ViewModel.HandleTreeNodeClick(ctrl.ViewModel.TreeNodes[1].Children[0], false, false, false);
                    ctrl.Measure(new System.Windows.Size(430, 620));
                    ctrl.Arrange(new System.Windows.Rect(0, 0, 430, 620));
                    ctrl.UpdateLayout();

                    foreach (string catTag in new[] { "TYPE", "GHZT", "LX", "SJLY" })
                    {
                        var row = ctrl.ViewModel.CurrentAttributeRows.First(r =>
                            string.Equals(r.Tag, catTag, StringComparison.OrdinalIgnoreCase));
                        AssertTrue(row.HasEnumSuggestions && row.ComboEditorVisibility == System.Windows.Visibility.Visible,
                            $"分类字段 {catTag} 应启用常驻 ComboBox 展示");
                    }
                }
                catch (System.Exception ex)
                {
                    wpfEx = ex;
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join();
            if (wpfEx != null) throw wpfEx;
        }

        private static void TestFlowArrowFourQuadrantLxMatchingAndFullCheckPipeline()
        {
            // 1. 笛卡尔四象限边界与常规角度分类单测（左闭右开）
            var quadrantCases = new (double angle, string expected)[]
            {
                (-45.0, "1"),
                (0.0, "1"),
                (44.99, "1"),
                (315.0, "1"),
                (359.99, "1"),
                (360.0, "1"),
                (45.0, "3"),
                (90.0, "3"),
                (134.99, "3"),
                (135.0, "2"),
                (180.0, "2"),
                (224.99, "2"),
                (225.0, "4"),
                (270.0, "4"),
                (-90.0, "4"),
                (314.99, "4")
            };
            foreach (var c in quadrantCases)
            {
                string actual = process_pipeline.Geometry.GeometryHelper.ClassifyFlowDirectionCode(c.angle);
                AssertTrue(actual == c.expected,
                    $"角度 {c.angle}° 四象限分类预期 '{c.expected}'，实际 '{actual}'");
            }
            AssertTrue(string.IsNullOrEmpty(process_pipeline.Geometry.GeometryHelper.ClassifyFlowDirectionCode(double.NaN)),
                "NaN 角度应返回空字符串");

            // 2. 合成图全场景校验：四象限顺向、反向管线按箭头填LX（选项A）、一管多箭头冲突、无箭头缺项待核查
            using (var synDb = new Database(true, true))
            {
                string hEast, hNorth, hWest, hSouth, hReverse, hConflict, hNoArrow;
                string arrowEastHandle, arrowReverseHandle;
                using (Transaction tr = synDb.TransactionManager.StartTransaction())
                {
                    var lt = (LayerTable)tr.GetObject(synDb.LayerTableId, OpenMode.ForWrite);
                    foreach (string layerName in new[] { "3-污水管-2025新建", "3-标注-流向", "3-标注-管径" })
                    {
                        if (!lt.Has(layerName))
                        {
                            var ltr = new LayerTableRecord { Name = layerName };
                            lt.Add(ltr);
                            tr.AddNewlyCreatedDBObject(ltr, true);
                        }
                    }

                    var bt = (BlockTable)tr.GetObject(synDb.BlockTableId, OpenMode.ForWrite);
                    var arrowBtr = new BlockTableRecord { Name = "TEST_ARROW_BLK" };
                    ObjectId arrowBlkId = bt.Add(arrowBtr);
                    tr.AddNewlyCreatedDBObject(arrowBtr, true);

                    var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                    string AddPipeAndLabel(Point2d p0, Point2d p1)
                    {
                        var pl = new Polyline(2);
                        pl.AddVertexAt(0, p0, 0, 0, 0);
                        pl.AddVertexAt(1, p1, 0, 0, 0);
                        ms.AppendEntity(pl);
                        tr.AddNewlyCreatedDBObject(pl, true);
                        pl.Layer = "3-污水管-2025新建";
                        pl.ColorIndex = 1;

                        var txt = new DBText
                        {
                            TextString = "d600",
                            Height = 2.5,
                            Position = new Point3d((p0.X + p1.X) * 0.5, (p0.Y + p1.Y) * 0.5 + 3.0, 0)
                        };
                        ms.AppendEntity(txt);
                        tr.AddNewlyCreatedDBObject(txt, true);
                        txt.Layer = "3-标注-管径";
                        return pl.Handle.ToString();
                    }

                    string AddArrow(double x, double y, double arrowDirDeg)
                    {
                        // GeometryHelper.ArrowAngle(br) = (br.Rotation * 180/PI + 180) % 360
                        double rotRad = (((arrowDirDeg - 180.0) % 360.0) + 360.0) % 360.0 * Math.PI / 180.0;
                        var br = new BlockReference(new Point3d(x, y, 0), arrowBlkId)
                        {
                            Rotation = rotRad
                        };
                        ms.AppendEntity(br);
                        tr.AddNewlyCreatedDBObject(br, true);
                        br.Layer = "3-标注-流向";
                        return br.Handle.ToString();
                    }

                    // 1) 正东 0° -> LX="1" (自西向东)
                    hEast = AddPipeAndLabel(new Point2d(0, 0), new Point2d(80, 0));
                    arrowEastHandle = AddArrow(40, 2, 0.0);

                    // 2) 正北 90° -> LX="3" (自南向北)
                    hNorth = AddPipeAndLabel(new Point2d(300, 0), new Point2d(300, 80));
                    AddArrow(302, 40, 90.0);

                    // 3) 正西 180° -> LX="2" (自东向西)
                    hWest = AddPipeAndLabel(new Point2d(680, 0), new Point2d(600, 0));
                    AddArrow(640, 2, 180.0);

                    // 4) 正南 270° -> LX="4" (自北向南)
                    hSouth = AddPipeAndLabel(new Point2d(900, 80), new Point2d(900, 0));
                    AddArrow(902, 40, 270.0);

                    // 5) 反向管线（管线自西向东 0°，但箭头指向正西 180°）-> 选项 A：仍自动填 LX="2"（自东向西），同时核查报 DirectionConflict
                    hReverse = AddPipeAndLabel(new Point2d(0, 300), new Point2d(80, 300));
                    arrowReverseHandle = AddArrow(40, 302, 180.0);

                    // 6) 一管多箭头方向冲突（同向 0° + 反向 180°）-> LX 留空标红，进入待核查
                    hConflict = AddPipeAndLabel(new Point2d(300, 300), new Point2d(380, 300));
                    AddArrow(320, 302, 0.0);
                    AddArrow(360, 302, 180.0);

                    // 7) 无匹配箭头且无上版数据 -> LX 留空标红，进入待核查
                    hNoArrow = AddPipeAndLabel(new Point2d(600, 300), new Point2d(680, 300));

                    tr.Commit();
                }

                var synSession = DocumentSessionManager.GetOrCreateSession(synDb);
                synSession.ClearAll();

                var synSnap = PipeAttributeAggregator.BuildAggregatedSnapshot(synDb, synSession);

                var recEast = synSnap.Records.First(r => r.PipeHandle == hEast);
                var recNorth = synSnap.Records.First(r => r.PipeHandle == hNorth);
                var recWest = synSnap.Records.First(r => r.PipeHandle == hWest);
                var recSouth = synSnap.Records.First(r => r.PipeHandle == hSouth);
                var recRev = synSnap.Records.First(r => r.PipeHandle == hReverse);
                var recConflict = synSnap.Records.First(r => r.PipeHandle == hConflict);
                var recNoArrow = synSnap.Records.First(r => r.PipeHandle == hNoArrow);

                AssertTrue(recEast.GetField("LX").Value == "1" && recEast.GetField("LX").SourceHandle == arrowEastHandle,
                    $"正东箭头管线 LX 应为 '1' 且溯源箭头 [{arrowEastHandle}]，实际='{recEast.GetField("LX").Value}' / '{recEast.GetField("LX").SourceHandle}'");
                AssertTrue(recNorth.GetField("LX").Value == "3", $"正北箭头管线 LX 应为 '3'，实际='{recNorth.GetField("LX").Value}'");
                AssertTrue(recWest.GetField("LX").Value == "2", $"正西箭头管线 LX 应为 '2'，实际='{recWest.GetField("LX").Value}'");
                AssertTrue(recSouth.GetField("LX").Value == "4", $"正南箭头管线 LX 应为 '4'，实际='{recSouth.GetField("LX").Value}'");

                // 验证选项 A：管线与箭头反向时，LX 仍依箭头方向填 "2"，且提示包含反向待核查
                var revLx = recRev.GetField("LX");
                AssertTrue(revLx.Value == "2" &&
                           revLx.State == PipeAttributeFieldState.AutoMatched &&
                           revLx.SourceHandle == arrowReverseHandle &&
                           revLx.SourceSummary.Contains("管线几何反向待核查"),
                    $"反向管线（选项 A）应直接按箭头朝向填 LX='2' 并标注反向待核查，实际值='{revLx.Value}', 状态={revLx.State}, 摘要='{revLx.SourceSummary}'");

                // 验证多箭头冲突与无箭头均进入待核查并标红
                var conflictLx = recConflict.GetField("LX");
                AssertTrue(string.IsNullOrEmpty(conflictLx.Value) &&
                           conflictLx.State == PipeAttributeFieldState.MissingOrConflict &&
                           recConflict.GroupState == PipeAttributeGroupState.PendingCheck &&
                           recConflict.SummarySuffix == "多箭头冲突",
                    $"多箭头方向冲突管线 LX 应为空标红并归入待核查(多箭头冲突)，实际值='{conflictLx.Value}', 状态={conflictLx.State}, 组={recConflict.GroupState}, 后缀='{recConflict.SummarySuffix}'");

                var noArrowLx = recNoArrow.GetField("LX");
                AssertTrue(string.IsNullOrEmpty(noArrowLx.Value) &&
                           noArrowLx.State == PipeAttributeFieldState.MissingOrConflict &&
                           recNoArrow.GroupState == PipeAttributeGroupState.PendingCheck,
                    $"无箭头且无上版继承管线 LX 应为空标红并归入待核查，实际值='{noArrowLx.Value}', 状态={noArrowLx.State}, 组={recNoArrow.GroupState}");

                // 验证同步执行 ExecuteFullPipelineCheck 会产生反向冲突等核查条目供核查窗口展示
                var pipelineSummary = CheckPipelineCoordinator.ExecuteFullPipelineCheck(
                    synDb, null, allowInteractiveDialog: false, showPalette: false);
                AssertTrue(pipelineSummary != null &&
                           !pipelineSummary.PreCheckBlocked &&
                           pipelineSummary.ExecutedRuleIds.Contains("FlowArrow", StringComparer.OrdinalIgnoreCase) &&
                           pipelineSummary.AllMergedIssues.Any(i => i.TargetHandle == hReverse && i.Type == process_pipeline.Utils.ProblemType.DirectionConflict) &&
                           pipelineSummary.AllMergedIssues.Any(i => i.TargetHandle == hConflict && i.Type == process_pipeline.Utils.ProblemType.OneToMany),
                    "ExecuteFullPipelineCheck 应静默运行含 CHKFLOW 在内的基础核查并检出反向与多箭头冲突供核查窗口列出");
            }

            // 3. 真实样图（新版数据.dwg + 上版数据.dwg）静默 CHKFLOW 触发与流向四象限分布校验
            string newDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");
            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(newDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                workDb.CloseInput(true);

                var session = DocumentSessionManager.GetOrCreateSession(workDb);
                session.ClearAll();

                var snap = PipeAttributeAggregator.BuildAggregatedSnapshot(workDb, session, explicitPreviousDwgPath: prevDwgPath);
                var ctx = session.DatasetContext;

                int arrowMatchedCount = ctx.PlanPipesById.Values.Count(p => !string.IsNullOrWhiteSpace(p.FlowDirectionCode));
                int reversedWithLxCount = ctx.PlanPipesById.Values.Count(p =>
                    p.IsFlowDirectionConsistent == false &&
                    !p.HasFlowArrowConflict &&
                    !string.IsNullOrWhiteSpace(p.FlowDirectionCode));
                int conflictArrowCount = ctx.PlanPipesById.Values.Count(p => p.HasFlowArrowConflict);

                var lxByCode = snap.Records
                    .Select(r => r.GetField("LX")?.Value ?? string.Empty)
                    .GroupBy(v => string.IsNullOrEmpty(v) ? "(空)" : v)
                    .OrderBy(g => g.Key)
                    .Select(g => $"{g.Key}:{g.Count()}")
                    .ToList();

                int withArrowSourceHandle = snap.Records.Count(r =>
                {
                    var f = r.GetField("LX");
                    return f != null && !string.IsNullOrWhiteSpace(f.SourceHandle) && f.SourceSummary.Contains("流向箭头");
                });

                Logger.Info($"[12.9-07] 真实样图静默 CHKFLOW 汇总：箭头匹配={arrowMatchedCount} 条（其中反向仍按箭头填LX={reversedWithLxCount} 条），多箭头冲突={conflictArrowCount} 条，含箭头溯源={withArrowSourceHandle} 条，LX分布=[{string.Join(", ", lxByCode)}]");

                AssertTrue(arrowMatchedCount > 100, $"新版数据.dwg 静默 CHKFLOW 后应有超过 100 条管线自动识别流向编号，实际={arrowMatchedCount}");
                AssertTrue(withArrowSourceHandle > 50, $"应记录流向箭头来源句柄以支持右键定位，实际={withArrowSourceHandle}");
                AssertTrue(snap.Records.All(r =>
                {
                    string v = r.GetField("LX")?.Value ?? string.Empty;
                    return string.IsNullOrEmpty(v) || v == "1" || v == "2" || v == "3" || v == "4";
                }), "全部管线 LX 内部值均须为空或合法四方位编号 1/2/3/4");
            }
        }

        private static void TestToolbarLayerComboNoBlankAndShowSelectedOnlyToggle()
        {
            // 1. 真实 WPF STA 验证：初次打开及反复刷新后图层 ComboBox 绝不为空白，选项无空项，且双切换按钮渲染正常
            System.Exception wpfEx = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    var ctrl = new ucPipeAttributeWindow();
                    var snap1 = CreateThreePipeTestSnapshot();
                    snap1.AvailableLayers.Add("3-污水管-2025新建");
                    snap1.AvailableLayers.Add(string.Empty);
                    snap1.AvailableLayers.Add("   ");
                    snap1.AvailableLayers.Add("全部图层");

                    ctrl.LoadSnapshot(snap1);
                    ctrl.Measure(new System.Windows.Size(430, 620));
                    ctrl.Arrange(new System.Windows.Rect(0, 0, 430, 620));
                    ctrl.UpdateLayout();

                    var cmbLayer = ctrl.FindName("cmbLayerFilter") as System.Windows.Controls.ComboBox;
                    var btnAll = ctrl.FindName("btnShowAllPipes") as System.Windows.Controls.Primitives.ToggleButton;
                    var btnSel = ctrl.FindName("btnShowSelectedOnly") as System.Windows.Controls.Primitives.ToggleButton;
                    var tvPipes = ctrl.FindName("tvPipes") as System.Windows.Controls.TreeView;

                    AssertTrue(cmbLayer != null, "工具栏应存在 cmbLayerFilter 图层筛选下拉框");
                    AssertTrue(btnAll != null && btnSel != null,
                        "顶部工具栏应保留【显示所有管线】与【仅显示选中管线】两个切换按钮");
                    AssertTrue(tvPipes?.ContextMenu != null, "左侧 TreeView 应具备右键菜单");

                    var treeMenuItems = tvPipes.ContextMenu.Items.OfType<System.Windows.Controls.MenuItem>().ToList();
                    var mnuAll = treeMenuItems.FirstOrDefault(m => string.Equals(m.Header as string, "显示所有管线", StringComparison.Ordinal));
                    var mnuSel = treeMenuItems.FirstOrDefault(m => string.Equals(m.Header as string, "仅显示选中管线", StringComparison.Ordinal));
                    AssertTrue(mnuAll != null && mnuSel != null, "左侧 TreeView 右键菜单应同步包含【显示所有管线】与【仅显示选中管线】菜单项");

                    var items = cmbLayer.Items.Cast<object>().Select(x => x as string).ToList();
                    AssertTrue(items.Count >= 3 && items.All(s => !string.IsNullOrWhiteSpace(s)),
                        $"图层下拉选项不应包含空字符串，实际=[{string.Join(", ", items)}]");
                    AssertTrue(items.Count(s => s == PipeAttributeWindowViewModel.AllLayersOption) == 1 &&
                               items[0] == PipeAttributeWindowViewModel.AllLayersOption,
                        "图层下拉首项应唯一为'全部图层'");
                    AssertTrue(cmbLayer.SelectedIndex == 0 &&
                               string.Equals(cmbLayer.SelectedItem as string, PipeAttributeWindowViewModel.AllLayersOption, StringComparison.Ordinal),
                        $"初次加载后图层下拉框应明确选中'全部图层'而非空白，实际 SelectedIndex={cmbLayer.SelectedIndex}, SelectedItem='{cmbLayer.SelectedItem}'");

                    // 选中具体图层后切换到不含该图层的新快照 -> 应自动回落到'全部图层'且绝不显示空白
                    ctrl.ViewModel.SelectedLayerFilter = "3-污水管-现状";
                    AssertTrue(string.Equals(cmbLayer.SelectedItem as string, "3-污水管-现状", StringComparison.Ordinal),
                        "选择具体图层后 ComboBox 应同步显示该图层");

                    var snap2 = CreateThreePipeTestSnapshot();
                    snap2.AvailableLayers.Remove("3-污水管-现状");
                    ctrl.LoadSnapshot(snap2);
                    ctrl.UpdateLayout();
                    AssertTrue(cmbLayer.SelectedIndex == 0 &&
                               string.Equals(cmbLayer.SelectedItem as string, PipeAttributeWindowViewModel.AllLayersOption, StringComparison.Ordinal),
                        $"原选中图层不存在后应回落至'全部图层'，实际 SelectedIndex={cmbLayer.SelectedIndex}, SelectedItem='{cmbLayer.SelectedItem}'");

                    // 验证顶部按钮与左侧树右键菜单默认勾选态同步一致
                    AssertTrue(btnAll.IsChecked == true && btnSel.IsChecked == false &&
                               ctrl.ViewModel.ShowAllPipesCheckVisibility == System.Windows.Visibility.Visible &&
                               ctrl.ViewModel.ShowSelectedOnlyCheckVisibility == System.Windows.Visibility.Hidden,
                        "默认应同步激活工具栏与右键菜单的【显示所有管线】项，【仅显示选中管线】未激活");
                    ctrl.ViewModel.IsShowAllPipes = false;
                    AssertTrue(ctrl.ViewModel.IsShowAllPipes && !ctrl.ViewModel.IsShowSelectedOnly,
                        "重复触发已激活的【显示所有管线】应保持激活状态");

                    // 零选中通过右键菜单命令切换至【仅显示选中管线】-> 工具栏按钮与右键勾选同步互斥切换，列表为 0 并给出清晰提示
                    ctrl.ViewModel.ShowSelectedOnlyCommand.Execute(null);
                    AssertTrue(btnAll.IsChecked == false && btnSel.IsChecked == true &&
                               !ctrl.ViewModel.IsShowAllPipes && ctrl.ViewModel.IsShowSelectedOnly &&
                               ctrl.ViewModel.ShowAllPipesCheckVisibility == System.Windows.Visibility.Hidden &&
                               ctrl.ViewModel.ShowSelectedOnlyCheckVisibility == System.Windows.Visibility.Visible,
                        "通过右键菜单切换至【仅显示选中管线】后工具栏按钮与右键勾选应同步互斥切换");
                    AssertTrue(ctrl.ViewModel.TreeNodes.Sum(g => g.TotalRecordCount) == 0 &&
                               ctrl.ViewModel.EmptyDetailHintText.Contains("当前未选中任何管线"),
                        $"无选中管线时切换至【仅显示选中管线】应显示 0 条及引导提示，实际='{ctrl.ViewModel.EmptyDetailHintText}'");

                    // 通过右键菜单命令切回【显示所有管线】-> 工具栏与右键同步还原
                    ctrl.ViewModel.ShowAllPipesCommand.Execute(null);
                    AssertTrue(btnAll.IsChecked == true && btnSel.IsChecked == false &&
                               ctrl.ViewModel.IsShowAllPipes &&
                               ctrl.ViewModel.ShowAllPipesCheckVisibility == System.Windows.Visibility.Visible &&
                               ctrl.ViewModel.TreeNodes.Sum(g => g.TotalRecordCount) == 3,
                        "通过右键菜单切回【显示所有管线】后工具栏与列表应同步恢复全部 3 条管线");
                }
                catch (System.Exception ex)
                {
                    wpfEx = ex;
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join();
            if (wpfEx != null) throw wpfEx;

            // 2. 真实样图 CAD 选中集与【仅显示选中管线】切换、自动展开与逐条浏览不丢快照校验
            string newDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");
            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(newDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                workDb.CloseInput(true);

                var snap = PipeAttributeBasicLoader.LoadSnapshot(workDb, null, prevDwgPath);
                AssertTrue(snap.Records.Count >= 10, "真实样图管线数应不少于 10 条");

                var vm = new PipeAttributeWindowViewModel();
                vm.LoadSnapshot(snap);

                // 先模拟在图纸中框选 3 条管线，再点击【仅显示选中管线】快速罗列
                var batch1 = snap.Records.Take(3).ToList();
                bool synced1 = vm.SelectByCadObjectIds(batch1.Select(r => r.PipeId).ToList());
                AssertTrue(synced1, "CAD 框选 3 条管线应同步成功");

                vm.IsShowSelectedOnly = true;
                int shownCount1 = vm.TreeNodes.Sum(g => g.TotalRecordCount);
                AssertTrue(shownCount1 == 3 && vm.PipeListHeaderText.StartsWith("已选管线 (3/", StringComparison.Ordinal),
                    $"切至【仅显示选中管线】后应仅列出 3 条选中管线，实际={shownCount1}, 标题='{vm.PipeListHeaderText}'");
                AssertTrue(vm.TreeNodes.Where(g => g.TotalRecordCount > 0).All(g => g.IsExpanded),
                    "切至【仅显示选中管线】后应自动展开含选中管线的分组方便直接浏览");

                // 在仅选中列表中点击单条管线核对属性时，不能把 3 条选中快照冲掉缩小成 1 条
                var firstVisibleLeaf = vm.TreeNodes.SelectMany(g => g.Children).First(c => c.Record != null);
                vm.HandleTreeNodeClick(firstVisibleLeaf, ctrlPressed: false, shiftPressed: false, userInitiated: false);
                AssertTrue(vm.TreeNodes.Sum(g => g.TotalRecordCount) == 3,
                    "在【仅显示选中管线】模式下逐条点击核对时，选中快照集合应稳定保留全部 3 条");

                // 在【仅显示选中管线】模式下于图纸重新框选新的 2 条管线 -> 列表实时刷新为新 2 条
                var batch2 = snap.Records.Skip(5).Take(2).ToList();
                bool synced2 = vm.SelectByCadObjectIds(batch2.Select(r => r.PipeId).ToList());
                AssertTrue(synced2, "仅选中模式下重新框选新 2 条管线应同步成功");
                int shownCount2 = vm.TreeNodes.Sum(g => g.TotalRecordCount);
                var shownHandles2 = vm.TreeNodes.SelectMany(g => g.Children).Where(c => c.Record != null).Select(c => c.Record.PipeHandle).ToList();
                AssertTrue(shownCount2 == 2 &&
                           batch2.All(r => shownHandles2.Contains(r.PipeHandle, StringComparer.OrdinalIgnoreCase)),
                    $"重新框选后仅选中列表应实时更新为新的 2 条管线，实际={shownCount2}");

                // 切回【显示所有管线】-> 恢复全部管线
                vm.IsShowAllPipes = true;
                AssertTrue(vm.TreeNodes.Sum(g => g.TotalRecordCount) == snap.Records.Count,
                    $"切回【显示所有管线】后应恢复全部 {snap.Records.Count} 条管线");
            }
        }

        private static void TestSearchCategoryChineseAutoExpandAndMultiTokenFilter()
        {
            string newDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");
            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(newDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                workDb.CloseInput(true);

                var session = DocumentSessionManager.GetOrCreateSession(workDb);
                session.ClearAll();
                var snap = PipeAttributeAggregator.BuildAggregatedSnapshot(workDb, session, explicitPreviousDwgPath: prevDwgPath);

                var vm = new PipeAttributeWindowViewModel();
                vm.TreePageSize = 50;
                vm.LoadSnapshot(snap);

                // 1. 搜索“污水管渠”（命中 > 50 条）：应有大量命中且自动展开非空分组，单组按 TreePageSize 分批加载首批
                vm.SearchKeyword = "污水管渠";
                int wsgqCount = vm.TreeNodes.Sum(g => g.TotalRecordCount);
                AssertTrue(wsgqCount > 100, $"搜索 '污水管渠' 应命中超过 100 条管线，实际={wsgqCount}");
                AssertTrue(vm.TreeNodes.Where(g => g.TotalRecordCount > 0).All(g => g.IsExpanded && g.LoadedCount <= 50 && g.LoadedCount > 0),
                    "搜索 '污水管渠' 大量命中时应自动展开非空分组并分批加载首批节点");

                // 2. 搜索“新增入库”（命中 > 50 条）：应准确匹配 SJLY="3" 并自动展开
                vm.SearchKeyword = "新增入库";
                int xzrCount = vm.TreeNodes.Sum(g => g.TotalRecordCount);
                int expectedXzr = snap.Records.Count(r => string.Equals(r.GetField("SJLY")?.Value, "3", StringComparison.OrdinalIgnoreCase));
                AssertTrue(xzrCount == expectedXzr && xzrCount > 50,
                    $"搜索 '新增入库' 应精确命中 {expectedXzr} 条 SJLY=3 管线，实际={xzrCount}");
                AssertTrue(vm.TreeNodes.Where(g => g.TotalRecordCount > 0).All(g => g.IsExpanded),
                    "搜索 '新增入库' 后应自动展开命中分组");

                // 3. 搜索固定英文属性代号 'SJLY' / 'BZRQ'：不应再误命中全图 259 条
                vm.SearchKeyword = "SJLY";
                int sjlyTagCount = vm.TreeNodes.Sum(g => g.TotalRecordCount);
                AssertTrue(sjlyTagCount == 0, $"搜索固定属性代号 'SJLY' 不应全图误命中，实际={sjlyTagCount}");

                vm.SearchKeyword = "BZRQ";
                int bzrqTagCount = vm.TreeNodes.Sum(g => g.TotalRecordCount);
                AssertTrue(bzrqTagCount == 0, $"搜索固定属性代号 'BZRQ' 不应全图误命中，实际={bzrqTagCount}");

                // 4. 空格分词多条件交集搜索（例如 "新增入库 600"）
                vm.SearchKeyword = "新增入库 600";
                int multiCount = vm.TreeNodes.Sum(g => g.TotalRecordCount);
                AssertTrue(multiCount > 0 && multiCount < xzrCount,
                    $"空格组合搜索 '新增入库 600' 应取两条件交集 (0 < {multiCount} < {xzrCount})");
            }
        }

        private sealed class DictSearchRecord : process_pipeline.Core.Search.ISearchableRecord
        {
            private readonly Dictionary<string, string> _raw;
            private readonly Dictionary<string, string> _disp;

            public DictSearchRecord(Dictionary<string, string> raw, Dictionary<string, string> disp = null)
            {
                _raw = raw;
                _disp = disp;
            }

            public string GetSearchRawValue(string fieldKey)
            {
                return _raw != null && _raw.TryGetValue(fieldKey, out string v) ? v : string.Empty;
            }

            public string GetSearchDisplayValue(string fieldKey)
            {
                return _disp != null && _disp.TryGetValue(fieldKey, out string v) ? v : null;
            }
        }

        private static void TestStructuredSearchEngineAndHistoryBuffer()
        {
            // 1. 内存搜索历史缓冲校验（上限 10 条、去重置顶、忽略空串、无持久化）
            var history = new process_pipeline.Core.Search.SearchHistoryBuffer(10);
            AssertTrue(!history.Record("") && !history.Record("   "), "空白查询不应写入历史");
            for (int i = 1; i <= 12; i++)
            {
                history.Record($"WIDTH={i * 100}");
            }
            AssertTrue(history.Items.Count == 10 && history.Items[0] == "WIDTH=1200" && history.Items[9] == "WIDTH=300",
                $"历史缓冲应仅保留最新 10 条并倒序置顶，实际数量={history.Items.Count}, 首={history.Items.FirstOrDefault()}, 尾={history.Items.LastOrDefault()}");

            history.Record("width=500");
            AssertTrue(history.Items.Count == 10 && string.Equals(history.Items[0], "width=500", StringComparison.OrdinalIgnoreCase),
                "重复查询（忽略大小写）应去重并置顶");

            // 2. 构造通用搜索字段模式
            var sjlyMap = new Dictionary<string, string> { ["1"] = "无任何调整", ["2"] = "改属性", ["3"] = "新增入库" };
            var lxMap = new Dictionary<string, string> { ["1"] = "自西向东", ["2"] = "自东向西", ["3"] = "自南向北", ["4"] = "自北向南" };
            var typeMap = new Dictionary<string, string> { ["1"] = "污水管渠", ["2"] = "污水压力管" };

            var schema = new process_pipeline.Core.Search.FieldSearchSchema(new[]
            {
                new process_pipeline.Core.Search.FieldSearchFieldDefinition("HANDLE", "句柄", new[] { "编号", "ID" }, includeInFreeText: true, isHighlightable: false),
                new process_pipeline.Core.Search.FieldSearchFieldDefinition("LAYER", "图层", includeInFreeText: true, isHighlightable: false),
                new process_pipeline.Core.Search.FieldSearchFieldDefinition("WIDTH", "管径（宽度）", new[] { "口径", "DN" }),
                new process_pipeline.Core.Search.FieldSearchFieldDefinition("YWIDTH", "原管径（宽度）"),
                new process_pipeline.Core.Search.FieldSearchFieldDefinition("PD", "坡度"),
                new process_pipeline.Core.Search.FieldSearchFieldDefinition("TYPE", "类型", new[] { "管材" }, categoryCodeToLabel: typeMap),
                new process_pipeline.Core.Search.FieldSearchFieldDefinition("LX", "流向", new[] { "方向" }, categoryCodeToLabel: lxMap),
                new process_pipeline.Core.Search.FieldSearchFieldDefinition("SJLY", "数据来源", categoryCodeToLabel: sjlyMap),
                new process_pipeline.Core.Search.FieldSearchFieldDefinition("BZH", "备注")
            });

            var recA = new DictSearchRecord(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["HANDLE"] = "105", ["LAYER"] = "3-污水管-2025新建", ["WIDTH"] = "600", ["YWIDTH"] = "400",
                    ["PD"] = "2.5", ["TYPE"] = "1", ["LX"] = "1", ["SJLY"] = "3", ["BZH"] = "改造段"
                },
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["TYPE"] = "1 - 污水管渠", ["LX"] = "1 - 自西向东", ["SJLY"] = "3 - 新增入库"
                });

            var recB = new DictSearchRecord(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["HANDLE"] = "108", ["LAYER"] = "3-污水管-现状", ["WIDTH"] = "400", ["YWIDTH"] = "300",
                    ["PD"] = "1.0", ["TYPE"] = "2", ["LX"] = "", ["SJLY"] = "1", ["BZH"] = ""
                },
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["TYPE"] = "2 - 污水压力管", ["LX"] = "", ["SJLY"] = "1 - 无任何调整"
                });

            // 3. 精确同义词、全角符号、运算符、多值 OR、空值及未完成输入容错
            foreach (string expr in new[]
            {
                "SJLY=3", "SJLY=新增入库", "数据来源=3", "数据来源=3 - 新增入库", "数据来源 ＝ 新增入库",
                "WIDTH=600", "管径（宽度）=600", "管径=600", "宽度=600", "DN=600",
                "WIDTH>=600 SJLY=2,3", "PD>2.0 BZH~改造", "SJLY!=1 图层~新建", "原宽度=400"
            })
            {
                var q = process_pipeline.Core.Search.FieldSearchQuery.Parse(expr, schema);
                AssertTrue(q.IsMatch(recA) && !q.IsMatch(recB), $"表达式 '{expr}' 应命中 recA 且不命中 recB");
            }

            var qEmptyLx = process_pipeline.Core.Search.FieldSearchQuery.Parse("LX=空", schema);
            AssertTrue(!qEmptyLx.IsMatch(recA) && qEmptyLx.IsMatch(recB), "'LX=空' 应命中缺少流向的 recB");

            var qIncomplete = process_pipeline.Core.Search.FieldSearchQuery.Parse("SJLY=", schema);
            AssertTrue(qIncomplete.IsMatch(recA) && qIncomplete.IsMatch(recB), "输入未完成 'SJLY=' 时应平滑忽略不清空列表");

            // 4. 错别字拼音首字母与编辑距离容错（管经、数句来源、流项、破度、SJYL、WDIHT、自西向冬、新曾入库）
            foreach (string fuzzyExpr in new[]
            {
                "管经=600", "数句来源=3", "流项=1", "破度>=2.5", "SJYL=3", "WDIHT=600", "流向=自西向冬", "数据来源=新曾入库"
            })
            {
                var q = process_pipeline.Core.Search.FieldSearchQuery.Parse(fuzzyExpr, schema);
                var hits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                AssertTrue(q.IsMatch(recA, hits) && !q.IsMatch(recB) && !string.IsNullOrEmpty(q.FuzzyHintSummary) && hits.Count > 0,
                    $"容错表达式 '{fuzzyExpr}' 应准确命中 recA、返回高亮字段并生成容错提示，实际提示='{q.FuzzyHintSummary}'");
            }

            // 5. 命中字段键收集校验（确保仅高亮真实命中字段）
            var multiQuery = process_pipeline.Core.Search.FieldSearchQuery.Parse("SJLY=3 WIDTH>=600", schema);
            var hitKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AssertTrue(multiQuery.IsMatch(recA, hitKeys) && hitKeys.Count == 2 && hitKeys.Contains("SJLY") && hitKeys.Contains("WIDTH"),
                $"组合查询应精确返回命中字段 [SJLY, WIDTH]，实际=[{string.Join(",", hitKeys)}]");

            // 6. 千级管线（2000 条）预编译搜索性能基准校验（< 50ms）
            var records2000 = new List<DictSearchRecord>(2000);
            for (int i = 0; i < 2000; i++)
            {
                records2000.Add(i % 2 == 0 ? recA : recB);
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var benchQuery = process_pipeline.Core.Search.FieldSearchQuery.Parse("管经>=600 数句来源=2,3 污水管渠", schema);
            int matchedCount = 0;
            for (int i = 0; i < records2000.Count; i++)
            {
                if (benchQuery.IsMatch(records2000[i]))
                    matchedCount++;
            }
            sw.Stop();
            Logger.Info($"[12.10-01] 2000 条管线容错组合表达式查询耗时={sw.ElapsedMilliseconds}ms，命中={matchedCount} 条，容错提示='{benchQuery.FuzzyHintSummary}'");
            AssertTrue(matchedCount == 1000 && sw.ElapsedMilliseconds < 100,
                $"2000 条管线组合查询应精准命中 1000 条且耗时 < 100ms，实际命中={matchedCount}, 耗时={sw.ElapsedMilliseconds}ms");
        }

        private static void TestPipeAttributeSearchHighlightAndHistoryUi()
        {
            // 1. 真实 WPF STA 视觉树冒烟：验证 SearchHistoryBox 与命中高亮绑定无资源缺失
            System.Exception wpfEx = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    var ctrl = new ucPipeAttributeWindow();
                    var snap = CreateThreePipeTestSnapshot();
                    ctrl.LoadSnapshot(snap);
                    ctrl.Measure(new System.Windows.Size(430, 620));
                    ctrl.Arrange(new System.Windows.Rect(0, 0, 430, 620));
                    ctrl.UpdateLayout();

                    var searchBox = ctrl.FindName("txtSearchBox") as process_pipeline.Forms.Controls.SearchHistoryBox;
                    AssertTrue(searchBox != null && searchBox.PlaceholderText == "搜索 ID / 属性...",
                        "属性面板应复用 SearchHistoryBox 控件并使用统一占位文案 '搜索 ID / 属性...'");

                    // 使用错别字字段表达式检索并选中命中管线，验证右侧仅命中字段带高亮边框
                    ctrl.ViewModel.SearchKeyword = "管经=600";
                    ctrl.ViewModel.RecordSearchHistory();
                    ctrl.UpdateLayout();

                    AssertTrue(ctrl.ViewModel.ActiveSearchFuzzyHint.Contains("管经"),
                        $"容错查询 '管经=600' 应生成状态栏容错提示，实际='{ctrl.ViewModel.ActiveSearchFuzzyHint}'");
                    AssertTrue(ctrl.ViewModel.SearchHistoryItems.Count == 1 && ctrl.ViewModel.SearchHistoryItems[0] == "管经=600",
                        "提交搜索后应写入内存历史记录");

                    // 验证左侧分组节点同样展示青蓝 (命中/总数) 角标、高亮提示点与零命中置暗（与主核查窗口视觉一致）
                    var attrHitGroup = ctrl.ViewModel.TreeNodes.First(g => g.TotalRecordCount > 0);
                    var attrZeroGroup = ctrl.ViewModel.TreeNodes.First(g => g.TotalRecordCount == 0);
                    AssertTrue(attrHitGroup.HasSearchHit &&
                               attrHitGroup.SearchHitBadgeVisibility == System.Windows.Visibility.Visible &&
                               attrHitGroup.CountText.Contains("/"),
                        $"属性面板左侧命中分组应展示 (命中/总数) 与高亮圆点，实际 CountText='{attrHitGroup.CountText}', HasSearchHit={attrHitGroup.HasSearchHit}");
                    AssertTrue(!attrZeroGroup.HasSearchHit && attrZeroGroup.IsDimmedBySearch && attrZeroGroup.CountText.Contains("/"),
                        $"属性面板左侧零命中分组应置暗并展示 (0/总数)，实际 CountText='{attrZeroGroup.CountText}', Dimmed={attrZeroGroup.IsDimmedBySearch}");

                    var leaf = ctrl.ViewModel.TreeNodes.SelectMany(g => g.Children).FirstOrDefault(c => c.Record != null);
                    AssertTrue(leaf != null, "表达式 '管经=600' 应命中至少 1 条管线并自动展开");
                    ctrl.ViewModel.HandleTreeNodeClick(leaf, false, false, userInitiated: true);
                    ctrl.UpdateLayout();

                    var widthRow = ctrl.ViewModel.CurrentAttributeRows.First(r => r.Tag == "WIDTH");
                    var lenRow = ctrl.ViewModel.CurrentAttributeRows.First(r => r.Tag == "LEN");
                    AssertTrue(widthRow.IsSearchMatched &&
                               widthRow.SearchMatchIndicatorVisibility == System.Windows.Visibility.Visible &&
                               widthRow.SearchHighlightBorderThickness.Left > 0,
                        "命中字段 WIDTH 应展示高亮标记与边框");
                    AssertTrue(!lenRow.IsSearchMatched && lenRow.SearchMatchIndicatorVisibility == System.Windows.Visibility.Collapsed,
                        "未命中字段 LEN 不应展示搜索高亮");

                    // 清空搜索 -> 高亮立即清除
                    ctrl.ViewModel.SearchKeyword = string.Empty;
                    ctrl.ViewModel.HandleTreeNodeClick(
                        ctrl.ViewModel.TreeNodes[1].EnsureRecordMaterialized(leaf.Record.PipeHandle, 100),
                        false, false, userInitiated: false);
                    AssertTrue(ctrl.ViewModel.CurrentAttributeRows.All(r => !r.IsSearchMatched),
                        "清空搜索关键字后全部字段高亮标记应立即消失");
                }
                catch (System.Exception ex)
                {
                    wpfEx = ex;
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join();
            if (wpfEx != null) throw wpfEx;

            // 2. 真实样图验证表达式筛选（SJLY=3、管径>=600、LX=空、点击命中项自动记历史）
            string newDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");
            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(newDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                workDb.CloseInput(true);

                var session = DocumentSessionManager.GetOrCreateSession(workDb);
                session.ClearAll();
                var snap = PipeAttributeAggregator.BuildAggregatedSnapshot(workDb, session, explicitPreviousDwgPath: prevDwgPath);

                var vm = new PipeAttributeWindowViewModel();
                vm.LoadSnapshot(snap);

                vm.SearchKeyword = "SJLY=3";
                int byCode = vm.TreeNodes.Sum(g => g.TotalRecordCount);
                vm.SearchKeyword = "数据来源=新增入库";
                int byChinese = vm.TreeNodes.Sum(g => g.TotalRecordCount);
                AssertTrue(byCode > 50 && byCode == byChinese,
                    $"'SJLY=3' ({byCode}) 与 '数据来源=新增入库' ({byChinese}) 结果应完全一致");

                vm.SearchKeyword = "LX=空";
                int emptyLxCount = vm.TreeNodes.Sum(g => g.TotalRecordCount);
                int expectedEmptyLx = snap.Records.Count(r => string.IsNullOrWhiteSpace(r.GetField("LX")?.Value));
                AssertTrue(emptyLxCount == expectedEmptyLx && emptyLxCount > 0,
                    $"'LX=空' 应精准筛出 {expectedEmptyLx} 条缺流向管线，实际={emptyLxCount}");

                // 点击命中管线应自动将该查询写入最近 10 条内存历史
                var hitLeaf = vm.TreeNodes.SelectMany(g => g.Children).First(c => c.Record != null);
                vm.HandleTreeNodeClick(hitLeaf, false, false, userInitiated: true);
                AssertTrue(vm.SearchHistoryItems.Contains("LX=空"),
                    "在搜索结果中点击管线应自动记录当前搜索到内存历史");
            }
        }

        private static void TestMainCheckWindowUnifiedSearchReuse()
        {
            System.Exception wpfEx = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    var mainWin = new ucMainCheckWindow();
                    mainWin.Measure(new System.Windows.Size(960, 420));
                    mainWin.Arrange(new System.Windows.Rect(0, 0, 960, 420));
                    mainWin.UpdateLayout();

                    var mainSearchBox = mainWin.FindName("txtMainSearchBox") as process_pipeline.Forms.Controls.SearchHistoryBox;
                    AssertTrue(mainSearchBox != null, "主核查窗口应复用通用 SearchHistoryBox 控件");

                    var vm = mainWin.DataContext as MainCheckWindowViewModel;
                    AssertTrue(vm != null, "主核查窗口 DataContext 应为 MainCheckWindowViewModel");

                    vm.UpdateFromIssueItems(new[]
                    {
                        new process_pipeline.Models.CheckIssueItem
                        {
                            IssueId = "FlowArrow:105:0",
                            RuleId = "FlowArrow",
                            RuleName = "流向箭头核查",
                            TargetHandle = "105",
                            LayerName = "3-污水管-现状",
                            DataSourceName = "新版数据",
                            Type = process_pipeline.Utils.ProblemType.DirectionConflict,
                            Status = process_pipeline.Models.IssueReviewStatus.Pending,
                            Description = "管线和箭头方向不一致",
                            Remark = "管线和箭头方向不一致"
                        },
                        new process_pipeline.Models.CheckIssueItem
                        {
                            IssueId = "CheckPlan:139:0",
                            RuleId = "CheckPlan",
                            RuleName = "新版数据核查",
                            TargetHandle = "139",
                            LayerName = "3-污水管-2025新建",
                            DataSourceName = "新版数据",
                            Type = process_pipeline.Utils.ProblemType.NoAdjacentItems,
                            Status = process_pipeline.Models.IssueReviewStatus.ToRecheck,
                            Description = "颜色与图层规则冲突",
                            Remark = "颜色与图层规则冲突"
                        }
                    }, isIncremental: false);

                    // 选中顶部无规则限制节点，使跨规则活动记录同时在筛选视野内
                    vm.SelectedTreeNode = null;

                    // 1. 精确字段表达式筛选
                    vm.Keyword = "状态=待核查 图层~现状";
                    vm.RecordSearchHistory();
                    var visible1 = vm.GetVisibleRows();
                    AssertTrue(visible1.Count == 1 && visible1[0].Id == "105",
                        $"主核查窗口表达式 '状态=待核查 图层~现状' 应精准命中 105，实际命中={visible1.Count}");

                    // 2. 容错字段名筛选（"壮态=待复核" -> 状态）
                    vm.Keyword = "壮态=待复核";
                    var visible2 = vm.GetVisibleRows();
                    AssertTrue(visible2.Count == 1 && visible2[0].Id == "139" && vm.ActiveSearchFuzzyHint.Contains("壮态"),
                        $"主核查窗口容错表达式 '壮态=待复核' 应精准命中 139 并给出容错提示，实际命中={visible2.Count}, 提示='{vm.ActiveSearchFuzzyHint}'");

                    // 3. 内存历史记录校验
                    vm.RecordSearchHistory();
                    AssertTrue(vm.SearchHistoryItems.Count == 2 && vm.SearchHistoryItems[0] == "壮态=待复核" && vm.SearchHistoryItems[1] == "状态=待核查 图层~现状",
                        "主核查窗口应复用 SearchHistoryBuffer 维护最近 10 条内存搜索历史");

                    // 4. 左侧 TreeView 搜索命中计数 (命中/总数)、高亮标记、零命中置暗与自动展开联动校验
                    vm.UpdateFromIssueItems(new[]
                    {
                        new process_pipeline.Models.CheckIssueItem
                        {
                            IssueId = "FlowArrow:105:0", RuleId = "FlowArrow", RuleName = "流向箭头核查",
                            TargetHandle = "105", LayerName = "3-污水管-现状", DataSourceName = "新版数据",
                            Type = process_pipeline.Utils.ProblemType.DirectionConflict, Status = process_pipeline.Models.IssueReviewStatus.Pending,
                            Description = "管线和箭头方向不一致", Remark = "管线和箭头方向不一致"
                        },
                        new process_pipeline.Models.CheckIssueItem
                        {
                            IssueId = "FlowArrow:106:0", RuleId = "FlowArrow", RuleName = "流向箭头核查",
                            TargetHandle = "106", LayerName = "3-污水管-现状", DataSourceName = "新版数据",
                            Type = process_pipeline.Utils.ProblemType.DirectionConflict, Status = process_pipeline.Models.IssueReviewStatus.Pending,
                            Description = "管线和箭头方向不一致", Remark = "管线和箭头方向不一致"
                        },
                        new process_pipeline.Models.CheckIssueItem
                        {
                            IssueId = "CheckPlan:139:0", RuleId = "CheckPlan", RuleName = "新版数据核查",
                            TargetHandle = "139", LayerName = "3-污水管-2025新建", DataSourceName = "新版数据",
                            Type = process_pipeline.Utils.ProblemType.NoAdjacentItems, Status = process_pipeline.Models.IssueReviewStatus.Pending,
                            Description = "颜色与图层规则冲突", Remark = "颜色与图层规则冲突"
                        }
                    }, isIncremental: false);
                    vm.Keyword = string.Empty;

                    var flowNode = vm.TreeNodes.First(n => n.RuleNameFilter == "流向箭头核查");
                    var planNode = vm.TreeNodes.First(n => n.RuleNameFilter == "新版数据核查");
                    planNode.IsExpanded = false;

                    // 搜索 105：流向箭头核查应更新为 (1/2) 且高亮，其待核查子节点为 (1/2) 且高亮；新版数据核查应为 (0/1) 且置暗
                    vm.Keyword = "105";
                    mainWin.UpdateLayout();
                    var flowPendingNode = flowNode.Children.First(c => c.StatusFilter == process_pipeline.Models.IssueReviewStatus.Pending);
                    AssertTrue(flowNode.CountText == "(1/2)" && flowNode.HasSearchHit && flowNode.SearchHitBadgeVisibility == System.Windows.Visibility.Visible,
                        $"搜索 '105' 后流向箭头核查节点应显示 (1/2) 并高亮，实际 CountText='{flowNode.CountText}', HasSearchHit={flowNode.HasSearchHit}");
                    AssertTrue(flowPendingNode.CountText == "(1/2)" && flowPendingNode.HasSearchHit,
                        $"搜索 '105' 后流向箭头核查->待核查应显示 (1/2) 并高亮，实际 CountText='{flowPendingNode.CountText}', HasSearchHit={flowPendingNode.HasSearchHit}");
                    AssertTrue(planNode.CountText == "(0/1)" && !planNode.HasSearchHit && planNode.IsDimmedBySearch,
                        $"搜索 '105' 后无命中的新版数据核查节点应显示 (0/1) 并置暗，实际 CountText='{planNode.CountText}', Dimmed={planNode.IsDimmedBySearch}");

                    // 搜索 139：原本收拢的新版数据核查节点应自动展开并显示 (1/1) 高亮
                    vm.Keyword = "139";
                    AssertTrue(planNode.CountText == "(1/1)" && planNode.HasSearchHit && planNode.IsExpanded,
                        $"搜索 '139' 后新版数据核查节点应显示 (1/1)、高亮并自动展开，实际 CountText='{planNode.CountText}', Expanded={planNode.IsExpanded}");

                    // 清空搜索：计数与高亮全部还原
                    vm.Keyword = string.Empty;
                    AssertTrue(flowNode.CountText == "(2/2)" && !flowNode.HasSearchHit && !flowNode.IsDimmedBySearch &&
                               flowPendingNode.CountText == "(2)" && !flowPendingNode.HasSearchHit,
                        $"清空搜索后左侧树计数与高亮应还原，实际 flow='{flowNode.CountText}', pending='{flowPendingNode.CountText}'");

                    mainWin.DataContext = null;
                }
                catch (System.Exception ex)
                {
                    wpfEx = ex;
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join();
            if (wpfEx != null) throw wpfEx;
        }

        private static void TestResolveMultiArrowFlowConflictNoLoopAndUndoRedo()
        {
            string newDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");
            string tempSavePath = Path.Combine(Path.GetTempPath(), $"flow_conflict_25c_{Guid.NewGuid():N}.dwg");

            try
            {
                string chosenSameHandle;
                string expectedSameLx;

                using (var workDb = new Database(false, true))
                {
                    workDb.ReadDwgFile(newDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                    workDb.CloseInput(true);

                    var session = DocumentSessionManager.GetOrCreateSession(workDb);
                    session.ClearAll();

                    var flowSvc = new FlowArrowService(workDb, null, false)
                    {
                        MaxBufferDistance = CadConfig.MaxBufferDistance,
                        ArrowLayerName = CadConfig.ArrowLayers,
                        AngleTolerance = CadConfig.AngleTolerance,
                        PipeLayerName = CadConfig.PipeLayers,
                        SuppressBlockingDialog = true
                    };
                    var initialIssues = flowSvc.CheckAll();
                    AssertTrue(initialIssues != null && initialIssues.Count > 0, "新版数据.dwg CHKFLOW 应检出流向问题");

                    var issue25C = initialIssues.Values.FirstOrDefault(i =>
                        string.Equals(i.TargetHandle, "25C", StringComparison.OrdinalIgnoreCase));
                    AssertTrue(issue25C != null && issue25C.Type == process_pipeline.Utils.ProblemType.OneToMany,
                        $"新版数据.dwg 管线 25C 应检出 OneToMany 一管多箭头方向冲突，实际={issue25C?.Type}");

                    ObjectId pipe25CId = issue25C.TargetObjectId;
                    Point3d origStart, origEnd;
                    using (Transaction tr = workDb.TransactionManager.StartTransaction())
                    {
                        var cv = (Curve)tr.GetObject(pipe25CId, OpenMode.ForRead);
                        origStart = cv.StartPoint;
                        origEnd = cv.EndPoint;
                        tr.Commit();
                    }

                    var mainVm = new MainCheckWindowViewModel();
                    mainVm.UpdateFromIssueItems(initialIssues.Values, isIncremental: false);
                    var row25C = mainVm.Rows.First(r => r.TargetObjectId == pipe25CId);
                    mainVm.SetSelectedRows(new[] { row25C }, syncCadSelection: false);

                    // 验证右键菜单上下文显隐与文案：普通单翻转隐藏，二选一裁定显示
                    AssertTrue(mainVm.ReversePipeMenuVisibility == System.Windows.Visibility.Collapsed,
                        "一管多箭头方向冲突行应隐藏普通单翻转按钮");
                    AssertTrue(mainVm.ResolveFlowConflictMenuVisibility == System.Windows.Visibility.Visible &&
                               mainVm.ResolveFlowSameArrowMenuHeader.Contains("采用同向箭头") &&
                               mainVm.ResolveFlowReverseArrowMenuHeader.Contains("采用反向箭头并翻转管线"),
                        $"一管多箭头方向冲突行应显示二选一菜单，实际 Same='{mainVm.ResolveFlowSameArrowMenuHeader}', Rev='{mainVm.ResolveFlowReverseArrowMenuHeader}'");

                    var bestRevArrow = issue25C.PossibleMatches.Where(m => m.IsReverse).OrderBy(m => m.Dist).First();
                    var bestSameArrow = issue25C.PossibleMatches.Where(m => !m.IsReverse).OrderBy(m => m.Dist).First();
                    string chosenRevHandle = bestRevArrow.Id.Handle.ToString();
                    string expectedRevLx = process_pipeline.Geometry.GeometryHelper.ClassifyFlowDirectionCode(bestRevArrow.ArrowRot);
                    chosenSameHandle = bestSameArrow.Id.Handle.ToString();
                    expectedSameLx = process_pipeline.Geometry.GeometryHelper.ClassifyFlowDirectionCode(bestSameArrow.ArrowRot);

                    // 1. 测试分支一：采用反向箭头并翻转管线
                    mainVm.ResolveSelectedFlowArrowConflict(useReverseArrow: true);

                    using (Transaction tr = workDb.TransactionManager.StartTransaction())
                    {
                        var cv = (Curve)tr.GetObject(pipe25CId, OpenMode.ForRead);
                        AssertTrue(cv.StartPoint.DistanceTo(origEnd) < 1e-4 && cv.EndPoint.DistanceTo(origStart) < 1e-4,
                            "采用反向箭头后 25C 管线起终点应精确翻转");
                        AssertTrue(string.Equals(FlowArrowService.ReadLinkedArrowHandleFromXData(cv), chosenRevHandle, StringComparison.OrdinalIgnoreCase),
                            $"25C 管线应写入 PIPE_FLOW_ARROW=[{chosenRevHandle}]");
                        tr.Commit();
                    }
                    AssertTrue(row25C.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Resolved,
                        "裁定后 25C 核查行应立即变为已修复");

                    // 连续 3 次全量 + 增量重跑 CHKFLOW，严防冲突复发或死循环
                    for (int round = 1; round <= 3; round++)
                    {
                        var incRes = flowSvc.CheckIncremental(new List<ObjectId> { pipe25CId });
                        AssertTrue(!incRes.TryGetValue(pipe25CId, out var inc25C) || inc25C.IsFixed || inc25C.Status == process_pipeline.Models.IssueReviewStatus.Resolved,
                            $"第 {round} 次增量重检 25C 不得复发冲突");
                        var fullRes = flowSvc.CheckAll();
                        AssertTrue(!fullRes.ContainsKey(pipe25CId) || fullRes[pipe25CId].IsFixed,
                            $"第 {round} 次全量 CHKFLOW 重检 25C 必须通过零冲突");
                    }

                    // 验证属性汇总引擎实时同步 LX 且移出多箭头冲突
                    var attrSnapRev = PipeAttributeAggregator.BuildAggregatedSnapshot(workDb, session, explicitPreviousDwgPath: prevDwgPath);
                    var attr25CRev = attrSnapRev.Records.First(r => string.Equals(r.PipeHandle, "25C", StringComparison.OrdinalIgnoreCase));
                    AssertTrue(attr25CRev.GetField("LX").Value == expectedRevLx &&
                               attr25CRev.GetField("LX").State != PipeAttributeFieldState.MissingOrConflict,
                        $"采用反向箭头后属性面板 25C 的 LX 应自动识别为 '{expectedRevLx}' 且无缺项冲突，实际='{attr25CRev.GetField("LX").Value}' / {attr25CRev.GetField("LX").State}");

                    // 2. Undo 校验：几何翻转、XData 与核查状态全部精确还原
                    mainVm.ExecuteUndo();
                    using (Transaction tr = workDb.TransactionManager.StartTransaction())
                    {
                        var cv = (Curve)tr.GetObject(pipe25CId, OpenMode.ForRead);
                        AssertTrue(cv.StartPoint.DistanceTo(origStart) < 1e-4 && cv.EndPoint.DistanceTo(origEnd) < 1e-4,
                            "Undo 后 25C 管线方向应精确恢复原状");
                        AssertTrue(string.IsNullOrEmpty(FlowArrowService.ReadLinkedArrowHandleFromXData(cv)),
                            "Undo 后 25C 的 PIPE_FLOW_ARROW XData 应清空");
                        tr.Commit();
                    }
                    var afterUndoFull = flowSvc.CheckAll();
                    AssertTrue(afterUndoFull.TryGetValue(pipe25CId, out var undoIssue) &&
                               undoIssue.Type == process_pipeline.Utils.ProblemType.OneToMany,
                        "Undo 后重跑 CHKFLOW 应重新检出 25C 的一管多箭头冲突");

                    // 3. Redo 校验：再次精确生效且全量 CHKFLOW 零冲突
                    mainVm.ExecuteRedo();
                    var afterRedoFull = flowSvc.CheckAll();
                    AssertTrue(!afterRedoFull.ContainsKey(pipe25CId) || afterRedoFull[pipe25CId].IsFixed,
                        "Redo 后全量 CHKFLOW 25C 应再次零冲突通过");

                    // 4. 再次 Undo 后测试分支二：采用同向箭头（不翻转几何）
                    mainVm.ExecuteUndo();
                    mainVm.SetSelectedRows(new[] { row25C }, syncCadSelection: false);
                    mainVm.ResolveSelectedFlowArrowConflict(useReverseArrow: false);

                    using (Transaction tr = workDb.TransactionManager.StartTransaction())
                    {
                        var cv = (Curve)tr.GetObject(pipe25CId, OpenMode.ForRead);
                        AssertTrue(cv.StartPoint.DistanceTo(origStart) < 1e-4 && cv.EndPoint.DistanceTo(origEnd) < 1e-4,
                            "采用同向箭头时不应改动 25C 管线方向");
                        AssertTrue(string.Equals(FlowArrowService.ReadLinkedArrowHandleFromXData(cv), chosenSameHandle, StringComparison.OrdinalIgnoreCase),
                            $"采用同向箭头后应写入 PIPE_FLOW_ARROW=[{chosenSameHandle}]");
                        tr.Commit();
                    }

                    var afterSameFull = flowSvc.CheckAll();
                    AssertTrue(!afterSameFull.ContainsKey(pipe25CId) || afterSameFull[pipe25CId].IsFixed,
                        "采用同向箭头后重跑全量 CHKFLOW 25C 应零冲突通过");

                    // 存盘供关图重开持久化验证
                    workDb.SaveAs(tempSavePath, DwgVersion.Current);
                }

                // 5. 关图重开持久化验证：新侧库清会话重跑 CHKFLOW，25C 不再复发冲突且 LX 精准还原
                using (var reopenedDb = new Database(false, true))
                {
                    reopenedDb.ReadDwgFile(tempSavePath, FileOpenMode.OpenForReadAndAllShare, true, "");
                    reopenedDb.CloseInput(true);

                    var reopenedSession = DocumentSessionManager.GetOrCreateSession(reopenedDb);
                    reopenedSession.ClearAll();

                    var reopenedFlowSvc = new FlowArrowService(reopenedDb, null, false)
                    {
                        MaxBufferDistance = CadConfig.MaxBufferDistance,
                        ArrowLayerName = CadConfig.ArrowLayers,
                        AngleTolerance = CadConfig.AngleTolerance,
                        PipeLayerName = CadConfig.PipeLayers,
                        SuppressBlockingDialog = true
                    };
                    var reopenedIssues = reopenedFlowSvc.CheckAll();
                    AssertTrue(!reopenedIssues.Values.Any(i => string.Equals(i.TargetHandle, "25C", StringComparison.OrdinalIgnoreCase) && !i.IsFixed),
                        "存盘重开后重跑 CHKFLOW，25C 应凭借 PIPE_FLOW_ARROW 持久化绑定零冲突通过");

                    AssertTrue(reopenedSession.DatasetContext.PlanPipesByHandle.TryGetValue("25C", out var info25C) &&
                               info25C.FlowDirectionCode == expectedSameLx &&
                               !info25C.HasFlowArrowConflict &&
                               string.Equals(info25C.MatchedArrowHandle, chosenSameHandle, StringComparison.OrdinalIgnoreCase),
                        $"存盘重开后 25C 应恢复 LX='{expectedSameLx}' 且绑定箭头 [{chosenSameHandle}]");
                }
            }
            finally
            {
                try { if (File.Exists(tempSavePath)) File.Delete(tempSavePath); } catch { }
            }
        }

        private static void TestNumericPrefixExactIdAndMainCheckCellHighlight()
        {
            // 1. 直接验证 StructuredSearchTextHelper.MatchesNumericPrefix 规则
            AssertTrue(process_pipeline.Core.Search.StructuredSearchTextHelper.MatchesNumericPrefix("123.34567", "123"), "123 应匹配 123.34567");
            AssertTrue(process_pipeline.Core.Search.StructuredSearchTextHelper.MatchesNumericPrefix("123.34567", "123.3"), "123.3 应匹配 123.34567");
            AssertTrue(process_pipeline.Core.Search.StructuredSearchTextHelper.MatchesNumericPrefix("123.34567", "123.34"), "123.34 应匹配 123.34567");
            AssertTrue(process_pipeline.Core.Search.StructuredSearchTextHelper.MatchesNumericPrefix("123.34567", "123.345"), "123.345 应匹配 123.34567");
            AssertTrue(!process_pipeline.Core.Search.StructuredSearchTextHelper.MatchesNumericPrefix("123.34567", "123.4"), "123.4 不应匹配 123.34567");
            AssertTrue(!process_pipeline.Core.Search.StructuredSearchTextHelper.MatchesNumericPrefix("123.34567", "23"), "23 不应子串匹配 123.34567");
            AssertTrue(!process_pipeline.Core.Search.StructuredSearchTextHelper.MatchesNumericPrefix("123.34567", "345"), "345 不应子串匹配 123.34567");

            AssertTrue(!process_pipeline.Core.Search.StructuredSearchTextHelper.MatchesNumericPrefix("(13235.123, 34567.23)", "235"), "235 不应子串匹配坐标 (13235.123, 34567.23)");
            AssertTrue(process_pipeline.Core.Search.StructuredSearchTextHelper.MatchesNumericPrefix("(13235.123, 34567.23)", "13235"), "13235 应匹配坐标 X 整数部分");
            AssertTrue(process_pipeline.Core.Search.StructuredSearchTextHelper.MatchesNumericPrefix("(13235.123, 34567.23)", "13235.12"), "13235.12 应匹配坐标 X 小数前缀");
            AssertTrue(process_pipeline.Core.Search.StructuredSearchTextHelper.MatchesNumericPrefix("(13235.123, 34567.23)", "34567.2"), "34567.2 应匹配坐标 Y 小数前缀");
            AssertTrue(!process_pipeline.Core.Search.StructuredSearchTextHelper.MatchesNumericPrefix("(13235.123, 34567.23)", "34567.3"), "34567.3 不应匹配坐标 Y=34567.23");
            AssertTrue(process_pipeline.Core.Search.StructuredSearchTextHelper.MatchesNumericPrefix("(13235.123, 34567.23)", "13235.12,34567.2"), "逗号坐标对 13235.12,34567.2 应匹配坐标");

            AssertTrue(!process_pipeline.Core.Search.StructuredSearchTextHelper.MatchesNumericPrefix("199.25", "99"), "99 不应子串匹配 199.25");
            AssertTrue(process_pipeline.Core.Search.StructuredSearchTextHelper.MatchesNumericPrefix("199.25", "199"), "199 应匹配 199.25");
            AssertTrue(process_pipeline.Core.Search.StructuredSearchTextHelper.MatchesNumericPrefix("199.25", "199.2"), "199.2 应匹配 199.25");

            // 2. 属性编辑面板：编号严格全匹配 + 数值字段（管线长度等）前缀匹配与高亮
            var attrVm = new PipeAttributeWindowViewModel();
            var schemas = PipeAttributeSchemaReader.CreateDefaultSchemas();
            var snap = new PipeAttributeSnapshot
            {
                FieldSchemas = schemas,
                AvailableLayers = new List<string> { "3-污水管-现状" },
                Records = new List<PipeAttributeRecord>
                {
                    new PipeAttributeRecord
                    {
                        PipeHandle = "199",
                        LayerName = "3-污水管-现状",
                        GroupState = PipeAttributeGroupState.PendingUpdate,
                        Fields = new List<PipeAttributeFieldEntry>
                        {
                            new PipeAttributeFieldEntry { Tag = "LEN", DisplayName = "管线长度", Value = "199.25", State = PipeAttributeFieldState.AutoMatched },
                            new PipeAttributeFieldEntry { Tag = "WIDTH", DisplayName = "管径（宽度）", Value = "600", State = PipeAttributeFieldState.AutoMatched }
                        }
                    },
                    new PipeAttributeRecord
                    {
                        PipeHandle = "99",
                        LayerName = "3-污水管-现状",
                        GroupState = PipeAttributeGroupState.PendingUpdate,
                        Fields = new List<PipeAttributeFieldEntry>
                        {
                            new PipeAttributeFieldEntry { Tag = "LEN", DisplayName = "管线长度", Value = "99.50", State = PipeAttributeFieldState.AutoMatched },
                            new PipeAttributeFieldEntry { Tag = "WIDTH", DisplayName = "管径（宽度）", Value = "400", State = PipeAttributeFieldState.AutoMatched }
                        }
                    },
                    new PipeAttributeRecord
                    {
                        PipeHandle = "299",
                        LayerName = "3-污水管-现状",
                        GroupState = PipeAttributeGroupState.PendingUpdate,
                        Fields = new List<PipeAttributeFieldEntry>
                        {
                            new PipeAttributeFieldEntry { Tag = "LEN", DisplayName = "管线长度", Value = "123.34567", State = PipeAttributeFieldState.AutoMatched },
                            new PipeAttributeFieldEntry { Tag = "WIDTH", DisplayName = "管径（宽度）", Value = "600", State = PipeAttributeFieldState.AutoMatched }
                        }
                    }
                }
            };
            attrVm.LoadSnapshot(snap);

            attrVm.SearchKeyword = "99";
            var puGroup = attrVm.TreeNodes.First(n => n.GroupState == PipeAttributeGroupState.PendingUpdate);
            AssertTrue(puGroup.TotalRecordCount == 1 && puGroup.Children.Any(c => c.IsPipeLeaf && c.Record.PipeHandle == "99"),
                $"属性面板搜索 '99' 应仅命中编号 99（绝不误命中 199/199.25/299），实际命中={puGroup.TotalRecordCount}");

            attrVm.SearchKeyword = "123.34";
            puGroup = attrVm.TreeNodes.First(n => n.GroupState == PipeAttributeGroupState.PendingUpdate);
            AssertTrue(puGroup.TotalRecordCount == 1 && puGroup.Children.Any(c => c.IsPipeLeaf && c.Record.PipeHandle == "299"),
                $"属性面板搜索 '123.34' 应仅命中管长 123.34567 的 299，实际命中={puGroup.TotalRecordCount}");
            var leaf299 = puGroup.Children.First(c => c.IsPipeLeaf && c.Record.PipeHandle == "299");
            attrVm.HandleTreeNodeClick(leaf299, false, false, userInitiated: false);
            var lenRow299 = attrVm.CurrentAttributeRows.First(r => r.Tag == "LEN");
            var widthRow299 = attrVm.CurrentAttributeRows.First(r => r.Tag == "WIDTH");
            AssertTrue(lenRow299.IsSearchMatched && !widthRow299.IsSearchMatched,
                "属性面板搜索 '123.34' 后应仅高亮 LEN 单元格");

            attrVm.SearchKeyword = "123.4";
            puGroup = attrVm.TreeNodes.First(n => n.GroupState == PipeAttributeGroupState.PendingUpdate);
            AssertTrue(puGroup.TotalRecordCount == 0,
                $"属性面板搜索 '123.4' 不应匹配 123.34567，实际命中={puGroup.TotalRecordCount}");

            // 3. 主核查窗口：WPF STA 实测坐标精确前缀、编号严格匹配与右侧单元格搜索高亮
            System.Exception wpfEx = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    var mainWin = new ucMainCheckWindow();
                    var vm = mainWin.DataContext as MainCheckWindowViewModel;
                    AssertTrue(vm != null, "主核查窗口 ViewModel 不应为空");

                    vm.UpdateFromIssueItems(new[]
                    {
                        new process_pipeline.Models.CheckIssueItem
                        {
                            IssueId = "FlowArrow:199:0",
                            RuleId = "FlowArrow",
                            RuleName = "流向箭头核查",
                            TargetHandle = "199",
                            LayerName = "3-污水管-现状",
                            DataSourceName = "新版数据",
                            Location = new Point3d(13235.123, 34567.23, 0),
                            Type = process_pipeline.Utils.ProblemType.DirectionConflict,
                            Status = process_pipeline.Models.IssueReviewStatus.Pending,
                            Description = "管线和箭头方向不一致",
                            Remark = "管线和箭头方向不一致"
                        },
                        new process_pipeline.Models.CheckIssueItem
                        {
                            IssueId = "FlowArrow:99:0",
                            RuleId = "FlowArrow",
                            RuleName = "流向箭头核查",
                            TargetHandle = "99",
                            LayerName = "3-雨水管-现状",
                            DataSourceName = "新版数据",
                            Location = new Point3d(235.50, 100.00, 0),
                            Type = process_pipeline.Utils.ProblemType.DirectionConflict,
                            Status = process_pipeline.Models.IssueReviewStatus.Pending,
                            Description = "未找到配套流向箭头",
                            Remark = "未找到配套流向箭头"
                        }
                    }, isIncremental: false);
                    vm.SelectedTreeNode = null;

                    var row199 = vm.Rows.First(r => r.Id == "199");
                    var row99 = vm.Rows.First(r => r.Id == "99");

                    // 3a. 输入 "235"：绝不能子串命中 199 的 (13235.123, 34567.23)，仅命中 99 的位置坐标并高亮坐标单元格
                    vm.Keyword = "235";
                    mainWin.UpdateLayout();
                    var vis235 = vm.GetVisibleRows();
                    AssertTrue(vis235.Count == 1 && vis235[0].Id == "99",
                        $"主核查窗口搜索 '235' 应仅命中坐标 235.50 的 99（不误命中 13235.123），实际命中={vis235.Count}");
                    AssertTrue(row99.IsLocationSearchMatched && !row99.IsIdSearchMatched && !row99.IsLayerSearchMatched &&
                               !row199.IsLocationSearchMatched,
                        "搜索 '235' 后应仅高亮 99 行的位置坐标单元格");

                    // 3b. 输入 "99"：绝不能子串命中 199 编号，仅命中 99 并高亮编号单元格
                    vm.Keyword = "99";
                    var vis99 = vm.GetVisibleRows();
                    AssertTrue(vis99.Count == 1 && vis99[0].Id == "99",
                        $"主核查窗口搜索 '99' 应严格仅命中编号 99（不误命中 199），实际命中={vis99.Count}");
                    AssertTrue(row99.IsIdSearchMatched && !row99.IsLocationSearchMatched && !row199.IsIdSearchMatched,
                        "搜索 '99' 后应仅高亮 99 行的编号单元格");

                    // 3c. 输入 "13235.12"：精确匹配 199 坐标并高亮坐标单元格
                    vm.Keyword = "13235.12";
                    var visCoord = vm.GetVisibleRows();
                    AssertTrue(visCoord.Count == 1 && visCoord[0].Id == "199" && row199.IsLocationSearchMatched && !row199.IsIdSearchMatched,
                        $"主核查窗口搜索 '13235.12' 应命中 199 并高亮位置坐标单元格，实际命中={visCoord.Count}");

                    // 3d. 直接粘贴展示坐标 "13235.12, 34567.23" 及带括号坐标 "(13235.12, 34567.23)"：也能准确命中并高亮位置坐标单元格
                    vm.Keyword = row199.LocationText;
                    var visFullCoord = vm.GetVisibleRows();
                    AssertTrue(visFullCoord.Count == 1 && visFullCoord[0].Id == "199" && row199.IsLocationSearchMatched,
                        $"主核查窗口粘贴完整坐标 '{row199.LocationText}' 应命中 199 并高亮位置坐标单元格，实际命中={visFullCoord.Count}");

                    vm.Keyword = "(13235.12, 34567.23)";
                    var visParenCoord = vm.GetVisibleRows();
                    AssertTrue(visParenCoord.Count == 1 && visParenCoord[0].Id == "199" && row199.IsLocationSearchMatched,
                        $"主核查窗口粘贴带括号坐标应命中 199 并高亮位置坐标单元格，实际命中={visParenCoord.Count}");

                    // 3e. 搜索图层关键词 "污水"：高亮图层单元格
                    vm.Keyword = "污水";
                    var visLayer = vm.GetVisibleRows();
                    AssertTrue(visLayer.Count == 1 && visLayer[0].Id == "199" && row199.IsLayerSearchMatched && !row199.IsLocationSearchMatched,
                        "主核查窗口搜索 '污水' 应命中 199 并仅高亮图层单元格");

                    // 3f. 清空搜索：全部单元格高亮标志归零
                    vm.Keyword = string.Empty;
                    AssertTrue(!row199.IsIdSearchMatched && !row199.IsRuleNameSearchMatched && !row199.IsStatusSearchMatched &&
                               !row199.IsDataSourceSearchMatched && !row199.IsLayerSearchMatched &&
                               !row199.IsLocationSearchMatched && !row199.IsRemarkSearchMatched &&
                               !row99.IsIdSearchMatched && !row99.IsLocationSearchMatched,
                        "清空搜索后主核查窗口所有行单元格搜索高亮标志均应重置为 false");

                    mainWin.DataContext = null;
                }
                catch (System.Exception ex)
                {
                    wpfEx = ex;
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join();
            if (wpfEx != null) throw wpfEx;
        }

        private static void TestExportStandardDwgAllVersionsAndZeroSourceMutation()
        {
            // 1. 验证 WPF STA 控件实例化与空台账前置拦截（不弹出保存框）
            System.Exception wpfEx = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    var ctrl = new ucPipeAttributeWindow();
                    ctrl.UpdateLayout();
                    bool dialogInvoked = false;
                    ctrl.ViewModel.CustomExportDwgDialogLauncher = (defName, defIdx) =>
                    {
                        dialogInvoked = true;
                        return null;
                    };
                    ctrl.ViewModel.ExportStandardDwgCommand.Execute(null);
                    AssertTrue(!dialogInvoked, "空属性台账点击导出按钮时应前置拦截，绝不弹出保存对话框");
                    AssertTrue(ctrl.ViewModel.StatusSummaryText.Contains("无活动图纸") || ctrl.ViewModel.StatusSummaryText.Contains("暂无可导出"),
                        $"空台账点击导出应给出明确提示，实际='{ctrl.ViewModel.StatusSummaryText}'");
                }
                catch (System.Exception ex)
                {
                    wpfEx = ex;
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join();
            if (wpfEx != null) throw wpfEx;

            // 2. 验证 2004～2019 版本列表与过滤器完整性
            AssertTrue(PipeStandardDwgExporter.SupportedVersions.Count == 5,
                $"应覆盖 2004~2019 全部 5 个 DWG 格式代次，实际={PipeStandardDwgExporter.SupportedVersions.Count}");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");
            string newDwgPath = ResolveDataFilePath("新版数据.dwg");
            int detectedFilterIdx = PipeStandardDwgExporter.ResolveDefaultFilterIndex(prevDwgPath);
            AssertTrue(PipeStandardDwgExporter.ResolveOptionByFilterIndex(detectedFilterIdx).Version == DwgVersion.AC1021,
                $"上版数据.dwg 为 AC1021 格式，默认 FilterIndex 应命中 AutoCAD 2007~2009，实际={PipeStandardDwgExporter.ResolveOptionByFilterIndex(detectedFilterIdx).Version}");

            var tempFiles = new List<string>();
            try
            {
                using (var workDb = new Database(false, true))
                {
                    workDb.ReadDwgFile(newDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                    workDb.CloseInput(true);

                    var session = DocumentSessionManager.GetOrCreateSession(workDb);
                    session.ClearAll();

                    var vm = new PipeAttributeWindowViewModel();
                    vm.LoadFromDatabase(workDb, explicitTemplateDwgPath: prevDwgPath);

                    var pendingUpdateGroup = vm.TreeNodes.First(n => n.GroupState == PipeAttributeGroupState.PendingUpdate);
                    var pendingCheckGroup = vm.TreeNodes.First(n => n.GroupState == PipeAttributeGroupState.PendingCheck);
                    AssertTrue(pendingUpdateGroup.TotalRecordCount >= 3 && pendingCheckGroup.TotalRecordCount >= 1,
                        $"新版数据.dwg 应同时包含待更新与待核查管线，实际 待更新={pendingUpdateGroup.TotalRecordCount}, 待核查={pendingCheckGroup.TotalRecordCount}");

                    // 将前 2 条待更新管线真实建块使其进入“已更新”，其余保持“待更新”与“待核查”未建块
                    var recordsToBind = pendingUpdateGroup.BackingRecords.Take(2).ToList();
                    foreach (var rec in recordsToBind)
                    {
                        PipeAttributeBlockService.UpsertPipeBlock(workDb, rec, explicitTemplateDwgPath: prevDwgPath);
                    }
                    vm.LoadFromDatabase(workDb, explicitTemplateDwgPath: prevDwgPath);

                    var updatedGroup = vm.TreeNodes.First(n => n.GroupState == PipeAttributeGroupState.Updated);
                    pendingUpdateGroup = vm.TreeNodes.First(n => n.GroupState == PipeAttributeGroupState.PendingUpdate);
                    pendingCheckGroup = vm.TreeNodes.First(n => n.GroupState == PipeAttributeGroupState.PendingCheck);
                    int initUpdated = updatedGroup.TotalRecordCount;
                    int initPendingUpdate = pendingUpdateGroup.TotalRecordCount;
                    int initPendingCheck = pendingCheckGroup.TotalRecordCount;
                    int totalPipes = initUpdated + initPendingUpdate + initPendingCheck;
                    AssertTrue(initUpdated >= 2 && initPendingUpdate >= 1 && initPendingCheck >= 1,
                        $"导出前应同时存在三态管线，实际 已更新={initUpdated}, 待更新={initPendingUpdate}, 待核查={initPendingCheck}");

                    // 对一条未建块的待更新管线仅在面板内存中手改 BZH 字段（不写回源图），验证导出文件能带上最新值而源图仍无块
                    var unboundTargetRec = pendingUpdateGroup.BackingRecords.First(r => !r.HasBoundBlock);
                    string editedPipeHandle = unboundTargetRec.PipeHandle;
                    string editedMarker = "EXPORT_ONLY_MARKER_1211";
                    AssertTrue(vm.SelectPipeByHandle(editedPipeHandle), $"应能选中未建块管线 {editedPipeHandle}");
                    vm.ApplyFieldEdit("BZH", editedMarker);

                    // 记录导出前源工作图完整状态快照
                    var srcSnapBefore = CaptureDatabaseSnapshot(workDb);

                    var expectedFiveLayers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    {
                        "0",
                        "0污水-待补测现状管",
                        "0污水-规划新建",
                        "0污水-规划改建",
                        "0污水-已核实需新增",
                        "0污水-属性"
                    };

                    // 3. 依次按 2004～2019 全部 5 个格式代次导出并逐一验证
                    foreach (var verOpt in PipeStandardDwgExporter.SupportedVersions)
                    {
                        string outPath = Path.Combine(Path.GetTempPath(), $"std_export_{verOpt.Version}_{Guid.NewGuid():N}.dwg");
                        tempFiles.Add(outPath);

                        var expResult = vm.ExportStandardDwg(explicitOutputPath: outPath, explicitVersion: verOpt.Version);
                        AssertTrue(expResult != null && expResult.Succeeded && File.Exists(outPath),
                            $"导出 {verOpt.DisplayName} ({verOpt.Version}) 失败");
                        AssertTrue(expResult.TotalExportedCount == totalPipes &&
                                   expResult.UpdatedCount == initUpdated &&
                                   expResult.ForceBoundPendingUpdateCount == initPendingUpdate &&
                                   expResult.ForceBoundPendingCheckCount == initPendingCheck &&
                                   expResult.CreatedGroupCount == totalPipes &&
                                   expResult.MissingPlaceholderBlockCount >= initPendingCheck &&
                                   expResult.MissingPlaceholderFieldCount >= initPendingCheck &&
                                   expResult.SummaryMessage.Contains(PipeStandardDwgExporter.MissingRequiredPlaceholder),
                            $"导出计数不匹配：total={expResult.TotalExportedCount}/{totalPipes}, upd={expResult.UpdatedCount}/{initUpdated}, pu={expResult.ForceBoundPendingUpdateCount}/{initPendingUpdate}, pc={expResult.ForceBoundPendingCheckCount}/{initPendingCheck}, grp={expResult.CreatedGroupCount}, missingBlocks={expResult.MissingPlaceholderBlockCount}, missingFields={expResult.MissingPlaceholderFieldCount}");

                        // 校验 DWG 文件头 6 字节精确匹配目标版本（AC1018 / AC1021 / AC1024 / AC1027 / AC1032）
                        byte[] headerBytes = new byte[6];
                        using (var fs = new FileStream(outPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        {
                            AssertTrue(fs.Read(headerBytes, 0, 6) == 6, $"导出文件 {outPath} 长度不足 6 字节");
                        }
                        string actualHeader = System.Text.Encoding.ASCII.GetString(headerBytes);
                        AssertTrue(string.Equals(actualHeader, verOpt.ExpectedHeaderTag, StringComparison.Ordinal),
                            $"版本 {verOpt.DisplayName} 预期文件头 {verOpt.ExpectedHeaderTag}，实际为 {actualHeader}");

                        // 对 2004(AC1800)、2007(AC1021)、2018/2019(AC1032) 重新打开执行深度结构核验
                        if (verOpt.Version == DwgVersion.AC1800 ||
                            verOpt.Version == DwgVersion.AC1021 ||
                            verOpt.Version == DwgVersion.AC1032)
                        {
                            using (var verifyDb = new Database(false, true))
                            {
                                verifyDb.ReadDwgFile(outPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                                verifyDb.CloseInput(true);

                                using (var tr = verifyDb.TransactionManager.StartOpenCloseTransaction())
                                {
                                    // 校验图层表：严格仅含 0 层 + 5 个标准业务图层（无任何 3-污水管-* 或标注残留层）
                                    var lt = (LayerTable)tr.GetObject(verifyDb.LayerTableId, OpenMode.ForRead);
                                    var actualLayers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                    foreach (ObjectId lid in lt)
                                    {
                                        if (lid.IsNull || lid.IsErased) continue;
                                        if (tr.GetObject(lid, OpenMode.ForRead, false) is LayerTableRecord ltr)
                                        {
                                            actualLayers.Add(ltr.Name.Trim());
                                        }
                                    }
                                    AssertTrue(actualLayers.SetEquals(expectedFiveLayers),
                                        $"[{verOpt.Version}] 导出 DWG 图层集合不合规，实际=[{string.Join(", ", actualLayers)}]");

                                    // 校验模型空间图元：仅含标准管线与 ws 属性块，且 1:1 数量守恒、全 ByLayer、无作业 XData、含手改标记
                                    var bt = (BlockTable)tr.GetObject(verifyDb.BlockTableId, OpenMode.ForRead);
                                    var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                                    int pipeCnt = 0;
                                    int blockCnt = 0;
                                    int missingPlaceholderBlockCnt = 0;
                                    int missingPlaceholderFieldCnt = 0;
                                    bool foundManualEditMarker = false;
                                    foreach (ObjectId entId in ms)
                                    {
                                        if (entId.IsNull || entId.IsErased) continue;
                                        var ent = tr.GetObject(entId, OpenMode.ForRead, false) as Entity;
                                        AssertTrue(ent != null, "导出模型空间存在无效图元");
                                        AssertTrue(ent.Color.IsByLayer, $"[{verOpt.Version}] 导出图元 {ent.Handle} 颜色应为 ByLayer");

                                        if (ent is BlockReference br)
                                        {
                                            blockCnt++;
                                            AssertTrue(string.Equals(br.Layer, "0污水-属性", StringComparison.OrdinalIgnoreCase),
                                                $"导出属性块应在 0污水-属性 层，实际={br.Layer}");
                                            AssertTrue(PipeAttributeStateXDataCodec.ReadFieldStates(br).Count == 0,
                                                "导出属性块不应残留 PIPE_ATTR_STATE 作业高亮状态扩展数据");
                                            AssertTrue(!string.IsNullOrWhiteSpace(process_pipeline.Geometry.PipeSpatialMatcher.ReadLinkedHandleFromXData(br)),
                                                "导出属性块应具备指向新管线句柄的 PIPE_CHECK_LINK 关联");

                                            int attCount = 0;
                                            bool blockHasMissingPlaceholder = false;
                                            foreach (ObjectId attId in br.AttributeCollection)
                                            {
                                                if (tr.GetObject(attId, OpenMode.ForRead, false) is AttributeReference att)
                                                {
                                                    attCount++;
                                                    AssertTrue(!string.IsNullOrWhiteSpace(att.TextString),
                                                        $"[{verOpt.Version}] 导出属性文字 {att.Tag} 不应留空（缺值须标 ???）");
                                                    if (string.Equals(att.TextString, PipeStandardDwgExporter.MissingRequiredPlaceholder, StringComparison.Ordinal))
                                                    {
                                                        AssertTrue(att.Color.ColorIndex == 1,
                                                            $"[{verOpt.Version}] 缺值占位符属性 {att.Tag} 应标红 ACI 1，实际 ColorIndex={att.Color.ColorIndex}");
                                                        missingPlaceholderFieldCnt++;
                                                        blockHasMissingPlaceholder = true;
                                                    }
                                                    else
                                                    {
                                                        AssertTrue(att.Color.IsByLayer, $"导出正常属性文字 {att.Tag} 颜色应为 ByLayer");
                                                    }
                                                    if (string.Equals(att.Tag, "BZH", StringComparison.OrdinalIgnoreCase) &&
                                                        string.Equals(att.TextString, editedMarker, StringComparison.Ordinal))
                                                    {
                                                        foundManualEditMarker = true;
                                                    }
                                                }
                                            }
                                            if (blockHasMissingPlaceholder)
                                                missingPlaceholderBlockCnt++;
                                            AssertTrue(attCount == 19, $"导出 ws 块应含完整 19 项属性，实际={attCount}");
                                        }
                                        else
                                        {
                                            pipeCnt++;
                                            AssertTrue(expectedFiveLayers.Contains(ent.Layer) &&
                                                       !string.Equals(ent.Layer, "0污水-属性", StringComparison.OrdinalIgnoreCase) &&
                                                       !string.Equals(ent.Layer, "0", StringComparison.OrdinalIgnoreCase),
                                                $"导出管线应在 4 个标准业务管线层之一，实际={ent.Layer}");
                                            AssertTrue(!string.IsNullOrWhiteSpace(process_pipeline.Geometry.PipeSpatialMatcher.ReadLinkedHandleFromXData(ent)),
                                                "导出管线应具备指向新属性块句柄的 PIPE_CHECK_LINK 关联");
                                            if (ent is Polyline expPl)
                                            {
                                                AssertTrue(Math.Abs(expPl.ConstantWidth - 3.0) <= 1e-4,
                                                    $"[{verOpt.Version}] 导出管线宽度应统一对齐上版数据 3.0，实际={expPl.ConstantWidth}");
                                                AssertTrue(Math.Abs(expPl.LinetypeScale - 1.0) <= 1e-4,
                                                    $"[{verOpt.Version}] 导出管线线型比例应为 1.0，实际={expPl.LinetypeScale}");
                                            }
                                        }
                                    }

                                    AssertTrue(pipeCnt == totalPipes && blockCnt == totalPipes,
                                        $"[{verOpt.Version}] 导出管线与 ws 块应严格 1:1 守恒（预期 {totalPipes}），实际 pipe={pipeCnt}, ws={blockCnt}");
                                    AssertTrue(missingPlaceholderBlockCnt == expResult.MissingPlaceholderBlockCount &&
                                               missingPlaceholderFieldCnt == expResult.MissingPlaceholderFieldCount &&
                                               missingPlaceholderBlockCnt >= initPendingCheck &&
                                               missingPlaceholderFieldCnt >= initPendingCheck,
                                        $"[{verOpt.Version}] 缺值红字 ??? 标记计数应与导出结果严格一致，实际块={missingPlaceholderBlockCnt}/{expResult.MissingPlaceholderBlockCount}, 字段={missingPlaceholderFieldCnt}/{expResult.MissingPlaceholderFieldCount}");
                                    AssertTrue(foundManualEditMarker,
                                        $"[{verOpt.Version}] 导出 DWG 应完整包含待更新管线在面板中手改但未写回源图的 BZH 值");

                                    // 校验属性图层 0污水-属性 为标准白色 (ACI 7)，确保随层 ws 块文字呈白色
                                    var attrLayerRec = (LayerTableRecord)tr.GetObject(lt["0污水-属性"], OpenMode.ForRead);
                                    AssertTrue(attrLayerRec.Color.ColorIndex == 7,
                                        $"[{verOpt.Version}] 0污水-属性 图层颜色应为白色 ACI 7，实际={attrLayerRec.Color.ColorIndex}");

                                    // 校验 1:1 CAD Group 编组完整性
                                    var grpDict = (DBDictionary)tr.GetObject(verifyDb.GroupDictionaryId, OpenMode.ForRead);
                                    AssertTrue(grpDict.Count == totalPipes,
                                        $"[{verOpt.Version}] 导出 DWG 应为每条管线建立 1:1 CAD 编组（预期 {totalPipes}），实际={grpDict.Count}");

                                    // 校验全部文字样式均对齐 TrueType 中文字体（零 txt.shx 残留）
                                    var tst = (TextStyleTable)tr.GetObject(verifyDb.TextStyleTableId, OpenMode.ForRead);
                                    foreach (ObjectId sid in tst)
                                    {
                                        if (sid.IsNull || sid.IsErased) continue;
                                        var tsRec = (TextStyleTableRecord)tr.GetObject(sid, OpenMode.ForRead);
                                        AssertTrue(!string.Equals(tsRec.FileName, "txt", StringComparison.OrdinalIgnoreCase) &&
                                                   !string.Equals(tsRec.FileName, "txt.shx", StringComparison.OrdinalIgnoreCase) &&
                                                   (!string.IsNullOrWhiteSpace(tsRec.Font.TypeFace) ||
                                                    tsRec.FileName.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase)),
                                            $"[{verOpt.Version}] 导出 DWG 文字样式 [{tsRec.Name}] 不应残留 txt.shx，实际 FileName='{tsRec.FileName}', TypeFace='{tsRec.Font.TypeFace}'");
                                    }

                                    // 校验 RegAppTable 无临时作业/源图垃圾 AppId 泄漏
                                    var rat = (RegAppTable)tr.GetObject(verifyDb.RegAppTableId, OpenMode.ForRead);
                                    AssertTrue(rat.Has(process_pipeline.Geometry.PipeSpatialMatcher.XDataRegAppName) &&
                                               !rat.Has(PipeAttributeStateXDataCodec.RegAppName) &&
                                               !rat.Has("PIPE_MAINT_ROLE") &&
                                               !rat.Has("PIPE_FLOW_ARROW") &&
                                               !rat.Has("路名"),
                                        $"[{verOpt.Version}] 导出 DWG 不应残留临时作业或源图无关 RegApp");
                                }
                            }
                        }
                    }

                    // 4. 严格校验源工作图零侵入（实体总数、ws块总数、Group 数、原图层及未建块状态 100% 不变）
                    var srcSnapAfter = CaptureDatabaseSnapshot(workDb);
                    AssertTrue(srcSnapBefore.ModelSpaceEntityCount == srcSnapAfter.ModelSpaceEntityCount &&
                               srcSnapBefore.WsBlockCount == srcSnapAfter.WsBlockCount &&
                               srcSnapBefore.GroupCount == srcSnapAfter.GroupCount &&
                               srcSnapBefore.LayerCount == srcSnapAfter.LayerCount,
                        $"导出操作严禁改动源工作图！前=({srcSnapBefore.ModelSpaceEntityCount},{srcSnapBefore.WsBlockCount},{srcSnapBefore.GroupCount},{srcSnapBefore.LayerCount}), 后=({srcSnapAfter.ModelSpaceEntityCount},{srcSnapAfter.WsBlockCount},{srcSnapAfter.GroupCount},{srcSnapAfter.LayerCount})");

                    // 确认此前未建块的那条待更新管线在源工作图中仍然未绑定 ws 块
                    var refreshedSnap = PipeAttributeBasicLoader.LoadSnapshot(workDb, explicitTemplateDwgPath: prevDwgPath);
                    var srcEditedRec = refreshedSnap.Records.First(r => string.Equals(r.PipeHandle, editedPipeHandle, StringComparison.OrdinalIgnoreCase));
                    AssertTrue(!srcEditedRec.HasBoundBlock,
                        $"待更新管线 [{editedPipeHandle}] 仅在导出文件中强绑，源工作图中绝不能被写入 ws 块");
                }
            }
            finally
            {
                foreach (string f in tempFiles)
                {
                    try { if (File.Exists(f)) File.Delete(f); } catch { }
                }
            }
        }

        private static void TestBackgroundStandardDwgExportThresholdAndWorkerProcess()
        {
            // 1. 校验 Config.json General.BackgroundExportPipeThreshold 默认值 2000、非法值回退与磁盘读写持久化
            var defCfg = AppConfig.CreateDefault();
            AssertTrue(defCfg.General.BackgroundExportPipeThreshold == 2000 &&
                       defCfg.General.GetEffectiveBackgroundExportPipeThreshold() == 2000,
                $"后台异步导出阈值默认应为 2000，实际={defCfg.General.BackgroundExportPipeThreshold}");

            defCfg.General.BackgroundExportPipeThreshold = 0;
            AssertTrue(defCfg.General.GetEffectiveBackgroundExportPipeThreshold() == 2000,
                "后台导出阈值 <= 0 时应安全回退默认值 2000");

            defCfg.General.BackgroundExportPipeThreshold = 500;
            AssertTrue(defCfg.General.GetEffectiveBackgroundExportPipeThreshold() == 500,
                "自定义正整数阈值 500 应原样生效");

            string tempCfgPath = Path.Combine(Path.GetTempPath(), $"bg_export_cfg_{Guid.NewGuid():N}.json");
            string bgOutPath = Path.Combine(Path.GetTempPath(), $"bg_std_export_{Guid.NewGuid():N}.dwg");
            string prevActiveCfg = ConfigManager.ActiveConfigFilePath;
            try
            {
                AssertTrue(ConfigManager.TryWriteCommentedConfigFile(tempCfgPath, defCfg), "写入带注释 Config.json 应成功");
                string cfgText = File.ReadAllText(tempCfgPath, System.Text.Encoding.UTF8);
                AssertTrue(cfgText.Contains("BackgroundExportPipeThreshold") && cfgText.Contains("500"),
                    "生成的 Config.json 应包含 BackgroundExportPipeThreshold 配置项及值 500");

                var loadedCfg = ConfigManager.Load(tempCfgPath, suppressUiAlerts: true);
                AssertTrue(loadedCfg.General.BackgroundExportPipeThreshold == 500,
                    $"重读 Config.json 后 BackgroundExportPipeThreshold 应为 500，实际={loadedCfg.General.BackgroundExportPipeThreshold}");

                // 2. 校验后台工作命令注册与 accoreconsole.exe 自动探测
                MethodInfo workerMethod = typeof(PipeAttributeEditorCommands).GetMethod(
                    "ExecuteBackgroundStandardDwgExportWorker",
                    BindingFlags.Public | BindingFlags.Instance);
                var workerAttr = workerMethod?.GetCustomAttribute<CommandMethodAttribute>();
                AssertTrue(workerAttr != null &&
                           string.Equals(workerAttr.GlobalName, PipeStandardDwgBackgroundExporter.WorkerCommandName, StringComparison.OrdinalIgnoreCase),
                    $"未检测到后台导出工作命令 [{PipeStandardDwgBackgroundExporter.WorkerCommandName}] 注册");

                string accorePath = PipeStandardDwgBackgroundExporter.ResolveAcCoreConsolePath();
                AssertTrue(!string.IsNullOrWhiteSpace(accorePath) && File.Exists(accorePath),
                    $"应能自动探测到同目录 accoreconsole.exe，实际='{accorePath}'");

                // 3. 真实端到端测试：主进程采集纯数据包 -> 后台独立 accoreconsole.exe 进程生成标准 DWG -> 实时进度回传 -> 打开校验
                string prevDwgPath = ResolveDataFilePath("上版数据.dwg");
                string newDwgPath = ResolveDataFilePath("新版数据.dwg");
                using (var workDb = new Database(false, true))
                {
                    workDb.ReadDwgFile(newDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                    workDb.CloseInput(true);

                    var session = DocumentSessionManager.GetOrCreateSession(workDb);
                    session.ClearAll();

                    var snap = PipeAttributeAggregator.BuildAggregatedSnapshot(workDb, session, explicitPreviousDwgPath: prevDwgPath);
                    var srcBefore = CaptureDatabaseSnapshot(workDb);

                    var package = PipeStandardDwgExporter.CaptureExportPackage(
                        workDb,
                        snap,
                        bgOutPath,
                        DwgVersion.AC1021,
                        explicitTemplateDwgPath: prevDwgPath);

                    AssertTrue(package != null && package.Items != null && package.Items.Count == snap.Records.Count,
                        $"数据包采集管线数应与台账一致（{snap.Records.Count}），实际={package?.Items?.Count}");

                    var progressSnapshots = new List<(int Pct, string Stage)>();
                    var bgResult = PipeStandardDwgBackgroundExporter.RunWorkerProcessAsync(
                        package,
                        onProgress: (pct, stage) =>
                        {
                            lock (progressSnapshots)
                            {
                                progressSnapshots.Add((pct, stage));
                            }
                        },
                        timeoutMs: 120000).GetAwaiter().GetResult();

                    AssertTrue(bgResult != null && bgResult.Succeeded && bgResult.ExportedInBackground && File.Exists(bgOutPath),
                        $"后台 accoreconsole.exe 导出失败：{bgResult?.SummaryMessage}");
                    AssertTrue(bgResult.TotalExportedCount == snap.Records.Count &&
                               bgResult.CreatedGroupCount == snap.Records.Count &&
                               bgResult.MissingPlaceholderFieldCount > 0,
                        $"后台导出统计不符：total={bgResult.TotalExportedCount}/{snap.Records.Count}, grp={bgResult.CreatedGroupCount}, missing={bgResult.MissingPlaceholderFieldCount}");
                    AssertTrue(progressSnapshots.Count >= 3 && progressSnapshots[progressSnapshots.Count - 1].Pct == 100,
                        $"后台导出应实时回传多段进度直至 100%，实际回传次数={progressSnapshots.Count}, 末值={progressSnapshots.LastOrDefault().Pct}");

                    // 校验后台导出文件结构纯净度、3.0 线宽、白色属性层与缺值红字 ??? 标记
                    using (var verifyDb = new Database(false, true))
                    {
                        verifyDb.ReadDwgFile(bgOutPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                        verifyDb.CloseInput(true);

                        using (var tr = verifyDb.TransactionManager.StartOpenCloseTransaction())
                        {
                            var lt = (LayerTable)tr.GetObject(verifyDb.LayerTableId, OpenMode.ForRead);
                            var layers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            foreach (ObjectId lid in lt)
                            {
                                if (tr.GetObject(lid, OpenMode.ForRead, false) is LayerTableRecord ltr)
                                    layers.Add(ltr.Name.Trim());
                            }
                            AssertTrue(layers.Count == 6 && layers.Contains("0污水-属性"),
                                $"后台导出 DWG 应严格仅含 0 层 + 5 标准业务层，实际={layers.Count}");
                            var attrLtr = (LayerTableRecord)tr.GetObject(lt["0污水-属性"], OpenMode.ForRead);
                            AssertTrue(attrLtr.Color.ColorIndex == 7,
                                $"后台导出 0污水-属性 应为白色 ACI 7，实际={attrLtr.Color.ColorIndex}");

                            var bt = (BlockTable)tr.GetObject(verifyDb.BlockTableId, OpenMode.ForRead);
                            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                            int redMissingCount = 0;
                            int pipeCount = 0;
                            int wsCount = 0;
                            foreach (ObjectId eid in ms)
                            {
                                var ent = tr.GetObject(eid, OpenMode.ForRead, false) as Entity;
                                if (ent is BlockReference br)
                                {
                                    wsCount++;
                                    foreach (ObjectId aid in br.AttributeCollection)
                                    {
                                        if (tr.GetObject(aid, OpenMode.ForRead, false) is AttributeReference att)
                                        {
                                            if (string.Equals(att.TextString, PipeStandardDwgExporter.MissingRequiredPlaceholder, StringComparison.Ordinal))
                                            {
                                                AssertTrue(att.Color.ColorIndex == 1, "后台导出缺值 ??? 应标红 ACI 1");
                                                redMissingCount++;
                                            }
                                        }
                                    }
                                }
                                else if (ent is Polyline pl)
                                {
                                    pipeCount++;
                                    AssertTrue(Math.Abs(pl.ConstantWidth - 3.0) <= 1e-4, $"后台导出管线宽度应为 3.0，实际={pl.ConstantWidth}");
                                }
                            }

                            AssertTrue(pipeCount == snap.Records.Count && wsCount == snap.Records.Count,
                                $"后台导出管线/属性块 1:1 数量不匹配：pipe={pipeCount}, ws={wsCount}, expected={snap.Records.Count}");
                            AssertTrue(redMissingCount == bgResult.MissingPlaceholderFieldCount && redMissingCount > 0,
                                $"后台导出红字 ??? 缺值数不匹配：{redMissingCount} vs {bgResult.MissingPlaceholderFieldCount}");
                        }
                    }

                    var srcAfter = CaptureDatabaseSnapshot(workDb);
                    AssertTrue(srcBefore.ModelSpaceEntityCount == srcAfter.ModelSpaceEntityCount &&
                               srcBefore.WsBlockCount == srcAfter.WsBlockCount &&
                               srcBefore.GroupCount == srcAfter.GroupCount &&
                               srcBefore.LayerCount == srcAfter.LayerCount,
                        "后台导出过程严禁修改源工作图");
                }
            }
            finally
            {
                try { if (!string.IsNullOrWhiteSpace(prevActiveCfg)) ConfigManager.Load(prevActiveCfg, suppressUiAlerts: true); } catch { }
                try { if (File.Exists(tempCfgPath)) File.Delete(tempCfgPath); } catch { }
                try { if (File.Exists(bgOutPath)) File.Delete(bgOutPath); } catch { }
            }
        }

        private static void TestExportShapefileRealDrawingUtf8AndGbkAndUi()
        {
            // 1. 验证 WPF STA 实例化：顶部工具栏并列存在 btnExportStandardDwg 与 btnExportShapefile，空台账前置拦截不弹保存框
            System.Exception wpfEx = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    var ctrl = new ucPipeAttributeWindow();
                    ctrl.Measure(new System.Windows.Size(460, 620));
                    ctrl.Arrange(new System.Windows.Rect(0, 0, 460, 620));
                    ctrl.UpdateLayout();

                    var btnDwg = ctrl.FindName("btnExportStandardDwg") as System.Windows.Controls.Button;
                    var btnShp = ctrl.FindName("btnExportShapefile") as System.Windows.Controls.Button;
                    AssertTrue(btnDwg != null && btnShp != null,
                        "顶部工具栏应并列存在导出标准 DWG 与导出 GIS Shapefile 两个图标按钮");

                    bool dlgOpened = false;
                    ctrl.ViewModel.CustomExportShapefileDialogLauncher = (defName, defIdx) =>
                    {
                        dlgOpened = true;
                        return null;
                    };
                    ctrl.ViewModel.ExportShapefileCommand.Execute(null);
                    AssertTrue(!dlgOpened, "空属性台账点击导出 Shapefile 时应前置拦截，绝不弹出保存对话框");
                    AssertTrue(ctrl.ViewModel.StatusSummaryText.Contains("无活动图纸") ||
                               ctrl.ViewModel.StatusSummaryText.Contains("暂无可导出"),
                        $"空台账点击导出 Shapefile 应给出明确提示，实际='{ctrl.ViewModel.StatusSummaryText}'");
                }
                catch (System.Exception ex)
                {
                    wpfEx = ex;
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join();
            if (wpfEx != null) throw wpfEx;

            // 2. 验证编码选项清单默认 UTF-8 且可切换 GBK
            AssertTrue(PipeShapefileExporter.SupportedEncodings.Count == 2 &&
                       PipeShapefileExporter.ResolveEncodingByFilterIndex(1).EncodingOption == ShapefileEncodingOption.Utf8 &&
                       PipeShapefileExporter.ResolveEncodingByFilterIndex(2).EncodingOption == ShapefileEncodingOption.Gbk,
                "Shapefile 编码选项应默认 FilterIndex=1 为 UTF-8，FilterIndex=2 为 GBK");

            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");
            string newDwgPath = ResolveDataFilePath("新版数据.dwg");
            string utf8Shp = Path.Combine(Path.GetTempPath(), $"pipe_gis_utf8_{Guid.NewGuid():N}.shp");
            string gbkShp = Path.Combine(Path.GetTempPath(), $"pipe_gis_gbk_{Guid.NewGuid():N}.shp");
            var expectedStandardLayers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "0污水-待补测现状管",
                "0污水-规划新建",
                "0污水-规划改建",
                "0污水-已核实需新增"
            };
            var expectedNumericCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "QSBG", "MDBG", "QSMS", "MDMS", "PD", "LEN", "WIDTH", "HEITH", "YWIDTH", "YHEITH"
            };

            try
            {
                using (var workDb = new Database(false, true))
                {
                    workDb.ReadDwgFile(newDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                    workDb.CloseInput(true);

                    var session = DocumentSessionManager.GetOrCreateSession(workDb);
                    session.ClearAll();

                    var vm = new PipeAttributeWindowViewModel();
                    vm.LoadFromDatabase(workDb, explicitTemplateDwgPath: prevDwgPath);

                    // 将前 2 条待更新管线建块进入已更新，对 1 条未建块待更新管线仅在面板手改含中文与标点的 BZH
                    var puGroup = vm.TreeNodes.First(n => n.GroupState == PipeAttributeGroupState.PendingUpdate);
                    foreach (var rec in puGroup.BackingRecords.Take(2).ToList())
                    {
                        PipeAttributeBlockService.UpsertPipeBlock(workDb, rec, explicitTemplateDwgPath: prevDwgPath);
                    }
                    vm.LoadFromDatabase(workDb, explicitTemplateDwgPath: prevDwgPath);

                    puGroup = vm.TreeNodes.First(n => n.GroupState == PipeAttributeGroupState.PendingUpdate);
                    var pcGroup = vm.TreeNodes.First(n => n.GroupState == PipeAttributeGroupState.PendingCheck);
                    var unboundRec = puGroup.BackingRecords.First(r => !r.HasBoundBlock);
                    string chineseMarker = "中文测试：污水改造（一期）DN600—核查通过";
                    AssertTrue(vm.SelectPipeByHandle(unboundRec.PipeHandle), $"应能选中管线 {unboundRec.PipeHandle}");
                    vm.ApplyFieldEdit("BZH", chineseMarker);

                    var srcBefore = CaptureDatabaseSnapshot(workDb);

                    // 3. 分别导出 UTF-8（默认）与 GBK（通过后台异步 API）并逐项反读核验
                    var utf8Res = vm.ExportShapefile(explicitOutputPath: utf8Shp, explicitEncoding: ShapefileEncodingOption.Utf8);
                    AssertTrue(utf8Res != null && utf8Res.Succeeded && utf8Res.TotalExportedCount > 100 && utf8Res.MissingRecordCount >= pcGroup.TotalRecordCount,
                        $"UTF-8 Shapefile 导出失败或统计异常：{utf8Res?.SummaryMessage}");

                    var pkgForBg = PipeStandardDwgExporter.CaptureExportPackage(
                        workDb,
                        PipeAttributeAggregator.BuildAggregatedSnapshot(workDb, session, explicitPreviousDwgPath: prevDwgPath),
                        gbkShp,
                        DwgVersion.AC1021,
                        explicitTemplateDwgPath: prevDwgPath);
                    var bgProgress = new List<int>();
                    var gbkRes = PipeShapefileExporter.WriteFromPackageAsync(
                        pkgForBg,
                        gbkShp,
                        ShapefileEncodingOption.Gbk,
                        progressCallback: (pct, st) => { lock (bgProgress) { bgProgress.Add(pct); } }).GetAwaiter().GetResult();
                    AssertTrue(gbkRes != null && gbkRes.Succeeded && gbkRes.ExportedInBackground &&
                               bgProgress.Count >= 3 && bgProgress[bgProgress.Count - 1] == 100,
                        $"GBK 异步 Shapefile 导出失败或进度异常：count={bgProgress.Count}, msg={gbkRes?.SummaryMessage}");

                    foreach (var pair in new[]
                    {
                        (Path: utf8Shp, Opt: ShapefileEncodingOption.Utf8, Cpg: "UTF-8", Ldid: (byte)0x00, Enc: (System.Text.Encoding)new System.Text.UTF8Encoding(false), CheckManualBzh: true),
                        (Path: gbkShp, Opt: ShapefileEncodingOption.Gbk, Cpg: "GBK", Ldid: (byte)0x4D, Enc: System.Text.Encoding.GetEncoding(936), CheckManualBzh: false)
                    })
                    {
                        string shxPath = Path.ChangeExtension(pair.Path, ".shx");
                        string dbfPath = Path.ChangeExtension(pair.Path, ".dbf");
                        string cpgPath = Path.ChangeExtension(pair.Path, ".cpg");
                        string prjPath = Path.ChangeExtension(pair.Path, ".prj");

                        AssertTrue(File.Exists(pair.Path) && File.Exists(shxPath) && File.Exists(dbfPath) && File.Exists(cpgPath),
                            $"[{pair.Opt}] 应完整产出 .shp/.shx/.dbf/.cpg 四个配套文件");
                        AssertTrue(!File.Exists(prjPath), $"[{pair.Opt}] 未配置坐标系 WKT 时不应臆造 .prj 文件");

                        // 校验 .cpg 文本无 BOM 且内容精确
                        byte[] cpgBytes = File.ReadAllBytes(cpgPath);
                        AssertTrue(!(cpgBytes.Length >= 3 && cpgBytes[0] == 0xEF && cpgBytes[1] == 0xBB && cpgBytes[2] == 0xBF),
                            $"[{pair.Opt}] .cpg 不应携带 UTF-8 BOM 头");
                        string cpgText = System.Text.Encoding.ASCII.GetString(cpgBytes).Trim();
                        AssertTrue(string.Equals(cpgText, pair.Cpg, StringComparison.Ordinal),
                            $"[{pair.Opt}] .cpg 预期 '{pair.Cpg}'，实际 '{cpgText}'");

                        // 校验 .dbf 第 29 字节 LDID 与 .shp 头魔数 9994 (Big-Endian) + ShapeType=3 (PolyLine)
                        byte[] dbfHeader = File.ReadAllBytes(dbfPath);
                        AssertTrue(dbfHeader.Length > 32 && dbfHeader[29] == pair.Ldid,
                            $"[{pair.Opt}] .dbf 头字节 29 (LDID) 预期 0x{pair.Ldid:X2}，实际 0x{dbfHeader[29]:X2}");

                        byte[] shpHeader = new byte[36];
                        using (var fs = new FileStream(pair.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        {
                            AssertTrue(fs.Read(shpHeader, 0, 36) == 36, "读取 .shp 文件头不足 36 字节");
                        }
                        AssertTrue(shpHeader[0] == 0x00 && shpHeader[1] == 0x00 && shpHeader[2] == 0x27 && shpHeader[3] == 0x0A,
                            $"[{pair.Opt}] .shp 魔数应为大端 9994");
                        int shapeType = BitConverter.ToInt32(shpHeader, 32);
                        AssertTrue(shapeType == 3, $"[{pair.Opt}] .shp ShapeType 应为 3 (PolyLine)，实际={shapeType}");

                        // 使用 NetTopologySuite.IO.Esri.Shapefile 反读全部要素并逐字段核验
                        var readerOpts = new NetTopologySuite.IO.Esri.Shapefiles.Readers.ShapefileReaderOptions
                        {
                            Encoding = pair.Enc
                        };
                        var features = NetTopologySuite.IO.Esri.Shapefile.ReadAllFeatures(pair.Path, readerOpts);
                        AssertTrue(features.Length == utf8Res.TotalExportedCount,
                            $"[{pair.Opt}] 反读要素数量({features.Length})与导出统计({utf8Res.TotalExportedCount})不一致");

                        var colNames = features[0].Attributes.GetNames();
                        AssertTrue(colNames.Length == 21 &&
                                   colNames.All(n => n.Length <= 10) &&
                                   colNames.Contains(PipeShapefileExporter.LayerColumnName) &&
                                   colNames.Contains(PipeShapefileExporter.MissingFieldsColumnName),
                            $"[{pair.Opt}] 应为 21 列且全部字段名 <= 10 字节，实际列数={colNames.Length}");

                        bool foundChineseBzh = false;
                        int nullWidthCount = 0;
                        int missingLxMarkerCount = 0;
                        int validWidthCount = 0;
                        int missFldsPopulatedCount = 0;

                        foreach (var feat in features)
                        {
                            AssertTrue(feat.Geometry != null && !feat.Geometry.IsEmpty && feat.Geometry.Length > 1e-6,
                                $"[{pair.Opt}] 反读几何不应为空或退化零长度");

                            string layerVal = feat.Attributes[PipeShapefileExporter.LayerColumnName]?.ToString() ?? string.Empty;
                            AssertTrue(expectedStandardLayers.Contains(layerVal),
                                $"[{pair.Opt}] LAYER 列应为 4 个标准业务图层之一，实际='{layerVal}'");

                            string missFlds = feat.Attributes[PipeShapefileExporter.MissingFieldsColumnName]?.ToString()?.Trim() ?? string.Empty;
                            var missSet = new HashSet<string>(
                                missFlds.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()),
                                StringComparer.OrdinalIgnoreCase);
                            if (missSet.Count > 0)
                                missFldsPopulatedCount++;

                            // 校验数值列强类型读取与缺值 NULL 契约
                            object widthObj = feat.Attributes["WIDTH"];
                            if (missSet.Contains("WIDTH"))
                            {
                                AssertTrue(widthObj == null, $"[{pair.Opt}] MISS_FLDS 含 WIDTH 时，数值列 WIDTH 应为标准空值 null，实际='{widthObj}'");
                                nullWidthCount++;
                            }
                            else
                            {
                                AssertTrue(widthObj is double wd && wd > 0, $"[{pair.Opt}] 正常记录 WIDTH 应为正 double 数值，实际='{widthObj}' ({widthObj?.GetType().Name})");
                                validWidthCount++;
                            }

                            // 校验文本必填列缺值标 ???
                            string lxVal = feat.Attributes["LX"]?.ToString()?.Trim() ?? string.Empty;
                            if (missSet.Contains("LX"))
                            {
                                AssertTrue(string.Equals(lxVal, PipeStandardDwgExporter.MissingRequiredPlaceholder, StringComparison.Ordinal),
                                    $"[{pair.Opt}] MISS_FLDS 含 LX 时，文本列 LX 应标 '???'，实际='{lxVal}'");
                                missingLxMarkerCount++;
                            }

                            foreach (string numCol in expectedNumericCols)
                            {
                                object v = feat.Attributes[numCol];
                                AssertTrue(v == null || v is double || v is int || v is long || v is decimal,
                                    $"[{pair.Opt}] 数值列 {numCol} 反读类型异常：{v?.GetType().Name}");
                            }

                            if (pair.CheckManualBzh &&
                                string.Equals(feat.Attributes["BZH"]?.ToString(), chineseMarker, StringComparison.Ordinal))
                            {
                                foundChineseBzh = true;
                            }
                        }

                        AssertTrue(validWidthCount > 50 && missFldsPopulatedCount >= pcGroup.TotalRecordCount && (nullWidthCount > 0 || missingLxMarkerCount > 0),
                            $"[{pair.Opt}] 正常管径与缺值记录校验不足：validW={validWidthCount}, missRecs={missFldsPopulatedCount}, nullW={nullWidthCount}, missLx={missingLxMarkerCount}");
                        if (pair.CheckManualBzh)
                        {
                            AssertTrue(foundChineseBzh, $"[{pair.Opt}] 面板手改含中文与全角标点的 BZH 应 100% 无损往返读取");
                        }
                    }

                    // 校验源图 100% 零修改
                    var srcAfter = CaptureDatabaseSnapshot(workDb);
                    AssertTrue(srcBefore.ModelSpaceEntityCount == srcAfter.ModelSpaceEntityCount &&
                               srcBefore.WsBlockCount == srcAfter.WsBlockCount &&
                               srcBefore.GroupCount == srcAfter.GroupCount &&
                               srcBefore.LayerCount == srcAfter.LayerCount,
                        "导出 GIS Shapefile 严禁改动源工作图");
                }
            }
            finally
            {
                foreach (string stem in new[] { utf8Shp, gbkShp })
                {
                    foreach (string ext in new[] { ".shp", ".shx", ".dbf", ".cpg", ".prj" })
                    {
                        try { string f = Path.ChangeExtension(stem, ext); if (File.Exists(f)) File.Delete(f); } catch { }
                    }
                }
            }
        }

        private static void TestShapefileEdgeCasesBulgeArcByteTruncationPrjAndCancel()
        {
            string tempShpUtf8 = Path.Combine(Path.GetTempPath(), $"pipe_edge_utf8_{Guid.NewGuid():N}.shp");
            string tempShpGbk = Path.Combine(Path.GetTempPath(), $"pipe_edge_gbk_{Guid.NewGuid():N}.shp");
            string tempShpCancel = Path.Combine(Path.GetTempPath(), $"pipe_edge_cancel_{Guid.NewGuid():N}.shp");

            try
            {
                // 构造超 254 字节的中文备注（120 个汉字 = UTF-8 360 字节 / GBK 240 字节，再追加 30 汉字 = GBK 300 字节）
                string longChineseBzh = string.Concat(Enumerable.Repeat("市政污水管网改造工程测绘备注测试", 12)); // 192 汉字 -> UTF-8 576B, GBK 384B
                const string sampleWkt = "PROJCS[\"CGCS2000_3_Degree_GK_CM_114E\",GEOGCS[\"GCS_China_Geodetic_Coordinate_System_2000\",DATUM[\"D_China_2000\",SPHEROID[\"CGCS2000\",6378137.0,298.257222101]],PRIMEM[\"Greenwich\",0.0],UNIT[\"Degree\",0.0174532925199433]],PROJECTION[\"Gauss_Kruger\"],PARAMETER[\"False_Easting\",500000.0],PARAMETER[\"False_Northing\",0.0],PARAMETER[\"Central_Meridian\",114.0],PARAMETER[\"Scale_Factor\",1.0],PARAMETER[\"Latitude_Of_Origin\",0.0],UNIT[\"Meter\",1.0]]";

                // 1. 90° Bulge 弯管多段线：起点 (0,0) 到终点 (10,10)，圆心 (0,10)，半径 10，逆时针 90° -> Bulge = tan(90°/4) = tan(22.5°)
                double bulge90 = Math.Tan(Math.PI / 8.0);
                var bulgeItem = new PipeStandardDwgExporter.ExportPipeItemSnapshot
                {
                    GroupState = (int)PipeAttributeGroupState.Updated,
                    TargetPipeLayer = "0污水-规划新建",
                    Geometry = new PipeStandardDwgExporter.PipeGeometrySnapshot
                    {
                        Kind = PipeStandardDwgExporter.PipeGeometryKind.LwPolyline,
                        Vertices = new List<PipeStandardDwgExporter.PolylineVertexSnapshot>
                        {
                            new PipeStandardDwgExporter.PolylineVertexSnapshot { X = 0, Y = 0, Bulge = bulge90 },
                            new PipeStandardDwgExporter.PolylineVertexSnapshot { X = 10, Y = 10, Bulge = 0 }
                        }
                    },
                    FormattedAttributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["WIDTH"] = "800",
                        ["LEN"] = "15.708",
                        ["PD"] = "NOT_A_NUMBER", // 测试非数字容错，应安全转为 null 不崩溃
                        ["GHZT"] = "规划新建",
                        ["SJLY"] = "新增入库",
                        ["LX"] = "自西向东",
                        ["BZH"] = longChineseBzh,
                        ["SHAPE_TYPE"] = "LINE"
                    },
                    MissingAttributeTags = new List<string>()
                };

                // 2. 独立 Arc 圆弧（圆心 (100,100), 半径 20, 0°~90°）+ 缺 WIDTH 与 LX
                var arcItem = new PipeStandardDwgExporter.ExportPipeItemSnapshot
                {
                    GroupState = (int)PipeAttributeGroupState.PendingCheck,
                    TargetPipeLayer = "0污水-待补测现状管",
                    Geometry = new PipeStandardDwgExporter.PipeGeometrySnapshot
                    {
                        Kind = PipeStandardDwgExporter.PipeGeometryKind.Arc,
                        Center = new PipeStandardDwgExporter.ExportPoint3dDto { X = 100, Y = 100, Z = 0 },
                        Radius = 20.0,
                        StartAngle = 0.0,
                        EndAngle = Math.PI * 0.5
                    },
                    FormattedAttributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["WIDTH"] = "???",
                        ["LEN"] = "31.416",
                        ["GHZT"] = "待补测现状",
                        ["SJLY"] = "无任何调整",
                        ["LX"] = "???",
                        ["BZH"] = "弧形测试管段",
                        ["SHAPE_TYPE"] = "LINE"
                    },
                    MissingAttributeTags = new List<string> { "WIDTH", "LX" }
                };

                // 3. 退化零长度多段线 -> 应被自动安全过滤，不写出非法几何
                var degenerateItem = new PipeStandardDwgExporter.ExportPipeItemSnapshot
                {
                    GroupState = (int)PipeAttributeGroupState.PendingUpdate,
                    TargetPipeLayer = "0污水-规划改建",
                    Geometry = new PipeStandardDwgExporter.PipeGeometrySnapshot
                    {
                        Kind = PipeStandardDwgExporter.PipeGeometryKind.LwPolyline,
                        Vertices = new List<PipeStandardDwgExporter.PolylineVertexSnapshot>
                        {
                            new PipeStandardDwgExporter.PolylineVertexSnapshot { X = 50, Y = 50 },
                            new PipeStandardDwgExporter.PolylineVertexSnapshot { X = 50, Y = 50 }
                        }
                    },
                    FormattedAttributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["WIDTH"] = "400",
                        ["LEN"] = "0"
                    },
                    MissingAttributeTags = new List<string>()
                };

                var pkg = new PipeStandardDwgExporter.PipeStandardDwgExportPackage
                {
                    OutputPath = tempShpUtf8,
                    TargetVersion = (int)DwgVersion.AC1021,
                    BlockName = "ws",
                    PendingSurveyLayer = "0污水-待补测现状管",
                    PlanNewLayer = "0污水-规划新建",
                    PlanExpandLayer = "0污水-规划改建",
                    NewlyAddedLayer = "0污水-已核实需新增",
                    AttributeLayer = "0污水-属性",
                    Items = new List<PipeStandardDwgExporter.ExportPipeItemSnapshot> { bulgeItem, arcItem, degenerateItem }
                };

                // 验证 UTF-8 + 显式 PRJ 导出
                var resUtf8 = PipeShapefileExporter.WriteFromPackage(pkg, tempShpUtf8, ShapefileEncodingOption.Utf8, explicitPrjWkt: sampleWkt);
                AssertTrue(resUtf8.Succeeded && resUtf8.TotalExportedCount == 2 && resUtf8.SkippedInvalidCount == 1 && resUtf8.TessellatedArcSegmentCount == 2,
                    $"边界用例导出计数不符：exported={resUtf8.TotalExportedCount}, skipped={resUtf8.SkippedInvalidCount}, arcs={resUtf8.TessellatedArcSegmentCount}");

                string prjFile = Path.ChangeExtension(tempShpUtf8, ".prj");
                AssertTrue(File.Exists(prjFile) && File.ReadAllText(prjFile).Contains("CGCS2000"),
                    "显式传入 PRJ WKT 时应同步生成正确的 .prj 文件");

                var utf8Feats = NetTopologySuite.IO.Esri.Shapefile.ReadAllFeatures(
                    tempShpUtf8,
                    new NetTopologySuite.IO.Esri.Shapefiles.Readers.ShapefileReaderOptions { Encoding = new System.Text.UTF8Encoding(false) });
                AssertTrue(utf8Feats.Length == 2, $"反读应仅含 2 条有效曲线，实际={utf8Feats.Length}");

                // 校验 Bulge 弯管离散精度（所有点距圆心 (0,10) 半径误差 <= 1e-4，且顶点数 >= 10）
                var bulgeCoords = utf8Feats[0].Geometry.Coordinates;
                AssertTrue(bulgeCoords.Length >= 10, $"90° Bulge 弯管应平滑加密为至少 10 个顶点，实际={bulgeCoords.Length}");
                foreach (var c in bulgeCoords)
                {
                    double distToCenter = Math.Sqrt((c.X - 0.0) * (c.X - 0.0) + (c.Y - 10.0) * (c.Y - 10.0));
                    AssertTrue(Math.Abs(distToCenter - 10.0) <= 1e-3,
                        $"Bulge 离散点 ({c.X:F3},{c.Y:F3}) 应精确落在半径 10 的圆弧上，实际半径={distToCenter:F4}");
                }

                // 校验超 254 字节中文截断绝不劈半字（无 U+FFFD 乱码字符，且为原文精确前缀）
                string bzhUtf8Read = utf8Feats[0].Attributes["BZH"]?.ToString() ?? string.Empty;
                int bzhUtf8Bytes = new System.Text.UTF8Encoding(false).GetByteCount(bzhUtf8Read);
                AssertTrue(bzhUtf8Bytes > 240 && bzhUtf8Bytes <= 254 &&
                           !bzhUtf8Read.Contains('\uFFFD') &&
                           longChineseBzh.StartsWith(bzhUtf8Read, StringComparison.Ordinal),
                    $"UTF-8 超长中文截断异常：bytes={bzhUtf8Bytes}, len={bzhUtf8Read.Length}");
                AssertTrue(utf8Feats[0].Attributes["PD"] == null, "非数字 PD='NOT_A_NUMBER' 应安全降级为 null");

                // 校验 Arc 离散精度与缺值列
                var arcCoords = utf8Feats[1].Geometry.Coordinates;
                AssertTrue(arcCoords.Length >= 18, $"半径 20m 的 90° Arc 应加密为 >= 18 个顶点，实际={arcCoords.Length}");
                foreach (var c in arcCoords)
                {
                    double r = Math.Sqrt((c.X - 100.0) * (c.X - 100.0) + (c.Y - 100.0) * (c.Y - 100.0));
                    AssertTrue(Math.Abs(r - 20.0) <= 1e-3, $"Arc 离散点半径误差超限：{r:F4}");
                }
                AssertTrue(utf8Feats[1].Attributes["WIDTH"] == null &&
                           string.Equals(utf8Feats[1].Attributes["LX"]?.ToString(), "???", StringComparison.Ordinal) &&
                           string.Equals(utf8Feats[1].Attributes[PipeShapefileExporter.MissingFieldsColumnName]?.ToString(), "WIDTH,LX", StringComparison.Ordinal),
                    $"Arc 缺值属性不符：WIDTH={utf8Feats[1].Attributes["WIDTH"]}, LX={utf8Feats[1].Attributes["LX"]}, MISS={utf8Feats[1].Attributes[PipeShapefileExporter.MissingFieldsColumnName]}");

                // 验证 GBK 超 254 字节中文截断同样不劈半字
                var resGbk = PipeShapefileExporter.WriteFromPackage(pkg, tempShpGbk, ShapefileEncodingOption.Gbk);
                AssertTrue(resGbk.Succeeded, "GBK 边界用例导出应成功");
                var gbkEnc = System.Text.Encoding.GetEncoding(936);
                var gbkFeats = NetTopologySuite.IO.Esri.Shapefile.ReadAllFeatures(
                    tempShpGbk,
                    new NetTopologySuite.IO.Esri.Shapefiles.Readers.ShapefileReaderOptions { Encoding = gbkEnc });
                string bzhGbkRead = gbkFeats[0].Attributes["BZH"]?.ToString() ?? string.Empty;
                int bzhGbkBytes = gbkEnc.GetByteCount(bzhGbkRead);
                AssertTrue(bzhGbkBytes > 240 && bzhGbkBytes <= 254 &&
                           !bzhGbkRead.Contains('?') &&
                           longChineseBzh.StartsWith(bzhGbkRead, StringComparison.Ordinal),
                    $"GBK 超长中文截断异常：bytes={bzhGbkBytes}, len={bzhGbkRead.Length}");

                // 验证取消导出绝不残留任何文件
                bool cancelledThrown = false;
                using (var cts = new CancellationTokenSource())
                {
                    cts.Cancel();
                    try
                    {
                        PipeShapefileExporter.WriteFromPackage(pkg, tempShpCancel, ShapefileEncodingOption.Utf8, cancellationToken: cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        cancelledThrown = true;
                    }
                }
                AssertTrue(cancelledThrown && !File.Exists(tempShpCancel) && !File.Exists(Path.ChangeExtension(tempShpCancel, ".dbf")),
                    "取消导出应抛出 OperationCanceledException 且不残留任何目标文件");
            }
            finally
            {
                foreach (string stem in new[] { tempShpUtf8, tempShpGbk, tempShpCancel })
                {
                    foreach (string ext in new[] { ".shp", ".shx", ".dbf", ".cpg", ".prj" })
                    {
                        try { string f = Path.ChangeExtension(stem, ext); if (File.Exists(f)) File.Delete(f); } catch { }
                    }
                }
            }
        }

        private static (int ModelSpaceEntityCount, int WsBlockCount, int GroupCount, int LayerCount) CaptureDatabaseSnapshot(Database db)
        {
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                int entCount = 0;
                int wsCount = 0;
                foreach (ObjectId id in ms)
                {
                    if (id.IsNull || id.IsErased) continue;
                    entCount++;
                    if (tr.GetObject(id, OpenMode.ForRead, false) is BlockReference br &&
                        string.Equals(br.Name, "ws", StringComparison.OrdinalIgnoreCase))
                    {
                        wsCount++;
                    }
                }
                var grpDict = (DBDictionary)tr.GetObject(db.GroupDictionaryId, OpenMode.ForRead);
                var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                int layerCount = 0;
                foreach (ObjectId lid in lt)
                {
                    if (!lid.IsNull && !lid.IsErased) layerCount++;
                }
                return (entCount, wsCount, grpDict.Count, layerCount);
            }
        }

        private static void TestBug16CrossSessionRelinkAndUnlinkTextAndFlowArrow()
        {
            string planDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");
            string tempDwgPath = Path.Combine(Path.GetTempPath(), $"bug16_unlink_reopen_{Guid.NewGuid():N}.dwg");

            try
            {
                string chosenSameArrowHandle;
                using (var workDb = new Database(false, true))
                {
                    workDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                    workDb.CloseInput(true);

                    var session = process_pipeline.Core.DocumentSessionManager.GetOrCreateSession(workDb);

                    // 1. 跑 CHKATTR，对 105 关联文字标注 162 -> 应写入专属 PIPE_TEXT_LINK
                    var matchSvc = new process_pipeline.Commands.MatchGroupService(workDb, null) { SuppressBlockingDialog = true };
                    var attrIssues = matchSvc.CheckAll();
                    var issue105 = attrIssues.Values.FirstOrDefault(i =>
                        string.Equals(i.TargetHandle, "105", StringComparison.OrdinalIgnoreCase));
                    AssertTrue(issue105 != null && issue105.Status != process_pipeline.Models.IssueReviewStatus.Resolved,
                        "初始 105 应在 CHKATTR 待核查中");

                    ObjectId text162Id;
                    AssertTrue(workDb.TryGetObjectId(new Handle(Convert.ToInt64("162", 16)), out text162Id) && !text162Id.IsNull,
                        "应能找到文字标注 162");

                    var mainVm = new MainCheckWindowViewModel();
                    mainVm.UpdateFromIssueItems(attrIssues.Values, isIncremental: false);
                    var row105 = mainVm.Rows.First(r => r.TargetObjectId == issue105.TargetObjectId);
                    mainVm.SetSelectedRows(new[] { row105 }, syncCadSelection: false);
                    mainVm.LinkSelectedPipesToTextAnnotation(text162Id, workDb);

                    // 2. 为 105 生成 ws 属性块（写 PIPE_CHECK_LINK）-> 验证 PIPE_TEXT_LINK=162 绝不被覆盖
                    var snap = PipeAttributeAggregator.BuildAggregatedSnapshot(workDb, session, null, prevDwgPath);
                    var rec105 = snap.Records.First(r => string.Equals(r.PipeHandle, "105", StringComparison.OrdinalIgnoreCase));
                    var upsertReceipt = PipeAttributeBlockService.UpsertPipeBlock(workDb, rec105, null, null, prevDwgPath);
                    AssertTrue(upsertReceipt.WasCreatedNewBlock && !upsertReceipt.BlockId.IsNull, "应成功为 105 生成 ws 块");

                    using (var tr = workDb.TransactionManager.StartOpenCloseTransaction())
                    {
                        var ent105 = tr.GetObject(issue105.TargetObjectId, OpenMode.ForRead);
                        string textLink = process_pipeline.Geometry.PipeSpatialMatcher.ReadTextLinkedHandleFromXData(ent105);
                        string blockLink = process_pipeline.Geometry.PipeSpatialMatcher.ReadLinkedHandleFromXData(ent105);
                        AssertTrue(string.Equals(textLink, "162", StringComparison.OrdinalIgnoreCase),
                            $"生成 ws 块后 105 的 PIPE_TEXT_LINK 应仍为 162，实际='{textLink}'");
                        AssertTrue(string.Equals(blockLink, upsertReceipt.BlockHandle, StringComparison.OrdinalIgnoreCase),
                            $"105 的 PIPE_CHECK_LINK 应保留指向 ws 块 [{upsertReceipt.BlockHandle}]，实际='{blockLink}'");
                    }

                    // 3. 跑 CHKFLOW，对 25C 裁定同向箭头 -> 写入 PIPE_FLOW_ARROW
                    var flowSvc = new FlowArrowService(workDb, null, false)
                    {
                        MaxBufferDistance = CadConfig.MaxBufferDistance,
                        ArrowLayerName = CadConfig.ArrowLayers,
                        AngleTolerance = CadConfig.AngleTolerance,
                        PipeLayerName = CadConfig.PipeLayers,
                        SuppressBlockingDialog = true
                    };
                    var flowIssues = flowSvc.CheckAll();
                    var issue25C = flowIssues.Values.FirstOrDefault(i =>
                        string.Equals(i.TargetHandle, "25C", StringComparison.OrdinalIgnoreCase));
                    AssertTrue(issue25C != null && issue25C.Type == process_pipeline.Utils.ProblemType.OneToMany,
                        "初始 25C 应检出多箭头冲突");
                    var bestSame = issue25C.PossibleMatches.Where(m => !m.IsReverse).OrderBy(m => m.Dist).First();
                    chosenSameArrowHandle = bestSame.Id.Handle.ToString();

                    var flowMainVm = new MainCheckWindowViewModel();
                    flowMainVm.UpdateFromIssueItems(flowIssues.Values, isIncremental: false);
                    var row25C = flowMainVm.Rows.First(r => r.TargetObjectId == issue25C.TargetObjectId &&
                        string.Equals(r.SourceIssue?.RuleId, FlowArrowService.DefaultRuleId, StringComparison.OrdinalIgnoreCase));
                    flowMainVm.SetSelectedRows(new[] { row25C }, syncCadSelection: false);
                    flowMainVm.ResolveSelectedFlowArrowConflict(useReverseArrow: false);
                    using (var tr = workDb.TransactionManager.StartOpenCloseTransaction())
                    {
                        var ent25C = tr.GetObject(issue25C.TargetObjectId, OpenMode.ForRead);
                        AssertTrue(string.Equals(FlowArrowService.ReadLinkedArrowHandleFromXData(ent25C), chosenSameArrowHandle, StringComparison.OrdinalIgnoreCase),
                            $"裁定同向箭头后 25C 应写入 PIPE_FLOW_ARROW={chosenSameArrowHandle}");
                    }

                    workDb.SaveAs(tempDwgPath, DwgVersion.Current);
                    process_pipeline.Core.DocumentSessionManager.RemoveSession(workDb);
                }

                // 4. 模拟保存关闭后重新打开图纸（全新 Database + 空会话）
                using (var reopenedDb = new Database(false, true))
                {
                    reopenedDb.ReadDwgFile(tempDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                    reopenedDb.CloseInput(true);

                    var reopenedSession = process_pipeline.Core.DocumentSessionManager.GetOrCreateSession(reopenedDb);

                    // 4.1 重跑 CHKATTR：105 应自动回显在【已修复】，且核查 UI 右键显示“解除关联标注”
                    var matchSvc2 = new process_pipeline.Commands.MatchGroupService(reopenedDb, null) { SuppressBlockingDialog = true };
                    var reopenedAttrIssues = matchSvc2.CheckAll();
                    var reopened105 = reopenedAttrIssues.Values.FirstOrDefault(i =>
                        string.Equals(i.TargetHandle, "105", StringComparison.OrdinalIgnoreCase));
                    AssertTrue(reopened105 != null &&
                               reopened105.Status == process_pipeline.Models.IssueReviewStatus.Resolved &&
                               reopened105.PossibleMatches != null && reopened105.PossibleMatches.Count > 0,
                        $"重开图纸后 105 应在 CHKATTR 自动回显至【已修复】并带连线高亮，实际 Status={reopened105?.Status}");

                    var reopenedMainVm = new MainCheckWindowViewModel();
                    reopenedMainVm.UpdateFromIssueItems(reopenedAttrIssues.Values, isIncremental: false);
                    // 模拟用户点击左侧树 CHKATTR 下的【已修复】节点查看重开回显的 105
                    var attrResolvedNode = reopenedMainVm.TreeNodes
                        .SelectMany(t => t.Children)
                        .FirstOrDefault(c => c.StatusFilter == process_pipeline.Models.IssueReviewStatus.Resolved);
                    AssertTrue(attrResolvedNode != null,
                        "重开图纸后 CHKATTR 左侧树应出现【已修复】节点并包含回显的 105");
                    reopenedMainVm.SelectedTreeNode = attrResolvedNode;
                    var rRow105 = reopenedMainVm.Rows.First(r => r.TargetObjectId == reopened105.TargetObjectId);
                    reopenedMainVm.SetSelectedRows(new[] { rRow105 }, syncCadSelection: false);
                    AssertTrue(reopenedMainVm.CanUnlinkSelectedTextAnnotation() &&
                               reopenedMainVm.UnlinkTextAnnotationMenuHeader == "解除关联标注" &&
                               reopenedMainVm.PickTextLinkMenuVisibility == System.Windows.Visibility.Visible,
                        $"重开后核查 UI 右键应显示'解除关联标注'与拾取改绑，实际 CanUnlink={reopenedMainVm.CanUnlinkSelectedTextAnnotation()}, Header='{reopenedMainVm.UnlinkTextAnnotationMenuHeader}'");

                    // 4.2 核查 UI 执行“解除关联标注” -> 清 PIPE_TEXT_LINK（保留 ws 块 PIPE_CHECK_LINK），105 恢复【待核查】，Undo 还原
                    reopenedMainVm.UnlinkSelectedPipesTextAnnotation(reopenedDb);
                    using (var tr = reopenedDb.TransactionManager.StartOpenCloseTransaction())
                    {
                        var ent105 = tr.GetObject(reopened105.TargetObjectId, OpenMode.ForRead);
                        AssertTrue(string.IsNullOrEmpty(process_pipeline.Geometry.PipeSpatialMatcher.ReadTextLinkedHandleFromXData(ent105)),
                            "解除关联标注后 105 的 PIPE_TEXT_LINK 应已清空");
                        AssertTrue(!string.IsNullOrEmpty(process_pipeline.Geometry.PipeSpatialMatcher.ReadLinkedHandleFromXData(ent105)),
                            "解除关联标注绝不能误删 105 绑定 ws 块的 PIPE_CHECK_LINK");
                    }
                    var row105AfterUnlink = reopenedMainVm.Rows.First(r => r.TargetObjectId == reopened105.TargetObjectId);
                    AssertTrue(row105AfterUnlink.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Pending,
                        $"解除关联标注后 105 应回到【待核查】，实际={row105AfterUnlink.SourceIssue.Status}");

                    reopenedSession.UndoRedoManager.Undo();
                    using (var tr = reopenedDb.TransactionManager.StartOpenCloseTransaction())
                    {
                        var ent105 = tr.GetObject(reopened105.TargetObjectId, OpenMode.ForRead);
                        AssertTrue(string.Equals(process_pipeline.Geometry.PipeSpatialMatcher.ReadTextLinkedHandleFromXData(ent105), "162", StringComparison.OrdinalIgnoreCase),
                            "Undo 解除关联标注后应恢复 PIPE_TEXT_LINK=162");
                    }

                    // 4.3 重跑 CHKFLOW：25C 应自动回显至【已修复】，核查 UI 右键显示“解除关联流向箭头”，解除后恢复冲突、Undo 还原
                    var flowSvc2 = new FlowArrowService(reopenedDb, null, false)
                    {
                        MaxBufferDistance = CadConfig.MaxBufferDistance,
                        ArrowLayerName = CadConfig.ArrowLayers,
                        AngleTolerance = CadConfig.AngleTolerance,
                        PipeLayerName = CadConfig.PipeLayers,
                        SuppressBlockingDialog = true
                    };
                    var reopenedFlowIssues = flowSvc2.CheckAll();
                    var reopened25C = reopenedFlowIssues.Values.FirstOrDefault(i =>
                        string.Equals(i.TargetHandle, "25C", StringComparison.OrdinalIgnoreCase));
                    AssertTrue(reopened25C != null &&
                               reopened25C.Status == process_pipeline.Models.IssueReviewStatus.Resolved &&
                               reopened25C.PossibleMatches != null && reopened25C.PossibleMatches.Count > 0,
                        $"重开图纸后 25C 应在 CHKFLOW 自动回显至【已修复】并带箭头连线，实际 Status={reopened25C?.Status}");

                    reopenedMainVm.UpdateFromIssueItems(reopenedFlowIssues.Values, isIncremental: true);
                    var flowResolvedNode = reopenedMainVm.TreeNodes
                        .Where(t => string.Equals(t.RuleNameFilter, flowSvc2.RuleName, StringComparison.OrdinalIgnoreCase))
                        .SelectMany(t => t.Children)
                        .FirstOrDefault(c => c.StatusFilter == process_pipeline.Models.IssueReviewStatus.Resolved);
                    AssertTrue(flowResolvedNode != null,
                        "重开图纸后 CHKFLOW 左侧树应出现【已修复】节点并包含回显的 25C");
                    reopenedMainVm.SelectedTreeNode = flowResolvedNode;
                    var rRow25C = reopenedMainVm.Rows.First(r => r.TargetObjectId == reopened25C.TargetObjectId &&
                        string.Equals(r.SourceIssue?.RuleId, FlowArrowService.DefaultRuleId, StringComparison.OrdinalIgnoreCase));
                    reopenedMainVm.SetSelectedRows(new[] { rRow25C }, syncCadSelection: false);
                    AssertTrue(reopenedMainVm.CanUnlinkSelectedFlowArrow() &&
                               reopenedMainVm.UnlinkFlowArrowMenuHeader == "解除关联流向箭头",
                        $"重开后核查 UI 右键应显示'解除关联流向箭头'，实际 CanUnlink={reopenedMainVm.CanUnlinkSelectedFlowArrow()}, Header='{reopenedMainVm.UnlinkFlowArrowMenuHeader}'");

                    reopenedMainVm.UnlinkSelectedPipesFlowArrow(reopenedDb);
                    using (var tr = reopenedDb.TransactionManager.StartOpenCloseTransaction())
                    {
                        var ent25C = tr.GetObject(reopened25C.TargetObjectId, OpenMode.ForRead);
                        AssertTrue(string.IsNullOrEmpty(process_pipeline.Commands.FlowArrowService.ReadLinkedArrowHandleFromXData(ent25C)),
                            "解除关联流向箭头后 25C 的 PIPE_FLOW_ARROW 应已清空");
                    }
                    var row25CAfterUnlink = reopenedMainVm.Rows.First(r => r.TargetObjectId == reopened25C.TargetObjectId &&
                        string.Equals(r.SourceIssue?.RuleId, process_pipeline.Commands.FlowArrowService.DefaultRuleId, StringComparison.OrdinalIgnoreCase));
                    AssertTrue(row25CAfterUnlink.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Pending &&
                               row25CAfterUnlink.SourceIssue.Type == process_pipeline.Utils.ProblemType.OneToMany,
                        $"解除关联流向箭头后 25C 应回到【待核查】并重现多箭头冲突，实际 Status={row25CAfterUnlink.SourceIssue.Status}, Type={row25CAfterUnlink.SourceIssue.Type}");

                    reopenedSession.UndoRedoManager.Undo();
                    using (var tr = reopenedDb.TransactionManager.StartOpenCloseTransaction())
                    {
                        var ent25C = tr.GetObject(reopened25C.TargetObjectId, OpenMode.ForRead);
                        AssertTrue(string.Equals(process_pipeline.Commands.FlowArrowService.ReadLinkedArrowHandleFromXData(ent25C), chosenSameArrowHandle, StringComparison.OrdinalIgnoreCase),
                            "Undo 解除关联流向箭头后应恢复原 PIPE_FLOW_ARROW 句柄");
                    }

                    // 4.4 属性编辑面板（PIPEATTR）右键反悔入口：解除 105 关联标注 & 解除 25C 关联流向箭头
                    var attrVm = new PipeAttributeWindowViewModel();
                    attrVm.LoadFromDatabase(reopenedDb, null, prevDwgPath);

                    AssertTrue(attrVm.SelectPipeByHandle("105", fromCadSelection: true), "属性面板应能定位 105");
                    var widthRow105 = attrVm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "WIDTH", StringComparison.OrdinalIgnoreCase));
                    attrVm.UpdateActiveAttributeRowContext(widthRow105);
                    AssertTrue(attrVm.CanUnlinkTextAnnotationVisibility == System.Windows.Visibility.Visible &&
                               attrVm.CanUnlinkFlowArrowVisibility == System.Windows.Visibility.Collapsed,
                        "属性面板 105 的 WIDTH 字段应显示'解除关联标注'");
                    attrVm.UnlinkSelectedPipeTextAnnotation();
                    using (var tr = reopenedDb.TransactionManager.StartOpenCloseTransaction())
                    {
                        var ent105 = tr.GetObject(reopened105.TargetObjectId, OpenMode.ForRead);
                        AssertTrue(string.IsNullOrEmpty(process_pipeline.Geometry.PipeSpatialMatcher.ReadTextLinkedHandleFromXData(ent105)),
                            "属性面板解除 105 关联标注后 PIPE_TEXT_LINK 应清空");
                    }
                    reopenedSession.UndoRedoManager.Undo();

                    AssertTrue(attrVm.SelectPipeByHandle("25C", fromCadSelection: true), "属性面板应能定位 25C");
                    var lxRow25C = attrVm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "LX", StringComparison.OrdinalIgnoreCase));
                    attrVm.UpdateActiveAttributeRowContext(lxRow25C);
                    AssertTrue(attrVm.CanUnlinkFlowArrowVisibility == System.Windows.Visibility.Visible &&
                               attrVm.CanUnlinkTextAnnotationVisibility == System.Windows.Visibility.Collapsed,
                        "属性面板 25C 的 LX 字段应显示'解除关联流向箭头'");
                    attrVm.UnlinkSelectedPipeFlowArrow();
                    using (var tr = reopenedDb.TransactionManager.StartOpenCloseTransaction())
                    {
                        var ent25C = tr.GetObject(reopened25C.TargetObjectId, OpenMode.ForRead);
                        AssertTrue(string.IsNullOrEmpty(process_pipeline.Commands.FlowArrowService.ReadLinkedArrowHandleFromXData(ent25C)),
                            "属性面板解除 25C 关联流向箭头后 PIPE_FLOW_ARROW 应清空");
                    }
                    AssertTrue(attrVm.SelectPipeByHandle("25C", fromCadSelection: true) &&
                               attrVm.SelectedTreeNode.Record.GetField("LX").State == PipeAttributeFieldState.MissingOrConflict,
                        "属性面板解除 25C 关联流向箭头后 LX 应立即恢复为多箭头冲突缺项态");

                    process_pipeline.Core.DocumentSessionManager.RemoveSession(reopenedDb);
                }
            }
            finally
            {
                try { if (File.Exists(tempDwgPath)) File.Delete(tempDwgPath); } catch { }
            }
        }

        private static void TestBug17CrossRuleNodeSelectionAndHighlightIsolation()
        {
            string planDwgPath = ResolveDataFilePath("新版数据.dwg");

            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                workDb.CloseInput(true);

                var session = process_pipeline.Core.DocumentSessionManager.GetOrCreateSession(workDb);
                session.ClearAll();

                var attrSvc = new process_pipeline.Commands.MatchGroupService(workDb, null) { SuppressBlockingDialog = true };
                var attrIssues = attrSvc.CheckAll();

                var flowSvc = new FlowArrowService(workDb, null, false)
                {
                    MaxBufferDistance = CadConfig.MaxBufferDistance,
                    ArrowLayerName = CadConfig.ArrowLayers,
                    AngleTolerance = CadConfig.AngleTolerance,
                    PipeLayerName = CadConfig.PipeLayers,
                    SuppressBlockingDialog = true
                };
                var flowIssues = flowSvc.CheckAll();

                var allIssues = new List<process_pipeline.Models.CheckIssueItem>();
                allIssues.AddRange(attrIssues.Values);
                allIssues.AddRange(flowIssues.Values);

                var mainVm = new MainCheckWindowViewModel();
                mainVm.UpdateFromIssueItems(allIssues, isIncremental: false);

                var attrNode = mainVm.TreeNodes.FirstOrDefault(n =>
                    string.Equals(n.RuleNameFilter, attrSvc.RuleName, StringComparison.OrdinalIgnoreCase));
                var flowNode = mainVm.TreeNodes.FirstOrDefault(n =>
                    string.Equals(n.RuleNameFilter, flowSvc.RuleName, StringComparison.OrdinalIgnoreCase));
                var attrPendingNode = attrNode?.Children.FirstOrDefault(c =>
                    c.StatusFilter == process_pipeline.Models.IssueReviewStatus.Pending);

                AssertTrue(attrNode != null && flowNode != null && attrPendingNode != null,
                    "应同时存在 CHKATTR 与 CHKFLOW 核查节点");

                var attrRow120 = mainVm.Rows.FirstOrDefault(r =>
                    string.Equals(r.Id, "120", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(r.SourceIssue?.RuleId, process_pipeline.Commands.MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase));
                var flowRow120 = mainVm.Rows.FirstOrDefault(r =>
                    string.Equals(r.Id, "120", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(r.SourceIssue?.RuleId, FlowArrowService.DefaultRuleId, StringComparison.OrdinalIgnoreCase));

                AssertTrue(attrRow120 != null && flowRow120 != null && attrRow120.TargetObjectId == flowRow120.TargetObjectId,
                    "120 号管线应同时出现在 CHKATTR 与 CHKFLOW 节点下且指向同一 CAD 管线");

                // 校验两条记录关联的瞬态辅助目标完全不同（CHKATTR -> 文字标注 EB，CHKFLOW -> 流向箭头）
                var attrTargets = new HashSet<ObjectId>(
                    (attrRow120.SourceIssue.RelatedObjectIds ?? Enumerable.Empty<ObjectId>())
                    .Concat((attrRow120.SourceIssue.PossibleMatches ?? Enumerable.Empty<process_pipeline.Utils.MatchItem>()).Select(m => m.Id)));
                var flowTargets = new HashSet<ObjectId>(
                    (flowRow120.SourceIssue.RelatedObjectIds ?? Enumerable.Empty<ObjectId>())
                    .Concat((flowRow120.SourceIssue.PossibleMatches ?? Enumerable.Empty<process_pipeline.Utils.MatchItem>()).Select(m => m.Id)));
                AssertTrue(attrTargets.Count > 0 && flowTargets.Count > 0 && !attrTargets.Overlaps(flowTargets),
                    "CHKATTR:120 与 CHKFLOW:120 的瞬态高亮关联目标应彼此独立无重叠");

                // 1. 切到 CHKFLOW 并选中 120 -> 仅选中 CHKFLOW:120
                mainVm.SelectedTreeNode = flowNode;
                mainVm.SetSelectedRows(new[] { flowRow120 }, syncCadSelection: false);
                AssertTrue(mainVm.SelectedRows.Count == 1 && ReferenceEquals(mainVm.SelectedRows[0], flowRow120),
                    "CHKFLOW 节点下应仅选中 CHKFLOW:120");

                // 2. 切到 CHKATTR -> CHKATTR:120 绝不能被自动选中！
                mainVm.SelectedTreeNode = attrNode;
                AssertTrue(mainVm.SelectedRows.Count == 0 && mainVm.GetActionTargetRows().Count == 0,
                    $"从 CHKFLOW 切换至 CHKATTR 后，CHKATTR:120 不得被连带选中，实际选中={mainVm.SelectedRows.Count}");

                // 3. 在 CHKATTR 中选中 120 -> 仅选中 CHKATTR:120，且同规则内切到子状态【待核查】仍保持选中
                mainVm.SetSelectedRows(new[] { attrRow120 }, syncCadSelection: false);
                AssertTrue(mainVm.SelectedRows.Count == 1 && ReferenceEquals(mainVm.SelectedRows[0], attrRow120),
                    "CHKATTR 节点下应仅选中 CHKATTR:120");
                mainVm.SelectedTreeNode = attrPendingNode;
                AssertTrue(mainVm.SelectedRows.Count == 1 && ReferenceEquals(mainVm.SelectedRows[0], attrRow120),
                    "同规则内切到【待核查】子状态时应保留 CHKATTR:120 选中态");

                // 4. 再切回 CHKFLOW -> CHKFLOW:120 不应被连带选中
                mainVm.SelectedTreeNode = flowNode;
                AssertTrue(mainVm.SelectedRows.Count == 0 && mainVm.GetActionTargetRows().Count == 0,
                    $"从 CHKATTR 切回 CHKFLOW 后，CHKFLOW:120 不得被连带选中，实际选中={mainVm.SelectedRows.Count}");

                process_pipeline.Core.DocumentSessionManager.RemoveSession(workDb);
            }
        }

        private static void TestBug18NativeEditIncrementalRecheckAndListenerState()
        {
            string planDwgPath = ResolveDataFilePath("新版数据.dwg");

            // 1. 验证 PaletteRefreshManager.IsListeningFor 初始态判定
            var refreshMgr = new process_pipeline.Utils.PaletteRefreshManager();
            AssertTrue(!refreshMgr.IsListeningFor(null), "空文档 IsListeningFor 应返回 false");

            // 2. 验证模拟 CAD 原生直接修改不规范文字标注 EB ('DN400-530' -> 'DN400') 后，
            //    MatchGroupService.CheckIncremental 正确刷新 120 为 Resolved、更新规范配对描述并更新 DatasetContext 管径缓存
            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                workDb.CloseInput(true);

                var session = process_pipeline.Core.DocumentSessionManager.GetOrCreateSession(workDb);
                session.ClearAll();

                var planSvc = new process_pipeline.Core.PreCheck.PlanDataCheckService(workDb) { SuppressBlockingDialog = true };
                planSvc.InspectPlanningData(CadConfig.PlanningData, session.DatasetContext);

                var attrSvc = new process_pipeline.Commands.MatchGroupService(workDb, null) { SuppressBlockingDialog = true };
                var initialIssues = attrSvc.CheckAll();

                var issue120 = initialIssues.Values.FirstOrDefault(x =>
                    string.Equals(x.TargetHandle, "120", StringComparison.OrdinalIgnoreCase));
                AssertTrue(issue120 != null && issue120.Status == process_pipeline.Models.IssueReviewStatus.Pending,
                    "初始核查中 120 应为 Pending 不规范文字标注问题");
                AssertTrue(issue120.RelatedObjectIds != null && issue120.RelatedObjectIds.Count > 0,
                    "120 应关联文字标注 EB");
                ObjectId pipe120Id = issue120.TargetObjectId;
                ObjectId textEbId = issue120.RelatedObjectIds[0];
                AssertTrue(string.Equals(textEbId.Handle.ToString(), "EB", StringComparison.OrdinalIgnoreCase),
                    $"120 关联标注句柄预期 EB，实际 {textEbId.Handle}");

                // 模拟用户在 CAD 图面直接用 TEXTEDIT / Ctrl+1 修改文字内容为标准写法 'DN400'
                using (Transaction tr = workDb.TransactionManager.StartTransaction())
                {
                    Entity ent = tr.GetObject(textEbId, OpenMode.ForWrite, false) as Entity;
                    AssertTrue(ent is DBText || ent is MText, "EB 应为文字实体");
                    if (ent is DBText dt) dt.TextString = "DN400";
                    else if (ent is MText mt) mt.Contents = "DN400";
                    tr.Commit();
                }

                // 验证 GetAffectedTargetIds 能从文字 EB 精准追溯到 120，并执行增量重检
                var affected = attrSvc.CheckIncremental(new List<ObjectId> { textEbId, pipe120Id });
                AssertTrue(affected.TryGetValue(pipe120Id, out var updated120) && updated120 != null,
                    "增量重检结果中应保留 120 记录以归档展示");
                AssertTrue(updated120.Status == process_pipeline.Models.IssueReviewStatus.Resolved,
                    $"修改 EB 为规范写法 'DN400' 后，120 状态应自动归档为 Resolved，实际={updated120.Status}");
                AssertTrue(!string.IsNullOrWhiteSpace(updated120.Description) &&
                           updated120.Description.Contains("已修复") &&
                           updated120.Description.Contains("DN400"),
                    $"归档后描述应更新为已修复规范配对文案，实际='{updated120.Description}'");

                AssertTrue(session.DatasetContext.PlanPipesById.TryGetValue(pipe120Id, out var planInfo120) &&
                           planInfo120 != null &&
                           planInfo120.TextDiameter.HasValue &&
                           Math.Abs(planInfo120.TextDiameter.Value - 400.0) < 1e-6,
                    $"增量重检后 DatasetContext.PlanPipesById[120].TextDiameter 应更新为 400，实际={planInfo120?.TextDiameter}");

                process_pipeline.Core.DocumentSessionManager.RemoveSession(workDb);
            }
        }

        private static void TestIrregularTextTooltipAndRightClickEditAnnotationWithUndoRedo()
        {
            string planDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");

            // 1. 真实图纸校验：2.4 不规范标注悬停“解决方案”标准写法 + 右键上下文显隐 + EditTextAnnotationOperation 可逆闭环 + PIPEATTR 联动
            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                workDb.CloseInput(true);

                var session = process_pipeline.Core.DocumentSessionManager.GetOrCreateSession(workDb);
                session.ClearAll();

                var planSvc = new process_pipeline.Core.PreCheck.PlanDataCheckService(workDb) { SuppressBlockingDialog = true };
                planSvc.InspectPlanningData(CadConfig.PlanningData, session.DatasetContext);

                var attrSvc = new process_pipeline.Commands.MatchGroupService(workDb, null) { SuppressBlockingDialog = true };
                var attrIssues = attrSvc.CheckAll();

                var mainVm = new MainCheckWindowViewModel();
                mainVm.SwitchActiveDatabase(workDb);
                mainVm.UpdateFromIssueItems(attrIssues.Values, isIncremental: false);

                var row120 = mainVm.Rows.FirstOrDefault(r => string.Equals(r.Id, "120", StringComparison.OrdinalIgnoreCase));
                var row105 = mainVm.Rows.FirstOrDefault(r => string.Equals(r.Id, "105", StringComparison.OrdinalIgnoreCase));
                var row259 = mainVm.Rows.FirstOrDefault(r => string.Equals(r.Id, "259", StringComparison.OrdinalIgnoreCase));
                var row264 = mainVm.Rows.FirstOrDefault(r => string.Equals(r.Id, "264", StringComparison.OrdinalIgnoreCase));
                var row13E = mainVm.Rows.FirstOrDefault(r => string.Equals(r.Id, "13E", StringComparison.OrdinalIgnoreCase));
                AssertTrue(row120 != null && row105 != null && row259 != null && row264 != null && row13E != null,
                    "应在 CHKATTR 中同时找到 120（不规范）、105（多段共标）、259（多正常候选冲突）、264（冲突+不规范）与 13E（孤立标注）");

                // 1a. 校验 2.4 与 264 悬停提示“解决方案”明确列出标准标注写法与右键修改提示
                string tip120 = row120.RemarkToolTipText ?? string.Empty;
                string sol120 = row120.SolutionText ?? string.Empty;
                string sol264 = row264.SolutionText ?? string.Empty;
                AssertTrue(sol120.Contains("修改标注文字") &&
                           sol120.Contains("标准标注写法") &&
                           sol120.Contains("d400") &&
                           sol120.Contains("DN600") &&
                           sol120.Contains("1200x1000") &&
                           sol120.Contains("2DN1000") &&
                           sol120.Contains("d600-700"),
                    $"2.4 不规范标注解决方案应写明标准写法与避坑示例，实际='{sol120}'");
                AssertTrue(sol264.Contains("标准标注写法") && sol264.Contains("修改标注文字"),
                    $"同时含管径冲突与不规范标注的 264 也应展示标准标注写法，实际='{sol264}'");
                AssertTrue(tip120.Contains("【问题描述】") && tip120.Contains("【解决方案】") && tip120.Contains("标准标注写法"),
                    $"悬停提示应分离问题描述与标准写法解决方案，实际='{tip120}'");

                // 1b. 校验右键菜单上下文显隐：
                //     - 未关联的多段共标 105 与多正常候选冲突 259 保持隐藏
                //     - 不规范标注 120（EB）、冲突含不规范 264（EA）、孤立标注 13E 精准显示“修改标注文字 [句柄]...”
                mainVm.SetSelectedRows(new[] { row105 }, syncCadSelection: false);
                AssertTrue(mainVm.EditTextAnnotationMenuVisibility == System.Windows.Visibility.Collapsed,
                    "尚未关联的多段共标行 105 不应显示“修改标注文字”");

                mainVm.SetSelectedRows(new[] { row259 }, syncCadSelection: false);
                AssertTrue(mainVm.EditTextAnnotationMenuVisibility == System.Windows.Visibility.Collapsed,
                    "含多个正常候选标注的歧义行 259 不应显示“修改标注文字”以免造成歧义");

                mainVm.SetSelectedRows(new[] { row264 }, syncCadSelection: false);
                AssertTrue(mainVm.EditTextAnnotationMenuVisibility == System.Windows.Visibility.Visible &&
                           string.Equals(mainVm.EditTextAnnotationMenuHeader, "修改标注文字 [EA]...", StringComparison.Ordinal),
                    $"264 应精准定位不规范候选并显示 '修改标注文字 [EA]...'，实际 Header='{mainVm.EditTextAnnotationMenuHeader}'");

                mainVm.SetSelectedRows(new[] { row13E }, syncCadSelection: false);
                AssertTrue(mainVm.EditTextAnnotationMenuVisibility == System.Windows.Visibility.Visible &&
                           string.Equals(mainVm.EditTextAnnotationMenuHeader, "修改标注文字 [13E]...", StringComparison.Ordinal),
                    $"孤立标注行 13E 应显示 '修改标注文字 [13E]...'，实际 Header='{mainVm.EditTextAnnotationMenuHeader}'");

                mainVm.SetSelectedRows(new[] { row120 }, syncCadSelection: false);
                AssertTrue(mainVm.EditTextAnnotationMenuVisibility == System.Windows.Visibility.Visible &&
                           string.Equals(mainVm.EditTextAnnotationMenuHeader, "修改标注文字 [EB]...", StringComparison.Ordinal),
                    $"120 应显示 '修改标注文字 [EB]...'，实际 Visibility={mainVm.EditTextAnnotationMenuVisibility}, Header='{mainVm.EditTextAnnotationMenuHeader}'");
                AssertTrue(mainVm.TryGetSingleEditableTextAnnotation(out _, out ObjectId textEbId, out string textHandle, out ObjectId pipe120Id) &&
                           string.Equals(textHandle, "EB", StringComparison.OrdinalIgnoreCase) &&
                           pipe120Id == row120.TargetObjectId,
                    "TryGetSingleEditableTextAnnotation 应准确解析出 EB 与 120");

                // 1c. 执行可逆修改文字操作：DN400-530 -> DN400-i1.5-L120
                var editOp = mainVm.EditTextAnnotationValue(textEbId, "DN400-i1.5-L120", new[] { pipe120Id }, workDb);
                AssertTrue(editOp != null && editOp.LastApplied, "EditTextAnnotationValue 应成功执行");

                string ReadText(ObjectId id)
                {
                    using (var tr = workDb.TransactionManager.StartOpenCloseTransaction())
                    {
                        var ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity;
                        if (ent is DBText dt) return dt.TextString;
                        if (ent is MText mt) return mt.Contents;
                        return string.Empty;
                    }
                }

                AssertTrue(ReadText(textEbId) == "DN400-i1.5-L120", $"CAD 标注 EB 内容应已改为 'DN400-i1.5-L120'，实际 '{ReadText(textEbId)}'");
                AssertTrue(row120.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Resolved,
                    $"修改为规范标注后，CHKATTR:120 应自动变为 Resolved，实际={row120.SourceIssue.Status}");
                AssertTrue(session.DatasetContext.PlanPipesById.TryGetValue(pipe120Id, out var infoAfterEdit) &&
                           infoAfterEdit.TextDiameter == 400.0 &&
                           infoAfterEdit.TextSlope == 1.5 &&
                           infoAfterEdit.TextLength == 120.0,
                    $"修改后管线 120 解析属性应为 WIDTH=400/PD=1.5/LEN=120，实际={infoAfterEdit?.TextDiameter}/{infoAfterEdit?.TextSlope}/{infoAfterEdit?.TextLength}");

                // 校验属性编辑面板重新加载后 WIDTH=400、PD=1.5
                var attrEditorVm = new PipeAttributeWindowViewModel();
                attrEditorVm.LoadFromDatabase(workDb, null, prevDwgPath);
                AssertTrue(attrEditorVm.SelectPipeByHandle("120", fromCadSelection: true), "属性面板应定位到 120");
                var rec120 = attrEditorVm.SelectedTreeNode.Record;
                AssertTrue(rec120.GetField("WIDTH").Value == "400" && rec120.GetField("PD").Value == "1.5",
                    $"属性面板 120 应同步识别出 WIDTH=400, PD=1.5，实际 WIDTH='{rec120.GetField("WIDTH").Value}', PD='{rec120.GetField("PD").Value}'");

                // 1d. 撤销 Ctrl+Z -> 恢复原始 DN400-530 与 Pending 待核查状态
                AssertTrue(session.UndoRedoManager.CanUndo, "执行修改文字后应支持 Undo");
                session.UndoRedoManager.Undo();
                AssertTrue(ReadText(textEbId) == "DN400-530", $"撤销后 EB 应恢复为 'DN400-530'，实际 '{ReadText(textEbId)}'");
                AssertTrue(row120.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Pending,
                    $"撤销后 CHKATTR:120 应恢复为 Pending，实际={row120.SourceIssue.Status}");

                // 1e. 重做 Ctrl+Y -> 再次改为 DN400-i1.5-L120 并归档为 Resolved
                AssertTrue(session.UndoRedoManager.CanRedo, "撤销后应支持 Redo");
                session.UndoRedoManager.Redo();
                AssertTrue(ReadText(textEbId) == "DN400-i1.5-L120", $"重做后 EB 应再次变为 'DN400-i1.5-L120'，实际 '{ReadText(textEbId)}'");
                AssertTrue(row120.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Resolved,
                    $"重做后 CHKATTR:120 应再次归档为 Resolved，实际={row120.SourceIssue.Status}");

                process_pipeline.Core.DocumentSessionManager.RemoveSession(workDb);
            }

            // 2. WPF STA 真实视觉树冒烟：实例化 TextAnnotationEditWindow 并校验实时规范性预览
            System.Exception wpfEx = null;
            var staThread = new Thread(() =>
            {
                try
                {
                    var win = new TextAnnotationEditWindow("EB", "2-管线规格-现状", "DN400-530", "120");
                    AssertTrue(win.PreviewKind == TextAnnotationPreviewKind.Irregular && win.CanConfirm,
                        $"初始 'DN400-530' 应判定为 Irregular 且允许确认，实际={win.PreviewKind}");
                    AssertTrue(win.TargetMetaText.Contains("EB") && win.TargetMetaText.Contains("120"),
                        $"元信息应包含句柄 EB 与管线 120，实际='{win.TargetMetaText}'");

                    win.EditedText = "DN400-i1.5-L120";
                    AssertTrue(win.PreviewKind == TextAnnotationPreviewKind.Compliant &&
                               win.PreviewStatusText.Contains("400") &&
                               win.PreviewStatusText.Contains("1.5") &&
                               win.PreviewStatusText.Contains("120"),
                        $"输入规范写法后应实时切换为 Compliant 并展示管径/坡度/管长，实际={win.PreviewKind} / '{win.PreviewStatusText}'");

                    win.EditedText = "1200x1000";
                    AssertTrue(win.PreviewKind == TextAnnotationPreviewKind.Compliant &&
                               win.PreviewStatusText.Contains("1200×1000"),
                        $"输入渠箱写法应实时识别为 Compliant，实际={win.PreviewKind} / '{win.PreviewStatusText}'");

                    win.EditedText = "普通备注文字";
                    AssertTrue(win.PreviewKind == TextAnnotationPreviewKind.Invalid && win.CanConfirm,
                        "无法解析的普通文字应提示 Invalid");

                    win.EditedText = "   ";
                    AssertTrue(win.PreviewKind == TextAnnotationPreviewKind.Invalid && !win.CanConfirm,
                        "空白文字应禁用确定按钮");
                }
                catch (System.Exception ex)
                {
                    wpfEx = ex;
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            staThread.Join();
            if (wpfEx != null) throw wpfEx;
        }

        private static void TestBug19PipeAttrBlocksIrregularAndConflictWidthUntilResolved()
        {
            string planDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");

            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                workDb.CloseInput(true);

                var session = process_pipeline.Core.DocumentSessionManager.GetOrCreateSession(workDb);
                session.ClearAll();

                var attrEditorVm = new PipeAttributeWindowViewModel();
                attrEditorVm.LoadFromDatabase(workDb, null, prevDwgPath);

                // 1. 2.4 不规范标注（120 -> EB 'DN400-530'）：必须归入【待核查】、WIDTH 红色冲突且值为空、摘要为“标注不规范”
                AssertTrue(attrEditorVm.SelectPipeByHandle("120", fromCadSelection: true), "属性面板应找到 120");
                var rec120 = attrEditorVm.SelectedTreeNode.Record;
                var width120 = rec120.GetField("WIDTH");
                AssertTrue(rec120.GroupState == PipeAttributeGroupState.PendingCheck,
                    $"不规范标注管线 120 在修复前必须归入待核查（PendingCheck），实际={rec120.GroupState}");
                AssertTrue(width120.State == PipeAttributeFieldState.MissingOrConflict && string.IsNullOrEmpty(width120.Value),
                    $"不规范标注管线 120 的 WIDTH 应被拦截为空且标红，实际 State={width120.State}, Value='{width120.Value}'");
                AssertTrue(rec120.SummarySuffix == "标注不规范",
                    $"120 左侧树摘要应为 '标注不规范'，实际='{rec120.SummarySuffix}'");
                AssertTrue(!string.IsNullOrWhiteSpace(width120.SourceSummary) && width120.SourceSummary.Contains("前置核查冲突"),
                    $"120 WIDTH 来源说明应明确提示前置核查冲突，实际='{width120.SourceSummary}'");

                // 2. 2.3 一管多标管径冲突（259）：同样必须归入【待核查】、WIDTH 红色冲突且值为空、摘要为“标注重叠待决”
                AssertTrue(attrEditorVm.SelectPipeByHandle("259", fromCadSelection: true), "属性面板应找到 259");
                var rec259 = attrEditorVm.SelectedTreeNode.Record;
                var width259 = rec259.GetField("WIDTH");
                AssertTrue(rec259.GroupState == PipeAttributeGroupState.PendingCheck,
                    $"一管多标管径冲突管线 259 在解决前必须归入待核查（PendingCheck），实际={rec259.GroupState}");
                AssertTrue(width259.State == PipeAttributeFieldState.MissingOrConflict && string.IsNullOrEmpty(width259.Value),
                    $"一管多标管径冲突管线 259 的 WIDTH 应被拦截为空且标红，实际 State={width259.State}, Value='{width259.Value}'");
                AssertTrue(rec259.SummarySuffix == "标注重叠待决",
                    $"259 左侧树摘要应为 '标注重叠待决'，实际='{rec259.SummarySuffix}'");

                // 3. 将 120 的不规范标注 EB 修改为标准写法 'DN400' 后重新加载，120 应解除拦截、自动识别 WIDTH=400 并流转至【待更新】
                ObjectId ebId = ObjectId.Null;
                AssertTrue(workDb.TryGetObjectId(new Handle(Convert.ToInt64("EB", 16)), out ebId) && !ebId.IsNull,
                    "应能定位文字标注 EB");
                var mainVm = new MainCheckWindowViewModel();
                mainVm.SwitchActiveDatabase(workDb);
                var op = mainVm.EditTextAnnotationValue(ebId, "DN400", new[] { rec120.PipeId }, workDb);
                AssertTrue(op != null && op.LastApplied, "修改 EB 为 DN400 应成功");

                attrEditorVm.LoadFromDatabase(workDb, null, prevDwgPath);
                AssertTrue(attrEditorVm.SelectPipeByHandle("120", fromCadSelection: true), "修改后应再次定位到 120");
                var rec120Fixed = attrEditorVm.SelectedTreeNode.Record;
                var width120Fixed = rec120Fixed.GetField("WIDTH");
                AssertTrue(rec120Fixed.GroupState == PipeAttributeGroupState.PendingUpdate,
                    $"修改 EB 为规范写法 'DN400' 后，120 应自动流转至待更新（PendingUpdate），实际={rec120Fixed.GroupState} ({rec120Fixed.SummarySuffix})");
                AssertTrue(width120Fixed.Value == "400" &&
                           (width120Fixed.State == PipeAttributeFieldState.AutoMatched || width120Fixed.State == PipeAttributeFieldState.Inherited),
                    $"规范化后 120 的 WIDTH 应自动识别为 400，实际 Value='{width120Fixed.Value}', State={width120Fixed.State}");

                process_pipeline.Core.DocumentSessionManager.RemoveSession(workDb);
            }
        }

        private sealed class FakeJournalSideEffectOp : process_pipeline.Core.INativeUndoSideEffectOperation
        {
            private readonly List<string> _log;
            private readonly string _tag;
            public FakeJournalSideEffectOp(List<string> log, string tag) { _log = log; _tag = tag; }
            public string Description => _tag;
            public bool TouchesCadDatabase => false;
            public ObjectId TargetObjectId => ObjectId.Null;
            public void Execute() => _log.Add($"+{_tag}");
            public void Undo() => _log.Add($"-{_tag}");
            public void ReplaySideEffectUndo() => _log.Add($"U:{_tag}");
            public void ReplaySideEffectRedo() => _log.Add($"R:{_tag}");
        }

        private static void TestBug20UnifiedUndoJournalAndFastIncrementalRefresh()
        {
            // 1. 校验 NativeUndoTimelineState 树状 LCA 路径在单步、多步（UNDO N / MREDO N）与分支撤回重做下的精确回放
            var replayLog = new List<string>();
            var timeline = new process_pipeline.Core.NativeUndoTimelineState();
            int s1 = timeline.RecordPureMemoryJournalStepForTest(new FakeJournalSideEffectOp(replayLog, "A"));
            int s2 = timeline.RecordPureMemoryJournalStepForTest(new FakeJournalSideEffectOp(replayLog, "B"));
            AssertTrue(s1 == 1 && s2 == 2 && timeline.CurrentJournalSeq == 2, "序号应单调递增至 2");

            // 单步撤销 2 -> 1（应仅回放 U:B）
            AssertTrue(timeline.ReconcileToSeq(1) && timeline.CurrentJournalSeq == 1, "2->1 回放应成功");
            AssertTrue(string.Join(",", replayLog) == "U:B", $"2->1 预期 U:B，实际 {string.Join(",", replayLog)}");

            // 分支新建步骤 1 -> 3（Op C）
            replayLog.Clear();
            int s3 = timeline.RecordPureMemoryJournalStepForTest(new FakeJournalSideEffectOp(replayLog, "C"));
            AssertTrue(s3 == 3 && timeline.CurrentJournalSeq == 3, "分支序号应为 3");

            // 多步撤销 3 -> 0（应逆序回放 U:C, U:A）
            AssertTrue(timeline.ReconcileToSeq(0) && timeline.CurrentJournalSeq == 0, "3->0 多步回放应成功");
            AssertTrue(string.Join(",", replayLog) == "U:C,U:A", $"3->0 预期 U:C,U:A，实际 {string.Join(",", replayLog)}");

            // 多步重做 0 -> 3（应正序回放 R:A, R:C）
            replayLog.Clear();
            AssertTrue(timeline.ReconcileToSeq(3) && timeline.CurrentJournalSeq == 3, "0->3 多步重做应成功");
            AssertTrue(string.Join(",", replayLog) == "R:A,R:C", $"0->3 预期 R:A,R:C，实际 {string.Join(",", replayLog)}");

            // 跨分支跳转 3 -> 2（应先 U:C 再 R:B）
            replayLog.Clear();
            AssertTrue(timeline.ReconcileToSeq(2) && timeline.CurrentJournalSeq == 2, "跨分支 3->2 应成功");
            AssertTrue(string.Join(",", replayLog) == "U:C,R:B", $"3->2 预期 U:C,R:B，实际 {string.Join(",", replayLog)}");

            // 2. 真实样图校验：
            //    (a) MatchGroup.CheckIncremental 改文字不破坏上版缓存（IsPreviousDataCacheCurrent 保持 true）
            //    (b) PipeAttributeAggregator.TryRefreshRecordsInPlace 与全量 BuildAggregatedSnapshot 100% 字段级完全等价
            //    (c) 策略 A 写回已有 ws 块后清除内存 _preservedManualEdits，避免遮蔽原生 Undo
            string planDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");

            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(planDwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                workDb.CloseInput(true);

                var session = process_pipeline.Core.DocumentSessionManager.GetOrCreateSession(workDb);
                session.ClearAll();

                var attrEditorVm = new PipeAttributeWindowViewModel();
                attrEditorVm.LoadFromDatabase(workDb, null, prevDwgPath);

                // 确保上版数据缓存已预热就绪
                AssertTrue(session.DatasetContext.IsPreviousDataCacheCurrent() && session.DatasetContext.IsHomologousBindingValid,
                    "首次加载后上版数据缓存与 1:1 同源挂接应处于有效状态");

                ObjectId ebId = ObjectId.Null;
                ObjectId pipe120Id = ObjectId.Null;
                AssertTrue(workDb.TryGetObjectId(new Handle(Convert.ToInt64("EB", 16)), out ebId) && !ebId.IsNull, "应找到 EB");
                AssertTrue(workDb.TryGetObjectId(new Handle(Convert.ToInt64("120", 16)), out pipe120Id) && !pipe120Id.IsNull, "应找到 120");

                // 修改 EB 为标准写法 'DN400'
                using (Transaction tr = workDb.TransactionManager.StartTransaction())
                {
                    var ent = tr.GetObject(ebId, OpenMode.ForWrite, false) as Entity;
                    if (ent is DBText dt) dt.TextString = "DN400";
                    else if (ent is MText mt) mt.Contents = "DN400";
                    tr.Commit();
                }

                var sw = System.Diagnostics.Stopwatch.StartNew();
                var matchSvc = new process_pipeline.Commands.MatchGroupService(workDb, null) { SuppressBlockingDialog = true };
                matchSvc.CheckIncremental(new List<ObjectId> { ebId, pipe120Id });
                sw.Stop();

                AssertTrue(session.DatasetContext.IsPreviousDataCacheCurrent(),
                    "BUG-20: 仅修改本图文字标注后，上版数据磁盘缓存必须保持有效不被无条件失效");
                Logger.Info($"[PERF] BUG-20 MatchGroup.CheckIncremental(text edit, cache reused): {sw.ElapsedMilliseconds} ms");

                // 触发 PIPEATTR 原地热刷新，并与全量 BuildAggregatedSnapshot 逐字段严格比对
                var swInPlace = System.Diagnostics.Stopwatch.StartNew();
                attrEditorVm.HandleExternalSessionDataChanged(workDb, "CHKATTR:EditText", new[] { "120" }, forceFullReload: false);
                swInPlace.Stop();
                Logger.Info($"[PERF] BUG-20 PIPEATTR HandleExternalSessionDataChanged(in-place): {swInPlace.ElapsedMilliseconds} ms");

                AssertTrue(attrEditorVm.SelectPipeByHandle("120", fromCadSelection: true), "原地热刷新后应定位到 120");
                var inPlace120 = attrEditorVm.SelectedTreeNode.Record;

                var fullSnapshot = PipeAttributeAggregator.BuildAggregatedSnapshot(workDb, session, null, prevDwgPath);
                var full120 = fullSnapshot.Records.First(r => string.Equals(r.PipeHandle, "120", StringComparison.OrdinalIgnoreCase));

                AssertTrue(inPlace120.GroupState == full120.GroupState && inPlace120.GroupState == PipeAttributeGroupState.PendingUpdate,
                    $"原地热刷新 GroupState 预期 PendingUpdate，实际 inPlace={inPlace120.GroupState}, full={full120.GroupState}");
                AssertTrue(inPlace120.SummarySuffix == full120.SummarySuffix,
                    $"原地热刷新 SummarySuffix 不一致：inPlace='{inPlace120.SummarySuffix}', full='{full120.SummarySuffix}'");
                foreach (var fullField in full120.Fields)
                {
                    var ipField = inPlace120.GetField(fullField.Tag);
                    AssertTrue(ipField != null &&
                               ipField.Value == fullField.Value &&
                               ipField.State == fullField.State &&
                               ipField.SourceSummary == fullField.SourceSummary,
                        $"字段 {fullField.Tag} 原地热刷新与全量汇总不一致：inPlace=({ipField?.Value},{ipField?.State}), full=({fullField.Value},{fullField.State})");
                }

                // 再把 EB 改回不规范 'DN400-530'（模拟原生 Undo），验证原地热刷新能精确回滚到 PendingCheck + 标注不规范
                using (Transaction tr = workDb.TransactionManager.StartTransaction())
                {
                    var ent = tr.GetObject(ebId, OpenMode.ForWrite, false) as Entity;
                    if (ent is DBText dt) dt.TextString = "DN400-530";
                    else if (ent is MText mt) mt.Contents = "DN400-530";
                    tr.Commit();
                }
                matchSvc.CheckIncremental(new List<ObjectId> { ebId, pipe120Id });
                attrEditorVm.HandleExternalSessionDataChanged(workDb, "CAD:IncrementalRefresh", new[] { "120" }, forceFullReload: false);

                AssertTrue(attrEditorVm.SelectPipeByHandle("120", fromCadSelection: true), "回滚后应定位到 120");
                var reverted120 = attrEditorVm.SelectedTreeNode.Record;
                AssertTrue(reverted120.GroupState == PipeAttributeGroupState.PendingCheck &&
                           reverted120.SummarySuffix == "标注不规范" &&
                           reverted120.GetField("WIDTH").State == PipeAttributeFieldState.MissingOrConflict &&
                           string.IsNullOrEmpty(reverted120.GetField("WIDTH").Value),
                    $"回滚后原地热刷新应精准回到 PendingCheck/标注不规范/WIDTH空红，实际={reverted120.GroupState}/{reverted120.SummarySuffix}/{reverted120.GetField("WIDTH").Value}");

                // 校验未知句柄时 TryRefreshRecordsInPlace 安全返回 false（触发全量回退零漏检）
                bool unknownOk = PipeAttributeAggregator.TryRefreshRecordsInPlace(
                    workDb, fullSnapshot, new[] { "NON_EXISTENT_HANDLE_9999" }, session, null, out _, out _);
                AssertTrue(!unknownOk, "未知句柄时原地热刷新必须返回 false 以回退全量刷新");

                process_pipeline.Core.DocumentSessionManager.RemoveSession(workDb);
            }
        }

        private static void TestBug21ReverseFlowMenuPositiveWhitelist()
        {
            string newDwgPath = ResolveDataFilePath("新版数据.dwg");
            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(newDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                workDb.CloseInput(true);

                var session = DocumentSessionManager.GetOrCreateSession(workDb);
                session.ClearAll();

                var flowSvc = new FlowArrowService(workDb, null, false)
                {
                    MaxBufferDistance = CadConfig.MaxBufferDistance,
                    ArrowLayerName = CadConfig.ArrowLayers,
                    AngleTolerance = CadConfig.AngleTolerance,
                    PipeLayerName = CadConfig.PipeLayers,
                    SuppressBlockingDialog = true
                };
                var flowIssues = flowSvc.CheckAll();
                AssertTrue(flowIssues != null && flowIssues.Count > 0, "CHKFLOW 应检出流向问题");

                var pendingDirIssue = flowIssues.Values.FirstOrDefault(i =>
                    i.Status == process_pipeline.Models.IssueReviewStatus.Pending &&
                    i.Type == process_pipeline.Utils.ProblemType.DirectionConflict);
                AssertTrue(pendingDirIssue != null, "应存在待核查方向相反行（如 107/120）");

                // 构造跨会话回显的 CHKFLOW 已修复行（模拟 25C 重开）以及 CHKQUAL 长度漂移 / 属性字段错误行（5.3 / 5.5）
                var resolvedFlow25C = new process_pipeline.Models.CheckIssueItem
                {
                    IssueId = "FlowArrow:25C:0",
                    RuleId = FlowArrowService.DefaultRuleId,
                    RuleName = "流向箭头核查",
                    Type = process_pipeline.Utils.ProblemType.DirectionConflict,
                    Status = process_pipeline.Models.IssueReviewStatus.Resolved,
                    TargetObjectId = pendingDirIssue.TargetObjectId,
                    TargetHandle = "25C",
                    LayerName = pendingDirIssue.LayerName,
                    Description = "已关联流向箭头 [1A0]（流向一致，可右键解除）",
                    Remark = "已关联流向箭头 [1A0]（流向一致，可右键解除）"
                };

                var qualLenDrift = new process_pipeline.Models.CheckIssueItem
                {
                    IssueId = "CheckQuality:13C:LEN",
                    RuleId = "CheckQuality",
                    RuleName = "成果质量核验",
                    Type = process_pipeline.Utils.ProblemType.DirectionConflict,
                    Status = process_pipeline.Models.IssueReviewStatus.Pending,
                    TargetObjectId = pendingDirIssue.TargetObjectId,
                    TargetHandle = "13C",
                    LayerName = "0污水-已核实有调整",
                    Description = "[E007] 已入库管线 [13C] 入库后几何长度发生变更",
                    Remark = "[E007] 已入库管线 [13C] 入库后几何长度发生变更"
                };

                var qualFieldErr = new process_pipeline.Models.CheckIssueItem
                {
                    IssueId = "CheckQuality:13C:ATTR",
                    RuleId = "CheckQuality",
                    RuleName = "成果质量核验",
                    Type = process_pipeline.Utils.ProblemType.DirectionConflict,
                    Status = process_pipeline.Models.IssueReviewStatus.Pending,
                    TargetObjectId = pendingDirIssue.TargetObjectId,
                    TargetHandle = "13C",
                    LayerName = "0污水-已核实有调整",
                    Description = "结果图层管线 [13C] 关联 ws 属性块字段不合规：WIDTH=0",
                    Remark = "结果图层管线 [13C] 关联 ws 属性块字段不合规：WIDTH=0"
                };

                var mainVm = new MainCheckWindowViewModel();
                mainVm.UpdateFromIssueItems(new[] { pendingDirIssue, resolvedFlow25C, qualLenDrift, qualFieldErr }, isIncremental: false);

                var rowPending = mainVm.Rows.First(r => r.SourceIssue.IssueId == pendingDirIssue.IssueId);
                var rowResolved25C = mainVm.Rows.First(r => r.SourceIssue.IssueId == resolvedFlow25C.IssueId);
                var rowQualLen = mainVm.Rows.First(r => r.SourceIssue.IssueId == qualLenDrift.IssueId);
                var rowQualAttr = mainVm.Rows.First(r => r.SourceIssue.IssueId == qualFieldErr.IssueId);

                // 1. CHKFLOW 待核查方向相反行必须正常露出翻转菜单
                mainVm.SetSelectedRows(new[] { rowPending }, syncCadSelection: false);
                AssertTrue(mainVm.ReversePipeMenuVisibility == System.Windows.Visibility.Visible && mainVm.GetReversibleTargetRows().Count == 1,
                    "BUG-21: CHKFLOW 待核查方向相反行必须正常显示翻转管线流向菜单");

                // 2. CHKFLOW 已修复回显行必须隐藏翻转菜单
                mainVm.SetSelectedRows(new[] { rowResolved25C }, syncCadSelection: false);
                AssertTrue(mainVm.ReversePipeMenuVisibility == System.Windows.Visibility.Collapsed && mainVm.GetReversibleTargetRows().Count == 0,
                    "BUG-21: CHKFLOW 已修复回显行（25C）严禁误露翻转管线流向菜单");

                // 3. CHKQUAL 5.3 长度漂移与 5.5 属性不合规行必须隐藏翻转菜单
                mainVm.SetSelectedRows(new[] { rowQualLen }, syncCadSelection: false);
                AssertTrue(mainVm.ReversePipeMenuVisibility == System.Windows.Visibility.Collapsed && mainVm.GetReversibleTargetRows().Count == 0,
                    "BUG-21: CHKQUAL 5.3 长度漂移行严禁误露翻转管线流向菜单");

                mainVm.SetSelectedRows(new[] { rowQualAttr }, syncCadSelection: false);
                AssertTrue(mainVm.ReversePipeMenuVisibility == System.Windows.Visibility.Collapsed && mainVm.GetReversibleTargetRows().Count == 0,
                    "BUG-21: CHKQUAL 5.5 属性不合规行严禁误露翻转管线流向菜单");

                DocumentSessionManager.RemoveSession(workDb);
            }
        }

        private static void TestBug22OrphanTextDeleteAndLinkWithUndoRedo()
        {
            string newDwgPath = ResolveDataFilePath("新版数据.dwg");
            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(newDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                workDb.CloseInput(true);

                var session = DocumentSessionManager.GetOrCreateSession(workDb);
                session.ClearAll();

                var mainVm = new MainCheckWindowViewModel();
                var attrRuleOpt = mainVm.AvailableSingleRules.First(r => r.RuleId == process_pipeline.Commands.MatchGroupService.DefaultRuleId);
                mainVm.SelectedSingleRule = attrRuleOpt;
                var issuesList = mainVm.ExecuteRunSingleCheck(workDb, null, showPalette: false);
                AssertTrue(issuesList != null && issuesList.Count > 0, "新版数据.dwg CHKATTR 应检出问题");

                var issue13E = issuesList.FirstOrDefault(i =>
                    string.Equals(i.TargetHandle, "13E", StringComparison.OrdinalIgnoreCase));
                var issueAD = issuesList.FirstOrDefault(i =>
                    string.Equals(i.TargetHandle, "AD", StringComparison.OrdinalIgnoreCase));
                AssertTrue(issue13E != null && issueAD != null, "新版数据.dwg 应检出孤立文字标注 13E 与 AD");

                string sol13E = issue13E.GetEffectiveSolution();
                AssertTrue(sol13E.Contains("删除该多余标注") && sol13E.Contains("关联至最近管线"),
                    $"孤立标注悬停解决方案应包含新增修复菜单引导，实际='{sol13E}'");

                var row13E = mainVm.Rows.First(r => r.TargetObjectId == issue13E.TargetObjectId);
                var rowAD = mainVm.Rows.First(r => r.TargetObjectId == issueAD.TargetObjectId);

                // 1. 单选孤立文字 13E：验证删除 + 关联至最近管线 + 图面拾取管线 + 修改文字 菜单全可见
                mainVm.SetSelectedRows(new[] { row13E }, syncCadSelection: false);
                AssertTrue(mainVm.EraseOrphanTextAnnotationsVisibility == System.Windows.Visibility.Visible &&
                           mainVm.EraseOrphanTextAnnotationsHeader == "删除该多余标注",
                    $"单选 13E 应显示删除菜单，实际={mainVm.EraseOrphanTextAnnotationsVisibility}/'{mainVm.EraseOrphanTextAnnotationsHeader}'");
                AssertTrue(mainVm.LinkOrphanTextToNearestPipeVisibility == System.Windows.Visibility.Visible &&
                           mainVm.LinkOrphanTextToNearestPipeHeader.Contains("关联至最近管线 ["),
                    $"单选 13E 应显示关联至最近管线菜单，实际={mainVm.LinkOrphanTextToNearestPipeVisibility}/'{mainVm.LinkOrphanTextToNearestPipeHeader}'");
                AssertTrue(mainVm.PickPipeForOrphanTextVisibility == System.Windows.Visibility.Visible &&
                           mainVm.TextLinkSeparatorVisibility == System.Windows.Visibility.Visible,
                    "单选 13E 应显示图面拾取管线关联菜单及分隔线");

                AssertTrue(mainVm.TryGetSingleOrphanTextNearestPipe(out _, out ObjectId id13E, out ObjectId nearestPipeId, out string nearestPipeH, out _),
                    "应解析到 13E 的最近参考管线");

                // 2. 多选孤立文字 13E + AD：验证批量删除文案与单选反绑菜单自动隐藏
                mainVm.SetSelectedRows(new[] { row13E, rowAD }, syncCadSelection: false);
                AssertTrue(mainVm.EraseOrphanTextAnnotationsVisibility == System.Windows.Visibility.Visible &&
                           mainVm.EraseOrphanTextAnnotationsHeader == "批量删除选中多余标注 (共 2 项)",
                    $"多选 13E+AD 应显示批量删除文案，实际='{mainVm.EraseOrphanTextAnnotationsHeader}'");
                AssertTrue(mainVm.LinkOrphanTextToNearestPipeVisibility == System.Windows.Visibility.Collapsed &&
                           mainVm.PickPipeForOrphanTextVisibility == System.Windows.Visibility.Collapsed,
                    "多选孤立文字时单选反绑管线菜单应自动隐藏");

                // 3. 测试删除 13E -> CAD 实体被擦除 + 行转 Resolved -> Undo 恢复实体与 Pending
                mainVm.SetSelectedRows(new[] { row13E }, syncCadSelection: false);
                mainVm.EraseSelectedOrphanTextAnnotations(workDb);

                AssertTrue(id13E.IsErased, "删除 13E 后 CAD 实体应处于 IsErased 状态");
                AssertTrue(row13E.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Resolved,
                    $"删除 13E 后核查行应归档至 Resolved，实际={row13E.SourceIssue.Status}");

                mainVm.ExecuteUndo();
                AssertTrue(!id13E.IsErased, "Undo 删除 13E 后 CAD 实体应完整恢复");
                AssertTrue(row13E.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Pending,
                    $"Undo 删除 13E 后核查行应恢复 Pending，实际={row13E.SourceIssue.Status}");

                // 4. 测试将 13E 反向关联至最近管线 -> 目标管线写 PIPE_TEXT_LINK + 13E 脱离孤立列表 -> Undo 完整回滚
                mainVm.LinkOrphanTextToPipe(id13E, nearestPipeId, row13E, workDb);
                AssertTrue(row13E.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Resolved,
                    $"13E 关联至最近管线 [{nearestPipeH}] 后应归档至 Resolved，实际={row13E.SourceIssue.Status}");

                using (Transaction tr = workDb.TransactionManager.StartTransaction())
                {
                    var pipeEnt = (Entity)tr.GetObject(nearestPipeId, OpenMode.ForRead);
                    string linkedH = process_pipeline.Geometry.PipeSpatialMatcher.ReadTextLinkedHandleFromXData(pipeEnt);
                    AssertTrue(string.Equals(linkedH, "13E", StringComparison.OrdinalIgnoreCase),
                        $"最近管线 [{nearestPipeH}] 应写入 PIPE_TEXT_LINK=13E，实际='{linkedH}'");
                    tr.Commit();
                }

                // 重跑空间匹配验证 13E 已从全图孤立标注列表中消除
                var matcher = new process_pipeline.Geometry.PipeSpatialMatcher();
                var reSummary = matcher.MatchAndEnrichPlanTextLabels(workDb, session.DatasetContext, CadConfig.PlanningData);
                AssertTrue(!reSummary.OrphanAttachments.Any(o =>
                    o?.MatchedAttachment != null &&
                    string.Equals(o.MatchedAttachment.Handle, "13E", StringComparison.OrdinalIgnoreCase)),
                    "关联至最近管线后，重跑 MatchAndEnrichPlanTextLabels 时 13E 不得再出现在 OrphanAttachments 中");

                mainVm.ExecuteUndo();
                AssertTrue(row13E.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Pending,
                    $"Undo 反向关联后 13E 应恢复 Pending，实际={row13E.SourceIssue.Status}");
                using (Transaction tr = workDb.TransactionManager.StartTransaction())
                {
                    var pipeEnt = (Entity)tr.GetObject(nearestPipeId, OpenMode.ForRead);
                    string linkedH = process_pipeline.Geometry.PipeSpatialMatcher.ReadTextLinkedHandleFromXData(pipeEnt);
                    AssertTrue(string.IsNullOrEmpty(linkedH),
                        $"Undo 反向关联后管线 [{nearestPipeH}] 的 PIPE_TEXT_LINK 应清除，实际='{linkedH}'");
                    tr.Commit();
                }

                DocumentSessionManager.RemoveSession(workDb);
            }
        }

        private static void TestBug23ManualMaintCaseForNonCircularE001AndZeroCandE005()
        {
            string newDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");
            string surveyDwgPath = ResolveDataFilePath("勘测管.dwg");

            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(newDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                workDb.CloseInput(true);

                var session = DocumentSessionManager.GetOrCreateSession(workDb);
                session.ClearAll();

                var wsProfile = CadConfig.Maintenance.GetSpecialtyProfile("WS");
                session.DatasetContext.PreviousDataSource = new process_pipeline.Core.DataSource.DataSourceDescriptor
                {
                    Kind = process_pipeline.Core.DataSource.DataSourceKind.ExternalDwgFile,
                    FilePath = prevDwgPath,
                    PipeLayers = new List<string>(wsProfile.PreviousPipeLayers),
                    AttachmentLayers = new List<string> { wsProfile.AttributeLayer }
                };
                session.DatasetContext.SurveyDataSource = new process_pipeline.Core.DataSource.DataSourceDescriptor
                {
                    Kind = process_pipeline.Core.DataSource.DataSourceKind.ExternalDwgFile,
                    FilePath = surveyDwgPath,
                    PipeLayers = new List<string> { "勘测管" }
                };

                var mainVm = new MainCheckWindowViewModel();
                var maintOption = mainVm.AvailableSingleRules.First(r => r.RuleId == "MaintainPipe");
                mainVm.SelectedSingleRule = maintOption;
                var checkItems = mainVm.ExecuteRunSingleCheck(workDb, null, showPalette: false);
                AssertTrue(checkItems != null && checkItems.Count > 0, "CHKRULE 应产出动态维护核查项");

                var issue1D1 = checkItems.FirstOrDefault(i =>
                    string.Equals(i.TargetHandle, "1D1", StringComparison.OrdinalIgnoreCase));
                AssertTrue(issue1D1 != null, "样图 CHKRULE 应检出 1D1（同路由 3000x3000 矩形渠箱）");
                var mp1D1 = issue1D1.RulePayload as process_pipeline.Core.Maintenance.MaintenanceIssuePayload;
                AssertTrue(mp1D1 != null &&
                           issue1D1.Status == process_pipeline.Models.IssueReviewStatus.Pending &&
                           string.Equals(mp1D1.Evaluation?.ErrorCode, process_pipeline.Core.Maintenance.Rules.MaintenanceRuleEngine.ErrorUncomparableDiameter, StringComparison.OrdinalIgnoreCase) &&
                           string.IsNullOrEmpty(mp1D1.PreconditionStage),
                    $"1D1 应为非前置 E001 Pending，实际 Status={issue1D1.Status}, Err={mp1D1?.Evaluation?.ErrorCode}, Pre={mp1D1?.PreconditionStage}");

                // 同步校验前置缺标注 E001 行（如 105）不得误露手工 CASE 菜单
                var issuePrecond = checkItems.FirstOrDefault(i =>
                    i.RulePayload is process_pipeline.Core.Maintenance.MaintenanceIssuePayload p &&
                    string.Equals(p.PreconditionStage, process_pipeline.Commands.MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase));
                AssertTrue(issuePrecond != null, "样图应存在前置 CHKATTR 短路的 CHKRULE 行");

                var rowPrecond = mainVm.Rows.First(r => r.SourceIssue.IssueId == issuePrecond.IssueId);
                mainVm.SetSelectedRows(new[] { rowPrecond }, syncCadSelection: false);
                AssertTrue(mainVm.ManualMaintCaseMenuVisibility == System.Windows.Visibility.Collapsed,
                    "BUG-23: 前置缺文字标注(PreconditionStage=MatchGroup)行不得误露手工指定处置方案菜单");

                // 1. 选中 1D1：验证右键“手工指定处置方案”二级菜单可见且有真实可选 CASE
                var row1D1 = mainVm.Rows.First(r => r.SourceIssue.IssueId == issue1D1.IssueId);
                string origLayer1D1 = row1D1.SourceIssue.LayerName;
                mainVm.SetSelectedRows(new[] { row1D1 }, syncCadSelection: false);
                AssertTrue(mainVm.ManualMaintCaseMenuVisibility == System.Windows.Visibility.Visible &&
                           mainVm.ManualMaintCaseOptions.Count >= 2,
                    $"BUG-23: 1D1 应露出手工指定处置方案二级菜单（>=2项），实际 Vis={mainVm.ManualMaintCaseMenuVisibility}, Count={mainVm.ManualMaintCaseOptions.Count}");

                // 选择不修改上版磁盘 B.dwg 的安全方案（CASE-01 / CASE-02 / CASE-05 / CASE-09）进行闭环执行与 Undo 验证
                var safeOpt = mainVm.ManualMaintCaseOptions.FirstOrDefault(o =>
                    o.CaseId == "CASE-01" || o.CaseId == "CASE-02" || o.CaseId == "CASE-05" || o.CaseId == "CASE-09")
                    ?? mainVm.ManualMaintCaseOptions[0];

                mainVm.SelectConflictCase(safeOpt.CaseId, row1D1);
                AssertTrue(row1D1.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.ToRecheck,
                    $"人工选定 {safeOpt.CaseId} 后 1D1 应进入 ToRecheck，实际={row1D1.SourceIssue.Status}");
                AssertTrue(mainVm.ExecuteMaintenanceMenuVisibility == System.Windows.Visibility.Visible &&
                           mp1D1.ResolveSelectedCandidate()?.CaseId == safeOpt.CaseId,
                    $"人工选定后 1D1 应启用确认并执行推荐方案菜单，实际 Vis={mainVm.ExecuteMaintenanceMenuVisibility}");

                // 执行推荐方案并验证可逆 Undo（仅修改内存 workDb，不触碰样图磁盘文件）
                var receipts = mainVm.ExecuteSelectedMaintenanceCases(workDb);
                AssertTrue(receipts != null && receipts.Count == 1 && receipts[0].Succeeded,
                    $"1D1 执行人工选定方案 [{safeOpt.CaseId}] 应成功，实际={receipts?.FirstOrDefault()?.Message}");
                AssertTrue(row1D1.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Resolved,
                    "1D1 执行方案后应归档至 Resolved");

                mainVm.ExecuteUndo();
                AssertTrue(row1D1.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.ToRecheck,
                    $"Undo 执行方案后 1D1 应回滚至 ToRecheck，实际={row1D1.SourceIssue.Status}");
                using (Transaction tr = workDb.TransactionManager.StartTransaction())
                {
                    var ent1D1 = (Entity)tr.GetObject(issue1D1.TargetObjectId, OpenMode.ForRead);
                    AssertTrue(string.Equals(ent1D1.Layer, origLayer1D1, StringComparison.OrdinalIgnoreCase),
                        $"Undo 后 1D1 图层应还原为 '{origLayer1D1}'，实际='{ent1D1.Layer}'");
                    tr.Commit();
                }

                // 2. 合成 E005 零候选场景（规划新建 A=DN800 > 勘测 C=DN500，无 B）验证手工指定处置方案
                var engine = new process_pipeline.Core.Maintenance.Rules.MaintenanceRuleEngine();
                var synthCtx = new process_pipeline.Core.Maintenance.Domain.RouteMatchContext
                {
                    ReviewId = "SYNTH_E005_ZERO",
                    PlanA = new process_pipeline.Core.Maintenance.Domain.PipeFeature
                    {
                        Handle = "9999",
                        Role = process_pipeline.Core.Maintenance.PipeSourceRole.PlanA,
                        PlanCategory = process_pipeline.Core.Maintenance.Domain.PlanPipeCategory.PlanNew,
                        LayerName = "3-污水管-2025新建",
                        GeometryLengthMeters = 50.0,
                        Diameter = process_pipeline.Core.Maintenance.DiameterNormalizer.Normalize("DN800")
                    },
                    MatchModeB = process_pipeline.Core.Maintenance.Domain.MatchConfirmationMode.ConfirmedNoneExists,
                    MatchedC = new process_pipeline.Core.Maintenance.Domain.PipeFeature
                    {
                        Handle = "C888",
                        Role = process_pipeline.Core.Maintenance.PipeSourceRole.SurveyC,
                        Diameter = process_pipeline.Core.Maintenance.DiameterNormalizer.Normalize("500")
                    },
                    MatchModeC = process_pipeline.Core.Maintenance.Domain.MatchConfirmationMode.ConfirmedSpecificTarget
                };

                var synthEval = engine.Evaluate(synthCtx, "WS");
                AssertTrue(synthEval.ErrorCode == process_pipeline.Core.Maintenance.Rules.MaintenanceRuleEngine.ErrorRuleConflictOrUncovered &&
                           synthEval.Candidates.Count == 0,
                    $"合成场景应触发 E005 零候选，实际 Err={synthEval.ErrorCode}, Cand={synthEval.Candidates.Count}");

                var synthPayload = new process_pipeline.Core.Maintenance.MaintenanceIssuePayload
                {
                    SpecialtyCode = "WS",
                    MatchContext = synthCtx,
                    Evaluation = synthEval,
                    UserOverride = new process_pipeline.Core.Maintenance.MaintenanceUserOverride()
                };
                var synthIssue = new process_pipeline.Models.CheckIssueItem
                {
                    IssueId = "MaintainPipe:9999:0",
                    RuleId = process_pipeline.Commands.MaintainPipeService.DefaultRuleId,
                    RuleName = "业务规则核查",
                    Status = process_pipeline.Models.IssueReviewStatus.Pending,
                    TargetHandle = "9999",
                    LayerName = "3-污水管-2025新建",
                    Description = synthEval.ObjectiveDescription,
                    Remark = synthEval.ObjectiveDescription,
                    Solution = synthEval.HelpSolution,
                    RulePayload = synthPayload
                };

                var synthVm = new MainCheckWindowViewModel();
                synthVm.UpdateFromIssueItems(new[] { synthIssue }, isIncremental: false);
                var synthRow = synthVm.Rows.First();
                synthVm.SetSelectedRows(new[] { synthRow }, syncCadSelection: false);

                AssertTrue(synthVm.ManualMaintCaseMenuVisibility == System.Windows.Visibility.Visible &&
                           synthVm.ManualMaintCaseOptions.Any(o => o.CaseId == "CASE-05") &&
                           synthVm.ManualMaintCaseOptions.Any(o => o.CaseId == "CASE-09"),
                    $"E005 零候选行应展示手工指定处置方案（含 CASE-05/CASE-09），实际数量={synthVm.ManualMaintCaseOptions.Count}");

                synthVm.SelectConflictCase("CASE-05", synthRow);
                AssertTrue(synthRow.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.ToRecheck &&
                           synthPayload.ResolveSelectedCandidate()?.CaseId == "CASE-05",
                    $"E005 零候选人工选定 CASE-05 后应进入 ToRecheck，实际={synthRow.SourceIssue.Status}");

                DocumentSessionManager.RemoveSession(workDb);
            }
        }

        private static void TestChkFlowPickArrowLinkForNoMatchAndOutOfTolWithUndoRedo()
        {
            string newDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");
            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(newDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                workDb.CloseInput(true);

                var session = DocumentSessionManager.GetOrCreateSession(workDb);
                session.ClearAll();

                var mainVm = new MainCheckWindowViewModel();
                var flowRuleOpt = mainVm.AvailableSingleRules.First(r => r.RuleId == FlowArrowService.DefaultRuleId);
                mainVm.SelectedSingleRule = flowRuleOpt;
                var issues = mainVm.ExecuteRunSingleCheck(workDb, null, showPalette: false);
                AssertTrue(issues != null && issues.Count > 0, "CHKFLOW 应检出流向问题");

                // 3.4b 超角超距管线 134 与 3.4a 附近无箭头管线 126
                var issue134 = issues.FirstOrDefault(i => string.Equals(i.TargetHandle, "134", StringComparison.OrdinalIgnoreCase));
                var issue126 = issues.FirstOrDefault(i => string.Equals(i.TargetHandle, "126", StringComparison.OrdinalIgnoreCase));
                AssertTrue(issue134 != null && issue134.Type == process_pipeline.Utils.ProblemType.NoAdjacentItems,
                    "新版数据.dwg CHKFLOW 应检出 134 为无匹配箭头(超角超距)");
                AssertTrue(issue126 != null && issue126.Type == process_pipeline.Utils.ProblemType.NoAdjacentItems,
                    "新版数据.dwg CHKFLOW 应检出 126 为无匹配箭头(附近无箭头)");

                AssertTrue(issue134.GetEffectiveSolution().Contains("图面拾取流向箭头关联"),
                    $"3.4 悬停解决方案应包含拾取箭头关联指引，实际='{issue134.GetEffectiveSolution()}'");

                var row134 = mainVm.Rows.First(r => r.TargetObjectId == issue134.TargetObjectId);
                var row126 = mainVm.Rows.First(r => r.TargetObjectId == issue126.TargetObjectId);

                // 1. 验证单选与多选右键菜单显隐及文案
                mainVm.SetSelectedRows(new[] { row134 }, syncCadSelection: false);
                AssertTrue(mainVm.PickFlowArrowMenuVisibility == System.Windows.Visibility.Visible &&
                           mainVm.PickFlowArrowMenuHeader == "图面拾取流向箭头关联..." &&
                           mainVm.FlowArrowFixSeparatorVisibility == System.Windows.Visibility.Visible,
                    $"单选 134 应显示图面拾取流向箭头关联菜单，实际={mainVm.PickFlowArrowMenuVisibility}/'{mainVm.PickFlowArrowMenuHeader}'");

                mainVm.SetSelectedRows(new[] { row134, row126 }, syncCadSelection: false);
                AssertTrue(mainVm.PickFlowArrowMenuHeader == "图面拾取流向箭头批量关联 (共 2 条)...",
                    $"多选 134+126 应显示批量关联文案，实际='{mainVm.PickFlowArrowMenuHeader}'");

                // 取图中一个真实流向箭头作为目标箭头
                var arrowCache = process_pipeline.Commands.ArrowCacheManager.GetOrBuildCache(workDb);
                AssertTrue(arrowCache != null && arrowCache.Count > 0, "新版数据.dwg 应包含流向箭头缓存");
                var firstArrowKvp = arrowCache.First();
                ObjectId targetArrowId = firstArrowKvp.Key;
                string targetArrowHandle = targetArrowId.Handle.ToString();
                string expectedLx = process_pipeline.Geometry.GeometryHelper.ClassifyFlowDirectionCode(firstArrowKvp.Value.Rotation);

                // 记录 134 原始端点坐标
                Point3d origStart134, origEnd134;
                using (Transaction tr = workDb.TransactionManager.StartTransaction())
                {
                    var cv = (Curve)tr.GetObject(issue134.TargetObjectId, OpenMode.ForRead);
                    origStart134 = cv.StartPoint;
                    origEnd134 = cv.EndPoint;
                    tr.Commit();
                }

                // 2. 单选 134 关联目标箭头（开启自动翻转）-> 验证 PIPE_FLOW_ARROW 写入 + 重检通过为 Resolved + PIPEATTR LX 同步
                mainVm.SetSelectedRows(new[] { row134 }, syncCadSelection: false);
                mainVm.LinkSelectedPipesToFlowArrow(targetArrowId, autoReverseIfOpposite: true, explicitDb: workDb);

                using (Transaction tr = workDb.TransactionManager.StartTransaction())
                {
                    var cv = (Curve)tr.GetObject(issue134.TargetObjectId, OpenMode.ForRead);
                    string pinned = FlowArrowService.ReadLinkedArrowHandleFromXData(cv);
                    AssertTrue(string.Equals(pinned, targetArrowHandle, StringComparison.OrdinalIgnoreCase),
                        $"关联后 134 应写入 PIPE_FLOW_ARROW=[{targetArrowHandle}]，实际='{pinned}'");
                    tr.Commit();
                }

                var updatedRow134 = mainVm.Rows.First(r => r.TargetObjectId == issue134.TargetObjectId);
                AssertTrue(updatedRow134.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Resolved,
                    $"134 关联流向箭头后应转为 Resolved（即便原属超距/超角），实际={updatedRow134.SourceIssue.Status} / '{updatedRow134.SourceIssue.Description}'");

                // 验证 PIPEATTR 同步识别出目标箭头的四象限 LX
                var attrSnap = PipeAttributeAggregator.BuildAggregatedSnapshot(workDb, session, explicitPreviousDwgPath: prevDwgPath);
                var rec134 = attrSnap.Records.First(r => string.Equals(r.PipeHandle, "134", StringComparison.OrdinalIgnoreCase));
                AssertTrue(rec134.GetField("LX").Value == expectedLx &&
                           rec134.GetField("LX").State != PipeAttributeFieldState.MissingOrConflict,
                    $"关联流向箭头后 PIPEATTR 134 的 LX 应更新为 '{expectedLx}'，实际='{rec134.GetField("LX").Value}'");

                // 3. Undo 回滚 -> XData 清除、起终点复原、134 恢复 Pending
                mainVm.ExecuteUndo();
                using (Transaction tr = workDb.TransactionManager.StartTransaction())
                {
                    var cv = (Curve)tr.GetObject(issue134.TargetObjectId, OpenMode.ForRead);
                    AssertTrue(string.IsNullOrEmpty(FlowArrowService.ReadLinkedArrowHandleFromXData(cv)),
                        "Undo 后 134 的 PIPE_FLOW_ARROW XData 应被清除");
                    AssertTrue(cv.StartPoint.DistanceTo(origStart134) < 1e-4 && cv.EndPoint.DistanceTo(origEnd134) < 1e-4,
                        "Undo 后 134 管线起终点应精确还原");
                    tr.Commit();
                }
                var revertedRow134 = mainVm.Rows.First(r => r.TargetObjectId == issue134.TargetObjectId);
                AssertTrue(revertedRow134.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Pending,
                    $"Undo 后 134 应恢复 Pending，实际={revertedRow134.SourceIssue.Status}");

                // 4. 批量关联 134 + 126 -> 两条全部 Resolved -> Undo 全部恢复 Pending
                mainVm.SetSelectedRows(new[] { revertedRow134, row126 }, syncCadSelection: false);
                mainVm.LinkSelectedPipesToFlowArrow(targetArrowId, autoReverseIfOpposite: true, explicitDb: workDb);

                var postBatch134 = mainVm.Rows.First(r => r.TargetObjectId == issue134.TargetObjectId);
                var postBatch126 = mainVm.Rows.First(r => r.TargetObjectId == issue126.TargetObjectId);
                AssertTrue(postBatch134.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Resolved &&
                           postBatch126.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Resolved,
                    $"批量关联后 134 与 126 均应为 Resolved，实际 134={postBatch134.SourceIssue.Status}, 126={postBatch126.SourceIssue.Status}");

                mainVm.ExecuteUndo();
                var undoBatch134 = mainVm.Rows.First(r => r.TargetObjectId == issue134.TargetObjectId);
                var undoBatch126 = mainVm.Rows.First(r => r.TargetObjectId == issue126.TargetObjectId);
                AssertTrue(undoBatch134.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Pending &&
                           undoBatch126.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Pending,
                    $"批量 Undo 后 134 与 126 应恢复 Pending，实际 134={undoBatch134.SourceIssue.Status}, 126={undoBatch126.SourceIssue.Status}");

                DocumentSessionManager.RemoveSession(workDb);
            }
        }

        private static void TestChkAttrUngroupInvalidGroupWithUndoRedo()
        {
            string newDwgPath = ResolveDataFilePath("新版数据.dwg");
            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(newDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                workDb.CloseInput(true);

                var session = DocumentSessionManager.GetOrCreateSession(workDb);
                session.ClearAll();

                // 在新版数据.dwg 中找到 2 条规划管线与 1 个文字标注，人为编入同一畸形 CAD Group 触发 2.7
                ObjectId pipe1Id, pipe2Id, textId;
                AssertTrue(workDb.TryGetObjectId(new Handle(Convert.ToInt64("102", 16)), out pipe1Id) && !pipe1Id.IsNull, "应找到管线 102");
                AssertTrue(workDb.TryGetObjectId(new Handle(Convert.ToInt64("105", 16)), out pipe2Id) && !pipe2Id.IsNull, "应找到管线 105");
                AssertTrue(workDb.TryGetObjectId(new Handle(Convert.ToInt64("162", 16)), out textId) && !textId.IsNull, "应找到文字标注 162");

                ObjectId badGroupId;
                const string badGroupName = "TEST_INVALID_PIPE_GRP_27";
                using (Transaction tr = workDb.TransactionManager.StartTransaction())
                {
                    var groupDict = (DBDictionary)tr.GetObject(workDb.GroupDictionaryId, OpenMode.ForWrite);
                    var grp = new Group("Malformed 2:1 group", true);
                    badGroupId = groupDict.SetAt(badGroupName, grp);
                    tr.AddNewlyCreatedDBObject(grp, true);
                    using (var ids = new ObjectIdCollection { pipe1Id, pipe2Id, textId })
                    {
                        grp.Append(ids);
                    }
                    tr.Commit();
                }

                var mainVm = new MainCheckWindowViewModel();
                var attrRuleOpt = mainVm.AvailableSingleRules.First(r => r.RuleId == process_pipeline.Commands.MatchGroupService.DefaultRuleId);
                mainVm.SelectedSingleRule = attrRuleOpt;
                var issues = mainVm.ExecuteRunSingleCheck(workDb, null, showPalette: false);

                var invalidGrpIssue = issues.FirstOrDefault(i =>
                    i.RulePayload is process_pipeline.Geometry.PipeAttachmentMatchItem pm &&
                    pm.Status == process_pipeline.Geometry.SpatialMatchStatus.InvalidGroupStructure &&
                    string.Equals(pm.GroupName, badGroupName, StringComparison.OrdinalIgnoreCase));
                AssertTrue(invalidGrpIssue != null, "CHKATTR 应检出 2.7 异常编组 TEST_INVALID_PIPE_GRP_27");
                AssertTrue(invalidGrpIssue.GetEffectiveSolution().Contains("解散异常编组"),
                    $"2.7 悬停解决方案应包含解散异常编组指引，实际='{invalidGrpIssue.GetEffectiveSolution()}'");

                var rowBadGrp = mainVm.Rows.First(r => r.SourceIssue.IssueId == invalidGrpIssue.IssueId);
                mainVm.SetSelectedRows(new[] { rowBadGrp }, syncCadSelection: false);
                AssertTrue(mainVm.UngroupInvalidGroupMenuVisibility == System.Windows.Visibility.Visible &&
                           mainVm.UngroupInvalidGroupMenuHeader == $"解散异常编组 [{badGroupName}]" &&
                           mainVm.GroupFixSeparatorVisibility == System.Windows.Visibility.Visible,
                    $"选中异常编组行应显示解散菜单，实际={mainVm.UngroupInvalidGroupMenuVisibility}/'{mainVm.UngroupInvalidGroupMenuHeader}'");

                // 执行一键解散异常编组
                mainVm.UngroupSelectedInvalidGroups(workDb);

                AssertTrue(badGroupId.IsErased, "解散异常编组后 CAD Group 应已被擦除");
                bool stillHasBadGroupIssue = mainVm.Rows.Any(r =>
                    r.SourceIssue.Status != process_pipeline.Models.IssueReviewStatus.Resolved &&
                    r.SourceIssue.RulePayload is process_pipeline.Geometry.PipeAttachmentMatchItem pm &&
                    pm.Status == process_pipeline.Geometry.SpatialMatchStatus.InvalidGroupStructure &&
                    string.Equals(pm.GroupName, badGroupName, StringComparison.OrdinalIgnoreCase));
                AssertTrue(!stillHasBadGroupIssue, "解散异常编组并重检后，该异常编组问题应已消除");

                // Undo 恢复异常编组
                mainVm.ExecuteUndo();
                using (Transaction tr = workDb.TransactionManager.StartTransaction())
                {
                    var groupDict = (DBDictionary)tr.GetObject(workDb.GroupDictionaryId, OpenMode.ForRead);
                    AssertTrue(groupDict.Contains(badGroupName), "Undo 解散异常编组后 GroupDictionary 应恢复原异常编组项");
                    var restoredGrp = (Group)tr.GetObject(groupDict.GetAt(badGroupName), OpenMode.ForRead);
                    AssertTrue(!restoredGrp.IsErased && restoredGrp.GetAllEntityIds().Length == 3,
                        $"Undo 后异常编组应完整恢复原 3 个成员，实际={restoredGrp.GetAllEntityIds().Length}");
                    tr.Commit();
                }

                bool badGroupReturned = mainVm.Rows.Any(r =>
                    r.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Pending &&
                    r.SourceIssue.RulePayload is process_pipeline.Geometry.PipeAttachmentMatchItem pm &&
                    pm.Status == process_pipeline.Geometry.SpatialMatchStatus.InvalidGroupStructure &&
                    string.Equals(pm.GroupName, badGroupName, StringComparison.OrdinalIgnoreCase));
                AssertTrue(badGroupReturned, "Undo 解散异常编组后应重新检出 Pending 异常编组行");

                DocumentSessionManager.RemoveSession(workDb);
            }
        }

        private static void TestChkAttrBlockModeAmbiguityUnmatchedAndOrphanFixesWithUndoRedo()
        {
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");
            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(prevDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                workDb.CloseInput(true);

                var session = DocumentSessionManager.GetOrCreateSession(workDb);
                session.ClearAll();

                // 先跑一次基础 CHKATTR 找到 2 条带 ws 块的真实管线，分别制造：
                // (1) 管线 1 附近复制一个等价距离 ws 块 -> 同时触发 2.10 多候选空间歧义 + 2.11 孤立属性块；
                // (2) 管线 2 的原 ws 块移走 500m -> 触发 2.11 无配对属性块管线 + 独立 ws 块。
                var initSvc = new process_pipeline.Commands.MatchGroupService(workDb, null) { SuppressBlockingDialog = true };
                var initIssues = initSvc.CheckAll();
                AssertTrue(initIssues != null && initIssues.Count >= 2, "上版数据.dwg 应检出 >= 2 条未建 Group 管线");

                var pairList = initIssues.Values
                    .Where(i => i.RulePayload is process_pipeline.Geometry.PipeAttachmentMatchItem pm &&
                                !pm.IsPlanningTextMode &&
                                pm.Pipe != null && pm.MatchedAttachment != null &&
                                !pm.MatchedAttachment.AttachmentId.IsNull)
                    .Take(2)
                    .ToList();
                AssertTrue(pairList.Count == 2, "应找到 2 组属性块模式管线与 ws 块");

                var p1Match = (process_pipeline.Geometry.PipeAttachmentMatchItem)pairList[0].RulePayload;
                var p2Match = (process_pipeline.Geometry.PipeAttachmentMatchItem)pairList[1].RulePayload;
                ObjectId pipe1Id = p1Match.Pipe.PipeId;
                ObjectId blk1OrigId = p1Match.MatchedAttachment.AttachmentId;
                ObjectId blk2OrigId = p2Match.MatchedAttachment.AttachmentId;

                ObjectId clonedBlk1Id;
                ObjectId isolatedPipeId;
                Database prevWorkingDb = HostApplicationServices.WorkingDatabase;
                try
                {
                    HostApplicationServices.WorkingDatabase = workDb;
                    using (Transaction tr = workDb.TransactionManager.StartTransaction())
                    {
                        var bt = (BlockTable)tr.GetObject(workDb.BlockTableId, OpenMode.ForRead);
                        var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                        // 在 blk1 极近位置（偏移 0.05m）克隆一个同类 ws 属性块制造 2.10 空间邻近歧义 + 2.11 孤立属性块
                        var origBr1 = (BlockReference)tr.GetObject(blk1OrigId, OpenMode.ForRead);
                        var cloneBr1 = new BlockReference(origBr1.Position + new Vector3d(0.05, 0.05, 0), origBr1.BlockTableRecord)
                        {
                            Layer = origBr1.Layer,
                            Rotation = origBr1.Rotation,
                            ScaleFactors = origBr1.ScaleFactors
                        };
                        clonedBlk1Id = ms.AppendEntity(cloneBr1);
                        tr.AddNewlyCreatedDBObject(cloneBr1, true);
                        foreach (ObjectId attId in origBr1.AttributeCollection)
                        {
                            if (tr.GetObject(attId, OpenMode.ForRead) is AttributeReference srcAr)
                            {
                                var dstAr = new AttributeReference();
                                dstAr.SetPropertiesFrom(srcAr);
                                dstAr.Position = srcAr.Position + new Vector3d(0.05, 0.05, 0);
                                dstAr.Tag = srcAr.Tag;
                                dstAr.TextString = srcAr.TextString;
                                dstAr.Height = srcAr.Height;
                                cloneBr1.AttributeCollection.AppendAttribute(dstAr);
                                tr.AddNewlyCreatedDBObject(dstAr, true);
                            }
                        }

                        // 在空白坐标 (90000, 90000) 添加一条无周边属性块的真实图层管线，稳定触发 2.11 无配对属性块
                        var isoLine = new Line(new Point3d(90000, 90000, 0), new Point3d(90020, 90000, 0))
                        {
                            Layer = p2Match.Pipe.LayerName
                        };
                        isolatedPipeId = ms.AppendEntity(isoLine);
                        tr.AddNewlyCreatedDBObject(isoLine, true);

                        tr.Commit();
                    }
                }
                finally
                {
                    HostApplicationServices.WorkingDatabase = prevWorkingDb;
                }

                session.ClearAll();
                var mainVm = new MainCheckWindowViewModel();
                var attrRuleOpt = mainVm.AvailableSingleRules.First(r => r.RuleId == process_pipeline.Commands.MatchGroupService.DefaultRuleId);
                mainVm.SelectedSingleRule = attrRuleOpt;
                var issues = mainVm.ExecuteRunSingleCheck(workDb, null, showPalette: false);
                AssertTrue(issues != null && issues.Count > 0, "改造后的上版数据.dwg 应检出属性块模式问题");

                // 1. 验证 2.10 多候选空间歧义管线 pipe1：露出“绑定指定属性块 ▸”（>=2候选）与“图面拾取其他属性块绑定...”
                var rowPipe1 = mainVm.Rows.FirstOrDefault(r => r.TargetObjectId == pipe1Id);
                AssertTrue(rowPipe1 != null, "应检出多候选歧义管线 pipe1");
                mainVm.SetSelectedRows(new[] { rowPipe1 }, syncCadSelection: false);
                AssertTrue(mainVm.SubmenuBlockBindVisibility == System.Windows.Visibility.Visible &&
                           mainVm.BlockAttrBindOptions.Count >= 2 &&
                           mainVm.PickBlockAttrMenuVisibility == System.Windows.Visibility.Visible,
                    $"2.10 歧义管线应显示绑定指定属性块二级菜单(>=2项)与拾取菜单，实际 Sub={mainVm.SubmenuBlockBindVisibility}/Count={mainVm.BlockAttrBindOptions.Count}");

                // 显式指定绑定第 2 个候选（clonedBlk1Id）并验证 XData + Resolved + Undo
                mainVm.BindPipeToSpecificBlockAttribute(rowPipe1, clonedBlk1Id, workDb);
                AssertTrue(rowPipe1.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Resolved,
                    "指定绑定第 2 候选属性块后 pipe1 应归档至 Resolved");
                using (Transaction tr = workDb.TransactionManager.StartTransaction())
                {
                    var pEnt = (Entity)tr.GetObject(pipe1Id, OpenMode.ForRead);
                    string linkedH = process_pipeline.Geometry.PipeSpatialMatcher.ReadLinkedHandleFromXData(pEnt);
                    AssertTrue(string.Equals(linkedH, clonedBlk1Id.Handle.ToString(), StringComparison.OrdinalIgnoreCase),
                        $"pipe1 应写入 PIPE_CHECK_LINK 指向第 2 候选 [{clonedBlk1Id.Handle}]，实际='{linkedH}'");
                    tr.Commit();
                }

                mainVm.ExecuteUndo();
                AssertTrue(rowPipe1.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Pending,
                    $"Undo 指定绑定属性块后 pipe1 应恢复 Pending，实际={rowPipe1.SourceIssue.Status}");

                // 2. 验证 2.11 无配对属性块管线 isolatedPipeId：露出“图面拾取属性块绑定...”，绑定后 Resolved + Undo 恢复
                var rowPipe2 = mainVm.Rows.FirstOrDefault(r => r.TargetObjectId == isolatedPipeId);
                AssertTrue(rowPipe2 != null, "应检出无配对属性块管线 isolatedPipeId");
                mainVm.SetSelectedRows(new[] { rowPipe2 }, syncCadSelection: false);
                AssertTrue(mainVm.PickBlockAttrMenuVisibility == System.Windows.Visibility.Visible &&
                           mainVm.PickBlockAttrMenuHeader == "图面拾取属性块绑定...",
                    $"2.11 无配对管线应显示拾取属性块绑定菜单，实际={mainVm.PickBlockAttrMenuVisibility}/'{mainVm.PickBlockAttrMenuHeader}'");

                mainVm.BindPipeToSpecificBlockAttribute(rowPipe2, blk2OrigId, workDb);
                AssertTrue(rowPipe2.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Resolved,
                    "图面拾取绑定属性块后 pipe2 应归档至 Resolved");
                mainVm.ExecuteUndo();
                AssertTrue(rowPipe2.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Pending,
                    "Undo 后 pipe2 应恢复 Pending");

                // 3. 验证 2.11 孤立属性块（clonedBlk1Id 或 blk1OrigId 中未被认领的孤立块）：删除/Undo + 反绑最近管线/Undo
                var rowOrphanBlk = mainVm.Rows.FirstOrDefault(r =>
                    (r.TargetObjectId == clonedBlk1Id || r.TargetObjectId == blk1OrigId) &&
                    r.SourceIssue.RulePayload is process_pipeline.Geometry.PipeAttachmentMatchItem pm &&
                    pm.Status == process_pipeline.Geometry.SpatialMatchStatus.OrphanAttachment);
                AssertTrue(rowOrphanBlk != null, "应检出孤立属性块行");
                ObjectId orphanBlkId = rowOrphanBlk.TargetObjectId;

                mainVm.SetSelectedRows(new[] { rowOrphanBlk }, syncCadSelection: false);
                AssertTrue(mainVm.EraseOrphanBlockAttrsVisibility == System.Windows.Visibility.Visible &&
                           mainVm.EraseOrphanBlockAttrsHeader == "删除该多余属性块" &&
                           mainVm.BindOrphanBlockToNearestPipeVisibility == System.Windows.Visibility.Visible &&
                           mainVm.PickPipeForOrphanBlockVisibility == System.Windows.Visibility.Visible,
                    $"2.11 孤立属性块应露出删除/绑定最近管线/拾取管线菜单，实际 Erase={mainVm.EraseOrphanBlockAttrsVisibility}, Nearest={mainVm.BindOrphanBlockToNearestPipeVisibility}");

                // 测试删除孤立属性块 + Undo
                mainVm.EraseSelectedOrphanBlockAttrs(workDb);
                AssertTrue(orphanBlkId.IsErased && rowOrphanBlk.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Resolved,
                    "删除孤立属性块后图元应擦除且行转 Resolved");
                mainVm.ExecuteUndo();
                AssertTrue(!orphanBlkId.IsErased && rowOrphanBlk.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Pending,
                    "Undo 删除孤立属性块后图元应恢复且行回 Pending");

                // 测试反向绑定孤立属性块至最近管线 + Undo
                AssertTrue(mainVm.TryGetSingleOrphanBlockNearestPipe(out _, out _, out ObjectId nearestPipeForBlk, out _, out _),
                    "应解析到孤立属性块的最近管线");
                mainVm.BindOrphanBlockToPipe(orphanBlkId, nearestPipeForBlk, rowOrphanBlk, workDb);
                AssertTrue(rowOrphanBlk.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Resolved,
                    "孤立属性块反向绑定至最近管线后应转 Resolved");
                mainVm.ExecuteUndo();
                AssertTrue(rowOrphanBlk.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Pending,
                    "Undo 孤立属性块反绑后应回 Pending");

                DocumentSessionManager.RemoveSession(workDb);
            }
        }

        private static void TestChkQualSyncLengthDriftAndWsBlockLenWithUndoRedo()
        {
            string newDwgPath = ResolveDataFilePath("新版数据.dwg");
            string prevDwgPath = ResolveDataFilePath("上版数据.dwg");
            string surveyDwgPath = ResolveDataFilePath("勘测管.dwg");

            using (var workDb = new Database(false, true))
            {
                workDb.ReadDwgFile(newDwgPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                workDb.CloseInput(true);

                var session = DocumentSessionManager.GetOrCreateSession(workDb);
                session.ClearAll();

                var wsProfile = CadConfig.Maintenance.GetSpecialtyProfile("WS");
                session.DatasetContext.PreviousDataSource = new process_pipeline.Core.DataSource.DataSourceDescriptor
                {
                    Kind = process_pipeline.Core.DataSource.DataSourceKind.ExternalDwgFile,
                    FilePath = prevDwgPath,
                    PipeLayers = new List<string>(wsProfile.PreviousPipeLayers),
                    AttachmentLayers = new List<string> { wsProfile.AttributeLayer }
                };
                session.DatasetContext.SurveyDataSource = new process_pipeline.Core.DataSource.DataSourceDescriptor
                {
                    Kind = process_pipeline.Core.DataSource.DataSourceKind.ExternalDwgFile,
                    FilePath = surveyDwgPath,
                    PipeLayers = new List<string> { "勘测管" }
                };

                var mainVm = new MainCheckWindowViewModel();
                var maintOpt = mainVm.AvailableSingleRules.First(r => r.RuleId == process_pipeline.Commands.MaintainPipeService.DefaultRuleId);
                mainVm.SelectedSingleRule = maintOpt;
                var maintItems = mainVm.ExecuteRunSingleCheck(workDb, null, showPalette: false);
                AssertTrue(maintItems != null && maintItems.Count > 0, "CHKRULE 应产出核查项");

                // 找一条 CASE-02（仅操作主图 A.dwg：移入需新增图层并新建带 LEN 的 ws 属性块，不写盘 B.dwg）执行入库
                var case02Row = mainVm.Rows.FirstOrDefault(r =>
                    r.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.ToRecheck &&
                    r.SourceIssue.RulePayload is process_pipeline.Core.Maintenance.MaintenanceIssuePayload mp &&
                    string.Equals(mp.ResolveSelectedCandidate()?.CaseId, "CASE-02", StringComparison.OrdinalIgnoreCase));
                AssertTrue(case02Row != null, "样图应存在 CASE-02 待复核管线");

                mainVm.SetSelectedRows(new[] { case02Row }, syncCadSelection: false);
                var receipts = mainVm.ExecuteSelectedMaintenanceCases(workDb);
                AssertTrue(receipts != null && receipts.Count == 1 && receipts[0].Succeeded && !receipts[0].CreatedPlanABlockId.IsNull,
                    "CASE-02 执行入库应成功并新建关联 ws 属性块");

                ObjectId pipeId = receipts[0].PlanAPipeId;
                ObjectId wsBlockId = receipts[0].CreatedPlanABlockId;
                string pipeHandle = receipts[0].PlanAHandle;
                double origLen = receipts[0].PlanALengthAfter;

                // 人为将已入库管线末端拉长 +15m 制造 CHKQUAL 5.3 长度漂移
                double stretchedLen;
                using (Transaction tr = workDb.TransactionManager.StartTransaction())
                {
                    var cv = (Curve)tr.GetObject(pipeId, OpenMode.ForWrite);
                    if (cv is Polyline pl)
                    {
                        int lastIdx = pl.NumberOfVertices - 1;
                        Point2d pPrev = pl.GetPoint2dAt(Math.Max(0, lastIdx - 1));
                        Point2d pLast = pl.GetPoint2dAt(lastIdx);
                        Vector2d dir = (pLast - pPrev).Length > 1e-4 ? (pLast - pPrev).GetNormal() : new Vector2d(1, 0);
                        pl.SetPointAt(lastIdx, pLast + dir * 15.0);
                    }
                    else if (cv is Line ln)
                    {
                        Vector3d dir = (ln.EndPoint - ln.StartPoint).Length > 1e-4 ? (ln.EndPoint - ln.StartPoint).GetNormal() : Vector3d.XAxis;
                        ln.EndPoint = ln.EndPoint + dir * 15.0;
                    }
                    stretchedLen = Math.Abs(cv.GetDistanceAtParameter(cv.EndParam) - cv.GetDistanceAtParameter(cv.StartParam));
                    tr.Commit();
                }
                AssertTrue(Math.Abs(stretchedLen - origLen) > 10.0, $"拉长后管线长度应显著增加，orig={origLen:F2}, stretched={stretchedLen:F2}");

                // 运行 CHKQUAL 检出 5.3 LEN_DRIFT 行
                var qualOpt = mainVm.AvailableSingleRules.First(r => r.RuleId == process_pipeline.Commands.QualityCheckService.DefaultRuleId);
                mainVm.SelectedSingleRule = qualOpt;
                var qualItems = mainVm.ExecuteRunSingleCheck(workDb, null, showPalette: false);
                var driftIssue = qualItems.FirstOrDefault(i =>
                    i.TargetObjectId == pipeId &&
                    i.IssueId.EndsWith(":LEN_DRIFT", StringComparison.OrdinalIgnoreCase));
                AssertTrue(driftIssue != null, $"CHKQUAL 应检出 [{pipeHandle}] 的 5.3 LEN_DRIFT 问题");
                AssertTrue(driftIssue.GetEffectiveSolution().Contains("同步更新 ws 属性块管长"),
                    $"5.3 悬停解决方案应包含同步更新指引，实际='{driftIssue.GetEffectiveSolution()}'");

                var qualNode = mainVm.TreeNodes
                    .SelectMany(n => new[] { n }.Concat(n.Children ?? Enumerable.Empty<TreeNodeVm>()))
                    .FirstOrDefault(n => n != null && n.Name != null && n.Name.Contains("成果质量核验"));
                if (qualNode != null)
                {
                    mainVm.SelectedTreeNode = qualNode;
                }

                var driftRow = mainVm.Rows.First(r => r.SourceIssue.IssueId == driftIssue.IssueId);
                mainVm.SetSelectedRows(new[] { driftRow }, syncCadSelection: false);
                AssertTrue(mainVm.SyncQualityLengthMenuVisibility == System.Windows.Visibility.Visible &&
                           mainVm.SyncQualityLengthMenuHeader == "同步更新 ws 属性块管长 (LEN)" &&
                           mainVm.ReversePipeMenuVisibility == System.Windows.Visibility.Collapsed,
                    $"选中 5.3 行应露出同步更新菜单且不误露翻转菜单，实际 Sync={mainVm.SyncQualityLengthMenuVisibility}/'{mainVm.SyncQualityLengthMenuHeader}'");

                // 执行一键同步更新 ws 属性块 LEN 与入库基准
                mainVm.SyncSelectedQualityPipeLengths(workDb);

                AssertTrue(driftRow.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Resolved,
                    "同步更新管长后 5.3 行应归档至 Resolved");

                string expectedLenStr = stretchedLen.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
                using (Transaction tr = workDb.TransactionManager.StartTransaction())
                {
                    var br = (BlockReference)tr.GetObject(wsBlockId, OpenMode.ForRead);
                    string actualBlockLen = null;
                    foreach (ObjectId attId in br.AttributeCollection)
                    {
                        if (tr.GetObject(attId, OpenMode.ForRead) is AttributeReference ar &&
                            string.Equals(ar.Tag?.Trim(), "LEN", StringComparison.OrdinalIgnoreCase))
                        {
                            actualBlockLen = ar.TextString?.Trim();
                            break;
                        }
                    }
                    AssertTrue(actualBlockLen == expectedLenStr,
                        $"同步后 ws 属性块 LEN 应为 '{expectedLenStr}'，实际='{actualBlockLen}'");

                    var pipeEnt = (Entity)tr.GetObject(pipeId, OpenMode.ForRead);
                    var roleRec = process_pipeline.Core.Maintenance.SourceRoleRegistry.ReadRoleFromXData(pipeEnt);
                    AssertTrue(roleRec != null && roleRec.CommittedLengthMeters.HasValue &&
                               Math.Abs(roleRec.CommittedLengthMeters.Value - stretchedLen) < 0.01,
                        $"同步后 PIPE_MAINT_ROLE.CommittedLengthMeters 应更新为 {stretchedLen:F2}，实际={roleRec?.CommittedLengthMeters}");
                    tr.Commit();
                }

                // 重跑 CHKQUAL 验证该管线 LEN_DRIFT 已彻底消除
                var qualChecker = new process_pipeline.Core.Maintenance.MaintenanceQualityChecker();
                var reReport = qualChecker.VerifyOutcomesWithIssues(workDb, session);
                AssertTrue(!reReport.StructuredIssues.Any(i =>
                    i.TargetObjectId == pipeId && i.IssueId.EndsWith(":LEN_DRIFT", StringComparison.OrdinalIgnoreCase)),
                    "同步更新后重跑 CHKQUAL，该管线不得再报 LEN_DRIFT");

                // Undo 撤销 -> ws 块 LEN、PIPE_MAINT_ROLE 基准、行状态全量还原，重跑 CHKQUAL 复现 LEN_DRIFT
                mainVm.ExecuteUndo();
                AssertTrue(driftRow.SourceIssue.Status == process_pipeline.Models.IssueReviewStatus.Pending,
                    $"Undo 后 5.3 行应恢复 Pending，实际={driftRow.SourceIssue.Status}");
                var afterUndoReport = qualChecker.VerifyOutcomesWithIssues(workDb, session);
                AssertTrue(afterUndoReport.StructuredIssues.Any(i =>
                    i.TargetObjectId == pipeId && i.IssueId.EndsWith(":LEN_DRIFT", StringComparison.OrdinalIgnoreCase)),
                    "Undo 后重跑 CHKQUAL 应重新检出该管线 LEN_DRIFT");

                DocumentSessionManager.RemoveSession(workDb);
            }
        }

        private static string ResolveDataFilePath(string fileName)
        {
            string baseDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? AppDomain.CurrentDomain.BaseDirectory;
            string current = baseDir;
            for (int i = 0; i < 6 && !string.IsNullOrEmpty(current); i++)
            {
                string candidate = Path.Combine(current, "Data", fileName);
                if (File.Exists(candidate))
                    return candidate;
                current = Directory.GetParent(current)?.FullName;
            }
            return Path.Combine(@"d:\Codes\Tools\process_pipeline\Data", fileName);
        }

        private static void AssertTrue(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }
    }
}
