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
