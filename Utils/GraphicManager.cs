using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;
using Autodesk.AutoCAD.Windows;
using Autodesk.AutoCAD.ApplicationServices;
using process_pipeline.Commands;
using process_pipeline.Core;
using process_pipeline.Core.Maintenance;
using process_pipeline.Core.Maintenance.Domain;
using process_pipeline.Forms;
using process_pipeline.Models;

namespace process_pipeline.Utils
{    
    public static class GraphicManager
    {
        private sealed class TransientEntry
        {
            public Drawable Drawable { get; set; }
            public bool RequiresViewRefresh { get; set; }
            public bool AddedToAcGs { get; set; }
        }

        private sealed class DocumentTransientBucket
        {
            public IntPtr DocDbPtr { get; }
            public List<TransientEntry> ActiveEntries { get; } = new List<TransientEntry>();
            public List<TransientEntry> DeferredEraseEntries { get; } = new List<TransientEntry>();
            public List<TransientHandleBadgeSpec> ActiveBadges { get; } = new List<TransientHandleBadgeSpec>();

            public DocumentTransientBucket(IntPtr docDbPtr)
            {
                DocDbPtr = docDbPtr;
            }
        }

        // 按宿主文档（Database.UnmanagedObject）隔离每张图纸各自的瞬态图形，严禁跨文档混用与跨库擦除
        private static readonly Dictionary<IntPtr, DocumentTransientBucket> _bucketsByDocDbPtr =
            new Dictionary<IntPtr, DocumentTransientBucket>();

        private static bool _docEventsHooked;
        private static readonly IntegerCollection EmptyViewports = new IntegerCollection();
        private static Document _viewSubscribedDoc;
        private static IntPtr _viewSubscribedDocDbPtr = IntPtr.Zero;
        private static double _lastSubscribedViewSize = -1.0;
        private static bool _pendingIdleViewRefresh;
        private static bool _isUpdatingViewTransients;

        private static IntPtr ResolveActiveDocDbPtr(out Document activeDoc)
        {
            activeDoc = null;
            try
            {
                activeDoc = AcadApp.DocumentManager?.MdiActiveDocument;
                if (activeDoc != null && !activeDoc.IsDisposed && activeDoc.Database != null)
                {
                    return activeDoc.Database.UnmanagedObject;
                }
            }
            catch
            {
                activeDoc = null;
            }
            return IntPtr.Zero;
        }

        private static IntPtr ResolveDocDbPtr(Document doc)
        {
            if (doc == null)
                return IntPtr.Zero;
            try
            {
                if (!doc.IsDisposed && doc.Database != null)
                {
                    return doc.Database.UnmanagedObject;
                }
            }
            catch { }
            return IntPtr.Zero;
        }

        private static DocumentTransientBucket GetBucketForActiveDocument(bool createIfMissing)
        {
            IntPtr key = ResolveActiveDocDbPtr(out _);
            if (_bucketsByDocDbPtr.TryGetValue(key, out DocumentTransientBucket bucket))
                return bucket;

            if (!createIfMissing)
                return null;

            bucket = new DocumentTransientBucket(key);
            _bucketsByDocDbPtr[key] = bucket;
            return bucket;
        }

        /// <summary>
        /// 当前活动文档的瞬态图形数量（供诊断与自动化测试断言）。
        /// </summary>
        public static int ActiveTransientCount =>
            GetBucketForActiveDocument(createIfMissing: false)?.ActiveEntries.Count ?? 0;

        /// <summary>
        /// 当前活动文档随视口缩放动态刷新的屏幕恒定像素瞬态图形数量（单选 > 0，多选自动降级原生轻量图元时为 0）。
        /// </summary>
        public static int ActiveViewResponsiveCount
        {
            get
            {
                var bucket = GetBucketForActiveDocument(createIfMissing: false);
                if (bucket == null) return 0;
                int count = 0;
                for (int i = 0; i < bucket.ActiveEntries.Count; i++)
                {
                    if (bucket.ActiveEntries[i].RequiresViewRefresh)
                        count++;
                }
                return count;
            }
        }

        /// <summary>
        /// 待激活目标文档后安全擦除的延迟队列计数（正常情况下应始终为 0，供自动化测试验证零悬空指针）。
        /// </summary>
        public static int PendingDeferredEraseCount
        {
            get
            {
                int total = 0;
                foreach (var bucket in _bucketsByDocDbPtr.Values)
                {
                    total += bucket.DeferredEraseEntries.Count;
                }
                return total;
            }
        }

        /// <summary>
        /// 当前活动屏幕自适应句柄瞬态标签集合（供诊断与自动化测试断言）。
        /// </summary>
        public static IReadOnlyList<TransientHandleBadgeSpec> ActiveTransientBadges
        {
            get
            {
                var bucket = GetBucketForActiveDocument(createIfMissing: false);
                return bucket != null
                    ? (IReadOnlyList<TransientHandleBadgeSpec>)bucket.ActiveBadges
                    : Array.Empty<TransientHandleBadgeSpec>();
            }
        }

        /// <summary>
        /// 当前活动句柄瞬态标签文本列表（供诊断与自动化测试断言）。
        /// </summary>
        public static IReadOnlyList<string> ActiveTransientLabelTexts =>
            ActiveTransientBadges.Select(b => b.LabelText).ToList();

        private static void EnsureDocumentLifecycleEventsHooked()
        {
            if (_docEventsHooked)
                return;

            try
            {
                DocumentCollection dm = AcadApp.DocumentManager;
                if (dm == null)
                    return;

                dm.DocumentToBeDeactivated += OnDocumentToBeDeactivated;
                dm.DocumentToBeDestroyed += OnDocumentToBeDestroyed;
                dm.DocumentActivated += OnDocumentActivatedForTransients;
                dm.DocumentDestroyed += OnDocumentDestroyedForTransients;
                _docEventsHooked = true;
            }
            catch
            {
                // 忽略受限宿主环境下的事件订阅异常
            }
        }

        private static void OnDocumentToBeDeactivated(object sender, DocumentCollectionEventArgs e)
        {
            try
            {
                // 切离旧文档前，旧文档仍为当前活动文档（CurrentTransientManager 精准指向旧文档 AcGsModel），
                // 立即擦除并释放旧文档瞬态对象，确保后台图纸零悬空非托管指针。
                if (e?.Document != null)
                {
                    ClearAuxiliaryGraphics(e.Document);
                }
            }
            catch { }
        }

        private static void OnDocumentToBeDestroyed(object sender, DocumentCollectionEventArgs e)
        {
            try
            {
                if (e?.Document != null)
                {
                    ClearAuxiliaryGraphics(e.Document);
                }
            }
            catch { }
        }

        private static void OnDocumentActivatedForTransients(object sender, DocumentCollectionEventArgs e)
        {
            try
            {
                if (e?.Document != null)
                {
                    FlushDeferredErasures(e.Document);
                }
            }
            catch { }
        }

        private static void OnDocumentDestroyedForTransients(object sender, DocumentDestroyedEventArgs e)
        {
            try
            {
                // 清理所有已彻底销毁文档遗留的分桶条目（此时其 AcGsModel 已由 CAD 拆毁）
                var activeDbPtrs = new HashSet<IntPtr>();
                DocumentCollection dm = AcadApp.DocumentManager;
                if (dm != null)
                {
                    foreach (Document d in dm)
                    {
                        IntPtr p = ResolveDocDbPtr(d);
                        if (p != IntPtr.Zero)
                            activeDbPtrs.Add(p);
                    }
                }

                var deadKeys = _bucketsByDocDbPtr.Keys
                    .Where(k => k != IntPtr.Zero && !activeDbPtrs.Contains(k))
                    .ToList();

                foreach (IntPtr deadKey in deadKeys)
                {
                    if (_bucketsByDocDbPtr.TryGetValue(deadKey, out var deadBucket))
                    {
                        DisposeOrphanedEntries(deadBucket.ActiveEntries);
                        DisposeOrphanedEntries(deadBucket.DeferredEraseEntries);
                        deadBucket.ActiveBadges.Clear();
                        _bucketsByDocDbPtr.Remove(deadKey);
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// 将一个内存中的图形（如 Line）作为临时图形显示在当前活动文档的屏幕最顶层。
        /// </summary>
        public static void AddGraphic(Drawable drawable)
        {
            AddGraphic(drawable, requiresViewRefresh: false);
        }

        private static bool AddGraphic(Drawable drawable, bool requiresViewRefresh)
        {
            if (drawable == null || drawable.IsDisposed)
                return false;

            EnsureDocumentLifecycleEventsHooked();

            try
            {
                IntPtr ownerDbPtr = ResolveActiveDocDbPtr(out _);
                bool addedToAcGs = false;
                var tm = TransientManager.CurrentTransientManager;
                if (tm != null)
                {
                    addedToAcGs = tm.AddTransient(
                        drawable,
                        TransientDrawingMode.DirectTopmost,
                        128,
                        EmptyViewports);
                }

                if (!_bucketsByDocDbPtr.TryGetValue(ownerDbPtr, out DocumentTransientBucket bucket))
                {
                    bucket = new DocumentTransientBucket(ownerDbPtr);
                    _bucketsByDocDbPtr[ownerDbPtr] = bucket;
                }

                bucket.ActiveEntries.Add(new TransientEntry
                {
                    Drawable = drawable,
                    RequiresViewRefresh = requiresViewRefresh,
                    AddedToAcGs = addedToAcGs
                });

                if (requiresViewRefresh)
                {
                    EnsureViewChangedHooked();
                }

                return true;
            }
            catch
            {
                TransientHandleBadgeHost.UnregisterDrawable(drawable);
                try { drawable.Dispose(); } catch { }
                return false;
            }
        }

        private static void EnsureViewChangedHooked()
        {
            if (ActiveViewResponsiveCount == 0 || process_pipeline.Core.Config.ConfigManager.IsHeadlessOrSuppressedUi)
                return;

            try
            {
                IntPtr activeDbPtr = ResolveActiveDocDbPtr(out Document activeDoc);
                if (activeDoc == null || activeDbPtr == IntPtr.Zero)
                    return;

                if (_viewSubscribedDocDbPtr != activeDbPtr)
                {
                    UnhookViewChanged();
                    _viewSubscribedDoc = activeDoc;
                    _viewSubscribedDocDbPtr = activeDbPtr;
                    _viewSubscribedDoc.ViewChanged += OnActiveDocumentViewChanged;
                    _lastSubscribedViewSize = TryGetCurrentViewSize();
                }
                else if (_lastSubscribedViewSize <= 0.0)
                {
                    _lastSubscribedViewSize = TryGetCurrentViewSize();
                }
            }
            catch
            {
                // 忽略无界面或文档切换瞬态异常
            }
        }

        private static void UnhookViewChanged()
        {
            if (_pendingIdleViewRefresh)
            {
                _pendingIdleViewRefresh = false;
                try { AcadApp.Idle -= OnIdleRefreshViewTransients; } catch { }
            }

            if (_viewSubscribedDoc != null)
            {
                try
                {
                    _viewSubscribedDoc.ViewChanged -= OnActiveDocumentViewChanged;
                }
                catch { }
                _viewSubscribedDoc = null;
            }
            _viewSubscribedDocDbPtr = IntPtr.Zero;
            _lastSubscribedViewSize = -1.0;
        }

        private static double TryGetCurrentViewSize()
        {
            try
            {
                object val = AcadApp.GetSystemVariable("VIEWSIZE");
                if (val != null)
                {
                    double size = Convert.ToDouble(val, CultureInfo.InvariantCulture);
                    if (!double.IsNaN(size) && !double.IsInfinity(size) && size > 0.0)
                        return size;
                }
            }
            catch { }
            return -1.0;
        }

        /// <summary>
        /// 监听视口缩放变化（滚轮缩放 / ZOOM）：
        /// 绝不在 ViewChanged 渲染栈中途同步调用 UpdateTransient（避免重入损坏 DirectX 11 显示列表），
        /// 仅在缩放比例变化时通过标准 Application.Idle 空闲帧合并执行一次安全刷新。
        /// </summary>
        private static void OnActiveDocumentViewChanged(object sender, EventArgs e)
        {
            try
            {
                if (_isUpdatingViewTransients || _pendingIdleViewRefresh)
                    return;

                IntPtr activeDbPtr = ResolveActiveDocDbPtr(out _);
                if (activeDbPtr == IntPtr.Zero || activeDbPtr != _viewSubscribedDocDbPtr)
                    return;

                if (!_bucketsByDocDbPtr.TryGetValue(activeDbPtr, out DocumentTransientBucket bucket) ||
                    bucket.ActiveEntries.Count == 0)
                {
                    return;
                }

                double curViewSize = TryGetCurrentViewSize();
                if (curViewSize <= 0.0)
                    return;

                if (_lastSubscribedViewSize > 0.0 &&
                    Math.Abs(curViewSize - _lastSubscribedViewSize) / _lastSubscribedViewSize < 0.005)
                {
                    // 纯平移操作，缩放比例未变化，无需刷新
                    return;
                }

                _pendingIdleViewRefresh = true;
                AcadApp.Idle -= OnIdleRefreshViewTransients;
                AcadApp.Idle += OnIdleRefreshViewTransients;
            }
            catch { }
        }

        private static void OnIdleRefreshViewTransients(object sender, EventArgs e)
        {
            _pendingIdleViewRefresh = false;
            try { AcadApp.Idle -= OnIdleRefreshViewTransients; } catch { }

            if (_isUpdatingViewTransients)
                return;

            _isUpdatingViewTransients = true;
            try
            {
                IntPtr activeDbPtr = ResolveActiveDocDbPtr(out Document activeDoc);
                if (activeDoc == null || activeDbPtr == IntPtr.Zero || activeDbPtr != _viewSubscribedDocDbPtr)
                    return;

                if (!_bucketsByDocDbPtr.TryGetValue(activeDbPtr, out DocumentTransientBucket bucket) ||
                    bucket.ActiveEntries.Count == 0)
                {
                    return;
                }

                double curViewSize = TryGetCurrentViewSize();
                if (curViewSize > 0.0)
                {
                    _lastSubscribedViewSize = curViewSize;
                }

                var tm = TransientManager.CurrentTransientManager;
                if (tm == null)
                    return;

                for (int i = 0; i < bucket.ActiveEntries.Count; i++)
                {
                    TransientEntry entry = bucket.ActiveEntries[i];
                    if (!entry.RequiresViewRefresh || !entry.AddedToAcGs)
                        continue;

                    Drawable d = entry.Drawable;
                    if (d == null || d.IsDisposed || d.UnmanagedObject == IntPtr.Zero)
                        continue;

                    try
                    {
                        tm.UpdateTransient(d, EmptyViewports);
                    }
                    catch { }
                }
            }
            catch
            {
                // 忽略空闲帧偶发异常，保障主线程稳定
            }
            finally
            {
                _isUpdatingViewTransients = false;
            }
        }

        /// <summary>
        /// 清理当前活动文档的瞬态辅助图形。
        /// </summary>
        public static void ClearAuxiliaryGraphics()
        {
            IntPtr activeDbPtr = ResolveActiveDocDbPtr(out _);
            ClearBucketByDocDbPtr(activeDbPtr, targetDocIsActive: true);
        }

        /// <summary>
        /// 清理指定文档归属的瞬态辅助图形（严格校验所属文档是否当前活动，绝不跨文档误擦并提前 Dispose）。
        /// </summary>
        public static void ClearAuxiliaryGraphics(Document targetDoc)
        {
            IntPtr targetDbPtr = ResolveDocDbPtr(targetDoc);
            IntPtr activeDbPtr = ResolveActiveDocDbPtr(out _);
            bool isTargetActive = targetDbPtr == activeDbPtr;
            ClearBucketByDocDbPtr(targetDbPtr, targetDocIsActive: isTargetActive);
        }

        /// <summary>
        /// 清理指定数据库归属的瞬态辅助图形（供后台修改已打开 MDI 文档前调用）。
        /// </summary>
        public static void ClearAuxiliaryGraphicsForDatabase(Autodesk.AutoCAD.DatabaseServices.Database targetDb)
        {
            if (targetDb == null)
                return;

            IntPtr targetDbPtr = IntPtr.Zero;
            try { targetDbPtr = targetDb.UnmanagedObject; } catch { }
            if (targetDbPtr == IntPtr.Zero)
                return;

            IntPtr activeDbPtr = ResolveActiveDocDbPtr(out _);
            ClearBucketByDocDbPtr(targetDbPtr, targetDocIsActive: targetDbPtr == activeDbPtr);
        }

        /// <summary>
        /// 当某文档重新激活时，立即清理该文档此前因处于后台而延迟擦除的瞬态条目。
        /// </summary>
        public static void FlushDeferredErasures(Document activeDoc)
        {
            IntPtr targetDbPtr = ResolveDocDbPtr(activeDoc);
            IntPtr curActiveDbPtr = ResolveActiveDocDbPtr(out _);
            if (targetDbPtr == IntPtr.Zero || targetDbPtr != curActiveDbPtr)
                return;

            if (!_bucketsByDocDbPtr.TryGetValue(targetDbPtr, out DocumentTransientBucket bucket) ||
                bucket.DeferredEraseEntries.Count == 0)
            {
                return;
            }

            var toFlush = bucket.DeferredEraseEntries.ToList();
            bucket.DeferredEraseEntries.Clear();
            EraseEntriesSafely(toFlush, bucket.DeferredEraseEntries, targetDocIsActive: true);
        }

        /// <summary>
        /// 插件卸载（IExtensionApplication.Terminate）时彻底释放全部瞬态资源、取消事件订阅并注销全局 DrawableOverrule。
        /// </summary>
        public static void Shutdown()
        {
            UnhookViewChanged();

            if (_docEventsHooked)
            {
                try
                {
                    DocumentCollection dm = AcadApp.DocumentManager;
                    if (dm != null)
                    {
                        dm.DocumentToBeDeactivated -= OnDocumentToBeDeactivated;
                        dm.DocumentToBeDestroyed -= OnDocumentToBeDestroyed;
                        dm.DocumentActivated -= OnDocumentActivatedForTransients;
                        dm.DocumentDestroyed -= OnDocumentDestroyedForTransients;
                    }
                }
                catch { }
                _docEventsHooked = false;
            }

            try
            {
                ClearAuxiliaryGraphics();
            }
            catch { }

            foreach (var bucket in _bucketsByDocDbPtr.Values)
            {
                DisposeOrphanedEntries(bucket.ActiveEntries);
                DisposeOrphanedEntries(bucket.DeferredEraseEntries);
                bucket.ActiveBadges.Clear();
            }
            _bucketsByDocDbPtr.Clear();

            TransientHandleBadgeHost.UnregisterOverrules();
        }

        private static void ClearBucketByDocDbPtr(IntPtr targetDbPtr, bool targetDocIsActive)
        {
            if (targetDbPtr == _viewSubscribedDocDbPtr)
            {
                UnhookViewChanged();
            }

            if (!_bucketsByDocDbPtr.TryGetValue(targetDbPtr, out DocumentTransientBucket bucket))
                return;

            if (bucket.ActiveEntries.Count == 0 && bucket.DeferredEraseEntries.Count == 0 && bucket.ActiveBadges.Count == 0)
                return;

            var entriesToClear = new List<TransientEntry>(bucket.ActiveEntries.Count + bucket.DeferredEraseEntries.Count);
            entriesToClear.AddRange(bucket.ActiveEntries);
            entriesToClear.AddRange(bucket.DeferredEraseEntries);

            bucket.ActiveEntries.Clear();
            bucket.DeferredEraseEntries.Clear();
            bucket.ActiveBadges.Clear();

            EraseEntriesSafely(entriesToClear, bucket.DeferredEraseEntries, targetDocIsActive);
        }

        private static void EraseEntriesSafely(
            List<TransientEntry> entries,
            List<TransientEntry> deferredQueue,
            bool targetDocIsActive)
        {
            if (entries == null || entries.Count == 0)
                return;

            var tm = targetDocIsActive ? TransientManager.CurrentTransientManager : null;
            for (int i = 0; i < entries.Count; i++)
            {
                TransientEntry entry = entries[i];
                Drawable drawable = entry?.Drawable;
                if (drawable == null || drawable.IsDisposed)
                    continue;

                if (!entry.AddedToAcGs)
                {
                    TransientHandleBadgeHost.UnregisterDrawable(drawable);
                    try { drawable.Dispose(); } catch { }
                    continue;
                }

                bool erased = false;
                if (targetDocIsActive && tm != null)
                {
                    try
                    {
                        erased = tm.EraseTransient(drawable, EmptyViewports);
                    }
                    catch
                    {
                        erased = false;
                    }
                }

                if (erased)
                {
                    TransientHandleBadgeHost.UnregisterDrawable(drawable);
                    try { drawable.Dispose(); } catch { }
                }
                else
                {
                    // 铁律：只要 AcGsModel 尚未确认擦除成功，绝不提前 Dispose 底层 C++ 内存，
                    // 转入该文档的延迟队列待其重新激活或销毁前再完成安全擦除，彻底杜绝 Use-After-Free 闪退。
                    deferredQueue?.Add(entry);
                }
            }
        }

        private static void DisposeOrphanedEntries(List<TransientEntry> entries)
        {
            if (entries == null || entries.Count == 0)
                return;

            for (int i = 0; i < entries.Count; i++)
            {
                Drawable d = entries[i]?.Drawable;
                if (d == null) continue;
                TransientHandleBadgeHost.UnregisterDrawable(d);
                if (!d.IsDisposed)
                {
                    try { d.Dispose(); } catch { }
                }
            }
            entries.Clear();
        }

        public static void DrawAuxiliaryLines(List<MatchItem> possibleMatches)
        {
            // 1. 每次画新线之前，先把旧的临时线清掉
            ClearAuxiliaryGraphics();
            AppendAuxiliaryMatchLines(possibleMatches, useScreenConstantStyle: true);
        }

        /// <summary>
        /// 追加绘制候选配对的红色瞬态辅助连线与锚定圆圈（当属性块插入点恰好落在直管段上导致距离 &lt; 0.05m 时，自动绘制半径 1.2m 的醒目红色定位圆圈）。
        /// </summary>
        public static void AppendAuxiliaryMatchLines(IEnumerable<MatchItem> possibleMatches, bool useScreenConstantStyle = true)
        {
            if (possibleMatches == null) return;

            foreach (MatchItem match in possibleMatches)
            {
                Point3d arrowPt = match.Position;      // 附属要素（块/文字/箭头）位置
                Point3d closePoint = match.closePoint; // 管线最近投影点
                double dist = arrowPt.DistanceTo(closePoint);

                if (dist >= 0.05)
                {
                    // 单选模式：2px 屏幕恒定宽红色瞬态连线与锚定圈；多选模式：自动降级为原生轻量 Line / Circle
                    AddScreenConstantPolyline(new[] { arrowPt, closePoint }, colorIndex: 1, pixelThickness: 2.0, isClosed: false, useScreenConstantStyle: useScreenConstantStyle);
                    AddScreenConstantCircle(closePoint, radius: 0.8, colorIndex: 1, pixelThickness: 2.0, useScreenConstantStyle: useScreenConstantStyle);
                }
                else
                {
                    // 当属性块恰好位于直管段中点（距离 < 0.05m，如 B8、CE 等）时，零长度 Line 不可见，绘制半径 1.2m 红色锚定圆圈
                    AddScreenConstantCircle(closePoint, radius: 1.2, colorIndex: 1, pixelThickness: 2.0, useScreenConstantStyle: useScreenConstantStyle);
                }
            }
        }

        /// <summary>
        /// 针对核查面板选中的一行或多行问题记录，在图面最顶层（DirectTopmost）绘制轻量级瞬态视觉高亮辅助图形：
        /// 1. 主目标管线（TargetObjectId）使用 ArcGIS 经典亮青色（ACI=4，#00FFFF），避免与红/蓝/洋红三类规划管原色撞色；
        /// 2. 关联文字标注/属性块/流向箭头（RelatedObjectIds 及 PossibleMatches）外包框使用亮绿色（ACI=3，#00FF66），管与标天然分色；
        /// 3. 对照/占用相邻图元（PeerReferenceObjectIds）及外部上版管 B 使用亮橙色（ACI=30，#FF9E2C），外部勘测管 C 使用亮黄色（ACI=2，#FFE600）；
        /// 4. 配对连线与落点锚定圈（PossibleMatches）使用红色（ACI=1，Red）；
        /// 5. 仅当选中单行（targetIssues.Count == 1）时，全量叠加屏幕恒定像素句柄瞬态标签（含外部参考 B / C 句柄，无条数上限，重合自动错行）。
        /// </summary>
        public static void DrawIssueHighlights(Autodesk.AutoCAD.DatabaseServices.Database db, IEnumerable<CheckIssueItem> issues)
        {
            ClearAuxiliaryGraphics();
            if (db == null || issues == null) return;

            var targetIssues = issues.Where(i => i != null).ToList();
            if (targetIssues.Count == 0) return;

            const short PrimaryPipeCyanColor = 4;        // 4  = ArcGIS 亮青 (#00FFFF)：当前选中主目标管线（A / 本图主管线）
            const short AttachmentBoxGreenColor = 3;     // 3  = 亮绿色 (#00FF66)：文字标注/属性块/箭头矩形外框及 CHKRULE 占锁对照管 A1
            const short PeerReferenceOrangeColor = 30;   // 30 = 亮橙色 (#FF9E2C)：对照/占用相邻管线（如 [102]）及外部上版管 B
            const short SurveyReferenceYellowColor = 2;  // 2  = 亮黄色 (#FFE600)：外部勘测管 C

            var highlightedEntities = new HashSet<ObjectId>();
            // 方案 A 分级渲染：单选行启用 3px 屏幕恒定宽与句柄标签（<=20 个图元，缩放 <1ms）；
            // 多选批量高亮（>=2 行）自动降级为原生轻量 Line/Circle，零 Overrule、零 ViewChanged 钩子，保障批量选型 60fps 流畅缩放
            bool useScreenConstantStyle = targetIssues.Count == 1;
            bool emitHandleBadges = useScreenConstantStyle;
            HandleBadgePlacementContext badgePlacer = emitHandleBadges ? new HandleBadgePlacementContext() : null;

            try
            {
                using (OpenCloseTransaction tr = db.TransactionManager.StartOpenCloseTransaction())
                {
                    foreach (CheckIssueItem issue in targetIssues)
                    {
                        bool isMaintenanceIssue =
                            issue.RulePayload is MaintenanceIssuePayload ||
                            string.Equals(issue.RuleId, "MaintainPipe", StringComparison.OrdinalIgnoreCase);

                        // 1. 高亮主目标图元（管线=ArcGIS 亮青 #00FFFF，孤立标注/块外框=亮绿 #00FF66）
                        bool drewMainTargetBadge = false;
                        if (!issue.TargetObjectId.IsNull && issue.TargetObjectId.IsValid && !issue.TargetObjectId.IsErased &&
                            highlightedEntities.Add(issue.TargetObjectId))
                        {
                            if (tr.GetObject(issue.TargetObjectId, OpenMode.ForRead, false) is Entity targetEnt)
                            {
                                bool targetIsBox = targetEnt is BlockReference || targetEnt is DBText || targetEnt is MText;
                                short targetColor = targetIsBox ? AttachmentBoxGreenColor : PrimaryPipeCyanColor;
                                AddTransientEntityDrawables(targetEnt, targetColor, LineWeight.LineWeight050, useScreenConstantStyle);
                                if (badgePlacer != null)
                                {
                                    string handleStr = !string.IsNullOrWhiteSpace(issue.TargetHandle)
                                        ? issue.TargetHandle.Trim()
                                        : targetEnt.Handle.ToString();
                                    string mainLabel = isMaintenanceIssue ? $"A[{handleStr}]" : $"[{handleStr}]";
                                    if (TryGetEntityBadgeAnchor(targetEnt, out Point3d mainAnchor, out bool mainIsBox))
                                    {
                                        AddHandleBadge(badgePlacer, mainAnchor, mainLabel, targetColor, aboveAnchor: !mainIsBox);
                                        drewMainTargetBadge = true;
                                    }
                                }
                            }
                        }

                        if (badgePlacer != null &&
                            !drewMainTargetBadge &&
                            !string.IsNullOrWhiteSpace(issue.TargetHandle) &&
                            (Math.Abs(issue.Location.X) > 1e-3 || Math.Abs(issue.Location.Y) > 1e-3))
                        {
                            string handleStr = issue.TargetHandle.Trim();
                            string mainLabel = isMaintenanceIssue ? $"A[{handleStr}]" : $"[{handleStr}]";
                            AddHandleBadge(badgePlacer, issue.Location, mainLabel, PrimaryPipeCyanColor);
                        }

                        // 2. 收集并高亮直接关联图元（文字标注/ws块/流向箭头外框=亮绿 #00FF66，关联管线=亮青 #00FFFF）
                        var relIds = new List<ObjectId>();
                        if (issue.RelatedObjectIds != null)
                        {
                            relIds.AddRange(issue.RelatedObjectIds);
                        }
                        if (issue.PossibleMatches != null)
                        {
                            foreach (MatchItem m in issue.PossibleMatches)
                            {
                                if (!m.Id.IsNull)
                                    relIds.Add(m.Id);
                            }
                        }

                        foreach (ObjectId relId in relIds)
                        {
                            if (relId.IsNull || !relId.IsValid || relId.IsErased || !highlightedEntities.Add(relId))
                                continue;

                            if (tr.GetObject(relId, OpenMode.ForRead, false) is Entity relEnt)
                            {
                                bool relIsBoxEnt = relEnt is BlockReference || relEnt is DBText || relEnt is MText;
                                short relColor = relIsBoxEnt ? AttachmentBoxGreenColor : PrimaryPipeCyanColor;
                                AddTransientEntityDrawables(relEnt, relColor, LineWeight.LineWeight050, useScreenConstantStyle);
                                if (badgePlacer != null && TryGetEntityBadgeAnchor(relEnt, out Point3d relAnchor, out bool relIsBox))
                                {
                                    AddHandleBadge(badgePlacer, relAnchor, $"[{relEnt.Handle}]", relColor, aboveAnchor: !relIsBox);
                                }
                            }
                        }

                        // 3. 高亮与标注参考/对照关联图元（多段共标占用管线 [102]=亮橙 ACI=30；CHKRULE 占锁/争用管线 A[A1]=亮绿 ACI=3）
                        short peerRefColor = isMaintenanceIssue ? AttachmentBoxGreenColor : PeerReferenceOrangeColor;
                        var peerRefIds = new List<ObjectId>();
                        if (issue.PeerReferenceObjectIds != null)
                        {
                            peerRefIds.AddRange(issue.PeerReferenceObjectIds);
                        }

                        // 通用兜底解析：提取问题描述中明确提及的本图实体句柄（如“管线 [102]”、“标注 [162]”、“A[12F]”），确保描述提及句柄 100% 均有图面高亮与标签
                        foreach (ObjectId descRefId in ExtractReferencedModelSpaceEntityIdsFromDescription(db, tr, issue))
                        {
                            peerRefIds.Add(descRefId);
                        }

                        foreach (ObjectId peerId in peerRefIds)
                        {
                            if (peerId.IsNull || !peerId.IsValid || peerId.IsErased || !highlightedEntities.Add(peerId))
                                continue;

                            if (tr.GetObject(peerId, OpenMode.ForRead, false) is Entity peerEnt)
                            {
                                AddTransientEntityDrawables(peerEnt, peerRefColor, LineWeight.LineWeight050, useScreenConstantStyle);
                                if (badgePlacer != null && TryGetEntityBadgeAnchor(peerEnt, out Point3d peerAnchor, out bool peerIsBox))
                                {
                                    string peerLabel = isMaintenanceIssue && peerEnt is Curve
                                        ? $"A[{peerEnt.Handle}]"
                                        : $"[{peerEnt.Handle}]";
                                    AddHandleBadge(badgePlacer, peerAnchor, peerLabel, peerRefColor, aboveAnchor: !peerIsBox);
                                }
                            }
                        }

                        // 4. 针对跨图外部参照核查规则，在褪色 Xref 底图之上叠加绘制外部上版 B（亮橙 ACI=30）与外部勘测 C（亮黄 ACI=2）几何高亮与句柄标签
                        if (issue.RulePayload is MaintenanceIssuePayload maintPayload)
                        {
                            DrawMaintenanceReferenceHighlights(maintPayload, badgePlacer, PeerReferenceOrangeColor, SurveyReferenceYellowColor, useScreenConstantStyle);
                        }
                        else if (issue.RulePayload is MatchPipeSegmentCheckItem matchPipeSeg)
                        {
                            DrawMatchPipeSurveyHighlight(matchPipeSeg, badgePlacer, SurveyReferenceYellowColor, useScreenConstantStyle);
                        }
                        else if (issue.RulePayload is HomologousPipeComparisonItem prevPair)
                        {
                            DrawCompareSegmentPreviousHighlight(prevPair, badgePlacer, PeerReferenceOrangeColor, useScreenConstantStyle);
                        }
                        else if (issue.RulePayload is IEnumerable<CadSegment> missingSegs &&
                                 string.Equals(issue.RuleId, CompareSegmentService.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
                        {
                            DrawCompareSegmentMissingHighlight(issue, missingSegs, badgePlacer, PeerReferenceOrangeColor, useScreenConstantStyle);
                        }

                        // 5. 绘制红色配对辅助连线与管线落点锚定圆圈
                        if (issue.PossibleMatches != null && issue.PossibleMatches.Count > 0)
                        {
                            AppendAuxiliaryMatchLines(issue.PossibleMatches, useScreenConstantStyle);
                        }
                    }
                }
            }
            catch
            {
                // 忽略瞬态图形构建异常
            }
        }

        private static void DrawMatchPipeSurveyHighlight(
            MatchPipeSegmentCheckItem segItem,
            HandleBadgePlacementContext badgePlacer,
            short surveyColor,
            bool useScreenConstantStyle)
        {
            if (segItem == null) return;

            var surveyGeom = segItem.RawCompareResult?.BestBasePolyline?.Geometry;
            if (surveyGeom != null)
            {
                AddTransientLineString(surveyGeom, surveyColor, LineWeight.LineWeight040, useScreenConstantStyle);
            }

            if (badgePlacer != null && segItem.SurveyHandles != null && segItem.SurveyHandles.Count > 0)
            {
                Point3d anchor;
                if (!TryGetLineStringMidpoint(surveyGeom, out anchor))
                {
                    anchor = segItem.RepresentativeLocation;
                }

                string hSummary = segItem.SurveyHandles.Count <= 3
                    ? string.Join(",", segItem.SurveyHandles)
                    : $"{string.Join(",", segItem.SurveyHandles.Take(3))}+{segItem.SurveyHandles.Count - 3}";
                string diamSuffix = segItem.SurveyDiameter.HasValue && segItem.SurveyDiameter.Value > 0
                    ? $" DN{segItem.SurveyDiameter.Value:0}"
                    : string.Empty;
                AddHandleBadge(badgePlacer, anchor, $"C[{hSummary}]{diamSuffix}", surveyColor);
            }
        }

        private static void DrawCompareSegmentPreviousHighlight(
            HomologousPipeComparisonItem pair,
            HandleBadgePlacementContext badgePlacer,
            short prevColor,
            bool useScreenConstantStyle)
        {
            if (pair == null) return;

            if (pair.PreviousGeometry != null)
            {
                AddTransientLineString(pair.PreviousGeometry, prevColor, LineWeight.LineWeight050, useScreenConstantStyle);
            }

            if (badgePlacer != null && !string.IsNullOrWhiteSpace(pair.PreviousHandle))
            {
                Point3d anchor;
                if (!TryGetLineStringMidpoint(pair.PreviousGeometry, out anchor))
                {
                    anchor = pair.RepresentativeLocation;
                }

                string diamSuffix = pair.PreviousDiameter.HasValue && pair.PreviousDiameter.Value > 0
                    ? $" DN{pair.PreviousDiameter.Value:0}"
                    : string.Empty;
                AddHandleBadge(badgePlacer, anchor, $"B[{pair.PreviousHandle.Trim()}]{diamSuffix}", prevColor);
            }
        }

        private static void DrawCompareSegmentMissingHighlight(
            CheckIssueItem issue,
            IEnumerable<CadSegment> segments,
            HandleBadgePlacementContext badgePlacer,
            short prevColor,
            bool useScreenConstantStyle)
        {
            if (segments == null) return;

            var segList = segments.Where(s => s != null).ToList();
            if (segList.Count == 0) return;

            foreach (CadSegment seg in segList)
            {
                Point3d p1 = new Point3d(seg.Start.X, seg.Start.Y, 0.0);
                Point3d p2 = new Point3d(seg.End.X, seg.End.Y, 0.0);
                if (p1.DistanceTo(p2) > 1e-4)
                {
                    AddScreenConstantPolyline(new[] { p1, p2 }, prevColor, pixelThickness: 3.0, isClosed: false, useScreenConstantStyle: useScreenConstantStyle);
                }
            }

            if (badgePlacer != null && !string.IsNullOrWhiteSpace(issue?.TargetHandle))
            {
                string rawHandle = issue.TargetHandle.Trim();
                if (rawHandle.StartsWith("上版_", StringComparison.OrdinalIgnoreCase))
                {
                    rawHandle = rawHandle.Substring(3);
                }

                CadSegment longest = segList.OrderByDescending(s => s.Length).First();
                Point3d anchor = new Point3d(
                    (longest.Start.X + longest.End.X) * 0.5,
                    (longest.Start.Y + longest.End.Y) * 0.5,
                    0.0);
                string diamSuffix = issue.Diameter > 0 ? $" DN{issue.Diameter:0}" : string.Empty;
                AddHandleBadge(badgePlacer, anchor, $"B[{rawHandle}]{diamSuffix}", prevColor);
            }
        }

        private static void DrawMaintenanceReferenceHighlights(
            MaintenanceIssuePayload payload,
            HandleBadgePlacementContext badgePlacer,
            short previousBColor,
            short surveyCColor,
            bool useScreenConstantStyle)
        {
            if (payload == null) return;

            short PreviousBCyanColor = previousBColor;
            short SurveyCYellowColor = surveyCColor;

            // 构建 B / C 句柄到领域特征的索引表（用于组装 B[handle] DNxxx / C[handle] DNxxx 标签）
            var featureBByHandle = new Dictionary<string, PipeFeature>(StringComparer.OrdinalIgnoreCase);
            if (payload.MatchContext?.MatchedB != null && !string.IsNullOrWhiteSpace(payload.MatchContext.MatchedB.Handle))
            {
                featureBByHandle[payload.MatchContext.MatchedB.Handle] = payload.MatchContext.MatchedB;
            }
            if (payload.MatchContext?.CandidatesB != null)
            {
                foreach (PipeFeature cb in payload.MatchContext.CandidatesB)
                {
                    if (!string.IsNullOrWhiteSpace(cb?.Handle) && !featureBByHandle.ContainsKey(cb.Handle))
                    {
                        featureBByHandle[cb.Handle] = cb;
                    }
                }
            }

            var featureCByHandle = new Dictionary<string, PipeFeature>(StringComparer.OrdinalIgnoreCase);
            if (payload.MatchContext?.MatchedC != null && !string.IsNullOrWhiteSpace(payload.MatchContext.MatchedC.Handle))
            {
                featureCByHandle[payload.MatchContext.MatchedC.Handle] = payload.MatchContext.MatchedC;
            }
            if (payload.MatchContext?.CandidatesC != null)
            {
                foreach (PipeFeature cc in payload.MatchContext.CandidatesC)
                {
                    if (!string.IsNullOrWhiteSpace(cc?.Handle) && !featureCByHandle.ContainsKey(cc.Handle))
                    {
                        featureCByHandle[cc.Handle] = cc;
                    }
                }
            }

            // 1. 高亮已匹配或全部候选上版 B
            var targetBHandles = new List<string>();
            var seenBHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (payload.MatchContext?.HasResolvedSingleB == true && payload.MatchContext.MatchedB != null)
            {
                if (!string.IsNullOrWhiteSpace(payload.MatchContext.MatchedB.Handle) &&
                    seenBHandles.Add(payload.MatchContext.MatchedB.Handle))
                {
                    targetBHandles.Add(payload.MatchContext.MatchedB.Handle);
                }
            }
            else if (payload.MatchContext?.CandidatesB != null)
            {
                foreach (var cb in payload.MatchContext.CandidatesB)
                {
                    if (!string.IsNullOrWhiteSpace(cb?.Handle) && seenBHandles.Add(cb.Handle))
                        targetBHandles.Add(cb.Handle);
                }
            }

            foreach (string bh in targetBHandles)
            {
                if (payload.VisualGeometriesB != null &&
                    payload.VisualGeometriesB.TryGetValue(bh, out CandidateVisualGeometry visB) &&
                    visB != null)
                {
                    AddTransientLineString(visB.CurveGeometry, PreviousBCyanColor, LineWeight.LineWeight050, useScreenConstantStyle);
                    if (visB.AttachmentMinPoint.HasValue && visB.AttachmentMaxPoint.HasValue)
                    {
                        AddTransientBoundsRect(visB.AttachmentMinPoint.Value, visB.AttachmentMaxPoint.Value, PreviousBCyanColor, LineWeight.LineWeight040, useScreenConstantStyle);
                    }

                    if (badgePlacer != null)
                    {
                        featureBByHandle.TryGetValue(bh, out PipeFeature featB);
                        if (TryGetLineStringMidpoint(visB.CurveGeometry, out Point3d bAnchor))
                        {
                            string diamSuffix = FormatBadgeDiameter(featB?.Diameter);
                            string bLabel = string.IsNullOrEmpty(diamSuffix)
                                ? $"B[{bh}]"
                                : $"B[{bh}] {diamSuffix}";
                            AddHandleBadge(badgePlacer, bAnchor, bLabel, PreviousBCyanColor);
                        }

                        if (visB.AttachmentMinPoint.HasValue &&
                            visB.AttachmentMaxPoint.HasValue &&
                            !string.IsNullOrWhiteSpace(featB?.AttributeBlockHandle) &&
                            !string.Equals(featB.AttributeBlockHandle.Trim(), bh, StringComparison.OrdinalIgnoreCase))
                        {
                            Point3d minPt = visB.AttachmentMinPoint.Value;
                            Point3d maxPt = visB.AttachmentMaxPoint.Value;
                            Point3d attAnchor = new Point3d((minPt.X + maxPt.X) * 0.5, maxPt.Y + 0.5, minPt.Z);
                            AddHandleBadge(badgePlacer, attAnchor, $"ws[{featB.AttributeBlockHandle.Trim()}]", PreviousBCyanColor, aboveAnchor: false);
                        }
                    }
                }
            }

            // 2. 高亮已匹配或全部候选勘测 C（当多段同径勘测管合并为 MatchedC 时，同步展示其全部组成管段句柄）
            var targetCHandles = new List<string>();
            var seenCHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (payload.MatchContext?.HasResolvedSingleC == true && payload.MatchContext.MatchedC != null)
            {
                if (!string.IsNullOrWhiteSpace(payload.MatchContext.MatchedC.Handle) &&
                    seenCHandles.Add(payload.MatchContext.MatchedC.Handle))
                {
                    targetCHandles.Add(payload.MatchContext.MatchedC.Handle);
                }

                if (payload.MatchContext.MatchedC.Attributes != null &&
                    payload.MatchContext.MatchedC.Attributes.TryGetValue("ALL_MATCHED_HANDLES", out string allMergedC) &&
                    !string.IsNullOrWhiteSpace(allMergedC) &&
                    payload.MatchContext.CandidatesC != null)
                {
                    foreach (var cc in payload.MatchContext.CandidatesC)
                    {
                        if (!string.IsNullOrWhiteSpace(cc?.Handle) && seenCHandles.Add(cc.Handle))
                            targetCHandles.Add(cc.Handle);
                    }
                }
            }
            else if (payload.MatchContext?.CandidatesC != null)
            {
                foreach (var cc in payload.MatchContext.CandidatesC)
                {
                    if (!string.IsNullOrWhiteSpace(cc?.Handle) && seenCHandles.Add(cc.Handle))
                        targetCHandles.Add(cc.Handle);
                }
            }

            foreach (string ch in targetCHandles)
            {
                if (payload.VisualGeometriesC != null &&
                    payload.VisualGeometriesC.TryGetValue(ch, out CandidateVisualGeometry visC) &&
                    visC != null)
                {
                    AddTransientLineString(visC.CurveGeometry, SurveyCYellowColor, LineWeight.LineWeight040, useScreenConstantStyle);

                    if (badgePlacer != null && TryGetLineStringMidpoint(visC.CurveGeometry, out Point3d cAnchor))
                    {
                        featureCByHandle.TryGetValue(ch, out PipeFeature featC);
                        string diamSuffix = FormatBadgeDiameter(featC?.Diameter);
                        string cLabel = string.IsNullOrEmpty(diamSuffix)
                            ? $"C[{ch}]"
                            : $"C[{ch}] {diamSuffix}";
                        AddHandleBadge(badgePlacer, cAnchor, cLabel, SurveyCYellowColor);
                    }
                }
            }
        }

        private static readonly Regex DescriptionEntityHandleRegex = new Regex(
            @"(?<!上版|勘测|上版数据\s*)(?:相邻管线|已修复管线|规划管|管线|文字标注|标注|属性块|箭头|图元|配对|(?<![A-Za-z0-9])A)\s*\[([0-9A-Fa-f]{1,16})\]",
            RegexOptions.Compiled);

        private static IEnumerable<ObjectId> ExtractReferencedModelSpaceEntityIdsFromDescription(
            Autodesk.AutoCAD.DatabaseServices.Database db,
            OpenCloseTransaction tr,
            CheckIssueItem issue)
        {
            var results = new List<ObjectId>();
            if (db == null || tr == null || issue == null)
                return results;

            string text = !string.IsNullOrWhiteSpace(issue.Description)
                ? issue.Description
                : (issue.Remark ?? string.Empty);
            if (string.IsNullOrWhiteSpace(text))
                return results;

            // 排除外部 B/C 参考图纸句柄，避免不同 DWG 间十六进制句柄号偶然撞号导致误高亮
            var externalHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (issue.RulePayload is MaintenanceIssuePayload mp)
            {
                if (mp.VisualGeometriesB != null)
                {
                    foreach (string k in mp.VisualGeometriesB.Keys) externalHandles.Add(k);
                }
                if (mp.VisualGeometriesC != null)
                {
                    foreach (string k in mp.VisualGeometriesC.Keys) externalHandles.Add(k);
                }
            }

            ObjectId modelSpaceId = ObjectId.Null;
            try
            {
                BlockTable bt = tr.GetObject(db.BlockTableId, OpenMode.ForRead, false) as BlockTable;
                if (bt != null && bt.Has(BlockTableRecord.ModelSpace))
                {
                    modelSpaceId = bt[BlockTableRecord.ModelSpace];
                }
            }
            catch
            {
                return results;
            }

            if (modelSpaceId.IsNull)
                return results;

            var seen = new HashSet<ObjectId>();
            foreach (Match m in DescriptionEntityHandleRegex.Matches(text))
            {
                if (!m.Success || m.Groups.Count < 2)
                    continue;

                string token = m.Groups[1].Value?.Trim();
                if (string.IsNullOrWhiteSpace(token) || externalHandles.Contains(token))
                    continue;

                if (!long.TryParse(token, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long handleVal) || handleVal <= 0)
                    continue;

                try
                {
                    if (!db.TryGetObjectId(new Handle(handleVal), out ObjectId oid))
                        continue;

                    if (oid.IsNull || !oid.IsValid || oid.IsErased || !seen.Add(oid))
                        continue;

                    if (tr.GetObject(oid, OpenMode.ForRead, false) is Entity ent &&
                        ent.OwnerId == modelSpaceId &&
                        (ent is Curve || ent is BlockReference || ent is DBText || ent is MText))
                    {
                        results.Add(oid);
                    }
                }
                catch
                {
                    // 忽略非本图或无效句柄
                }
            }

            return results;
        }

        private sealed class HandleBadgePlacementContext
        {
            private const double OverlapProximityMeters = 12.0;
            private readonly List<(Point3d Anchor, int Slot, string LabelText)> _placed =
                new List<(Point3d Anchor, int Slot, string LabelText)>();

            public bool TryAllocateSlot(Point3d anchor, string labelText, out int slot)
            {
                slot = 0;
                if (string.IsNullOrWhiteSpace(labelText))
                    return false;

                var occupiedSlots = new HashSet<int>();
                foreach (var item in _placed)
                {
                    double dist = item.Anchor.DistanceTo(anchor);
                    if (dist < 1.0 && string.Equals(item.LabelText, labelText, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    if (dist <= OverlapProximityMeters)
                    {
                        occupiedSlots.Add(item.Slot);
                    }
                }

                while (occupiedSlots.Contains(slot))
                {
                    slot++;
                }

                _placed.Add((anchor, slot, labelText));
                return true;
            }
        }

        private static void AddHandleBadge(
            HandleBadgePlacementContext placer,
            Point3d anchorPoint,
            string labelText,
            short colorIndex,
            bool aboveAnchor = true)
        {
            if (placer == null || string.IsNullOrWhiteSpace(labelText))
                return;

            string trimmed = labelText.Trim();
            if (!placer.TryAllocateSlot(anchorPoint, trimmed, out int slot))
                return;

            var spec = new TransientHandleBadgeSpec(
                anchorPoint,
                trimmed,
                colorIndex,
                verticalSlotOffset: slot,
                aboveAnchor: aboveAnchor);

            DBPoint badgePoint = TransientHandleBadgeHost.CreateRegisteredBadgePoint(spec);
            if (badgePoint == null)
                return;

            if (AddGraphic(badgePoint, requiresViewRefresh: true))
            {
                GetBucketForActiveDocument(createIfMissing: true)?.ActiveBadges.Add(spec);
            }
            else
            {
                TransientHandleBadgeHost.UnregisterDrawable(badgePoint);
            }
        }

        private static string FormatBadgeDiameter(DiameterNormalizationResult diameter)
        {
            if (diameter == null)
                return string.Empty;

            if (diameter.IsComparableCircular && diameter.WidthMm.HasValue && diameter.WidthMm.Value > 0)
            {
                return $"DN{diameter.WidthMm.Value:0}";
            }

            if (!string.IsNullOrWhiteSpace(diameter.RawText))
            {
                string raw = diameter.RawText.Trim();
                return raw.Length <= 16 ? raw : raw.Substring(0, 16);
            }

            return string.Empty;
        }

        private static bool TryGetEntityBadgeAnchor(Entity ent, out Point3d anchor, out bool isBoxAttachment)
        {
            anchor = Point3d.Origin;
            isBoxAttachment = ent is BlockReference || ent is DBText || ent is MText;
            if (ent == null)
                return false;

            try
            {
                if (ent is Curve curve)
                {
                    double totalLen = curve.GetDistanceAtParameter(curve.EndParam);
                    if (totalLen > 1e-6)
                    {
                        anchor = curve.GetPointAtDist(totalLen * 0.5);
                        return true;
                    }
                }
            }
            catch
            {
                // 回退至包围盒或插入点
            }

            try
            {
                Extents3d ext = ent.GeometricExtents;
                if (ent is BlockReference || ent is DBText || ent is MText)
                {
                    double span = Math.Max(ext.MaxPoint.X - ext.MinPoint.X, ext.MaxPoint.Y - ext.MinPoint.Y);
                    double pad = Math.Max(0.4, Math.Min(1.5, span * 0.03));
                    anchor = new Point3d(
                        (ext.MinPoint.X + ext.MaxPoint.X) * 0.5,
                        ext.MaxPoint.Y + pad,
                        ext.MinPoint.Z);
                }
                else
                {
                    anchor = new Point3d(
                        (ext.MinPoint.X + ext.MaxPoint.X) * 0.5,
                        (ext.MinPoint.Y + ext.MaxPoint.Y) * 0.5,
                        ext.MinPoint.Z);
                }
                return true;
            }
            catch
            {
                if (ent is BlockReference br)
                {
                    anchor = br.Position;
                    return true;
                }
                if (ent is DBText txt)
                {
                    anchor = txt.Position;
                    return true;
                }
                if (ent is MText mtxt)
                {
                    anchor = mtxt.Location;
                    return true;
                }
                if (ent is Line ln)
                {
                    anchor = new Point3d(
                        (ln.StartPoint.X + ln.EndPoint.X) * 0.5,
                        (ln.StartPoint.Y + ln.EndPoint.Y) * 0.5,
                        ln.StartPoint.Z);
                    return true;
                }
                if (ent is Autodesk.AutoCAD.DatabaseServices.Polyline pl && pl.NumberOfVertices > 0)
                {
                    anchor = pl.GetPoint3dAt(0);
                    return true;
                }
                if (ent is Curve c)
                {
                    try
                    {
                        anchor = c.StartPoint;
                        return true;
                    }
                    catch { }
                }
                if (ent is DBPoint dbPt)
                {
                    anchor = dbPt.Position;
                    return true;
                }
            }

            return false;
        }

        private static bool TryGetLineStringMidpoint(NetTopologySuite.Geometries.LineString lineString, out Point3d anchor)
        {
            anchor = Point3d.Origin;
            if (lineString == null || lineString.IsEmpty || lineString.Coordinates == null || lineString.Coordinates.Length < 2)
                return false;

            var coords = lineString.Coordinates;
            double totalLength = 0.0;
            for (int i = 0; i < coords.Length - 1; i++)
            {
                double dx = coords[i + 1].X - coords[i].X;
                double dy = coords[i + 1].Y - coords[i].Y;
                totalLength += Math.Sqrt(dx * dx + dy * dy);
            }

            if (totalLength <= 1e-6)
            {
                anchor = new Point3d(coords[0].X, coords[0].Y, 0.0);
                return true;
            }

            double halfLen = totalLength * 0.5;
            double accum = 0.0;
            for (int i = 0; i < coords.Length - 1; i++)
            {
                double dx = coords[i + 1].X - coords[i].X;
                double dy = coords[i + 1].Y - coords[i].Y;
                double segLen = Math.Sqrt(dx * dx + dy * dy);
                if (accum + segLen >= halfLen && segLen > 1e-9)
                {
                    double t = (halfLen - accum) / segLen;
                    anchor = new Point3d(coords[i].X + dx * t, coords[i].Y + dy * t, 0.0);
                    return true;
                }
                accum += segLen;
            }

            var last = coords[coords.Length - 1];
            anchor = new Point3d(last.X, last.Y, 0.0);
            return true;
        }

        private static void AddTransientLineString(
            NetTopologySuite.Geometries.LineString lineString,
            short colorIndex,
            LineWeight weight,
            bool useScreenConstantStyle = true)
        {
            if (lineString == null || lineString.IsEmpty || lineString.Coordinates == null || lineString.Coordinates.Length < 2)
                return;

            var coords = lineString.Coordinates;
            var pts = new List<Point3d>(coords.Length);
            for (int i = 0; i < coords.Length; i++)
            {
                Point3d pt = new Point3d(coords[i].X, coords[i].Y, 0.0);
                if (pts.Count == 0 || pts[pts.Count - 1].DistanceTo(pt) > 1e-4)
                {
                    pts.Add(pt);
                }
            }

            if (pts.Count >= 2)
            {
                AddScreenConstantPolyline(pts, colorIndex, pixelThickness: 3.0, isClosed: false, useScreenConstantStyle: useScreenConstantStyle);
            }
        }

        private static void AddTransientBoundsRect(
            Point3d minPt,
            Point3d maxPt,
            short colorIndex,
            LineWeight weight,
            bool useScreenConstantStyle = true)
        {
            double pad = 0.5;
            Point3d pMin = new Point3d(minPt.X - pad, minPt.Y - pad, minPt.Z);
            Point3d pMax = new Point3d(maxPt.X + pad, maxPt.Y + pad, minPt.Z);
            AddScreenConstantBoundsRect(pMin, pMax, colorIndex, pixelThickness: 3.0, useScreenConstantStyle: useScreenConstantStyle);
        }

        private static Autodesk.AutoCAD.Colors.Color ResolveNativeRoleColor(short colorIndex)
        {
            Autodesk.AutoCAD.Colors.EntityColor ec = TransientHandleBadgeHost.ResolveRoleBorderColor(colorIndex);
            return Autodesk.AutoCAD.Colors.Color.FromRgb(ec.Red, ec.Green, ec.Blue);
        }

        private static void AddNativeLightweightPolyline(IReadOnlyList<Point3d> points, short colorIndex, bool isClosed)
        {
            if (points == null || points.Count < 2)
                return;

            var color = ResolveNativeRoleColor(colorIndex);
            int segCount = isClosed ? points.Count : points.Count - 1;
            for (int i = 0; i < segCount; i++)
            {
                Point3d a = points[i];
                Point3d b = points[(i + 1) % points.Count];
                if (a.DistanceTo(b) <= 1e-4)
                    continue;

                var ln = new Line(a, b)
                {
                    Color = color
                };
                AddGraphic(ln, requiresViewRefresh: false);
            }
        }

        private static void AddNativeLightweightBoundsRect(Point3d minPt, Point3d maxPt, short colorIndex)
        {
            Point3d p0 = new Point3d(minPt.X, minPt.Y, minPt.Z);
            Point3d p1 = new Point3d(maxPt.X, minPt.Y, minPt.Z);
            Point3d p2 = new Point3d(maxPt.X, maxPt.Y, minPt.Z);
            Point3d p3 = new Point3d(minPt.X, maxPt.Y, minPt.Z);
            AddNativeLightweightPolyline(new[] { p0, p1, p2, p3 }, colorIndex, isClosed: true);
        }

        private static void AddNativeLightweightCircle(Point3d center, double radius, short colorIndex)
        {
            if (radius <= 1e-4)
                return;

            var circle = new Circle(center, Vector3d.ZAxis, radius)
            {
                Color = ResolveNativeRoleColor(colorIndex)
            };
            AddGraphic(circle, requiresViewRefresh: false);
        }

        private static void AddScreenConstantBoundsRect(
            Point3d minPt,
            Point3d maxPt,
            short colorIndex,
            double pixelThickness = 3.0,
            bool useScreenConstantStyle = true)
        {
            if (!useScreenConstantStyle)
            {
                AddNativeLightweightBoundsRect(minPt, maxPt, colorIndex);
                return;
            }

            var spec = new TransientScreenRectSpec(minPt, maxPt, colorIndex, pixelThickness);
            var rectSolid = TransientHandleBadgeHost.CreateRegisteredRectSolid(spec);
            if (rectSolid == null)
                return;

            if (!AddGraphic(rectSolid, requiresViewRefresh: true))
            {
                TransientHandleBadgeHost.UnregisterDrawable(rectSolid);
            }
        }

        private static void AddScreenConstantPolyline(
            IReadOnlyList<Point3d> points,
            short colorIndex,
            double pixelThickness = 3.0,
            bool isClosed = false,
            bool useScreenConstantStyle = true)
        {
            if (points == null || points.Count < 2)
                return;

            if (!useScreenConstantStyle)
            {
                AddNativeLightweightPolyline(points, colorIndex, isClosed);
                return;
            }

            var spec = new TransientScreenPolylineSpec(points, colorIndex, pixelThickness, isClosed);
            var screenSolid = TransientHandleBadgeHost.CreateRegisteredScreenPolylineSolid(spec);
            if (screenSolid == null)
                return;

            if (!AddGraphic(screenSolid, requiresViewRefresh: true))
            {
                TransientHandleBadgeHost.UnregisterDrawable(screenSolid);
            }
        }

        private static void AddScreenConstantCircle(
            Point3d center,
            double radius,
            short colorIndex,
            double pixelThickness = 2.0,
            bool useScreenConstantStyle = true)
        {
            if (radius <= 1e-4)
                return;

            if (!useScreenConstantStyle)
            {
                AddNativeLightweightCircle(center, radius, colorIndex);
                return;
            }

            const int Segments = 24;
            var pts = new List<Point3d>(Segments);
            for (int i = 0; i < Segments; i++)
            {
                double ang = (2.0 * Math.PI * i) / Segments;
                pts.Add(new Point3d(
                    center.X + Math.Cos(ang) * radius,
                    center.Y + Math.Sin(ang) * radius,
                    center.Z));
            }

            AddScreenConstantPolyline(pts, colorIndex, pixelThickness, isClosed: true, useScreenConstantStyle: true);
        }

        /// <summary>
        /// 在内存中创建不依赖数据库 LayerId / TextStyleId 的瞬态高亮图元加入 TransientManager：
        /// - 单选模式（useScreenConstantStyle = true）：基于冷门 Solid 载体渲染 3px 屏幕恒定宽高亮折线与矩形外框；
        /// - 多选模式（useScreenConstantStyle = false）：自动降级为纯原生轻量 Line 图形，零 Overrule、零缩放刷新开销。
        /// </summary>
        private static void AddTransientEntityDrawables(
            Entity ent,
            short colorIndex,
            LineWeight lineWeight,
            bool useScreenConstantStyle = true)
        {
            if (ent == null) return;

            try
            {
                if (ent is Autodesk.AutoCAD.DatabaseServices.Polyline pl)
                {
                    if (pl.NumberOfVertices >= 2)
                    {
                        int segCount = pl.Closed ? pl.NumberOfVertices : pl.NumberOfVertices - 1;
                        var sampledPts = new List<Point3d>(segCount + 1);
                        for (int i = 0; i < segCount; i++)
                        {
                            SegmentType segType = pl.GetSegmentType(i);
                            if (segType == SegmentType.Line)
                            {
                                LineSegment3d seg = pl.GetLineSegmentAt(i);
                                if (sampledPts.Count == 0 || sampledPts[sampledPts.Count - 1].DistanceTo(seg.StartPoint) > 1e-4)
                                    sampledPts.Add(seg.StartPoint);
                                if (sampledPts[sampledPts.Count - 1].DistanceTo(seg.EndPoint) > 1e-4)
                                    sampledPts.Add(seg.EndPoint);
                            }
                            else if (segType == SegmentType.Arc)
                            {
                                CircularArc3d arc = pl.GetArcSegmentAt(i);
                                PointOnCurve3d[] arcPts = arc.GetSamplePoints(13);
                                for (int k = 0; k < arcPts.Length; k++)
                                {
                                    Point3d p = arcPts[k].Point;
                                    if (sampledPts.Count == 0 || sampledPts[sampledPts.Count - 1].DistanceTo(p) > 1e-4)
                                        sampledPts.Add(p);
                                }
                            }
                        }

                        if (sampledPts.Count >= 2)
                        {
                            AddScreenConstantPolyline(sampledPts, colorIndex, pixelThickness: 3.0, isClosed: pl.Closed, useScreenConstantStyle: useScreenConstantStyle);
                            return;
                        }
                    }

                    // 退化零长度/单顶点多段线（如 Handle=184）：在该点绘制清晰定位圆环，避免双击跳转后图面不可见
                    if (pl.NumberOfVertices > 0)
                    {
                        AddScreenConstantCircle(pl.GetPoint3dAt(0), radius: 1.5, colorIndex, pixelThickness: 2.5, useScreenConstantStyle: useScreenConstantStyle);
                    }
                    return;
                }

                if (ent is Line ln)
                {
                    if (ln.StartPoint.DistanceTo(ln.EndPoint) > 1e-4)
                    {
                        AddScreenConstantPolyline(new[] { ln.StartPoint, ln.EndPoint }, colorIndex, pixelThickness: 3.0, isClosed: false, useScreenConstantStyle: useScreenConstantStyle);
                    }
                    else
                    {
                        AddScreenConstantCircle(ln.StartPoint, radius: 1.5, colorIndex, pixelThickness: 2.5, useScreenConstantStyle: useScreenConstantStyle);
                    }
                    return;
                }

                if (ent is DBPoint dbPt)
                {
                    AddScreenConstantCircle(dbPt.Position, radius: 1.5, colorIndex, pixelThickness: 2.5, useScreenConstantStyle: useScreenConstantStyle);
                    return;
                }

                if (ent is BlockReference || ent is DBText || ent is MText)
                {
                    AddTransientBoundingBox(ent, colorIndex, lineWeight, useScreenConstantStyle);
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// 提取属性块或文字标注的几何外包框（GeometricExtents），单选时绘制 3px 屏幕恒定宽外框，多选时降级为 4 条原生轻量 Line。
        /// </summary>
        private static void AddTransientBoundingBox(
            Entity ent,
            short colorIndex,
            LineWeight lineWeight,
            bool useScreenConstantStyle = true)
        {
            if (ent == null) return;

            double minX, minY, maxX, maxY, z = 0.0;
            try
            {
                Extents3d ext = ent.GeometricExtents;
                minX = ext.MinPoint.X;
                minY = ext.MinPoint.Y;
                maxX = ext.MaxPoint.X;
                maxY = ext.MaxPoint.Y;
                z = ext.MinPoint.Z;
            }
            catch
            {
                Point3d fallbackPt = Point3d.Origin;
                if (ent is BlockReference br) fallbackPt = br.Position;
                else if (ent is DBText txt) fallbackPt = txt.Position;
                else if (ent is MText mtxt) fallbackPt = mtxt.Location;

                minX = fallbackPt.X - 1.5;
                maxX = fallbackPt.X + 1.5;
                minY = fallbackPt.Y - 1.5;
                maxY = fallbackPt.Y + 1.5;
                z = fallbackPt.Z;
            }

            double span = Math.Max(maxX - minX, maxY - minY);
            double pad = Math.Max(0.4, Math.Min(1.5, span * 0.03));

            Point3d pMin = new Point3d(minX - pad, minY - pad, z);
            Point3d pMax = new Point3d(maxX + pad, maxY + pad, z);
            AddScreenConstantBoundsRect(pMin, pMax, colorIndex, pixelThickness: 3.0, useScreenConstantStyle: useScreenConstantStyle);
        }

        public static void RefreshDataGrid(
            Document doc,
            List<ObjectId> idsToProcess,
            Dictionary<string, List<ObjectId>> affectedIdsByRuleId = null,
            bool isStructuralChange = false)
        {
            if (!Core.Config.ConfigManager.IsHeadlessOrSuppressedUi)
            {
                GraphicManager.ClearAuxiliaryGraphics();
            }

            if (doc?.Database == null || idsToProcess == null || idsToProcess.Count == 0)
                return;

            List<ObjectId> validIds = idsToProcess
                .Where(id => !id.IsNull && id.Database == doc.Database)
                .Distinct()
                .ToList();
            if (validIds.Count == 0)
                return;

            var session = DocumentSessionManager.GetOrCreateSession(doc.Database);
            bool checkVisible = PaletteRefreshManager.IsCheckPaletteVisibleSafe();
            bool attrVisible = PaletteRefreshManager.IsAttrPaletteVisibleSafe();

            // Commit 3.3 & 5.4 & BUG-20：主核查面板或属性编辑面板可见（或在无头原生 Undo 集成测试中已有已激活规则）时执行局部增量重算
            var activeRules = new List<ICheckRule>();
            if (session?.ActiveRules != null && session.ActiveRules.Count > 0)
            {
                activeRules.AddRange(session.ActiveRules.Values.Where(r => r != null));
            }
            else if (session?.ActiveRule != null)
            {
                activeRules.Add(session.ActiveRule);
            }

            bool anyRuleRefreshed = false;
            var affectedPipeHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void CollectPipeHandles(IEnumerable<ObjectId> ids)
            {
                if (ids == null) return;
                foreach (ObjectId id in ids)
                {
                    if (id.IsNull || !id.IsValid) continue;
                    string dxf = string.Empty;
                    try { dxf = id.ObjectClass?.DxfName ?? string.Empty; } catch { }
                    if (string.Equals(dxf, "LWPOLYLINE", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(dxf, "POLYLINE", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(dxf, "LINE", StringComparison.OrdinalIgnoreCase))
                    {
                        string h = id.Handle.ToString();
                        if (!string.IsNullOrWhiteSpace(h))
                            affectedPipeHandles.Add(h);
                    }
                }
            }

            CollectPipeHandles(validIds);

            if (activeRules.Count > 0 && (checkVisible || attrVisible || CadNativeUndoBridge.ForceEnableInHeadlessTest))
            {
                bool hasRuleSpecificFilter = affectedIdsByRuleId != null && affectedIdsByRuleId.Count > 0;
                foreach (ICheckRule activeRule in activeRules)
                {
                    if (activeRule == null)
                        continue;

                    List<ObjectId> ruleTargets = validIds;
                    if (hasRuleSpecificFilter)
                    {
                        string ruleKey = activeRule.RuleId ?? string.Empty;
                        if (!affectedIdsByRuleId.TryGetValue(ruleKey, out List<ObjectId> specificIds) ||
                            specificIds == null ||
                            specificIds.Count == 0)
                        {
                            continue;
                        }
                        ruleTargets = specificIds;
                    }

                    CollectPipeHandles(ruleTargets);

                    if (checkVisible)
                    {
                        var service = new CheckPipeService(doc.Database, doc.Editor, activeRule);
                        service.Run(activeRule.RuleName ?? CadConfig.TaskNames.FlowArrow, true, ruleTargets);
                    }
                    else
                    {
                        activeRule.CheckIncremental(ruleTargets, session?.GetRuleIssueDictionary(activeRule.RuleId), null);
                    }
                    anyRuleRefreshed = true;
                }
            }
            else if (attrVisible && !checkVisible)
            {
                // 仅打开了属性编辑面板而未跑过核查规则时，按需增量刷新文字标注缓存以确保 PIPEATTR 实时同步（BUG-20）
                var matchSvc = new MatchGroupService(doc.Database, null) { SuppressBlockingDialog = true };
                matchSvc.CheckIncremental(validIds);
                anyRuleRefreshed = true;
            }

            // 通知侧边属性编辑面板（PIPEATTR）等跨面板订阅者同步刷新最新 CAD 编辑 / 原生 Undo/Redo 成果（BUG-18 & BUG-20）
            if (anyRuleRefreshed || isStructuralChange)
            {
                DocumentSessionManager.RaiseSessionDataChanged(
                    doc.Database,
                    "CAD:IncrementalRefresh",
                    affectedPipeHandles: (!isStructuralChange && affectedPipeHandles.Count > 0) ? affectedPipeHandles.ToList() : null,
                    isStructuralChange: isStructuralChange);
            }
        }

        public static List<ObjectId> CloneObjectIds(
            IEnumerable<ObjectId> ids)
        {
            if (ids == null)
                return new List<ObjectId>();

            return ids
                .Where(x => !x.IsNull)
                .Distinct()
                .ToList();
        }

        public static List<string> CloneHandles(
            IEnumerable<string> handles)
        {
            if (handles == null)
                return new List<string>();

            return handles
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>
    /// 统一管理 Unicode 图标（纯字符串，优雅无依赖）
    /// </summary>
    public static class IconUnicode
    {
        // 成功/完成
        public const string Success = "\u2714";    // ✅ 
        public const string OK = "\u2713";        // ✓
        
        // 错误/失败
        public const string Error = "\u2716";     // ❌
        public const string Fail = "\u2717";      // ✗
    
        // 警告/提示
        public const string Warning = "\u26A0";   // ⚠️
        public const string Info = "\u2139";      // ℹ️
    
        // 其他常用
        public const string Question = "\u2753";  // ❓
        public const string Loading = "\u2699";   // ⚙️
    }
}
