using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Runtime;
using NLog;
using process_pipeline.Commands;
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
            RunCase("12.5-01 CAD 图纸 ws 块双层四色 ACI 着色（块级聚合+19字段级）及 ByBlock 适配校验", TestDualLayerFourColorCadBlockColoring);
            RunCase("12.5-02 扩展数据 PIPE_ATTR_STATE 持久化与关图重开四色状态还原校验", TestXDataStatePersistenceAcrossSaveReopen);
            RunCase("12.6-01 交付前一键恢复 ws 块标准随层色（ByLayer）及 Undo/Redo 恢复高亮色校验", TestResetBlockColorsToByLayerAndUndoRedo);
            RunCase("12.7-01 前置核查全量汇总引擎（1:1自动匹配+上版继承+缺项待核查）真实样图校验", TestFullCheckDrivenAggregationOnRealDrawings);
            RunCase("12.7-02 刷新保护用户手填字段不被覆盖及恢复自动匹配值校验", TestManualEditPreservationAndResetToAuto);
            RunCase("12.8-01 核查窗口修复标注后跨窗口会话事件实时联动及手填保护校验", TestCrossWindowRealTimeSyncOnAnnotationLink);
            RunCase("12.8-02 主核查窗口与侧边属性面板双控件 WPF STA 实例化冒烟校验", TestDualWindowWpfStaSmoke);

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
                    AssertTrue(vm.TreeNodes[0].Children.Count == 1 && vm.TreeNodes[1].Children.Count == 1 && vm.TreeNodes[2].Children.Count == 0,
                        "三态树分组计数与预期不符");
                    AssertTrue(vm.CurrentAttributeRows.Count == 19,
                        $"默认选中首条管线后右侧属性行数预期 19，实际 {vm.CurrentAttributeRows.Count}");

                    // 按图层筛选
                    vm.SelectedLayerFilter = "3-污水管-2025新建";
                    AssertTrue(vm.TreeNodes[0].Children.Count == 0 && vm.TreeNodes[1].Children.Count == 1,
                        "按图层筛选后三态树未精确过滤");
                    AssertTrue(vm.SelectedTreeNode?.Record?.PipeHandle == "102",
                        "按图层筛选后应自动选中筛选结果中的 102");

                    // 关键字搜索
                    vm.SelectedLayerFilter = PipeAttributeWindowViewModel.AllLayersOption;
                    vm.SearchKeyword = "105";
                    AssertTrue(vm.TreeNodes[0].Children.Count == 1 && vm.TreeNodes[1].Children.Count == 0,
                        "关键字搜索 '105' 后过滤结果不符");

                    // 清除搜索
                    vm.ClearSearchCommand.Execute(null);
                    AssertTrue(string.IsNullOrEmpty(vm.SearchKeyword), "清除搜索命令未清空关键字");
                    AssertTrue(vm.TreeNodes[0].Children.Count == 1 && vm.TreeNodes[1].Children.Count == 1,
                        "清除搜索后未恢复全量节点");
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

                    // 模拟用户点击节点 106 -> 应触发 zoom = true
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
            var vm = new PipeAttributeWindowViewModel();
            vm.LoadSnapshot(CreateThreePipeTestSnapshot());

            var leaves = vm.TreeNodes[1].Children;
            AssertTrue(leaves.Count == 3, "待更新组应包含 3 条管线");

            // 单选 101
            vm.HandleTreeNodeClick(leaves[0], ctrlPressed: false, shiftPressed: false, userInitiated: false);
            AssertTrue(vm.SelectedPipeNodes.Count == 1 && vm.SelectedPipeNodes[0].Record.PipeHandle == "101", "单选应仅选中 101");

            // Ctrl 加选 103
            vm.HandleTreeNodeClick(leaves[2], ctrlPressed: true, shiftPressed: false, userInitiated: false);
            AssertTrue(vm.SelectedPipeNodes.Count == 2 && leaves[0].IsMultiSelected && leaves[2].IsMultiSelected && !leaves[1].IsMultiSelected,
                "Ctrl 加选后应同时选中 101 与 103");

            // Shift 从 101 到 103 范围全选
            vm.HandleTreeNodeClick(leaves[0], ctrlPressed: false, shiftPressed: false, userInitiated: false);
            vm.HandleTreeNodeClick(leaves[2], ctrlPressed: false, shiftPressed: true, userInitiated: false);
            AssertTrue(vm.SelectedPipeNodes.Count == 3 && leaves.All(l => l.IsMultiSelected),
                "Shift 范围选应选中全部 3 条管线");
        }

        private static void TestMultiSelectBatchEditAndEnumSuggestions()
        {
            var vm = new PipeAttributeWindowViewModel();
            vm.LoadSnapshot(CreateThreePipeTestSnapshot());

            var leaves = vm.TreeNodes[1].Children;
            // 多选 101 (WIDTH=400, TYPE=HDPE) 和 102 (WIDTH=600, TYPE=HDPE)
            vm.HandleTreeNodeClick(leaves[0], ctrlPressed: false, shiftPressed: false, userInitiated: false);
            vm.HandleTreeNodeClick(leaves[1], ctrlPressed: true, shiftPressed: false, userInitiated: false);

            var widthRow = vm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "WIDTH", StringComparison.OrdinalIgnoreCase));
            var typeRow = vm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "TYPE", StringComparison.OrdinalIgnoreCase));
            var ghztRow = vm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "GHZT", StringComparison.OrdinalIgnoreCase));

            AssertTrue(widthRow.IsMultipleValues && widthRow.DisplayValue == PipeAttrFieldRowVm.MultipleValuesPlaceholder,
                "不同管径多选时应显示 <多种>");
            AssertTrue(!typeRow.IsMultipleValues && typeRow.DisplayValue == "HDPE",
                "相同管材多选时应直接显示公共值 HDPE");
            AssertTrue(ghztRow.HasEnumSuggestions && ghztRow.EnumSuggestions.Contains("规划新建"),
                "GHZT 应提供标准枚举下拉候选");
            ghztRow.SelectedEnumOption = "规划改建";
            AssertTrue(leaves[0].Record.GetField("GHZT").Value == "规划改建" && leaves[1].Record.GetField("GHZT").Value == "规划改建",
                "下拉单击选定 SelectedEnumOption 后应立即填入并同步到选中管线");

            // 批量赋值 WIDTH=500 -> 101 与 102 同步更新为 500，且标记为手工修改
            widthRow.EditValue = "500";
            AssertTrue(leaves[0].Record.GetField("WIDTH").Value == "500" && leaves[1].Record.GetField("WIDTH").Value == "500",
                "批量赋值后 101 与 102 的 WIDTH 均应更新为 500");
            AssertTrue(leaves[0].Record.GetField("WIDTH").IsManuallyEdited && leaves[1].Record.GetField("WIDTH").IsManuallyEdited,
                "批量赋值后应标记 IsManuallyEdited=true");
            AssertTrue(leaves[2].Record.GetField("WIDTH").Value == "800",
                "未选中的 103 不应被批量修改影响");
        }

        private static void TestDualModeCopyFormatting()
        {
            var vm = new PipeAttributeWindowViewModel();
            vm.LoadSnapshot(CreateThreePipeTestSnapshot());

            var widthRow = vm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "WIDTH", StringComparison.OrdinalIgnoreCase));
            var typeRow = vm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "TYPE", StringComparison.OrdinalIgnoreCase));

            string valsText = PipeAttributeCopyHelper.FormatValues(new[] { widthRow, typeRow });
            AssertTrue(valsText == $"400{Environment.NewLine}HDPE", $"仅复制属性值格式异常: '{valsText}'");

            string rowsText = PipeAttributeCopyHelper.FormatRows(new[] { widthRow, typeRow });
            AssertTrue(rowsText == $"管径 (WIDTH)\t400{Environment.NewLine}管材 (TYPE)\tHDPE",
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

                // 严格校验管线原图层未被改动
                string layerAfter = ReadEntityLayerFromDb(workDb, targetRec.PipeId);
                AssertTrue(string.Equals(originalLayer, layerAfter, StringComparison.OrdinalIgnoreCase),
                    $"建块不应修改管线图层：原 [{originalLayer}]，现 [{layerAfter}]");

                // 校验 19 个 AttributeReference 存在
                var attrs = ReadWsBlockAttributesFromDb(workDb, targetRec.BlockId);
                AssertTrue(attrs.Count == 19, $"新建 ws 块属性数预期 19，实际 {attrs.Count}");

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

                // 手工配置 4 种字段状态混合场景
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
                    AssertTrue(PipeAttributeVisualPalette.GetStateDisplayName(PipeAttributeFieldState.Inherited) == "继承上版数据",
                        "继承状态中文文案应为'继承上版数据'");
                    AssertTrue(PipeAttributeVisualPalette.GetStateDisplayName(PipeAttributeFieldState.AutoMatched) == "自动识别待核查",
                        "自动识别状态中文文案应为'自动识别待核查'");
                    AssertTrue(attColorByTag["WIDTH"] == PipeAttributeColorCodec.AciMissing, $"WIDTH 应为 ACI 1，实际 {attColorByTag["WIDTH"]}");
                    AssertTrue(attColorByTag["PD"] == PipeAttributeColorCodec.AciDefaultPending, $"PD 应为 ACI 30，实际 {attColorByTag["PD"]}");
                    AssertTrue(attColorByTag["LEN"] == PipeAttributeColorCodec.AciAutoMatched, $"LEN 应为 ACI 2，实际 {attColorByTag["LEN"]}");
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

                // 消除缺项 -> 整块应降级为橙 ACI 30；消除默认项 -> 黄 ACI 2；全部继承 -> 灰 ACI 8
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
                    AssertTrue(reloadedRec.GetField("TYPE").State == PipeAttributeFieldState.Inherited,
                        $"重开图纸后 TYPE 状态应保留为 Inherited，实际为 {reloadedRec.GetField("TYPE").State}");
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
                var targetNode = vm.TreeNodes[1].Children.First();
                string handle = targetNode.Record.PipeHandle;
                string autoTypeBefore = targetNode.Record.GetField("TYPE").OriginalAutoValue;

                vm.HandleTreeNodeClick(targetNode, ctrlPressed: false, shiftPressed: false, userInitiated: false);
                var typeRow = vm.CurrentAttributeRows.First(r => string.Equals(r.Tag, "TYPE", StringComparison.OrdinalIgnoreCase));
                typeRow.EditValue = "球墨铸铁";

                // 模拟外部刷新
                vm.RefreshCurrentDatabase();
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
                    AssertTrue(rec105After.GetField("TYPE").Value == "HDPE" && rec105After.GetField("TYPE").IsManuallyEdited,
                        "跨窗口联动刷新不应覆盖用户手工填写的 TYPE='HDPE'");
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
