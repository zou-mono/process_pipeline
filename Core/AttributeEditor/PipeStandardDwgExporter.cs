using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;
using process_pipeline.Core.Config;
using process_pipeline.Core.Maintenance;
using process_pipeline.Geometry;
using Polyline = Autodesk.AutoCAD.DatabaseServices.Polyline;

namespace process_pipeline.Core.AttributeEditor
{
    /// <summary>
    /// 支持导出的 AutoCAD DWG 文件版本选项（完整覆盖 2004～2019 全部 DWG 二进制格式）。
    /// </summary>
    public sealed class SupportedDwgVersionOption
    {
        public DwgVersion Version { get; }
        public string DisplayName { get; }
        public string FilterEntry { get; }
        public string ExpectedHeaderTag { get; }

        public SupportedDwgVersionOption(DwgVersion version, string displayName, string expectedHeaderTag)
        {
            Version = version;
            DisplayName = displayName;
            FilterEntry = $"{displayName} (*.dwg)|*.dwg";
            ExpectedHeaderTag = expectedHeaderTag;
        }
    }

    /// <summary>
    /// 标准成果 DWG 导出结果统计。
    /// </summary>
    public sealed class PipeStandardDwgExportResult
    {
        public bool Succeeded { get; set; }
        public string OutputPath { get; set; } = string.Empty;
        public DwgVersion TargetVersion { get; set; } = DwgVersion.AC1021;
        public string TargetVersionDisplayName { get; set; } = string.Empty;
        public int TotalExportedCount { get; set; }
        public int UpdatedCount { get; set; }
        public int ForceBoundPendingUpdateCount { get; set; }
        public int ForceBoundPendingCheckCount { get; set; }
        public int SkippedInvalidCount { get; set; }
        public int CreatedGroupCount { get; set; }
        public int MissingPlaceholderBlockCount { get; set; }
        public int MissingPlaceholderFieldCount { get; set; }
        public bool ExportedInBackground { get; set; }
        public bool WasCancelled { get; set; }
        public Dictionary<string, int> CountsByLayer { get; set; } =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public List<string> ExportedLayerNames { get; set; } = new List<string>();
        public string SummaryMessage { get; set; } = string.Empty;
    }

    /// <summary>
    /// 将属性编辑面板（PIPEATTR）中的新版管线及关联属性块导出为与上版数据标准一致的独立纯净 DWG：
    /// 1. 绝对零侵入源图：仅在 DocumentLock 下以只读事务提取源管线几何快照与块位置后立即释放，
    ///    全程不切换 HostApplicationServices.WorkingDatabase、不对源图调用 WblockCloneObjects，确保源图 DBMOD=0 且主视口零变色干扰；
    /// 2. 严格 5 个业务图层：仅包含默认 0 层与与上版数据一致的 5 个标准业务图层（待补测现状管 / 规划新建 / 规划改建 / 已核实需新增 / 属性），
    ///    同步上版图层样式、Standard 中文字体（arial.ttf）与 ws 块定义，不泄漏源图无关图层与垃圾 RegApp；
    /// 3. 三态全量导出：已更新项保留既有块位置与最新属性正常导出；待更新与待核查项仅在导出库内强制生成 ws 块并建立 1:1 CAD 编组与双向关联扩展数据；
    /// 4. 全部导出管线、属性块及正常属性文字统一为随层色（ByLayer）；强绑导出中缺失的必填属性字段自动填入 "???" 并仅将该缺值行标红（ACI 1）提示，同时自动将 *Active 视口居中对齐管线包围盒；
    /// 5. 完整支持 AutoCAD 2004～2019（含）全部 DWG 格式版本（AC1800 / AC1021 / AC1024 / AC1027 / AC1032）。
    /// </summary>
    public static class PipeStandardDwgExporter
    {
        /// <summary>
        /// 导出 DWG 中必填缺值字段写入 ws 属性块的统一占位标记（便于图面肉眼巡查与 FIND / QSELECT 一键检索）。
        /// </summary>
        public const string MissingRequiredPlaceholder = "???";

        /// <summary>
        /// AutoCAD 2004～2019（含）全部受支持的 DWG 格式版本清单（按新到旧排列，对应保存框 FilterIndex 1~5）。
        /// </summary>
        public static readonly IReadOnlyList<SupportedDwgVersionOption> SupportedVersions = new[]
        {
            new SupportedDwgVersionOption(DwgVersion.AC1032, "AutoCAD 2018/2019 图形", "AC1032"),
            new SupportedDwgVersionOption(DwgVersion.AC1027, "AutoCAD 2013~2017 图形", "AC1027"),
            new SupportedDwgVersionOption(DwgVersion.AC1024, "AutoCAD 2010~2012 图形", "AC1024"),
            new SupportedDwgVersionOption(DwgVersion.AC1021, "AutoCAD 2007~2009 图形", "AC1021"),
            new SupportedDwgVersionOption(DwgVersion.AC1800, "AutoCAD 2004~2006 图形", "AC1018")
        };

        /// <summary>
        /// 构造供 SaveFileDialog 使用的 2004～2019 多版本 DWG 过滤器字符串。
        /// </summary>
        public static string BuildSaveFileDialogFilter()
        {
            return string.Join("|", SupportedVersions.Select(v => v.FilterEntry));
        }

        /// <summary>
        /// 根据 1-based SaveFileDialog FilterIndex 解析对应的 DwgVersion 枚举（越界时回退 AutoCAD 2007~2009）。
        /// </summary>
        public static SupportedDwgVersionOption ResolveOptionByFilterIndex(int filterIndex)
        {
            int idx = filterIndex - 1;
            if (idx >= 0 && idx < SupportedVersions.Count)
                return SupportedVersions[idx];
            return FindOptionByVersion(DwgVersion.AC1021);
        }

        /// <summary>
        /// 根据 DwgVersion 查找显示选项（若原文件版本早于 2004 则回退 2004，新于 2018 则回退 2018/2019）。
        /// </summary>
        public static SupportedDwgVersionOption FindOptionByVersion(DwgVersion version)
        {
            for (int i = 0; i < SupportedVersions.Count; i++)
            {
                if (SupportedVersions[i].Version == version)
                    return SupportedVersions[i];
            }

            if ((int)version < (int)DwgVersion.AC1800)
                return SupportedVersions[SupportedVersions.Count - 1];

            return SupportedVersions[0];
        }

        /// <summary>
        /// 根据参考模板文件版本计算保存对话框默认选中的 1-based FilterIndex（优先对齐上版数据原文件版本）。
        /// </summary>
        public static int ResolveDefaultFilterIndex(string templateDwgPath = null, Database templateDb = null)
        {
            DwgVersion detected = DetectTemplateDwgVersion(templateDwgPath, templateDb);
            for (int i = 0; i < SupportedVersions.Count; i++)
            {
                if (SupportedVersions[i].Version == detected)
                    return i + 1;
            }
            return 4; // 默认 AC1021 (AutoCAD 2007~2009)
        }

        /// <summary>
        /// 探测参考模板 DWG 文件版本（优先读取磁盘前 6 字节版本头，毫秒级零加载开销）。
        /// </summary>
        public static DwgVersion DetectTemplateDwgVersion(string templateDwgPath = null, Database templateDb = null)
        {
            if (!string.IsNullOrWhiteSpace(templateDwgPath) && File.Exists(templateDwgPath))
            {
                try
                {
                    byte[] header = new byte[6];
                    using (var fs = new FileStream(templateDwgPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        if (fs.Read(header, 0, 6) == 6)
                        {
                            string tag = System.Text.Encoding.ASCII.GetString(header);
                            switch (tag)
                            {
                                case "AC1032": return DwgVersion.AC1032;
                                case "AC1027": return DwgVersion.AC1027;
                                case "AC1024": return DwgVersion.AC1024;
                                case "AC1021": return DwgVersion.AC1021;
                                case "AC1018": return DwgVersion.AC1800;
                            }
                        }
                    }
                }
                catch
                {
                    // 读取头失败时尝试从内存库回退
                }
            }

            if (templateDb != null && !templateDb.IsDisposed)
            {
                try
                {
                    return FindOptionByVersion(templateDb.OriginalFileVersion).Version;
                }
                catch
                {
                    // 忽略无原文件版本属性
                }
            }

            return DwgVersion.AC1021;
        }

        /// <summary>
        /// 执行零侵入标准成果 DWG 导出（支持前景原生 ProgressMeter 逐条推进与 ESC 中断，亦可拆分为采集包 + 独立后台进程执行）。
        /// </summary>
        public static PipeStandardDwgExportResult Export(
            Database sourceDb,
            PipeAttributeSnapshot snapshot,
            string outputPath,
            DwgVersion targetVersion,
            SpecialtyMaintenanceProfile profile = null,
            Database explicitTemplateDb = null,
            string explicitTemplateDwgPath = null,
            Action<string> progressStageCallback = null,
            ProgressContext progressContext = null,
            Action<int, int, string> progressDetailCallback = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var package = CaptureExportPackage(
                sourceDb,
                snapshot,
                outputPath,
                targetVersion,
                profile: profile,
                explicitTemplateDb: explicitTemplateDb,
                explicitTemplateDwgPath: explicitTemplateDwgPath,
                progressStageCallback: progressStageCallback,
                progressContext: progressContext,
                cancellationToken: cancellationToken);

            return BuildAndSaveFromPackage(
                package,
                progressStageCallback: progressStageCallback,
                progressContext: progressContext,
                progressDetailCallback: progressDetailCallback,
                cancellationToken: cancellationToken);
        }

        /// <summary>
        /// 阶段 1：在主线程只读采集源图管线几何、属性与上版模板元数据，生成可跨进程 JSON 序列化的纯数据包（绝不修改源图）。
        /// </summary>
        public static PipeStandardDwgExportPackage CaptureExportPackage(
            Database sourceDb,
            PipeAttributeSnapshot snapshot,
            string outputPath,
            DwgVersion targetVersion,
            SpecialtyMaintenanceProfile profile = null,
            Database explicitTemplateDb = null,
            string explicitTemplateDwgPath = null,
            Action<string> progressStageCallback = null,
            ProgressContext progressContext = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (sourceDb == null)
                throw new ArgumentNullException(nameof(sourceDb));
            if (snapshot == null || snapshot.Records == null || snapshot.Records.Count == 0)
                throw new InvalidOperationException("当前属性台账为空，无可导出的管线记录。");
            if (string.IsNullOrWhiteSpace(outputPath))
                throw new ArgumentException("导出目标 DWG 文件路径不能为空。", nameof(outputPath));

            string fullOutputPath = Path.GetFullPath(outputPath.Trim());
            string outDir = Path.GetDirectoryName(fullOutputPath);
            if (!string.IsNullOrEmpty(outDir) && !Directory.Exists(outDir))
            {
                Directory.CreateDirectory(outDir);
            }

            // 防止误覆盖当前正打开的源工作图文件
            string sourceFileName = SafeGetDatabaseFilename(sourceDb);
            if (!string.IsNullOrWhiteSpace(sourceFileName) &&
                string.Equals(Path.GetFullPath(sourceFileName), fullOutputPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("导出路径不能与当前正在编辑的图纸文件相同，请另存为新文件名。");
            }

            var versionOption = FindOptionByVersion(targetVersion);
            profile = profile ?? CadConfig.Maintenance.GetSpecialtyProfile();
            var standardLayers = ResolveFiveBusinessLayers(profile);
            string blockName = !string.IsNullOrWhiteSpace(profile.AttributeBlockName)
                ? profile.AttributeBlockName.Trim()
                : "ws";

            int recordCount = snapshot.Records.Count;
            if (progressContext != null)
            {
                progressContext.SetStage($"正在只读采集 {recordCount} 条源图管线几何", recordCount);
            }
            else
            {
                progressStageCallback?.Invoke($"正在只读采集 {recordCount} 条源图管线几何与上版模板...");
            }

            // 在 DocumentLock 下以纯只读事务提取全部源管线几何快照与块变换信息，绝不对源图执行写操作或 WblockCloneObjects
            var pipeSnapshots = new List<ExportPipeItemSnapshot>(recordCount);
            int skippedInvalid = 0;
            List<AttDefTemplateSnapshot> sourceWsAttDefs = null;

            using (WorkbenchXrefManager.AcquireDocumentLockIfNeeded(sourceDb))
            {
                using (OpenCloseTransaction trSrc = sourceDb.TransactionManager.StartOpenCloseTransaction())
                {
                    foreach (var rec in snapshot.Records)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        progressContext?.Step();

                        if (rec == null || rec.PipeId.IsNull || !rec.PipeId.IsValid || rec.PipeId.IsErased)
                        {
                            skippedInvalid++;
                            continue;
                        }

                        if (!(trSrc.GetObject(rec.PipeId, OpenMode.ForRead, false) is Entity pipeEnt) || pipeEnt.IsErased)
                        {
                            skippedInvalid++;
                            continue;
                        }

                        PipeGeometrySnapshot geom = CapturePipeGeometry(pipeEnt);
                        if (geom == null)
                        {
                            skippedInvalid++;
                            continue;
                        }

                        BlockPlacementInfo placement = null;
                        if (rec.HasBoundBlock &&
                            !rec.BlockId.IsNull &&
                            rec.BlockId.IsValid &&
                            !rec.BlockId.IsErased &&
                            WorkbenchXrefManager.IsSameDatabase(rec.BlockId.Database, sourceDb))
                        {
                            if (trSrc.GetObject(rec.BlockId, OpenMode.ForRead, false) is BlockReference srcBr && !srcBr.IsErased)
                            {
                                placement = new BlockPlacementInfo
                                {
                                    Position = ExportPoint3dDto.FromPoint(srcBr.Position),
                                    Rotation = srcBr.Rotation,
                                    ScaleFactors = ExportPoint3dDto.FromScale(srcBr.ScaleFactors)
                                };
                            }
                        }

                        var formattedAttributes = BuildExportAttributeValueMap(rec, out var missingAttributeTags);
                        pipeSnapshots.Add(new ExportPipeItemSnapshot
                        {
                            GroupState = (int)rec.GroupState,
                            Geometry = geom,
                            ExistingBlockPlacement = placement,
                            TargetPipeLayer = ResolveTargetPipeLayer(rec, standardLayers),
                            FormattedAttributes = formattedAttributes,
                            MissingAttributeTags = missingAttributeTags != null && missingAttributeTags.Count > 0
                                ? new List<string>(missingAttributeTags)
                                : new List<string>()
                        });
                    }

                    // 顺带只读提取源图 ws 块属性定义作为备选模板（不触发任何克隆）
                    sourceWsAttDefs = TryReadWsAttributeDefinitions(sourceDb, trSrc, blockName);
                }
            }

            if (pipeSnapshots.Count == 0)
                throw new InvalidOperationException("当前图纸未找到可供导出的有效管线图元。");

            // 只读采集上版模板库的图层样式、Standard 文字样式及 ws 块属性定义（绝不触碰源图，也不切换 WorkingDatabase）
            TemplateMetadataSnapshot templateMeta = ReadTemplateMetadata(
                sourceDb,
                explicitTemplateDb,
                explicitTemplateDwgPath,
                blockName,
                standardLayers,
                sourceWsAttDefs);

            return new PipeStandardDwgExportPackage
            {
                OutputPath = fullOutputPath,
                TargetVersion = (int)versionOption.Version,
                TargetVersionDisplayName = versionOption.DisplayName,
                BlockName = blockName,
                PendingSurveyLayer = standardLayers.PendingSurveyLayer,
                PlanNewLayer = standardLayers.PlanNewLayer,
                PlanExpandLayer = standardLayers.PlanExpandLayer,
                NewlyAddedLayer = standardLayers.NewlyAddedLayer,
                AttributeLayer = standardLayers.AttributeLayer,
                SkippedInvalidCount = skippedInvalid,
                TemplateMetadata = templateMeta,
                Items = pipeSnapshots
            };
        }

        /// <summary>
        /// 阶段 2：基于纯数据包在完全独立的内存 Database(true, true) 中原生构建标准成果 DWG 并保存（前景与后台进程共用同一份构建内核）。
        /// </summary>
        public static PipeStandardDwgExportResult BuildAndSaveFromPackage(
            PipeStandardDwgExportPackage package,
            Action<string> progressStageCallback = null,
            ProgressContext progressContext = null,
            Action<int, int, string> progressDetailCallback = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (package == null)
                throw new ArgumentNullException(nameof(package));
            if (package.Items == null || package.Items.Count == 0)
                throw new InvalidOperationException("导出数据包为空，无可写入的有效管线图元。");
            if (string.IsNullOrWhiteSpace(package.OutputPath))
                throw new ArgumentException("导出目标 DWG 文件路径不能为空。", nameof(package));

            string fullOutputPath = Path.GetFullPath(package.OutputPath.Trim());
            string outDir = Path.GetDirectoryName(fullOutputPath);
            if (!string.IsNullOrEmpty(outDir) && !Directory.Exists(outDir))
            {
                Directory.CreateDirectory(outDir);
            }

            var versionOption = FindOptionByVersion((DwgVersion)package.TargetVersion);
            var standardLayers = new FiveBusinessLayers(
                package.PendingSurveyLayer,
                package.PlanNewLayer,
                package.PlanExpandLayer,
                package.NewlyAddedLayer,
                package.AttributeLayer);
            string blockName = !string.IsNullOrWhiteSpace(package.BlockName) ? package.BlockName.Trim() : "ws";
            var templateMeta = package.TemplateMetadata ?? new TemplateMetadataSnapshot();
            if (templateMeta.WsAttributeDefinitions == null || templateMeta.WsAttributeDefinitions.Count == 0)
            {
                templateMeta.WsAttributeDefinitions = BuildDefaultWsAttributeDefinitions();
            }

            var result = new PipeStandardDwgExportResult
            {
                OutputPath = fullOutputPath,
                TargetVersion = versionOption.Version,
                TargetVersionDisplayName = versionOption.DisplayName,
                SkippedInvalidCount = package.SkippedInvalidCount
            };
            foreach (string pipeLayer in standardLayers.PipeLayerOrder)
            {
                result.CountsByLayer[pipeLayer] = 0;
            }

            int totalItems = package.Items.Count;
            // 总细粒度步数 = 写入管线与块 (totalItems) + 建立编组 (totalItems) + 保存收尾 (5% 等效权重)
            int overallUnits = Math.Max(1, totalItems * 2 + Math.Max(1, totalItems / 10));
            int reportStride = Math.Max(1, totalItems / 50);

            using (var exportDb = new Database(true, true))
            {
                cancellationToken.ThrowIfCancellationRequested();
                progressStageCallback?.Invoke("正在构建标准 5 业务图层、字体与属性块定义...");
                progressDetailCallback?.Invoke(0, overallUnits, "初始化标准图层与字体");

                ObjectId standardTextStyleId = ConfigureStandardTextStyle(exportDb, templateMeta.StandardStyle);
                Dictionary<string, ObjectId> standardLayerIds = EnsureFiveStandardLayers(exportDb, templateMeta.LayerStyles, standardLayers);
                ObjectId wsBlockDefId = CreateCleanWsBlockDefinition(exportDb, blockName, standardTextStyleId, templateMeta.WsAttributeDefinitions);

                if (progressContext != null)
                {
                    progressContext.SetStage($"正在写入 {totalItems} 条标准管线并绑定属性块", totalItems);
                }
                else
                {
                    progressStageCallback?.Invoke($"正在写入 {totalItems} 条标准管线并绑定属性块...");
                }

                var groupPairs = new List<(ObjectId PipeId, ObjectId BlockId, string PipeHandle, string BlockHandle)>(totalItems);
                Extents3d? overallExtents = null;
                double standardPipeWidth = templateMeta.StandardPipeWidth > 0 ? templateMeta.StandardPipeWidth : 3.0;

                using (Transaction tr = exportDb.TransactionManager.StartTransaction())
                {
                    BlockTable bt = (BlockTable)tr.GetObject(exportDb.BlockTableId, OpenMode.ForRead);
                    BlockTableRecord ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);
                    BlockTableRecord wsBlockDef = (BlockTableRecord)tr.GetObject(wsBlockDefId, OpenMode.ForRead);
                    ObjectId attrLayerId = standardLayerIds[standardLayers.AttributeLayer];
                    ObjectId byLayerLinetypeId = exportDb.ByLayerLinetype;
                    Color byLayerColor = Color.FromColorIndex(ColorMethod.ByLayer, 256);
                    Color missingFieldColor = Color.FromColorIndex(ColorMethod.ByAci, 1);

                    // 导出库仅注册标准图属关联 RegApp（不注册不残留临时作业状态 AppId）
                    PipeSpatialMatcher.EnsureRegAppRegistered(exportDb, tr);

                    // 预读 ws 块属性定义，避免每条管线重复打开同一批对象
                    var attDefs = new List<AttributeDefinition>();
                    foreach (ObjectId defId in wsBlockDef)
                    {
                        if (defId.IsNull || defId.IsErased) continue;
                        if (tr.GetObject(defId, OpenMode.ForRead, false) is AttributeDefinition attDef && !attDef.Constant)
                        {
                            attDefs.Add(attDef);
                        }
                    }

                    for (int idx = 0; idx < totalItems; idx++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        progressContext?.Step();

                        var item = package.Items[idx];
                        Entity newPipe = MaterializePipeEntity(item.Geometry, exportDb, standardPipeWidth);
                        if (newPipe == null)
                        {
                            result.SkippedInvalidCount++;
                            continue;
                        }

                        string targetPipeLayer = !string.IsNullOrWhiteSpace(item.TargetPipeLayer) && standardLayerIds.ContainsKey(item.TargetPipeLayer)
                            ? item.TargetPipeLayer
                            : standardLayers.NewlyAddedLayer;

                        newPipe.LayerId = standardLayerIds[targetPipeLayer];
                        newPipe.Color = byLayerColor;
                        newPipe.LinetypeId = byLayerLinetypeId;
                        newPipe.LineWeight = LineWeight.ByLayer;

                        ObjectId newPipeId = ms.AppendEntity(newPipe);
                        tr.AddNewlyCreatedDBObject(newPipe, true);

                        TryAccumulateExtents(newPipe, ref overallExtents);

                        // 确定 ws 块插入位置（已有绑定块保留原位，待更新/待核查强绑取管线外包框中心）
                        Point3d insertPos = item.ExistingBlockPlacement != null
                            ? item.ExistingBlockPlacement.Position.ToPoint()
                            : ResolveEntityExtentsCenter(newPipe);
                        double insertRot = item.ExistingBlockPlacement?.Rotation ?? 0.0;
                        Scale3d insertScale = item.ExistingBlockPlacement != null
                            ? item.ExistingBlockPlacement.ScaleFactors.ToScale()
                            : new Scale3d(1.0, 1.0, 1.0);

                        var br = new BlockReference(insertPos, wsBlockDefId)
                        {
                            Rotation = insertRot,
                            ScaleFactors = insertScale
                        };
                        br.SetDatabaseDefaults(exportDb);
                        br.LayerId = attrLayerId;
                        br.Color = byLayerColor;
                        br.LinetypeId = byLayerLinetypeId;
                        br.LineWeight = LineWeight.ByLayer;

                        ObjectId newBlockId = ms.AppendEntity(br);
                        tr.AddNewlyCreatedDBObject(br, true);

                        var missingSet = item.MissingAttributeTags != null && item.MissingAttributeTags.Count > 0
                            ? new HashSet<string>(item.MissingAttributeTags, StringComparer.OrdinalIgnoreCase)
                            : null;
                        var formattedMap = item.FormattedAttributes != null
                            ? new Dictionary<string, string>(item.FormattedAttributes, StringComparer.OrdinalIgnoreCase)
                            : null;

                        int blockMissingCount = 0;
                        for (int k = 0; k < attDefs.Count; k++)
                        {
                            AttributeDefinition attDef = attDefs[k];
                            var attRef = new AttributeReference();
                            attRef.SetDatabaseDefaults(exportDb);
                            attRef.SetAttributeFromBlock(attDef, br.BlockTransform);
                            attRef.TextStyleId = standardTextStyleId;
                            attRef.LayerId = attrLayerId;
                            attRef.Color = byLayerColor;
                            attRef.LinetypeId = byLayerLinetypeId;
                            attRef.LineWeight = LineWeight.ByLayer;

                            string tag = attDef.Tag?.Trim() ?? string.Empty;
                            bool isMissingField = !string.IsNullOrEmpty(tag) &&
                                                  missingSet != null &&
                                                  missingSet.Contains(tag);
                            if (isMissingField)
                            {
                                attRef.TextString = MissingRequiredPlaceholder;
                                attRef.Color = missingFieldColor;
                                blockMissingCount++;
                            }
                            else if (!string.IsNullOrEmpty(tag) &&
                                     formattedMap != null &&
                                     formattedMap.TryGetValue(tag, out string formattedVal))
                            {
                                attRef.TextString = formattedVal ?? string.Empty;
                            }
                            else if (string.IsNullOrEmpty(attRef.TextString))
                            {
                                attRef.TextString = string.Equals(tag, "SHAPE_TYPE", StringComparison.OrdinalIgnoreCase)
                                    ? "LINE"
                                    : "0";
                            }

                            br.AttributeCollection.AppendAttribute(attRef);
                            tr.AddNewlyCreatedDBObject(attRef, true);
                        }

                        if (blockMissingCount > 0)
                        {
                            result.MissingPlaceholderBlockCount++;
                            result.MissingPlaceholderFieldCount += blockMissingCount;
                        }

                        // 在导出库中写入指向新句柄的双向关联扩展数据
                        string newPipeHandle = newPipe.Handle.ToString();
                        string newBlockHandle = br.Handle.ToString();
                        PipeSpatialMatcher.WriteLinkedHandleToXData(newPipe, newBlockHandle);
                        PipeSpatialMatcher.WriteLinkedHandleToXData(br, newPipeHandle);

                        groupPairs.Add((newPipeId, newBlockId, newPipeHandle, newBlockHandle));

                        result.TotalExportedCount++;
                        result.CountsByLayer[targetPipeLayer] =
                            (result.CountsByLayer.TryGetValue(targetPipeLayer, out int lc) ? lc : 0) + 1;

                        switch ((PipeAttributeGroupState)item.GroupState)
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

                        if (progressDetailCallback != null && ((idx + 1) % reportStride == 0 || idx + 1 == totalItems))
                        {
                            progressDetailCallback(idx + 1, overallUnits, $"写入管线与属性块 ({idx + 1}/{totalItems})");
                        }
                    }

                    tr.Commit();
                }

                // 独立事务在导出库中建立 1:1 CAD 编组（Group）
                if (progressContext != null)
                {
                    progressContext.SetStage($"正在建立 {groupPairs.Count} 组图属 1:1 编组", Math.Max(1, groupPairs.Count));
                }
                else
                {
                    progressStageCallback?.Invoke($"正在建立 {groupPairs.Count} 组图属 1:1 编组...");
                }

                using (Transaction trGrp = exportDb.TransactionManager.StartTransaction())
                {
                    DBDictionary groupDict = (DBDictionary)trGrp.GetObject(exportDb.GroupDictionaryId, OpenMode.ForWrite);
                    for (int i = 0; i < groupPairs.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        progressContext?.Step();

                        var gp = groupPairs[i];
                        string baseName = $"PIPE_STD_{gp.PipeHandle}_{gp.BlockHandle}";
                        string grpName = baseName;
                        int suffix = 1;
                        while (groupDict.Contains(grpName))
                        {
                            grpName = $"{baseName}_{suffix++}";
                        }

                        var grp = new Group($"管线[{gp.PipeHandle}]-属性块[{gp.BlockHandle}]", selectable: true);
                        groupDict.SetAt(grpName, grp);
                        trGrp.AddNewlyCreatedDBObject(grp, true);

                        using (var members = new ObjectIdCollection { gp.PipeId, gp.BlockId })
                        {
                            grp.Append(members);
                        }
                        result.CreatedGroupCount++;

                        if (progressDetailCallback != null && ((i + 1) % reportStride == 0 || i + 1 == groupPairs.Count))
                        {
                            progressDetailCallback(totalItems + i + 1, overallUnits, $"建立图属编组 ({i + 1}/{groupPairs.Count})");
                        }
                    }
                    trGrp.Commit();
                }

                // 更新图形范围与 *Active 视口居中，校验图层表纯净度并按目标版本保存
                cancellationToken.ThrowIfCancellationRequested();
                if (progressContext != null)
                {
                    progressContext.SetStage("正在配置视口范围并保存 DWG 文件", 2);
                    progressContext.Step();
                }
                else
                {
                    progressStageCallback?.Invoke("正在配置视口范围并保存 DWG 文件...");
                }
                progressDetailCallback?.Invoke(totalItems * 2, overallUnits, "正在保存 DWG 文件");

                ConfigureActiveViewportToExtents(exportDb, overallExtents);
                result.ExportedLayerNames = ReadAllLayerNames(exportDb);

                exportDb.SaveAs(fullOutputPath, versionOption.Version);
                progressContext?.Step();
                progressDetailCallback?.Invoke(overallUnits, overallUnits, "导出完成");
                result.Succeeded = true;

                int forceBoundTotal = result.ForceBoundPendingUpdateCount + result.ForceBoundPendingCheckCount;
                string missingSuffix = result.MissingPlaceholderFieldCount > 0
                    ? $"，其中 {result.MissingPlaceholderBlockCount} 块共 {result.MissingPlaceholderFieldCount} 项缺值已红字标 \"{MissingRequiredPlaceholder}\""
                    : string.Empty;
                result.SummaryMessage = forceBoundTotal > 0
                    ? $"已导出 {result.TotalExportedCount} 条管线（已更新 {result.UpdatedCount} · 导出时强绑待更新 {result.ForceBoundPendingUpdateCount} / 待核查 {result.ForceBoundPendingCheckCount}{missingSuffix}，格式 {result.TargetVersionDisplayName}）→ {Path.GetFileName(fullOutputPath)}"
                    : $"已导出 {result.TotalExportedCount} 条标准管线（格式 {result.TargetVersionDisplayName}{missingSuffix}）→ {Path.GetFileName(fullOutputPath)}";
            }

            return result;
        }

        private static FiveBusinessLayers ResolveFiveBusinessLayers(SpecialtyMaintenanceProfile profile)
        {
            string prefix = $"0{(!string.IsNullOrWhiteSpace(profile?.SpecialtyName) ? profile.SpecialtyName.Trim() : "污水")}-";
            string pendingSurvey = !string.IsNullOrWhiteSpace(profile?.PreviousPendingSurveyLayer)
                ? profile.PreviousPendingSurveyLayer.Trim()
                : prefix + "待补测现状管";

            string planNew = profile?.PreviousPipeLayers?.FirstOrDefault(l =>
                !string.IsNullOrWhiteSpace(l) && l.IndexOf("规划新建", StringComparison.OrdinalIgnoreCase) >= 0)?.Trim()
                ?? (prefix + "规划新建");

            string planExpand = profile?.PreviousPipeLayers?.FirstOrDefault(l =>
                !string.IsNullOrWhiteSpace(l) &&
                (l.IndexOf("规划改建", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 l.IndexOf("规划扩建", StringComparison.OrdinalIgnoreCase) >= 0))?.Trim()
                ?? (prefix + "规划改建");

            string newlyAdded = !string.IsNullOrWhiteSpace(profile?.ResultNewlyAddedLayer)
                ? profile.ResultNewlyAddedLayer.Trim()
                : (profile?.PreviousPipeLayers?.FirstOrDefault(l =>
                    !string.IsNullOrWhiteSpace(l) && l.IndexOf("已核实需新增", StringComparison.OrdinalIgnoreCase) >= 0)?.Trim()
                    ?? (prefix + "已核实需新增"));

            string attrLayer = !string.IsNullOrWhiteSpace(profile?.AttributeLayer)
                ? profile.AttributeLayer.Trim()
                : prefix + "属性";

            return new FiveBusinessLayers(pendingSurvey, planNew, planExpand, newlyAdded, attrLayer);
        }

        /// <summary>
        /// 按上版数据标准映射单条管线的目标业务图层。
        /// </summary>
        internal static string ResolveTargetPipeLayer(PipeAttributeRecord rec, FiveBusinessLayers layers)
        {
            string srcLayer = (rec?.LayerName ?? string.Empty).Trim();
            if (string.Equals(srcLayer, layers.NewlyAddedLayer, StringComparison.OrdinalIgnoreCase))
                return layers.NewlyAddedLayer;

            string ghztRaw = rec?.GetField("GHZT")?.Value?.Trim() ?? string.Empty;
            string ghztDisplay = PipeAttributeSchemaReader.FormatForCadBlock("GHZT", ghztRaw)?.Trim() ?? string.Empty;

            if (string.Equals(ghztRaw, "1", StringComparison.OrdinalIgnoreCase) ||
                ghztDisplay.IndexOf("规划新建", StringComparison.OrdinalIgnoreCase) >= 0 ||
                ghztDisplay.IndexOf("新建", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return layers.PlanNewLayer;
            }

            if (string.Equals(ghztRaw, "2", StringComparison.OrdinalIgnoreCase) ||
                ghztDisplay.IndexOf("规划改建", StringComparison.OrdinalIgnoreCase) >= 0 ||
                ghztDisplay.IndexOf("改建", StringComparison.OrdinalIgnoreCase) >= 0 ||
                ghztDisplay.IndexOf("扩建", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return layers.PlanExpandLayer;
            }

            if (string.Equals(ghztRaw, "3", StringComparison.OrdinalIgnoreCase) ||
                ghztDisplay.IndexOf("待补测现状", StringComparison.OrdinalIgnoreCase) >= 0 ||
                ghztDisplay.IndexOf("现状", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return layers.PendingSurveyLayer;
            }

            if (ghztDisplay.IndexOf("已核实需新增", StringComparison.OrdinalIgnoreCase) >= 0)
                return layers.NewlyAddedLayer;

            // 回退：当待核查管线 GHZT 为空时，按原图层名推断对应上版业务图层
            if (srcLayer.IndexOf("新建", StringComparison.OrdinalIgnoreCase) >= 0)
                return layers.PlanNewLayer;
            if (srcLayer.IndexOf("扩建", StringComparison.OrdinalIgnoreCase) >= 0 ||
                srcLayer.IndexOf("改建", StringComparison.OrdinalIgnoreCase) >= 0)
                return layers.PlanExpandLayer;
            if (srcLayer.IndexOf("现状", StringComparison.OrdinalIgnoreCase) >= 0)
                return layers.PendingSurveyLayer;

            return layers.NewlyAddedLayer;
        }

        private static Dictionary<string, string> BuildExportAttributeValueMap(
            PipeAttributeRecord rec,
            out HashSet<string> missingAttributeTags)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            missingAttributeTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (rec?.Fields == null)
                return map;

            foreach (var field in rec.Fields)
            {
                if (field == null || string.IsNullOrWhiteSpace(field.Tag))
                    continue;

                string tag = field.Tag.Trim();
                string formatted = PipeAttributeSchemaReader.FormatForCadBlock(tag, field.Value);
                bool isMissingRequired = (field.IsRequired || field.State == PipeAttributeFieldState.MissingOrConflict) &&
                                         IsMissingExportValue(tag, formatted);
                if (isMissingRequired)
                {
                    formatted = MissingRequiredPlaceholder;
                    missingAttributeTags.Add(tag);
                }
                else if (string.IsNullOrEmpty(formatted) && !field.IsRequired)
                {
                    formatted = string.Equals(tag, "SHAPE_TYPE", StringComparison.OrdinalIgnoreCase) ? "LINE" : "0";
                }
                map[tag] = formatted ?? string.Empty;
            }
            return map;
        }

        private static bool IsMissingExportValue(string tag, string formattedValue)
        {
            if (string.IsNullOrWhiteSpace(formattedValue))
                return true;

            string trimmed = formattedValue.Trim();
            if (string.Equals(trimmed, MissingRequiredPlaceholder, StringComparison.Ordinal))
                return true;

            if (string.Equals(tag, "WIDTH", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(tag, "LEN", StringComparison.OrdinalIgnoreCase))
            {
                if (double.TryParse(
                        trimmed,
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out double num) &&
                    num <= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static PipeGeometrySnapshot CapturePipeGeometry(Entity ent)
        {
            if (ent == null || ent.IsErased)
                return null;

            if (ent is Polyline pl && pl.NumberOfVertices >= 2)
            {
                var verts = new List<PolylineVertexSnapshot>(pl.NumberOfVertices);
                for (int i = 0; i < pl.NumberOfVertices; i++)
                {
                    Point2d pt = pl.GetPoint2dAt(i);
                    verts.Add(new PolylineVertexSnapshot
                    {
                        X = pt.X,
                        Y = pt.Y,
                        Bulge = pl.GetBulgeAt(i),
                        StartWidth = pl.GetStartWidthAt(i),
                        EndWidth = pl.GetEndWidthAt(i)
                    });
                }

                double constWidth = 0.0;
                bool hasConstWidth = false;
                try
                {
                    constWidth = pl.ConstantWidth;
                    hasConstWidth = true;
                }
                catch
                {
                    // 变宽多段线读取 ConstantWidth 会抛出异常，保留逐顶点起止宽度即可
                }

                return new PipeGeometrySnapshot
                {
                    Kind = PipeGeometryKind.LwPolyline,
                    Vertices = verts,
                    Closed = pl.Closed,
                    Elevation = pl.Elevation,
                    Thickness = pl.Thickness,
                    Normal = ExportPoint3dDto.FromVector(pl.Normal),
                    HasConstantWidth = hasConstWidth,
                    ConstantWidth = constWidth,
                    LinetypeScale = pl.LinetypeScale > 0 ? pl.LinetypeScale : 1.0
                };
            }

            if (ent is Line ln)
            {
                return new PipeGeometrySnapshot
                {
                    Kind = PipeGeometryKind.Line,
                    StartPoint = ExportPoint3dDto.FromPoint(ln.StartPoint),
                    EndPoint = ExportPoint3dDto.FromPoint(ln.EndPoint),
                    Thickness = ln.Thickness,
                    Normal = ExportPoint3dDto.FromVector(ln.Normal),
                    LinetypeScale = ln.LinetypeScale > 0 ? ln.LinetypeScale : 1.0
                };
            }

            if (ent is Arc arc)
            {
                return new PipeGeometrySnapshot
                {
                    Kind = PipeGeometryKind.Arc,
                    Center = ExportPoint3dDto.FromPoint(arc.Center),
                    Radius = arc.Radius,
                    StartAngle = arc.StartAngle,
                    EndAngle = arc.EndAngle,
                    Thickness = arc.Thickness,
                    Normal = ExportPoint3dDto.FromVector(arc.Normal),
                    LinetypeScale = arc.LinetypeScale > 0 ? arc.LinetypeScale : 1.0
                };
            }

            if (ent is Curve curve)
            {
                // 罕见曲线类型（如 Spline / Polyline2d / Polyline3d）离散转为标准二维多段线，避免携带源图复杂对象依赖
                try
                {
                    double startParam = curve.StartParam;
                    double endParam = curve.EndParam;
                    int segs = 16;
                    var verts = new List<PolylineVertexSnapshot>(segs + 1);
                    for (int i = 0; i <= segs; i++)
                    {
                        double t = startParam + (endParam - startParam) * i / segs;
                        Point3d p = curve.GetPointAtParameter(t);
                        verts.Add(new PolylineVertexSnapshot { X = p.X, Y = p.Y });
                    }
                    return new PipeGeometrySnapshot
                    {
                        Kind = PipeGeometryKind.LwPolyline,
                        Vertices = verts,
                        Closed = curve.Closed,
                        LinetypeScale = curve.LinetypeScale > 0 ? curve.LinetypeScale : 1.0
                    };
                }
                catch
                {
                    return null;
                }
            }

            return null;
        }

        private static Entity MaterializePipeEntity(PipeGeometrySnapshot geom, Database exportDb, double standardPipeWidth)
        {
            if (geom == null)
                return null;

            double targetWidth = standardPipeWidth > 0 ? standardPipeWidth : 3.0;
            Vector3d normalVec = geom.Normal.ToVector();
            if (normalVec.IsZeroLength())
                normalVec = Vector3d.ZAxis;

            switch (geom.Kind)
            {
                case PipeGeometryKind.LwPolyline:
                {
                    if (geom.Vertices == null || geom.Vertices.Count < 2)
                        return null;
                    var pl = new Polyline(geom.Vertices.Count);
                    pl.SetDatabaseDefaults(exportDb);
                    pl.Normal = normalVec;
                    pl.Elevation = geom.Elevation;
                    pl.Thickness = geom.Thickness;
                    for (int i = 0; i < geom.Vertices.Count; i++)
                    {
                        var v = geom.Vertices[i];
                        pl.AddVertexAt(i, new Point2d(v.X, v.Y), v.Bulge, targetWidth, targetWidth);
                    }
                    pl.Closed = geom.Closed;
                    pl.ConstantWidth = targetWidth;
                    pl.LinetypeScale = 1.0;
                    return pl;
                }

                case PipeGeometryKind.Line:
                {
                    var ln = new Line(geom.StartPoint.ToPoint(), geom.EndPoint.ToPoint());
                    ln.SetDatabaseDefaults(exportDb);
                    ln.Normal = normalVec;
                    ln.Thickness = geom.Thickness;
                    ln.LinetypeScale = 1.0;
                    return ln;
                }

                case PipeGeometryKind.Arc:
                {
                    var arc = new Arc(
                        geom.Center.ToPoint(),
                        normalVec,
                        geom.Radius,
                        geom.StartAngle,
                        geom.EndAngle);
                    arc.SetDatabaseDefaults(exportDb);
                    arc.Thickness = geom.Thickness;
                    arc.LinetypeScale = 1.0;
                    return arc;
                }

                default:
                    return null;
            }
        }

        private static TemplateMetadataSnapshot ReadTemplateMetadata(
            Database sourceDb,
            Database explicitTemplateDb,
            string explicitTemplateDwgPath,
            string blockName,
            FiveBusinessLayers layers,
            List<AttDefTemplateSnapshot> sourceWsAttDefs)
        {
            var meta = new TemplateMetadataSnapshot();

            Database ownedSideDb = null;
            Database templateDb = ResolveTemplateDatabase(sourceDb, explicitTemplateDb, explicitTemplateDwgPath, out ownedSideDb);
            try
            {
                if (templateDb != null && !templateDb.IsDisposed)
                {
                    using (OpenCloseTransaction tr = templateDb.TransactionManager.StartOpenCloseTransaction())
                    {
                        meta.LayerStyles = ReadTemplateLayerStylesInTransaction(templateDb, tr, layers.AllFiveLayers);
                        meta.StandardStyle = TryReadStandardTextStyle(templateDb, tr);
                        meta.WsAttributeDefinitions = TryReadWsAttributeDefinitions(templateDb, tr, blockName);
                        meta.StandardPipeWidth = TryReadTemplateStandardPipeWidth(templateDb, tr, layers.PipeLayerOrder);
                    }
                }
            }
            catch
            {
                // 模板读取异常时安全回退内置标准定义
            }
            finally
            {
                if (ownedSideDb != null)
                {
                    try { ownedSideDb.Dispose(); } catch { }
                }
            }

            if (meta.WsAttributeDefinitions == null || meta.WsAttributeDefinitions.Count == 0)
            {
                meta.WsAttributeDefinitions = sourceWsAttDefs != null && sourceWsAttDefs.Count > 0
                    ? sourceWsAttDefs
                    : BuildDefaultWsAttributeDefinitions();
            }

            return meta;
        }

        private static double TryReadTemplateStandardPipeWidth(
            Database templateDb,
            Transaction tr,
            IReadOnlyList<string> pipeLayers)
        {
            const double defaultStandardWidth = 3.0;
            try
            {
                var layerSet = new HashSet<string>(pipeLayers, StringComparer.OrdinalIgnoreCase);
                BlockTable bt = tr.GetObject(templateDb.BlockTableId, OpenMode.ForRead) as BlockTable;
                if (bt == null || !bt.Has(BlockTableRecord.ModelSpace))
                    return defaultStandardWidth;

                BlockTableRecord ms = tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead) as BlockTableRecord;
                if (ms == null)
                    return defaultStandardWidth;

                var widthHistogram = new Dictionary<double, int>();
                int sampled = 0;
                foreach (ObjectId id in ms)
                {
                    if (id.IsNull || id.IsErased) continue;
                    if (tr.GetObject(id, OpenMode.ForRead, false) is Polyline pl &&
                        !pl.IsErased &&
                        layerSet.Contains(pl.Layer ?? string.Empty))
                    {
                        double w = 0.0;
                        try
                        {
                            w = pl.ConstantWidth;
                        }
                        catch
                        {
                            if (pl.NumberOfVertices > 0)
                                w = pl.GetStartWidthAt(0);
                        }

                        if (w > 1e-4)
                        {
                            double rounded = Math.Round(w, 3);
                            widthHistogram[rounded] = (widthHistogram.TryGetValue(rounded, out int cnt) ? cnt : 0) + 1;
                            sampled++;
                            if (sampled >= 50)
                                break;
                        }
                    }
                }

                if (widthHistogram.Count > 0)
                {
                    return widthHistogram.OrderByDescending(kv => kv.Value).First().Key;
                }
            }
            catch
            {
                // 回退默认标准宽度 3.0
            }

            return defaultStandardWidth;
        }

        private static Database ResolveTemplateDatabase(
            Database sourceDb,
            Database explicitTemplateDb,
            string explicitTemplateDwgPath,
            out Database ownedSideDb)
        {
            ownedSideDb = null;

            if (explicitTemplateDb != null && !explicitTemplateDb.IsDisposed)
                return explicitTemplateDb;

            string dwgPath = explicitTemplateDwgPath;
            if (string.IsNullOrWhiteSpace(dwgPath))
            {
                var session = DocumentSessionManager.TryGetSession(sourceDb);
                var prevSource = session?.DatasetContext?.PreviousDataSource;
                if (prevSource?.InMemoryDatabase != null && !prevSource.InMemoryDatabase.IsDisposed)
                    return prevSource.InMemoryDatabase;

                dwgPath = !string.IsNullOrWhiteSpace(prevSource?.FilePath)
                    ? prevSource.FilePath
                    : CadConfig.DataSources?.LastPreviousDataDwgPath;
            }

            if (!string.IsNullOrWhiteSpace(dwgPath) && File.Exists(dwgPath))
            {
                try
                {
                    var sideDb = new Database(false, true);
                    sideDb.ReadDwgFile(dwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                    sideDb.CloseInput(true);
                    ownedSideDb = sideDb;
                    return sideDb;
                }
                catch
                {
                    // 读取模板文件失败时优雅回退
                }
            }

            return null;
        }

        private static Dictionary<string, TemplateLayerStyle> ReadTemplateLayerStylesInTransaction(
            Database templateDb,
            Transaction tr,
            IReadOnlyList<string> targetLayerNames)
        {
            var result = new Dictionary<string, TemplateLayerStyle>(StringComparer.OrdinalIgnoreCase);
            var targetSet = new HashSet<string>(targetLayerNames, StringComparer.OrdinalIgnoreCase);
            LayerTable lt = tr.GetObject(templateDb.LayerTableId, OpenMode.ForRead) as LayerTable;
            if (lt == null)
                return result;

            foreach (ObjectId lid in lt)
            {
                if (lid.IsNull || lid.IsErased) continue;
                if (!(tr.GetObject(lid, OpenMode.ForRead, false) is LayerTableRecord ltr))
                    continue;

                string name = ltr.Name?.Trim();
                if (string.IsNullOrEmpty(name) || !targetSet.Contains(name))
                    continue;

                result[name] = new TemplateLayerStyle
                {
                    Color = ExportColorDto.FromColor(ltr.Color),
                    LineWeight = (int)ltr.LineWeight
                };
            }
            return result;
        }

        private static TextStyleSnapshot TryReadStandardTextStyle(Database db, Transaction tr)
        {
            TextStyleTable tst = tr.GetObject(db.TextStyleTableId, OpenMode.ForRead) as TextStyleTable;
            if (tst == null || !tst.Has("Standard"))
                return null;

            if (tr.GetObject(tst["Standard"], OpenMode.ForRead, false) is TextStyleTableRecord tsr)
            {
                return new TextStyleSnapshot
                {
                    FileName = tsr.FileName ?? string.Empty,
                    BigFontFileName = tsr.BigFontFileName ?? string.Empty,
                    Font = ExportFontDto.FromFontDescriptor(tsr.Font),
                    PriorSize = tsr.PriorSize > 0 ? tsr.PriorSize : 2.5,
                    XScale = tsr.XScale > 0 ? tsr.XScale : 1.0
                };
            }
            return null;
        }

        private static List<AttDefTemplateSnapshot> TryReadWsAttributeDefinitions(Database db, Transaction tr, string blockName)
        {
            BlockTable bt = tr.GetObject(db.BlockTableId, OpenMode.ForRead) as BlockTable;
            if (bt == null || !bt.Has(blockName))
                return null;

            BlockTableRecord btr = tr.GetObject(bt[blockName], OpenMode.ForRead, false) as BlockTableRecord;
            if (btr == null)
                return null;

            var list = new List<AttDefTemplateSnapshot>();
            foreach (ObjectId id in btr)
            {
                if (id.IsNull || id.IsErased) continue;
                if (tr.GetObject(id, OpenMode.ForRead, false) is AttributeDefinition ad && !ad.Constant)
                {
                    list.Add(new AttDefTemplateSnapshot
                    {
                        Tag = ad.Tag?.Trim() ?? string.Empty,
                        Prompt = ad.Prompt ?? ad.Tag ?? string.Empty,
                        DefaultText = ad.TextString ?? string.Empty,
                        Position = ExportPoint3dDto.FromPoint(ad.Position),
                        AlignmentPoint = ExportPoint3dDto.FromPoint(ad.AlignmentPoint),
                        HorizontalMode = (int)ad.HorizontalMode,
                        VerticalMode = (int)ad.VerticalMode,
                        Height = ad.Height > 0 ? ad.Height : 2.5,
                        Rotation = ad.Rotation,
                        WidthFactor = ad.WidthFactor > 0 ? ad.WidthFactor : 1.0,
                        Oblique = ad.Oblique,
                        Invisible = ad.Invisible,
                        Preset = ad.Preset,
                        Verifiable = ad.Verifiable,
                        LockPositionInBlock = ad.LockPositionInBlock
                    });
                }
            }

            return list.Count > 0 ? list : null;
        }

        private static List<AttDefTemplateSnapshot> BuildDefaultWsAttributeDefinitions()
        {
            var schemas = PipeAttributeSchemaReader.CreateDefaultSchemas();
            var list = new List<AttDefTemplateSnapshot>(schemas.Count);
            double y = 35.625;
            foreach (var s in schemas)
            {
                list.Add(new AttDefTemplateSnapshot
                {
                    Tag = s.Tag,
                    Prompt = s.Tag,
                    DefaultText = string.Equals(s.Tag, "SHAPE_TYPE", StringComparison.OrdinalIgnoreCase) ? "LINE" : "0",
                    Position = new ExportPoint3dDto { X = 0, Y = y, Z = 0 },
                    Height = 2.5,
                    WidthFactor = 1.0
                });
                y -= 3.75;
            }
            return list;
        }

        private static ObjectId ConfigureStandardTextStyle(Database exportDb, TextStyleSnapshot styleSnap)
        {
            ObjectId standardStyleId;
            var extraStyleIds = new ObjectIdCollection();

            using (Transaction tr = exportDb.TransactionManager.StartTransaction())
            {
                TextStyleTable tst = (TextStyleTable)tr.GetObject(exportDb.TextStyleTableId, OpenMode.ForRead);
                standardStyleId = tst["Standard"];
                TextStyleTableRecord stdRec = (TextStyleTableRecord)tr.GetObject(standardStyleId, OpenMode.ForWrite);
                ApplyTrueTypeFontToStyle(stdRec, styleSnap);

                // 同时将新建数据库自带的其他文字样式（如 Annotative 默认指向 txt.shx）先同步为 TrueType 字体并尝试清理，
                // 彻底消除打开图纸时因 txt.shx 触发的目录/支持路径字体搜索
                foreach (ObjectId sid in tst)
                {
                    if (sid.IsNull || sid.IsErased || sid == standardStyleId)
                        continue;

                    if (tr.GetObject(sid, OpenMode.ForWrite, false) is TextStyleTableRecord otherRec)
                    {
                        ApplyTrueTypeFontToStyle(otherRec, styleSnap);
                        extraStyleIds.Add(sid);
                    }
                }

                exportDb.Textstyle = standardStyleId;
                tr.Commit();
            }

            if (extraStyleIds.Count > 0)
            {
                exportDb.Purge(extraStyleIds);
                if (extraStyleIds.Count > 0)
                {
                    using (Transaction trPurge = exportDb.TransactionManager.StartTransaction())
                    {
                        foreach (ObjectId sid in extraStyleIds)
                        {
                            if (sid.IsNull || sid.IsErased) continue;
                            DBObject obj = trPurge.GetObject(sid, OpenMode.ForWrite, false);
                            obj?.Erase();
                        }
                        trPurge.Commit();
                    }
                }
            }

            return standardStyleId;
        }

        private static void ApplyTrueTypeFontToStyle(TextStyleTableRecord tsr, TextStyleSnapshot styleSnap)
        {
            bool appliedFromTemplate = false;
            if (styleSnap != null)
            {
                if (styleSnap.Font != null && !string.IsNullOrWhiteSpace(styleSnap.Font.TypeFace))
                {
                    tsr.Font = styleSnap.Font.ToFontDescriptor();
                    appliedFromTemplate = true;
                }
                else if (!string.IsNullOrWhiteSpace(styleSnap.FileName) &&
                         !string.Equals(styleSnap.FileName, "txt", StringComparison.OrdinalIgnoreCase) &&
                         !string.Equals(styleSnap.FileName, "txt.shx", StringComparison.OrdinalIgnoreCase))
                {
                    tsr.FileName = styleSnap.FileName;
                    tsr.BigFontFileName = styleSnap.BigFontFileName ?? string.Empty;
                    appliedFromTemplate = true;
                }

                if (styleSnap.PriorSize > 0)
                    tsr.PriorSize = styleSnap.PriorSize;
                if (styleSnap.XScale > 0)
                    tsr.XScale = styleSnap.XScale;
            }

            if (!appliedFromTemplate)
            {
                // 默认对齐上版数据.dwg 的 TrueType Arial 字体，彻底避免缺少 SHX/大字体导致的中文乱码或搜索弹窗
                tsr.FileName = "arial.ttf";
                tsr.BigFontFileName = string.Empty;
                tsr.Font = new FontDescriptor("Arial", false, false, 0, 0);
                tsr.PriorSize = 2.5;
            }
        }

        private static Dictionary<string, ObjectId> EnsureFiveStandardLayers(
            Database exportDb,
            Dictionary<string, TemplateLayerStyle> templateStyles,
            FiveBusinessLayers layers)
        {
            var layerIds = new Dictionary<string, ObjectId>(StringComparer.OrdinalIgnoreCase);
            using (Transaction tr = exportDb.TransactionManager.StartTransaction())
            {
                LayerTable lt = (LayerTable)tr.GetObject(exportDb.LayerTableId, OpenMode.ForWrite);
                foreach (string layerName in layers.AllFiveLayers)
                {
                    TemplateLayerStyle style = null;
                    templateStyles?.TryGetValue(layerName, out style);

                    ObjectId lid;
                    LayerTableRecord ltr;
                    if (lt.Has(layerName))
                    {
                        lid = lt[layerName];
                        ltr = (LayerTableRecord)tr.GetObject(lid, OpenMode.ForWrite);
                    }
                    else
                    {
                        ltr = new LayerTableRecord { Name = layerName };
                        lid = lt.Add(ltr);
                        tr.AddNewlyCreatedDBObject(ltr, true);
                    }

                    // 属性层统一使用标准白色（ACI 7），使随层（ByLayer）的 ws 属性块文字与上版数据中白色属性文字一致
                    if (string.Equals(layerName, layers.AttributeLayer, StringComparison.OrdinalIgnoreCase))
                    {
                        ltr.Color = Color.FromColorIndex(ColorMethod.ByAci, 7);
                    }
                    else
                    {
                        ltr.Color = style?.Color != null ? style.Color.ToColor() : ResolveDefaultLayerColor(layerName, layers);
                    }
                    ltr.LineWeight = style != null ? (LineWeight)style.LineWeight : LineWeight.ByLineWeightDefault;
                    ltr.IsOff = false;
                    ltr.IsFrozen = false;
                    ltr.IsLocked = false;
                    ltr.IsPlottable = true;

                    layerIds[layerName] = lid;
                }

                exportDb.Clayer = lt["0"];
                tr.Commit();
            }

            return layerIds;
        }

        private static ObjectId CreateCleanWsBlockDefinition(
            Database exportDb,
            string blockName,
            ObjectId standardTextStyleId,
            List<AttDefTemplateSnapshot> attDefs)
        {
            using (Transaction tr = exportDb.TransactionManager.StartTransaction())
            {
                BlockTable bt = (BlockTable)tr.GetObject(exportDb.BlockTableId, OpenMode.ForWrite);
                if (bt.Has(blockName))
                {
                    ObjectId existingId = bt[blockName];
                    tr.Commit();
                    return existingId;
                }

                LayerTable lt = (LayerTable)tr.GetObject(exportDb.LayerTableId, OpenMode.ForRead);
                ObjectId layer0Id = lt["0"];
                Color byBlockColor = Color.FromColorIndex(ColorMethod.ByBlock, 0);

                var btr = new BlockTableRecord
                {
                    Name = blockName,
                    Origin = Point3d.Origin
                };
                ObjectId btrId = bt.Add(btr);
                tr.AddNewlyCreatedDBObject(btr, true);

                foreach (var snap in attDefs)
                {
                    var ad = new AttributeDefinition
                    {
                        Tag = snap.Tag,
                        Prompt = snap.Prompt,
                        TextString = snap.DefaultText ?? string.Empty,
                        Position = snap.Position.ToPoint(),
                        Height = snap.Height > 0 ? snap.Height : 2.5,
                        Rotation = snap.Rotation,
                        WidthFactor = snap.WidthFactor > 0 ? snap.WidthFactor : 1.0,
                        Oblique = snap.Oblique,
                        Invisible = snap.Invisible,
                        Preset = snap.Preset,
                        Verifiable = snap.Verifiable,
                        LockPositionInBlock = snap.LockPositionInBlock
                    };
                    ad.SetDatabaseDefaults(exportDb);
                    ad.LayerId = layer0Id;
                    ad.Color = byBlockColor;
                    ad.TextStyleId = standardTextStyleId;

                    var horizMode = (TextHorizontalMode)snap.HorizontalMode;
                    var vertMode = (TextVerticalMode)snap.VerticalMode;
                    if (horizMode != TextHorizontalMode.TextLeft ||
                        vertMode != TextVerticalMode.TextBase)
                    {
                        ad.HorizontalMode = horizMode;
                        ad.VerticalMode = vertMode;
                        ad.AlignmentPoint = snap.AlignmentPoint.ToPoint();
                    }

                    btr.AppendEntity(ad);
                    tr.AddNewlyCreatedDBObject(ad, true);
                }

                tr.Commit();
                return btrId;
            }
        }

        private static void ConfigureActiveViewportToExtents(Database exportDb, Extents3d? overallExtents)
        {
            try
            {
                exportDb.UpdateExt(true);
            }
            catch
            {
                // 忽略退化图元范围计算异常
            }

            if (!overallExtents.HasValue)
                return;

            try
            {
                Extents3d ext = overallExtents.Value;
                double minX = ext.MinPoint.X;
                double minY = ext.MinPoint.Y;
                double maxX = ext.MaxPoint.X;
                double maxY = ext.MaxPoint.Y;
                double spanX = Math.Max(10.0, maxX - minX);
                double spanY = Math.Max(10.0, maxY - minY);
                Point2d center = new Point2d((minX + maxX) * 0.5, (minY + maxY) * 0.5);

                using (Transaction tr = exportDb.TransactionManager.StartTransaction())
                {
                    ViewportTable vt = (ViewportTable)tr.GetObject(exportDb.ViewportTableId, OpenMode.ForRead);
                    if (vt.Has("*Active"))
                    {
                        ViewportTableRecord vtr = (ViewportTableRecord)tr.GetObject(vt["*Active"], OpenMode.ForWrite);
                        vtr.CenterPoint = center;
                        vtr.Height = spanY * 1.15;
                        vtr.Width = spanX * 1.15;
                    }
                    tr.Commit();
                }
            }
            catch
            {
                // 视口对齐失败不影响文件正常保存
            }
        }

        private static void TryAccumulateExtents(Entity ent, ref Extents3d? overall)
        {
            if (ent == null) return;
            try
            {
                Extents3d ext = ent.GeometricExtents;
                if (!overall.HasValue)
                {
                    overall = ext;
                }
                else
                {
                    Extents3d cur = overall.Value;
                    cur.AddExtents(ext);
                    overall = cur;
                }
            }
            catch
            {
                // 忽略单图元范围计算异常
            }
        }

        private static Color ResolveDefaultLayerColor(string layerName, FiveBusinessLayers layers)
        {
            if (string.Equals(layerName, layers.PlanNewLayer, StringComparison.OrdinalIgnoreCase))
                return Color.FromColorIndex(ColorMethod.ByAci, 1); // 红
            if (string.Equals(layerName, layers.PlanExpandLayer, StringComparison.OrdinalIgnoreCase))
                return Color.FromColorIndex(ColorMethod.ByAci, 6); // 洋红
            if (string.Equals(layerName, layers.PendingSurveyLayer, StringComparison.OrdinalIgnoreCase))
                return Color.FromColorIndex(ColorMethod.ByAci, 5); // 蓝
            if (string.Equals(layerName, layers.NewlyAddedLayer, StringComparison.OrdinalIgnoreCase))
                return Color.FromColorIndex(ColorMethod.ByAci, 3); // 绿
            return Color.FromColorIndex(ColorMethod.ByAci, 7);     // 白色（属性层，与上版数据白色 ws 属性文字一致）
        }

        private static List<string> ReadAllLayerNames(Database db)
        {
            var names = new List<string>();
            using (OpenCloseTransaction tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                LayerTable lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                foreach (ObjectId lid in lt)
                {
                    if (lid.IsNull || lid.IsErased) continue;
                    if (tr.GetObject(lid, OpenMode.ForRead, false) is LayerTableRecord ltr &&
                        !string.IsNullOrWhiteSpace(ltr.Name))
                    {
                        names.Add(ltr.Name.Trim());
                    }
                }
            }
            return names;
        }

        private static Point3d ResolveEntityExtentsCenter(Entity ent)
        {
            if (ent != null)
            {
                try
                {
                    Extents3d ext = ent.GeometricExtents;
                    return new Point3d(
                        (ext.MinPoint.X + ext.MaxPoint.X) * 0.5,
                        (ext.MinPoint.Y + ext.MaxPoint.Y) * 0.5,
                        (ext.MinPoint.Z + ext.MaxPoint.Z) * 0.5);
                }
                catch
                {
                    // 退回几何代表点
                }
            }

            return GeometryHelper.RepresentativePoint(ent);
        }

        private static string SafeGetDatabaseFilename(Database db)
        {
            try
            {
                return db?.Filename ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        public enum PipeGeometryKind
        {
            LwPolyline,
            Line,
            Arc
        }

        public struct ExportPoint3dDto
        {
            public double X { get; set; }
            public double Y { get; set; }
            public double Z { get; set; }

            public static ExportPoint3dDto FromPoint(Point3d p) => new ExportPoint3dDto { X = p.X, Y = p.Y, Z = p.Z };
            public static ExportPoint3dDto FromVector(Vector3d v) => new ExportPoint3dDto { X = v.X, Y = v.Y, Z = v.Z };
            public static ExportPoint3dDto FromScale(Scale3d s) => new ExportPoint3dDto { X = s.X, Y = s.Y, Z = s.Z };
            public Point3d ToPoint() => new Point3d(X, Y, Z);
            public Vector3d ToVector() => new Vector3d(X, Y, Z);
            public Scale3d ToScale() => new Scale3d(
                Math.Abs(X) > 1e-9 ? X : 1.0,
                Math.Abs(Y) > 1e-9 ? Y : 1.0,
                Math.Abs(Z) > 1e-9 ? Z : 1.0);
        }

        public sealed class ExportColorDto
        {
            public bool IsRgb { get; set; }
            public short ColorIndex { get; set; } = 7;
            public byte R { get; set; }
            public byte G { get; set; }
            public byte B { get; set; }

            public static ExportColorDto FromColor(Color c)
            {
                if (c == null)
                    return new ExportColorDto { ColorIndex = 7 };
                if (c.IsByColor)
                {
                    return new ExportColorDto
                    {
                        IsRgb = true,
                        R = c.ColorValue.R,
                        G = c.ColorValue.G,
                        B = c.ColorValue.B
                    };
                }
                return new ExportColorDto
                {
                    IsRgb = false,
                    ColorIndex = c.ColorIndex
                };
            }

            public Color ToColor()
            {
                if (IsRgb)
                    return Color.FromRgb(R, G, B);
                return Color.FromColorIndex(ColorMethod.ByAci, ColorIndex);
            }
        }

        public sealed class ExportFontDto
        {
            public string TypeFace { get; set; }
            public bool Bold { get; set; }
            public bool Italic { get; set; }
            public int CharacterSet { get; set; }
            public int PitchAndFamily { get; set; }

            public static ExportFontDto FromFontDescriptor(FontDescriptor fd)
            {
                return new ExportFontDto
                {
                    TypeFace = fd.TypeFace ?? string.Empty,
                    Bold = fd.Bold,
                    Italic = fd.Italic,
                    CharacterSet = fd.CharacterSet,
                    PitchAndFamily = fd.PitchAndFamily
                };
            }

            public FontDescriptor ToFontDescriptor()
            {
                return new FontDescriptor(TypeFace ?? string.Empty, Bold, Italic, CharacterSet, PitchAndFamily);
            }
        }

        public struct PolylineVertexSnapshot
        {
            public double X { get; set; }
            public double Y { get; set; }
            public double Bulge { get; set; }
            public double StartWidth { get; set; }
            public double EndWidth { get; set; }
        }

        public sealed class PipeGeometrySnapshot
        {
            public PipeGeometryKind Kind { get; set; }
            public List<PolylineVertexSnapshot> Vertices { get; set; }
            public bool Closed { get; set; }
            public double Elevation { get; set; }
            public double Thickness { get; set; }
            public ExportPoint3dDto Normal { get; set; }
            public bool HasConstantWidth { get; set; }
            public double ConstantWidth { get; set; }
            public double LinetypeScale { get; set; }
            public ExportPoint3dDto StartPoint { get; set; }
            public ExportPoint3dDto EndPoint { get; set; }
            public ExportPoint3dDto Center { get; set; }
            public double Radius { get; set; }
            public double StartAngle { get; set; }
            public double EndAngle { get; set; }
        }

        public sealed class BlockPlacementInfo
        {
            public ExportPoint3dDto Position { get; set; }
            public double Rotation { get; set; }
            public ExportPoint3dDto ScaleFactors { get; set; }
        }

        public sealed class ExportPipeItemSnapshot
        {
            public int GroupState { get; set; }
            public PipeGeometrySnapshot Geometry { get; set; }
            public BlockPlacementInfo ExistingBlockPlacement { get; set; }
            public string TargetPipeLayer { get; set; }
            public Dictionary<string, string> FormattedAttributes { get; set; }
            public List<string> MissingAttributeTags { get; set; }
        }

        public sealed class TemplateLayerStyle
        {
            public ExportColorDto Color { get; set; }
            public int LineWeight { get; set; } = (int)Autodesk.AutoCAD.DatabaseServices.LineWeight.ByLineWeightDefault;
        }

        public sealed class TextStyleSnapshot
        {
            public string FileName { get; set; }
            public string BigFontFileName { get; set; }
            public ExportFontDto Font { get; set; }
            public double PriorSize { get; set; }
            public double XScale { get; set; }
        }

        public sealed class AttDefTemplateSnapshot
        {
            public string Tag { get; set; }
            public string Prompt { get; set; }
            public string DefaultText { get; set; }
            public ExportPoint3dDto Position { get; set; }
            public ExportPoint3dDto AlignmentPoint { get; set; }
            public int HorizontalMode { get; set; }
            public int VerticalMode { get; set; }
            public double Height { get; set; }
            public double Rotation { get; set; }
            public double WidthFactor { get; set; }
            public double Oblique { get; set; }
            public bool Invisible { get; set; }
            public bool Preset { get; set; }
            public bool Verifiable { get; set; }
            public bool LockPositionInBlock { get; set; }
        }

        public sealed class TemplateMetadataSnapshot
        {
            public Dictionary<string, TemplateLayerStyle> LayerStyles { get; set; } = new Dictionary<string, TemplateLayerStyle>(StringComparer.OrdinalIgnoreCase);
            public TextStyleSnapshot StandardStyle { get; set; }
            public List<AttDefTemplateSnapshot> WsAttributeDefinitions { get; set; }
            public double StandardPipeWidth { get; set; } = 3.0;
        }

        /// <summary>
        /// 可跨进程 JSON 序列化的标准成果 DWG 导出纯数据包（不含任何源图 ObjectId/Database 句柄）。
        /// </summary>
        public sealed class PipeStandardDwgExportPackage
        {
            public string OutputPath { get; set; }
            public int TargetVersion { get; set; }
            public string TargetVersionDisplayName { get; set; }
            public string BlockName { get; set; }
            public string PendingSurveyLayer { get; set; }
            public string PlanNewLayer { get; set; }
            public string PlanExpandLayer { get; set; }
            public string NewlyAddedLayer { get; set; }
            public string AttributeLayer { get; set; }
            public int SkippedInvalidCount { get; set; }
            public TemplateMetadataSnapshot TemplateMetadata { get; set; }
            public List<ExportPipeItemSnapshot> Items { get; set; } = new List<ExportPipeItemSnapshot>();
        }

        internal sealed class FiveBusinessLayers
        {
            public string PendingSurveyLayer { get; }
            public string PlanNewLayer { get; }
            public string PlanExpandLayer { get; }
            public string NewlyAddedLayer { get; }
            public string AttributeLayer { get; }
            public IReadOnlyList<string> PipeLayerOrder { get; }
            public IReadOnlyList<string> AllFiveLayers { get; }

            public FiveBusinessLayers(
                string pendingSurveyLayer,
                string planNewLayer,
                string planExpandLayer,
                string newlyAddedLayer,
                string attributeLayer)
            {
                PendingSurveyLayer = pendingSurveyLayer;
                PlanNewLayer = planNewLayer;
                PlanExpandLayer = planExpandLayer;
                NewlyAddedLayer = newlyAddedLayer;
                AttributeLayer = attributeLayer;
                PipeLayerOrder = new[] { PendingSurveyLayer, PlanNewLayer, PlanExpandLayer, NewlyAddedLayer };
                AllFiveLayers = new[] { PendingSurveyLayer, PlanNewLayer, PlanExpandLayer, NewlyAddedLayer, AttributeLayer };
            }
        }
    }
}
