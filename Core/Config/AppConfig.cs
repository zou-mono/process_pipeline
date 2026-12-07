using System;
using System.Collections.Generic;
using System.Linq;

namespace process_pipeline.Core.Config
{
    /// <summary>
    /// 管线核查插件全局强类型分层配置模型（对应外部 Config.json）。
    /// 所有属性均提供标准默认值，确保即使外部配置文件缺失部分字段也能安全回退。
    /// </summary>
    public class AppConfig
    {
        /// <summary>
        /// 通用系统参数配置。
        /// </summary>
        public GeneralSettings General { get; set; } = new GeneralSettings();

        /// <summary>
        /// 各核查与工具命令的进度条/面板任务显示名称（替代原 Properties.Settings）。
        /// </summary>
        public TaskNameSettings TaskNames { get; set; } = new TaskNameSettings();

        /// <summary>
        /// 规划数据（本轮待核查维护的目标数据）图层、颜色优先级与标注图层配置。
        /// </summary>
        public PlanningDataSettings PlanningData { get; set; } = new PlanningDataSettings();

        /// <summary>
        /// 上版数据（上一轮成果参考数据，支持核查过程中编辑）图层与属性字段配置。
        /// </summary>
        public PreviousDataSettings PreviousData { get; set; } = new PreviousDataSettings();

        /// <summary>
        /// 勘测数据（实测现状管网只读基准数据）图层与属性字段配置。
        /// </summary>
        public SurveyDataSettings SurveyData { get; set; } = new SurveyDataSettings();

        /// <summary>
        /// 核心几何与核查算法阈值参数配置。
        /// </summary>
        public AlgorithmSettings Algorithms { get; set; } = new AlgorithmSettings();

        /// <summary>
        /// 多数据源核查路径记忆与自动嗅探策略配置。
        /// </summary>
        public DataSourceMemorySettings DataSources { get; set; } = new DataSourceMemorySettings();

        /// <summary>
        /// 市政管线“一张图”年度动态维护业务规则与多专业图层/字段模板配置（Stage 8 Commit 8.2）。
        /// </summary>
        public MaintenanceRuleSettings Maintenance { get; set; } = new MaintenanceRuleSettings();

        /// <summary>
        /// 主核查窗口界面偏好配置（如右侧 DataGrid 列显示记忆）。
        /// </summary>
        public UiSettings Ui { get; set; } = new UiSettings();

        /// <summary>
        /// 创建一份完整的标准默认配置实例。
        /// </summary>
        public static AppConfig CreateDefault()
        {
            return new AppConfig();
        }
    }

    /// <summary>
    /// 通用系统参数配置。
    /// </summary>
    public class GeneralSettings
    {
        /// <summary>
        /// 标准成果 DWG 导出自动切换至后台独立进程异步导出的默认管线数量阈值。
        /// </summary>
        public const int DefaultBackgroundExportPipeThreshold = 2000;

        /// <summary>
        /// 选中实体时 CAD 夹点显示数量上限（对应系统变量 GRIPOBJLIMIT）。
        /// </summary>
        public short GripLimit { get; set; } = 500;

        /// <summary>
        /// 跨图纸预核查时，平面坐标范围（Extents3d）最小重叠比例阈值（0~1）。
        /// </summary>
        public double MinExtentOverlapRatio { get; set; } = 0.05;

        /// <summary>
        /// 标准成果 DWG 导出自动切换至后台独立进程（accoreconsole.exe）异步导出的管线数量阈值（默认 2000 条；超过该数量改用后台进程避免主界面卡顿，设为 1 可始终后台导出，非正数回退默认 2000）。
        /// </summary>
        public int BackgroundExportPipeThreshold { get; set; } = DefaultBackgroundExportPipeThreshold;

        /// <summary>
        /// GIS Shapefile 导出可选坐标系定义（WKT 字符串或本地 .prj 文件路径；默认留空不生成 .prj，保持平面原坐标与既有 GIS 数据一致）。
        /// </summary>
        public string ShapefilePrjWkt { get; set; } = string.Empty;

        /// <summary>
        /// 获取经合法性校验后的后台异步导出管线数量阈值（非正数回退默认 2000）。
        /// </summary>
        public int GetEffectiveBackgroundExportPipeThreshold()
        {
            return BackgroundExportPipeThreshold > 0
                ? BackgroundExportPipeThreshold
                : DefaultBackgroundExportPipeThreshold;
        }
    }

    /// <summary>
    /// 界面交互偏好配置（持久化至 Config.json 的 Ui 节点）。
    /// </summary>
    public class UiSettings
    {
        /// <summary>
        /// 管线属性编辑面板左侧树默认单批渐进加载条数。
        /// </summary>
        public const int DefaultPipeAttributeTreePageSize = 100;

        /// <summary>
        /// 管线属性编辑面板左侧树单批渐进加载最小允许条数。
        /// </summary>
        public const int MinPipeAttributeTreePageSize = 10;

        /// <summary>
        /// 管线属性编辑面板左侧树单批渐进加载最大允许条数。
        /// </summary>
        public const int MaxPipeAttributeTreePageSize = 2000;

        /// <summary>
        /// 默认隐藏的 DataGrid 列标识（首次使用或点击“恢复默认列”时生效：隐藏核查类型与位置坐标，默认展示编号/状态/数据源/图层/问题描述）。
        /// </summary>
        public static readonly string[] DefaultHiddenGridColumns = { "RuleName", "Location" };

        /// <summary>
        /// 当前隐藏的 DataGrid 列标识列表（允许值：Id / RuleName / Status / DataSource / Layer / Location / Remark；空列表表示显示全部列）。
        /// </summary>
        public List<string> HiddenGridColumns { get; set; } = new List<string>(DefaultHiddenGridColumns);

        /// <summary>
        /// 管线属性编辑面板（PIPEATTR）左侧管线树单批渐进加载条数（默认 100，可按电脑性能调整为 50、200 等，范围 10~2000）。
        /// </summary>
        public int PipeAttributeTreePageSize { get; set; } = DefaultPipeAttributeTreePageSize;

        /// <summary>
        /// 获取经范围约束后的有效单批加载条数（非正数回退默认 100，允许范围 10~2000）。
        /// </summary>
        public int GetEffectivePipeAttributeTreePageSize()
        {
            if (PipeAttributeTreePageSize <= 0)
                return DefaultPipeAttributeTreePageSize;
            if (PipeAttributeTreePageSize < MinPipeAttributeTreePageSize)
                return MinPipeAttributeTreePageSize;
            if (PipeAttributeTreePageSize > MaxPipeAttributeTreePageSize)
                return MaxPipeAttributeTreePageSize;
            return PipeAttributeTreePageSize;
        }
    }

    /// <summary>
    /// 各任务的中文显示名称配置（彻底替代原 app.config 中的 Properties.Settings）。
    /// </summary>
    public class TaskNameSettings
    {
        public string FlowArrow { get; set; } = "流向箭头核查";
        public string ReversePolyline { get; set; } = "反转管线方向";
        public string CheckPipe { get; set; } = "一键基础核查";
        public string CheckPlan { get; set; } = "新版数据核查";
        public string MatchGroup { get; set; } = "图属标注核查";
        public string MatchPipe { get; set; } = "勘测管径核查";
        public string CompareSegment { get; set; } = "上版数据核查";
        public string MaintainPipe { get; set; } = "业务规则核查";
        public string CheckQuality { get; set; } = "成果质量核验";
        public string SelectByHandle { get; set; } = "按 ID 定位选择";
    }

    /// <summary>
    /// 规划数据单类管线的颜色与图层映射规则。
    /// 业务规则：颜色优先级高于图层名；若颜色与图层名规则不一致，列入待核查异常项。
    /// </summary>
    public class PlanPipeCategoryRule
    {
        /// <summary>
        /// 类别唯一标识（如 PlanNew / Existing / PlanExpand）。
        /// </summary>
        public string CategoryId { get; set; }

        /// <summary>
        /// 类别中文名称（如 规划新建管 / 现状管 / 规划改扩建管）。
        /// </summary>
        public string CategoryName { get; set; }

        /// <summary>
        /// 标准 CAD 颜色索引值（ACI：1=红，5=蓝，6=洋红）。
        /// </summary>
        public short ColorAci { get; set; }

        /// <summary>
        /// 标准 RGB 颜色文本（如 "255,0,0"）。
        /// </summary>
        public string ColorRgb { get; set; }

        /// <summary>
        /// 该类别允许的标准管线图层名称列表。
        /// </summary>
        public List<string> PipeLayers { get; set; } = new List<string>();

        /// <summary>
        /// 该类别关联的管径/规格文字标注图层名称列表。
        /// </summary>
        public List<string> TextLayers { get; set; } = new List<string>();
    }

    /// <summary>
    /// 规划数据图层与分类规则配置。
    /// </summary>
    public class PlanningDataSettings
    {
        /// <summary>
        /// 三类规划管线（规划新建管、现状管、规划改扩建管）的颜色与图层规则列表。
        /// </summary>
        public List<PlanPipeCategoryRule> Categories { get; set; } = new List<PlanPipeCategoryRule>
        {
            new PlanPipeCategoryRule
            {
                CategoryId = "PlanNew",
                CategoryName = "规划新建管",
                ColorAci = 1,
                ColorRgb = "255,0,0",
                PipeLayers = new List<string> { "3-污水管-2025新建", "3-污水压力管-规划新建" },
                TextLayers = new List<string> { "2-管线名称-2025" }
            },
            new PlanPipeCategoryRule
            {
                CategoryId = "Existing",
                CategoryName = "现状管",
                ColorAci = 5,
                ColorRgb = "0,0,255",
                PipeLayers = new List<string> { "3-污水管-现状", "3-污水压力管-现状" },
                TextLayers = new List<string> { "2-管线规格-现状" }
            },
            new PlanPipeCategoryRule
            {
                CategoryId = "PlanExpand",
                CategoryName = "规划改扩建管",
                ColorAci = 6,
                ColorRgb = "255,0,255",
                PipeLayers = new List<string> { "3-污水管-规划扩建" },
                TextLayers = new List<string> { "3-标注-管线标注-规划扩建" }
            }
        };

        /// <summary>
        /// 流向箭头所在的图层名称列表。
        /// </summary>
        public List<string> ArrowLayers { get; set; } = new List<string>
        {
            "3-标注-流向",
            "污水-流向"
        };

        /// <summary>
        /// 汇总获取所有标准规划管线图层集合（忽略大小写）。
        /// </summary>
        public HashSet<string> GetAllPipeLayers()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Categories != null)
            {
                foreach (var cat in Categories)
                {
                    if (cat?.PipeLayers == null) continue;
                    foreach (string layer in cat.PipeLayers)
                    {
                        if (!string.IsNullOrWhiteSpace(layer))
                            set.Add(layer.Trim());
                    }
                }
            }
            return set;
        }

        /// <summary>
        /// 汇总获取所有规划管径文字标注图层集合（忽略大小写）。
        /// </summary>
        public HashSet<string> GetAllTextLayers()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Categories != null)
            {
                foreach (var cat in Categories)
                {
                    if (cat?.TextLayers == null) continue;
                    foreach (string layer in cat.TextLayers)
                    {
                        if (!string.IsNullOrWhiteSpace(layer))
                            set.Add(layer.Trim());
                    }
                }
            }
            return set;
        }

        /// <summary>
        /// 获取流向箭头图层集合（忽略大小写）。
        /// </summary>
        public HashSet<string> GetArrowLayersSet()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (ArrowLayers != null)
            {
                foreach (string layer in ArrowLayers)
                {
                    if (!string.IsNullOrWhiteSpace(layer))
                        set.Add(layer.Trim());
                }
            }
            return set;
        }
    }

    /// <summary>
    /// 上版数据图层与属性字段配置。
    /// </summary>
    public class PreviousDataSettings
    {
        /// <summary>
        /// 上版数据管线图形图层列表。
        /// </summary>
        public List<string> PipeLayers { get; set; } = new List<string>
        {
            "0污水-待补测现状管",
            "0污水-规划新建",
            "0污水-规划改建",
            "0污水-已核实需新增"
        };

        /// <summary>
        /// 上版数据属性块（ws 块）所在图层列表。
        /// </summary>
        public List<string> AttributeLayers { get; set; } = new List<string>
        {
            "0污水-属性"
        };

        /// <summary>
        /// 上版数据属性块的核心业务字段 Tag 列表（16 项标准字段）。
        /// </summary>
        public List<string> CoreAttributeTags { get; set; } = new List<string>
        {
            "QSBG", "MDBG", "QSMS", "MDMS", "PD", "LEN", "TYPE", "GHZT",
            "WIDTH", "HEITH", "YWIDTH", "YHEITH", "LX", "SJLY", "BZRQ", "BZH"
        };
    }

    /// <summary>
    /// 勘测数据图层与属性字段配置。
    /// </summary>
    public class SurveyDataSettings
    {
        /// <summary>
        /// 勘测数据管线图形图层列表。
        /// </summary>
        public List<string> PipeLayers { get; set; } = new List<string>
        {
            "勘测管"
        };

        /// <summary>
        /// 勘测数据属性块（1 块）所在图层列表。
        /// </summary>
        public List<string> AttributeLayers { get; set; } = new List<string>
        {
            "勘测管"
        };

        /// <summary>
        /// 勘测数据属性块的核心字段 Tag 列表。
        /// </summary>
        public List<string> CoreAttributeTags { get; set; } = new List<string>
        {
            "WIDTH", "HEITH"
        };
    }

    /// <summary>
    /// 各核心算法参数配置。
    /// </summary>
    public class AlgorithmSettings
    {
        /// <summary>
        /// 流向箭头匹配与核查参数。
        /// </summary>
        public ArrowMatchSettings ArrowMatch { get; set; } = new ArrowMatchSettings();

        /// <summary>
        /// 通用空间邻近配对（Group 图属配对 / 文字标注配对）参数。
        /// </summary>
        public SpatialMatchSettings SpatialMatch { get; set; } = new SpatialMatchSettings();

        /// <summary>
        /// 勘测管线拓扑合并（PolylineGraphMerger）参数。
        /// </summary>
        public PipeMergeSettings PipeMerge { get; set; } = new PipeMergeSettings();

        /// <summary>
        /// 跨图管线匹配（MatchPipe）与线段覆盖比较（CompareSegment）参数。
        /// </summary>
        public PipeCompareSettings PipeCompare { get; set; } = new PipeCompareSettings();
    }

    public class ArrowMatchSettings
    {
        /// <summary>
        /// 箭头与管线匹配的最大缓冲搜索距离（图纸单位：米）。
        /// </summary>
        public double MaxBufferDistance { get; set; } = 50.0;

        /// <summary>
        /// 箭头方向与管线走向允许的最大角度偏差（度）。
        /// </summary>
        public double AngleTolerance { get; set; } = 30.0;
    }

    public class SpatialMatchSettings
    {
        /// <summary>
        /// 附属块/文字直接贴合在管线曲线上的常规距离阈值（米）。
        /// </summary>
        public double CurveDistanceTolerance { get; set; } = 2.0;

        /// <summary>
        /// 针对 GIS 导出弯折管线，属性块位于多段线外包框中心（GeometricExtents Center）的匹配容差（米）。
        /// </summary>
        public double ExtentsCenterTolerance { get; set; } = 0.5;

        /// <summary>
        /// 空间邻近搜索的最大外扩半径（米）。
        /// </summary>
        public double MaxSearchDistance { get; set; } = 25.0;

        /// <summary>
        /// 属性块 LEN 字段与多段线实际几何长度校验的容差（米）。
        /// </summary>
        public double LengthTolerance { get; set; } = 1.5;

        /// <summary>
        /// 管线文字标注与管线走向平行校验的角度容差（度）。
        /// </summary>
        public double TextAngleTolerance { get; set; } = 35.0;

        /// <summary>
        /// 属性块中表示“管线长度”的候选字段名（Tag）优先级列表（支持不同图纸模板的字段别名，匹配到首个有效正数即生效）。
        /// </summary>
        public List<string> LengthAttributeAliases { get; set; } = new List<string>
        {
            "LEN", "LENGTH", "PIPE_LEN", "管长", "长度", "CD"
        };

        /// <summary>
        /// 属性块中表示“管径/断面宽度”的候选字段名（Tag）优先级列表。
        /// </summary>
        public List<string> WidthAttributeAliases { get; set; } = new List<string>
        {
            "WIDTH", "DN", "DIAMETER", "管径", "宽度", "GJ"
        };

        /// <summary>
        /// 属性块中表示“断面高度（渠箱高度）”的候选字段名（Tag）优先级列表（兼容 GIS 模板拼写 HEITH 与标准 HEIGHT）。
        /// </summary>
        public List<string> HeightAttributeAliases { get; set; } = new List<string>
        {
            "HEITH", "HEIGHT", "高度", "GD"
        };
    }

    public class PipeMergeSettings
    {
        /// <summary>
        /// 端点拓扑归并容差（米）。
        /// </summary>
        public double NodeTolerance { get; set; } = 0.01;

        /// <summary>
        /// 过滤极短多段线的最小长度阈值（米）。
        /// </summary>
        public double MinPolylineLength { get; set; } = 0.001;

        /// <summary>
        /// 拓扑合并时要求保持一致的属性字段名列表（默认按管径 WIDTH 分组合并）。
        /// </summary>
        public List<string> MergeAttributeNames { get; set; } = new List<string> { "WIDTH" };
    }

    public class PipeCompareSettings
    {
        /// <summary>
        /// CompareSegment 同源线段共线与覆盖容差（米）。
        /// </summary>
        public double SegmentCoverageTolerance { get; set; } = 0.1;

        /// <summary>
        /// 圆弧段（Bulge）折线化离散的最大段长（米）。
        /// </summary>
        public double ArcMaxSegmentLength { get; set; } = 1.0;
    }

    /// <summary>
    /// 跨文档核查数据源历史路径记忆与智能嗅探配置。
    /// </summary>
    public class DataSourceMemorySettings
    {
        /// <summary>
        /// 是否优先嗅探当前激活 DWG 内部的同名上版/勘测图层。
        /// </summary>
        public bool PreferSameDrawingLayers { get; set; } = true;

        /// <summary>
        /// 是否优先嗅探当前 AutoCAD 中已打开的其他 MDI 文档标签页。
        /// </summary>
        public bool PreferOpenMdiDocuments { get; set; } = true;

        /// <summary>
        /// 上一次绑定的【上版数据】外部 DWG 文件完整路径（自动持久化记忆）。
        /// </summary>
        public string LastPreviousDataDwgPath { get; set; } = string.Empty;

        /// <summary>
        /// 上一次绑定的【勘测数据】外部 DWG 文件完整路径（自动持久化记忆）。
        /// </summary>
        public string LastSurveyDataDwgPath { get; set; } = string.Empty;
    }

    /// <summary>
    /// 市政管线“一张图”年度动态维护多专业图层、属性块与状态字典配置（Stage 8 Commit 8.2）。
    /// 摆脱单一专业硬编码，支持按专业代码（ws/gs/ys/zss/dl/tx/rq/gl）解析 0{专业}-* 图层与属性块模板。
    /// </summary>
    public class MaintenanceRuleSettings
    {
        /// <summary>
        /// 当前激活的管线专业代码（默认 "ws" 污水）。
        /// </summary>
        public string ActiveSpecialtyCode { get; set; } = "ws";

        /// <summary>
        /// 管径数值一致性比较容差（毫米，默认 1.0mm）。
        /// </summary>
        public double DiameterToleranceMm { get; set; } = 1.0;

        /// <summary>
        /// 成果验收时四类 A 结果图层总长度与输入 A 原始总长度守恒核验容差（米，默认 0.5m，对应 E007 / T17）。
        /// </summary>
        public double LengthConservationToleranceMeters { get; set; } = 0.5;

        /// <summary>
        /// 挂载上版 B / 勘测 C 覆盖型外部参照（Overlay Xref）时的默认显示褪色度百分比（0~90，默认 50）。
        /// </summary>
        public int OverlayXrefFadePercent { get; set; } = 50;

        /// <summary>
        /// GHZT（规划状态）写入 ws 属性块的标准中文值映射（与上版现状成果模板一致）。
        /// </summary>
        public GhztValueMapping GhztValues { get; set; } = new GhztValueMapping();

        /// <summary>
        /// SJLY（维护操作临时代码）写入 ws 属性块的数字字符映射（1=无调整，2=有调整，3=需新增）。
        /// </summary>
        public SjlyCodeMapping SjlyCodes { get; set; } = new SjlyCodeMapping();

        /// <summary>
        /// 管线属性编辑面板（PIPEATTR）核心必填字段清单：为空或无效时标红警示并归入“待核查”节点（Stage 12 里程碑 12.7）。
        /// </summary>
        public List<string> RequiredAttributeTags { get; set; } = new List<string>
        {
            "WIDTH", "LEN", "GHZT", "SJLY", "LX"
        };

        /// <summary>
        /// 属性块各字段（Tag）在属性编辑面板中的中文显示名称映射（持久化至 Config.json，支持用户自定义名称）。
        /// </summary>
        public Dictionary<string, string> AttributeFieldDisplayNames { get; set; } = CreateDefaultAttributeFieldDisplayNames();

        /// <summary>
        /// 分类枚举型属性字段（TYPE / GHZT / LX / SJLY）的“内部编号 → 中文显示名”字典（持久化至 Config.json）：
        /// 内部数据库与模型存编号，CAD 图面 ws 块显示中文名，属性表单元格与下拉框显示“编号 - 中文名”。
        /// </summary>
        public Dictionary<string, Dictionary<string, string>> AttributeFieldCategories { get; set; } = CreateDefaultAttributeFieldCategories();

        public static Dictionary<string, string> CreateDefaultAttributeFieldDisplayNames()
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["QSDM"] = "起始地面高",
                ["MDDM"] = "终点地面高",
                ["QSBG"] = "起始标高",
                ["MDBG"] = "终点标高",
                ["QSMS"] = "起始埋深",
                ["MDMS"] = "终点埋深",
                ["PD"] = "坡度",
                ["LEN"] = "管线长度",
                ["TYPE"] = "类型",
                ["GHZT"] = "规划状态",
                ["WIDTH"] = "管径（宽度）",
                ["HEITH"] = "高度",
                ["YWIDTH"] = "原管径（宽度）",
                ["YHEITH"] = "原高度",
                ["LX"] = "流向",
                ["SJLY"] = "数据来源",
                ["BZRQ"] = "编制日期",
                ["BZH"] = "备注",
                ["SHAPE_TYPE"] = "图形类型"
            };
        }

        public static Dictionary<string, Dictionary<string, string>> CreateDefaultAttributeFieldCategories()
        {
            return new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["TYPE"] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["1"] = "污水管渠",
                    ["2"] = "污水压力管"
                },
                ["GHZT"] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["1"] = "规划新建",
                    ["2"] = "规划改建",
                    ["3"] = "待补测现状管"
                },
                ["LX"] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["1"] = "自西向东",
                    ["2"] = "自东向西",
                    ["3"] = "自南向北",
                    ["4"] = "自北向南"
                },
                ["SJLY"] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["1"] = "无任何调整",
                    ["2"] = "改属性",
                    ["3"] = "新增入库"
                }
            };
        }

        /// <summary>
        /// 获取当前必填属性字段集合（矩形渠箱自动追加 HEITH）。
        /// </summary>
        public HashSet<string> GetRequiredAttributeTagSet(bool isRectangularBox = false)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (RequiredAttributeTags != null && RequiredAttributeTags.Count > 0)
            {
                foreach (string tag in RequiredAttributeTags)
                {
                    if (!string.IsNullOrWhiteSpace(tag))
                        set.Add(tag.Trim());
                }
            }
            else
            {
                set.Add("WIDTH");
                set.Add("LEN");
                set.Add("GHZT");
                set.Add("SJLY");
                set.Add("LX");
            }

            if (isRectangularBox)
            {
                set.Add("HEITH");
            }

            return set;
        }

        /// <summary>
        /// 八大市政管线专业的图层与属性块名称配置列表。
        /// </summary>
        public List<SpecialtyMaintenanceProfile> Specialties { get; set; } = CreateDefaultSpecialties();

        /// <summary>
        /// 根据专业代码（或当前激活专业代码）获取对应的专业配置档案；若未显式配置则按模板动态回退生成。
        /// </summary>
        public SpecialtyMaintenanceProfile GetSpecialtyProfile(string specialtyCode = null)
        {
            string code = !string.IsNullOrWhiteSpace(specialtyCode)
                ? specialtyCode.Trim()
                : (!string.IsNullOrWhiteSpace(ActiveSpecialtyCode) ? ActiveSpecialtyCode.Trim() : "ws");

            if (Specialties != null)
            {
                SpecialtyMaintenanceProfile matched = Specialties.FirstOrDefault(s =>
                    s != null && string.Equals(s.SpecialtyCode?.Trim(), code, StringComparison.OrdinalIgnoreCase));
                if (matched != null)
                    return matched;
            }

            return SpecialtyMaintenanceProfile.FromTemplate(code, code, code.ToLowerInvariant());
        }

        public static List<SpecialtyMaintenanceProfile> CreateDefaultSpecialties()
        {
            return new List<SpecialtyMaintenanceProfile>
            {
                SpecialtyMaintenanceProfile.FromTemplate("ws", "污水", "ws"),
                SpecialtyMaintenanceProfile.FromTemplate("gs", "给水", "gs"),
                SpecialtyMaintenanceProfile.FromTemplate("ys", "雨水", "ys"),
                SpecialtyMaintenanceProfile.FromTemplate("zss", "再生水", "zss"),
                SpecialtyMaintenanceProfile.FromTemplate("dl", "电力", "dl"),
                SpecialtyMaintenanceProfile.FromTemplate("tx", "通信", "tx"),
                SpecialtyMaintenanceProfile.FromTemplate("rq", "燃气", "rq"),
                SpecialtyMaintenanceProfile.FromTemplate("gl", "综合管廊", "gl")
            };
        }
    }

    /// <summary>
    /// 单个市政管线专业的物理图层与属性块映射配置。
    /// </summary>
    public class SpecialtyMaintenanceProfile
    {
        /// <summary>
        /// 专业英文简码（如 ws / gs / ys / zss / dl / tx / rq / gl）。
        /// </summary>
        public string SpecialtyCode { get; set; } = "ws";

        /// <summary>
        /// 专业中文名称（如 "污水"，用于拼装 "0{专业}-*" 标准图层）。
        /// </summary>
        public string SpecialtyName { get; set; } = "污水";

        /// <summary>
        /// 该专业对应的 CAD 属性块定义名称（如 "ws"）。
        /// </summary>
        public string AttributeBlockName { get; set; } = "ws";

        /// <summary>
        /// 属性块所在物理图层（如 "0污水-属性"）。
        /// </summary>
        public string AttributeLayer { get; set; } = "0污水-属性";

        /// <summary>
        /// A 类核查结果图层 1：无调整（如 "0污水-已核实无调整"）。
        /// </summary>
        public string ResultNoChangeLayer { get; set; } = "0污水-已核实无调整";

        /// <summary>
        /// A 类核查结果图层 2：有调整（如 "0污水-已核实有调整"）。
        /// </summary>
        public string ResultAdjustedLayer { get; set; } = "0污水-已核实有调整";

        /// <summary>
        /// A 类核查结果图层 3：需新增（如 "0污水-已核实需新增"）。
        /// </summary>
        public string ResultNewlyAddedLayer { get; set; } = "0污水-已核实需新增";

        /// <summary>
        /// A 类核查结果图层 4：规划已实施（如 "0污水-规划已实施"）。
        /// </summary>
        public string ResultImplementedLayer { get; set; } = "0污水-规划已实施";

        /// <summary>
        /// B 类待补测目标图层（映射既有实际图层名，如 "0污水-待补测现状管"）。
        /// </summary>
        public string PreviousPendingSurveyLayer { get; set; } = "0污水-待补测现状管";

        /// <summary>
        /// B 类删除标记图层（如 "0污水-已入库管线删除"，禁止物理删除图元）。
        /// </summary>
        public string PreviousDeletedMarkLayer { get; set; } = "0污水-已入库管线删除";

        /// <summary>
        /// B 类上版已入库管线常规图形图层列表。
        /// </summary>
        public List<string> PreviousPipeLayers { get; set; } = new List<string>
        {
            "0污水-待补测现状管",
            "0污水-规划新建",
            "0污水-规划改建",
            "0污水-已核实需新增"
        };

        /// <summary>
        /// 获取全部四类 A 核查结果图层名称集合（用于成果全量归属与长度守恒核验）。
        /// </summary>
        public IReadOnlyList<string> GetAllPlanResultLayers()
        {
            return new[]
            {
                ResultNoChangeLayer,
                ResultAdjustedLayer,
                ResultNewlyAddedLayer,
                ResultImplementedLayer
            }.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static SpecialtyMaintenanceProfile FromTemplate(string code, string chineseName, string blockName)
        {
            string prefix = $"0{chineseName}-";
            return new SpecialtyMaintenanceProfile
            {
                SpecialtyCode = code,
                SpecialtyName = chineseName,
                AttributeBlockName = blockName,
                AttributeLayer = prefix + "属性",
                ResultNoChangeLayer = prefix + "已核实无调整",
                ResultAdjustedLayer = prefix + "已核实有调整",
                ResultNewlyAddedLayer = prefix + "已核实需新增",
                ResultImplementedLayer = prefix + "规划已实施",
                PreviousPendingSurveyLayer = prefix + "待补测现状管",
                PreviousDeletedMarkLayer = prefix + "已入库管线删除",
                PreviousPipeLayers = new List<string>
                {
                    prefix + "待补测现状管",
                    prefix + "规划新建",
                    prefix + "规划改建",
                    prefix + "已核实需新增"
                }
            };
        }
    }

    /// <summary>
    /// GHZT（规划状态）标准中文写入值配置（与上版数据 ws 属性块保持一致）。
    /// </summary>
    public class GhztValueMapping
    {
        public string PlanNew { get; set; } = "规划新建";
        public string PlanExpand { get; set; } = "规划改建";
        public string PendingExisting { get; set; } = "待补测现状管";
    }

    /// <summary>
    /// SJLY（维护操作代码）写入 ws 属性块的标准数字字符配置（不写中文）。
    /// </summary>
    public class SjlyCodeMapping
    {
        public string NoChange { get; set; } = "1";
        public string Adjusted { get; set; } = "2";
        public string NewlyAdded { get; set; } = "3";
    }
}
