using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using process_pipeline.Core.Config;
using process_pipeline.Core.DataSource;
using process_pipeline.Utils;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;
using Database = Autodesk.AutoCAD.DatabaseServices.Database;

namespace process_pipeline.Core.Maintenance
{
    /// <summary>
    /// 单套外部参照参考底图（上版数据或勘测管）的挂载与显示二元状态快照（Stage 11 Commit 11.3）。
    /// </summary>
    public class SingleReferenceXrefState
    {
        public string XrefBlockName { get; set; } = string.Empty;
        public bool IsAttached { get; set; }
        public bool IsVisible { get; set; }
    }

    /// <summary>
    /// 已挂载外部参照的状态摘要记录。
    /// </summary>
    public class ManagedXrefInfo
    {
        public string XrefBlockName { get; set; } = string.Empty;
        public string ResolvedFilePath { get; set; } = string.Empty;
        public ObjectId BlockTableRecordId { get; set; } = ObjectId.Null;
        public bool IsOverlay { get; set; }
        public bool IsUnloaded { get; set; }
        public bool IsVisible { get; set; } = true;
    }

    /// <summary>
    /// 覆盖型外部参照（Overlay Xref）合图工作台管理器（Stage 8 Commit 8.6 & Stage 9 Commit 9.3）。
    /// 
    /// 架构设计原则（经用户拍板确认方案一）：
    /// 1. 作业主图 A.dwg 保持 100% 实体纯净：将上版数据 B.dwg（REF_上版数据）与勘测数据 C.dwg（REF_勘测数据）
    ///    以 Overlay Xref 方式挂载于原点 (0,0,0)，CAD 自动将参照图层隔离为 "REF_*|图层名"（IsDependent=true），绝不污染主图图层与实体表；
    /// 2. 跨图实时落盘与无感刷新：修改磁盘上的 B.dwg 时，通过 <see cref="ExecuteWithUnloadedXref"/> 自动执行
    ///    UnloadXrefs（释放文件锁） -> 后台 SideDatabase 读取修改并原子覆盖保存 -> ReloadXrefs（刷新主图视口）；
    /// 3. 支持通过工具栏 `[参考底图]` 毫秒级显隐切换，以及在核查归档阶段通过 <see cref="DetachReferenceXrefs"/> 一键干净卸载参考底图。
    /// </summary>
    public class WorkbenchXrefManager
    {
        public const string DefaultPreviousXrefName = "REF_上版数据";
        public const string DefaultSurveyXrefName = "REF_勘测数据";
        public const int DefaultXrefFadePercent = 55;

        /// <summary>
        /// 判断两个托管 <see cref="Database"/> 包装对象是否指向同一个底层 C++ <c>AcDbDatabase*</c> 实例。
        /// 注意：AutoCAD .NET 中每次访问 <c>Document.Database</c> 均会通过 <c>DisposableWrapper.Create</c> 分配新的托管包装对象，
        /// 因此严禁使用 <c>object.ReferenceEquals(doc.Database, db)</c>（恒为 false），必须比较 <c>UnmanagedObject</c> 指针。
        /// </summary>
        public static bool IsSameDatabase(Database a, Database b)
        {
            if (ReferenceEquals(a, b))
                return true;
            if (a == null || b == null)
                return false;

            try
            {
                return a.UnmanagedObject != IntPtr.Zero && a.UnmanagedObject == b.UnmanagedObject;
            }
            catch
            {
                return Equals(a, b);
            }
        }

        /// <summary>
        /// 当目标数据库属于当前打开的 MDI 文档且尚未持有写锁（如从无模态 WPF PaletteSet 点击按钮触发）时，自动获取 <see cref="DocumentLock"/>；
        /// 若当前已处于模态命令写锁（AutoWrite / Write / ProtectedAutoWrite）中，则返回 null 避免重复嵌套加锁。
        /// </summary>
        public static DocumentLock AcquireDocumentLockIfNeeded(Database hostDb)
        {
            if (hostDb == null || ConfigManager.IsHeadlessOrSuppressedUi)
                return null;

            try
            {
                var dm = AcadApp.DocumentManager;
                if (dm == null)
                    return null;

                foreach (Document doc in dm)
                {
                    if (doc == null)
                        continue;

                    Database docDb = null;
                    try { docDb = doc.Database; } catch { docDb = null; }
                    if (!IsSameDatabase(docDb, hostDb))
                        continue;

                    DocumentLockMode mode = doc.LockMode();
                    if (mode == DocumentLockMode.None ||
                        mode == DocumentLockMode.NotLocked ||
                        mode == DocumentLockMode.Read)
                    {
                        return doc.LockDocument();
                    }
                    return null;
                }
            }
            catch
            {
                // 忽略无文档或后台非驻留 Database 环境异常
            }
            return null;
        }

        /// <summary>
        /// 仅用于纯只读数据库扫描、预选集同步与瞬态高亮刷新（BUG-20）：
        /// 获取 <see cref="DocumentLockMode.Read"/> 读锁而非默认 Write 锁，
        /// 严防在 Application.Idle 或点击表格行时触发 AutoCAD 写锁清空原生 Redo 栈（导致原生重做按钮变灰）。
        /// </summary>
        public static DocumentLock AcquireReadDocumentLockIfNeeded(Database hostDb)
        {
            if (hostDb == null || (ConfigManager.IsHeadlessOrSuppressedUi && !CadNativeUndoBridge.ForceEnableInHeadlessTest))
                return null;

            try
            {
                var dm = AcadApp.DocumentManager;
                if (dm == null)
                    return null;

                foreach (Document doc in dm)
                {
                    if (doc == null)
                        continue;

                    Database docDb = null;
                    try { docDb = doc.Database; } catch { docDb = null; }
                    if (!IsSameDatabase(docDb, hostDb))
                        continue;

                    DocumentLockMode mode = doc.LockMode();
                    if (mode == DocumentLockMode.None || mode == DocumentLockMode.NotLocked)
                    {
                        return doc.LockDocument(DocumentLockMode.Read, null, null, false);
                    }
                    return null;
                }
            }
            catch
            {
                // 忽略无文档或后台非驻留 Database 环境异常
            }
            return null;
        }

        /// <summary>
        /// 最近一次挂载过程中捕获的非致命诊断提示列表（供状态栏或日志展示）。
        /// </summary>
        public List<string> LastWarnings { get; } = new List<string>();

        /// <summary>
        /// 为当前主图自动按需挂载或更新已绑定的上版 B.dwg 与勘测 C.dwg 覆盖型外部参照（同图或已打开内存无路径模式自动跳过）。
        /// 对上版参照与勘测参照实施独立故障隔离：任一文件异常绝不阻断另一参考底图的正常挂载，也绝不向 UI 抛未处理异常。
        /// </summary>
        public List<ManagedXrefInfo> EnsureDataSourceOverlayXrefs(
            Database hostPlanDb,
            PipeDatasetContext datasetContext,
            int fadePercent = DefaultXrefFadePercent,
            bool includePrevious = true,
            bool includeSurvey = true,
            bool forceVisible = false)
        {
            LastWarnings.Clear();
            var attached = new List<ManagedXrefInfo>();
            if (hostPlanDb == null || datasetContext == null)
                return attached;

            string hostPath = SafeGetFullPath(hostPlanDb.Filename);
            bool anyNewlyAttachedOrReloaded = false;

            if (includePrevious &&
                datasetContext.PreviousDataSource != null &&
                datasetContext.PreviousDataSource.Kind != DataSourceKind.SameDrawing &&
                !string.IsNullOrWhiteSpace(datasetContext.PreviousDataSource.FilePath) &&
                File.Exists(datasetContext.PreviousDataSource.FilePath))
            {
                string prevPath = SafeGetFullPath(datasetContext.PreviousDataSource.FilePath);
                if (!string.Equals(hostPath, prevPath, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        ManagedXrefInfo info = AttachOrUpdateOverlayXref(
                            hostPlanDb,
                            prevPath,
                            DefaultPreviousXrefName,
                            forceVisible,
                            out bool didAttachOrReload);
                        if (info != null)
                            attached.Add(info);
                        if (didAttachOrReload)
                            anyNewlyAttachedOrReloaded = true;
                    }
                    catch (Exception ex)
                    {
                        LastWarnings.Add($"上版底图挂载失败({Path.GetFileName(prevPath)}: {ex.Message})");
                    }
                }
            }

            if (includeSurvey &&
                datasetContext.SurveyDataSource != null &&
                datasetContext.SurveyDataSource.Kind != DataSourceKind.SameDrawing &&
                !string.IsNullOrWhiteSpace(datasetContext.SurveyDataSource.FilePath) &&
                File.Exists(datasetContext.SurveyDataSource.FilePath))
            {
                string surveyPath = SafeGetFullPath(datasetContext.SurveyDataSource.FilePath);
                if (!string.Equals(hostPath, surveyPath, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        ManagedXrefInfo info = AttachOrUpdateOverlayXref(
                            hostPlanDb,
                            surveyPath,
                            DefaultSurveyXrefName,
                            forceVisible,
                            out bool didAttachOrReload);
                        if (info != null)
                            attached.Add(info);
                        if (didAttachOrReload)
                            anyNewlyAttachedOrReloaded = true;
                    }
                    catch (Exception ex)
                    {
                        LastWarnings.Add($"勘测底图挂载失败({Path.GetFileName(surveyPath)}: {ex.Message})");
                    }
                }
            }

            if (attached.Count > 0)
            {
                TryApplyXrefFadeVariable(fadePercent);
                if (anyNewlyAttachedOrReloaded)
                {
                    // 首次挂载或重载外部参照后，必须刷新当前图纸图层表并重生成视口，确保 LAYER 管理器与绘图区立即显示 REF_*|* 图层
                    TryApplyLayerTableChangesAndRefresh(hostPlanDb);
                }
                else
                {
                    TryRefreshActiveViewport(hostPlanDb);
                }
            }

            return attached;
        }

        /// <summary>
        /// 在主图中挂载或更新单个覆盖型外部参照（Overlay Xref），并确保 ModelSpace 原点存在对应的块参照实例。
        /// 兼容处理：
        /// 1. 自动识别无模态 WPF PaletteSet 上下文并按需获取 <see cref="DocumentLock"/>（比较底层 UnmanagedObject 指针而非托管包装引用）；
        /// 2. 自动开启 XLOADCTL=2（副本按需加载），规避外部参照文件同时在其他 MDI 标签页打开时的共享锁冲突。
        /// </summary>
        public ManagedXrefInfo AttachOrUpdateOverlayXref(
            Database hostDb,
            string xrefFilePath,
            string xrefBlockName,
            bool forceVisible = false)
        {
            return AttachOrUpdateOverlayXref(hostDb, xrefFilePath, xrefBlockName, forceVisible, out _);
        }

        /// <summary>
        /// 记录每个宿主文档中已挂载/已重载参考底图的磁盘文件指纹（路径 + UTC 修改时间 + 字节数），
        /// 供跨标签页/跨进程修改保存外部参照 DWG 后以 O(1) 极速检测并按需自动 ReloadXrefs。
        /// </summary>
        private readonly struct LoadedXrefFileStamp
        {
            public string FullPath { get; }
            public long LastWriteUtcTicks { get; }
            public long FileLength { get; }

            public LoadedXrefFileStamp(string fullPath, long lastWriteUtcTicks, long fileLength)
            {
                FullPath = fullPath ?? string.Empty;
                LastWriteUtcTicks = lastWriteUtcTicks;
                FileLength = fileLength;
            }

            public bool Matches(string fullPath, long lastWriteUtcTicks, long fileLength)
            {
                return LastWriteUtcTicks == lastWriteUtcTicks &&
                       FileLength == fileLength &&
                       string.Equals(FullPath, fullPath ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }
        }

        private static readonly object _stampLock = new object();
        private static readonly Dictionary<string, LoadedXrefFileStamp> _loadedXrefStamps =
            new Dictionary<string, LoadedXrefFileStamp>(StringComparer.OrdinalIgnoreCase);

        private static string BuildStampKey(Database hostDb, string xrefBlockName)
        {
            IntPtr ptr = hostDb != null ? hostDb.UnmanagedObject : IntPtr.Zero;
            return $"{ptr.ToInt64()}|{(xrefBlockName ?? string.Empty).Trim()}";
        }

        private static bool TryReadFileStamp(string filePath, out long lastWriteUtcTicks, out long fileLength)
        {
            lastWriteUtcTicks = 0;
            fileLength = 0;
            if (string.IsNullOrWhiteSpace(filePath))
                return false;

            try
            {
                var fi = new FileInfo(filePath);
                if (!fi.Exists)
                    return false;
                lastWriteUtcTicks = fi.LastWriteTimeUtc.Ticks;
                fileLength = fi.Length;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void RecordLoadedXrefStamp(Database hostDb, string xrefBlockName, string fullPath)
        {
            if (hostDb == null || string.IsNullOrWhiteSpace(xrefBlockName))
                return;

            if (!TryReadFileStamp(fullPath, out long ticks, out long len))
                return;

            string key = BuildStampKey(hostDb, xrefBlockName);
            lock (_stampLock)
            {
                _loadedXrefStamps[key] = new LoadedXrefFileStamp(fullPath, ticks, len);
            }
        }

        private static bool IsLoadedXrefStampStale(Database hostDb, string xrefBlockName, string fullPath, bool seedIfMissing)
        {
            if (hostDb == null || string.IsNullOrWhiteSpace(xrefBlockName))
                return false;

            if (!TryReadFileStamp(fullPath, out long ticks, out long len))
                return false;

            string key = BuildStampKey(hostDb, xrefBlockName);
            lock (_stampLock)
            {
                if (!_loadedXrefStamps.TryGetValue(key, out LoadedXrefFileStamp prev))
                {
                    if (seedIfMissing)
                    {
                        _loadedXrefStamps[key] = new LoadedXrefFileStamp(fullPath, ticks, len);
                    }
                    return false;
                }

                return !prev.Matches(fullPath, ticks, len);
            }
        }

        private static void RemoveLoadedXrefStamp(Database hostDb, string xrefBlockName)
        {
            if (hostDb == null || string.IsNullOrWhiteSpace(xrefBlockName))
                return;

            string key = BuildStampKey(hostDb, xrefBlockName);
            lock (_stampLock)
            {
                _loadedXrefStamps.Remove(key);
            }
        }

        /// <summary>
        /// 极速 O(1) 检测宿主图纸已挂载的参考底图（REF_上版数据 / REF_勘测数据）磁盘文件是否已在其他标签页或外部 CAD 进程中被修改保存；
        /// 若有变更则自动调用 ReloadXrefs 刷新图面并同步失效对应后台数据缓存，未变更时零开销跳过。
        /// </summary>
        public List<string> ReloadModifiedReferenceXrefsIfNeeded(
            Database hostDb,
            PipeDatasetContext datasetContext = null)
        {
            var reloadedNames = new List<string>();
            if (hostDb == null)
                return reloadedNames;

            var pendingReload = new List<(ObjectId BtrId, string BlockName, string FullPath)>();
            try
            {
                using (OpenCloseTransaction tr = hostDb.TransactionManager.StartOpenCloseTransaction())
                {
                    if (tr.GetObject(hostDb.BlockTableId, OpenMode.ForRead) is BlockTable bt)
                    {
                        foreach (string name in new[] { DefaultPreviousXrefName, DefaultSurveyXrefName })
                        {
                            if (!bt.Has(name))
                                continue;

                            ObjectId btrId = bt[name];
                            if (tr.GetObject(btrId, OpenMode.ForRead) is BlockTableRecord btr &&
                                (btr.IsFromExternalReference || btr.IsFromOverlayReference) &&
                                !btr.IsUnloaded)
                            {
                                string fullPath = ResolveXrefFullPath(hostDb, btr);
                                if (!string.IsNullOrWhiteSpace(fullPath) &&
                                    IsLoadedXrefStampStale(hostDb, name, fullPath, seedIfMissing: true))
                                {
                                    pendingReload.Add((btrId, name, fullPath));
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                return reloadedNames;
            }

            if (pendingReload.Count == 0)
                return reloadedNames;

            Database prevWorking = HostApplicationServices.WorkingDatabase;
            using (PaletteRefreshManager.SuppressEventsScope())
            using (AcquireDocumentLockIfNeeded(hostDb))
            {
                try
                {
                    HostApplicationServices.WorkingDatabase = hostDb;
                    TryEnsureDemandLoadWithCopy();

                    using (var ids = new ObjectIdCollection())
                    {
                        foreach (var item in pendingReload)
                        {
                            ids.Add(item.BtrId);
                        }
                        hostDb.ReloadXrefs(ids);
                    }

                    foreach (var item in pendingReload)
                    {
                        RecordLoadedXrefStamp(hostDb, item.BlockName, item.FullPath);
                        reloadedNames.Add(item.BlockName);
                    }

                    TryRefreshActiveViewport(hostDb);

                    if (datasetContext != null &&
                        reloadedNames.Any(n => string.Equals(n, DefaultPreviousXrefName, StringComparison.OrdinalIgnoreCase)))
                    {
                        datasetContext.InvalidatePreviousData();
                    }
                }
                catch (Exception ex)
                {
                    LastWarnings.Add($"外部参照自动重载失败：{ex.Message}");
                }
                finally
                {
                    if (prevWorking != null)
                    {
                        try { HostApplicationServices.WorkingDatabase = prevWorking; } catch { }
                    }
                }
            }

            return reloadedNames;
        }

        private ManagedXrefInfo AttachOrUpdateOverlayXref(
            Database hostDb,
            string xrefFilePath,
            string xrefBlockName,
            bool forceVisible,
            out bool didAttachOrReload)
        {
            didAttachOrReload = false;
            if (hostDb == null)
                throw new ArgumentNullException(nameof(hostDb));
            if (string.IsNullOrWhiteSpace(xrefFilePath) || !File.Exists(xrefFilePath))
                throw new FileNotFoundException("外部参照 DWG 文件不存在。", xrefFilePath);
            if (string.IsNullOrWhiteSpace(xrefBlockName))
                throw new ArgumentException("外部参照块名不能为空。", nameof(xrefBlockName));

            string fullPath = Path.GetFullPath(xrefFilePath);
            string blockName = xrefBlockName.Trim();
            ObjectId xrefBtrId = ObjectId.Null;

            Database prevWorking = HostApplicationServices.WorkingDatabase;
            using (PaletteRefreshManager.SuppressEventsScope())
            using (AcquireDocumentLockIfNeeded(hostDb))
            {
                try
                {
                    HostApplicationServices.WorkingDatabase = hostDb;
                    TryEnsureDemandLoadWithCopy();

                    bool alreadyExists = false;
                    bool needsPathReload = false;

                    using (Transaction trCheck = hostDb.TransactionManager.StartTransaction())
                    {
                        BlockTable bt = (BlockTable)trCheck.GetObject(hostDb.BlockTableId, OpenMode.ForRead);
                        if (bt.Has(blockName))
                        {
                            xrefBtrId = bt[blockName];
                            BlockTableRecord existingBtr = (BlockTableRecord)trCheck.GetObject(xrefBtrId, OpenMode.ForRead);
                            if (existingBtr.IsFromExternalReference || existingBtr.IsFromOverlayReference)
                            {
                                alreadyExists = true;
                                string oldPath = ResolveXrefFullPath(hostDb, existingBtr);
                                if (!string.Equals(oldPath, fullPath, StringComparison.OrdinalIgnoreCase))
                                {
                                    existingBtr.UpgradeOpen();
                                    existingBtr.PathName = fullPath;
                                    existingBtr.IsFromOverlayReference = true;
                                    needsPathReload = true;
                                }
                                else if (existingBtr.IsUnloaded && forceVisible)
                                {
                                    needsPathReload = true;
                                }
                                else if (!existingBtr.IsUnloaded &&
                                         IsLoadedXrefStampStale(hostDb, blockName, fullPath, seedIfMissing: true))
                                {
                                    needsPathReload = true;
                                }
                            }
                        }
                        trCheck.Commit();
                    }

                    if (!alreadyExists)
                    {
                        xrefBtrId = hostDb.OverlayXref(fullPath, blockName);
                        RecordLoadedXrefStamp(hostDb, blockName, fullPath);
                        didAttachOrReload = true;
                    }
                    else if (needsPathReload && !xrefBtrId.IsNull)
                    {
                        using (var ids = new ObjectIdCollection(new[] { xrefBtrId }))
                        {
                            hostDb.ReloadXrefs(ids);
                        }
                        RecordLoadedXrefStamp(hostDb, blockName, fullPath);
                        didAttachOrReload = true;
                    }

                    bool isVisibleNow = true;
                    if (!xrefBtrId.IsNull && xrefBtrId.IsValid)
                    {
                        EnsureModelSpaceReferencePlaced(hostDb, xrefBtrId);
                        if (forceVisible)
                        {
                            EnsureXrefDependentLayersVisible(hostDb, blockName);
                        }
                        isVisibleNow = IsSingleXrefVisibleByLayers(hostDb, xrefBtrId, blockName);
                    }

                    return new ManagedXrefInfo
                    {
                        XrefBlockName = blockName,
                        ResolvedFilePath = fullPath,
                        BlockTableRecordId = xrefBtrId,
                        IsOverlay = true,
                        IsUnloaded = false,
                        IsVisible = isVisibleNow
                    };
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
        /// 安全修改外部参照对应的磁盘 DWG 文件（核心双图实时同步通道）：
        /// 1. 若目标 DWG 当前已在另一个 MDI 文档标签页中打开，直接锁定该文档并执行内存事务修改；
        /// 2. 否则，若目标 DWG 已作为 Xref 挂载在主图 hostDb 中，先调用 UnloadXrefs 释放文件锁；
        /// 3. 使用后台 SideDatabase 读取目标文件，执行 writeAction 修改，通过同目录临时文件原子覆盖落盘；
        /// 4. 在 finally 中自动调用 ReloadXrefs 无感刷新主图外部参照显示。
        /// </summary>
        public void ExecuteWithUnloadedXref(
            Database hostDb,
            string targetDwgPath,
            Action<Database> writeAction)
        {
            if (string.IsNullOrWhiteSpace(targetDwgPath))
                throw new ArgumentException("目标 DWG 文件路径不能为空。", nameof(targetDwgPath));
            if (writeAction == null)
                throw new ArgumentNullException(nameof(writeAction));

            string fullTargetPath = Path.GetFullPath(targetDwgPath);
            if (!File.Exists(fullTargetPath))
                throw new FileNotFoundException($"目标 DWG 文件不存在：{fullTargetPath}", fullTargetPath);

            FileAttributes attrs = File.GetAttributes(fullTargetPath);
            if ((attrs & FileAttributes.ReadOnly) == FileAttributes.ReadOnly)
            {
                throw new UnauthorizedAccessException($"[{Rules.MaintenanceRuleEngine.ErrorReadOnlyTarget}] 目标文件处于操作系统只读状态，禁止写回：{fullTargetPath}");
            }

            // 分支 1：若目标文件已在 MDI 多文档中打开（且不是 hostDb 自身），直接在打开的 MDI Database 上执行修改
            Document openMdiDoc = TryFindOpenMdiDocumentByPath(fullTargetPath, excludeDb: hostDb);
            if (openMdiDoc != null && !openMdiDoc.IsDisposed && openMdiDoc.Database != null && !openMdiDoc.Database.IsDisposed)
            {
                Database prevWork = HostApplicationServices.WorkingDatabase;
                try
                {
                    using (AcquireDocumentLockIfNeeded(openMdiDoc.Database))
                    {
                        try
                        {
                            process_pipeline.Utils.GraphicManager.ClearAuxiliaryGraphics(openMdiDoc);
                            openMdiDoc.Editor?.SetImpliedSelection(Array.Empty<ObjectId>());
                        }
                        catch { }

                        HostApplicationServices.WorkingDatabase = openMdiDoc.Database;
                        writeAction(openMdiDoc.Database);

                        try { openMdiDoc.Database.TransactionManager?.QueueForGraphicsFlush(); } catch { }
                        try { openMdiDoc.TransactionManager?.FlushGraphics(); } catch { }
                        try { openMdiDoc.Editor?.UpdateScreen(); } catch { }

                        try
                        {
                            DocumentSessionManager.TryGetSession(openMdiDoc.Database)?.DatasetContext?.InvalidatePreviousData();
                        }
                        catch { }
                    }
                }
                finally
                {
                    if (prevWork != null && !prevWork.IsDisposed)
                    {
                        try { HostApplicationServices.WorkingDatabase = prevWork; } catch { }
                    }
                }
                return;
            }

            // 分支 2：标准磁盘文件模式（UnloadXrefs -> SideDatabase 修改并原子落盘 -> ReloadXrefs）
            List<ObjectId> matchingXrefIds = hostDb != null
                ? FindMatchingXrefBlockIds(hostDb, fullTargetPath)
                : new List<ObjectId>();

            Database prevHostWorking = HostApplicationServices.WorkingDatabase;
            bool unloaded = false;

            using (AcquireDocumentLockIfNeeded(hostDb))
            {
                try
                {
                    if (hostDb != null && matchingXrefIds.Count > 0)
                    {
                        HostApplicationServices.WorkingDatabase = hostDb;
                        using (var idCol = new ObjectIdCollection(matchingXrefIds.ToArray()))
                        {
                            hostDb.UnloadXrefs(idCol);
                            unloaded = true;
                        }
                    }

                    string dir = Path.GetDirectoryName(fullTargetPath) ?? Path.GetTempPath();
                    string tempSavePath = Path.Combine(dir, $".~maint_{Guid.NewGuid():N}.dwg");

                    try
                    {
                        using (var sideDb = new Database(false, true))
                        {
                            sideDb.ReadDwgFile(fullTargetPath, FileOpenMode.OpenForReadAndAllShare, true, "");
                            sideDb.CloseInput(true);

                            Database beforeSideWorking = HostApplicationServices.WorkingDatabase;
                            try
                            {
                                HostApplicationServices.WorkingDatabase = sideDb;
                                writeAction(sideDb);

                                DwgVersion targetVersion = ResolveSafeSaveVersion(sideDb);
                                sideDb.SaveAs(tempSavePath, targetVersion);
                            }
                            finally
                            {
                                // 铁律：必须在 sideDb.Dispose() 之前先把 WorkingDatabase 切回有效主库
                                Database safeRestore = beforeSideWorking ?? hostDb ?? prevHostWorking;
                                if (safeRestore != null && !IsSameDatabase(safeRestore, sideDb))
                                {
                                    try { HostApplicationServices.WorkingDatabase = safeRestore; } catch { }
                                }
                            }
                        }

                        File.Copy(tempSavePath, fullTargetPath, overwrite: true);
                    }
                    finally
                    {
                        if (File.Exists(tempSavePath))
                        {
                            try { File.Delete(tempSavePath); } catch { }
                        }
                    }
                }
                finally
                {
                    if (unloaded && hostDb != null && matchingXrefIds.Count > 0)
                    {
                        try
                        {
                            HostApplicationServices.WorkingDatabase = hostDb;
                            using (var idCol = new ObjectIdCollection(matchingXrefIds.ToArray()))
                            {
                                hostDb.ReloadXrefs(idCol);
                            }
                            using (OpenCloseTransaction trStamp = hostDb.TransactionManager.StartOpenCloseTransaction())
                            {
                                foreach (ObjectId mid in matchingXrefIds)
                                {
                                    if (!mid.IsNull && mid.IsValid && !mid.IsErased &&
                                        trStamp.GetObject(mid, OpenMode.ForRead, false) is BlockTableRecord mbtr &&
                                        !string.IsNullOrWhiteSpace(mbtr.Name))
                                    {
                                        RecordLoadedXrefStamp(hostDb, mbtr.Name, fullTargetPath);
                                    }
                                }
                            }
                        }
                        catch
                        {
                            // 忽略卸载清理期异常
                        }
                    }

                    if (prevHostWorking != null)
                    {
                        HostApplicationServices.WorkingDatabase = prevHostWorking;
                    }
                }
            }
        }

        /// <summary>
        /// 一键卸载并清除主图中的动态维护参考底图（REF_上版数据、REF_勘测数据），使主图恢复零外部参照依赖状态。
        /// </summary>
        public int DetachReferenceXrefs(Database hostDb, IEnumerable<string> targetXrefNames = null)
        {
            if (hostDb == null)
                return 0;

            var nameSet = new HashSet<string>(
                targetXrefNames ?? new[] { DefaultPreviousXrefName, DefaultSurveyXrefName },
                StringComparer.OrdinalIgnoreCase);

            var btrIdsToDetach = new List<ObjectId>();
            Database prevWorking = HostApplicationServices.WorkingDatabase;

            using (PaletteRefreshManager.SuppressEventsScope())
            using (AcquireDocumentLockIfNeeded(hostDb))
            {
                try
                {
                    HostApplicationServices.WorkingDatabase = hostDb;

                    // 阶段 1：删除 ModelSpace 中引用这些 Xref 块表记录的 BlockReference 图元
                    using (Transaction tr = hostDb.TransactionManager.StartTransaction())
                    {
                        BlockTable bt = (BlockTable)tr.GetObject(hostDb.BlockTableId, OpenMode.ForRead);
                        foreach (string name in nameSet)
                        {
                            if (string.IsNullOrWhiteSpace(name) || !bt.Has(name.Trim()))
                                continue;

                            ObjectId btrId = bt[name.Trim()];
                            BlockTableRecord btr = (BlockTableRecord)tr.GetObject(btrId, OpenMode.ForRead);
                            if (btr.IsFromExternalReference || btr.IsFromOverlayReference)
                            {
                                btrIdsToDetach.Add(btrId);
                            }
                        }

                        if (btrIdsToDetach.Count > 0)
                        {
                            var targetSet = new HashSet<ObjectId>(btrIdsToDetach);
                            BlockTableRecord ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                            foreach (ObjectId entId in ms)
                            {
                                if (entId.IsNull || entId.IsErased) continue;
                                if (tr.GetObject(entId, OpenMode.ForRead, false) is BlockReference br &&
                                    targetSet.Contains(br.BlockTableRecord))
                                {
                                    br.UpgradeOpen();
                                    br.Erase(true);
                                }
                            }
                        }

                        tr.Commit();
                    }

                    // 阶段 2：调用 Database.DetachXref 彻底移除外部参照记录及 REF_*| 依赖图层
                    int detachedCount = 0;
                    foreach (ObjectId btrId in btrIdsToDetach)
                    {
                        if (!btrId.IsNull && btrId.IsValid && !btrId.IsErased)
                        {
                            hostDb.DetachXref(btrId);
                            detachedCount++;
                        }
                    }

                    if (detachedCount > 0)
                    {
                        foreach (string refName in nameSet)
                        {
                            RemoveLoadedXrefStamp(hostDb, refName);
                        }
                        TryApplyLayerTableChangesAndRefresh(hostDb);
                    }

                    return detachedCount;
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
        /// 单次事务同步查询上版数据与勘测管两套参考底图的挂载与可见状态（O(1) 块引用反查，严禁全量遍历 ModelSpace）。
        /// </summary>
        public (SingleReferenceXrefState Previous, SingleReferenceXrefState Survey) GetReferenceXrefPairState(Database hostDb)
        {
            var prev = new SingleReferenceXrefState { XrefBlockName = DefaultPreviousXrefName };
            var surv = new SingleReferenceXrefState { XrefBlockName = DefaultSurveyXrefName };

            if (hostDb == null)
                return (prev, surv);

            using (OpenCloseTransaction tr = hostDb.TransactionManager.StartOpenCloseTransaction())
            {
                BlockTable bt = tr.GetObject(hostDb.BlockTableId, OpenMode.ForRead) as BlockTable;
                if (bt == null)
                    return (prev, surv);

                var stateByName = new Dictionary<string, SingleReferenceXrefState>(StringComparer.OrdinalIgnoreCase)
                {
                    [DefaultPreviousXrefName] = prev,
                    [DefaultSurveyXrefName] = surv
                };

                var btrList = new List<(ObjectId BtrId, BlockTableRecord Btr, string Name, bool IsUnloaded)>(2);
                var btrIdByXrefName = new Dictionary<string, ObjectId>(StringComparer.OrdinalIgnoreCase);

                foreach (string name in new[] { DefaultPreviousXrefName, DefaultSurveyXrefName })
                {
                    if (!bt.Has(name))
                        continue;

                    ObjectId btrId = bt[name];
                    if (tr.GetObject(btrId, OpenMode.ForRead) is BlockTableRecord btr &&
                        (btr.IsFromExternalReference || btr.IsFromOverlayReference))
                    {
                        string resolvedName = btr.Name ?? name;
                        btrList.Add((btrId, btr, resolvedName, btr.IsUnloaded));
                        btrIdByXrefName[resolvedName] = btrId;
                        stateByName[name].IsAttached = true;
                    }
                }

                if (btrList.Count == 0)
                    return (prev, surv);

                ObjectId modelSpaceId = bt[BlockTableRecord.ModelSpace];
                var visibleBtrSet = CollectVisibleModelSpaceXrefBtrIds(tr, modelSpaceId, btrList);

                var totalDepLayersByBtr = new Dictionary<ObjectId, int>(btrList.Count);
                var visibleDepLayersByBtr = new Dictionary<ObjectId, int>(btrList.Count);
                if (tr.GetObject(hostDb.LayerTableId, OpenMode.ForRead) is LayerTable lt)
                {
                    foreach (ObjectId lid in lt)
                    {
                        if (lid.IsNull || lid.IsErased) continue;
                        if (tr.GetObject(lid, OpenMode.ForRead) is LayerTableRecord ltr &&
                            TryExtractXrefPrefix(ltr.Name, out string xrefPrefix) &&
                            btrIdByXrefName.TryGetValue(xrefPrefix, out ObjectId ownerBtrId))
                        {
                            totalDepLayersByBtr[ownerBtrId] =
                                (totalDepLayersByBtr.TryGetValue(ownerBtrId, out int tot) ? tot : 0) + 1;
                            if (!ltr.IsOff && !ltr.IsFrozen)
                            {
                                visibleDepLayersByBtr[ownerBtrId] =
                                    (visibleDepLayersByBtr.TryGetValue(ownerBtrId, out int vis) ? vis : 0) + 1;
                            }
                        }
                    }
                }

                foreach (var entry in btrList)
                {
                    if (entry.IsUnloaded || !visibleBtrSet.Contains(entry.BtrId))
                        continue;

                    int totLayers = totalDepLayersByBtr.TryGetValue(entry.BtrId, out int t) ? t : 0;
                    int visLayers = visibleDepLayersByBtr.TryGetValue(entry.BtrId, out int v) ? v : 0;
                    if (totLayers == 0 || visLayers > 0)
                    {
                        if (stateByName.TryGetValue(entry.Name, out var st))
                        {
                            st.IsVisible = true;
                        }
                    }
                }

                return (prev, surv);
            }
        }

        private static HashSet<ObjectId> CollectVisibleModelSpaceXrefBtrIds(
            OpenCloseTransaction tr,
            ObjectId modelSpaceId,
            IEnumerable<(ObjectId BtrId, BlockTableRecord Btr, string Name, bool IsUnloaded)> targetBtrs)
        {
            var visibleBtrSet = new HashSet<ObjectId>();
            foreach (var entry in targetBtrs)
            {
                if (entry.Btr == null || entry.IsUnloaded)
                    continue;

                using (ObjectIdCollection refIds = entry.Btr.GetBlockReferenceIds(directOnly: true, forceValidity: false))
                {
                    if (refIds == null || refIds.Count == 0)
                        continue;

                    foreach (ObjectId refId in refIds)
                    {
                        if (refId.IsNull || refId.IsErased)
                            continue;

                        if (tr.GetObject(refId, OpenMode.ForRead, false) is BlockReference br &&
                            !br.IsErased &&
                            br.OwnerId == modelSpaceId &&
                            br.Visible)
                        {
                            visibleBtrSet.Add(entry.BtrId);
                            break;
                        }
                    }
                }
            }
            return visibleBtrSet;
        }

        /// <summary>
        /// 查询单套参考底图（REF_上版数据 或 REF_勘测数据）的独立挂载与图层可见状态（Stage 11 Commit 11.3）。
        /// </summary>
        public SingleReferenceXrefState GetSingleReferenceXrefState(Database hostDb, string xrefBlockName)
        {
            string targetName = string.IsNullOrWhiteSpace(xrefBlockName) ? DefaultPreviousXrefName : xrefBlockName.Trim();
            var summary = GetReferenceXrefVisibilitySummary(hostDb, new[] { targetName });
            return new SingleReferenceXrefState
            {
                XrefBlockName = targetName,
                IsAttached = summary.AttachedCount > 0,
                IsVisible = summary.VisibleCount > 0
            };
        }

        /// <summary>
        /// 按需单独挂载或刷新单套参考底图（仅挂载上版数据或仅挂载勘测管，绝不连带另一套，Stage 11 Commit 11.3）。
        /// </summary>
        public ManagedXrefInfo AttachSingleReferenceXref(
            Database hostDb,
            PipeDatasetContext datasetContext,
            bool isPreviousData,
            bool forceVisible = true)
        {
            var list = EnsureDataSourceOverlayXrefs(
                hostDb,
                datasetContext,
                includePrevious: isPreviousData,
                includeSurvey: !isPreviousData,
                forceVisible: forceVisible);
            return list.FirstOrDefault();
        }

        /// <summary>
        /// 单独切换某一套已挂载参考底图的图层显示/隐藏（保持外部参照挂载状态不变，与 CAD 原生 LAYER 面板同源同步，Stage 11 Commit 11.3）。
        /// </summary>
        public int SetSingleReferenceXrefVisibility(Database hostDb, string xrefBlockName, bool visible)
        {
            if (hostDb == null || string.IsNullOrWhiteSpace(xrefBlockName))
                return 0;

            return SetReferenceXrefsVisibility(hostDb, visible, new[] { xrefBlockName.Trim() });
        }

        /// <summary>
        /// 单独拆离（Detach）某一套已挂载参考底图及其 REF_*| 依赖图层，不影响另一套参照（Stage 11 Commit 11.3）。
        /// </summary>
        public int DetachSingleReferenceXref(Database hostDb, string xrefBlockName)
        {
            if (hostDb == null || string.IsNullOrWhiteSpace(xrefBlockName))
                return 0;

            return DetachReferenceXrefs(hostDb, new[] { xrefBlockName.Trim() });
        }

        /// <summary>
        /// 查询当前主图中已挂载的参考底图（REF_上版数据、REF_勘测数据）数量与可见性摘要（Stage 9 Commit 9.3）：
        /// 与 AutoCAD 原生 LAYER 图层管理器状态同源联动——当参照未卸载、块参照存在且至少存在一个开启（!IsOff && !IsFrozen）的依赖图层时视为已显示。
        /// </summary>
        public (int AttachedCount, int VisibleCount, List<string> AttachedNames) GetReferenceXrefVisibilitySummary(
            Database hostDb,
            IEnumerable<string> targetXrefNames = null)
        {
            var attachedNames = new List<string>();
            if (hostDb == null)
                return (0, 0, attachedNames);

            var nameSet = new HashSet<string>(
                targetXrefNames ?? new[] { DefaultPreviousXrefName, DefaultSurveyXrefName },
                StringComparer.OrdinalIgnoreCase);

            using (OpenCloseTransaction tr = hostDb.TransactionManager.StartOpenCloseTransaction())
            {
                BlockTable bt = tr.GetObject(hostDb.BlockTableId, OpenMode.ForRead) as BlockTable;
                if (bt == null)
                    return (0, 0, attachedNames);

                var targetBtrMap = new Dictionary<ObjectId, (string Name, bool IsUnloaded)>();
                var targetBtrList = new List<(ObjectId BtrId, BlockTableRecord Btr, string Name, bool IsUnloaded)>();
                var btrIdByXrefName = new Dictionary<string, ObjectId>(StringComparer.OrdinalIgnoreCase);
                foreach (string name in nameSet)
                {
                    if (string.IsNullOrWhiteSpace(name) || !bt.Has(name.Trim()))
                        continue;

                    ObjectId btrId = bt[name.Trim()];
                    if (tr.GetObject(btrId, OpenMode.ForRead) is BlockTableRecord btr &&
                        (btr.IsFromExternalReference || btr.IsFromOverlayReference))
                    {
                        string resolvedName = btr.Name ?? name.Trim();
                        targetBtrMap[btrId] = (resolvedName, btr.IsUnloaded);
                        targetBtrList.Add((btrId, btr, resolvedName, btr.IsUnloaded));
                        btrIdByXrefName[resolvedName] = btrId;
                        attachedNames.Add(resolvedName);
                    }
                }

                if (targetBtrMap.Count == 0)
                    return (0, 0, attachedNames);

                // O(1) 块引用反查，替代全图 ModelSpace 遍历，消除打开/切换大图时的多余扫描耗时
                ObjectId modelSpaceId = bt[BlockTableRecord.ModelSpace];
                var visibleBtrSet = CollectVisibleModelSpaceXrefBtrIds(tr, modelSpaceId, targetBtrList);

                var totalDepLayersByBtr = new Dictionary<ObjectId, int>();
                var visibleDepLayersByBtr = new Dictionary<ObjectId, int>();
                if (tr.GetObject(hostDb.LayerTableId, OpenMode.ForRead) is LayerTable lt)
                {
                    foreach (ObjectId lid in lt)
                    {
                        if (lid.IsNull || lid.IsErased) continue;
                        if (tr.GetObject(lid, OpenMode.ForRead) is LayerTableRecord ltr &&
                            TryExtractXrefPrefix(ltr.Name, out string xrefPrefix) &&
                            btrIdByXrefName.TryGetValue(xrefPrefix, out ObjectId ownerBtrId))
                        {
                            totalDepLayersByBtr[ownerBtrId] =
                                (totalDepLayersByBtr.TryGetValue(ownerBtrId, out int tot) ? tot : 0) + 1;
                            if (!ltr.IsOff && !ltr.IsFrozen)
                            {
                                visibleDepLayersByBtr[ownerBtrId] =
                                    (visibleDepLayersByBtr.TryGetValue(ownerBtrId, out int vis) ? vis : 0) + 1;
                            }
                        }
                    }
                }

                int visibleCount = targetBtrMap.Count(kvp =>
                {
                    if (kvp.Value.IsUnloaded || !visibleBtrSet.Contains(kvp.Key))
                        return false;

                    int totLayers = totalDepLayersByBtr.TryGetValue(kvp.Key, out int t) ? t : 0;
                    int visLayers = visibleDepLayersByBtr.TryGetValue(kvp.Key, out int v) ? v : 0;
                    return totLayers == 0 || visLayers > 0;
                });

                return (targetBtrMap.Count, visibleCount, attachedNames);
            }
        }

        /// <summary>
        /// 快捷切换已挂载参考底图（REF_上版数据、REF_勘测数据）的显示/隐藏状态（Stage 9 Commit 9.3）：
        /// 严格对齐 AutoCAD 原生 LAYER 图层管理机制并保持纯粹直白的“全开 / 全关”总控语义：
        /// 1. 始终保持外部参照块实例 <c>BlockReference.Visible = true</c>（绝不使用对象级隐藏锁死原生 LAYER 面板）；
        /// 2. 点击隐藏时将全部 <c>REF_*|*</c> 外部参照依赖图层设为 <c>IsOff = true</c>（全部关闭），
        ///    点击显示时将全部 <c>REF_*|*</c> 外部参照依赖图层设为 <c>IsOff = false</c>（全部打开），
        ///    并调用 <c>ApplyCurDwgLayerTableChanges</c> 实时同步 CAD 图层管理器与视口。
        /// </summary>
        public int SetReferenceXrefsVisibility(
            Database hostDb,
            bool visible,
            IEnumerable<string> targetXrefNames = null)
        {
            if (hostDb == null)
                return 0;

            var nameSet = new HashSet<string>(
                targetXrefNames ?? new[] { DefaultPreviousXrefName, DefaultSurveyXrefName },
                StringComparer.OrdinalIgnoreCase);

            Database prevWorking = HostApplicationServices.WorkingDatabase;
            using (PaletteRefreshManager.SuppressEventsScope())
            using (AcquireDocumentLockIfNeeded(hostDb))
            {
                try
                {
                    HostApplicationServices.WorkingDatabase = hostDb;
                    var targetBtrIds = new List<ObjectId>();
                    var matchedXrefNameSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var unloadedBtrIdsToReload = new List<ObjectId>();

                    using (Transaction trCheck = hostDb.TransactionManager.StartTransaction())
                    {
                        BlockTable bt = (BlockTable)trCheck.GetObject(hostDb.BlockTableId, OpenMode.ForRead);
                        foreach (string name in nameSet)
                        {
                            if (string.IsNullOrWhiteSpace(name) || !bt.Has(name.Trim()))
                                continue;

                            ObjectId btrId = bt[name.Trim()];
                            if (trCheck.GetObject(btrId, OpenMode.ForRead) is BlockTableRecord btr &&
                                (btr.IsFromExternalReference || btr.IsFromOverlayReference))
                            {
                                targetBtrIds.Add(btrId);
                                matchedXrefNameSet.Add(btr.Name ?? name.Trim());
                                if (visible && btr.IsUnloaded)
                                {
                                    unloadedBtrIdsToReload.Add(btrId);
                                }
                            }
                        }
                        trCheck.Commit();
                    }

                    if (targetBtrIds.Count == 0)
                        return 0;

                    if (visible && unloadedBtrIdsToReload.Count > 0)
                    {
                        using (var col = new ObjectIdCollection(unloadedBtrIdsToReload.ToArray()))
                        {
                            hostDb.ReloadXrefs(col);
                        }
                    }

                    // 无论显示或隐藏，始终确保 ModelSpace 中的参照块实例存在且 Visible = true（自愈旧会话可能残留的对象级隐藏）
                    foreach (ObjectId btrId in targetBtrIds)
                    {
                        EnsureModelSpaceReferencePlaced(hostDb, btrId);
                    }

                    using (Transaction trLayers = hostDb.TransactionManager.StartTransaction())
                    {
                        LayerTable lt = (LayerTable)trLayers.GetObject(hostDb.LayerTableId, OpenMode.ForRead);
                        foreach (ObjectId lid in lt)
                        {
                            if (lid.IsNull || lid.IsErased) continue;
                            if (!(trLayers.GetObject(lid, OpenMode.ForRead) is LayerTableRecord ltr) ||
                                !TryExtractXrefPrefix(ltr.Name, out string xrefPrefix) ||
                                !matchedXrefNameSet.Contains(xrefPrefix))
                            {
                                continue;
                            }

                            if (!visible)
                            {
                                if (!ltr.IsOff)
                                {
                                    ltr.UpgradeOpen();
                                    ltr.IsOff = true;
                                }
                            }
                            else
                            {
                                if (ltr.IsOff || ltr.IsFrozen)
                                {
                                    ltr.UpgradeOpen();
                                    ltr.IsOff = false;
                                    if (ltr.IsFrozen)
                                    {
                                        ltr.IsFrozen = false;
                                    }
                                }
                            }
                        }

                        trLayers.Commit();
                    }

                    TryApplyLayerTableChangesAndRefresh(hostDb);
                    return targetBtrIds.Count;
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
        /// 查询当前主图中已挂载的全部受管外部参照列表。
        /// </summary>
        public List<ManagedXrefInfo> GetAttachedManagedXrefs(Database hostDb)
        {
            var list = new List<ManagedXrefInfo>();
            if (hostDb == null)
                return list;

            using (OpenCloseTransaction tr = hostDb.TransactionManager.StartOpenCloseTransaction())
            {
                BlockTable bt = tr.GetObject(hostDb.BlockTableId, OpenMode.ForRead) as BlockTable;
                if (bt == null)
                    return list;

                var visibleBtrSet = new HashSet<ObjectId>();
                BlockTableRecord ms = tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead) as BlockTableRecord;
                if (ms != null)
                {
                    foreach (ObjectId entId in ms)
                    {
                        if (entId.IsNull || entId.IsErased) continue;
                        if (tr.GetObject(entId, OpenMode.ForRead, false) is BlockReference br && br.Visible)
                        {
                            visibleBtrSet.Add(br.BlockTableRecord);
                        }
                    }
                }

                var totalDepByPrefix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var visibleDepByPrefix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                if (tr.GetObject(hostDb.LayerTableId, OpenMode.ForRead) is LayerTable lt)
                {
                    foreach (ObjectId lid in lt)
                    {
                        if (lid.IsNull || lid.IsErased) continue;
                        if (tr.GetObject(lid, OpenMode.ForRead) is LayerTableRecord ltr &&
                            TryExtractXrefPrefix(ltr.Name, out string prefix))
                        {
                            totalDepByPrefix[prefix] = (totalDepByPrefix.TryGetValue(prefix, out int t) ? t : 0) + 1;
                            if (!ltr.IsOff && !ltr.IsFrozen)
                            {
                                visibleDepByPrefix[prefix] = (visibleDepByPrefix.TryGetValue(prefix, out int v) ? v : 0) + 1;
                            }
                        }
                    }
                }

                foreach (ObjectId btrId in bt)
                {
                    if (btrId.IsNull || btrId.IsErased) continue;
                    if (tr.GetObject(btrId, OpenMode.ForRead) is BlockTableRecord btr &&
                        (btr.IsFromExternalReference || btr.IsFromOverlayReference))
                    {
                        string xName = btr.Name ?? string.Empty;
                        int totL = totalDepByPrefix.TryGetValue(xName, out int tl) ? tl : 0;
                        int visL = visibleDepByPrefix.TryGetValue(xName, out int vl) ? vl : 0;
                        bool layerVisible = totL == 0 || visL > 0;

                        list.Add(new ManagedXrefInfo
                        {
                            XrefBlockName = xName,
                            ResolvedFilePath = SafeGetFullPath(btr.PathName),
                            BlockTableRecordId = btrId,
                            IsOverlay = btr.IsFromOverlayReference,
                            IsUnloaded = btr.IsUnloaded,
                            IsVisible = !btr.IsUnloaded && visibleBtrSet.Contains(btrId) && layerVisible
                        });
                    }
                }
            }

            return list;
        }

        /// <summary>
        /// 判断图层名是否属于外部参照依赖图层（含 "|" 分隔符）。
        /// </summary>
        public static bool IsXrefDependentLayerName(string layerName)
        {
            return !string.IsNullOrEmpty(layerName) && layerName.IndexOf('|') >= 0;
        }

        private static bool TryExtractXrefPrefix(string layerName, out string xrefPrefix)
        {
            xrefPrefix = string.Empty;
            if (string.IsNullOrWhiteSpace(layerName))
                return false;

            int barIdx = layerName.IndexOf('|');
            if (barIdx <= 0)
                return false;

            xrefPrefix = layerName.Substring(0, barIdx).Trim();
            return xrefPrefix.Length > 0;
        }

        private static void EnsureXrefDependentLayersVisible(Database hostDb, string xrefBlockName)
        {
            if (hostDb == null || string.IsNullOrWhiteSpace(xrefBlockName))
                return;

            bool changed = false;
            using (Transaction tr = hostDb.TransactionManager.StartTransaction())
            {
                LayerTable lt = (LayerTable)tr.GetObject(hostDb.LayerTableId, OpenMode.ForRead);
                foreach (ObjectId lid in lt)
                {
                    if (lid.IsNull || lid.IsErased) continue;
                    if (tr.GetObject(lid, OpenMode.ForRead) is LayerTableRecord ltr &&
                        TryExtractXrefPrefix(ltr.Name, out string prefix) &&
                        string.Equals(prefix, xrefBlockName.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        if (ltr.IsOff || ltr.IsFrozen)
                        {
                            ltr.UpgradeOpen();
                            ltr.IsOff = false;
                            if (ltr.IsFrozen)
                            {
                                ltr.IsFrozen = false;
                            }
                            changed = true;
                        }
                    }
                }

                tr.Commit();
            }

            if (changed)
            {
                TryApplyLayerTableChangesAndRefresh(hostDb);
            }
        }

        private static bool IsSingleXrefVisibleByLayers(Database hostDb, ObjectId xrefBtrId, string xrefBlockName)
        {
            using (OpenCloseTransaction tr = hostDb.TransactionManager.StartOpenCloseTransaction())
            {
                if (!(tr.GetObject(xrefBtrId, OpenMode.ForRead) is BlockTableRecord btr) || btr.IsUnloaded)
                    return false;

                if (!(tr.GetObject(hostDb.LayerTableId, OpenMode.ForRead) is LayerTable lt))
                    return true;

                int totalDep = 0;
                int visibleDep = 0;
                foreach (ObjectId lid in lt)
                {
                    if (lid.IsNull || lid.IsErased) continue;
                    if (tr.GetObject(lid, OpenMode.ForRead) is LayerTableRecord ltr &&
                        TryExtractXrefPrefix(ltr.Name, out string prefix) &&
                        string.Equals(prefix, xrefBlockName.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        totalDep++;
                        if (!ltr.IsOff && !ltr.IsFrozen)
                        {
                            visibleDep++;
                        }
                    }
                }

                return totalDep == 0 || visibleDep > 0;
            }
        }

        public static void TryApplyXrefFadeVariable(int fadePercent = DefaultXrefFadePercent)
        {
            if (ConfigManager.IsHeadlessOrSuppressedUi)
                return;

            try
            {
                int clamped = Math.Max(0, Math.Min(90, fadePercent));
                AcadApp.SetSystemVariable("XDWGFADECTL", clamped);
            }
            catch
            {
                // 忽略无活动视图或系统变量只读环境异常
            }
        }

        private static void EnsureModelSpaceReferencePlaced(Database hostDb, ObjectId xrefBtrId)
        {
            using (Transaction tr = hostDb.TransactionManager.StartTransaction())
            {
                BlockTable bt = (BlockTable)tr.GetObject(hostDb.BlockTableId, OpenMode.ForRead);
                BlockTableRecord ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

                BlockReference matchedBr = null;
                foreach (ObjectId entId in ms)
                {
                    if (entId.IsNull || entId.IsErased) continue;
                    if (tr.GetObject(entId, OpenMode.ForRead, false) is BlockReference existingBr &&
                        existingBr.BlockTableRecord == xrefBtrId)
                    {
                        matchedBr = existingBr;
                        break;
                    }
                }

                if (matchedBr == null)
                {
                    LayerTable lt = (LayerTable)tr.GetObject(hostDb.LayerTableId, OpenMode.ForRead);
                    ms.UpgradeOpen();
                    var br = new BlockReference(Point3d.Origin, xrefBtrId);
                    br.SetDatabaseDefaults(hostDb);
                    br.Visible = true;
                    if (lt.Has("0"))
                    {
                        br.LayerId = lt["0"];
                    }
                    ms.AppendEntity(br);
                    tr.AddNewlyCreatedDBObject(br, true);
                    br.RecordGraphicsModified(true);
                }
                else if (!matchedBr.Visible)
                {
                    matchedBr.UpgradeOpen();
                    matchedBr.Visible = true;
                    matchedBr.RecordGraphicsModified(true);
                }

                tr.Commit();
            }
        }

        private static void TryApplyLayerTableChangesAndRefresh(Database hostDb)
        {
            if (hostDb == null || hostDb.IsDisposed || ConfigManager.IsHeadlessOrSuppressedUi)
                return;

            try
            {
                var dm = AcadApp.DocumentManager;
                var activeDoc = dm?.MdiActiveDocument;
                if (activeDoc != null && !activeDoc.IsDisposed && IsSameDatabase(activeDoc.Database, hostDb))
                {
                    bool isAppContext = dm != null && dm.IsApplicationContext;
                    try { activeDoc.Editor?.ApplyCurDwgLayerTableChanges(); } catch { }
                    if (!isAppContext)
                    {
                        // 遵循 AutoCAD 官方限制：仅在标准命令上下文中允许调用 Editor.Regen()，无模式 ApplicationContext 严禁调用 Regen
                        try { activeDoc.Editor?.Regen(); } catch { }
                    }
                    else
                    {
                        try { hostDb.TransactionManager?.QueueForGraphicsFlush(); } catch { }
                        try { activeDoc.TransactionManager?.FlushGraphics(); } catch { }
                    }
                    try { activeDoc.Editor?.UpdateScreen(); } catch { }
                }
            }
            catch
            {
                // Ignore
            }
        }

        private static void TryRefreshActiveViewport(Database hostDb)
        {
            if (hostDb == null || ConfigManager.IsHeadlessOrSuppressedUi)
                return;

            try
            {
                var activeDoc = AcadApp.DocumentManager?.MdiActiveDocument;
                if (activeDoc != null && IsSameDatabase(activeDoc.Database, hostDb))
                {
                    try { hostDb.TransactionManager?.QueueForGraphicsFlush(); } catch { }
                    try { activeDoc.TransactionManager?.FlushGraphics(); } catch { }
                    try { activeDoc.Editor?.UpdateScreen(); } catch { }
                }
            }
            catch
            {
                // Ignore
            }
        }

        private static List<ObjectId> FindMatchingXrefBlockIds(Database hostDb, string fullTargetPath)
        {
            var ids = new List<ObjectId>();

            using (OpenCloseTransaction tr = hostDb.TransactionManager.StartOpenCloseTransaction())
            {
                BlockTable bt = tr.GetObject(hostDb.BlockTableId, OpenMode.ForRead) as BlockTable;
                if (bt == null)
                    return ids;

                foreach (ObjectId btrId in bt)
                {
                    if (btrId.IsNull || btrId.IsErased) continue;
                    if (tr.GetObject(btrId, OpenMode.ForRead) is BlockTableRecord btr &&
                        (btr.IsFromExternalReference || btr.IsFromOverlayReference) &&
                        !btr.IsUnloaded)
                    {
                        string xrefPath = ResolveXrefFullPath(hostDb, btr);
                        if (string.Equals(xrefPath, fullTargetPath, StringComparison.OrdinalIgnoreCase))
                        {
                            ids.Add(btrId);
                        }
                    }
                }
            }
            return ids;
        }

        private static void TryEnsureDemandLoadWithCopy()
        {
            if (ConfigManager.IsHeadlessOrSuppressedUi)
                return;

            try
            {
                object cur = AcadApp.GetSystemVariable("XLOADCTL");
                if (cur != null && Convert.ToInt32(cur) != 2)
                {
                    AcadApp.SetSystemVariable("XLOADCTL", 2);
                }
            }
            catch
            {
                // 忽略只读或无上下文环境异常
            }
        }

        private static Document TryFindOpenMdiDocumentByPath(string fullPath, Database excludeDb)
        {
            try
            {
                var dm = AcadApp.DocumentManager;
                if (dm == null)
                    return null;

                foreach (Document doc in dm)
                {
                    if (doc?.Database == null || IsSameDatabase(doc.Database, excludeDb))
                        continue;

                    string docPath = SafeGetFullPath(doc.Database.Filename);
                    if (!string.IsNullOrWhiteSpace(docPath) &&
                        string.Equals(docPath, fullPath, StringComparison.OrdinalIgnoreCase))
                    {
                        return doc;
                    }
                }
            }
            catch
            {
                // Ignore
            }
            return null;
        }

        private static DwgVersion ResolveSafeSaveVersion(Database db)
        {
            try
            {
                DwgVersion orig = db.OriginalFileVersion;
                if (orig == DwgVersion.AC1024 || orig == DwgVersion.AC1027 || orig == DwgVersion.AC1032)
                {
                    return orig;
                }
            }
            catch
            {
                // Ignore
            }
            return DwgVersion.Current;
        }

        /// <summary>
        /// 解析外部参照块表记录的真实磁盘绝对路径：
        /// 兼容 AutoCAD 2019 默认 REFPATHTYPE=1 保存的相对路径（如 ".\上版数据.dwg"），优先读取已解析 XrefDatabase.Filename，
        /// 其次相对宿主图纸 hostDb.Filename 所在目录拼接为绝对路径，避免被进程工作目录误解析。
        /// </summary>
        private static string ResolveXrefFullPath(Database hostDb, BlockTableRecord btr)
        {
            if (btr == null)
                return string.Empty;

            try
            {
                Database xrefDb = btr.GetXrefDatabase(false);
                if (xrefDb != null && !string.IsNullOrWhiteSpace(xrefDb.Filename) && File.Exists(xrefDb.Filename))
                {
                    return SafeGetFullPath(xrefDb.Filename);
                }
            }
            catch { }

            string raw = (btr.PathName ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;

            try
            {
                if (!Path.IsPathRooted(raw))
                {
                    string hostFile = hostDb?.Filename;
                    if (!string.IsNullOrWhiteSpace(hostFile))
                    {
                        string hostDir = Path.GetDirectoryName(hostFile);
                        if (!string.IsNullOrWhiteSpace(hostDir))
                        {
                            return Path.GetFullPath(Path.Combine(hostDir, raw));
                        }
                    }
                }
            }
            catch { }

            return SafeGetFullPath(raw);
        }

        private static string SafeGetFullPath(string rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                return string.Empty;
            try
            {
                return Path.GetFullPath(rawPath.Trim());
            }
            catch
            {
                return rawPath.Trim();
            }
        }
    }
}
