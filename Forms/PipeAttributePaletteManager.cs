using System;
using System.Collections.Generic;
using System.Drawing;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Windows;
using process_pipeline.Core;
using process_pipeline.Core.AttributeEditor;
using process_pipeline.Core.Maintenance;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace process_pipeline.Forms
{
    /// <summary>
    /// ArcGIS Identify 风格管线属性编辑侧边停靠面板管理器（Stage 12 里程碑 12.1）。
    /// 默认以窄侧边栏尺寸（430×640）停靠于 AutoCAD 左侧或右侧，不与底部主核查面板冲突。
    /// </summary>
    public sealed class PipeAttributePaletteManager : IDisposable
    {
        private static readonly Lazy<PipeAttributePaletteManager> _instance =
            new Lazy<PipeAttributePaletteManager>(() => new PipeAttributePaletteManager());

        public static PipeAttributePaletteManager Instance => _instance.Value;
        public static bool IsCreatedAndVisible => _instance.IsValueCreated && _instance.Value.IsVisible;

        private static readonly Guid PaletteGuid = new Guid("d4c72e18-5a4b-4f93-9c12-8b3a6e7f1042");

        private PaletteSet _paletteSet;
        private ucPipeAttributeWindow _control;
        private Document _listeningDoc;
        private Database _pendingActivatedDb;
        private bool _isPendingActivateIdleHooked;
        private bool _pendingSessionRefreshQueued;
        private readonly HashSet<string> _pendingAffectedHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _pendingForceFullRefresh;
        private string _pendingRefreshReason = string.Empty;
        private bool _disposed;

        private PipeAttributePaletteManager()
        {
            try
            {
                DocumentSessionManager.SessionDataChangedDetailed += OnSessionDataChangedDetailed;
                if (AcadApp.DocumentManager != null)
                {
                    AcadApp.DocumentManager.DocumentActivated += OnDocumentActivated;
                    AcadApp.DocumentManager.DocumentToBeDestroyed += OnDocumentToBeDestroyed;
                }
            }
            catch
            {
                // 无界面命令行测试环境下忽略文档事件挂载异常
            }
        }

        public bool IsVisible => _paletteSet != null && !_paletteSet.IsDisposed && _paletteSet.Visible;

        public ucPipeAttributeWindow CurrentControl => _control;

        /// <summary>
        /// 显示并激活侧边管线属性编辑面板，加载当前活动文档的管线属性台账。
        /// </summary>
        public void ShowForActiveDocument()
        {
            Document doc = AcadApp.DocumentManager?.MdiActiveDocument;
            if (doc == null)
                return;

            EnsurePaletteCreated();
            _listeningDoc = doc;
            process_pipeline.Utils.PaletteRefreshManager.EnsureSharedListening(doc);

            LoadForDatabase(doc.Database);

            _paletteSet.Visible = true;
            _paletteSet.Activate(0);
        }

        /// <summary>
        /// 若面板当前可见则刷新其内容（供外部命令或切图联动调用）。
        /// </summary>
        public void RefreshIfVisible(Database db = null)
        {
            if (!IsVisible)
                return;

            Database targetDb = db ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (targetDb != null)
            {
                LoadForDatabase(targetDb);
            }
        }

        /// <summary>
        /// 切换侧边管线属性编辑面板的显示/隐藏状态（供主核查窗口工具栏快捷开关调用）。
        /// </summary>
        public void ToggleForActiveDocument()
        {
            if (IsVisible)
            {
                Hide();
            }
            else
            {
                ShowForActiveDocument();
            }
        }

        /// <summary>
        /// 打开/激活侧边属性面板并直接定位选中指定句柄管线（供主核查窗口行右键直达调用）。
        /// </summary>
        public void ShowAndSelectPipe(string pipeHandle)
        {
            ShowForActiveDocument();
            if (_control == null || string.IsNullOrWhiteSpace(pipeHandle))
                return;

            string handle = pipeHandle.Trim();
            if (!_control.Dispatcher.CheckAccess())
            {
                _control.Dispatcher.BeginInvoke(new Action(() =>
                {
                    _control?.ViewModel?.SelectPipeByHandle(handle, fromCadSelection: true);
                }));
            }
            else
            {
                _control.ViewModel?.SelectPipeByHandle(handle, fromCadSelection: true);
            }
        }

        public void Hide()
        {
            if (_paletteSet != null && !_paletteSet.IsDisposed)
            {
                _paletteSet.Visible = false;
            }
        }

        private void EnsurePaletteCreated()
        {
            if (_paletteSet != null && !_paletteSet.IsDisposed)
                return;

            _paletteSet = new PaletteSet("管线属性编辑", "PipeAttributePalette", PaletteGuid)
            {
                Style = PaletteSetStyles.ShowPropertiesMenu
                      | PaletteSetStyles.ShowAutoHideButton
                      | PaletteSetStyles.ShowCloseButton,
                DockEnabled = DockSides.Left | DockSides.Right | DockSides.None,
                MinimumSize = new Size(340, 360),
                Size = new Size(430, 640),
                KeepFocus = false
            };

            _control = new ucPipeAttributeWindow();
            _paletteSet.AddVisual("管线属性", _control);

            // 首次创建时默认停靠右侧，若 CAD 已记忆上次用户拖拽位置则尊重用户习惯
            if (_paletteSet.Dock == DockSides.None)
            {
                try
                {
                    _paletteSet.Dock = DockSides.Right;
                }
                catch
                {
                    // 某些宿主状态不允许立即停靠时保持浮动
                }
            }
        }

        private void LoadForDatabase(Database db)
        {
            if (_control == null || db == null)
                return;

            if (!_control.Dispatcher.CheckAccess())
            {
                _control.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_control != null && !db.IsDisposed)
                    {
                        _control.LoadFromDatabase(db);
                    }
                }));
            }
            else if (!db.IsDisposed)
            {
                _control.LoadFromDatabase(db);
            }
        }

        private void OnSessionDataChangedDetailed(
            Database changedDb,
            string reason,
            System.Collections.Generic.IReadOnlyCollection<string> affectedPipeHandles,
            bool isStructuralChange)
        {
            try
            {
                if (changedDb == null || changedDb.IsDisposed || !IsVisible || _control == null)
                    return;

                if (_control.ViewModel != null && _control.ViewModel.IsInternalSessionMutation)
                    return;

                Document activeDoc = AcadApp.DocumentManager?.MdiActiveDocument;
                if (activeDoc?.Database == null || !WorkbenchXrefManager.IsSameDatabase(activeDoc.Database, changedDb))
                    return;

                // 合并短时间内连续到达的多个会话变更通知，避免同一操作触发 2~3 次重复刷新（BUG-20）
                _pendingRefreshReason = reason ?? string.Empty;
                if (isStructuralChange || affectedPipeHandles == null || affectedPipeHandles.Count == 0)
                {
                    _pendingForceFullRefresh = true;
                }
                else
                {
                    foreach (string h in affectedPipeHandles)
                    {
                        if (!string.IsNullOrWhiteSpace(h))
                            _pendingAffectedHandles.Add(h.Trim());
                    }
                }

                if (_pendingSessionRefreshQueued)
                    return;

                _pendingSessionRefreshQueued = true;
                _control.Dispatcher.BeginInvoke(new Action(() =>
                {
                    _pendingSessionRefreshQueued = false;
                    bool forceFull = _pendingForceFullRefresh;
                    string mergedReason = _pendingRefreshReason;
                    System.Collections.Generic.List<string> mergedHandles = !forceFull && _pendingAffectedHandles.Count > 0
                        ? new System.Collections.Generic.List<string>(_pendingAffectedHandles)
                        : null;
                    _pendingForceFullRefresh = false;
                    _pendingAffectedHandles.Clear();
                    _pendingRefreshReason = string.Empty;

                    try
                    {
                        if (IsVisible && _control != null && !changedDb.IsDisposed)
                        {
                            _control.ViewModel?.HandleExternalSessionDataChanged(changedDb, mergedReason, mergedHandles, forceFull);
                        }
                    }
                    catch (Exception ex)
                    {
                        NLog.LogManager.GetCurrentClassLogger().Warn(ex, "侧边属性面板响应会话联动刷新异常");
                    }
                }), System.Windows.Threading.DispatcherPriority.Background);
            }
            catch
            {
                // 严防异常影响上游核查或撤销流程
            }
        }

        private void OnDocumentActivated(object sender, DocumentCollectionEventArgs e)
        {
            try
            {
                if (e?.Document == null || !IsVisible)
                    return;

                if (_listeningDoc == e.Document)
                    return;

                _listeningDoc = e.Document;
                process_pipeline.Utils.PaletteRefreshManager.EnsureSharedListening(e.Document);
                // 严禁在 DocumentActivated 同步回调（图纸 OPEN 中途）内执行重型数据库扫描与外部 ReadDwgFile，
                // 统一推迟至 Application.Idle 空闲帧安全加载，彻底避免打开新 DWG 时与宿主 MDI 初始化死锁卡死
                ScheduleDeferredLoadOnIdle(e.Document.Database);
            }
            catch (Exception ex)
            {
                NLog.LogManager.GetCurrentClassLogger().Error(ex, "PipeAttributePaletteManager.OnDocumentActivated 处理异常");
            }
        }

        private void ScheduleDeferredLoadOnIdle(Database targetDb)
        {
            if (targetDb == null || targetDb.IsDisposed)
                return;

            _pendingActivatedDb = targetDb;
            if (!_isPendingActivateIdleHooked)
            {
                _isPendingActivateIdleHooked = true;
                try
                {
                    AcadApp.Idle += OnIdleLoadActivatedDocument;
                }
                catch
                {
                    _isPendingActivateIdleHooked = false;
                }
            }
        }

        private void OnIdleLoadActivatedDocument(object sender, EventArgs e)
        {
            if (_isPendingActivateIdleHooked)
            {
                _isPendingActivateIdleHooked = false;
                try { AcadApp.Idle -= OnIdleLoadActivatedDocument; } catch { }
            }

            Database targetDb = _pendingActivatedDb;
            _pendingActivatedDb = null;
            if (targetDb == null || targetDb.IsDisposed || !IsVisible)
                return;

            try
            {
                Document activeDoc = AcadApp.DocumentManager?.MdiActiveDocument;
                if (activeDoc == null || activeDoc.IsDisposed || activeDoc.Database == null || activeDoc.Database.IsDisposed)
                    return;

                if (!WorkbenchXrefManager.IsSameDatabase(activeDoc.Database, targetDb))
                    return;

                // 若此时仍处于命令执行中途，顺延至下一空闲帧再加载
                if (!string.IsNullOrEmpty(activeDoc.CommandInProgress))
                {
                    ScheduleDeferredLoadOnIdle(targetDb);
                    return;
                }

                LoadForDatabase(targetDb);
            }
            catch (Exception ex)
            {
                NLog.LogManager.GetCurrentClassLogger().Error(ex, "PipeAttributePaletteManager.OnIdleLoadActivatedDocument 空闲加载异常");
            }
        }

        private void OnDocumentToBeDestroyed(object sender, DocumentCollectionEventArgs e)
        {
            try
            {
                if (e?.Document == null)
                    return;

                if (_listeningDoc == e.Document)
                {
                    _listeningDoc = null;
                }
                if (_pendingActivatedDb != null && e.Document.Database != null &&
                    WorkbenchXrefManager.IsSameDatabase(_pendingActivatedDb, e.Document.Database))
                {
                    _pendingActivatedDb = null;
                }

                if (AcadApp.DocumentManager != null && AcadApp.DocumentManager.Count <= 1)
                {
                    Dispose();
                }
            }
            catch (Exception ex)
            {
                NLog.LogManager.GetCurrentClassLogger().Error(ex, "PipeAttributePaletteManager.OnDocumentToBeDestroyed 处理异常");
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            try
            {
                if (_isPendingActivateIdleHooked)
                {
                    _isPendingActivateIdleHooked = false;
                    AcadApp.Idle -= OnIdleLoadActivatedDocument;
                }
                _pendingActivatedDb = null;
                DocumentSessionManager.SessionDataChangedDetailed -= OnSessionDataChangedDetailed;
                if (AcadApp.DocumentManager != null)
                {
                    AcadApp.DocumentManager.DocumentActivated -= OnDocumentActivated;
                    AcadApp.DocumentManager.DocumentToBeDestroyed -= OnDocumentToBeDestroyed;
                }
            }
            catch
            {
                // Ignore
            }

            try
            {
                if (_paletteSet != null && !_paletteSet.IsDisposed)
                {
                    _paletteSet.Visible = false;
                    _paletteSet.Dispose();
                }
            }
            catch
            {
                // Ignore
            }
            finally
            {
                _paletteSet = null;
                _control = null;
                _listeningDoc = null;
            }
        }
    }
}
