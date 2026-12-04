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
    /// UI 属性面板与 CAD 图纸 ws 块参考双端统一五色 ACI 映射编解码器（Stage 12 里程碑 12.5）。
    /// </summary>
    public static class PipeAttributeColorCodec
    {
        public const short AciInherited = 8;       // 中灰：继承上版数据（无修改）
        public const short AciManuallyEdited = 3;  // 翠绿：人工编辑确认
        public const short AciAutoMatched = 2;     // 亮黄：自动识别待核查（提醒人工审核）
        public const short AciDefaultPending = 30; // 鲜橙：仅填默认值待补全
        public const short AciMissing = 1;         // 警示红：有问题无法自动匹配

        public static short ToAci(PipeAttributeFieldState state)
        {
            switch (state)
            {
                case PipeAttributeFieldState.ManuallyEdited: return AciManuallyEdited;
                case PipeAttributeFieldState.AutoMatched: return AciAutoMatched;
                case PipeAttributeFieldState.DefaultPending: return AciDefaultPending;
                case PipeAttributeFieldState.MissingOrConflict: return AciMissing;
                default: return AciInherited;
            }
        }

        public static Color ToCadColor(PipeAttributeFieldState state)
        {
            return Color.FromColorIndex(ColorMethod.ByAci, ToAci(state));
        }

        /// <summary>
        /// 按最需人工关注优先级聚合整块 ws 属性块参考颜色：
        /// 无法自动匹配（红 ACI 1）＞ 默认待补全（橙 ACI 30）＞ 自动识别待核查（黄 ACI 2）＞ 人工编辑（绿 ACI 3）＞ 继承上版数据无修改（灰 ACI 8）。
        /// </summary>
        public static PipeAttributeFieldState ResolveBlockRollupState(IEnumerable<PipeAttributeFieldEntry> fields)
        {
            PipeAttributeFieldState highest = PipeAttributeFieldState.Inherited;
            if (fields == null)
                return highest;

            foreach (var f in fields)
            {
                if (f != null && (int)f.State > (int)highest)
                {
                    highest = f.State;
                }
            }
            return highest;
        }
    }

    /// <summary>
    /// 属性块字段五色状态扩展数据（XData: PIPE_ATTR_STATE）编解码器：确保关闭图纸重新打开后双端状态颜色完整保留。
    /// </summary>
    public static class PipeAttributeStateXDataCodec
    {
        public const string RegAppName = "PIPE_ATTR_STATE";
        private const int MaxChunkLength = 200;

        public static void EnsureRegAppRegistered(Database db, Transaction tr)
        {
            if (db == null || tr == null) return;
            RegAppTable rat = tr.GetObject(db.RegAppTableId, OpenMode.ForRead) as RegAppTable;
            if (rat == null || rat.Has(RegAppName)) return;

            rat.UpgradeOpen();
            var rec = new RegAppTableRecord { Name = RegAppName };
            rat.Add(rec);
            tr.AddNewlyCreatedDBObject(rec, true);
        }

        public static void WriteFieldStates(Database db, Transaction tr, DBObject blockObj, IDictionary<string, PipeAttributeFieldState> fieldStates)
        {
            if (db == null || tr == null || blockObj == null)
                return;

            EnsureRegAppRegistered(db, tr);

            if (fieldStates == null || fieldStates.Count == 0)
            {
                using (var clearRb = new ResultBuffer(new TypedValue((int)DxfCode.ExtendedDataRegAppName, RegAppName)))
                {
                    blockObj.XData = clearRb;
                }
                return;
            }

            string payload = "v1|" + string.Join(";", fieldStates
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Key))
                .Select(kv => $"{kv.Key.Trim()}={EncodeState(kv.Value)}"));

            var values = new List<TypedValue>
            {
                new TypedValue((int)DxfCode.ExtendedDataRegAppName, RegAppName)
            };

            for (int offset = 0; offset < payload.Length; offset += MaxChunkLength)
            {
                int len = Math.Min(MaxChunkLength, payload.Length - offset);
                values.Add(new TypedValue((int)DxfCode.ExtendedDataAsciiString, payload.Substring(offset, len)));
            }

            using (var rb = new ResultBuffer(values.ToArray()))
            {
                blockObj.XData = rb;
            }
        }

        public static Dictionary<string, PipeAttributeFieldState> ReadFieldStates(DBObject blockObj)
        {
            var result = new Dictionary<string, PipeAttributeFieldState>(StringComparer.OrdinalIgnoreCase);
            if (blockObj == null)
                return result;

            try
            {
                using (ResultBuffer rb = blockObj.GetXDataForApplication(RegAppName))
                {
                    if (rb == null)
                        return result;

                    var chunks = new List<string>();
                    foreach (TypedValue tv in rb)
                    {
                        if (tv.TypeCode == (int)DxfCode.ExtendedDataAsciiString && tv.Value is string s)
                        {
                            chunks.Add(s);
                        }
                    }

                    string payload = string.Concat(chunks);
                    if (string.IsNullOrWhiteSpace(payload))
                        return result;

                    if (payload.StartsWith("v1|", StringComparison.OrdinalIgnoreCase))
                    {
                        payload = payload.Substring(3);
                    }

                    foreach (string pair in payload.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        int eq = pair.IndexOf('=');
                        if (eq <= 0 || eq >= pair.Length - 1)
                            continue;

                        string tag = pair.Substring(0, eq).Trim();
                        string code = pair.Substring(eq + 1).Trim();
                        if (!string.IsNullOrEmpty(tag) && TryDecodeState(code, out var state))
                        {
                            result[tag] = state;
                        }
                    }
                }
            }
            catch
            {
                // 忽略异常扩展数据
            }

            return result;
        }

        private static string EncodeState(PipeAttributeFieldState state)
        {
            switch (state)
            {
                case PipeAttributeFieldState.ManuallyEdited: return "E";
                case PipeAttributeFieldState.AutoMatched: return "A";
                case PipeAttributeFieldState.DefaultPending: return "D";
                case PipeAttributeFieldState.MissingOrConflict: return "M";
                default: return "I";
            }
        }

        private static bool TryDecodeState(string code, out PipeAttributeFieldState state)
        {
            switch ((code ?? string.Empty).ToUpperInvariant())
            {
                case "I": state = PipeAttributeFieldState.Inherited; return true;
                case "E": state = PipeAttributeFieldState.ManuallyEdited; return true;
                case "A": state = PipeAttributeFieldState.AutoMatched; return true;
                case "D": state = PipeAttributeFieldState.DefaultPending; return true;
                case "M": state = PipeAttributeFieldState.MissingOrConflict; return true;
                default: state = PipeAttributeFieldState.Inherited; return false;
            }
        }
    }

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
        public Color BlockColorBefore { get; set; }
        public Dictionary<string, Color> AttributeColorsBefore { get; set; } =
            new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, PipeAttributeFieldState> PriorFieldStates { get; set; } =
            new Dictionary<string, PipeAttributeFieldState>(StringComparer.OrdinalIgnoreCase);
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
                CadAttributeLinkAdapter.EnsureBlockGeometrySupportsByBlockColor(targetDb, blockName);
                return true;
            }

            // 1. 尝试从显式传入模板库克隆
            if (explicitTemplateDb != null && !explicitTemplateDb.IsDisposed &&
                CadAttributeLinkAdapter.HasBlockDefinition(explicitTemplateDb, blockName))
            {
                adapter.EnsureSpecialtyTemplateReady(targetDb, explicitTemplateDb, profile);
                if (CadAttributeLinkAdapter.HasBlockDefinition(targetDb, blockName))
                {
                    CadAttributeLinkAdapter.EnsureBlockGeometrySupportsByBlockColor(targetDb, blockName);
                    return true;
                }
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
                    {
                        CadAttributeLinkAdapter.EnsureBlockGeometrySupportsByBlockColor(targetDb, blockName);
                        return true;
                    }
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
                            {
                                CadAttributeLinkAdapter.EnsureBlockGeometrySupportsByBlockColor(targetDb, blockName);
                                return true;
                            }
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
            CadAttributeLinkAdapter.EnsureBlockGeometrySupportsByBlockColor(targetDb, blockName);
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
            var fieldStateMap = BuildFieldStateMap(record);
            PipeAttributeFieldState rollupState = PipeAttributeColorCodec.ResolveBlockRollupState(record.Fields);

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
                        insertPos = ResolveBlockInsertPosition(pipeEnt);
                        priorPipeLink = PipeSpatialMatcher.ReadLinkedHandleFromXData(pipeEnt) ?? string.Empty;
                    }

                    string attrLayerName = !string.IsNullOrWhiteSpace(profile.AttributeLayer)
                        ? profile.AttributeLayer.Trim()
                        : "0污水-属性";

                    // 情况 A：管线已存在有效绑定 ws 块 -> 原地同步更新属性值、双层状态色与扩展数据
                    if (record.HasBoundBlock &&
                        !record.BlockId.IsNull &&
                        record.BlockId.IsValid &&
                        !record.BlockId.IsErased &&
                        WorkbenchXrefManager.IsSameDatabase(record.BlockId.Database, targetDb))
                    {
                        string blockName = !string.IsNullOrWhiteSpace(profile.AttributeBlockName)
                            ? profile.AttributeBlockName.Trim()
                            : "ws";
                        CadAttributeLinkAdapter.EnsureBlockGeometrySupportsByBlockColor(targetDb, blockName);
                        EnsureAttributeLayerVisible(targetDb, attrLayerName);

                        var beforeSnap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        var beforeAttColors = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
                        using (Transaction tr = targetDb.TransactionManager.StartTransaction())
                        {
                            BlockReference br = tr.GetObject(record.BlockId, OpenMode.ForWrite, false) as BlockReference;
                            if (br != null && !br.IsErased)
                            {
                                Color blockColorBefore = br.Color;
                                var priorStates = PipeAttributeStateXDataCodec.ReadFieldStates(br);

                                UpdateBlockAttributesAndColorsInTransaction(
                                    tr, br, attrDict, fieldStateMap, beforeSnap, beforeAttColors);
                                br.Color = PipeAttributeColorCodec.ToCadColor(rollupState);
                                PipeAttributeStateXDataCodec.WriteFieldStates(targetDb, tr, br, fieldStateMap);
                                br.RecordGraphicsModified(true);
                                targetDb.TransactionManager.QueueForGraphicsFlush();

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
                                    BlockColorBefore = blockColorBefore,
                                    AttributeColorsBefore = beforeAttColors,
                                    PriorFieldStates = priorStates,
                                    AttributesBefore = beforeSnap,
                                    AttributesAfter = new Dictionary<string, string>(attrDict, StringComparer.OrdinalIgnoreCase),
                                    InsertPosition = br.Position
                                };
                            }
                        }
                    }

                    // 情况 B：尚未建块（含待核查强制建块）-> 准备模板、新建 ws 块、绑定 1:1 Group + 双向 XData 并执行双层着色与状态持久化
                    EnsureBlockTemplateReady(targetDb, profile, explicitTemplateDb, explicitTemplateDwgPath);
                    EnsureAttributeLayerVisible(targetDb, attrLayerName);

                    var adapter = new CadAttributeLinkAdapter();
                    ObjectId newBlockId = adapter.CreateAndBindAttributeBlock(
                        targetDb,
                        record.PipeId,
                        profile,
                        insertPos,
                        attrDict,
                        out ObjectId createdGroupId);

                    if (!newBlockId.IsNull && newBlockId.IsValid && !newBlockId.IsErased)
                    {
                        using (Transaction trColor = targetDb.TransactionManager.StartTransaction())
                        {
                            if (trColor.GetObject(newBlockId, OpenMode.ForWrite, false) is BlockReference newBr && !newBr.IsErased)
                            {
                                UpdateBlockAttributesAndColorsInTransaction(
                                    trColor, newBr, attrDict, fieldStateMap, null, null);
                                newBr.Color = PipeAttributeColorCodec.ToCadColor(rollupState);
                                PipeAttributeStateXDataCodec.WriteFieldStates(targetDb, trColor, newBr, fieldStateMap);
                                newBr.RecordGraphicsModified(true);
                                targetDb.TransactionManager.QueueForGraphicsFlush();
                            }
                            trColor.Commit();
                        }
                    }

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
                            if (br != null && !br.IsErased)
                            {
                                if (receipt.BlockColorBefore != null)
                                {
                                    br.Color = receipt.BlockColorBefore;
                                }
                                RestoreBlockAttributesAndColorsInTransaction(tr, br, receipt.AttributesBefore, receipt.AttributeColorsBefore);
                                PipeAttributeStateXDataCodec.WriteFieldStates(targetDb, tr, br, receipt.PriorFieldStates);
                                br.RecordGraphicsModified(true);
                                targetDb.TransactionManager.QueueForGraphicsFlush();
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

        private static Point3d ResolveBlockInsertPosition(Entity pipeEnt)
        {
            if (pipeEnt != null)
            {
                try
                {
                    Extents3d ext = pipeEnt.GeometricExtents;
                    return new Point3d(
                        (ext.MinPoint.X + ext.MaxPoint.X) * 0.5,
                        (ext.MinPoint.Y + ext.MaxPoint.Y) * 0.5,
                        (ext.MinPoint.Z + ext.MaxPoint.Z) * 0.5);
                }
                catch
                {
                    // 退回代表点计算
                }
            }

            return GeometryHelper.RepresentativePoint(pipeEnt);
        }

        /// <summary>
        /// 确保属性块目标图层（如 0污水-属性）与 0 层处于打开且解冻状态，避免新建或更新后的 ws 属性块被隐藏在关闭图层中不可见。
        /// </summary>
        public static void EnsureAttributeLayerVisible(Database targetDb, string attrLayerName)
        {
            if (targetDb == null || targetDb.IsDisposed || string.IsNullOrWhiteSpace(attrLayerName))
                return;

            try
            {
                using (Transaction tr = targetDb.TransactionManager.StartTransaction())
                {
                    LayerTable lt = tr.GetObject(targetDb.LayerTableId, OpenMode.ForRead) as LayerTable;
                    if (lt != null)
                    {
                        EnsureSingleLayerOnAndThawed(tr, lt, attrLayerName.Trim());
                        EnsureSingleLayerOnAndThawed(tr, lt, "0");
                    }
                    tr.Commit();
                }
            }
            catch
            {
                // 忽略当前图层冻结保护等极端异常
            }
        }

        private static void EnsureSingleLayerOnAndThawed(Transaction tr, LayerTable lt, string layerName)
        {
            if (!lt.Has(layerName))
                return;

            if (tr.GetObject(lt[layerName], OpenMode.ForRead, false) is LayerTableRecord ltr &&
                (ltr.IsOff || ltr.IsFrozen))
            {
                ltr.UpgradeOpen();
                if (ltr.IsOff)
                    ltr.IsOff = false;
                if (ltr.IsFrozen)
                    ltr.IsFrozen = false;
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
                    string tag = field.Tag.Trim();
                    // 内部存编号，写入 CAD 图面 ws 属性块时转换为对应中文显示文本（如 SJLY "3" → "新增入库"）
                    dict[tag] = PipeAttributeSchemaReader.FormatForCadBlock(tag, field.Value);
                }
            }
            return dict;
        }

        private static Dictionary<string, PipeAttributeFieldState> BuildFieldStateMap(PipeAttributeRecord record)
        {
            var map = new Dictionary<string, PipeAttributeFieldState>(StringComparer.OrdinalIgnoreCase);
            if (record?.Fields != null)
            {
                foreach (var field in record.Fields)
                {
                    if (field == null || string.IsNullOrWhiteSpace(field.Tag))
                        continue;
                    map[field.Tag.Trim()] = field.State;
                }
            }
            return map;
        }

        private static void UpdateBlockAttributesAndColorsInTransaction(
            Transaction tr,
            BlockReference br,
            IDictionary<string, string> targetValues,
            IDictionary<string, PipeAttributeFieldState> targetStates,
            IDictionary<string, string> beforeSnapshot,
            IDictionary<string, Color> beforeColors)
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
                        beforeSnapshot[tag] = attRef.TextString ?? string.Empty;
                    if (beforeColors != null)
                        beforeColors[tag] = attRef.Color;

                    if (targetValues != null && targetValues.TryGetValue(tag, out string newVal))
                    {
                        attRef.TextString = newVal ?? string.Empty;
                    }

                    if (targetStates != null && targetStates.TryGetValue(tag, out var fieldState))
                    {
                        attRef.Color = PipeAttributeColorCodec.ToCadColor(fieldState);
                    }

                    attRef.RecordGraphicsModified(true);
                }
            }
        }

        private static void RestoreBlockAttributesAndColorsInTransaction(
            Transaction tr,
            BlockReference br,
            IDictionary<string, string> valuesToRestore,
            IDictionary<string, Color> colorsToRestore)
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

                    if (valuesToRestore != null && valuesToRestore.TryGetValue(tag, out string oldVal))
                    {
                        attRef.TextString = oldVal ?? string.Empty;
                    }
                    if (colorsToRestore != null && colorsToRestore.TryGetValue(tag, out Color oldColor) && oldColor != null)
                    {
                        attRef.Color = oldColor;
                    }

                    attRef.RecordGraphicsModified(true);
                }
            }
        }

        /// <summary>
        /// 立即冲刷当前活动 AutoCAD 文档的图形队列并强制重绘视口，
        /// 解决从非模态 WPF 侧边栏修改 ws 属性块文字或颜色后图面延迟数秒才刷新的问题。
        /// </summary>
        public static void FlushActiveDocumentGraphics(Database targetDb)
        {
            if (targetDb == null || targetDb.IsDisposed || ConfigManager.IsHeadlessOrSuppressedUi)
                return;

            try
            {
                var doc = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager?.MdiActiveDocument;
                if (doc == null || doc.IsDisposed || doc.Database == null || !WorkbenchXrefManager.IsSameDatabase(doc.Database, targetDb))
                    return;

                using (WorkbenchXrefManager.AcquireDocumentLockIfNeeded(targetDb))
                {
                    doc.TransactionManager.QueueForGraphicsFlush();
                    doc.TransactionManager.FlushGraphics();
                    doc.Editor?.UpdateScreen();
                    Autodesk.AutoCAD.ApplicationServices.Application.UpdateScreen();
                }
            }
            catch
            {
                // 忽略无视口或无界面模式下的重绘异常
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

        /// <summary>
        /// 将指定 ws 属性块及其内部全部 AttributeReference 的颜色统一还原为 ByLayer（随层），并返回还原前快照供 Undo 恢复。
        /// </summary>
        public static List<BlockColorResetReceipt> ResetBlockColorsToByLayer(Database targetDb, IEnumerable<ObjectId> blockIds)
        {
            var receipts = new List<BlockColorResetReceipt>();
            if (targetDb == null || targetDb.IsDisposed || blockIds == null)
                return receipts;

            var validIds = blockIds
                .Where(id => !id.IsNull && id.IsValid && !id.IsErased && WorkbenchXrefManager.IsSameDatabase(id.Database, targetDb))
                .Distinct()
                .ToList();
            if (validIds.Count == 0)
                return receipts;

            Database prevWorking = HostApplicationServices.WorkingDatabase;
            try
            {
                using (WorkbenchXrefManager.AcquireDocumentLockIfNeeded(targetDb))
                {
                    HostApplicationServices.WorkingDatabase = targetDb;
                    Color byLayer = Color.FromColorIndex(ColorMethod.ByLayer, 256);

                    using (Transaction tr = targetDb.TransactionManager.StartTransaction())
                    {
                        foreach (ObjectId blockId in validIds)
                        {
                            if (tr.GetObject(blockId, OpenMode.ForWrite, false) is BlockReference br && !br.IsErased)
                            {
                                var rec = new BlockColorResetReceipt
                                {
                                    BlockId = blockId,
                                    BlockColorBefore = br.Color
                                };

                                br.Color = byLayer;
                                foreach (ObjectId attId in br.AttributeCollection)
                                {
                                    if (attId.IsNull || attId.IsErased)
                                        continue;

                                    if (tr.GetObject(attId, OpenMode.ForWrite, false) is AttributeReference attRef && !attRef.IsErased)
                                    {
                                        string tag = attRef.Tag?.Trim() ?? string.Empty;
                                        if (!string.IsNullOrEmpty(tag))
                                        {
                                            rec.AttributeColorsBefore[tag] = attRef.Color;
                                        }
                                        attRef.Color = byLayer;
                                        attRef.RecordGraphicsModified(true);
                                    }
                                }

                                br.RecordGraphicsModified(true);
                                receipts.Add(rec);
                            }
                        }

                        targetDb.TransactionManager.QueueForGraphicsFlush();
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

            return receipts;
        }

        /// <summary>
        /// 按颜色还原回执精确恢复各 ws 属性块及 19 个属性文字原本的作业高亮色（供 Undo 调用）。
        /// </summary>
        public static void RestoreBlockColorsFromReceipts(Database targetDb, IEnumerable<BlockColorResetReceipt> receipts)
        {
            if (targetDb == null || targetDb.IsDisposed || receipts == null)
                return;

            var list = receipts.Where(r => r != null && !r.BlockId.IsNull && r.BlockId.IsValid && !r.BlockId.IsErased).ToList();
            if (list.Count == 0)
                return;

            Database prevWorking = HostApplicationServices.WorkingDatabase;
            try
            {
                using (WorkbenchXrefManager.AcquireDocumentLockIfNeeded(targetDb))
                {
                    HostApplicationServices.WorkingDatabase = targetDb;

                    using (Transaction tr = targetDb.TransactionManager.StartTransaction())
                    {
                        foreach (var rec in list)
                        {
                            if (tr.GetObject(rec.BlockId, OpenMode.ForWrite, false) is BlockReference br && !br.IsErased)
                            {
                                if (rec.BlockColorBefore != null)
                                {
                                    br.Color = rec.BlockColorBefore;
                                }

                                foreach (ObjectId attId in br.AttributeCollection)
                                {
                                    if (attId.IsNull || attId.IsErased)
                                        continue;

                                    if (tr.GetObject(attId, OpenMode.ForWrite, false) is AttributeReference attRef && !attRef.IsErased)
                                    {
                                        string tag = attRef.Tag?.Trim() ?? string.Empty;
                                        if (!string.IsNullOrEmpty(tag) &&
                                            rec.AttributeColorsBefore.TryGetValue(tag, out Color oldColor) &&
                                            oldColor != null)
                                        {
                                            attRef.Color = oldColor;
                                            attRef.RecordGraphicsModified(true);
                                        }
                                    }
                                }

                                br.RecordGraphicsModified(true);
                            }
                        }

                        targetDb.TransactionManager.QueueForGraphicsFlush();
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
    }

    /// <summary>
    /// 单个 ws 属性块颜色还原为 ByLayer 的事务回执（Stage 12 里程碑 12.6）。
    /// </summary>
    public sealed class BlockColorResetReceipt
    {
        public ObjectId BlockId { get; set; } = ObjectId.Null;
        public Color BlockColorBefore { get; set; }
        public Dictionary<string, Color> AttributeColorsBefore { get; set; } =
            new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 一键恢复 ws 属性块为标准随层色（ByLayer）的可逆操作（接入 HybridUndoRedoManager 支持 Ctrl+Z / Ctrl+Y）。
    /// </summary>
    public sealed class ResetAttributeBlockColorsOperation : IUserOperation
    {
        private readonly Database _db;
        private readonly List<ObjectId> _blockIds;
        private readonly Action _afterChangedCallback;
        private List<BlockColorResetReceipt> _receipts = new List<BlockColorResetReceipt>();

        public string Description { get; }
        public bool TouchesCadDatabase => true;
        public ObjectId TargetObjectId => _blockIds.FirstOrDefault();

        public ResetAttributeBlockColorsOperation(
            Database db,
            IEnumerable<ObjectId> blockIds,
            string description = null,
            Action afterChangedCallback = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _blockIds = (blockIds ?? Enumerable.Empty<ObjectId>())
                .Where(id => !id.IsNull && id.IsValid && !id.IsErased)
                .Distinct()
                .ToList();
            _afterChangedCallback = afterChangedCallback;
            Description = !string.IsNullOrWhiteSpace(description)
                ? description
                : $"恢复 {_blockIds.Count} 个 ws 属性块为标准随层色 (ByLayer)";
        }

        public void Execute()
        {
            _receipts = PipeAttributeBlockService.ResetBlockColorsToByLayer(_db, _blockIds);
            PipeAttributeBlockService.FlushActiveDocumentGraphics(_db);
            _afterChangedCallback?.Invoke();
        }

        public void Undo()
        {
            PipeAttributeBlockService.RestoreBlockColorsFromReceipts(_db, _receipts);
            PipeAttributeBlockService.FlushActiveDocumentGraphics(_db);
            _afterChangedCallback?.Invoke();
        }
    }

    /// <summary>
    /// 支持单条与批量生成/更新管线 ws 属性块的可逆操作（接入 HybridUndoRedoManager 支持 Ctrl+Z / Ctrl+Y）。
    /// </summary>
    public sealed class UpsertPipeAttributeBlockOperation : IUserOperation
    {
        private readonly Database _db;
        private readonly List<PipeAttributeRecord> _records;
        private readonly Dictionary<ObjectId, Dictionary<string, (string Value, PipeAttributeFieldState State)>> _targetSnapshots =
            new Dictionary<ObjectId, Dictionary<string, (string Value, PipeAttributeFieldState State)>>();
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
            foreach (var rec in _records)
            {
                var snap = new Dictionary<string, (string Value, PipeAttributeFieldState State)>(StringComparer.OrdinalIgnoreCase);
                if (rec.Fields != null)
                {
                    foreach (var f in rec.Fields)
                    {
                        if (f != null && !string.IsNullOrWhiteSpace(f.Tag))
                        {
                            snap[f.Tag.Trim()] = (f.Value ?? string.Empty, f.State);
                        }
                    }
                }
                _targetSnapshots[rec.PipeId] = snap;
            }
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
                // Redo 重做时先将内存字段恢复为本操作的目标快照值，避免被 Undo 回滚后的旧值覆盖
                if (_targetSnapshots.TryGetValue(rec.PipeId, out var snap))
                {
                    foreach (var kv in snap)
                    {
                        var f = rec.GetField(kv.Key);
                        if (f != null)
                        {
                            f.Value = kv.Value.Value;
                            f.State = kv.Value.State;
                        }
                    }
                }

                var receipt = PipeAttributeBlockService.UpsertPipeBlock(
                    _db,
                    rec,
                    _profile,
                    _explicitTemplateDb,
                    _explicitTemplateDwgPath);
                _receipts.Add(receipt);
            }
            PipeAttributeBlockService.FlushActiveDocumentGraphics(_db);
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
                                f.Value = PipeAttributeSchemaReader.NormalizeToStoredCode(kv.Key, kv.Value);
                        }
                    }
                }
            }
            PipeAttributeBlockService.FlushActiveDocumentGraphics(_db);
            _afterChangedCallback?.Invoke();
        }
    }
}
