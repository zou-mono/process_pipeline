using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using process_pipeline.Core.Config;
using process_pipeline.Core.Search;
using process_pipeline.Geometry;

namespace process_pipeline.Core.AttributeEditor
{
    /// <summary>
    /// 管线单个属性字段的来源与核查状态（与 UI 单元格及 CAD 图纸 ws 块参考五色映射严格一致）。
    /// 枚举整数值同时对应整块最高关注优先级：缺项(4) &gt; 默认待补(3) &gt; 自动识别(2) &gt; 人工编辑(1) &gt; 继承(0)。
    /// </summary>
    public enum PipeAttributeFieldState
    {
        /// <summary>
        /// 直接继承自上版数据且无修改（低调灰色 / ACI 8）。
        /// </summary>
        Inherited = 0,

        /// <summary>
        /// 已人工核改确认（翠绿色 / ACI 3）。
        /// </summary>
        ManuallyEdited = 1,

        /// <summary>
        /// 自动识别匹配成功待核查（醒目亮黄 / ACI 2）。
        /// </summary>
        AutoMatched = 2,

        /// <summary>
        /// 仅填入了系统或块默认占位值，待人工补全（鲜橙色 / ACI 30）。
        /// </summary>
        DefaultPending = 3,

        /// <summary>
        /// 存在无法自动匹配的必填缺项或前置冲突（警示红色 / ACI 1）。
        /// </summary>
        MissingOrConflict = 4
    }

    /// <summary>
    /// 管线属性编辑面板左侧 TreeView 三大一级状态分类。
    /// </summary>
    public enum PipeAttributeGroupState
    {
        /// <summary>
        /// 存在无法自动匹配的必填缺项或前置冲突，需人工核查补填。
        /// </summary>
        PendingCheck = 0,

        /// <summary>
        /// 核心必填项已齐备，待生成 ws 块或与图面已有 ws 块存在差异待同步。
        /// </summary>
        PendingUpdate = 1,

        /// <summary>
        /// 图面已存在绑定的 ws 属性块，且当前全部字段与图纸块完全一致。
        /// </summary>
        Updated = 2
    }

    /// <summary>
    /// 单个 ws 属性块字段的定义元数据（严格保留块定义中从上到下的原始顺序）。
    /// </summary>
    public sealed class PipeAttributeFieldSchema
    {
        public string Tag { get; }
        public string DisplayLabel { get; }
        public string DefaultValue { get; }
        public int OrderIndex { get; }

        public PipeAttributeFieldSchema(string tag, string displayLabel, string defaultValue, int orderIndex)
        {
            Tag = (tag ?? string.Empty).Trim();
            DisplayLabel = !string.IsNullOrWhiteSpace(displayLabel) ? displayLabel.Trim() : Tag;
            DefaultValue = defaultValue ?? string.Empty;
            OrderIndex = orderIndex;
        }
    }

    /// <summary>
    /// 单条管线的单个属性字段展示项。
    /// </summary>
    public sealed class PipeAttributeFieldEntry
    {
        public string Tag { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
        public PipeAttributeFieldState State { get; set; } = PipeAttributeFieldState.DefaultPending;
        public string PreviousValue { get; set; } = string.Empty;
        public string SourceHandle { get; set; } = string.Empty;
        public string SourceSummary { get; set; } = string.Empty;
        public bool IsRequired { get; set; }
        public int OrderIndex { get; set; }
        public bool IsManuallyEdited { get; set; }
        public string OriginalAutoValue { get; set; } = string.Empty;
        public PipeAttributeFieldState OriginalAutoState { get; set; } = PipeAttributeFieldState.DefaultPending;
    }

    /// <summary>
    /// 单条新版管线的全量属性台账记录。
    /// </summary>
    public sealed class PipeAttributeRecord : ISearchableRecord
    {
        public ObjectId PipeId { get; set; } = ObjectId.Null;
        public string PipeHandle { get; set; } = string.Empty;
        public string LayerName { get; set; } = string.Empty;
        public ObjectId BlockId { get; set; } = ObjectId.Null;
        public string BlockHandle { get; set; } = string.Empty;
        public bool HasBoundBlock => !BlockId.IsNull && !string.IsNullOrWhiteSpace(BlockHandle);
        public double GeometryLengthMeters { get; set; }
        public PipeAttributeGroupState GroupState { get; set; } = PipeAttributeGroupState.PendingCheck;
        public string SummarySuffix { get; set; } = string.Empty;
        public List<PipeAttributeFieldEntry> Fields { get; set; } = new List<PipeAttributeFieldEntry>();

        public string TreeNodeDisplayText =>
            string.IsNullOrWhiteSpace(SummarySuffix)
                ? PipeHandle
                : $"{PipeHandle} · {SummarySuffix}";

        public PipeAttributeFieldEntry GetField(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag) || Fields == null)
                return null;

            string trimmed = tag.Trim();
            for (int i = 0; i < Fields.Count; i++)
            {
                var f = Fields[i];
                if (f != null && string.Equals(f.Tag, trimmed, StringComparison.OrdinalIgnoreCase))
                    return f;
            }
            return null;
        }

        public string GetSearchRawValue(string fieldKey)
        {
            if (string.IsNullOrEmpty(fieldKey))
                return string.Empty;

            if (string.Equals(fieldKey, "__HANDLE__", StringComparison.Ordinal))
                return PipeHandle ?? string.Empty;
            if (string.Equals(fieldKey, "__LAYER__", StringComparison.Ordinal))
                return LayerName ?? string.Empty;
            if (string.Equals(fieldKey, "__BLOCK__", StringComparison.Ordinal))
                return BlockHandle ?? string.Empty;
            if (string.Equals(fieldKey, "__GROUP__", StringComparison.Ordinal))
            {
                switch (GroupState)
                {
                    case PipeAttributeGroupState.PendingCheck: return "待核查";
                    case PipeAttributeGroupState.PendingUpdate: return "待更新";
                    default: return "已更新";
                }
            }
            if (string.Equals(fieldKey, "__SUMMARY__", StringComparison.Ordinal))
                return SummarySuffix ?? string.Empty;

            var entry = GetField(fieldKey);
            return entry?.Value ?? string.Empty;
        }

        public string GetSearchDisplayValue(string fieldKey)
        {
            if (string.IsNullOrEmpty(fieldKey) || fieldKey.StartsWith("__", StringComparison.Ordinal))
                return null;

            if (!PipeAttributeSchemaReader.IsCategoryField(fieldKey))
                return null;

            var entry = GetField(fieldKey);
            if (entry == null || string.IsNullOrEmpty(entry.Value))
                return null;

            return PipeAttributeSchemaReader.FormatForUiDisplay(fieldKey, entry.Value);
        }
    }

    /// <summary>
    /// 当前图纸管线属性台账快照。
    /// </summary>
    public sealed class PipeAttributeSnapshot
    {
        public string BlockName { get; set; } = "ws";
        public string SchemaSourceDescription { get; set; } = "内置默认序";
        public List<PipeAttributeFieldSchema> FieldSchemas { get; set; } = new List<PipeAttributeFieldSchema>();
        public List<PipeAttributeRecord> Records { get; set; } = new List<PipeAttributeRecord>();
        public List<string> AvailableLayers { get; set; } = new List<string>();
    }

    /// <summary>
    /// ws 块属性定义顺序读取器：严格按上版数据 ws 块表记录中 AttributeDefinition 从上到下的原始顺序提取字段。
    /// </summary>
    public static class PipeAttributeSchemaReader
    {
        private static readonly object _cacheLock = new object();
        private static readonly Dictionary<string, List<PipeAttributeFieldSchema>> _fileSchemaCache =
            new Dictionary<string, List<PipeAttributeFieldSchema>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 19 项标准 ws 字段的内置默认中文对照名称表（优先读取 Config.json 中 Maintenance.AttributeFieldDisplayNames）。
        /// </summary>
        private static readonly Dictionary<string, string> DefaultChineseDisplayNames =
            MaintenanceRuleSettings.CreateDefaultAttributeFieldDisplayNames();

        private static readonly Dictionary<string, Dictionary<string, string>> DefaultCategoryDictionaries =
            MaintenanceRuleSettings.CreateDefaultAttributeFieldCategories();

        /// <summary>
        /// 当图纸与上版模板均未加载 ws 块定义时的 19 字段默认顺序（严格对齐 Data/上版数据.dwg ws 块定义原序）。
        /// </summary>
        private static readonly string[] DefaultWsFieldOrder =
        {
            "QSDM", "MDDM", "QSBG", "MDBG", "QSMS", "MDMS", "PD", "LEN",
            "TYPE", "GHZT", "WIDTH", "HEITH", "YWIDTH", "YHEITH", "LX", "SJLY",
            "BZRQ", "BZH", "SHAPE_TYPE"
        };

        /// <summary>
        /// 12.1 阶段默认核心必填字段集合（12.7 阶段接入 Config.json 动态配置）。
        /// </summary>
        public static readonly HashSet<string> DefaultRequiredFieldTags =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "WIDTH", "LEN", "GHZT", "SJLY", "LX"
            };

        private static readonly string[] ShapeTypeSuggestions = { "LINE" };

        /// <summary>
        /// 获取指定字段（如 TYPE / GHZT / LX / SJLY）的分类字典（内部编号 → 中文名）；非分类字段返回 null。
        /// </summary>
        public static IReadOnlyDictionary<string, string> GetCategoryDictionary(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag))
                return null;

            string key = tag.Trim();
            var configured = ConfigManager.Current?.Maintenance?.AttributeFieldCategories;
            if (configured != null)
            {
                foreach (var kv in configured)
                {
                    if (string.Equals(kv.Key?.Trim(), key, StringComparison.OrdinalIgnoreCase) &&
                        kv.Value != null && kv.Value.Count > 0)
                    {
                        return kv.Value;
                    }
                }
            }

            return DefaultCategoryDictionaries.TryGetValue(key, out var defMap) ? defMap : null;
        }

        public static bool IsCategoryField(string tag)
        {
            return GetCategoryDictionary(tag) != null;
        }

        /// <summary>
        /// 将外部输入（编号 "3"、中文名 "新增入库" 或下拉展示文本 "3 - 新增入库"）统一归一化为内部存储编号（"3"）。
        /// 若为非分类字段或历史自由文本（如上版专项规划名称），原样保留。
        /// </summary>
        public static string NormalizeToStoredCode(string tag, string rawValue)
        {
            string trimmed = (rawValue ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed))
                return string.Empty;

            var map = GetCategoryDictionary(tag);
            if (map == null || map.Count == 0)
                return trimmed;

            // 1. 直接命中编号
            foreach (var kv in map)
            {
                if (string.Equals(kv.Key?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
                    return kv.Key.Trim();
            }

            // 2. 命中下拉格式 "编号 - 中文名"
            int sepIdx = trimmed.IndexOf(" - ", StringComparison.Ordinal);
            if (sepIdx > 0)
            {
                string codePart = trimmed.Substring(0, sepIdx).Trim();
                foreach (var kv in map)
                {
                    if (string.Equals(kv.Key?.Trim(), codePart, StringComparison.OrdinalIgnoreCase))
                        return kv.Key.Trim();
                }
            }

            // 3. 命中中文显示名（例如从 CAD ws 块读回 "新增入库" / "规划新建" / "污水管渠" / "自西向东"）
            foreach (var kv in map)
            {
                if (string.Equals(kv.Value?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
                    return kv.Key.Trim();
            }

            return trimmed;
        }

        /// <summary>
        /// 将内部存储值转换为写入 CAD 图面 ws 属性块的中文显示文本（如 SJLY "3" → "新增入库"）。
        /// </summary>
        public static string FormatForCadBlock(string tag, string storedValue)
        {
            string trimmed = (storedValue ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed))
                return string.Empty;

            var map = GetCategoryDictionary(tag);
            if (map == null || map.Count == 0)
                return trimmed;

            string code = NormalizeToStoredCode(tag, trimmed);
            foreach (var kv in map)
            {
                if (string.Equals(kv.Key?.Trim(), code, StringComparison.OrdinalIgnoreCase))
                    return kv.Value?.Trim() ?? code;
            }

            return trimmed;
        }

        /// <summary>
        /// 将内部存储值转换为属性表单元格与下拉框的展示文本（如 SJLY "3" → "3 - 新增入库"）。
        /// </summary>
        public static string FormatForUiDisplay(string tag, string storedValue)
        {
            string trimmed = (storedValue ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed))
                return string.Empty;

            var map = GetCategoryDictionary(tag);
            if (map == null || map.Count == 0)
                return trimmed;

            string code = NormalizeToStoredCode(tag, trimmed);
            foreach (var kv in map)
            {
                if (string.Equals(kv.Key?.Trim(), code, StringComparison.OrdinalIgnoreCase))
                    return $"{kv.Key.Trim()} - {kv.Value?.Trim()}";
            }

            return trimmed;
        }

        public static IReadOnlyList<string> GetFieldSuggestions(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag))
                return null;

            string key = tag.Trim();
            var map = GetCategoryDictionary(key);
            if (map != null && map.Count > 0)
            {
                return map
                    .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    .OrderBy(kv =>
                    {
                        if (int.TryParse(kv.Key.Trim(), out int num))
                            return (0, num, kv.Key.Trim());
                        return (1, int.MaxValue, kv.Key.Trim());
                    })
                    .Select(kv => $"{kv.Key.Trim()} - {kv.Value.Trim()}")
                    .ToList();
            }

            if (string.Equals(key, "SHAPE_TYPE", StringComparison.OrdinalIgnoreCase))
            {
                return ShapeTypeSuggestions;
            }

            return null;
        }

        /// <summary>
        /// 获取字段纯中文显示名称（不含尾部英文代号括号，优先读取 Config.json）。
        /// </summary>
        public static string GetChineseDisplayName(string tag)
        {
            string normalized = (tag ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(normalized))
                return string.Empty;

            var configuredNames = ConfigManager.Current?.Maintenance?.AttributeFieldDisplayNames;
            if (configuredNames != null)
            {
                foreach (var kv in configuredNames)
                {
                    if (string.Equals(kv.Key?.Trim(), normalized, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(kv.Value))
                    {
                        return kv.Value.Trim();
                    }
                }
            }

            if (DefaultChineseDisplayNames.TryGetValue(normalized, out string known) && !string.IsNullOrWhiteSpace(known))
            {
                return known;
            }

            return normalized;
        }

        public static string FormatDisplayLabel(string tag, string prompt = null)
        {
            string normalized = (tag ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(normalized))
                return string.Empty;

            var configuredNames = ConfigManager.Current?.Maintenance?.AttributeFieldDisplayNames;
            if (configuredNames != null)
            {
                foreach (var kv in configuredNames)
                {
                    if (string.Equals(kv.Key?.Trim(), normalized, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(kv.Value))
                    {
                        return $"{kv.Value.Trim()} ({normalized})";
                    }
                }
            }

            if (DefaultChineseDisplayNames.TryGetValue(normalized, out string known) && !string.IsNullOrWhiteSpace(known))
            {
                return $"{known} ({normalized})";
            }

            string cleanPrompt = (prompt ?? string.Empty).Trim().TrimEnd(':', '：');
            if (!string.IsNullOrEmpty(cleanPrompt) &&
                !string.Equals(cleanPrompt, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return $"{cleanPrompt} ({normalized})";
            }

            return normalized;
        }

        /// <summary>
        /// 按优先级提取属性块定义原始从上到下顺序：
        /// 1. 当前工作数据库中的块定义；
        /// 2. 显式传入的模板数据库（如上版数据 SideDatabase）；
        /// 3. 外部模板 DWG 文件路径（带文件指纹缓存）；
        /// 4. 内置 19 字段默认序。
        /// </summary>
        public static List<PipeAttributeFieldSchema> ReadFieldOrder(
            Database primaryDb,
            Database templateDb,
            string templateDwgPath,
            string blockName,
            out string sourceDescription)
        {
            string targetBlock = !string.IsNullOrWhiteSpace(blockName) ? blockName.Trim() : "ws";

            var fromPrimary = TryReadFromDatabase(primaryDb, targetBlock);
            if (fromPrimary != null && fromPrimary.Count > 0)
            {
                sourceDescription = $"当前图纸 [{targetBlock}] 块定义原序";
                return fromPrimary;
            }

            var fromTemplate = TryReadFromDatabase(templateDb, targetBlock);
            if (fromTemplate != null && fromTemplate.Count > 0)
            {
                sourceDescription = $"上版数据 [{targetBlock}] 块定义原序";
                return fromTemplate;
            }

            if (!string.IsNullOrWhiteSpace(templateDwgPath) && File.Exists(templateDwgPath))
            {
                var fromFile = TryReadFromExternalDwg(templateDwgPath, targetBlock);
                if (fromFile != null && fromFile.Count > 0)
                {
                    sourceDescription = $"上版模板文件 [{targetBlock}] 块定义原序";
                    return fromFile;
                }
            }

            sourceDescription = $"内置默认 19 项 [{targetBlock}] 字段序";
            return CreateDefaultSchemas();
        }

        public static List<PipeAttributeFieldSchema> CreateDefaultSchemas()
        {
            var list = new List<PipeAttributeFieldSchema>(DefaultWsFieldOrder.Length);
            for (int i = 0; i < DefaultWsFieldOrder.Length; i++)
            {
                string tag = DefaultWsFieldOrder[i];
                string defaultVal = string.Equals(tag, "SHAPE_TYPE", StringComparison.OrdinalIgnoreCase) ? "LINE" : string.Empty;
                list.Add(new PipeAttributeFieldSchema(tag, FormatDisplayLabel(tag), defaultVal, i));
            }
            return list;
        }

        public static List<PipeAttributeFieldSchema> TryReadFromDatabase(Database db, string blockName)
        {
            if (db == null || string.IsNullOrWhiteSpace(blockName))
                return null;

            try
            {
                using (OpenCloseTransaction tr = db.TransactionManager.StartOpenCloseTransaction())
                {
                    BlockTable bt = tr.GetObject(db.BlockTableId, OpenMode.ForRead) as BlockTable;
                    if (bt == null || !bt.Has(blockName.Trim()))
                        return null;

                    ObjectId btrId = bt[blockName.Trim()];
                    if (btrId.IsNull || btrId.IsErased)
                        return null;

                    BlockTableRecord btr = tr.GetObject(btrId, OpenMode.ForRead) as BlockTableRecord;
                    if (btr == null)
                        return null;

                    var result = new List<PipeAttributeFieldSchema>();
                    var seenTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (ObjectId entId in btr)
                    {
                        if (entId.IsNull || entId.IsErased)
                            continue;

                        if (tr.GetObject(entId, OpenMode.ForRead) is AttributeDefinition attDef && !attDef.Constant)
                        {
                            string tag = attDef.Tag?.Trim() ?? string.Empty;
                            if (string.IsNullOrEmpty(tag) || !seenTags.Add(tag))
                                continue;

                            result.Add(new PipeAttributeFieldSchema(
                                tag,
                                FormatDisplayLabel(tag, attDef.Prompt),
                                attDef.TextString ?? string.Empty,
                                result.Count));
                        }
                    }

                    return result.Count > 0 ? result : null;
                }
            }
            catch
            {
                return null;
            }
        }

        private static List<PipeAttributeFieldSchema> TryReadFromExternalDwg(string filePath, string blockName)
        {
            try
            {
                var fi = new FileInfo(filePath);
                if (!fi.Exists)
                    return null;

                string cacheKey = $"{fi.FullName.ToLowerInvariant()}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}|{blockName.ToLowerInvariant()}";
                lock (_cacheLock)
                {
                    if (_fileSchemaCache.TryGetValue(cacheKey, out var cached))
                        return new List<PipeAttributeFieldSchema>(cached);
                }

                List<PipeAttributeFieldSchema> loaded = null;
                using (var sideDb = new Database(false, true))
                {
                    sideDb.ReadDwgFile(filePath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                    sideDb.CloseInput(true);
                    loaded = TryReadFromDatabase(sideDb, blockName);
                }

                if (loaded != null && loaded.Count > 0)
                {
                    lock (_cacheLock)
                    {
                        _fileSchemaCache[cacheKey] = loaded;
                    }
                    return new List<PipeAttributeFieldSchema>(loaded);
                }
            }
            catch
            {
                // 模板读取失败时平滑回退到默认序
            }

            return null;
        }
    }

    /// <summary>
    /// 12.1 基础属性台账读取器：读取当前图纸目标管线与已绑定 ws 属性块，按原序装配 UI 展示快照。
    /// （完整前置核查属性汇总与上版同源继承整合将在里程碑 12.7 中独立接入。）
    /// </summary>
    public static class PipeAttributeBasicLoader
    {
        private const double MinValidPipeLengthMeters = 1e-4;

        public static PipeAttributeSnapshot LoadSnapshot(
            Database targetDb,
            Database explicitTemplateDb = null,
            string explicitTemplateDwgPath = null)
        {
            var profile = CadConfig.Maintenance.GetSpecialtyProfile();
            string blockName = !string.IsNullOrWhiteSpace(profile?.AttributeBlockName)
                ? profile.AttributeBlockName.Trim()
                : "ws";

            string templatePath = explicitTemplateDwgPath;
            Database templateDb = explicitTemplateDb;

            if (templateDb == null && string.IsNullOrWhiteSpace(templatePath))
            {
                var session = targetDb != null ? DocumentSessionManager.TryGetSession(targetDb) : null;
                var prevSource = session?.DatasetContext?.PreviousDataSource;
                if (prevSource != null)
                {
                    if (prevSource.InMemoryDatabase != null)
                        templateDb = prevSource.InMemoryDatabase;
                    if (!string.IsNullOrWhiteSpace(prevSource.FilePath))
                        templatePath = prevSource.FilePath;
                }

                if (string.IsNullOrWhiteSpace(templatePath))
                {
                    templatePath = CadConfig.DataSources?.LastPreviousDataDwgPath;
                }
            }

            var schemas = PipeAttributeSchemaReader.ReadFieldOrder(
                targetDb,
                templateDb,
                templatePath,
                blockName,
                out string schemaDesc);

            var snapshot = new PipeAttributeSnapshot
            {
                BlockName = blockName,
                SchemaSourceDescription = schemaDesc,
                FieldSchemas = schemas
            };

            if (targetDb == null)
                return snapshot;

            HashSet<string> primaryLayers = BuildPrimaryPipeLayerSet(profile);
            HashSet<string> fallbackPreviousLayers = BuildPreviousPipeLayerSet(profile);

            using (OpenCloseTransaction tr = targetDb.TransactionManager.StartOpenCloseTransaction())
            {
                BlockTable bt = tr.GetObject(targetDb.BlockTableId, OpenMode.ForRead) as BlockTable;
                if (bt == null || !bt.Has(BlockTableRecord.ModelSpace))
                    return snapshot;

                BlockTableRecord ms = tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead) as BlockTableRecord;
                if (ms == null)
                    return snapshot;

                // 1. 收集图纸中现有 ws 属性块索引（Handle -> BlockReference ObjectId & 属性值 & 持久化状态）
                var blocksByHandle = new Dictionary<string, (ObjectId BlockId, Dictionary<string, string> Values, Dictionary<string, PipeAttributeFieldState> PersistedStates)>(
                    StringComparer.OrdinalIgnoreCase);
                var pipeHandleToBlockHandleFromGroup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                var primaryPipes = new List<(ObjectId PipeId, string Handle, string Layer, double Length, string LinkedHandle)>();
                var fallbackPipes = new List<(ObjectId PipeId, string Handle, string Layer, double Length, string LinkedHandle)>();

                foreach (ObjectId entId in ms)
                {
                    if (entId.IsNull || entId.IsErased)
                        continue;

                    Entity ent = tr.GetObject(entId, OpenMode.ForRead, false) as Entity;
                    if (ent == null || ent.IsErased)
                        continue;

                    if (ent is BlockReference br)
                    {
                        string brName = GetEffectiveBlockName(tr, br);
                        if (string.Equals(brName, blockName, StringComparison.OrdinalIgnoreCase))
                        {
                            string bh = br.Handle.ToString();
                            blocksByHandle[bh] = (
                                br.ObjectId,
                                ReadBlockAttributes(tr, br),
                                PipeAttributeStateXDataCodec.ReadFieldStates(br));
                        }
                        continue;
                    }

                    if (ent is Curve curve)
                    {
                        string layer = ent.Layer?.Trim() ?? string.Empty;
                        bool inPrimary = primaryLayers.Contains(layer);
                        bool inFallback = !inPrimary && fallbackPreviousLayers.Contains(layer);
                        if (!inPrimary && !inFallback)
                            continue;

                        double length = TryGetCurveLength(curve);
                        if (length < MinValidPipeLengthMeters)
                            continue;

                        string handle = ent.Handle.ToString();
                        string linkedHandle = PipeSpatialMatcher.ReadLinkedHandleFromXData(ent);
                        var entry = (ent.ObjectId, handle, layer, length, linkedHandle);

                        if (inPrimary)
                            primaryPipes.Add(entry);
                        else
                            fallbackPipes.Add(entry);
                    }
                }

                // 2. 扫描 GroupDictionary 建立 1:1 管线 -> 属性块映射
                CollectPipeToBlockGroupMappings(tr, targetDb, blocksByHandle, pipeHandleToBlockHandleFromGroup);

                var activePipes = primaryPipes.Count > 0 ? primaryPipes : fallbackPipes;
                var layerSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var pipe in activePipes.OrderBy(p => p.Handle, HandleNaturalComparer.Instance))
                {
                    layerSet.Add(pipe.Layer);

                    string boundBlockHandle = ResolveBoundBlockHandle(
                        pipe.Handle,
                        pipe.LinkedHandle,
                        pipeHandleToBlockHandleFromGroup,
                        blocksByHandle);

                    ObjectId blockId = ObjectId.Null;
                    Dictionary<string, string> blockValues = null;
                    Dictionary<string, PipeAttributeFieldState> persistedStates = null;
                    if (!string.IsNullOrEmpty(boundBlockHandle) &&
                        blocksByHandle.TryGetValue(boundBlockHandle, out var blkInfo))
                    {
                        blockId = blkInfo.BlockId;
                        blockValues = blkInfo.Values;
                        persistedStates = blkInfo.PersistedStates;
                    }

                    var record = BuildBasicRecord(
                        pipe.PipeId,
                        pipe.Handle,
                        pipe.Layer,
                        pipe.Length,
                        blockId,
                        boundBlockHandle,
                        blockValues,
                        persistedStates,
                        schemas);

                    snapshot.Records.Add(record);
                }

                snapshot.AvailableLayers = layerSet
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            return snapshot;
        }

        private static PipeAttributeRecord BuildBasicRecord(
            ObjectId pipeId,
            string pipeHandle,
            string layerName,
            double geometryLength,
            ObjectId blockId,
            string blockHandle,
            Dictionary<string, string> existingBlockValues,
            Dictionary<string, PipeAttributeFieldState> persistedStates,
            List<PipeAttributeFieldSchema> schemas)
        {
            bool hasBlock = !blockId.IsNull && existingBlockValues != null;
            var fields = new List<PipeAttributeFieldEntry>(schemas.Count);
            var missingRequiredTags = new List<string>();

            foreach (var schema in schemas)
            {
                bool isRequired = PipeAttributeSchemaReader.DefaultRequiredFieldTags.Contains(schema.Tag);
                string value = string.Empty;
                PipeAttributeFieldState state;
                string sourceSummary;

                if (hasBlock &&
                    existingBlockValues.TryGetValue(schema.Tag, out string blockVal))
                {
                    // 分类字段从 CAD ws 块中文文本读入时自动归一化为内部编号存储
                    value = PipeAttributeSchemaReader.NormalizeToStoredCode(schema.Tag, blockVal);
                    PipeAttributeFieldState savedState = PipeAttributeFieldState.Inherited;
                    bool hasPersisted = persistedStates != null &&
                                        persistedStates.TryGetValue(schema.Tag, out savedState);
                    if (isRequired && IsMissingRequiredValue(schema.Tag, value))
                    {
                        state = PipeAttributeFieldState.MissingOrConflict;
                        sourceSummary = $"图纸属性块 [{blockHandle}] 该必填项为空或无效，待补充";
                        missingRequiredTags.Add(schema.Tag);
                    }
                    else if (hasPersisted)
                    {
                        state = savedState;
                        sourceSummary = savedState == PipeAttributeFieldState.ManuallyEdited
                            ? $"人工编辑值（读取自图纸属性块 [{blockHandle}]）"
                            : $"读取自图纸属性块 [{blockHandle}]（持久化状态：{savedState}）";
                        if (savedState == PipeAttributeFieldState.MissingOrConflict)
                        {
                            missingRequiredTags.Add(schema.Tag);
                        }
                    }
                    else if (IsPlaceholderDefaultValue(schema.Tag, value))
                    {
                        state = PipeAttributeFieldState.DefaultPending;
                        sourceSummary = $"图纸属性块 [{blockHandle}] 当前为默认占位值";
                    }
                    else
                    {
                        state = PipeAttributeFieldState.Inherited;
                        sourceSummary = $"读取自图纸已绑定属性块 [{blockHandle}]";
                    }
                }
                else if (string.Equals(schema.Tag, "LEN", StringComparison.OrdinalIgnoreCase) && geometryLength > 0)
                {
                    value = geometryLength.ToString("0.00", CultureInfo.InvariantCulture);
                    state = PipeAttributeFieldState.AutoMatched;
                    sourceSummary = "由当前管线几何长度自动计算";
                }
                else if (isRequired)
                {
                    value = string.Empty;
                    state = PipeAttributeFieldState.MissingOrConflict;
                    sourceSummary = "尚未生成属性块且暂无匹配值，待核查/补填";
                    missingRequiredTags.Add(schema.Tag);
                }
                else
                {
                    value = schema.DefaultValue ?? string.Empty;
                    state = PipeAttributeFieldState.DefaultPending;
                    sourceSummary = string.IsNullOrEmpty(value) ? "默认空值（待补全）" : $"块定义默认值（{value}）";
                }

                fields.Add(new PipeAttributeFieldEntry
                {
                    Tag = schema.Tag,
                    DisplayName = schema.DisplayLabel,
                    Value = value,
                    State = state,
                    SourceHandle = hasBlock ? blockHandle : string.Empty,
                    SourceSummary = sourceSummary,
                    IsRequired = isRequired,
                    IsManuallyEdited = state == PipeAttributeFieldState.ManuallyEdited,
                    OrderIndex = schema.OrderIndex,
                    OriginalAutoValue = value,
                    OriginalAutoState = state
                });
            }

            PipeAttributeGroupState groupState;
            string suffix;
            if (missingRequiredTags.Count > 0)
            {
                groupState = PipeAttributeGroupState.PendingCheck;
                suffix = missingRequiredTags.Count == 1
                    ? $"缺{missingRequiredTags[0]}"
                    : $"缺{missingRequiredTags[0]}等{missingRequiredTags.Count}项";
            }
            else if (hasBlock)
            {
                groupState = PipeAttributeGroupState.Updated;
                suffix = $"块[{blockHandle}]";
            }
            else
            {
                groupState = PipeAttributeGroupState.PendingUpdate;
                suffix = "未建块";
            }

            return new PipeAttributeRecord
            {
                PipeId = pipeId,
                PipeHandle = pipeHandle,
                LayerName = layerName,
                BlockId = blockId,
                BlockHandle = blockHandle ?? string.Empty,
                GeometryLengthMeters = geometryLength,
                GroupState = groupState,
                SummarySuffix = suffix,
                Fields = fields
            };
        }

        private static bool IsMissingRequiredValue(string tag, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return true;

            if (string.Equals(tag, "WIDTH", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(tag, "LEN", StringComparison.OrdinalIgnoreCase))
            {
                if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
                {
                    return num <= 0;
                }
            }

            return false;
        }

        private static bool IsPlaceholderDefaultValue(string tag, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return true;

            if (string.Equals(value, "0", StringComparison.Ordinal))
                return true;

            if (string.Equals(tag, "SHAPE_TYPE", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(value, "LINE", StringComparison.OrdinalIgnoreCase))
                return true;

            return false;
        }

        private static string ResolveBoundBlockHandle(
            string pipeHandle,
            string linkedHandle,
            Dictionary<string, string> groupMap,
            Dictionary<string, (ObjectId BlockId, Dictionary<string, string> Values, Dictionary<string, PipeAttributeFieldState> PersistedStates)> blocksByHandle)
        {
            if (groupMap.TryGetValue(pipeHandle, out string fromGroup) &&
                blocksByHandle.ContainsKey(fromGroup))
            {
                return fromGroup;
            }

            if (!string.IsNullOrWhiteSpace(linkedHandle) && blocksByHandle.ContainsKey(linkedHandle.Trim()))
            {
                return linkedHandle.Trim();
            }

            return string.Empty;
        }

        private static void CollectPipeToBlockGroupMappings(
            OpenCloseTransaction tr,
            Database db,
            Dictionary<string, (ObjectId BlockId, Dictionary<string, string> Values, Dictionary<string, PipeAttributeFieldState> PersistedStates)> blocksByHandle,
            Dictionary<string, string> pipeHandleToBlockHandle)
        {
            if (blocksByHandle.Count == 0)
                return;

            try
            {
                DBDictionary groupDict = tr.GetObject(db.GroupDictionaryId, OpenMode.ForRead) as DBDictionary;
                if (groupDict == null)
                    return;

                foreach (DBDictionaryEntry entry in groupDict)
                {
                    if (entry.Value.IsNull || entry.Value.IsErased)
                        continue;

                    Group grp = tr.GetObject(entry.Value, OpenMode.ForRead, false) as Group;
                    if (grp == null || grp.IsErased)
                        continue;

                    ObjectId[] ids = grp.GetAllEntityIds();
                    if (ids == null || ids.Length < 2)
                        continue;

                    string foundPipeHandle = null;
                    string foundBlockHandle = null;
                    int pipeCount = 0;
                    int blockCount = 0;

                    foreach (ObjectId memberId in ids)
                    {
                        if (memberId.IsNull || memberId.IsErased)
                            continue;

                        string h = memberId.Handle.ToString();
                        if (blocksByHandle.ContainsKey(h))
                        {
                            foundBlockHandle = h;
                            blockCount++;
                        }
                        else
                        {
                            Entity memberEnt = tr.GetObject(memberId, OpenMode.ForRead, false) as Entity;
                            if (memberEnt is Curve)
                            {
                                foundPipeHandle = h;
                                pipeCount++;
                            }
                        }
                    }

                    if (pipeCount == 1 && blockCount == 1 &&
                        !string.IsNullOrEmpty(foundPipeHandle) &&
                        !string.IsNullOrEmpty(foundBlockHandle) &&
                        !pipeHandleToBlockHandle.ContainsKey(foundPipeHandle))
                    {
                        pipeHandleToBlockHandle[foundPipeHandle] = foundBlockHandle;
                    }
                }
            }
            catch
            {
                // 忽略个别损坏编组
            }
        }

        private static HashSet<string> BuildPrimaryPipeLayerSet(SpecialtyMaintenanceProfile profile)
        {
            var set = CadConfig.PlanningData.GetAllPipeLayers();
            if (profile != null)
            {
                foreach (string layer in profile.GetAllPlanResultLayers())
                {
                    if (!string.IsNullOrWhiteSpace(layer))
                        set.Add(layer.Trim());
                }
            }
            return set;
        }

        private static HashSet<string> BuildPreviousPipeLayerSet(SpecialtyMaintenanceProfile profile)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (profile?.PreviousPipeLayers != null)
            {
                foreach (string layer in profile.PreviousPipeLayers)
                {
                    if (!string.IsNullOrWhiteSpace(layer))
                        set.Add(layer.Trim());
                }
            }
            return set;
        }

        private static string GetEffectiveBlockName(OpenCloseTransaction tr, BlockReference br)
        {
            try
            {
                ObjectId defId = br.IsDynamicBlock ? br.DynamicBlockTableRecord : br.BlockTableRecord;
                if (!defId.IsNull && !defId.IsErased &&
                    tr.GetObject(defId, OpenMode.ForRead) is BlockTableRecord btr)
                {
                    return btr.Name?.Trim() ?? string.Empty;
                }
            }
            catch
            {
                // Ignore
            }
            return br.Name?.Trim() ?? string.Empty;
        }

        private static Dictionary<string, string> ReadBlockAttributes(OpenCloseTransaction tr, BlockReference br)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (ObjectId attId in br.AttributeCollection)
                {
                    if (attId.IsNull || attId.IsErased)
                        continue;

                    if (tr.GetObject(attId, OpenMode.ForRead, false) is AttributeReference attRef && !attRef.IsErased)
                    {
                        string tag = attRef.Tag?.Trim() ?? string.Empty;
                        if (!string.IsNullOrEmpty(tag))
                        {
                            values[tag] = attRef.TextString ?? string.Empty;
                        }
                    }
                }
            }
            catch
            {
                // Ignore
            }
            return values;
        }

        private static double TryGetCurveLength(Curve curve)
        {
            try
            {
                return Math.Abs(curve.GetDistanceAtParameter(curve.EndParam) - curve.GetDistanceAtParameter(curve.StartParam));
            }
            catch
            {
                return 0.0;
            }
        }
    }

    /// <summary>
    /// 十六进制句柄自然序比较器（数值优先，确保 9A 排在 105 之前，便于人工查表）。
    /// </summary>
    internal sealed class HandleNaturalComparer : IComparer<string>
    {
        public static readonly HandleNaturalComparer Instance = new HandleNaturalComparer();

        public int Compare(string x, string y)
        {
            bool xOk = long.TryParse(x, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long xv);
            bool yOk = long.TryParse(y, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long yv);
            if (xOk && yOk)
                return xv.CompareTo(yv);

            return string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
        }
    }
}
