using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using process_pipeline.Core.Config;
using process_pipeline.Geometry;

namespace process_pipeline.Core.Maintenance
{
    /// <summary>
    /// 单根管线与其关联属性块的唯一性校验与解析结果（Stage 8 Commit 8.2，覆盖 P1-02 &amp; E003 / T13）。
    /// </summary>
    public class AttributeLinkResolution
    {
        public ObjectId PipeId { get; set; } = ObjectId.Null;
        public string PipeHandle { get; set; } = string.Empty;
        public bool IsValidUniqueLink { get; set; }
        public ObjectId BlockId { get; set; } = ObjectId.Null;
        public string BlockHandle { get; set; } = string.Empty;
        public string BlockName { get; set; } = string.Empty;
        public SpatialMatchChannel Channel { get; set; } = SpatialMatchChannel.None;
        public Dictionary<string, string> Attributes { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 当属性块缺失、多重关联或被多条管线共享争用时，返回标准错误码 "E003"。
        /// </summary>
        public string ErrorCode { get; set; } = string.Empty;
        public string DiagnosticMessage { get; set; } = string.Empty;
    }

    /// <summary>
    /// 管线—属性块关联与专业模板克隆统一适配接口（Stage 8 Commit 8.2，对应文档 6.4 节 IAttributeLinkAdapter）。
    /// </summary>
    public interface IAttributeLinkAdapter
    {
        /// <summary>
        /// 批量解析并严格校验指定数据库中所有目标图层管线的唯一关联属性块（缺失或多重关联返回 E003）。
        /// </summary>
        Dictionary<string, AttributeLinkResolution> ResolveAndValidateDatabaseLinks(
            Database db,
            IEnumerable<string> pipeLayers,
            IEnumerable<string> attributeLayers);

        /// <summary>
        /// 解析并校验单条管线（按 Handle）的唯一关联属性块。
        /// </summary>
        AttributeLinkResolution ResolveSinglePipeLink(
            Database db,
            string pipeHandle,
            IEnumerable<string> pipeLayers,
            IEnumerable<string> attributeLayers);

        /// <summary>
        /// 以 B.dwg（上版成果模板）为基准，向目标主图 A.dwg 克隆属性块定义（如 "ws" 19 项字段块表记录）与标准动态维护图层。
        /// </summary>
        bool EnsureSpecialtyTemplateReady(
            Database targetWorkDb,
            Database templateSourceDb,
            SpecialtyMaintenanceProfile profile);

        /// <summary>
        /// 在目标工作图中为管线创建唯一专业属性块（如 "ws"），写入属性字典，并建立 1:1 CAD Group + PIPE_CHECK_LINK XData 双向绑定。
        /// </summary>
        ObjectId CreateAndBindAttributeBlock(
            Database targetDb,
            ObjectId pipeId,
            SpecialtyMaintenanceProfile profile,
            Point3d insertPosition,
            IDictionary<string, string> attributeValues,
            out ObjectId createdGroupId);
    }

    /// <summary>
    /// AutoCAD 原生 Group + PIPE_CHECK_LINK XData 管线—属性块关联适配器实现（Stage 8 Commit 8.2）。
    /// 
    /// 严格满足《开发实施计划 v1.0》第 6.4、8.3 节及验收用例 T13：
    /// 1. 按 GroupDictionary -> PIPE_CHECK_LINK XData -> 1:1 唯一空间匹配三级优先级定位现有属性块；
    /// 2. 当原 B 属性块缺失、单个 Group 内多重关联、一对多空间歧义或多条管线共享同一属性块时，标记 E003 拦截；
    /// 3. 支持从去年成果 B.dwg 自动向主图 A.dwg 克隆专业属性块表定义（如 "ws"）与 "0{专业}-*" 标准图层体系；
    /// 4. 新建属性块时自动完成 AttributeReference 实例化、Group 编组与双向 XData 写入。
    /// </summary>
    public class CadAttributeLinkAdapter : IAttributeLinkAdapter
    {
        public const string ErrorInvalidAttributeLink = "E003";

        private readonly PipeSpatialMatcher _spatialMatcher;

        public CadAttributeLinkAdapter(PipeSpatialMatcher spatialMatcher = null)
        {
            _spatialMatcher = spatialMatcher ?? new PipeSpatialMatcher();
        }

        /// <inheritdoc />
        public Dictionary<string, AttributeLinkResolution> ResolveAndValidateDatabaseLinks(
            Database db,
            IEnumerable<string> pipeLayers,
            IEnumerable<string> attributeLayers)
        {
            if (db == null)
                throw new ArgumentNullException(nameof(db));

            var resultsByPipeHandle = new Dictionary<string, AttributeLinkResolution>(StringComparer.OrdinalIgnoreCase);

            PipeSpatialMatchSummary matchSummary = _spatialMatcher.MatchDatabaseBlockAttributes(
                db,
                pipeLayers,
                attributeLayers);

            // 记录哪些管线卷入了异常的 CAD Group（如 1 线对多块、多线对 1 块或重复引用 Group）
            var invalidGroupReasonByPipeHandle = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (matchSummary.InvalidGroups != null)
            {
                foreach (PipeAttachmentMatchItem inv in matchSummary.InvalidGroups)
                {
                    if (inv?.Pipe != null && !string.IsNullOrWhiteSpace(inv.Pipe.Handle))
                    {
                        invalidGroupReasonByPipeHandle[inv.Pipe.Handle] = inv.Description;
                    }
                }
            }

            // 统计每个属性块被多少条管线作为主配对块引用，防止多条 B 共用同一个属性块
            var blockOwnerCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (PipeAttachmentMatchItem item in matchSummary.MatchByPipeId.Values)
            {
                if (item?.Status == SpatialMatchStatus.UniqueMatch &&
                    item.MatchedAttachment != null &&
                    !string.IsNullOrWhiteSpace(item.MatchedAttachment.Handle))
                {
                    string bh = item.MatchedAttachment.Handle;
                    blockOwnerCount[bh] = (blockOwnerCount.TryGetValue(bh, out int c) ? c : 0) + 1;
                }
            }

            foreach (PipeAttachmentMatchItem matchItem in matchSummary.MatchByPipeId.Values)
            {
                if (matchItem?.Pipe == null || string.IsNullOrWhiteSpace(matchItem.Pipe.Handle))
                    continue;

                string pipeHandle = matchItem.Pipe.Handle;

                // 1. 若该管线本身存在异常 Group 结构，直接报 E003
                if (invalidGroupReasonByPipeHandle.TryGetValue(pipeHandle, out string grpErr))
                {
                    resultsByPipeHandle[pipeHandle] = new AttributeLinkResolution
                    {
                        PipeId = matchItem.Pipe.PipeId,
                        PipeHandle = pipeHandle,
                        IsValidUniqueLink = false,
                        ErrorCode = ErrorInvalidAttributeLink,
                        DiagnosticMessage = $"管线 [{pipeHandle}] 关联 Group 结构异常：{grpErr}"
                    };
                    continue;
                }

                // 2. 无配对属性块 -> E003（覆盖 T13：B 无属性块）
                if (matchItem.Status == SpatialMatchStatus.NoMatchPipe || matchItem.MatchedAttachment == null)
                {
                    resultsByPipeHandle[pipeHandle] = new AttributeLinkResolution
                    {
                        PipeId = matchItem.Pipe.PipeId,
                        PipeHandle = pipeHandle,
                        IsValidUniqueLink = false,
                        ErrorCode = ErrorInvalidAttributeLink,
                        DiagnosticMessage = $"管线 [{pipeHandle}] 缺失关联属性块"
                    };
                    continue;
                }

                // 3. 一对多空间歧义 -> E003
                if (matchItem.Status == SpatialMatchStatus.OneToManyConflict)
                {
                    resultsByPipeHandle[pipeHandle] = new AttributeLinkResolution
                    {
                        PipeId = matchItem.Pipe.PipeId,
                        PipeHandle = pipeHandle,
                        IsValidUniqueLink = false,
                        ErrorCode = ErrorInvalidAttributeLink,
                        DiagnosticMessage = $"管线 [{pipeHandle}] 存在多个候选属性块歧义，未建立唯一关联"
                    };
                    continue;
                }

                // 4. 多条管线共享同一属性块 -> E003
                string attHandle = matchItem.MatchedAttachment.Handle ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(attHandle) &&
                    blockOwnerCount.TryGetValue(attHandle, out int owners) &&
                    owners > 1)
                {
                    resultsByPipeHandle[pipeHandle] = new AttributeLinkResolution
                    {
                        PipeId = matchItem.Pipe.PipeId,
                        PipeHandle = pipeHandle,
                        BlockId = matchItem.MatchedAttachment.AttachmentId,
                        BlockHandle = attHandle,
                        IsValidUniqueLink = false,
                        ErrorCode = ErrorInvalidAttributeLink,
                        DiagnosticMessage = $"管线 [{pipeHandle}] 与其他管线重复共享属性块 [{attHandle}]"
                    };
                    continue;
                }

                // 5. 合法 1:1 唯一关联
                var strAttrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (matchItem.MatchedAttachment.Attributes != null)
                {
                    foreach (var kvp in matchItem.MatchedAttachment.Attributes)
                    {
                        if (!string.IsNullOrWhiteSpace(kvp.Key) && kvp.Value != null)
                        {
                            strAttrs[kvp.Key] = kvp.Value.ToString();
                        }
                    }
                }

                resultsByPipeHandle[pipeHandle] = new AttributeLinkResolution
                {
                    PipeId = matchItem.Pipe.PipeId,
                    PipeHandle = pipeHandle,
                    IsValidUniqueLink = true,
                    BlockId = matchItem.MatchedAttachment.AttachmentId,
                    BlockHandle = attHandle,
                    BlockName = matchItem.MatchedAttachment.BlockNameOrText ?? string.Empty,
                    Channel = matchItem.Channel,
                    Attributes = strAttrs
                };
            }

            return resultsByPipeHandle;
        }

        /// <inheritdoc />
        public AttributeLinkResolution ResolveSinglePipeLink(
            Database db,
            string pipeHandle,
            IEnumerable<string> pipeLayers,
            IEnumerable<string> attributeLayers)
        {
            if (string.IsNullOrWhiteSpace(pipeHandle))
            {
                return new AttributeLinkResolution
                {
                    IsValidUniqueLink = false,
                    ErrorCode = ErrorInvalidAttributeLink,
                    DiagnosticMessage = "待查管线 ID 为空"
                };
            }

            var all = ResolveAndValidateDatabaseLinks(db, pipeLayers, attributeLayers);
            if (all.TryGetValue(pipeHandle.Trim(), out AttributeLinkResolution found))
            {
                return found;
            }

            return new AttributeLinkResolution
            {
                PipeHandle = pipeHandle.Trim(),
                IsValidUniqueLink = false,
                ErrorCode = ErrorInvalidAttributeLink,
                DiagnosticMessage = $"未在目标图层找到管线 [{pipeHandle.Trim()}] 或其关联属性块"
            };
        }

        /// <inheritdoc />
        public bool EnsureSpecialtyTemplateReady(
            Database targetWorkDb,
            Database templateSourceDb,
            SpecialtyMaintenanceProfile profile)
        {
            if (targetWorkDb == null)
                throw new ArgumentNullException(nameof(targetWorkDb));

            profile = profile ?? CadConfig.Maintenance.GetSpecialtyProfile();
            string blockName = !string.IsNullOrWhiteSpace(profile.AttributeBlockName)
                ? profile.AttributeBlockName.Trim()
                : "ws";

            // 1. 若目标库尚无专业属性块定义（如 "ws"），从模板库 B.dwg 克隆块定义
            bool hasBlockDef = HasBlockDefinition(targetWorkDb, blockName);
            if (!hasBlockDef && templateSourceDb != null)
            {
                ObjectId sourceBlockDefId = GetBlockDefinitionId(templateSourceDb, blockName);
                if (!sourceBlockDefId.IsNull && sourceBlockDefId.IsValid)
                {
                    using (var idsToClone = new ObjectIdCollection { sourceBlockDefId })
                    using (var idMapping = new IdMapping())
                    {
                        targetWorkDb.WblockCloneObjects(
                            idsToClone,
                            targetWorkDb.BlockTableId,
                            idMapping,
                            DuplicateRecordCloning.Ignore,
                            deferTranslation: false);
                    }
                }
            }

            // 2. 确保目标库中具备全部标准动态维护图层（优先同步模板库同名图层的颜色样式，不存在则新建）
            var templateLayerColors = ReadLayerColors(templateSourceDb);
            var requiredLayers = new List<string>
            {
                profile.AttributeLayer,
                profile.ResultNoChangeLayer,
                profile.ResultAdjustedLayer,
                profile.ResultNewlyAddedLayer,
                profile.ResultImplementedLayer,
                profile.PreviousPendingSurveyLayer,
                profile.PreviousDeletedMarkLayer
            };
            if (profile.PreviousPipeLayers != null)
            {
                requiredLayers.AddRange(profile.PreviousPipeLayers);
            }

            using (Transaction tr = targetWorkDb.TransactionManager.StartTransaction())
            {
                LayerTable lt = (LayerTable)tr.GetObject(targetWorkDb.LayerTableId, OpenMode.ForRead);
                foreach (string rawLayer in requiredLayers.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    string layerName = rawLayer.Trim();
                    if (lt.Has(layerName))
                        continue;

                    if (!lt.IsWriteEnabled)
                        lt.UpgradeOpen();

                    Color layerColor = templateLayerColors.TryGetValue(layerName, out Color tplColor)
                        ? tplColor
                        : ResolveDefaultMaintenanceLayerColor(layerName, profile);

                    var ltr = new LayerTableRecord
                    {
                        Name = layerName,
                        Color = layerColor
                    };
                    lt.Add(ltr);
                    tr.AddNewlyCreatedDBObject(ltr, true);
                }
                tr.Commit();
            }

            return HasBlockDefinition(targetWorkDb, blockName);
        }

        /// <summary>
        /// 将专业属性块定义内部的非文字辅助几何图元颜色统一设为 ByBlock（随块），
        /// 保证 BlockReference 设为 ByLayer 时保持原样，设为状态高亮 ACI 色时每个块实例可独立变色（Stage 12 里程碑 12.5）。
        /// </summary>
        public static void EnsureBlockGeometrySupportsByBlockColor(Database targetDb, string blockName)
        {
            if (targetDb == null || string.IsNullOrWhiteSpace(blockName))
                return;

            using (Transaction tr = targetDb.TransactionManager.StartTransaction())
            {
                BlockTable bt = tr.GetObject(targetDb.BlockTableId, OpenMode.ForRead) as BlockTable;
                if (bt == null || !bt.Has(blockName.Trim()))
                {
                    tr.Commit();
                    return;
                }

                ObjectId btrId = bt[blockName.Trim()];
                if (btrId.IsNull || btrId.IsErased)
                {
                    tr.Commit();
                    return;
                }

                BlockTableRecord btr = tr.GetObject(btrId, OpenMode.ForRead) as BlockTableRecord;
                if (btr != null)
                {
                    Color byBlock = Color.FromColorIndex(ColorMethod.ByBlock, 0);
                    foreach (ObjectId entId in btr)
                    {
                        if (entId.IsNull || entId.IsErased)
                            continue;

                        Entity ent = tr.GetObject(entId, OpenMode.ForRead, false) as Entity;
                        if (ent == null || ent.IsErased || ent is AttributeDefinition)
                            continue;

                        if (ent.Color == null || !ent.Color.IsByBlock)
                        {
                            ent.UpgradeOpen();
                            ent.Color = byBlock;
                        }
                    }
                }

                tr.Commit();
            }
        }

        /// <inheritdoc />
        public ObjectId CreateAndBindAttributeBlock(
            Database targetDb,
            ObjectId pipeId,
            SpecialtyMaintenanceProfile profile,
            Point3d insertPosition,
            IDictionary<string, string> attributeValues,
            out ObjectId createdGroupId)
        {
            createdGroupId = ObjectId.Null;
            if (targetDb == null)
                throw new ArgumentNullException(nameof(targetDb));
            if (pipeId.IsNull || !pipeId.IsValid || pipeId.IsErased)
                throw new ArgumentException("目标管线 ObjectId 无效。", nameof(pipeId));

            profile = profile ?? CadConfig.Maintenance.GetSpecialtyProfile();
            string blockName = !string.IsNullOrWhiteSpace(profile.AttributeBlockName) ? profile.AttributeBlockName.Trim() : "ws";
            string attrLayer = !string.IsNullOrWhiteSpace(profile.AttributeLayer) ? profile.AttributeLayer.Trim() : "0污水-属性";

            ObjectId blockRefId = ObjectId.Null;
            string pipeHandle;
            string blockHandle;

            Database prevWorkingDb = HostApplicationServices.WorkingDatabase;
            try
            {
                HostApplicationServices.WorkingDatabase = targetDb;

                // 阶段 1：创建属性块参照、实例化 AttributeReference 并写入双向 PIPE_CHECK_LINK XData
                using (Transaction tr = targetDb.TransactionManager.StartTransaction())
                {
                    BlockTable bt = (BlockTable)tr.GetObject(targetDb.BlockTableId, OpenMode.ForRead);
                    if (!bt.Has(blockName))
                    {
                        throw new InvalidOperationException($"当前图纸缺少专业属性块定义 [{blockName}]，请先从上版模板库克隆块定义。");
                    }

                    LayerTable lt = (LayerTable)tr.GetObject(targetDb.LayerTableId, OpenMode.ForRead);
                    ObjectId attrLayerId;
                    if (!lt.Has(attrLayer))
                    {
                        lt.UpgradeOpen();
                        var ltr = new LayerTableRecord
                        {
                            Name = attrLayer,
                            Color = Color.FromColorIndex(ColorMethod.ByAci, 7)
                        };
                        attrLayerId = lt.Add(ltr);
                        tr.AddNewlyCreatedDBObject(ltr, true);
                    }
                    else
                    {
                        attrLayerId = lt[attrLayer];
                        if (tr.GetObject(attrLayerId, OpenMode.ForRead, false) is LayerTableRecord existingLtr &&
                            (existingLtr.IsOff || existingLtr.IsFrozen))
                        {
                            existingLtr.UpgradeOpen();
                            if (existingLtr.IsOff) existingLtr.IsOff = false;
                            if (existingLtr.IsFrozen) existingLtr.IsFrozen = false;
                        }
                    }

                    ObjectId btrId = bt[blockName];
                    BlockTableRecord blockDef = (BlockTableRecord)tr.GetObject(btrId, OpenMode.ForRead);
                    BlockTableRecord ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

                    var br = new BlockReference(insertPosition, btrId);
                    br.SetDatabaseDefaults(targetDb);
                    br.LayerId = attrLayerId;
                    blockRefId = ms.AppendEntity(br);
                    tr.AddNewlyCreatedDBObject(br, true);

                    // 按块表定义中的 AttributeDefinition 逐一创建 AttributeReference 并写入目标字段值
                    foreach (ObjectId defObjId in blockDef)
                    {
                        if (defObjId.IsNull || defObjId.IsErased)
                            continue;

                        if (tr.GetObject(defObjId, OpenMode.ForRead) is AttributeDefinition attDef && !attDef.Constant)
                        {
                            var attRef = new AttributeReference();
                            attRef.SetDatabaseDefaults(targetDb);
                            attRef.SetAttributeFromBlock(attDef, br.BlockTransform);
                            attRef.Position = attDef.Position.TransformBy(br.BlockTransform);

                            string tag = attDef.Tag?.Trim() ?? string.Empty;
                            if (attributeValues != null &&
                                !string.IsNullOrEmpty(tag) &&
                                attributeValues.TryGetValue(tag, out string assignedVal) &&
                                assignedVal != null)
                            {
                                attRef.TextString = assignedVal;
                            }
                            else if (string.IsNullOrEmpty(attRef.TextString))
                            {
                                attRef.TextString = string.Equals(tag, "SHAPE_TYPE", StringComparison.OrdinalIgnoreCase) ? "LINE" : "0";
                            }

                            br.AttributeCollection.AppendAttribute(attRef);
                            tr.AddNewlyCreatedDBObject(attRef, true);
                        }
                    }

                    PipeSpatialMatcher.EnsureRegAppRegistered(targetDb, tr);
                    Entity pipeEnt = (Entity)tr.GetObject(pipeId, OpenMode.ForWrite);
                    pipeHandle = pipeId.Handle.ToString();
                    blockHandle = blockRefId.Handle.ToString();

                    PipeSpatialMatcher.WriteLinkedHandleToXData(pipeEnt, blockHandle);
                    PipeSpatialMatcher.WriteLinkedHandleToXData(br, pipeHandle);

                    tr.Commit();
                }

                // 阶段 2：独立事务创建 1:1 CAD Group（与 BindPipeGroupOperation 一致，避免持有 Entity ForWrite 时调用 Group.Append）
                using (Transaction trGrp = targetDb.TransactionManager.StartTransaction())
                {
                    DBDictionary groupDict = (DBDictionary)trGrp.GetObject(targetDb.GroupDictionaryId, OpenMode.ForWrite);
                    string baseGroupName = $"PIPE_MAINT_{pipeHandle}_{blockHandle}";
                    string groupName = baseGroupName;
                    int suffix = 1;
                    while (groupDict.Contains(groupName))
                    {
                        groupName = $"{baseGroupName}_{suffix++}";
                    }

                    var grp = new Group($"管线[{pipeHandle}]-属性块[{blockHandle}]", selectable: true);
                    createdGroupId = groupDict.SetAt(groupName, grp);
                    trGrp.AddNewlyCreatedDBObject(grp, true);

                    using (var memberIds = new ObjectIdCollection { pipeId, blockRefId })
                    {
                        grp.Append(memberIds);
                    }

                    trGrp.Commit();
                }
            }
            finally
            {
                if (prevWorkingDb != null)
                {
                    HostApplicationServices.WorkingDatabase = prevWorkingDb;
                }
            }

            return blockRefId;
        }

        public static bool HasBlockDefinition(Database db, string blockName)
        {
            return !GetBlockDefinitionId(db, blockName).IsNull;
        }

        public static ObjectId GetBlockDefinitionId(Database db, string blockName)
        {
            if (db == null || string.IsNullOrWhiteSpace(blockName))
                return ObjectId.Null;

            using (OpenCloseTransaction tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                BlockTable bt = tr.GetObject(db.BlockTableId, OpenMode.ForRead) as BlockTable;
                if (bt != null && bt.Has(blockName.Trim()))
                {
                    return bt[blockName.Trim()];
                }
            }
            return ObjectId.Null;
        }

        private static Dictionary<string, Color> ReadLayerColors(Database sourceDb)
        {
            var map = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
            if (sourceDb == null)
                return map;

            try
            {
                using (OpenCloseTransaction tr = sourceDb.TransactionManager.StartOpenCloseTransaction())
                {
                    LayerTable lt = tr.GetObject(sourceDb.LayerTableId, OpenMode.ForRead) as LayerTable;
                    if (lt != null)
                    {
                        foreach (ObjectId lid in lt)
                        {
                            if (lid.IsNull || lid.IsErased) continue;
                            if (tr.GetObject(lid, OpenMode.ForRead) is LayerTableRecord ltr &&
                                !string.IsNullOrWhiteSpace(ltr.Name) &&
                                ltr.Color != null)
                            {
                                map[ltr.Name.Trim()] = ltr.Color;
                            }
                        }
                    }
                }
            }
            catch
            {
                // Ignore
            }
            return map;
        }

        private static Color ResolveDefaultMaintenanceLayerColor(string layerName, SpecialtyMaintenanceProfile profile)
        {
            if (string.Equals(layerName, profile.ResultNewlyAddedLayer, StringComparison.OrdinalIgnoreCase))
                return Color.FromColorIndex(ColorMethod.ByAci, 1); // 红
            if (string.Equals(layerName, profile.ResultAdjustedLayer, StringComparison.OrdinalIgnoreCase))
                return Color.FromColorIndex(ColorMethod.ByAci, 6); // 洋红
            if (string.Equals(layerName, profile.ResultNoChangeLayer, StringComparison.OrdinalIgnoreCase))
                return Color.FromColorIndex(ColorMethod.ByAci, 3); // 绿
            if (string.Equals(layerName, profile.ResultImplementedLayer, StringComparison.OrdinalIgnoreCase))
                return Color.FromColorIndex(ColorMethod.ByAci, 5); // 蓝
            if (string.Equals(layerName, profile.PreviousDeletedMarkLayer, StringComparison.OrdinalIgnoreCase))
                return Color.FromColorIndex(ColorMethod.ByAci, 8); // 灰
            if (string.Equals(layerName, profile.PreviousPendingSurveyLayer, StringComparison.OrdinalIgnoreCase))
                return Color.FromColorIndex(ColorMethod.ByAci, 4); // 青

            return Color.FromColorIndex(ColorMethod.ByAci, 7);
        }
    }
}
