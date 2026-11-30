using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using process_pipeline.Core.Config;
using process_pipeline.Core.Maintenance;
using process_pipeline.Geometry;

namespace process_pipeline.Core.AttributeEditor
{
    /// <summary>
    /// 单条管线 ws 属性块创建或更新的事务回执（用于 Undo/Redo 精确可逆回滚）。
    /// </summary>
    public sealed class UpsertBlockReceipt
    {
        public ObjectId PipeId { get; set; } = ObjectId.Null;
        public string PipeHandle { get; set; } = string.Empty;
        public string PipeLayerBefore { get; set; } = string.Empty;
        public bool WasCreatedNewBlock { get; set; }
        public ObjectId BlockId { get; set; } = ObjectId.Null;
        public string BlockHandle { get; set; } = string.Empty;
        public ObjectId CreatedGroupId { get; set; } = ObjectId.Null;
        public string PriorPipeXDataLinkedHandle { get; set; } = string.Empty;
        public Dictionary<string, string> AttributesBefore { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> AttributesAfter { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Point3d InsertPosition { get; set; } = Point3d.Origin;
    }

    /// <summary>
    /// 管线 ws 属性块生成、强制建块与已有块实时同步写入服务（Stage 12 里程碑 12.4）。
    /// 严格遵循：
    /// 1. 生成或更新属性块时严禁修改管线本体所在图层；
    /// 2. 已有 ws 块支持原地更新属性（策略 A 即改即写）；
    /// 3. 未建块（含待核查强制建块）自动准备 ws 块定义、创建 19 项 AttributeReference、1:1 CAD 编组与双向扩展数据绑定；
    /// 4. 全链路支持通过 UpsertBlockReceipt 执行确定性 Undo/Redo。
    /// </summary>
    public static class PipeAttributeBlockService
    {
        /// <summary>
        /// 确保目标数据库中已存在专业属性块定义（如 "ws"）与属性图层。
        /// 优先从显式模板库、会话上版数据或配置记忆路径克隆；若均不可用则自动构造标准 19 字段定义兜底。
        /// </summary>
        public static bool EnsureBlockTemplateReady(
            Database targetDb,
            SpecialtyMaintenanceProfile profile = null,
            Database explicitTemplateDb = null,
            string explicitTemplateDwgPath = null)
        {
            if (targetDb == null)
                return false;

            profile = profile ?? CadConfig.Maintenance.GetSpecialtyProfile();
            string blockName = !string.IsNullOrWhiteSpace(profile.AttributeBlockName)
                ? profile.AttributeBlockName.Trim()
                : "ws";

            var adapter = new CadAttributeLinkAdapter();
            if (CadAttributeLinkAdapter.HasBlockDefinition(targetDb, blockName))
            {
                adapter.EnsureSpecialtyTemplateReady(targetDb, null, profile);
                return true;
            }

            // 1. 尝试从显式传入模板库克隆
            if (explicitTemplateDb != null && !explicitTemplateDb.IsDisposed &&
                CadAttributeLinkAdapter.HasBlockDefinition(explicitTemplateDb, blockName))
            {
                adapter.EnsureSpecialtyTemplateReady(targetDb, explicitTemplateDb, profile);
                if (CadAttributeLinkAdapter.HasBlockDefinition(targetDb, blockName))
                    return true;
            }

            // 2. 尝试从会话上版数据或外部路径克隆
            string dwgPath = explicitTemplateDwgPath;
            if (string.IsNullOrWhiteSpace(dwgPath))
            {
                var session = DocumentSessionManager.TryGetSession(targetDb);
                var prevSource = session?.DatasetContext?.PreviousDataSource;
                if (prevSource?.InMemoryDatabase != null &&
                    !prevSource.InMemoryDatabase.IsDisposed &&
                    CadAttributeLinkAdapter.HasBlockDefinition(prevSource.InMemoryDatabase, blockName))
                {
                    adapter.EnsureSpecialtyTemplateReady(targetDb, prevSource.InMemoryDatabase, profile);
                    if (CadAttributeLinkAdapter.HasBlockDefinition(targetDb, blockName))
                        return true;
                }

                dwgPath = !string.IsNullOrWhiteSpace(prevSource?.FilePath)
                    ? prevSource.FilePath
                    : CadConfig.DataSources?.LastPreviousDataDwgPath;
            }

            if (!string.IsNullOrWhiteSpace(dwgPath) && File.Exists(dwgPath))
            {
                try
                {
                    using (var sideDb = new Database(false, true))
                    {
                        sideDb.ReadDwgFile(dwgPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                        sideDb.CloseInput(true);
                        if (CadAttributeLinkAdapter.HasBlockDefinition(sideDb, blockName))
                        {
                            adapter.EnsureSpecialtyTemplateReady(targetDb, sideDb, profile);
                            if (CadAttributeLinkAdapter.HasBlockDefinition(targetDb, blockName))
                                return true;
                        }
                    }
                }
                catch
                {
                    // 外部模板读取失败时转入内置定义创建
                }
            }

            // 3. 若无外部模板可用，创建标准 19 字段 ws 块定义确保强制建块可用
            CreateFallbackBlockDefinition(targetDb, blockName);
            adapter.EnsureSpecialtyTemplateReady(targetDb, null, profile);
            return CadAttributeLinkAdapter.HasBlockDefinition(targetDb, blockName);
        }

        /// <summary>
        /// 为单条管线生成或更新 ws 属性块（严禁改动管线本体图层）。
        /// </summary>
        public static UpsertBlockReceipt UpsertPipeBlock(
            Database targetDb,
            PipeAttributeRecord record,
            SpecialtyMaintenanceProfile profile = null,
            Database explicitTemplateDb = null,
            string explicitTemplateDwgPath = null)
        {
            if (targetDb == null) throw new ArgumentNullException(nameof(targetDb));
            if (record == null) throw new ArgumentNullException(nameof(record));
            if (record.PipeId.IsNull || !record.PipeId.IsValid || record.PipeId.IsErased)
                throw new InvalidOperationException($"管线 [{record.PipeHandle}] ObjectId 无效或已被删除。");

            profile = profile ?? CadConfig.Maintenance.GetSpecialtyProfile();
            var attrDict = BuildAttributeValueMap(record);

            Database prevWorking = HostApplicationServices.WorkingDatabase;
            try
            {
                using (WorkbenchXrefManager.AcquireDocumentLockIfNeeded(targetDb))
                {
                    HostApplicationServices.WorkingDatabase = targetDb;

                    string pipeLayerBefore;
                    Point3d insertPos;
                    string priorPipeLink;

                    using (OpenCloseTransaction trRead = targetDb.TransactionManager.StartOpenCloseTransaction())
                    {
                        Entity pipeEnt = trRead.GetObject(record.PipeId, OpenMode.ForRead, false) as Entity;
                        if (pipeEnt == null || pipeEnt.IsErased)
                            throw new InvalidOperationException($"管线 [{record.PipeHandle}] 在图纸中不存在。");

                        pipeLayerBefore = pipeEnt.Layer ?? string.Empty;
                        insertPos = GeometryHelper.RepresentativePoint(pipeEnt);
                        priorPipeLink = PipeSpatialMatcher.ReadLinkedHandleFromXData(pipeEnt) ?? string.Empty;
                    }

                    // 情况 A：管线已存在有效绑定 ws 块 -> 原地同步更新属性值
                    if (record.HasBoundBlock &&
                        !record.BlockId.IsNull &&
                        record.BlockId.IsValid &&
                        !record.BlockId.IsErased &&
                        WorkbenchXrefManager.IsSameDatabase(record.BlockId.Database, targetDb))
                    {
                        var beforeSnap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        using (Transaction tr = targetDb.TransactionManager.StartTransaction())
                        {
                            BlockReference br = tr.GetObject(record.BlockId, OpenMode.ForWrite, false) as BlockReference;
                            if (br != null && !br.IsErased)
                            {
                                UpdateBlockAttributesInTransaction(tr, br, attrDict, beforeSnap);
                                tr.Commit();

                                return new UpsertBlockReceipt
                                {
                                    PipeId = record.PipeId,
                                    PipeHandle = record.PipeHandle,
                                    PipeLayerBefore = pipeLayerBefore,
                                    WasCreatedNewBlock = false,
                                    BlockId = br.ObjectId,
                                    BlockHandle = br.Handle.ToString(),
                                    PriorPipeXDataLinkedHandle = priorPipeLink,
                                    AttributesBefore = beforeSnap,
                                    AttributesAfter = new Dictionary<string, string>(attrDict, StringComparer.OrdinalIgnoreCase),
                                    InsertPosition = br.Position
                                };
                            }
                        }
                    }

                    // 情况 B：尚未建块（含待核查强制建块）-> 准备模板、新建 ws 块并绑定 1:1 Group + 双向 XData
                    EnsureBlockTemplateReady(targetDb, profile, explicitTemplateDb, explicitTemplateDwgPath);

                    var adapter = new CadAttributeLinkAdapter();
                    ObjectId newBlockId = adapter.CreateAndBindAttributeBlock(
                        targetDb,
                        record.PipeId,
                        profile,
                        insertPos,
                        attrDict,
                        out ObjectId createdGroupId);

                    string newBlockHandle = !newBlockId.IsNull ? newBlockId.Handle.ToString() : string.Empty;
                    record.BlockId = newBlockId;
                    record.BlockHandle = newBlockHandle;

                    return new UpsertBlockReceipt
                    {
                        PipeId = record.PipeId,
                        PipeHandle = record.PipeHandle,
                        PipeLayerBefore = pipeLayerBefore,
                        WasCreatedNewBlock = true,
                        BlockId = newBlockId,
                        BlockHandle = newBlockHandle,
                        CreatedGroupId = createdGroupId,
                        PriorPipeXDataLinkedHandle = priorPipeLink,
                        AttributesAfter = new Dictionary<string, string>(attrDict, StringComparer.OrdinalIgnoreCase),
                        InsertPosition = insertPos
                    };
                }
            }
            finally
            {
                if (prevWorking != null)
                {
                    HostApplicationServices.WorkingDatabase = prevWorking;
                }
            }
        }

        /// <summary>
        /// 按事务回执精确撤销单条管线的属性块新建或属性修改（不改动管线图层）。
        /// </summary>
        public static void RollbackReceipt(Database targetDb, UpsertBlockReceipt receipt)
        {
            if (targetDb == null || targetDb.IsDisposed || receipt == null)
                return;

            Database prevWorking = HostApplicationServices.WorkingDatabase;
            try
            {
                using (WorkbenchXrefManager.AcquireDocumentLockIfNeeded(targetDb))
                {
                    HostApplicationServices.WorkingDatabase = targetDb;

                    using (Transaction tr = targetDb.TransactionManager.StartTransaction())
                    {
                        if (receipt.WasCreatedNewBlock)
                        {
                            if (!receipt.CreatedGroupId.IsNull && receipt.CreatedGroupId.IsValid && !receipt.CreatedGroupId.IsErased)
                            {
                                DBObject grpObj = tr.GetObject(receipt.CreatedGroupId, OpenMode.ForWrite, false);
                                grpObj?.Erase();
                            }

                            if (!receipt.BlockId.IsNull && receipt.BlockId.IsValid && !receipt.BlockId.IsErased)
                            {
                                DBObject blkObj = tr.GetObject(receipt.BlockId, OpenMode.ForWrite, false);
                                blkObj?.Erase();
                            }

                            if (!receipt.PipeId.IsNull && receipt.PipeId.IsValid && !receipt.PipeId.IsErased)
                            {
                                Entity pipeEnt = tr.GetObject(receipt.PipeId, OpenMode.ForWrite, false) as Entity;
                                if (pipeEnt != null && !pipeEnt.IsErased)
                                {
                                    if (!string.IsNullOrWhiteSpace(receipt.PriorPipeXDataLinkedHandle))
                                    {
                                        PipeSpatialMatcher.EnsureRegAppRegistered(targetDb, tr);
                                        PipeSpatialMatcher.WriteLinkedHandleToXData(pipeEnt, receipt.PriorPipeXDataLinkedHandle);
                                    }
                                    else
                                    {
                                        PipeSpatialMatcher.ClearLinkedHandleFromXData(pipeEnt);
                                    }
                                }
                            }
                        }
                        else if (!receipt.BlockId.IsNull && receipt.BlockId.IsValid && !receipt.BlockId.IsErased)
                        {
                            BlockReference br = tr.GetObject(receipt.BlockId, OpenMode.ForWrite, false) as BlockReference;
                            if (br != null && !br.IsErased && receipt.AttributesBefore != null)
                            {
                                UpdateBlockAttributesInTransaction(tr, br, receipt.AttributesBefore, null);
                            }
                        }

                        tr.Commit();
                    }
                }
            }
            finally
            {
                if (prevWorking != null)
                {
                    HostApplicationServices.WorkingDatabase = prevWorking;
                }
            }
        }

        private static Dictionary<string, string> BuildAttributeValueMap(PipeAttributeRecord record)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (record?.Fields != null)
            {
                foreach (var field in record.Fields)
                {
                    if (field == null || string.IsNullOrWhiteSpace(field.Tag))
                        continue;
                    dict[field.Tag.Trim()] = field.Value ?? string.Empty;
                }
            }
            return dict;
        }

        private static void UpdateBlockAttributesInTransaction(
            Transaction tr,
            BlockReference br,
            IDictionary<string, string> targetValues,
            IDictionary<string, string> beforeSnapshot)
        {
            foreach (ObjectId attId in br.AttributeCollection)
            {
                if (attId.IsNull || attId.IsErased)
                    continue;

                if (tr.GetObject(attId, OpenMode.ForWrite, false) is AttributeReference attRef && !attRef.IsErased)
                {
                    string tag = attRef.Tag?.Trim() ?? string.Empty;
                    if (string.IsNullOrEmpty(tag))
                        continue;

                    if (beforeSnapshot != null)
                    {
                        beforeSnapshot[tag] = attRef.TextString ?? string.Empty;
                    }

                    if (targetValues != null && targetValues.TryGetValue(tag, out string newVal))
                    {
                        attRef.TextString = newVal ?? string.Empty;
                    }
                }
            }
        }

        private static void CreateFallbackBlockDefinition(Database db, string blockName)
        {
            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                BlockTable bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForWrite);
                if (bt.Has(blockName))
                {
                    tr.Commit();
                    return;
                }

                var btr = new BlockTableRecord { Name = blockName };
                bt.Add(btr);
                tr.AddNewlyCreatedDBObject(btr, true);

                // 添加轻量圆形锚点（ByBlock 随块，便于 12.5 整块着色）
                var marker = new Circle(Point3d.Origin, Vector3d.ZAxis, 0.3)
                {
                    Color = Color.FromColorIndex(ColorMethod.ByBlock, 0)
                };
                btr.AppendEntity(marker);
                tr.AddNewlyCreatedDBObject(marker, true);

                var schemas = PipeAttributeSchemaReader.CreateDefaultSchemas();
                for (int i = 0; i < schemas.Count; i++)
                {
                    var schema = schemas[i];
                    var attDef = new AttributeDefinition(
                        new Point3d(0.5, -i * 0.4, 0),
                        schema.DefaultValue ?? string.Empty,
                        schema.Tag,
                        schema.DisplayLabel,
                        db.Textstyle)
                    {
                        Height = 0.25,
                        Invisible = true,
                        Color = Color.FromColorIndex(ColorMethod.ByLayer, 256)
                    };
                    btr.AppendEntity(attDef);
                    tr.AddNewlyCreatedDBObject(attDef, true);
                }

                tr.Commit();
            }
        }
    }

    /// <summary>
    /// 支持单条与批量生成/更新管线 ws 属性块的可逆操作（接入 HybridUndoRedoManager 支持 Ctrl+Z / Ctrl+Y）。
    /// </summary>
    public sealed class UpsertPipeAttributeBlockOperation : IUserOperation
    {
        private readonly Database _db;
        private readonly List<PipeAttributeRecord> _records;
        private readonly SpecialtyMaintenanceProfile _profile;
        private readonly Database _explicitTemplateDb;
        private readonly string _explicitTemplateDwgPath;
        private readonly Action _afterChangedCallback;
        private readonly List<UpsertBlockReceipt> _receipts = new List<UpsertBlockReceipt>();

        public string Description { get; }
        public bool TouchesCadDatabase => true;
        public ObjectId TargetObjectId => _records.FirstOrDefault()?.PipeId ?? ObjectId.Null;
        public IReadOnlyList<UpsertBlockReceipt> Receipts => _receipts;

        public UpsertPipeAttributeBlockOperation(
            Database db,
            IEnumerable<PipeAttributeRecord> records,
            string description = null,
            SpecialtyMaintenanceProfile profile = null,
            Database explicitTemplateDb = null,
            string explicitTemplateDwgPath = null,
            Action afterChangedCallback = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _records = (records ?? Enumerable.Empty<PipeAttributeRecord>())
                .Where(r => r != null && !r.PipeId.IsNull)
                .ToList();
            _profile = profile ?? CadConfig.Maintenance.GetSpecialtyProfile();
            _explicitTemplateDb = explicitTemplateDb;
            _explicitTemplateDwgPath = explicitTemplateDwgPath;
            _afterChangedCallback = afterChangedCallback;

            Description = !string.IsNullOrWhiteSpace(description)
                ? description
                : (_records.Count == 1
                    ? $"生成/更新管线 [{_records[0].PipeHandle}] 属性块"
                    : $"批量生成/更新 {_records.Count} 条管线属性块");
        }

        public void Execute()
        {
            _receipts.Clear();
            foreach (var rec in _records)
            {
                var receipt = PipeAttributeBlockService.UpsertPipeBlock(
                    _db,
                    rec,
                    _profile,
                    _explicitTemplateDb,
                    _explicitTemplateDwgPath);
                _receipts.Add(receipt);
            }
            _afterChangedCallback?.Invoke();
        }

        public void Undo()
        {
            for (int i = _receipts.Count - 1; i >= 0; i--)
            {
                var receipt = _receipts[i];
                PipeAttributeBlockService.RollbackReceipt(_db, receipt);

                var matched = _records.FirstOrDefault(r => r.PipeId == receipt.PipeId);
                if (matched != null)
                {
                    if (receipt.WasCreatedNewBlock)
                    {
                        matched.BlockId = ObjectId.Null;
                        matched.BlockHandle = string.Empty;
                    }
                    else if (receipt.AttributesBefore != null)
                    {
                        foreach (var kv in receipt.AttributesBefore)
                        {
                            var f = matched.GetField(kv.Key);
                            if (f != null)
                                f.Value = kv.Value;
                        }
                    }
                }
            }
            _afterChangedCallback?.Invoke();
        }
    }
}
