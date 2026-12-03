using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Autodesk.AutoCAD.DatabaseServices;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO.Esri;
using NetTopologySuite.IO.Esri.Dbf.Fields;
using NetTopologySuite.IO.Esri.Shapefiles.Writers;
using NLog;
using process_pipeline.Core.Config;

namespace process_pipeline.Core.AttributeEditor
{
    /// <summary>
    /// GIS Shapefile 导出字符编码选项（同时生成配套 .cpg 并对齐 .dbf 头 LDID 字节）。
    /// </summary>
    public enum ShapefileEncodingOption
    {
        /// <summary>
        /// UTF-8 无 BOM（推荐默认：QGIS、ArcGIS Pro、ArcMap 10.2.1+ 通用）。
        /// </summary>
        Utf8 = 0,

        /// <summary>
        /// GBK / CP936（兼容极老版 ArcMap 9.x / MapGIS / 传统中文入库工具）。
        /// </summary>
        Gbk = 1
    }

    /// <summary>
    /// Shapefile 保存对话框支持的编码格式选项描述。
    /// </summary>
    public sealed class SupportedShapefileEncodingOption
    {
        public ShapefileEncodingOption EncodingOption { get; }
        public string DisplayName { get; }
        public string FilterEntry { get; }
        public string CpgToken { get; }
        public byte DbfLdidByte { get; }

        public SupportedShapefileEncodingOption(
            ShapefileEncodingOption encodingOption,
            string displayName,
            string cpgToken,
            byte dbfLdidByte)
        {
            EncodingOption = encodingOption;
            DisplayName = displayName;
            FilterEntry = $"{displayName} (*.shp)|*.shp";
            CpgToken = cpgToken;
            DbfLdidByte = dbfLdidByte;
        }

        public Encoding ResolveEncoding()
        {
            return EncodingOption == ShapefileEncodingOption.Gbk
                ? Encoding.GetEncoding(936)
                : new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }
    }

    /// <summary>
    /// GIS Shapefile 导出结果统计。
    /// </summary>
    public sealed class PipeShapefileExportResult
    {
        public bool Succeeded { get; set; }
        public bool WasCancelled { get; set; }
        public bool ExportedInBackground { get; set; }
        public string OutputPath { get; set; } = string.Empty;
        public ShapefileEncodingOption EncodingOption { get; set; } = ShapefileEncodingOption.Utf8;
        public string EncodingDisplayName { get; set; } = string.Empty;
        public int TotalExportedCount { get; set; }
        public int UpdatedCount { get; set; }
        public int ForceBoundPendingUpdateCount { get; set; }
        public int ForceBoundPendingCheckCount { get; set; }
        public int SkippedInvalidCount { get; set; }
        public int MissingRecordCount { get; set; }
        public int MissingFieldCount { get; set; }
        public int TessellatedArcSegmentCount { get; set; }
        public Dictionary<string, int> CountsByLayer { get; set; } =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public string SummaryMessage { get; set; } = string.Empty;
    }

    /// <summary>
    /// 基于 NetTopologySuite.IO.Esri.Shapefile 的标准 GIS Shapefile（.shp / .shx / .dbf / .cpg）导出引擎：
    /// 1. 绝对零侵入源图：复用 PipeStandardDwgExporter.CaptureExportPackage 在主线程只读提取几何与 19 项属性快照，绝不改动源图（DBMOD=0）；
    /// 2. 真正纯 C# 后台异步写盘：写入阶段零 AutoCAD Database 调用，可直接运行于 Task.Run 后台线程，零启动延迟且不卡主界面；
    /// 3. 强类型标准 GIS 表（方案 A）：10 项数值字段存标准 dBASE 数值列（缺值写标准空值 null），9 项文本字段存字符列（必填缺值标 "???"），
    ///    并附带 LAYER（区分 4 个标准业务图层）与 MISS_FLDS（缺失必填字段清单，便于 GIS 一键筛查）；
    /// 4. 中文与边界防护：完整支持 UTF-8（默认）与 GBK（CP936），自动输出 .cpg 并对齐 .dbf 头 LDID 字节；按目标编码实际字节数安全截断，杜绝半字乱码；
    /// 5. 复杂曲线平滑离散：对多段线 Bulge 圆弧段与独立 Arc 按最大弦高误差 <= 0.05m 自适应加密离散，过滤重复邻点与退化零长度线；
    /// 6. 原子替换写盘：先写入临时同目录文件集，完成后一次性原子替换目标 .shp/.shx/.dbf/.cpg，取消或异常时不损坏既有文件。
    /// </summary>
    public static class PipeShapefileExporter
    {
        public const string LayerColumnName = "LAYER";
        public const string MissingFieldsColumnName = "MISS_FLDS";
        public const int MaxDbfCharacterLength = 254;
        private const double MaxArcChordErrorMeters = 0.05;

        private static readonly NLog.Logger Log = LogManager.GetCurrentClassLogger();
        private static readonly GeometryFactory DefaultGeometryFactory = new GeometryFactory();

        static PipeShapefileExporter()
        {
            process_pipeline.Utils.PluginAssemblyResolver.EnsureRegistered();
        }

        /// <summary>
        /// 受支持的编码格式清单（FilterIndex 1 = UTF-8 默认，FilterIndex 2 = GBK / CP936）。
        /// </summary>
        public static readonly IReadOnlyList<SupportedShapefileEncodingOption> SupportedEncodings = new[]
        {
            new SupportedShapefileEncodingOption(
                ShapefileEncodingOption.Utf8,
                "GIS Shapefile - UTF-8（推荐）",
                "UTF-8",
                0x00),
            new SupportedShapefileEncodingOption(
                ShapefileEncodingOption.Gbk,
                "GIS Shapefile - GBK / CP936（兼容老版ArcGIS）",
                "GBK",
                0x4D)
        };

        /// <summary>
        /// 19 项标准 ws 属性块字段固定原序（全部字段名 <= 10 字节纯 ASCII，天然满足 dBASE III+ 规范）。
        /// </summary>
        private static readonly string[] StandardWsFieldOrder =
        {
            "QSDM", "MDDM", "QSBG", "MDBG", "QSMS", "MDMS", "PD", "LEN",
            "TYPE", "GHZT", "WIDTH", "HEITH", "YWIDTH", "YHEITH", "LX", "SJLY",
            "BZRQ", "BZH", "SHAPE_TYPE"
        };

        private static readonly Dictionary<string, (int Length, int Scale)> NumericFieldSpecs =
            new Dictionary<string, (int Length, int Scale)>(StringComparer.OrdinalIgnoreCase)
            {
                ["QSBG"] = (16, 3),
                ["MDBG"] = (16, 3),
                ["QSMS"] = (14, 3),
                ["MDMS"] = (14, 3),
                ["PD"] = (14, 4),
                ["LEN"] = (16, 3),
                ["WIDTH"] = (14, 2),
                ["HEITH"] = (14, 2),
                ["YWIDTH"] = (14, 2),
                ["YHEITH"] = (14, 2)
            };

        private static readonly Dictionary<string, int> MinCharacterFieldWidths =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["QSDM"] = 24,
                ["MDDM"] = 24,
                ["TYPE"] = 24,
                ["GHZT"] = 24,
                ["LX"] = 16,
                ["SJLY"] = 24,
                ["BZRQ"] = 20,
                ["BZH"] = 64,
                ["SHAPE_TYPE"] = 16,
                [LayerColumnName] = 36,
                [MissingFieldsColumnName] = 48
            };

        public static string BuildSaveFileDialogFilter()
        {
            return string.Join("|", SupportedEncodings.Select(e => e.FilterEntry));
        }

        public static SupportedShapefileEncodingOption ResolveEncodingByFilterIndex(int filterIndex)
        {
            int idx = filterIndex - 1;
            if (idx >= 0 && idx < SupportedEncodings.Count)
                return SupportedEncodings[idx];
            return SupportedEncodings[0];
        }

        public static SupportedShapefileEncodingOption FindEncodingOption(ShapefileEncodingOption option)
        {
            for (int i = 0; i < SupportedEncodings.Count; i++)
            {
                if (SupportedEncodings[i].EncodingOption == option)
                    return SupportedEncodings[i];
            }
            return SupportedEncodings[0];
        }

        /// <summary>
        /// 同步导出（便于命令行与无界面自动化测试调用）：主线程只读采集快照 + 写出 Shapefile。
        /// </summary>
        public static PipeShapefileExportResult Export(
            Database sourceDb,
            PipeAttributeSnapshot snapshot,
            string outputShpPath,
            ShapefileEncodingOption encodingOption = ShapefileEncodingOption.Utf8,
            SpecialtyMaintenanceProfile profile = null,
            Database explicitTemplateDb = null,
            string explicitTemplateDwgPath = null,
            string explicitPrjWkt = null,
            Action<int, string> progressCallback = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(outputShpPath))
                throw new ArgumentException("导出目标 Shapefile 文件路径不能为空。", nameof(outputShpPath));

            string normalizedShpPath = NormalizeShpOutputPath(outputShpPath);

            // 复用标准 DWG 导出的只读快照采集器（对源图零写操作、零 WorkingDatabase 切换）
            var package = PipeStandardDwgExporter.CaptureExportPackage(
                sourceDb,
                snapshot,
                normalizedShpPath,
                DwgVersion.AC1021,
                profile: profile,
                explicitTemplateDb: explicitTemplateDb,
                explicitTemplateDwgPath: explicitTemplateDwgPath,
                cancellationToken: cancellationToken);

            return WriteFromPackage(
                package,
                normalizedShpPath,
                encodingOption,
                explicitPrjWkt,
                progressCallback,
                cancellationToken);
        }

        /// <summary>
        /// 纯后台线程异步导出（从纯内存数据包直接写入 .shp/.shx/.dbf/.cpg，不接触任何 AutoCAD 对象）。
        /// </summary>
        public static Task<PipeShapefileExportResult> WriteFromPackageAsync(
            PipeStandardDwgExporter.PipeStandardDwgExportPackage package,
            string outputShpPath,
            ShapefileEncodingOption encodingOption = ShapefileEncodingOption.Utf8,
            string explicitPrjWkt = null,
            Action<int, string> progressCallback = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            return Task.Run(() =>
            {
                var res = WriteFromPackage(
                    package,
                    outputShpPath,
                    encodingOption,
                    explicitPrjWkt,
                    progressCallback,
                    cancellationToken);
                res.ExportedInBackground = true;
                return res;
            }, cancellationToken);
        }

        /// <summary>
        /// 启动后台线程导出并在 AutoCAD 右下角原生状态栏展示实时进度，完成后弹出手动关闭型常驻气泡通知。
        /// </summary>
        public static bool TryStartBackgroundExportWithStatusBar(
            PipeStandardDwgExporter.PipeStandardDwgExportPackage package,
            string outputShpPath,
            ShapefileEncodingOption encodingOption,
            Dispatcher uiDispatcher,
            Action<string> onPanelStatusChanged,
            string explicitPrjWkt = null,
            Action<PipeShapefileExportResult, Exception, bool> onCompleted = null)
        {
            if (package == null)
                throw new ArgumentNullException(nameof(package));

            string normalizedPath = NormalizeShpOutputPath(outputShpPath);
            string fileName = Path.GetFileName(normalizedPath);
            int pipeCount = package.Items?.Count ?? 0;

            return PipeStandardDwgBackgroundExporter.TryRunCustomBackgroundExportWithStatusBar(
                taskShortLabel: "导出 SHP",
                taskFullTitle: "GIS Shapefile",
                outputFileName: fileName,
                pipeCount: pipeCount,
                uiDispatcher: uiDispatcher,
                onPanelStatusChanged: onPanelStatusChanged,
                workFunc: async (reportProgress, ct) =>
                {
                    var shpRes = await WriteFromPackageAsync(
                        package,
                        normalizedPath,
                        encodingOption,
                        explicitPrjWkt,
                        reportProgress,
                        ct).ConfigureAwait(false);

                    return new PipeStandardDwgExportResult
                    {
                        Succeeded = shpRes.Succeeded,
                        WasCancelled = shpRes.WasCancelled,
                        ExportedInBackground = true,
                        OutputPath = shpRes.OutputPath,
                        TotalExportedCount = shpRes.TotalExportedCount,
                        UpdatedCount = shpRes.UpdatedCount,
                        ForceBoundPendingUpdateCount = shpRes.ForceBoundPendingUpdateCount,
                        ForceBoundPendingCheckCount = shpRes.ForceBoundPendingCheckCount,
                        SkippedInvalidCount = shpRes.SkippedInvalidCount,
                        MissingPlaceholderBlockCount = shpRes.MissingRecordCount,
                        MissingPlaceholderFieldCount = shpRes.MissingFieldCount,
                        SummaryMessage = shpRes.SummaryMessage
                    };
                },
                onCompleted: (dwgRes, ex, cancelled) =>
                {
                    PipeShapefileExportResult mapped = null;
                    if (dwgRes != null)
                    {
                        mapped = new PipeShapefileExportResult
                        {
                            Succeeded = dwgRes.Succeeded,
                            WasCancelled = dwgRes.WasCancelled,
                            ExportedInBackground = true,
                            OutputPath = dwgRes.OutputPath,
                            EncodingOption = encodingOption,
                            EncodingDisplayName = FindEncodingOption(encodingOption).DisplayName,
                            TotalExportedCount = dwgRes.TotalExportedCount,
                            UpdatedCount = dwgRes.UpdatedCount,
                            ForceBoundPendingUpdateCount = dwgRes.ForceBoundPendingUpdateCount,
                            ForceBoundPendingCheckCount = dwgRes.ForceBoundPendingCheckCount,
                            SkippedInvalidCount = dwgRes.SkippedInvalidCount,
                            MissingRecordCount = dwgRes.MissingPlaceholderBlockCount,
                            MissingFieldCount = dwgRes.MissingPlaceholderFieldCount,
                            SummaryMessage = dwgRes.SummaryMessage
                        };
                    }
                    onCompleted?.Invoke(mapped, ex, cancelled);
                });
        }

        /// <summary>
        /// 基于纯数据包写入标准 ESRI Shapefile（.shp + .shx + .dbf + .cpg，可选 .prj）。
        /// </summary>
        public static PipeShapefileExportResult WriteFromPackage(
            PipeStandardDwgExporter.PipeStandardDwgExportPackage package,
            string outputShpPath,
            ShapefileEncodingOption encodingOption = ShapefileEncodingOption.Utf8,
            string explicitPrjWkt = null,
            Action<int, string> progressCallback = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (package == null)
                throw new ArgumentNullException(nameof(package));
            if (package.Items == null || package.Items.Count == 0)
                throw new InvalidOperationException("导出数据包为空，无可写入的有效管线图元。");
            if (string.IsNullOrWhiteSpace(outputShpPath))
                throw new ArgumentException("导出目标 Shapefile 文件路径不能为空。", nameof(outputShpPath));

            string fullShpPath = NormalizeShpOutputPath(outputShpPath);
            string outDir = Path.GetDirectoryName(fullShpPath);
            if (!string.IsNullOrEmpty(outDir) && !Directory.Exists(outDir))
            {
                Directory.CreateDirectory(outDir);
            }

            var encMeta = FindEncodingOption(encodingOption);
            Encoding targetEncoding = encMeta.ResolveEncoding();
            string prjWkt = ResolveProjectionWkt(explicitPrjWkt);

            var result = new PipeShapefileExportResult
            {
                OutputPath = fullShpPath,
                EncodingOption = encMeta.EncodingOption,
                EncodingDisplayName = encMeta.DisplayName,
                SkippedInvalidCount = package.SkippedInvalidCount
            };

            cancellationToken.ThrowIfCancellationRequested();
            progressCallback?.Invoke(5, "预处理管线几何与字段列宽");

            // 1. 预先构造有效几何、属性记录并按目标编码实测每列最大字节宽度（上限 254 字节）
            var preparedRows = new List<PreparedShapefileRow>(package.Items.Count);
            var maxByteWidths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in MinCharacterFieldWidths)
            {
                maxByteWidths[kv.Key] = kv.Value;
            }

            int totalItems = package.Items.Count;
            int prepStride = Math.Max(1, totalItems / 25);

            for (int i = 0; i < totalItems; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = package.Items[i];

                LineString lineGeom = BuildLineStringGeometry(item.Geometry, out int arcSegs);
                if (lineGeom == null || lineGeom.IsEmpty || lineGeom.NumPoints < 2)
                {
                    result.SkippedInvalidCount++;
                    continue;
                }
                result.TessellatedArcSegmentCount += arcSegs;

                string layerName = !string.IsNullOrWhiteSpace(item.TargetPipeLayer)
                    ? item.TargetPipeLayer.Trim()
                    : (package.NewlyAddedLayer ?? "0污水-已核实需新增");

                var missingTagsOrdered = ResolveOrderedMissingTags(item);
                string missFldsValue = missingTagsOrdered.Count > 0
                    ? string.Join(",", missingTagsOrdered)
                    : string.Empty;

                var row = new PreparedShapefileRow
                {
                    Geometry = lineGeom,
                    GroupState = (PipeAttributeGroupState)item.GroupState,
                    LayerName = layerName,
                    MissingFieldsText = missFldsValue,
                    MissingFieldCount = missingTagsOrdered.Count
                };

                var missingSet = missingTagsOrdered.Count > 0
                    ? new HashSet<string>(missingTagsOrdered, StringComparer.OrdinalIgnoreCase)
                    : null;

                var formattedMap = item.FormattedAttributes != null
                    ? new Dictionary<string, string>(item.FormattedAttributes, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                for (int f = 0; f < StandardWsFieldOrder.Length; f++)
                {
                    string tag = StandardWsFieldOrder[f];
                    bool isMissing = missingSet != null && missingSet.Contains(tag);
                    formattedMap.TryGetValue(tag, out string rawVal);

                    if (NumericFieldSpecs.TryGetValue(tag, out var numSpec))
                    {
                        if (isMissing ||
                            string.IsNullOrWhiteSpace(rawVal) ||
                            string.Equals(rawVal.Trim(), PipeStandardDwgExporter.MissingRequiredPlaceholder, StringComparison.Ordinal))
                        {
                            row.NumericValues[tag] = null;
                        }
                        else if (TryParseSafeDbfDouble(rawVal, numSpec.Length, numSpec.Scale, out double parsedNum))
                        {
                            row.NumericValues[tag] = parsedNum;
                        }
                        else
                        {
                            row.NumericValues[tag] = null;
                        }
                    }
                    else
                    {
                        string textVal;
                        if (isMissing)
                        {
                            textVal = PipeStandardDwgExporter.MissingRequiredPlaceholder;
                        }
                        else if (!string.IsNullOrEmpty(rawVal))
                        {
                            textVal = rawVal.Trim();
                        }
                        else
                        {
                            textVal = string.Equals(tag, "SHAPE_TYPE", StringComparison.OrdinalIgnoreCase) ? "LINE" : "0";
                        }

                        string safeText = TruncateByByteLength(textVal, targetEncoding, MaxDbfCharacterLength);
                        row.TextValues[tag] = safeText;
                        TrackMaxByteWidth(maxByteWidths, tag, safeText, targetEncoding);
                    }
                }

                row.TextValues[LayerColumnName] = TruncateByByteLength(layerName, targetEncoding, MaxDbfCharacterLength);
                TrackMaxByteWidth(maxByteWidths, LayerColumnName, row.TextValues[LayerColumnName], targetEncoding);

                row.TextValues[MissingFieldsColumnName] = TruncateByByteLength(missFldsValue, targetEncoding, MaxDbfCharacterLength);
                TrackMaxByteWidth(maxByteWidths, MissingFieldsColumnName, row.TextValues[MissingFieldsColumnName], targetEncoding);

                preparedRows.Add(row);

                if ((i + 1) % prepStride == 0 || i + 1 == totalItems)
                {
                    int pct = 5 + (int)((long)(i + 1) * 25 / Math.Max(1, totalItems));
                    progressCallback?.Invoke(pct, $"预处理管线几何 ({i + 1}/{totalItems})");
                }
            }

            if (preparedRows.Count == 0)
                throw new InvalidOperationException("当前数据中没有可供导出的有效非退化管线几何。");

            // 2. 构建 21 列强类型 DBF 字段定义（19 项 ws 原序字段 + LAYER + MISS_FLDS）
            var dbfFields = new List<DbfField>(StandardWsFieldOrder.Length + 2);
            var numericFieldRefs = new Dictionary<string, DbfNumericDoubleField>(StringComparer.OrdinalIgnoreCase);
            var charFieldRefs = new Dictionary<string, DbfCharacterField>(StringComparer.OrdinalIgnoreCase);

            for (int f = 0; f < StandardWsFieldOrder.Length; f++)
            {
                string tag = StandardWsFieldOrder[f];
                if (NumericFieldSpecs.TryGetValue(tag, out var spec))
                {
                    var nf = new DbfNumericDoubleField(tag, spec.Length, spec.Scale);
                    dbfFields.Add(nf);
                    numericFieldRefs[tag] = nf;
                }
                else
                {
                    int width = Math.Min(MaxDbfCharacterLength, Math.Max(1, maxByteWidths.TryGetValue(tag, out int w) ? w : 32));
                    var cf = new DbfCharacterField(tag, width);
                    dbfFields.Add(cf);
                    charFieldRefs[tag] = cf;
                }
            }

            var layerField = new DbfCharacterField(
                LayerColumnName,
                Math.Min(MaxDbfCharacterLength, Math.Max(16, maxByteWidths[LayerColumnName])));
            dbfFields.Add(layerField);
            charFieldRefs[LayerColumnName] = layerField;

            var missField = new DbfCharacterField(
                MissingFieldsColumnName,
                Math.Min(MaxDbfCharacterLength, Math.Max(16, maxByteWidths[MissingFieldsColumnName])));
            dbfFields.Add(missField);
            charFieldRefs[MissingFieldsColumnName] = missField;

            // 3. 写入同目录临时文件集，避免中途取消或报错损坏既有 Shapefile
            string tempToken = $"_tmp_shp_{Guid.NewGuid():N}";
            string tempShpPath = Path.Combine(outDir, tempToken + ".shp");
            var options = new ShapefileWriterOptions(ShapeType.PolyLine, dbfFields.ToArray())
            {
                Encoding = targetEncoding,
                Projection = !string.IsNullOrWhiteSpace(prjWkt) ? prjWkt : null
            };

            int writeStride = Math.Max(1, preparedRows.Count / 60);
            try
            {
                using (var writer = Shapefile.OpenWrite(tempShpPath, options))
                {
                    for (int i = 0; i < preparedRows.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var row = preparedRows[i];

                        writer.Geometry = row.Geometry;

                        foreach (var kv in numericFieldRefs)
                        {
                            double? val = row.NumericValues.TryGetValue(kv.Key, out double? nv) ? nv : null;
                            kv.Value.Value = val;
                        }

                        foreach (var kv in charFieldRefs)
                        {
                            string tv = row.TextValues.TryGetValue(kv.Key, out string sv) ? sv : string.Empty;
                            kv.Value.StringValue = tv ?? string.Empty;
                        }

                        writer.Write();

                        result.TotalExportedCount++;
                        result.CountsByLayer[row.LayerName] =
                            (result.CountsByLayer.TryGetValue(row.LayerName, out int lc) ? lc : 0) + 1;

                        if (row.MissingFieldCount > 0)
                        {
                            result.MissingRecordCount++;
                            result.MissingFieldCount += row.MissingFieldCount;
                        }

                        switch (row.GroupState)
                        {
                            case PipeAttributeGroupState.Updated:
                                result.UpdatedCount++;
                                break;
                            case PipeAttributeGroupState.PendingUpdate:
                                result.ForceBoundPendingUpdateCount++;
                                break;
                            default:
                                result.ForceBoundPendingCheckCount++;
                                break;
                        }

                        if ((i + 1) % writeStride == 0 || i + 1 == preparedRows.Count)
                        {
                            int pct = 30 + (int)((long)(i + 1) * 62 / Math.Max(1, preparedRows.Count));
                            progressCallback?.Invoke(pct, $"写入管线要素与属性 ({i + 1}/{preparedRows.Count})");
                        }
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                progressCallback?.Invoke(94, "写入编码声明 (.cpg) 并校验文件集");

                // 4. 显式确保 .cpg 文件与 .dbf 第 29 字节 LDID 精准一致（消除 ArcGIS / QGIS / SuperMap 乱码歧义）
                string tempDbfPath = Path.ChangeExtension(tempShpPath, ".dbf");
                string tempCpgPath = Path.ChangeExtension(tempShpPath, ".cpg");
                File.WriteAllText(tempCpgPath, encMeta.CpgToken, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                PatchDbfLdidByte(tempDbfPath, encMeta.DbfLdidByte);

                // 5. 原子替换目标 .shp / .shx / .dbf / .cpg（及可选 .prj）
                ReplaceShapefileSet(tempShpPath, fullShpPath, hasPrj: !string.IsNullOrWhiteSpace(prjWkt));

                result.Succeeded = true;
                progressCallback?.Invoke(100, "导出完成");

                string missingNote = result.MissingFieldCount > 0
                    ? $"，其中 {result.MissingRecordCount} 条管线共 {result.MissingFieldCount} 项缺值已登记在 {MissingFieldsColumnName} 列"
                    : string.Empty;
                result.SummaryMessage =
                    $"已导出 {result.TotalExportedCount} 条管线至 GIS Shapefile（编码 {encMeta.CpgToken}{missingNote}）→ {Path.GetFileName(fullShpPath)}";
                return result;
            }
            catch
            {
                CleanupShapefileSetQuietly(tempShpPath);
                throw;
            }
        }

        /// <summary>
        /// 将源 CAD 管线几何快照转换为合法的 NetTopologySuite LineString（对 Bulge 圆弧与 Arc 自适应加密离散，去除重复邻点）。
        /// </summary>
        internal static LineString BuildLineStringGeometry(
            PipeStandardDwgExporter.PipeGeometrySnapshot geom,
            out int tessellatedArcSegments)
        {
            tessellatedArcSegments = 0;
            if (geom == null)
                return null;

            var coords = new List<Coordinate>();

            switch (geom.Kind)
            {
                case PipeStandardDwgExporter.PipeGeometryKind.LwPolyline:
                {
                    if (geom.Vertices == null || geom.Vertices.Count < 2)
                        return null;

                    int vCount = geom.Vertices.Count;
                    int segCount = geom.Closed ? vCount : vCount - 1;
                    AddCoordinateSafe(coords, geom.Vertices[0].X, geom.Vertices[0].Y);

                    for (int i = 0; i < segCount; i++)
                    {
                        var v0 = geom.Vertices[i];
                        var v1 = geom.Vertices[(i + 1) % vCount];
                        if (Math.Abs(v0.Bulge) > 1e-7)
                        {
                            tessellatedArcSegments++;
                            AppendBulgeArcPoints(coords, v0.X, v0.Y, v1.X, v1.Y, v0.Bulge);
                        }
                        else
                        {
                            AddCoordinateSafe(coords, v1.X, v1.Y);
                        }
                    }
                    break;
                }

                case PipeStandardDwgExporter.PipeGeometryKind.Line:
                {
                    AddCoordinateSafe(coords, geom.StartPoint.X, geom.StartPoint.Y);
                    AddCoordinateSafe(coords, geom.EndPoint.X, geom.EndPoint.Y);
                    break;
                }

                case PipeStandardDwgExporter.PipeGeometryKind.Arc:
                {
                    if (geom.Radius <= 1e-6 || double.IsNaN(geom.Radius) || double.IsInfinity(geom.Radius))
                        return null;

                    double sweep = geom.EndAngle - geom.StartAngle;
                    while (sweep <= 0.0)
                        sweep += Math.PI * 2.0;
                    while (sweep > Math.PI * 2.0)
                        sweep -= Math.PI * 2.0;

                    int steps = ComputeArcTessellationSteps(geom.Radius, sweep, minSteps: 8);
                    tessellatedArcSegments++;
                    for (int s = 0; s <= steps; s++)
                    {
                        double ang = geom.StartAngle + sweep * s / steps;
                        double x = geom.Center.X + geom.Radius * Math.Cos(ang);
                        double y = geom.Center.Y + geom.Radius * Math.Sin(ang);
                        AddCoordinateSafe(coords, x, y);
                    }
                    break;
                }

                default:
                    return null;
            }

            if (coords.Count < 2)
                return null;

            double totalLen = 0.0;
            for (int i = 1; i < coords.Count; i++)
            {
                double dx = coords[i].X - coords[i - 1].X;
                double dy = coords[i].Y - coords[i - 1].Y;
                totalLen += Math.Sqrt(dx * dx + dy * dy);
            }
            if (totalLen <= 1e-6)
                return null;

            return DefaultGeometryFactory.CreateLineString(coords.ToArray());
        }

        private static void AppendBulgeArcPoints(
            List<Coordinate> coords,
            double x0,
            double y0,
            double x1,
            double y1,
            double bulge)
        {
            double dx = x1 - x0;
            double dy = y1 - y0;
            double chord = Math.Sqrt(dx * dx + dy * dy);
            if (chord <= 1e-9)
                return;

            double theta = 4.0 * Math.Atan(bulge);
            double absTheta = Math.Abs(theta);
            double sinHalf = Math.Sin(absTheta * 0.5);
            if (sinHalf <= 1e-9)
            {
                AddCoordinateSafe(coords, x1, y1);
                return;
            }

            double radius = chord / (2.0 * sinHalf);
            double halfChord = chord * 0.5;
            double signedDistToCenter = halfChord * (1.0 - bulge * bulge) / (2.0 * bulge);

            // 垂直于弦向量的左侧单位法向量
            double ux = -dy / chord;
            double uy = dx / chord;

            double midX = (x0 + x1) * 0.5;
            double midY = (y0 + y1) * 0.5;
            double cx = midX + ux * signedDistToCenter;
            double cy = midY + uy * signedDistToCenter;

            double startAngle = Math.Atan2(y0 - cy, x0 - cx);
            int steps = ComputeArcTessellationSteps(radius, absTheta, minSteps: 4);

            for (int s = 1; s < steps; s++)
            {
                double ang = startAngle + theta * s / steps;
                double px = cx + radius * Math.Cos(ang);
                double py = cy + radius * Math.Sin(ang);
                AddCoordinateSafe(coords, px, py);
            }

            AddCoordinateSafe(coords, x1, y1);
        }

        private static int ComputeArcTessellationSteps(double radius, double absSweepRadians, int minSteps)
        {
            // 按 5° 角度上限与最大弦高误差 0.05m 取更密步数，限制上限 128 防止极端大半径产生冗余顶点
            int byAngle = (int)Math.Ceiling(absSweepRadians / (5.0 * Math.PI / 180.0));
            int byChord = minSteps;
            if (radius > MaxArcChordErrorMeters * 2.0)
            {
                double cosHalf = Math.Max(-1.0, Math.Min(1.0, 1.0 - MaxArcChordErrorMeters / radius));
                double maxStepRad = 2.0 * Math.Acos(cosHalf);
                if (maxStepRad > 1e-6)
                {
                    byChord = (int)Math.Ceiling(absSweepRadians / maxStepRad);
                }
            }

            return Math.Min(128, Math.Max(minSteps, Math.Max(byAngle, byChord)));
        }

        private static void AddCoordinateSafe(List<Coordinate> coords, double x, double y)
        {
            if (double.IsNaN(x) || double.IsInfinity(x) || double.IsNaN(y) || double.IsInfinity(y))
                return;

            if (coords.Count > 0)
            {
                var prev = coords[coords.Count - 1];
                double dx = x - prev.X;
                double dy = y - prev.Y;
                if (dx * dx + dy * dy <= 1e-12)
                    return;
            }

            coords.Add(new Coordinate(x, y));
        }

        /// <summary>
        /// 按目标编码的实际字节数安全截断文本，严禁在多字节 UTF-8 / GBK 汉字中间劈断。
        /// </summary>
        internal static string TruncateByByteLength(string text, Encoding encoding, int maxBytes)
        {
            if (string.IsNullOrEmpty(text) || maxBytes <= 0)
                return string.Empty;

            if (encoding.GetByteCount(text) <= maxBytes)
                return text;

            var sb = new StringBuilder(text.Length);
            int usedBytes = 0;
            var enumerator = StringInfo.GetTextElementEnumerator(text);
            while (enumerator.MoveNext())
            {
                string elem = enumerator.GetTextElement();
                int elemBytes = encoding.GetByteCount(elem);
                if (usedBytes + elemBytes > maxBytes)
                    break;

                sb.Append(elem);
                usedBytes += elemBytes;
            }
            return sb.ToString();
        }

        private static void TrackMaxByteWidth(
            Dictionary<string, int> maxWidths,
            string fieldName,
            string value,
            Encoding encoding)
        {
            if (string.IsNullOrEmpty(value))
                return;

            int byteLen = encoding.GetByteCount(value);
            if (!maxWidths.TryGetValue(fieldName, out int cur) || byteLen > cur)
            {
                maxWidths[fieldName] = Math.Min(MaxDbfCharacterLength, byteLen);
            }
        }

        private static List<string> ResolveOrderedMissingTags(PipeStandardDwgExporter.ExportPipeItemSnapshot item)
        {
            if (item?.MissingAttributeTags == null || item.MissingAttributeTags.Count == 0)
                return new List<string>();

            var set = new HashSet<string>(item.MissingAttributeTags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()), StringComparer.OrdinalIgnoreCase);
            var ordered = new List<string>(set.Count);
            for (int i = 0; i < StandardWsFieldOrder.Length; i++)
            {
                if (set.Remove(StandardWsFieldOrder[i]))
                    ordered.Add(StandardWsFieldOrder[i]);
            }
            foreach (string extra in set.OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
            {
                ordered.Add(extra);
            }
            return ordered;
        }

        private static bool TryParseSafeDbfDouble(string raw, int fieldLength, int scale, out double value)
        {
            value = 0.0;
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            if (!double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                return false;
            if (double.IsNaN(parsed) || double.IsInfinity(parsed))
                return false;

            double rounded = Math.Round(parsed, scale, MidpointRounding.AwayFromZero);
            // 确保格式化后不超出 dBASE 数值列总宽度（预留负号与小数点）
            int maxIntDigits = Math.Max(1, fieldLength - (scale > 0 ? scale + 2 : 1));
            double limit = Math.Pow(10.0, maxIntDigits) - 1.0;
            if (Math.Abs(rounded) > limit)
                return false;

            value = rounded;
            return true;
        }

        private static string ResolveProjectionWkt(string explicitPrjWkt)
        {
            string raw = !string.IsNullOrWhiteSpace(explicitPrjWkt)
                ? explicitPrjWkt.Trim()
                : (CadConfig.General?.ShapefilePrjWkt?.Trim() ?? string.Empty);

            if (string.IsNullOrEmpty(raw))
                return string.Empty;

            // 若配置的是磁盘 .prj 文件路径，则自动读取其 WKT 内容
            if (raw.EndsWith(".prj", StringComparison.OrdinalIgnoreCase) && File.Exists(raw))
            {
                try
                {
                    return File.ReadAllText(raw, Encoding.UTF8).Trim();
                }
                catch
                {
                    return string.Empty;
                }
            }

            return raw;
        }

        private static void PatchDbfLdidByte(string dbfPath, byte ldid)
        {
            if (string.IsNullOrWhiteSpace(dbfPath) || !File.Exists(dbfPath))
                return;

            using (var fs = new FileStream(dbfPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                if (fs.Length > 29)
                {
                    fs.Seek(29, SeekOrigin.Begin);
                    fs.WriteByte(ldid);
                    fs.Flush();
                }
            }
        }

        private static void ReplaceShapefileSet(string tempShpPath, string targetShpPath, bool hasPrj)
        {
            var extensions = hasPrj
                ? new[] { ".shp", ".shx", ".dbf", ".cpg", ".prj" }
                : new[] { ".shp", ".shx", ".dbf", ".cpg" };

            foreach (string ext in extensions)
            {
                string src = Path.ChangeExtension(tempShpPath, ext);
                string dst = Path.ChangeExtension(targetShpPath, ext);
                if (!File.Exists(src))
                    continue;

                if (File.Exists(dst))
                {
                    File.Delete(dst);
                }
                File.Move(src, dst);
            }

            // 若本次未配置 .prj，避免旧同名 .prj 误导坐标系
            if (!hasPrj)
            {
                string oldPrj = Path.ChangeExtension(targetShpPath, ".prj");
                try { if (File.Exists(oldPrj)) File.Delete(oldPrj); } catch { }
            }
        }

        private static void CleanupShapefileSetQuietly(string shpPath)
        {
            if (string.IsNullOrWhiteSpace(shpPath))
                return;

            foreach (string ext in new[] { ".shp", ".shx", ".dbf", ".cpg", ".prj" })
            {
                try
                {
                    string f = Path.ChangeExtension(shpPath, ext);
                    if (File.Exists(f))
                        File.Delete(f);
                }
                catch
                {
                    // 忽略临时文件清理异常
                }
            }
        }

        private static string NormalizeShpOutputPath(string outputPath)
        {
            string full = Path.GetFullPath(outputPath.Trim());
            if (!full.EndsWith(".shp", StringComparison.OrdinalIgnoreCase))
            {
                full += ".shp";
            }
            return full;
        }

        private sealed class PreparedShapefileRow
        {
            public LineString Geometry;
            public PipeAttributeGroupState GroupState;
            public string LayerName;
            public string MissingFieldsText;
            public int MissingFieldCount;
            public Dictionary<string, double?> NumericValues = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> TextValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }
}
