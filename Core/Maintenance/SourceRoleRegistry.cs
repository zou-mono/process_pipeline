using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;

namespace process_pipeline.Core.Maintenance
{
    /// <summary>
    /// 动态维护管线数据来源逻辑角色枚举（Stage 8 Commit 8.2）。
    /// 业务铁律：物理图层（如 "0污水-*"）与逻辑角色（A/B/C）严格分离，严禁仅凭图层前缀推断角色（对应验收用例 T16）。
    /// </summary>
    public enum PipeSourceRole
    {
        /// <summary>
        /// 未登记或未知来源角色。
        /// </summary>
        Unknown = 0,

        /// <summary>
        /// A：最新待维护规划管线（本次核查与动态维护主对象）。
        /// </summary>
        PlanA = 1,

        /// <summary>
        /// B：上版已入库规划成果（去年核查入库成果，物理图层为 0{专业}-*，核查期可同步更新）。
        /// </summary>
        PreviousB = 2,

        /// <summary>
        /// C：现状勘测（或普查）参考数据（严格只读证据）。
        /// </summary>
        SurveyC = 3
    }

    /// <summary>
    /// 单根管线实体的来源角色与跨图血缘登记记录（Stage 8 Commit 8.2）。
    /// </summary>
    public class SourceRoleRecord
    {
        /// <summary>
        /// 逻辑来源角色（A / B / C）。
        /// </summary>
        public PipeSourceRole Role { get; set; } = PipeSourceRole.Unknown;

        /// <summary>
        /// 插件生成的稳定管线标识（GUID 或 "{Role}:{SourceHandle}"，跨重开图纸保持稳定）。
        /// </summary>
        public string PipeId { get; set; } = string.Empty;

        /// <summary>
        /// 当前关联 CAD 数据库中的十六进制实体句柄。
        /// </summary>
        public string LocalHandle { get; set; } = string.Empty;

        /// <summary>
        /// 源 DWG 文件完整路径（对于跨图引用或回写 B.dwg 追踪）。
        /// </summary>
        public string SourceDwgPath { get; set; } = string.Empty;

        /// <summary>
        /// 在源 DWG 文件中的原始管线句柄（用于跨图精准定位修改 B.dwg）。
        /// </summary>
        public string SourcePipeHandle { get; set; } = string.Empty;

        /// <summary>
        /// 在源 DWG 文件中的原始关联属性块句柄（如 B.dwg 中的 ws 块 Handle）。
        /// </summary>
        public string SourceAttachmentHandle { get; set; } = string.Empty;

        /// <summary>
        /// 导入或核查前的原始物理图层名（用于 A 移入结果图层后仍能追溯原始规划图层与统计初始长度）。
        /// </summary>
        public string OriginalLayerName { get; set; } = string.Empty;

        /// <summary>
        /// 原始规划项目/依据名称（供审计日志记录）。
        /// </summary>
        public string OriginalSourceName { get; set; } = string.Empty;

        public SourceRoleRecord Clone()
        {
            return new SourceRoleRecord
            {
                Role = this.Role,
                PipeId = this.PipeId,
                LocalHandle = this.LocalHandle,
                SourceDwgPath = this.SourceDwgPath,
                SourcePipeHandle = this.SourcePipeHandle,
                SourceAttachmentHandle = this.SourceAttachmentHandle,
                OriginalLayerName = this.OriginalLayerName,
                OriginalSourceName = this.OriginalSourceName
            };
        }
    }

    /// <summary>
    /// A / B / C 逻辑角色与跨图血缘登记服务（Stage 8 Commit 8.2，覆盖 P1-01 &amp; T16）。
    /// 
    /// 核心职责：
    /// 1. 将逻辑角色（A/B/C）与物理图层名（"0污水-*"）彻底解耦：即使 A 核查后移入 "0污水-已核实*" 图层与 B 同前缀，
    ///    依然能通过源登记与 XData 精准区分 A 与 B（满足 T16）；
    /// 2. 采用独立的 XData 注册应用名 <see cref="RoleXDataRegAppName"/> ("PIPE_MAINT_ROLE")，
    ///    与既有的图属配对句柄 XData ("PIPE_CHECK_LINK") 完全正交隔离、互不干扰；
    /// 3. 同时支持内存会话级快速检索（适配只读 SideDatabase 扫描）与 DWG 实体 XData 持久化（适配保存重开图纸继续核查）。
    /// </summary>
    public class SourceRoleRegistry
    {
        /// <summary>
        /// 动态维护角色与血缘专用 XData 注册应用名（与图属配对 PIPE_CHECK_LINK 严格分离）。
        /// </summary>
        public const string RoleXDataRegAppName = "PIPE_MAINT_ROLE";

        private readonly ConcurrentDictionary<string, SourceRoleRecord> _recordsByCompositeKey =
            new ConcurrentDictionary<string, SourceRoleRecord>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 当前内存登记表中的记录总数。
        /// </summary>
        public int Count => _recordsByCompositeKey.Count;

        /// <summary>
        /// 清空内存登记表。
        /// </summary>
        public void Clear()
        {
            _recordsByCompositeKey.Clear();
        }

        /// <summary>
        /// 在内存登记表中注册实体角色与血缘信息（若同时传入写事务与可写实体，则一并写入 PIPE_MAINT_ROLE XData 持久化）。
        /// </summary>
        public SourceRoleRecord RegisterRole(
            Database db,
            string localHandle,
            PipeSourceRole role,
            string pipeId = null,
            string sourceDwgPath = null,
            string sourcePipeHandle = null,
            string sourceAttachmentHandle = null,
            string originalLayerName = null,
            string originalSourceName = null,
            Transaction writeTr = null,
            DBObject writableEntity = null)
        {
            if (db == null)
                throw new ArgumentNullException(nameof(db));
            if (string.IsNullOrWhiteSpace(localHandle))
                throw new ArgumentException("实体句柄不能为空。", nameof(localHandle));

            string normalizedHandle = localHandle.Trim();
            string resolvedPipeId = !string.IsNullOrWhiteSpace(pipeId)
                ? pipeId.Trim()
                : $"{ToRoleCode(role)}_{Guid.NewGuid():N}";

            var record = new SourceRoleRecord
            {
                Role = role,
                PipeId = resolvedPipeId,
                LocalHandle = normalizedHandle,
                SourceDwgPath = sourceDwgPath?.Trim() ?? (db.Filename ?? string.Empty),
                SourcePipeHandle = !string.IsNullOrWhiteSpace(sourcePipeHandle) ? sourcePipeHandle.Trim() : normalizedHandle,
                SourceAttachmentHandle = sourceAttachmentHandle?.Trim() ?? string.Empty,
                OriginalLayerName = originalLayerName?.Trim() ?? string.Empty,
                OriginalSourceName = originalSourceName?.Trim() ?? string.Empty
            };

            string key = BuildCompositeKey(db, normalizedHandle);
            _recordsByCompositeKey[key] = record;

            if (writeTr != null && writableEntity != null)
            {
                WriteRoleToXData(db, writeTr, writableEntity, record);
            }

            return record;
        }

        /// <summary>
        /// 解析指定实体的来源角色与血缘记录（优先级：实体 PIPE_MAINT_ROLE XData -> 会话内存登记表）。
        /// 严禁仅根据 "0污水-*" 图层前缀猜测角色（满足 T16）。
        /// </summary>
        public SourceRoleRecord ResolveRecord(Database db, string handle, DBObject openEntity = null)
        {
            // 1. 优先从实体 XData 读取持久化角色（支持保存重开图纸后无缝恢复）
            if (openEntity != null)
            {
                SourceRoleRecord fromXData = ReadRoleFromXData(openEntity);
                if (fromXData != null && fromXData.Role != PipeSourceRole.Unknown)
                {
                    if (db != null && !string.IsNullOrWhiteSpace(handle))
                    {
                        _recordsByCompositeKey[BuildCompositeKey(db, handle.Trim())] = fromXData;
                    }
                    return fromXData;
                }
            }

            // 2. 从当前会话内存登记表检索
            if (db != null && !string.IsNullOrWhiteSpace(handle))
            {
                string key = BuildCompositeKey(db, handle.Trim());
                if (_recordsByCompositeKey.TryGetValue(key, out SourceRoleRecord memRecord) && memRecord != null)
                {
                    return memRecord;
                }
            }

            // 3. 若传入了数据库但未传入已打开实体，尝试开启轻量读事务读取 XData
            if (db != null && !string.IsNullOrWhiteSpace(handle) && openEntity == null)
            {
                try
                {
                    long val = Convert.ToInt64(handle.Trim(), 16);
                    if (db.TryGetObjectId(new Handle(val), out ObjectId oid) && !oid.IsNull && oid.IsValid && !oid.IsErased)
                    {
                        using (OpenCloseTransaction tr = db.TransactionManager.StartOpenCloseTransaction())
                        {
                            DBObject obj = tr.GetObject(oid, OpenMode.ForRead, false);
                            SourceRoleRecord xdataRec = ReadRoleFromXData(obj);
                            if (xdataRec != null && xdataRec.Role != PipeSourceRole.Unknown)
                            {
                                _recordsByCompositeKey[BuildCompositeKey(db, handle.Trim())] = xdataRec;
                                return xdataRec;
                            }
                        }
                    }
                }
                catch
                {
                    // 忽略无效句柄或瞬态读取异常
                }
            }

            return null;
        }

        /// <summary>
        /// 获取指定实体的逻辑角色（未登记时返回 PipeSourceRole.Unknown，绝不凭图层前缀盲目推断）。
        /// </summary>
        public PipeSourceRole ResolveRole(Database db, string handle, DBObject openEntity = null)
        {
            SourceRoleRecord rec = ResolveRecord(db, handle, openEntity);
            return rec?.Role ?? PipeSourceRole.Unknown;
        }

        /// <summary>
        /// 获取指定数据库下已登记为目标角色的句柄集合。
        /// </summary>
        public IReadOnlyList<SourceRoleRecord> GetRecordsByRole(Database db, PipeSourceRole role)
        {
            var list = new List<SourceRoleRecord>();
            if (db == null)
                return list;

            string dbPrefix = GetDatabaseIdentity(db) + "|";
            foreach (var kvp in _recordsByCompositeKey)
            {
                if (kvp.Key.StartsWith(dbPrefix, StringComparison.OrdinalIgnoreCase) &&
                    kvp.Value != null &&
                    kvp.Value.Role == role)
                {
                    list.Add(kvp.Value);
                }
            }
            return list;
        }

        /// <summary>
        /// 确保数据库中已注册 PIPE_MAINT_ROLE 扩展数据应用名。
        /// </summary>
        public static void EnsureRoleRegAppRegistered(Database db, Transaction tr)
        {
            if (db == null || tr == null)
                return;

            RegAppTable rat = (RegAppTable)tr.GetObject(db.RegAppTableId, OpenMode.ForRead);
            if (!rat.Has(RoleXDataRegAppName))
            {
                rat.UpgradeOpen();
                var record = new RegAppTableRecord { Name = RoleXDataRegAppName };
                rat.Add(record);
                tr.AddNewlyCreatedDBObject(record, true);
            }
        }

        /// <summary>
        /// 将角色与血缘信息写入实体的 PIPE_MAINT_ROLE XData（不影响 PIPE_CHECK_LINK 等其他 RegApp 下的 XData）。
        /// </summary>
        public static void WriteRoleToXData(Database db, Transaction tr, DBObject writableObj, SourceRoleRecord record)
        {
            if (db == null || tr == null || writableObj == null || record == null)
                return;

            EnsureRoleRegAppRegistered(db, tr);

            using (var rb = new ResultBuffer(
                new TypedValue((int)DxfCode.ExtendedDataRegAppName, RoleXDataRegAppName),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, ToRoleCode(record.Role)),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, record.PipeId ?? string.Empty),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, record.SourceDwgPath ?? string.Empty),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, record.SourcePipeHandle ?? string.Empty),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, record.SourceAttachmentHandle ?? string.Empty),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, record.OriginalLayerName ?? string.Empty),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, record.OriginalSourceName ?? string.Empty)))
            {
                writableObj.XData = rb;
            }
        }

        /// <summary>
        /// 从实体的 PIPE_MAINT_ROLE XData 中读取角色与血缘记录。
        /// </summary>
        public static SourceRoleRecord ReadRoleFromXData(DBObject obj)
        {
            if (obj == null)
                return null;

            try
            {
                using (ResultBuffer rb = obj.GetXDataForApplication(RoleXDataRegAppName))
                {
                    if (rb == null)
                        return null;

                    var strings = new List<string>(8);
                    foreach (TypedValue tv in rb)
                    {
                        if (tv.TypeCode == (short)DxfCode.ExtendedDataAsciiString)
                        {
                            strings.Add(tv.Value?.ToString() ?? string.Empty);
                        }
                    }

                    if (strings.Count == 0)
                        return null;

                    PipeSourceRole role = ParseRoleCode(strings[0]);
                    if (role == PipeSourceRole.Unknown)
                        return null;

                    string localHandle = !obj.ObjectId.IsNull && obj.ObjectId.IsValid
                        ? obj.ObjectId.Handle.ToString()
                        : (obj.Handle.Value != 0 ? obj.Handle.ToString() : string.Empty);

                    return new SourceRoleRecord
                    {
                        Role = role,
                        PipeId = strings.Count > 1 ? strings[1] : string.Empty,
                        SourceDwgPath = strings.Count > 2 ? strings[2] : string.Empty,
                        SourcePipeHandle = strings.Count > 3 ? strings[3] : localHandle,
                        SourceAttachmentHandle = strings.Count > 4 ? strings[4] : string.Empty,
                        OriginalLayerName = strings.Count > 5 ? strings[5] : string.Empty,
                        OriginalSourceName = strings.Count > 6 ? strings[6] : string.Empty,
                        LocalHandle = localHandle
                    };
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 清除实体上的 PIPE_MAINT_ROLE XData（供 Undo 恢复原始状态使用）。
        /// </summary>
        public static void ClearRoleFromXData(DBObject writableObj)
        {
            if (writableObj == null)
                return;

            try
            {
                using (ResultBuffer existing = writableObj.GetXDataForApplication(RoleXDataRegAppName))
                {
                    if (existing == null)
                        return;
                }

                using (var rb = new ResultBuffer(
                    new TypedValue((int)DxfCode.ExtendedDataRegAppName, RoleXDataRegAppName)))
                {
                    writableObj.XData = rb;
                }
            }
            catch
            {
                // Ignore
            }
        }

        public static string ToRoleCode(PipeSourceRole role)
        {
            switch (role)
            {
                case PipeSourceRole.PlanA:
                    return "A";
                case PipeSourceRole.PreviousB:
                    return "B";
                case PipeSourceRole.SurveyC:
                    return "C";
                default:
                    return "UNKNOWN";
            }
        }

        public static PipeSourceRole ParseRoleCode(string code)
        {
            if (string.IsNullOrWhiteSpace(code))
                return PipeSourceRole.Unknown;

            switch (code.Trim().ToUpperInvariant())
            {
                case "A":
                case "PLANA":
                case "PLAN":
                    return PipeSourceRole.PlanA;
                case "B":
                case "PREVIOUSB":
                case "PREVIOUS":
                    return PipeSourceRole.PreviousB;
                case "C":
                case "SURVEYC":
                case "SURVEY":
                    return PipeSourceRole.SurveyC;
                default:
                    return PipeSourceRole.Unknown;
            }
        }

        private static string BuildCompositeKey(Database db, string handle)
        {
            return $"{GetDatabaseIdentity(db)}|{handle.Trim().ToUpperInvariant()}";
        }

        private static string GetDatabaseIdentity(Database db)
        {
            if (db == null)
                return "NULL_DB";

            return $"DB_{db.GetHashCode()}";
        }
    }
}
