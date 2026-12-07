using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using process_pipeline.Commands;
using process_pipeline.Core;
using process_pipeline.Core.Config;
using process_pipeline.Core.DataSource;
using process_pipeline.Core.Maintenance;
using process_pipeline.Core.Maintenance.Domain;
using process_pipeline.Core.Maintenance.Rules;
using process_pipeline.Core.PreCheck;
using process_pipeline.Core.Search;
using process_pipeline.Geometry;
using process_pipeline.Models;
using process_pipeline.Themes;
using process_pipeline.Utils;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;
using AcadDb = Autodesk.AutoCAD.DatabaseServices;

namespace process_pipeline.Forms
{
    /// <summary>
    /// WPF 绑定代理（用于将不在 VisualTree 中的 DataGridColumn.Visibility 干净绑定至 MainCheckWindowViewModel）。
    /// </summary>
    public sealed class BindingProxy : Freezable
    {
        protected override Freezable CreateInstanceCore() => new BindingProxy();

        public object Data
        {
            get => GetValue(DataProperty);
            set => SetValue(DataProperty, value);
        }

        public static readonly DependencyProperty DataProperty =
            DependencyProperty.Register(nameof(Data), typeof(object), typeof(BindingProxy), new UIPropertyMetadata(null));
    }

    /// <summary>
    /// 图层选择二级菜单左侧色块模型（对应 CAD 原生图层管理器中的 11×11 真实颜色填充小方块）。
    /// </summary>
    public sealed class PlanLayerColorSwatch
    {
        public Brush FillBrush { get; }

        public PlanLayerColorSwatch(Brush fillBrush)
        {
            FillBrush = fillBrush ?? Brushes.Transparent;
        }
    }

    /// <summary>
    /// Interaction logic for ucMainCheckWindow.xaml
    /// </summary>
    // UserControl类，纯View类
    public partial class ucMainCheckWindow : UserControl, IPaletteControl<Dictionary<ObjectId, CheckIssueItem>>
    {
        // 【移除】：所有属性、命令和逻辑（移到 MainViewModel 中）
        // 例如：TreeNodes、Rows、StatusText、ToggleTreeCommand 等
        private readonly MainCheckWindowViewModel _vm = new MainCheckWindowViewModel();
        private readonly DataGridCopyOptions _copyOptions = new DataGridCopyOptions
        {
            IncludeHeader = true,
            VisibleColumnsOnly = true,
            KeepDisplayOrder = true,
            KeepSelectionOrder = true
        };

        public ucMainCheckWindow()
        {
            InitializeComponent();
            // 【移除】：mock 数据和命令初始化（现在在 MainViewModel 中）

            CadThemes.ApplyCadTheme(this);
            _vm.AttachGrid(dgIssues);
            if (dgIssues != null)
            {
                dgIssues.DataContext = _vm;
                dgIssues.ItemsSource = _vm.Rows;
                if (dgIssues.ContextMenu != null)
                {
                    dgIssues.ContextMenu.DataContext = _vm;
                    CadThemes.SyncContextMenuTheme(dgIssues.ContextMenu);
                }
            }
            this.DataContext = _vm;
            if (TryFindResource("GridVmProxy") is BindingProxy gridProxy)
            {
                gridProxy.Data = _vm;
            }
            _vm.GridColumnsVisibilityChanged += () =>
            {
                Dispatcher.BeginInvoke(
                    new Action(UpdateRemarkColumnMinWidth),
                    System.Windows.Threading.DispatcherPriority.Loaded);
            };
        }

        // 【保留】：接口实现，用于外部更新数据
        public IReadOnlyDictionary<ObjectId, CheckIssueItem> CurrentIssues => _vm.CurrentIssues;

        /// <summary>
        /// IPaletteControl 标准接口实现：接收统一核查问题字典进行全量更新。
        /// </summary>
        public void UpdateData(Dictionary<ObjectId, CheckIssueItem> data)
        {
            if (this.DataContext is MainCheckWindowViewModel viewModel)
            {
                viewModel.UpdateFromIssues(data, isIncremental: false);
                if (!ConfigManager.IsHeadlessOrSuppressedUi)
                {
                    viewModel.RefreshDataSourceSummaryText(AcadApp.DocumentManager?.MdiActiveDocument?.Database);
                }
            }
        }

        /// <summary>
        /// 接收局部增量核查结果进行单行就地更新（不清空全表）。
        /// </summary>
        public void UpdateIncrementalData(Dictionary<ObjectId, CheckIssueItem> data)
        {
            if (this.DataContext is MainCheckWindowViewModel viewModel)
            {
                viewModel.UpdateFromIssues(data, isIncremental: true);
            }
        }

        /// <summary>
        /// 接收按唯一 IssueId 组织的核查问题列表进行全量或增量更新（Stage 2 Commit 2.3）。
        /// </summary>
        public void UpdateIssueItems(IEnumerable<CheckIssueItem> items, bool isIncremental = false)
        {
            if (this.DataContext is MainCheckWindowViewModel viewModel)
            {
                viewModel.UpdateFromIssueItems(items, isIncremental);
            }
        }

        /// <summary>
        /// 当多文档（MDI）切换活动图纸时，清理跨文档的选择快照并同步目标文档的核查状态。
        /// </summary>
        public void OnActiveDocumentSwitched(Autodesk.AutoCAD.ApplicationServices.Document newDoc)
        {
            if (this.DataContext is MainCheckWindowViewModel viewModel)
            {
                viewModel.OnActiveDocumentSwitched(newDoc);
            }
        }

        private void TreeView_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
        {
            if (e.NewValue is TreeNodeVm node)
            {
                _vm.SelectedTreeNode = node;
            }
        }

        private void DataGrid_PreviewUserInput(object sender, RoutedEventArgs e)
        {
            _vm?.NotifyUserGridInteraction();

            // 若用户普通左键再次点击已唯一选中的行（不触发 SelectionChanged），主动重绘该行瞬态高亮以确保与当前节点一致（BUG-17）
            if (e is MouseButtonEventArgs mouseArgs &&
                dgIssues != null &&
                _vm != null &&
                (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == ModifierKeys.None)
            {
                DependencyObject dep = mouseArgs.OriginalSource as DependencyObject;
                while (dep != null && !(dep is DataGridRow))
                {
                    dep = VisualTreeHelper.GetParent(dep);
                }

                if (dep is DataGridRow clickedRow &&
                    clickedRow.IsSelected &&
                    dgIssues.SelectedItems != null &&
                    dgIssues.SelectedItems.Count == 1 &&
                    ReferenceEquals(dgIssues.SelectedItems[0], clickedRow.Item))
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        _vm?.ZoomToSelectedRow(isZoomTo: false);
                    }), System.Windows.Threading.DispatcherPriority.Background);
                }
            }
        }

        /// <summary>
        /// 拦截 WPF DataGridCell 获得焦点时默认触发的 RequestBringIntoView：
        /// 彻底消除点击较宽列（尤其是最后一列“问题描述 / 备注”）时表格自动向右横跳滚动的问题，
        /// 将左右滚动控制权完全留给用户，同时保留键盘上下键切换行时的必要纵向滚动。
        /// </summary>
        private void DataGridCell_RequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
        {
            e.Handled = true;

            if (dgIssues == null || !(sender is DataGridCell cell))
                return;

            // 仅在非鼠标点击（如键盘上下方向键）且目标行在视口纵向范围外时，执行纯纵向滚动（严格锁定 HorizontalOffset）
            if (Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed)
                return;

            DependencyObject cur = cell;
            while (cur != null && !(cur is DataGridRow))
            {
                cur = VisualTreeHelper.GetParent(cur);
            }

            if (cur is DataGridRow row && row.Item != null)
            {
                ScrollViewer sv = FindVisualDescendant<ScrollViewer>(dgIssues);
                if (sv != null && sv.ViewportHeight > 0)
                {
                    try
                    {
                        Point rel = row.TranslatePoint(new Point(0, 0), sv);
                        bool verticallyVisible = rel.Y >= 0 && (rel.Y + row.ActualHeight) <= sv.ViewportHeight;
                        if (!verticallyVisible)
                        {
                            double savedH = sv.HorizontalOffset;
                            dgIssues.ScrollIntoView(row.Item);
                            if (Math.Abs(sv.HorizontalOffset - savedH) > 0.5)
                            {
                                sv.ScrollToHorizontalOffset(savedH);
                            }
                        }
                    }
                    catch { }
                }
            }
        }

        private static T FindVisualDescendant<T>(DependencyObject root) where T : DependencyObject
        {
            if (root == null) return null;
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                if (child is T typed)
                    return typed;
                T nested = FindVisualDescendant<T>(child);
                if (nested != null)
                    return nested;
            }
            return null;
        }

        private bool _suppressRightClickSelectionChanged;

        private void DataGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressRightClickSelectionChanged)
                return;
            _vm?.OnGridSelectionChanged(e);
        }

        private void DataGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateRemarkColumnMinWidth();
        }

        private void UpdateRemarkColumnMinWidth()
        {
            if (dgIssues == null || colRemark == null || dgIssues.ActualWidth <= 0) return;
            if (colRemark.Visibility != System.Windows.Visibility.Visible) return;

            double otherColsWidth = dgIssues.RowHeaderWidth;
            foreach (DataGridColumn col in dgIssues.Columns)
            {
                if (!ReferenceEquals(col, colRemark) && col.Visibility == System.Windows.Visibility.Visible)
                {
                    otherColsWidth += col.ActualWidth > 0 ? col.ActualWidth : col.MinWidth;
                }
            }

            double remaining = dgIssues.ActualWidth - otherColsWidth - SystemParameters.VerticalScrollBarWidth - 4.0;
            colRemark.MinWidth = Math.Max(280.0, remaining);
        }

        private void DataGrid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (dgIssues == null) return;
            _vm?.NotifyUserGridInteraction();

            dgIssues.Tag = null;
            _vm.ContextTargetRow = null;

            DependencyObject dep = e.OriginalSource as DependencyObject;
            DependencyObject headerHit = null;
            DataGridRow hitRow = null;
            while (dep != null)
            {
                if (dep is System.Windows.Controls.Primitives.DataGridColumnHeader ||
                    dep is System.Windows.Controls.Primitives.DataGridColumnHeadersPresenter)
                {
                    headerHit = dep;
                    break;
                }
                if (dep is Button btn &&
                    btn.Command == DataGrid.SelectAllCommand)
                {
                    headerHit = btn;
                    break;
                }
                if (dep is DataGridRow foundRow)
                {
                    hitRow = foundRow;
                    break;
                }
                dep = VisualTreeHelper.GetParent(dep);
            }

            if (headerHit != null)
            {
                // 表头区域右键：彻底交由专属表头列显示菜单处理，绝不触发行右键逻辑
                if (headerHit is System.Windows.Controls.Primitives.DataGridColumnHeadersPresenter)
                {
                    e.Handled = true;
                    if (TryFindResource("DataGridHeaderColumnChooserMenu") is ContextMenu headerMenu)
                    {
                        CadThemes.SyncContextMenuTheme(headerMenu);
                        headerMenu.DataContext = _vm;
                        headerMenu.PlacementTarget = headerHit as UIElement ?? dgIssues;
                        headerMenu.IsOpen = true;
                    }
                }
                return;
            }

            if (hitRow is DataGridRow row)
            {
                dgIssues.Tag = row;
                _vm.ContextTargetRow = row.Item as PipeRowVm;

                // 当用户已经多选了多行，或者右键点击在已选中的行上时，拦截默认右键行为以保持多选状态不丢失
                if (row.IsSelected || (dgIssues.SelectedItems != null && dgIssues.SelectedItems.Count > 1))
                {
                    e.Handled = true;
                    _vm.SyncSelectedRowsFromGrid(syncCadSelection: false);

                    var contextMenu = row.ContextMenu ?? dgIssues.ContextMenu;
                    if (contextMenu != null)
                    {
                        CadThemes.SyncContextMenuTheme(contextMenu);
                        contextMenu.DataContext = _vm;
                        contextMenu.PlacementTarget = dgIssues;
                        contextMenu.IsOpen = true;
                    }
                }
                else
                {
                    // 单行未选中情况下右键：屏蔽 SelectionChanged 引起的同步双倍调用，
                    // 先完成纯内存选中状态同步使右键菜单 0ms 瞬时弹出，再在后台空闲帧异步高亮 CAD 视口图元
                    _suppressRightClickSelectionChanged = true;
                    try
                    {
                        dgIssues.SelectedItems.Clear();
                        row.IsSelected = true;
                    }
                    finally
                    {
                        _suppressRightClickSelectionChanged = false;
                    }

                    _vm.SelectedRow = row.Item as PipeRowVm;
                    _vm.SyncSelectedRowsFromGrid(syncCadSelection: false);
                    if (dgIssues.ContextMenu != null)
                    {
                        CadThemes.SyncContextMenuTheme(dgIssues.ContextMenu);
                        dgIssues.ContextMenu.DataContext = _vm;
                    }

                    AcadDb.Database expectedDb = _vm.ActiveDatabase;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_vm == null) return;
                        if (expectedDb != null && !WorkbenchXrefManager.IsSameDatabase(_vm.ActiveDatabase, expectedDb))
                            return;
                        _vm.ZoomToSelectedRow(isZoomTo: false);
                    }), System.Windows.Threading.DispatcherPriority.Background);
                }
            }
            else
            {
                // 点击在表格数据区空白处（非表头且无数据行）：不弹出失效的行级操作菜单
                e.Handled = true;
            }
        }

        private void HeaderColumnChooserMenu_Opened(object sender, RoutedEventArgs e)
        {
            if (sender is ContextMenu cm)
            {
                CadThemes.SyncContextMenuTheme(cm);
                cm.DataContext = _vm;
            }
        }

        private void ContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            if (sender is ContextMenu cm)
            {
                CadThemes.SyncContextMenuTheme(cm);
                cm.DataContext = _vm;
            }
            _vm?.NotifyUndoRedoStateChanged();
            _vm?.RefreshPlanLayerSwatches();
        }

        private void UserControl_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (_vm == null || e.OriginalSource is TextBox)
                return;

            if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                if (e.Key == Key.Z)
                {
                    if (_vm.CanUndo)
                    {
                        _vm.ExecuteUndo();
                    }
                    e.Handled = true;
                }
                else if (e.Key == Key.Y)
                {
                    if (_vm.CanRedo)
                    {
                        _vm.ExecuteRedo();
                    }
                    e.Handled = true;
                }
            }
        }

        public bool SyncCadUndoRedoCommand(string cmdName)
        {
            return _vm != null && _vm.SyncCadUndoRedoCommand(cmdName);
        }

        private void DataGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            // 仅当双击落在数据行上时才执行 CAD 定位，防止双击列宽分隔线、表头排序或滚动条时误触发
            var (_, row) = VisualTree.GetRowContext(e.OriginalSource);
            if (row != null && row.Item is PipeRowVm)
            {
                _vm.ZoomToSelectedRow(isZoomTo: true);
                e.Handled = true;
            }
        }

        private void DataGrid_LoadingRow(object sender, DataGridRowEventArgs e)
        {
            e.Row.Header = (e.Row.GetIndex() + 1).ToString();
            if (e.Row.Item is PipeRowVm rowVm && _vm != null)
            {
                bool shouldBeSelected = _vm.IsRowInSelectionSnapshot(rowVm);
                if (e.Row.IsSelected != shouldBeSelected)
                {
                    e.Row.IsSelected = shouldBeSelected;
                }
            }
        }

        private void DataGrid_ExecuteCopy(object sender, ExecutedRoutedEventArgs e)
        {
            TryCopySelection();
        }

        private void CtxCopy_Click(object sender, RoutedEventArgs e)
        {
            TryCopySelection();
        }

        private void CtxSelectRow_Click(object sender, RoutedEventArgs e)
        {
            if (dgIssues?.Tag is DataGridRow row)
            {
                _vm?.NotifyUserGridInteraction();
                row.IsSelected = !row.IsSelected;
                dgIssues.Tag = null;
                _vm.SyncSelectedRowsFromGrid();
                dgIssues.Focus();
            }
        }

        private void CtxClearSelected_Click(object sender, RoutedEventArgs e)
        {
            if (dgIssues == null) return;
            _vm?.NotifyUserGridInteraction();
            if (dgIssues.SelectionUnit != DataGridSelectionUnit.FullRow)
            {
                dgIssues.SelectedCells.Clear();
            }
            dgIssues.SelectedItems.Clear();
            _vm.ContextTargetRow = null;
            _vm.SelectedRow = null;
            _vm.ClearSelectedFilterSnapshot();
            _vm.SyncSelectedRowsFromGrid(syncCadSelection: false);
            _vm.ClearCadSelection();
        }

        private void TryCopySelection()
        {
            if (dgIssues == null) return;
            try
            {
                if (!DataGridCopyHelper.HasSelection(dgIssues)) return;
                _copyOptions.IncludeHeader = dgIssues.SelectedItems != null && dgIssues.SelectedItems.Count > 0;
                DataGridCopyHelper.CopyToClipboard(dgIssues, CopyFormat.Smart, _copyOptions);
                _vm.StatusText = "已复制选中内容到剪贴板";
            }
            catch
            {
                // 剪贴板占用时安全忽略
            }
        }

        // 【保留兼容】：支持旧版 ProblemItem 字典更新
        public void UpdateData(Dictionary<ObjectId, ProblemItem> data)
        {
            // 由于 DataContext 是 MainViewModel，假设 MainViewModel 有 UpdateData 方法或属性
            // 你需要访问 ViewModel 来更新数据
            if (this.DataContext is MainCheckWindowViewModel viewModel)
            {
                // 示例：调用 ViewModel 的方法来更新 Rows（假设你添加了这个方法）
                viewModel.UpdateFromData(data);
            }
        }

        private void Doc_ImpliedSelectionChanged(object sender, EventArgs e)
        {
            _vm.OnImpliedSelectionChanged();
        }

        private void UserControl_Loaded(object sender, RoutedEventArgs e)
        {
            CadThemes.ApplyCadTheme(this);
        }
    }

    // viewModel类
    public class MainCheckWindowViewModel : INotifyPropertyChanged
    {
        private bool _isTreeCollapsed;
        private string _statusText = "就绪";
        private string _keyword = string.Empty;
        private static readonly FieldSearchSchema MainCheckSearchSchema = BuildMainCheckSearchSchema();
        private FieldSearchQuery _compiledSearchQuery = FieldSearchQuery.Parse(string.Empty, MainCheckSearchSchema);
        private readonly SearchHistoryBuffer _searchHistory = new SearchHistoryBuffer(SearchHistoryBuffer.DefaultMaxCount);
        private GridLengthCache _cache = new GridLengthCache();

        // ============================================================
        // Commit 2.2 & Commit 5.2：引入 ICollectionView 内存过滤与多维导航树过滤
        // 1. _rowsView：直接挂载在 Rows 默认视图上，当切换左侧树节点（核查类型 / 核查状态 / 管线图层）
        //    或输入搜索关键字时，只通过 _rowsView.Refresh() 过滤显示，绝不调用 Rows.Clear() 破坏原集合。
        // 2. _objectIdToRowMap：用于增量核查或人工修改时 O(1) 定位到具体行进行就地更新与归档。
        // ============================================================
        private string _selectedLayerFilter = "全部图层";
        private TreeNodeVm _selectedTreeNode;
        private bool _isInternalTreeNodeSync;
        private readonly ICollectionView _rowsView;
        private readonly Dictionary<ObjectId, PipeRowVm> _objectIdToRowMap = new Dictionary<ObjectId, PipeRowVm>();
        private readonly Dictionary<string, PipeRowVm> _issueIdToRowMap = new Dictionary<string, PipeRowVm>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<ObjectId, List<PipeRowVm>> _objectIdToRowsMap = new Dictionary<ObjectId, List<PipeRowVm>>();
        private Dictionary<ObjectId, CheckIssueItem> _currentIssues = new Dictionary<ObjectId, CheckIssueItem>();
        private DataGrid _grid;
        private PipeRowVm _selectedRow;
        private readonly List<PipeRowVm> _selectedRows = new List<PipeRowVm>();
        private bool _isShowSelectedOnly;
        private readonly HashSet<PipeRowVm> _selectedFilterSnapshot = new HashSet<PipeRowVm>();
        private bool _isSyncingSelection;
        private bool _pendingFilterSelectionGuard;
        private readonly HybridUndoRedoManager _fallbackUndoRedoManager = new HybridUndoRedoManager();
        private HybridUndoRedoManager _subscribedUndoRedoManager;
        private DateTime _lastUndoRedoTimestampUtc = DateTime.MinValue;

        /// <summary>
        /// 标记用户正在主动通过鼠标点击或键盘导航操作 DataGrid（解除过滤刷新后的异步选择丢失保护）。
        /// </summary>
        public void NotifyUserGridInteraction()
        {
            _pendingFilterSelectionGuard = false;
        }

        /// <summary>
        /// 判断指定行是否处于当前 ArcGIS 跨节点持久选择集快照中（供 DataGrid_LoadingRow 容器复用时同步选中状态）。
        /// </summary>
        public bool IsRowInSelectionSnapshot(PipeRowVm row)
        {
            return row != null && _selectedFilterSnapshot.Contains(row);
        }

        private PipeRowVm _contextTargetRow;
        private int _actionTargetsCacheVersion = 1;
        private int _cachedActionTargetsVersion = -1;
        private IReadOnlyList<PipeRowVm> _cachedActionTargetRows = Array.Empty<PipeRowVm>();
        private int _cachedReversibleTargetsVersion = -1;
        private IReadOnlyList<PipeRowVm> _cachedReversibleTargetRows = Array.Empty<PipeRowVm>();
        private int _cachedBindableTargetsVersion = -1;
        private IReadOnlyList<PipeRowVm> _cachedBindableGroupTargetRows = Array.Empty<PipeRowVm>();

        private void InvalidateActionTargetsCache()
        {
            unchecked
            {
                _actionTargetsCacheVersion++;
            }
        }

        /// <summary>
        /// 仅将本次实际选中的行纳入持久选择集快照，严格按核查规则/树节点隔离（BUG-17）：
        /// 绝不按相同 TargetObjectId 自动扩散选中其他核查规则下的同名管线行（如选中 CHKFLOW 的 120 时绝不连带选中 CHKATTR 的 120），
        /// 同时在同一规则的父/子状态与图层节点间仍保留原选中行的可见连续性。
        /// </summary>
        private void UpdateSelectionSnapshotWithSameFeatureRows(IEnumerable<PipeRowVm> seedRows, bool clearExisting)
        {
            if (clearExisting)
            {
                _selectedFilterSnapshot.Clear();
            }

            if (seedRows == null)
                return;

            foreach (PipeRowVm row in seedRows)
            {
                if (row != null)
                {
                    _selectedFilterSnapshot.Add(row);
                }
            }
        }

        /// <summary>
        /// 右键点击时鼠标落点所在的行（用于未多选时定位右键目标行）。
        /// </summary>
        public PipeRowVm ContextTargetRow
        {
            get => _contextTargetRow;
            set
            {
                if (!ReferenceEquals(_contextTargetRow, value))
                {
                    _contextTargetRow = value;
                    InvalidateActionTargetsCache();
                }
            }
        }

        public void AttachGrid(DataGrid grid)
        {
            _grid = grid;
        }

        private NativeUndoTimelineState _subscribedNativeUndoTimeline;

        /// <summary>
        /// 获取当前活动文档会话的混合撤销/重做管理器（无头/离线库兜底，交互模式下由原生时间轴统一承载）。
        /// </summary>
        public HybridUndoRedoManager ActiveUndoRedoManager
        {
            get
            {
                var session = _activeDatabase != null
                    ? DocumentSessionManager.GetOrCreateSession(_activeDatabase)
                    : DocumentSessionManager.GetActiveSession();
                var mgr = session?.UndoRedoManager ?? _fallbackUndoRedoManager;
                EnsureUndoRedoManagerSubscribed(mgr);
                EnsureNativeTimelineSubscribed(session?.NativeUndoTimeline);
                return mgr;
            }
        }

        private AcadDb.Database ResolveEffectiveDatabase()
        {
            return _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
        }

        private NativeUndoTimelineState ActiveNativeUndoTimeline
        {
            get
            {
                var db = ResolveEffectiveDatabase();
                var session = db != null ? DocumentSessionManager.TryGetSession(db) : DocumentSessionManager.GetActiveSession();
                var timeline = session?.NativeUndoTimeline;
                EnsureNativeTimelineSubscribed(timeline);
                return timeline;
            }
        }

        public bool CanUndo
        {
            get
            {
                var db = ResolveEffectiveDatabase();
                if (CadNativeUndoBridge.IsNativeUndoActive(db))
                {
                    var timeline = ActiveNativeUndoTimeline;
                    return timeline == null || timeline.CanNativeUndo || true;
                }
                return ActiveUndoRedoManager.CanUndo;
            }
        }

        public bool CanRedo
        {
            get
            {
                var db = ResolveEffectiveDatabase();
                if (CadNativeUndoBridge.IsNativeUndoActive(db))
                {
                    return ActiveNativeUndoTimeline?.CanNativeRedo == true;
                }
                return ActiveUndoRedoManager.CanRedo;
            }
        }

        private string NextUndoDisplayDescription
        {
            get
            {
                var db = ResolveEffectiveDatabase();
                if (CadNativeUndoBridge.IsNativeUndoActive(db))
                {
                    string desc = ActiveNativeUndoTimeline?.NextNativeUndoDescription;
                    return !string.IsNullOrWhiteSpace(desc) ? desc : "上一步 CAD / 核查操作";
                }
                return ActiveUndoRedoManager.NextUndoDescription;
            }
        }

        private string NextRedoDisplayDescription
        {
            get
            {
                var db = ResolveEffectiveDatabase();
                if (CadNativeUndoBridge.IsNativeUndoActive(db))
                {
                    return ActiveNativeUndoTimeline?.NextNativeRedoDescription ?? string.Empty;
                }
                return ActiveUndoRedoManager.NextRedoDescription;
            }
        }

        private void EnsureNativeTimelineSubscribed(NativeUndoTimelineState timeline)
        {
            if (timeline == null || ReferenceEquals(_subscribedNativeUndoTimeline, timeline))
                return;

            if (_subscribedNativeUndoTimeline != null)
            {
                _subscribedNativeUndoTimeline.StateChanged -= OnUndoRedoManagerStateChanged;
            }

            _subscribedNativeUndoTimeline = timeline;
            _subscribedNativeUndoTimeline.StateChanged += OnUndoRedoManagerStateChanged;
        }

        private bool DispatchUndoableOperation(
            AcadDb.Database explicitDb,
            IUserOperation op,
            Action onAfterExecuted = null)
        {
            var targetDb = explicitDb ?? ResolveEffectiveDatabase();
            _lastUndoRedoTimestampUtc = DateTime.UtcNow;
            return CadNativeUndoBridge.ExecuteOperation(
                targetDb,
                op,
                onAfterExecuted: () =>
                {
                    onAfterExecuted?.Invoke();
                    NotifyUndoRedoStateChanged();
                },
                onBusyBlocked: msg => StatusText = msg);
        }

        private void EnsureUndoRedoManagerSubscribed(HybridUndoRedoManager mgr)
        {
            if (mgr == null || ReferenceEquals(_subscribedUndoRedoManager, mgr))
                return;

            if (_subscribedUndoRedoManager != null)
            {
                _subscribedUndoRedoManager.StateChanged -= OnUndoRedoManagerStateChanged;
            }

            _subscribedUndoRedoManager = mgr;
            _subscribedUndoRedoManager.StateChanged += OnUndoRedoManagerStateChanged;
        }

        private void OnUndoRedoManagerStateChanged(object sender, EventArgs e)
        {
            if (_grid != null)
            {
                var disp = _grid.Dispatcher;
                if (disp == null || disp.HasShutdownStarted || disp.HasShutdownFinished)
                    return;
                if (!disp.CheckAccess())
                {
                    disp.BeginInvoke(new Action(NotifyUndoRedoStateChanged));
                    return;
                }
            }
            NotifyUndoRedoStateChanged();
        }

        public IReadOnlyDictionary<ObjectId, CheckIssueItem> CurrentIssues => _currentIssues;

        private AcadDb.Database _activeDatabase;
        private AcadDb.Database _pendingPostSwitchDb;
        private bool _isPostSwitchIdleHooked;
        internal AcadDb.Database ActiveDatabase => _activeDatabase;

        //private double _leftPanelToggleX;  // GridSplitter距离左侧的偏移值

        public ObservableCollection<TreeNodeVm> TreeNodes { get; } = new ObservableCollection<TreeNodeVm>();
        public ObservableCollection<PipeRowVm> Rows { get; } = new ObservableCollection<PipeRowVm>();

        /// <summary>
        /// 顶部工具栏 `[单项核查]` 可选的五项标准核查规则（Stage 6 Commit 6.3）。
        /// </summary>
        public ObservableCollection<CheckRuleOptionItem> AvailableSingleRules { get; } =
            new ObservableCollection<CheckRuleOptionItem>(CheckPipelineCoordinator.GetAvailableRuleOptions());

        private CheckRuleOptionItem _selectedSingleRule;
        public CheckRuleOptionItem SelectedSingleRule
        {
            get => _selectedSingleRule;
            set
            {
                if (Set(ref _selectedSingleRule, value))
                {
                    OnPropertyChanged(nameof(SingleRuleToolTipText));
                }
            }
        }

        public string SingleRuleToolTipText =>
            _selectedSingleRule != null
                ? $"执行单项核查\n单独运行【{_selectedSingleRule.DisplayName}】，并将结果同步展示在列表中。"
                : "执行单项核查\n单独运行当前下拉框所选的管线核查规则。";

        private string _dataSourceSummaryText = "数据源: 自动嗅探就绪";
        public string DataSourceSummaryText
        {
            get => _dataSourceSummaryText;
            set
            {
                if (Set(ref _dataSourceSummaryText, value))
                {
                    OnPropertyChanged(nameof(DataSourceToolTipText));
                }
            }
        }

        public string DataSourceToolTipText =>
            $"数据源配置\n配置规划、上版及勘测三方管线数据源（当前：{_dataSourceSummaryText}）。";

        /// <summary>
        /// 可选的测试环境自定义数据源弹窗委托（为空时走标准 WPF DataSourceSettingsWindow）。
        /// </summary>
        public Func<DataSourceSettingsViewModel, bool> CustomDataSourceDialogLauncher { get; set; }

        /// <summary>
        /// 可选的动态维护二次确认拦截委托（参数为标题与正文，用于无头自动化测试验证 CASE-07 / CASE-08 二次确认交互而不阻塞线程）。
        /// </summary>
        public Func<string, string, bool> CustomMaintenanceConfirmationLauncher { get; set; }

        /// <summary>
        /// 可选的测试显式指定上版内存 Database（无头测试同进程验证使用）。
        /// </summary>
        public AcadDb.Database ExplicitPreviousDatabaseForMaintenance { get; set; }

        public ICommand OpenDataSourceSettingsCommand { get; }
        public ICommand RunFullCheckCommand { get; }
        public ICommand RunSingleCheckCommand { get; }
        public ICommand ToggleTreeCommand { get; }
        public ICommand RefreshCommand { get; }
        public ICommand ZoomToCommand { get; }
        public ICommand ExportCommand { get; }
        public ICommand TogglePipeAttributePaletteCommand { get; }
        public ICommand EditSelectedInAttributePaletteCommand { get; }
        public ICommand MarkPendingCommand { get; }
        public ICommand MarkModifiedCommand { get; }
        public ICommand MarkToRecheckCommand { get; }
        public ICommand MarkIgnoredCommand { get; }
        public ICommand ReverseSelectedPipeCommand { get; }
        public ICommand ResolveFlowWithSameArrowCommand { get; }
        public ICommand ResolveFlowWithReverseArrowCommand { get; }
        public ICommand PickFlowArrowToLinkCommand { get; }
        public ICommand UnlinkFlowArrowCommand { get; }
        public ICommand BindSelectedGroupCommand { get; }
        public ICommand PickBlockAttrToBindCommand { get; }
        public ICommand BindOrphanBlockToNearestPipeCommand { get; }
        public ICommand PickPipeForOrphanBlockCommand { get; }
        public ICommand EraseOrphanBlockAttrsCommand { get; }
        public ICommand UngroupInvalidGroupCommand { get; }
        public ICommand LinkSingleDirectTextCommand { get; }
        public ICommand PickTextAnnotationToLinkCommand { get; }
        public ICommand EditTextAnnotationCommand { get; }
        public ICommand LinkOrphanTextToNearestPipeCommand { get; }
        public ICommand PickPipeForOrphanTextCommand { get; }
        public ICommand EraseOrphanTextAnnotationsCommand { get; }
        public ICommand UnlinkTextAnnotationCommand { get; }
        public ICommand MoveToRecommendedPlanLayerCommand { get; }
        public ICommand EraseSelectedPlanEntitiesCommand { get; }
        public ICommand ExecuteSelectedMaintenanceCommand { get; }
        public ICommand ConfirmNoBAndNoCCommand { get; }
        public ICommand ConfirmNoPreviousBCommand { get; }
        public ICommand ConfirmNoSurveyCCommand { get; }
        public ICommand MaintOption1Command { get; }
        public ICommand MaintOption2Command { get; }
        public ICommand MaintOption3Command { get; }
        public ICommand VerifyMaintenanceQualityCommand { get; }
        public ICommand SyncQualityLengthCommand { get; }
        public ICommand DetachMaintenanceXrefsCommand { get; }
        public ICommand ToggleReferenceXrefCommand { get; }
        public ICommand TogglePreviousXrefAttachCommand { get; }
        public ICommand ToggleSurveyXrefAttachCommand { get; }
        public ICommand TogglePreviousXrefVisibleCommand { get; }
        public ICommand ToggleSurveyXrefVisibleCommand { get; }
        public ICommand UndoCommand { get; }
        public ICommand RedoCommand { get; }
        public ICommand CadSelectionChangedCommand { get; }
        public ICommand ShowAllRowsCommand { get; }
        public ICommand ShowSelectedRowsCommand { get; }
        public ICommand ToggleGridColumnCommand { get; }
        public ICommand ResetDefaultColumnsCommand { get; }
        public ICommand ShowAllColumnsCommand { get; }

        /// <summary>
        /// 当 DataGrid 任意列显隐状态变化时触发（通知 View 重算“问题描述”列剩余宽度）。
        /// </summary>
        public event Action GridColumnsVisibilityChanged;

        public const string ColKeyId = "Id";
        public const string ColKeyRuleName = "RuleName";
        public const string ColKeyStatus = "Status";
        public const string ColKeyDataSource = "DataSource";
        public const string ColKeyLayer = "Layer";
        public const string ColKeyLocation = "Location";
        public const string ColKeyRemark = "Remark";

        private static readonly string[] AllGridColumnKeys =
        {
            ColKeyId,
            ColKeyRuleName,
            ColKeyStatus,
            ColKeyDataSource,
            ColKeyLayer,
            ColKeyLocation,
            ColKeyRemark
        };

        private readonly HashSet<string> _hiddenGridColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public System.Windows.Visibility IdColumnVisibility => GetGridColumnVisibility(ColKeyId);
        public System.Windows.Visibility RuleNameColumnVisibility => GetGridColumnVisibility(ColKeyRuleName);
        public System.Windows.Visibility StatusColumnVisibility => GetGridColumnVisibility(ColKeyStatus);
        public System.Windows.Visibility DataSourceColumnVisibility => GetGridColumnVisibility(ColKeyDataSource);
        public System.Windows.Visibility LayerColumnVisibility => GetGridColumnVisibility(ColKeyLayer);
        public System.Windows.Visibility LocationColumnVisibility => GetGridColumnVisibility(ColKeyLocation);
        public System.Windows.Visibility RemarkColumnVisibility => GetGridColumnVisibility(ColKeyRemark);

        public bool CanToggleIdColumn => CanToggleGridColumn(ColKeyId);
        public bool CanToggleRuleNameColumn => CanToggleGridColumn(ColKeyRuleName);
        public bool CanToggleStatusColumn => CanToggleGridColumn(ColKeyStatus);
        public bool CanToggleDataSourceColumn => CanToggleGridColumn(ColKeyDataSource);
        public bool CanToggleLayerColumn => CanToggleGridColumn(ColKeyLayer);
        public bool CanToggleLocationColumn => CanToggleGridColumn(ColKeyLocation);
        public bool CanToggleRemarkColumn => CanToggleGridColumn(ColKeyRemark);

        public int VisibleGridColumnCount => AllGridColumnKeys.Count(k => !_hiddenGridColumns.Contains(k));

        public bool IsGridColumnVisible(string columnKey) =>
            !string.IsNullOrWhiteSpace(columnKey) && !_hiddenGridColumns.Contains(columnKey);

        private System.Windows.Visibility GetGridColumnVisibility(string columnKey) =>
            IsGridColumnVisible(columnKey) ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public bool CanToggleGridColumn(string columnKey)
        {
            if (string.IsNullOrWhiteSpace(columnKey))
                return false;

            // 若该列当前隐藏，随时允许勾选显示；若当前显示，至少保留 1 列可见（防全关后表头消失）
            if (_hiddenGridColumns.Contains(columnKey))
                return true;

            return VisibleGridColumnCount > 1;
        }

        public void LoadGridColumnVisibilityFromConfig()
        {
            _hiddenGridColumns.Clear();
            var configured = ConfigManager.Current?.Ui?.HiddenGridColumns;
            IEnumerable<string> source = configured ?? (IEnumerable<string>)UiSettings.DefaultHiddenGridColumns;

            foreach (string key in source)
            {
                if (!string.IsNullOrWhiteSpace(key) &&
                    AllGridColumnKeys.Any(valid => string.Equals(valid, key.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    _hiddenGridColumns.Add(key.Trim());
                }
            }

            // 防呆兜底：若配置文件被人工改坏导致全部 7 列隐藏，自动回退至默认 5 列
            if (VisibleGridColumnCount == 0)
            {
                _hiddenGridColumns.Clear();
                foreach (string defHidden in UiSettings.DefaultHiddenGridColumns)
                {
                    _hiddenGridColumns.Add(defHidden);
                }
            }

            NotifyGridColumnVisibilityChanged();
        }

        public void ToggleGridColumn(string columnKey, bool persist = true)
        {
            if (string.IsNullOrWhiteSpace(columnKey))
                return;

            string canonical = AllGridColumnKeys.FirstOrDefault(
                k => string.Equals(k, columnKey.Trim(), StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(canonical))
                return;

            if (_hiddenGridColumns.Contains(canonical))
            {
                _hiddenGridColumns.Remove(canonical);
            }
            else
            {
                if (VisibleGridColumnCount <= 1)
                    return;
                _hiddenGridColumns.Add(canonical);
            }

            NotifyGridColumnVisibilityChanged();
            if (persist)
            {
                ConfigManager.SaveHiddenGridColumns(_hiddenGridColumns);
            }
        }

        public void ResetDefaultGridColumns(bool persist = true)
        {
            _hiddenGridColumns.Clear();
            foreach (string defHidden in UiSettings.DefaultHiddenGridColumns)
            {
                _hiddenGridColumns.Add(defHidden);
            }

            NotifyGridColumnVisibilityChanged();
            if (persist)
            {
                ConfigManager.SaveHiddenGridColumns(_hiddenGridColumns);
            }
        }

        public void ShowAllGridColumns(bool persist = true)
        {
            _hiddenGridColumns.Clear();
            NotifyGridColumnVisibilityChanged();
            if (persist)
            {
                ConfigManager.SaveHiddenGridColumns(_hiddenGridColumns);
            }
        }

        private void NotifyGridColumnVisibilityChanged()
        {
            OnPropertyChanged(nameof(IdColumnVisibility));
            OnPropertyChanged(nameof(RuleNameColumnVisibility));
            OnPropertyChanged(nameof(StatusColumnVisibility));
            OnPropertyChanged(nameof(DataSourceColumnVisibility));
            OnPropertyChanged(nameof(LayerColumnVisibility));
            OnPropertyChanged(nameof(LocationColumnVisibility));
            OnPropertyChanged(nameof(RemarkColumnVisibility));

            OnPropertyChanged(nameof(CanToggleIdColumn));
            OnPropertyChanged(nameof(CanToggleRuleNameColumn));
            OnPropertyChanged(nameof(CanToggleStatusColumn));
            OnPropertyChanged(nameof(CanToggleDataSourceColumn));
            OnPropertyChanged(nameof(CanToggleLayerColumn));
            OnPropertyChanged(nameof(CanToggleLocationColumn));
            OnPropertyChanged(nameof(CanToggleRemarkColumn));
            OnPropertyChanged(nameof(VisibleGridColumnCount));

            (ToggleGridColumnCommand as RelayCommand)?.RaiseCanExecuteChanged();
            GridColumnsVisibilityChanged?.Invoke();
        }

        public MainCheckWindowViewModel()
        {
            _selectedSingleRule = AvailableSingleRules.FirstOrDefault();
            EnsureUndoRedoManagerSubscribed(_fallbackUndoRedoManager);

            OpenDataSourceSettingsCommand = new RelayCommand(_ => ExecuteOpenDataSourceSettings());
            RunFullCheckCommand = new RelayCommand(_ => RunInCadCommandContext(() => ExecuteRunFullCheck()));
            RunSingleCheckCommand = new RelayCommand(_ => RunInCadCommandContext(() => ExecuteRunSingleCheck()), _ => SelectedSingleRule != null);
            ToggleTreeCommand = new RelayCommand(_ => ToggleTree());
            RefreshCommand = new RelayCommand(_ => RunInCadCommandContext(() => RefreshByRule()));
            ZoomToCommand = new RelayCommand(_ => ZoomToSelectedRow(isZoomTo: true));
            ExportCommand = new RelayCommand(_ => ExecuteExportReport());
            TogglePipeAttributePaletteCommand = new RelayCommand(_ => ExecuteTogglePipeAttributePalette());
            EditSelectedInAttributePaletteCommand = new RelayCommand(_ => ExecuteEditSelectedInAttributePalette(), _ => CanEditSelectedInAttributePalette());
            MarkPendingCommand = new RelayCommand(_ => ChangeSelectedRowStatus(IssueReviewStatus.Pending), _ => CanMarkStatus(IssueReviewStatus.Pending));
            MarkModifiedCommand = new RelayCommand(_ => ChangeSelectedRowStatus(IssueReviewStatus.Resolved), _ => CanMarkStatus(IssueReviewStatus.Resolved));
            MarkToRecheckCommand = new RelayCommand(_ => ChangeSelectedRowStatus(IssueReviewStatus.ToRecheck), _ => CanMarkStatus(IssueReviewStatus.ToRecheck));
            MarkIgnoredCommand = new RelayCommand(_ => ChangeSelectedRowStatus(IssueReviewStatus.Ignored), _ => CanMarkStatus(IssueReviewStatus.Ignored));
            ReverseSelectedPipeCommand = new RelayCommand(_ => ReverseSelectedPipe(), _ => CanReverseSelectedPipe());
            ResolveFlowWithSameArrowCommand = new RelayCommand(_ => ResolveSelectedFlowArrowConflict(useReverseArrow: false), _ => CanResolveSelectedFlowConflict());
            ResolveFlowWithReverseArrowCommand = new RelayCommand(_ => ResolveSelectedFlowArrowConflict(useReverseArrow: true), _ => CanResolveSelectedFlowConflict());
            PickFlowArrowToLinkCommand = new RelayCommand(_ => RunInCadCommandContext(() => ExecutePickFlowArrowToLink()), _ => CanPickFlowArrowToLink());
            UnlinkFlowArrowCommand = new RelayCommand(_ => UnlinkSelectedPipesFlowArrow(), _ => CanUnlinkSelectedFlowArrow());
            BindSelectedGroupCommand = new RelayCommand(_ => BindSelectedPipeGroups(), _ => CanBindSelectedGroup());
            PickBlockAttrToBindCommand = new RelayCommand(_ => RunInCadCommandContext(() => ExecutePickBlockAttrToBind()), _ => CanPickBlockAttrToBind());
            BindOrphanBlockToNearestPipeCommand = new RelayCommand(_ => ExecuteBindOrphanBlockToNearestPipe(), _ => CanBindOrphanBlockToNearestPipe());
            PickPipeForOrphanBlockCommand = new RelayCommand(_ => RunInCadCommandContext(() => ExecutePickPipeForOrphanBlock()), _ => CanPickPipeForOrphanBlock());
            EraseOrphanBlockAttrsCommand = new RelayCommand(_ => EraseSelectedOrphanBlockAttrs(), _ => CanEraseOrphanBlockAttrs());
            UngroupInvalidGroupCommand = new RelayCommand(_ => UngroupSelectedInvalidGroups(), _ => CanUngroupInvalidGroups());
            LinkSingleDirectTextCommand = new RelayCommand(_ => ExecuteLinkSingleDirectText(), _ => GetSingleRowTextAnnotationCandidates().Count == 1);
            PickTextAnnotationToLinkCommand = new RelayCommand(_ => RunInCadCommandContext(() => ExecutePickTextAnnotationToLink()), _ => GetPickablePlanningTextPipeRows().Count > 0);
            EditTextAnnotationCommand = new RelayCommand(_ => ExecuteEditTextAnnotation(), _ => CanEditSelectedTextAnnotation());
            LinkOrphanTextToNearestPipeCommand = new RelayCommand(_ => ExecuteLinkOrphanTextToNearestPipe(), _ => CanLinkOrphanTextToNearestPipe());
            PickPipeForOrphanTextCommand = new RelayCommand(_ => RunInCadCommandContext(() => ExecutePickPipeForOrphanText()), _ => CanPickPipeForOrphanText());
            EraseOrphanTextAnnotationsCommand = new RelayCommand(_ => EraseSelectedOrphanTextAnnotations(), _ => CanEraseOrphanTextAnnotations());
            UnlinkTextAnnotationCommand = new RelayCommand(_ => UnlinkSelectedPipesTextAnnotation(), _ => CanUnlinkSelectedTextAnnotation());
            MoveToRecommendedPlanLayerCommand = new RelayCommand(_ => ExecuteMoveToRecommendedPlanLayer(), _ => CanMoveToRecommendedPlanLayer());
            EraseSelectedPlanEntitiesCommand = new RelayCommand(_ => ExecuteEraseSelectedPlanEntities(), _ => CanEraseSelectedPlanEntities());
            ExecuteSelectedMaintenanceCommand = new RelayCommand(_ => ExecuteSelectedMaintenanceCases(), _ => GetExecutableMaintenanceRows().Count > 0);
            ConfirmNoBAndNoCCommand = new RelayCommand(_ => ConfirmMaintenanceNoPeer(confirmNoB: true, confirmNoC: true), _ => CanConfirmNoBAndNoC());
            ConfirmNoPreviousBCommand = new RelayCommand(_ => ConfirmMaintenanceNoPeer(confirmNoB: true, confirmNoC: false), _ => CanConfirmNoPreviousB());
            ConfirmNoSurveyCCommand = new RelayCommand(_ => ConfirmMaintenanceNoPeer(confirmNoB: false, confirmNoC: true), _ => CanConfirmNoSurveyC());
            MaintOption1Command = new RelayCommand(_ => ExecuteDynamicMaintOption(0), _ => GetDynamicMaintOptions().Count > 0);
            MaintOption2Command = new RelayCommand(_ => ExecuteDynamicMaintOption(1), _ => GetDynamicMaintOptions().Count > 1);
            MaintOption3Command = new RelayCommand(_ => ExecuteDynamicMaintOption(2), _ => GetDynamicMaintOptions().Count > 2);
            VerifyMaintenanceQualityCommand = new RelayCommand(_ => ExecuteVerifyMaintenanceQuality(), _ => HasMaintenanceSessionRecords());
            SyncQualityLengthCommand = new RelayCommand(_ => SyncSelectedQualityPipeLengths(), _ => CanSyncSelectedQualityPipeLengths());
            DetachMaintenanceXrefsCommand = new RelayCommand(_ => ExecuteDetachMaintenanceXrefs(), _ => HasAnyAttachedReferenceXref);
            ToggleReferenceXrefCommand = new RelayCommand(_ => ExecuteToggleReferenceXrefs());
            TogglePreviousXrefAttachCommand = new RelayCommand(_ => ExecuteToggleSingleReferenceXrefAttach(isPreviousData: true));
            ToggleSurveyXrefAttachCommand = new RelayCommand(_ => ExecuteToggleSingleReferenceXrefAttach(isPreviousData: false));
            TogglePreviousXrefVisibleCommand = new RelayCommand(_ => ExecuteToggleSingleReferenceXrefVisibility(isPreviousData: true));
            ToggleSurveyXrefVisibleCommand = new RelayCommand(_ => ExecuteToggleSingleReferenceXrefVisibility(isPreviousData: false));
            UndoCommand = new RelayCommand(_ => ExecuteUndo(), _ => CanUndo);
            RedoCommand = new RelayCommand(_ => ExecuteRedo(), _ => CanRedo);
            CadSelectionChangedCommand = new RelayCommand(_ => OnImpliedSelectionChanged());
            ShowAllRowsCommand = new RelayCommand(_ => SetShowSelectedOnlyMode(false));
            ShowSelectedRowsCommand = new RelayCommand(_ => SetShowSelectedOnlyMode(true));
            CommitSearchHistoryCommand = new RelayCommand(p => RecordSearchHistory(p as string ?? _keyword));
            ClearSearchCommand = new RelayCommand(_ => Keyword = string.Empty);
            ToggleGridColumnCommand = new RelayCommand(
                param => ToggleGridColumn(param as string),
                param => CanToggleGridColumn(param as string));
            ResetDefaultColumnsCommand = new RelayCommand(_ => ResetDefaultGridColumns());
            ShowAllColumnsCommand = new RelayCommand(_ => ShowAllGridColumns());

            LoadGridColumnVisibilityFromConfig();

            // 挂载默认集合视图过滤器（WPF DataGrid 绑定 Rows 时会自动使用此 DefaultView）
            _rowsView = CollectionViewSource.GetDefaultView(Rows);
            if (_rowsView != null)
            {
                _rowsView.Filter = FilterRow;
            }

            // Stage 6 Commit 6.6：移除初始化时的 Mock 假数据（PL001~PL003），保持初始空状态干净（Rows.Count == 0）
            RebuildNavigationTreeNodes();
            RefreshDataSourceSummaryText();
            StatusText = "当前文档尚未执行核查，请点击工具栏【一键基础核查】或【单项核查】";
        }

        private void InitializeMockData()
        {
            Rows.Add(new PipeRowVm(new CheckIssueItem
            {
                IssueId = "FlowArrow:PL001:0",
                RuleId = "FlowArrow",
                RuleName = "流向箭头核查",
                TargetHandle = "PL001",
                LayerName = "3-污水管-现状",
                Type = ProblemType.DirectionConflict,
                Status = IssueReviewStatus.Pending,
                Diameter = 300,
                Height = 1.20,
                Description = "管线和箭头方向不一致",
                Remark = "管线和箭头方向不一致"
            }));
            Rows.Add(new PipeRowVm(new CheckIssueItem
            {
                IssueId = "FlowArrow:PL002:0",
                RuleId = "FlowArrow",
                RuleName = "流向箭头核查",
                TargetHandle = "PL002",
                LayerName = "3-污水管-2025新建",
                Type = ProblemType.NoAdjacentItems,
                Status = IssueReviewStatus.ToRecheck,
                Diameter = 400,
                Height = 0.95,
                Description = "管线附近无匹配箭头",
                Remark = "待设计院确认流向"
            }));
            Rows.Add(new PipeRowVm(new CheckIssueItem
            {
                IssueId = "FlowArrow:PL003:0",
                RuleId = "FlowArrow",
                RuleName = "流向箭头核查",
                TargetHandle = "PL003",
                LayerName = "3-污水管-现状",
                Type = ProblemType.DirectionConflict,
                Status = IssueReviewStatus.Resolved,
                Diameter = 250,
                Height = 1.10,
                Description = "管线和箭头方向不一致",
                Remark = "已翻转管线流向（已修复）"
            }));

            RebuildNavigationTreeNodes();
        }

        public bool IsTreeCollapsed
        {
            get => _isTreeCollapsed;
            set
            {
                if (Set(ref _isTreeCollapsed, value))
                {
                    OnPropertyChanged(nameof(CollapseGlyph));
                }
            }
        }

        // 折叠时显示向右，展开时显示向左
        public string CollapseGlyph => IsTreeCollapsed ? "▶" : "◀";

        public string StatusText
        {
            get => _statusText;
            set => Set(ref _statusText, value);
        }

        public ObservableCollection<string> SearchHistoryItems => _searchHistory.Items;
        public ICommand CommitSearchHistoryCommand { get; }
        public ICommand ClearSearchCommand { get; }
        public string ActiveSearchFuzzyHint => _compiledSearchQuery?.FuzzyHintSummary ?? string.Empty;

        public void RecordSearchHistory(string query = null)
        {
            _searchHistory.Record(query ?? _keyword);
        }

        private static FieldSearchSchema BuildMainCheckSearchSchema()
        {
            return new FieldSearchSchema(new[]
            {
                new FieldSearchFieldDefinition("ID", "编号", new[] { "句柄", "HANDLE", "管线编号" }, matchMode: FieldMatchMode.ExactIdentifier),
                new FieldSearchFieldDefinition("RULE", "核查类型", new[] { "规则", "核查规则", "类型", "类别" }),
                new FieldSearchFieldDefinition("SOURCE", "数据源", new[] { "数据文件", "来源" }),
                new FieldSearchFieldDefinition("LAYER", "图层", new[] { "管线图层", "图层名" }),
                new FieldSearchFieldDefinition("STATUS", "状态", new[] { "核查状态" }),
                new FieldSearchFieldDefinition("LOC", "位置", new[] { "坐标", "位置坐标" }, matchMode: FieldMatchMode.NumericPrefix),
                new FieldSearchFieldDefinition("REMARK", "备注", new[] { "描述", "问题描述" })
            });
        }

        public string Keyword
        {
            get => _keyword;
            set
            {
                string next = value ?? string.Empty;
                if (Set(ref _keyword, next))
                {
                    _compiledSearchQuery = FieldSearchQuery.Parse(_keyword, MainCheckSearchSchema);
                    OnPropertyChanged(nameof(ActiveSearchFuzzyHint));
                    UpdateTreeCounts();
                    RefreshFilter();
                    if (!string.IsNullOrEmpty(_compiledSearchQuery.FuzzyHintSummary))
                    {
                        StatusText = $"筛选结果 {GetVisibleRows().Count} 条（{_compiledSearchQuery.FuzzyHintSummary}）";
                    }
                }
            }
        }

        /// <summary>
        /// 当前左侧导航树选中的节点（Commit 5.2 & Stage 7 Commit 7.6：支持按“核查类型”、“核查状态”或“管线图层”过滤，并与“仅显示选中行”模式智能联动）。
        /// </summary>
        public TreeNodeVm SelectedTreeNode
        {
            get => _selectedTreeNode;
            set => SetSelectedTreeNodeInternal(value, isUserInitiated: !_isInternalTreeNodeSync);
        }

        /// <summary>
        /// 内部/用户切换左侧导航树选中节点（Stage 7 Commit 7.6）：
        /// - 严格遵循 ArcGIS 属性表习惯：“显示所有行 / 仅显示选中行”模式仅在用户主动点击底部切换按钮时改变，
        ///   切换左侧树节点时绝不自动改变底部筛选模式；若在“仅显示选中行”模式下当前树节点无匹配选中行，右侧列表直接显示为空（0 行），
        ///   同时持久保留选中集快照，切回有交集节点时自动恢复显示并保持选中状态；
        /// - 同步维护 TreeNodes 树中各节点的 IsSelected 与父节点 IsExpanded 状态。
        /// </summary>
        public void SetSelectedTreeNodeInternal(TreeNodeVm node, bool isUserInitiated)
        {
            bool nodeChanged = !ReferenceEquals(_selectedTreeNode, node);
            _selectedTreeNode = node;
            SyncTreeNodeVisualSelection(node);

            if (nodeChanged)
            {
                OnPropertyChanged(nameof(SelectedTreeNode));
                RefreshFilter();
                NotifyUndoRedoStateChanged();

                if (isUserInitiated)
                {
                    SyncTransientHighlightsAfterTreeNodeSwitch();
                }
            }
        }

        /// <summary>
        /// 用户切换左侧树节点后同步刷新 CAD 瞬态高亮（BUG-17）：
        /// 若新节点下存在当前可见选中行，仅绘制新节点下选中行的专属瞬态高亮；
        /// 若新节点下无选中行（如从 CHKFLOW 切换至 CHKATTR），立即清理上一节点的残留瞬态高亮与预选集。
        /// </summary>
        private void SyncTransientHighlightsAfterTreeNodeSwitch()
        {
            if (_selectedRows.Count > 0)
            {
                ZoomToSelectedRow(isZoomTo: false);
                return;
            }

            try
            {
                var doc = AcadApp.DocumentManager?.MdiActiveDocument;
                if (doc == null || doc.IsDisposed || doc.Database == null || doc.Database.IsDisposed)
                    return;

                if (_activeDatabase != null && !WorkbenchXrefManager.IsSameDatabase(doc.Database, _activeDatabase))
                    return;

                if (!ConfigManager.IsHeadlessOrSuppressedUi && !string.IsNullOrEmpty(doc.CommandInProgress))
                    return;

                using (WorkbenchXrefManager.AcquireReadDocumentLockIfNeeded(doc.Database))
                using (CadSelectionSyncBehavior.SuppressSyncScope())
                {
                    GraphicManager.ClearAuxiliaryGraphics(doc);
                    doc.Editor?.SetImpliedSelection(Array.Empty<ObjectId>());
                    try { doc.Editor?.UpdateScreen(); } catch { }
                }
            }
            catch
            {
                // 静默忽略非关键瞬态清理异常
            }
        }

        private void SyncTreeNodeVisualSelection(TreeNodeVm targetNode)
        {
            bool prevInternal = _isInternalTreeNodeSync;
            _isInternalTreeNodeSync = true;
            try
            {
                foreach (TreeNodeVm topNode in TreeNodes)
                {
                    bool isTopMatch = ReferenceEquals(topNode, targetNode);
                    if (topNode.IsSelected != isTopMatch)
                    {
                        topNode.IsSelected = isTopMatch;
                    }

                    foreach (TreeNodeVm childNode in topNode.Children)
                    {
                        bool isChildMatch = ReferenceEquals(childNode, targetNode);
                        if (childNode.IsSelected != isChildMatch)
                        {
                            childNode.IsSelected = isChildMatch;
                        }
                        if (isChildMatch && !topNode.IsExpanded)
                        {
                            topNode.IsExpanded = true;
                        }
                    }
                }
            }
            finally
            {
                _isInternalTreeNodeSync = prevInternal;
            }
        }

        /// <summary>
        /// 计算能够完整包容给定目标行集合的最小公共左侧导航树节点（Stage 7 Commit 7.6）：
        /// 1. 若当前选中树节点已能包容全部目标行，则保持原节点不变；
        /// 2. 若全部目标行属于同一【核查类型】且同一【核查状态】，当状态为“已修复”或原节点为二级状态节点时，切至该二级状态子节点；否则切至该【核查类型】一级节点；
        /// 3. 若全部目标行属于同一【核查类型】但跨多个未归档状态（如“待核查”+“待复核”），自动上卷至该【核查类型】一级父节点；
        /// 4. 若跨多个核查类型但同属一个图层，则切至对应图层子节点；否则上卷至“图层”根节点或清除树节点过滤。
        /// </summary>
        public TreeNodeVm FindBestEnclosingTreeNode(IReadOnlyCollection<PipeRowVm> targetRows)
        {
            if (targetRows == null || targetRows.Count == 0)
                return _selectedTreeNode;

            if (targetRows.All(r => FilterRowByTreeNode(r, _selectedTreeNode, _selectedLayerFilter)))
                return _selectedTreeNode;

            var distinctRules = targetRows
                .Select(r => r?.RuleName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var distinctStatuses = targetRows
                .Select(r => r?.SourceIssue?.Status ?? IssueReviewStatus.Pending)
                .Distinct()
                .ToList();

            var distinctLayers = targetRows
                .Select(r => r?.Type)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinctRules.Count == 1)
            {
                string ruleName = distinctRules[0];
                TreeNodeVm ruleNode = TreeNodes.FirstOrDefault(n =>
                    n.FilterKind == TreeFilterKind.RuleCategory &&
                    string.Equals(n.RuleNameFilter, ruleName, StringComparison.OrdinalIgnoreCase));

                if (ruleNode != null)
                {
                    if (distinctStatuses.Count == 1)
                    {
                        IssueReviewStatus singleStatus = distinctStatuses[0];
                        TreeNodeVm statusChild = ruleNode.Children.FirstOrDefault(c =>
                            c.FilterKind == TreeFilterKind.RuleStatus &&
                            c.StatusFilter == singleStatus);

                        if (statusChild != null &&
                            (singleStatus == IssueReviewStatus.Resolved ||
                             _selectedTreeNode?.FilterKind == TreeFilterKind.RuleStatus))
                        {
                            return statusChild;
                        }
                    }

                    if (!distinctStatuses.Contains(IssueReviewStatus.Resolved))
                    {
                        return ruleNode;
                    }
                }
            }

            TreeNodeVm layerRoot = TreeNodes.FirstOrDefault(n => n.FilterKind == TreeFilterKind.LayerRoot);
            if (distinctLayers.Count == 1 && layerRoot != null)
            {
                TreeNodeVm layerChild = layerRoot.Children.FirstOrDefault(c =>
                    c.FilterKind == TreeFilterKind.LayerItem &&
                    string.Equals(c.LayerFilter, distinctLayers[0], StringComparison.OrdinalIgnoreCase));
                if (layerChild != null)
                {
                    return layerChild;
                }
            }

            if (!distinctStatuses.Contains(IssueReviewStatus.Resolved) && layerRoot != null)
            {
                return layerRoot;
            }

            return null;
        }

        /// <summary>
        /// 确保当前左侧导航树节点能够包容目标行集合；若存在被当前树节点隐藏的行，则自动上卷/切换至最小包容树节点（Stage 7 Commit 7.6）。
        /// </summary>
        public bool EnsureTreeNodeEnclosesRows(IReadOnlyCollection<PipeRowVm> targetRows)
        {
            if (targetRows == null || targetRows.Count == 0)
                return false;

            if (targetRows.All(r => FilterRowByTreeNode(r, _selectedTreeNode, _selectedLayerFilter)))
                return false;

            TreeNodeVm bestNode = FindBestEnclosingTreeNode(targetRows);
            SetSelectedTreeNodeInternal(bestNode, isUserInitiated: false);
            return true;
        }

        /// <summary>
        /// 兼容旧版图层过滤属性。
        /// </summary>
        public string SelectedLayerFilter
        {
            get => _selectedLayerFilter;
            set
            {
                if (Set(ref _selectedLayerFilter, value ?? "全部图层"))
                {
                    RefreshFilter();
                }
            }
        }

        /// <summary>
        /// 当前表格选中的主焦点行（Commit 2.3 & Commit 5.5）。
        /// </summary>
        public PipeRowVm SelectedRow
        {
            get => _selectedRow;
            set
            {
                if (Set(ref _selectedRow, value))
                {
                    InvalidateActionTargetsCache();
                    if (!_isSyncingSelection)
                    {
                        OnPropertyChanged(nameof(SelectionRecordSummaryText));
                        NotifyUndoRedoStateChanged();
                    }
                }
            }
        }

        /// <summary>
        /// 仿 ArcGIS 10.5 属性表：是否处于“仅显示选中行（Show Selected Records）”模式（Stage 7 Commit 7.5）。
        /// </summary>
        public bool IsShowSelectedOnly
        {
            get => _isShowSelectedOnly;
            set
            {
                if (value)
                {
                    SetShowSelectedOnlyMode(true);
                }
                else if (_isShowSelectedOnly)
                {
                    // 仿 ArcGIS 10.5 单选页签行为：重复点击已激活的“仅显示选中行”按钮时保持激活，切换至“显示所有行”由点击“显示所有行”按钮或 ShowAllRowsCommand 触发
                    OnPropertyChanged(nameof(IsShowSelectedOnly));
                    OnPropertyChanged(nameof(IsShowAllRows));
                }
            }
        }

        /// <summary>
        /// 仿 ArcGIS 10.5 属性表：是否处于“显示所有行（Show All Records）”模式（Stage 7 Commit 7.5）。
        /// </summary>
        public bool IsShowAllRows
        {
            get => !_isShowSelectedOnly;
            set
            {
                if (value)
                {
                    SetShowSelectedOnlyMode(false);
                }
                else if (!_isShowSelectedOnly)
                {
                    // 仿 ArcGIS 10.5 单选页签行为：重复点击已激活的“显示所有行”按钮时保持激活
                    OnPropertyChanged(nameof(IsShowAllRows));
                    OnPropertyChanged(nameof(IsShowSelectedOnly));
                }
            }
        }

        /// <summary>
        /// 当前表格选中的全部行集合（只读视图，Stage 7 Commit 7.6）。
        /// </summary>
        public IReadOnlyList<PipeRowVm> SelectedRows => _selectedRows;

        /// <summary>
        /// 切换底部“显示所有行 / 仅显示选中行”筛选模式（Stage 7 Commit 7.5 & Commit 7.6）。
        /// </summary>
        public void SetShowSelectedOnlyMode(bool showSelectedOnly)
        {
            _pendingFilterSelectionGuard = true;
            if (showSelectedOnly)
            {
                var currentSelected = _selectedRows.Count > 0
                    ? _selectedRows.ToList()
                    : GetActionTargetRows().ToList();

                if (currentSelected.Count > 0)
                {
                    // 合并当前选中行及其同要素跨规则行到持久选择集快照，保留跨树节点曾选中的记录不丢失
                    UpdateSelectionSnapshotWithSameFeatureRows(currentSelected, clearExisting: false);
                }

                _isShowSelectedOnly = true;
                OnPropertyChanged(nameof(IsShowSelectedOnly));
                OnPropertyChanged(nameof(IsShowAllRows));
                RefreshFilter();

                var snapshotRows = Rows
                    .Where(r => r != null && _selectedFilterSnapshot.Contains(r) && FilterRow(r))
                    .Distinct()
                    .ToList();
                ApplyRowsToGridSelection(snapshotRows, scrollIntoView: true);

                int visibleSelectedCount = GetVisibleRows().Count;
                StatusText = $"已切换至【仅显示选中行】模式（当前显示 {visibleSelectedCount} 行）";
            }
            else
            {
                var rowsToKeepSelected = Rows
                    .Where(r => r != null && (_selectedFilterSnapshot.Contains(r) || _selectedRows.Contains(r)))
                    .Distinct()
                    .ToList();

                if (rowsToKeepSelected.Count > 0)
                {
                    UpdateSelectionSnapshotWithSameFeatureRows(rowsToKeepSelected, clearExisting: false);
                }

                _isShowSelectedOnly = false;
                OnPropertyChanged(nameof(IsShowSelectedOnly));
                OnPropertyChanged(nameof(IsShowAllRows));
                RefreshFilter();

                var visibleToSelect = Rows
                    .Where(r => r != null && _selectedFilterSnapshot.Contains(r) && FilterRow(r))
                    .Distinct()
                    .ToList();
                ApplyRowsToGridSelection(visibleToSelect, scrollIntoView: true);

                int allVisibleCount = GetVisibleRows().Count;
                StatusText = $"已切换至【显示所有行】模式（当前共显示 {allVisibleCount} 行）";
            }

            OnPropertyChanged(nameof(SelectionRecordSummaryText));
            OnPropertyChanged(nameof(RowCountText));
        }

        /// <summary>
        /// 将目标行列表原子化应用到 _selectedRows 与 DataGrid.SelectedItems（开启 _isSyncingSelection 保护，杜绝重入冲掉多选，Stage 7 Commit 7.6）。
        /// </summary>
        private void ApplyRowsToGridSelection(IReadOnlyList<PipeRowVm> rowsToSelect, bool scrollIntoView = false)
        {
            var targetList = (rowsToSelect ?? Array.Empty<PipeRowVm>())
                .Where(r => r != null && FilterRow(r))
                .Distinct()
                .ToList();

            bool prevSync = _isSyncingSelection;
            _isSyncingSelection = true;
            try
            {
                _selectedRows.Clear();
                _selectedRows.AddRange(targetList);

                if (_grid != null)
                {
                    if (_grid.SelectionUnit != DataGridSelectionUnit.FullRow && _grid.SelectedCells != null)
                    {
                        _grid.SelectedCells.Clear();
                    }
                    _grid.SelectedItems.Clear();

                    if (targetList.Count > 0)
                    {
                        foreach (PipeRowVm row in targetList)
                        {
                            _grid.SelectedItems.Add(row);
                        }

                        if (scrollIntoView)
                        {
                            ScrollViewer sv = FindGridScrollViewer(_grid);
                            double savedH = sv?.HorizontalOffset ?? 0.0;
                            _grid.ScrollIntoView(targetList[0]);
                            _grid.UpdateLayout();
                            if (sv != null && Math.Abs(sv.HorizontalOffset - savedH) > 0.5)
                            {
                                sv.ScrollToHorizontalOffset(savedH);
                            }
                        }

                        if (_grid.SelectedItems.Count != targetList.Count)
                        {
                            _grid.UpdateLayout();
                            _grid.SelectedItems.Clear();
                            foreach (PipeRowVm row in targetList)
                            {
                                _grid.SelectedItems.Add(row);
                            }
                        }

                        // 显式加固已生成 DataGridRow 容器的 IsSelected 状态，确保跨左侧树根节点切换后选中高亮不丢失
                        foreach (PipeRowVm row in targetList)
                        {
                            if (_grid.ItemContainerGenerator.ContainerFromItem(row) is DataGridRow rowContainer &&
                                !rowContainer.IsSelected)
                            {
                                rowContainer.IsSelected = true;
                            }
                        }
                    }
                }

                SelectedRow = _selectedRows.FirstOrDefault();
            }
            finally
            {
                _isSyncingSelection = prevSync;
            }

            InvalidateActionTargetsCache();
            OnPropertyChanged(nameof(SelectionRecordSummaryText));
            OnPropertyChanged(nameof(RowCountText));
            NotifyUndoRedoStateChanged();
        }

        /// <summary>
        /// 清空选中行过滤快照（在用户点击右键“清空选择”时调用）。
        /// </summary>
        public void ClearSelectedFilterSnapshot()
        {
            _pendingFilterSelectionGuard = false;
            _selectedFilterSnapshot.Clear();
            if (_isShowSelectedOnly)
            {
                RefreshFilter();
            }
            OnPropertyChanged(nameof(SelectionRecordSummaryText));
        }

        /// <summary>
        /// 获取当前过滤条件下可见的所有列表行（供 UI 统计与无 UI 自动化测试使用，Stage 7 Commit 7.5）。
        /// </summary>
        public IReadOnlyList<PipeRowVm> GetVisibleRows()
        {
            if (_rowsView != null)
            {
                return _rowsView.Cast<PipeRowVm>().ToList();
            }
            return Rows.Where(r => FilterRow(r)).ToList();
        }

        /// <summary>
        /// 处理来自 DataGrid.SelectionChanged 事件的回调：
        /// 当切换左侧树节点或底部筛选模式引发 WPF 布局异步重算导致无用户交互下的意外取消选中时，自动拦截并恢复持久选择集快照。
        /// </summary>
        public void OnGridSelectionChanged(SelectionChangedEventArgs e)
        {
            if (_isSyncingSelection)
                return;

            if (_pendingFilterSelectionGuard && _grid != null)
            {
                var expectedRows = Rows
                    .Where(r => r != null && _selectedFilterSnapshot.Contains(r) && FilterRow(r))
                    .Distinct()
                    .ToList();

                if (expectedRows.Count > 0 && _grid.SelectedItems.Count < expectedRows.Count)
                {
                    ApplyRowsToGridSelection(expectedRows, scrollIntoView: false);
                    return;
                }
            }

            SyncSelectedRowsFromGrid(syncCadSelection: true);
        }

        /// <summary>
        /// 从 DataGrid.SelectedItems 同步多选行集合，并按需触发 CAD 预选集批量高亮（Commit 5.5 & Stage 7 Commit 7.6）。
        /// </summary>
        public void SyncSelectedRowsFromGrid(bool syncCadSelection = true)
        {
            if (_isSyncingSelection)
                return;

            _selectedRows.Clear();
            if (_grid?.SelectedItems != null && _grid.SelectedItems.Count > 0)
            {
                foreach (var item in _grid.SelectedItems)
                {
                    if (item is PipeRowVm rowVm && FilterRow(rowVm) && !_selectedRows.Contains(rowVm))
                    {
                        _selectedRows.Add(rowVm);
                    }
                }
            }

            if (_selectedRows.Count == 0 &&
                _grid != null &&
                _grid.SelectionUnit != DataGridSelectionUnit.FullRow &&
                _grid.SelectedCells != null &&
                _grid.SelectedCells.Count > 0)
            {
                foreach (var cell in _grid.SelectedCells)
                {
                    if (cell.Item is PipeRowVm rowVm && FilterRow(rowVm) && !_selectedRows.Contains(rowVm))
                    {
                        _selectedRows.Add(rowVm);
                    }
                }
            }

            SelectedRow = _selectedRows.FirstOrDefault();

            if (!_isShowSelectedOnly)
            {
                UpdateSelectionSnapshotWithSameFeatureRows(_selectedRows, clearExisting: true);
            }

            InvalidateActionTargetsCache();
            OnPropertyChanged(nameof(SelectionRecordSummaryText));
            NotifyUndoRedoStateChanged();

            if (syncCadSelection && !_isSyncingSelection && _selectedRows.Count > 0)
            {
                ZoomToSelectedRow(isZoomTo: false);
            }
        }

        /// <summary>
        /// 编程方式设置当前多选行集合（供自动化测试或批量操作直接指定目标行集合）。
        /// </summary>
        private static ScrollViewer FindGridScrollViewer(DependencyObject root)
        {
            if (root == null) return null;
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                if (child is ScrollViewer sv)
                    return sv;
                ScrollViewer nested = FindGridScrollViewer(child);
                if (nested != null)
                    return nested;
            }
            return null;
        }

        public void SetSelectedRows(IEnumerable<PipeRowVm> rows, bool syncCadSelection = false)
        {
            _pendingFilterSelectionGuard = true;
            var distinctRows = (rows ?? Array.Empty<PipeRowVm>())
                .Where(r => r != null)
                .Distinct()
                .ToList();

            UpdateSelectionSnapshotWithSameFeatureRows(distinctRows, clearExisting: true);

            if (_isShowSelectedOnly)
            {
                bool prevSync = _isSyncingSelection;
                _isSyncingSelection = true;
                try
                {
                    if (_grid != null)
                    {
                        _grid.SelectedItems.Clear();
                    }
                    _rowsView?.Refresh();
                }
                finally
                {
                    _isSyncingSelection = prevSync;
                }
            }

            var visibleToSelect = Rows
                .Where(r => r != null && _selectedFilterSnapshot.Contains(r) && FilterRow(r))
                .Distinct()
                .ToList();

            ApplyRowsToGridSelection(visibleToSelect, scrollIntoView: false);

            if (syncCadSelection && !_isSyncingSelection && _selectedRows.Count > 0)
            {
                ZoomToSelectedRow(isZoomTo: false);
            }
        }

        /// <summary>
        /// 获取当前右键动作的目标行集合（优先使用表格多选集合，未多选时回退至右键落点行或当前焦点行，并过滤已隐藏行）。
        /// 采用基于版本号的单帧缓存，使 NotifyUndoRedoStateChanged 期间 18 个菜单绑定属性的重复读取降至 O(1)。
        /// </summary>
        public IReadOnlyList<PipeRowVm> GetActionTargetRows()
        {
            if (_cachedActionTargetsVersion == _actionTargetsCacheVersion)
            {
                return _cachedActionTargetRows;
            }

            IReadOnlyList<PipeRowVm> computed = Array.Empty<PipeRowVm>();
            if (_selectedRows.Count > 0)
            {
                var visibleSelected = _selectedRows.Where(r => FilterRow(r)).ToList();
                if (visibleSelected.Count > 0)
                {
                    computed = visibleSelected;
                }
            }

            if (computed.Count == 0)
            {
                if (ContextTargetRow != null && FilterRow(ContextTargetRow))
                {
                    computed = new[] { ContextTargetRow };
                }
                else if (SelectedRow != null && FilterRow(SelectedRow))
                {
                    computed = new[] { SelectedRow };
                }
            }

            _cachedActionTargetRows = computed;
            _cachedActionTargetsVersion = _actionTargetsCacheVersion;
            return _cachedActionTargetRows;
        }

        /// <summary>
        /// 上下文感知显隐（Commit 4.3 & Commit 5.5）：
        /// 仅当当前选中行集合中存在流向冲突问题（DirectionConflict 或 OneToMany）时，
        /// 右键菜单才显示“一键修复：翻转管线流向”，非此类问题则彻底隐藏（Collapsed）。
        /// </summary>
        public System.Windows.Visibility ReversePipeMenuVisibility =>
            CanReverseSelectedPipe() ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        /// <summary>
        /// 一管多箭头方向冲突二选一裁定菜单可见性（仅单选包含同向与反向候选箭头的流向冲突行时显示）。
        /// </summary>
        public System.Windows.Visibility ResolveFlowConflictMenuVisibility =>
            CanResolveSelectedFlowConflict() ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public System.Windows.Visibility PickFlowArrowMenuVisibility =>
            CanPickFlowArrowToLink() ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public string PickFlowArrowMenuHeader
        {
            get
            {
                int count = GetPickableFlowArrowPipeRows().Count;
                if (count > 1)
                    return $"图面拾取流向箭头批量关联 (共 {count} 条)...";
                return CanUnlinkSelectedFlowArrow()
                    ? "图面拾取其他流向箭头改绑..."
                    : "图面拾取流向箭头关联...";
            }
        }

        public System.Windows.Visibility UnlinkFlowArrowMenuVisibility =>
            CanUnlinkSelectedFlowArrow() ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public string UnlinkFlowArrowMenuHeader
        {
            get
            {
                int count = GetUnlinkableFlowArrowPipeRows().Count;
                return count > 1 ? $"批量解除关联流向箭头 (共 {count} 条)" : "解除关联流向箭头";
            }
        }

        public System.Windows.Visibility FlowArrowFixSeparatorVisibility =>
            (CanReverseSelectedPipe() || CanResolveSelectedFlowConflict() || CanPickFlowArrowToLink() || CanUnlinkSelectedFlowArrow())
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public string ResolveFlowSameArrowMenuHeader
        {
            get
            {
                if (!TryGetSingleFlowConflictArrows(out _, out MatchItem bestSame, out _))
                    return "采用同向箭头";
                string lxCode = GeometryHelper.ClassifyFlowDirectionCode(bestSame.ArrowRot);
                string lxLabel = Core.AttributeEditor.PipeAttributeSchemaReader.FormatForUiDisplay("LX", lxCode);
                string handle = !bestSame.Id.IsNull ? bestSame.Id.Handle.ToString() : string.Empty;
                return string.IsNullOrEmpty(handle)
                    ? $"采用同向箭头（{lxLabel}）"
                    : $"采用同向箭头（{lxLabel}，绑定 [{handle}]）";
            }
        }

        public string ResolveFlowReverseArrowMenuHeader
        {
            get
            {
                if (!TryGetSingleFlowConflictArrows(out _, out _, out MatchItem bestReverse))
                    return "采用反向箭头并翻转管线";
                string lxCode = GeometryHelper.ClassifyFlowDirectionCode(bestReverse.ArrowRot);
                string lxLabel = Core.AttributeEditor.PipeAttributeSchemaReader.FormatForUiDisplay("LX", lxCode);
                string handle = !bestReverse.Id.IsNull ? bestReverse.Id.Handle.ToString() : string.Empty;
                return string.IsNullOrEmpty(handle)
                    ? $"采用反向箭头并翻转管线（{lxLabel}）"
                    : $"采用反向箭头并翻转管线（{lxLabel}，绑定 [{handle}]）";
            }
        }

        /// <summary>
        /// 右键菜单“一键翻转”项的动态标题（单选时显示常规标题，多选时显示批量翻转条数）。
        /// </summary>
        public string ReversePipeMenuHeader
        {
            get
            {
                int count = GetReversibleTargetRows().Count;
                return count > 1
                    ? $"一键修复：批量翻转管线流向 (共 {count} 条)"
                    : "一键修复：翻转管线流向";
            }
        }

        /// <summary>
        /// 上下文感知显隐（Stage 3 Commit 3.2）：
        /// 当当前选中行集合中存在属于图属 Group 核查（MatchGroup）且具备候选属性块的记录时，
        /// 右键菜单显示“一键修复：绑定图属 Group 与 XData”。
        /// </summary>
        public System.Windows.Visibility BindGroupMenuVisibility =>
            CanBindSelectedGroup() ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        /// <summary>
        /// 右键菜单“一键绑定 Group 与 XData”项的动态标题。
        /// </summary>
        public string BindGroupMenuHeader
        {
            get
            {
                int count = GetBindableGroupTargetRows().Count;
                return count > 1
                    ? $"一键修复：批量绑定图属 Group 与 XData (共 {count} 组)"
                    : "一键修复：绑定图属 Group 与 XData";
            }
        }

        public System.Windows.Visibility UngroupInvalidGroupMenuVisibility =>
            CanUngroupInvalidGroups() ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public string UngroupInvalidGroupMenuHeader
        {
            get
            {
                var groups = GetUngroupableInvalidGroupEntries();
                if (groups.Count > 1)
                    return $"批量解散选中异常编组 (共 {groups.Count} 个)";
                if (groups.Count == 1 && !string.IsNullOrWhiteSpace(groups[0].GroupName))
                    return $"解散异常编组 [{groups[0].GroupName}]";
                return "解散异常编组";
            }
        }

        public System.Windows.Visibility GroupFixSeparatorVisibility =>
            (CanBindSelectedGroup() ||
             SubmenuBlockBindVisibility == System.Windows.Visibility.Visible ||
             CanPickBlockAttrToBind() ||
             CanBindOrphanBlockToNearestPipe() ||
             CanPickPipeForOrphanBlock() ||
             CanEraseOrphanBlockAttrs() ||
             CanUngroupInvalidGroups())
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        /// <summary>
        /// 右键菜单“撤销”项的动态标题（显示下一步即将撤销的具体动作描述）。
        /// </summary>
        public string UndoMenuHeader =>
            CanUndo && !string.IsNullOrWhiteSpace(NextUndoDisplayDescription)
                ? $"撤销：{NextUndoDisplayDescription}"
                : "撤销操作";

        /// <summary>
        /// 右键菜单“重做”项的动态标题（显示下一步即将重做的具体动作描述）。
        /// </summary>
        public string RedoMenuHeader =>
            CanRedo && !string.IsNullOrWhiteSpace(NextRedoDisplayDescription)
                ? $"重做：{NextRedoDisplayDescription}"
                : "重做操作";

        /// <summary>
        /// 顶部工具栏“撤销”按钮的双层卡片悬停提示文本。
        /// </summary>
        public string UndoToolTipText =>
            CanUndo
                ? $"撤销操作 (Ctrl+Z)\n下一步撤销：{NextUndoDisplayDescription}"
                : "撤销操作 (Ctrl+Z)\n当前没有可撤销的操作";

        /// <summary>
        /// 顶部工具栏“重做”按钮的双层卡片悬停提示文本。
        /// </summary>
        public string RedoToolTipText =>
            CanRedo
                ? $"重做操作 (Ctrl+Y)\n下一步重做：{NextRedoDisplayDescription}"
                : "重做操作 (Ctrl+Y)\n当前没有可重做的操作";

        /// <summary>
        /// 判断当前上下文（左侧选中树节点 + 当前右键目标行集合）是否应显示“标记为指定核查状态”菜单项：
        /// 1. 若当前左侧树节点正处于该状态的专属子节点（如在“待复核”节点下），则隐藏该当前状态项，仅显示可切换的其他状态；
        /// 2. 若当前右键目标行集合为空，则隐藏；
        /// 3. 仅当目标行集合中至少存在一条记录的当前状态不等于 targetStatus（即确实可切换到 targetStatus）时才显示。
        /// </summary>
        public bool CanMarkStatus(IssueReviewStatus targetStatus)
        {
            if (_selectedTreeNode != null &&
                _selectedTreeNode.FilterKind == TreeFilterKind.RuleStatus &&
                _selectedTreeNode.StatusFilter.HasValue &&
                _selectedTreeNode.StatusFilter.Value == targetStatus)
            {
                return false;
            }

            var targetRows = GetActionTargetRows();
            if (targetRows.Count == 0)
                return false;

            return targetRows.Any(r => (r?.SourceIssue?.Status ?? IssueReviewStatus.Pending) != targetStatus);
        }

        public System.Windows.Visibility EditInAttributePaletteVisibility =>
            CanEditSelectedInAttributePalette() ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        private bool CanEditSelectedInAttributePalette()
        {
            var rows = GetActionTargetRows();
            if (rows.Count != 1)
                return false;

            var row = rows[0];
            return row?.SourceIssue != null &&
                   !string.IsNullOrWhiteSpace(row.SourceIssue.TargetHandle) &&
                   string.Equals(row.DataSourceName, "新版数据", StringComparison.OrdinalIgnoreCase);
        }

        private void ExecuteTogglePipeAttributePalette()
        {
            if (ConfigManager.IsHeadlessOrSuppressedUi)
                return;

            PipeAttributePaletteManager.Instance.ToggleForActiveDocument();
            StatusText = PipeAttributePaletteManager.Instance.IsVisible
                ? "已打开侧边管线属性编辑面板（PIPEATTR）"
                : "已隐藏侧边管线属性编辑面板";
        }

        private void ExecuteEditSelectedInAttributePalette()
        {
            if (ConfigManager.IsHeadlessOrSuppressedUi)
                return;

            var rows = GetActionTargetRows();
            if (rows.Count != 1)
                return;

            string handle = rows[0]?.SourceIssue?.TargetHandle;
            if (string.IsNullOrWhiteSpace(handle))
                return;

            PipeAttributePaletteManager.Instance.ShowAndSelectPipe(handle);
            StatusText = $"已在侧边属性面板定位管线 [{handle}]";
        }

        public System.Windows.Visibility MarkPendingMenuVisibility =>
            CanMarkStatus(IssueReviewStatus.Pending) ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public System.Windows.Visibility MarkToRecheckMenuVisibility =>
            CanMarkStatus(IssueReviewStatus.ToRecheck) ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public System.Windows.Visibility MarkIgnoredMenuVisibility =>
            CanMarkStatus(IssueReviewStatus.Ignored) ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public System.Windows.Visibility MarkResolvedMenuVisibility =>
            CanMarkStatus(IssueReviewStatus.Resolved) ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public System.Windows.Visibility StatusMarkSeparatorVisibility =>
            (CanMarkStatus(IssueReviewStatus.Pending) ||
             CanMarkStatus(IssueReviewStatus.ToRecheck) ||
             CanMarkStatus(IssueReviewStatus.Ignored) ||
             CanMarkStatus(IssueReviewStatus.Resolved))
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public string RowCountText
        {
            get
            {
                int totalCount = Rows.Count;
                int resolvedCount = Rows.Count(r => r.SourceIssue?.Status == IssueReviewStatus.Resolved);
                if (_rowsView == null)
                    return $"记录数：{totalCount}（已修复：{resolvedCount}）";

                int visibleCount = _rowsView.Cast<object>().Count();
                return $"显示：{visibleCount} / 总计：{totalCount}（已修复：{resolvedCount}）";
            }
        }

        /// <summary>
        /// 仿 ArcGIS 10.5 属性表底部选中计数摘要文本（如“已选中 3 / 显示 317 行（共 317 行）”，Stage 7 Commit 7.5）。
        /// </summary>
        public string SelectionRecordSummaryText
        {
            get
            {
                int totalCount = Rows.Count;
                int visibleCount = _rowsView != null ? _rowsView.Cast<object>().Count() : totalCount;
                int selectedCount = _selectedRows.Count > 0
                    ? _selectedRows.Count(r => FilterRow(r))
                    : (_isShowSelectedOnly
                        ? _selectedFilterSnapshot.Count(r => FilterRow(r))
                        : (SelectedRow != null && FilterRow(SelectedRow) ? 1 : 0));
                return $"已选中 {selectedCount} / 显示 {visibleCount} 行（共 {totalCount} 行）";
            }
        }

        /// <summary>
        /// 集合视图单行过滤谓词（Commit 5.2 & Stage 7 Commit 7.5）：
        /// 结合左侧“核查类型 -> 核查状态 / 底部管线图层”导航树选中节点、顶部搜索框关键字以及底部“显示所有行 / 仅显示选中行”模式进行内存级过滤。
        /// </summary>
        private bool FilterRow(object obj)
        {
            PipeRowVm row = obj as PipeRowVm;
            if (row == null) return false;

            if (!FilterRowByTreeAndKeyword(row))
                return false;

            // 3. 仿 ArcGIS 10.5 属性表“仅显示选中行”模式过滤（Stage 7 Commit 7.5）
            if (_isShowSelectedOnly && !_selectedFilterSnapshot.Contains(row))
                return false;

            return true;
        }

        /// <summary>
        /// 仅按左侧导航树节点与顶部关键字过滤（不含底部“仅显示选中行”筛选，供图面新选择集探测使用）。
        /// </summary>
        private bool FilterRowByTreeAndKeyword(PipeRowVm row)
        {
            if (row == null) return false;
            return FilterRowByTreeNode(row, _selectedTreeNode, _selectedLayerFilter) && FilterRowByKeyword(row);
        }

        private static bool FilterRowByTreeNode(PipeRowVm row, TreeNodeVm selectedNode, string fallbackLayerFilter = "全部图层")
        {
            if (row == null) return false;

            IssueReviewStatus rowStatus = row.SourceIssue?.Status ?? IssueReviewStatus.Pending;

            if (selectedNode != null)
            {
                switch (selectedNode.FilterKind)
                {
                    case TreeFilterKind.RuleCategory:
                        // 点击一级【核查类型】节点时：展示该核查类型下所有未归档的活动记录（Status != Resolved）
                        if (!string.Equals(row.RuleName, selectedNode.RuleNameFilter, StringComparison.OrdinalIgnoreCase))
                            return false;
                        if (rowStatus == IssueReviewStatus.Resolved)
                            return false;
                        break;

                    case TreeFilterKind.RuleStatus:
                        // 点击二级【核查状态】节点（如“待核查”或“已修复”）时：按核查类型 + 具体状态精准匹配
                        if (!string.Equals(row.RuleName, selectedNode.RuleNameFilter, StringComparison.OrdinalIgnoreCase))
                            return false;
                        if (selectedNode.StatusFilter.HasValue && rowStatus != selectedNode.StatusFilter.Value)
                            return false;
                        break;

                    case TreeFilterKind.LayerRoot:
                        // 点击底部【图层】根节点时：展示所有未归档的活动记录
                        if (rowStatus == IssueReviewStatus.Resolved)
                            return false;
                        break;

                    case TreeFilterKind.DataSourceCategory:
                        // 点击【数据源】二级节点（如“新版数据”/“上版数据”/“勘测数据”）时：按数据文件来源精准筛选
                        if (!string.Equals(row.DataSourceName, selectedNode.DataSourceFilter, StringComparison.OrdinalIgnoreCase))
                            return false;
                        break;

                    case TreeFilterKind.LayerItem:
                        // 点击具体图层子节点时：同时匹配所属数据源与图层名称，彻底隔离新版/上版同名图层
                        if (!string.IsNullOrWhiteSpace(selectedNode.DataSourceFilter) &&
                            !string.Equals(row.DataSourceName, selectedNode.DataSourceFilter, StringComparison.OrdinalIgnoreCase))
                            return false;
                        if (!string.Equals(row.Type, selectedNode.LayerFilter, StringComparison.OrdinalIgnoreCase))
                            return false;
                        break;

                    case TreeFilterKind.AllSummary:
                    default:
                        break;
                }
            }
            else
            {
                // 未选中任何树节点时，默认隐藏已修复项，仅展示待处理/活动项
                if (rowStatus == IssueReviewStatus.Resolved)
                    return false;

                if (!string.IsNullOrWhiteSpace(fallbackLayerFilter) &&
                    !string.Equals(fallbackLayerFilter, "全部图层", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.Equals(row.Type, fallbackLayerFilter, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
            }

            return true;
        }

        private bool FilterRowByKeyword(PipeRowVm row)
        {
            if (row == null) return false;

            if (_compiledSearchQuery != null && _compiledSearchQuery.HasActiveClauses)
            {
                return _compiledSearchQuery.IsMatch(row);
            }

            return true;
        }

        private bool _isPendingFilterIdleRefresh;

        /// <summary>
        /// 触发内存视图过滤刷新，清理已被隐藏行的选中残留，并同步底部状态栏记录数与连续行号。
        /// 在 _rowsView.Refresh() 期间开启 _isSyncingSelection 保护，并从跨节点持久选择集快照 _selectedFilterSnapshot 恢复所有当前可见的选中行（Stage 7 Commit 7.6）。
        /// </summary>
        public void RefreshFilter()
        {
            _pendingFilterSelectionGuard = true;
            InvalidateActionTargetsCache();
            bool prevSyncing = _isSyncingSelection;
            _isSyncingSelection = true;
            try
            {
                if (_grid != null)
                {
                    if (_grid.SelectionUnit != DataGridSelectionUnit.FullRow && _grid.SelectedCells != null)
                    {
                        _grid.SelectedCells.Clear();
                    }
                    _grid.SelectedItems.Clear();
                }

                _rowsView?.Refresh();

                if (ContextTargetRow != null && !FilterRow(ContextTargetRow))
                {
                    ContextTargetRow = null;
                }
                if (SelectedRow != null && !FilterRow(SelectedRow))
                {
                    SelectedRow = null;
                }

                var preservedSelection = Rows
                    .Where(r => r != null && _selectedFilterSnapshot.Contains(r) && FilterRow(r))
                    .Distinct()
                    .ToList();

                ApplyRowsToGridSelection(preservedSelection, scrollIntoView: false);
            }
            finally
            {
                _isSyncingSelection = prevSyncing;
            }

            if (_grid != null && !_isPendingFilterIdleRefresh)
            {
                _isPendingFilterIdleRefresh = true;
                // 异步刷新虚拟化可见行的连续行号（1, 2, 3...）并在布局稳定后二次加固选中容器状态（合并同一帧内多次触发）
                _grid.Dispatcher.BeginInvoke(new Action(() =>
                {
                    _isPendingFilterIdleRefresh = false;
                    if (_grid == null)
                        return;

                    bool prev = _isSyncingSelection;
                    _isSyncingSelection = true;
                    try
                    {
                        var expectedSelection = Rows
                            .Where(r => r != null && _selectedFilterSnapshot.Contains(r) && FilterRow(r))
                            .Distinct()
                            .ToList();

                        if (_grid.SelectedItems.Count != expectedSelection.Count)
                        {
                            _grid.SelectedItems.Clear();
                            foreach (PipeRowVm row in expectedSelection)
                            {
                                _grid.SelectedItems.Add(row);
                            }
                        }

                        for (int i = 0; i < _grid.Items.Count; i++)
                        {
                            if (_grid.ItemContainerGenerator.ContainerFromIndex(i) is DataGridRow rowContainer)
                            {
                                rowContainer.Header = (i + 1).ToString();
                                if (rowContainer.Item is PipeRowVm rowVm)
                                {
                                    bool shouldSelect = _selectedFilterSnapshot.Contains(rowVm);
                                    if (rowContainer.IsSelected != shouldSelect)
                                    {
                                        rowContainer.IsSelected = shouldSelect;
                                    }
                                }
                            }
                        }
                    }
                    finally
                    {
                        _isSyncingSelection = prev;
                    }
                }), System.Windows.Threading.DispatcherPriority.ContextIdle);
            }

            OnPropertyChanged(nameof(RowCountText));
            OnPropertyChanged(nameof(SelectionRecordSummaryText));
        }

        private void ToggleTree()
        {
            //IsTreeCollapsed = !IsTreeCollapsed;
        }

        // 【保留兼容】：从旧版 ProblemItem 字典更新 ViewModel
        public void UpdateFromData(Dictionary<ObjectId, ProblemItem> data)
        {
            if (data == null) return;

            var converted = new Dictionary<ObjectId, CheckIssueItem>();
            foreach (var kvp in data.Where(p => p.Value != null && !p.Value.PipeId.IsErased))
            {
                converted[kvp.Key] = CheckIssueItem.FromProblemItem(kvp.Value);
            }
            UpdateFromIssues(converted, isIncremental: false);
        }

        /// <summary>
        /// 使用统一核查问题模型（CheckIssueItem）更新列表，支持全量刷新、单行就地增量更新与已修复（Commit 5.2 & Stage 2 Commit 2.3）。
        /// 
        /// 设计说明：
        /// - 已修复（IssueReviewStatus.Resolved）的记录不再从 Rows 中物理删除，而是保留在集合中，
        ///   自动归档到对应核查类型的“已修复”节点下；仅当 CAD 图元被彻底 Erase 删除时才移除行。
        /// - Stage 2 Commit 2.3：底层改由 <see cref="UpdateFromIssueItems"/> 按唯一 IssueId 索引驱动，
        ///   支持同一根管线同时展示多条不同规则/不同折线段的问题，以及 TargetObjectId == ObjectId.Null 的缺失管段问题。
        /// </summary>
        public void UpdateFromIssues(Dictionary<ObjectId, CheckIssueItem> issues, bool isIncremental = false)
        {
            if (issues == null) return;

            var activeSession = DocumentSessionManager.GetActiveSession();
            if (!isIncremental && activeSession != null && activeSession.IssuesById.Count > issues.Count)
            {
                // 当会话中已通过 MergeRuleIssueItems 累积了多规则或同管线多子问题时，展示全部会话问题
                UpdateFromIssueItems(activeSession.GetAllIssueItems(), isIncremental: false);
                if (activeSession.ActiveRule != null)
                {
                    ActivateRuleInView(activeSession.ActiveRule.RuleId);
                }
                return;
            }

            int seq = 0;
            var itemList = new List<CheckIssueItem>(issues.Count);
            foreach (var kvp in issues)
            {
                if (kvp.Value == null) continue;
                if (kvp.Value.TargetObjectId.IsNull && !kvp.Key.IsNull)
                {
                    kvp.Value.TargetObjectId = kvp.Key;
                }
                DocumentCheckSession.EnsureIssueId(kvp.Value, kvp.Value.RuleId, seq++);
                itemList.Add(kvp.Value);
            }

            UpdateFromIssueItems(itemList, isIncremental);
            if (!isIncremental && activeSession?.ActiveRule != null)
            {
                ActivateRuleInView(activeSession.ActiveRule.RuleId);
            }
        }

        /// <summary>
        /// 按唯一 IssueId 列表更新核查表格（Stage 2 Commit 2.3，支持单管线多规则/多折线段并存及 ObjectId.Null 缺失管段问题）。
        /// </summary>
        public void UpdateFromIssueItems(IEnumerable<CheckIssueItem> issueItems, bool isIncremental = false)
        {
            if (issueItems == null) return;

            var incomingList = issueItems.Where(x => x != null).ToList();

            if (!isIncremental)
            {
                var prevSelectedIssueIds = new HashSet<string>(
                    _selectedFilterSnapshot
                        .Select(r => r?.SourceIssue?.IssueId)
                        .Where(id => !string.IsNullOrWhiteSpace(id)),
                    StringComparer.OrdinalIgnoreCase);

                _selectedFilterSnapshot.Clear();
                _selectedRows.Clear();
                _selectedRow = null;
                ContextTargetRow = null;
                _currentIssues.Clear();
                Rows.Clear();
                _objectIdToRowMap.Clear();
                _issueIdToRowMap.Clear();
                _objectIdToRowsMap.Clear();

                int seq = 0;
                foreach (CheckIssueItem issue in incomingList)
                {
                    if (!issue.TargetObjectId.IsNull &&
                        issue.TargetObjectId.IsErased &&
                        issue.Status != IssueReviewStatus.Resolved)
                        continue;

                    string issueId = DocumentCheckSession.EnsureIssueId(issue, issue.RuleId, seq++);
                    if (_issueIdToRowMap.TryGetValue(issueId, out PipeRowVm duplicateRow))
                    {
                        UnindexRowObjectIds(duplicateRow);
                        duplicateRow.ApplyFromIssue(issue);
                        IndexRowObjectIds(duplicateRow);
                        if (prevSelectedIssueIds.Contains(issueId))
                        {
                            _selectedFilterSnapshot.Add(duplicateRow);
                        }
                        continue;
                    }

                    var rowVm = new PipeRowVm(issue);
                    Rows.Add(rowVm);
                    _issueIdToRowMap[issueId] = rowVm;

                    if (!issue.TargetObjectId.IsNull)
                    {
                        _currentIssues[issue.TargetObjectId] = issue;
                    }
                    IndexRowObjectIds(rowVm);

                    if (prevSelectedIssueIds.Contains(issueId))
                    {
                        _selectedFilterSnapshot.Add(rowVm);
                    }
                }

                RebuildNavigationTreeNodes();
            }
            else
            {
                bool hasNewRuleOrLayer = false;
                int seq = 0;
                foreach (CheckIssueItem issue in incomingList)
                {
                    ObjectId targetId = issue.TargetObjectId;
                    string issueId = DocumentCheckSession.EnsureIssueId(issue, issue.RuleId, seq++);
                    bool isErased = !targetId.IsNull && targetId.IsErased;

                    if (!targetId.IsNull)
                    {
                        _currentIssues[targetId] = issue;
                    }

                    if (_issueIdToRowMap.TryGetValue(issueId, out PipeRowVm existingByIssueId))
                    {
                        if (isErased)
                        {
                            RemoveRowInternal(existingByIssueId, issueId, targetId);
                        }
                        else
                        {
                            UnindexRowObjectIds(existingByIssueId);
                            existingByIssueId.ApplyFromIssue(issue);
                            IndexRowObjectIds(existingByIssueId);
                        }
                    }
                    else if (!targetId.IsNull &&
                             _objectIdToRowMap.TryGetValue(targetId, out PipeRowVm existingByOid) &&
                             string.Equals(existingByOid.SourceIssue?.RuleId, issue.RuleId, StringComparison.OrdinalIgnoreCase))
                    {
                        if (isErased)
                        {
                            RemoveRowInternal(existingByOid, existingByOid.SourceIssue?.IssueId, targetId);
                        }
                        else
                        {
                            UnindexRowObjectIds(existingByOid);
                            existingByOid.ApplyFromIssue(issue);
                            _issueIdToRowMap[issueId] = existingByOid;
                            IndexRowObjectIds(existingByOid);
                        }
                    }
                    else if (!isErased)
                    {
                        var newRow = new PipeRowVm(issue);
                        Rows.Add(newRow);
                        _issueIdToRowMap[issueId] = newRow;
                        IndexRowObjectIds(newRow);
                        hasNewRuleOrLayer = true;
                    }
                }

                if (hasNewRuleOrLayer || TreeNodes.Count == 0)
                {
                    RebuildNavigationTreeNodes();
                }
                else
                {
                    UpdateTreeCounts();
                }
            }

            var activeSession = DocumentSessionManager.GetActiveSession();
            if (activeSession != null)
            {
                foreach (var kvp in _currentIssues)
                {
                    activeSession.CurrentIssues[kvp.Key] = kvp.Value;
                }
                foreach (var kvp in _issueIdToRowMap)
                {
                    if (kvp.Value?.SourceIssue != null)
                    {
                        activeSession.IssuesById[kvp.Key] = kvp.Value.SourceIssue;
                    }
                }
            }

            EnsureUndoRedoManagerSubscribed(ActiveUndoRedoManager);
            RefreshFilter();
            RefreshDataSourceSummaryText();
            NotifyUndoRedoStateChanged();
            StatusText = $"已更新 {Rows.Count} 条核查记录";
        }

        /// <summary>
        /// 将顶部工具栏单项核查下拉框及左侧导航树选中节点同步切换至指定规则（支持按 RuleId、CommandName 或中文规则名匹配）。
        /// </summary>
        public void ActivateRuleInView(string ruleIdOrName)
        {
            if (string.IsNullOrWhiteSpace(ruleIdOrName))
                return;

            var matchedOption = AvailableSingleRules.FirstOrDefault(opt =>
                string.Equals(opt.RuleId, ruleIdOrName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(opt.CommandName, ruleIdOrName, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(opt.DisplayName) &&
                 opt.DisplayName.IndexOf(ruleIdOrName, StringComparison.OrdinalIgnoreCase) >= 0));

            if (matchedOption != null && !ReferenceEquals(_selectedSingleRule, matchedOption))
            {
                _selectedSingleRule = matchedOption;
                OnPropertyChanged(nameof(SelectedSingleRule));
                OnPropertyChanged(nameof(SingleRuleToolTipText));
            }

            string targetRuleName = ResolveRuleDisplayName(ruleIdOrName);
            TreeNodeVm ruleNode = TreeNodes.FirstOrDefault(n =>
                n.FilterKind == TreeFilterKind.RuleCategory &&
                (string.Equals(n.RuleNameFilter, targetRuleName, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(n.RuleNameFilter, ruleIdOrName, StringComparison.OrdinalIgnoreCase) ||
                 (string.Equals(ruleIdOrName, PlanDataCheckService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) &&
                  string.Equals(n.RuleNameFilter, PlanDataCheckService.DefaultRuleName, StringComparison.OrdinalIgnoreCase))));

            if (ruleNode != null)
            {
                SetSelectedTreeNodeInternal(ruleNode, isUserInitiated: false);
            }
        }

        private static string ResolveRuleDisplayName(string ruleIdOrName)
        {
            if (string.IsNullOrWhiteSpace(ruleIdOrName))
                return string.Empty;

            if (string.Equals(ruleIdOrName, PlanDataCheckService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ruleIdOrName, PlanDataCheckService.DefaultRuleName, StringComparison.OrdinalIgnoreCase))
                return PlanDataCheckService.DefaultRuleName;
            if (string.Equals(ruleIdOrName, MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
                return MatchGroupService.DefaultRuleName;
            if (string.Equals(ruleIdOrName, CheckPipelineCoordinator.FlowArrowRuleId, StringComparison.OrdinalIgnoreCase))
                return "流向箭头核查";
            if (string.Equals(ruleIdOrName, MatchPipeService.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
                return MatchPipeService.DefaultRuleName;
            if (string.Equals(ruleIdOrName, CompareSegmentService.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
                return CompareSegmentService.DefaultRuleName;
            if (string.Equals(ruleIdOrName, MaintainPipeService.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
                return MaintainPipeService.DefaultRuleName;

            return ruleIdOrName;
        }

        /// <summary>
        /// 当多文档（MDI）切换活动文档时，清空上一文档残留的选择快照并恢复当前文档的核查列表、活动规则与 Undo/Redo 状态。
        /// </summary>
        public void OnActiveDocumentSwitched(Autodesk.AutoCAD.ApplicationServices.Document newDoc)
        {
            if (newDoc?.Database == null)
                return;

            SwitchActiveDatabase(newDoc.Database);
        }

        /// <summary>
        /// 遵循 AutoCAD 官方 .NET 开发规范：当从无模式面板（ApplicationContext）触发重型全量核查、
        /// 刷新重算或交互式图面拾取操作时，通过 DocumentManager.ExecuteInCommandContextAsync 切入标准命令上下文执行；
        /// 在自动化测试环境或已处于命令上下文中时直接同步执行。
        /// </summary>
        private static void RunInCadCommandContext(Action action)
        {
            if (action == null)
                return;

            if (ConfigManager.IsHeadlessOrSuppressedUi)
            {
                action();
                return;
            }

            var dm = AcadApp.DocumentManager;
            if (dm == null || !dm.IsApplicationContext)
            {
                action();
                return;
            }

            var activeDoc = dm.MdiActiveDocument;
            if (activeDoc == null || activeDoc.IsDisposed)
                return;

            // 从无模式 WPF PaletteSet 触发命令上下文前，必须将焦点交还 AutoCAD 绘图区，
            // 防止 ExecuteInCommandContextAsync 排队后因主窗体未获焦点而挂起不执行（BUG-13）
            try
            {
                Autodesk.AutoCAD.Internal.Utils.SetFocusToDwgView();
            }
            catch
            {
                try { AcadApp.MainWindow?.Focus(); } catch { }
            }

            dm.ExecuteInCommandContextAsync(_ =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    NLog.LogManager.GetCurrentClassLogger().Error(ex, "ExecuteInCommandContextAsync 执行面板任务失败");
                }
                return Task.CompletedTask;
            }, null);
        }

        private void SaveCurrentUiStateToSession(AcadDb.Database db)
        {
            if (db == null || db.IsDisposed)
                return;

            var session = DocumentSessionManager.TryGetSession(db);
            if (session == null)
                return;

            session.HasSavedUiState = true;
            session.LastShowSelectedOnly = _isShowSelectedOnly;

            if (_selectedTreeNode != null)
            {
                session.LastSelectedTreeFilterKind = (int)_selectedTreeNode.FilterKind;
                session.LastSelectedTreeRuleName = _selectedTreeNode.RuleNameFilter;
                session.LastSelectedTreeStatus = _selectedTreeNode.StatusFilter;
                session.LastSelectedTreeDataSource = _selectedTreeNode.DataSourceFilter;
                session.LastSelectedTreeLayer = _selectedTreeNode.LayerFilter;
            }
            else
            {
                session.LastSelectedTreeFilterKind = null;
                session.LastSelectedTreeRuleName = null;
                session.LastSelectedTreeStatus = null;
                session.LastSelectedTreeDataSource = null;
                session.LastSelectedTreeLayer = null;
            }

            session.LastSelectedIssueIds.Clear();
            var rowsToSave = _selectedRows.Count > 0
                ? _selectedRows
                : (_selectedRow != null ? new List<PipeRowVm> { _selectedRow } : new List<PipeRowVm>());
            foreach (PipeRowVm row in rowsToSave)
            {
                string issueId = row?.SourceIssue?.IssueId;
                if (!string.IsNullOrWhiteSpace(issueId) &&
                    !session.LastSelectedIssueIds.Contains(issueId, StringComparer.OrdinalIgnoreCase))
                {
                    session.LastSelectedIssueIds.Add(issueId);
                }
            }

            session.LastPrimarySelectedIssueId = _selectedRow?.SourceIssue?.IssueId;
        }

        private TreeNodeVm FindMatchingTreeNode(
            IEnumerable<TreeNodeVm> nodes,
            TreeFilterKind filterKind,
            string ruleName,
            IssueReviewStatus? status,
            string dataSource,
            string layer)
        {
            if (nodes == null) return null;

            foreach (TreeNodeVm node in nodes)
            {
                if (node == null) continue;

                bool match = node.FilterKind == filterKind &&
                             string.Equals(node.RuleNameFilter ?? string.Empty, ruleName ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
                             node.StatusFilter == status &&
                             string.Equals(node.DataSourceFilter ?? string.Empty, dataSource ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(node.LayerFilter ?? string.Empty, layer ?? string.Empty, StringComparison.OrdinalIgnoreCase);

                if (match)
                    return node;

                if (node.Children != null && node.Children.Count > 0)
                {
                    TreeNodeVm childMatch = FindMatchingTreeNode(node.Children, filterKind, ruleName, status, dataSource, layer);
                    if (childMatch != null)
                    {
                        node.IsExpanded = true;
                        return childMatch;
                    }
                }
            }

            return null;
        }

        private void SchedulePostDocumentSwitchIdle(AcadDb.Database targetDb)
        {
            if (targetDb == null || targetDb.IsDisposed || ConfigManager.IsHeadlessOrSuppressedUi)
                return;

            _pendingPostSwitchDb = targetDb;
            if (!_isPostSwitchIdleHooked)
            {
                _isPostSwitchIdleHooked = true;
                try
                {
                    AcadApp.Idle += OnIdlePostDocumentSwitch;
                }
                catch
                {
                    _isPostSwitchIdleHooked = false;
                }
            }
        }

        private void OnIdlePostDocumentSwitch(object sender, EventArgs e)
        {
            if (_isPostSwitchIdleHooked)
            {
                _isPostSwitchIdleHooked = false;
                try { AcadApp.Idle -= OnIdlePostDocumentSwitch; } catch { }
            }

            AcadDb.Database dbToSync = _pendingPostSwitchDb;
            _pendingPostSwitchDb = null;

            if (dbToSync == null || dbToSync.IsDisposed)
                return;

            try
            {
                var activeDoc = AcadApp.DocumentManager?.MdiActiveDocument;
                if (activeDoc == null || activeDoc.IsDisposed || activeDoc.Database == null || activeDoc.Database.IsDisposed)
                    return;

                if (!WorkbenchXrefManager.IsSameDatabase(activeDoc.Database, dbToSync) ||
                    !WorkbenchXrefManager.IsSameDatabase(_activeDatabase, dbToSync))
                    return;

                if (!string.IsNullOrEmpty(activeDoc.CommandInProgress))
                    return;

                var session = DocumentSessionManager.TryGetSession(dbToSync);

                List<string> autoReloadedXrefs = null;
                try
                {
                    autoReloadedXrefs = new WorkbenchXrefManager().ReloadModifiedReferenceXrefsIfNeeded(dbToSync, session?.DatasetContext);
                }
                catch { }

                if (autoReloadedXrefs != null && autoReloadedXrefs.Count > 0)
                {
                    RefreshDataSourceSummaryText(dbToSync);
                    StatusText = $"检测到外部参照已更新并自动重载：{string.Join("、", autoReloadedXrefs)}";
                }

                // 方案 A：切回原文档且恢复了原选中行时，在 Idle 空闲阶段无感重绘瞬态高亮与铭牌（绝不缩放改变用户视口）
                if (_selectedRows.Count > 0 || SelectedRow != null)
                {
                    ZoomToSelectedRow(isZoomTo: false);
                }
            }
            catch (Exception ex)
            {
                NLog.LogManager.GetCurrentClassLogger().Error(ex, "OnIdlePostDocumentSwitch 切图空闲恢复失败");
            }
        }

        /// <summary>
        /// 切换主核查窗口绑定的目标 CAD 数据库会话（供 MDI 文档切换及自动化多文档测试调用）。
        /// 遵循方案 A：切离前保存原文档面板选中树节点、选中行及筛选模式，切回时原样恢复并在 Application.Idle 空闲时无感重绘瞬态图形。
        /// </summary>
        public void SwitchActiveDatabase(AcadDb.Database targetDb)
        {
            if (_activeDatabase != null &&
                (targetDb == null || !WorkbenchXrefManager.IsSameDatabase(_activeDatabase, targetDb)))
            {
                SaveCurrentUiStateToSession(_activeDatabase);
            }

            _selectedFilterSnapshot.Clear();
            _selectedRows.Clear();
            _selectedRow = null;
            ContextTargetRow = null;

            if (_isShowSelectedOnly)
            {
                _isShowSelectedOnly = false;
                OnPropertyChanged(nameof(IsShowSelectedOnly));
                OnPropertyChanged(nameof(IsShowAllRows));
            }

            if (targetDb == null)
                return;

            _activeDatabase = targetDb;
            var session = DocumentSessionManager.GetOrCreateSession(targetDb);
            EnsureUndoRedoManagerSubscribed(session?.UndoRedoManager ?? _fallbackUndoRedoManager);

            bool hasExecutedRules = session != null &&
                                    ((session.ActiveRules != null && session.ActiveRules.Count > 0) ||
                                     session.ActiveRule != null ||
                                     session.IssuesById.Count > 0 ||
                                     session.CurrentIssues.Count > 0);

            if (session != null && session.IssuesById.Count > 0)
            {
                UpdateFromIssueItems(session.GetAllIssueItems(), isIncremental: false);
            }
            else if (session != null && session.CurrentIssues.Count > 0)
            {
                UpdateFromIssues(session.CurrentIssues, isIncremental: false);
            }
            else
            {
                UpdateFromIssueItems(Array.Empty<CheckIssueItem>(), isIncremental: false);
            }

            bool restoredTreeNode = false;
            if (session != null && session.HasSavedUiState)
            {
                if (session.LastSelectedTreeFilterKind.HasValue)
                {
                    TreeNodeVm matchedNode = FindMatchingTreeNode(
                        TreeNodes,
                        (TreeFilterKind)session.LastSelectedTreeFilterKind.Value,
                        session.LastSelectedTreeRuleName,
                        session.LastSelectedTreeStatus,
                        session.LastSelectedTreeDataSource,
                        session.LastSelectedTreeLayer);
                    if (matchedNode != null)
                    {
                        SelectedTreeNode = matchedNode;
                        restoredTreeNode = true;
                    }
                }

                if (session.LastSelectedIssueIds.Count > 0)
                {
                    var restoredRows = new List<PipeRowVm>();
                    foreach (string issueId in session.LastSelectedIssueIds)
                    {
                        if (!string.IsNullOrWhiteSpace(issueId) &&
                            _issueIdToRowMap.TryGetValue(issueId, out PipeRowVm row) &&
                            row != null)
                        {
                            restoredRows.Add(row);
                        }
                    }

                    if (restoredRows.Count > 0)
                    {
                        SetSelectedRows(restoredRows, syncCadSelection: false);
                        if (!string.IsNullOrWhiteSpace(session.LastPrimarySelectedIssueId) &&
                            _issueIdToRowMap.TryGetValue(session.LastPrimarySelectedIssueId, out PipeRowVm primaryRow) &&
                            primaryRow != null &&
                            FilterRow(primaryRow))
                        {
                            SelectedRow = primaryRow;
                        }
                    }
                }

                if (session.LastShowSelectedOnly && _selectedRows.Count > 0)
                {
                    SetShowSelectedOnlyMode(true);
                }
            }

            if (!restoredTreeNode && session?.ActiveRule != null)
            {
                ActivateRuleInView(session.ActiveRule.RuleId);
            }

            List<string> autoReloadedXrefs = null;
            if (ConfigManager.IsHeadlessOrSuppressedUi)
            {
                try
                {
                    autoReloadedXrefs = new WorkbenchXrefManager().ReloadModifiedReferenceXrefsIfNeeded(targetDb, session?.DatasetContext);
                }
                catch { }
            }
            else
            {
                // 真实 CAD 交互模式下，切图回调内仅做纯内存面板切换，将外部参照磁盘检查与瞬态重绘统一合并推迟至 Application.Idle
                SchedulePostDocumentSwitchIdle(targetDb);
            }

            RefreshDataSourceSummaryText(targetDb);
            NotifyUndoRedoStateChanged();

            if (autoReloadedXrefs != null && autoReloadedXrefs.Count > 0)
            {
                StatusText = $"检测到外部参照已更新并自动重载：{string.Join("、", autoReloadedXrefs)}";
            }
            else if (!hasExecutedRules)
            {
                StatusText = "当前文档尚未执行核查，请点击工具栏【一键基础核查】或【单项核查】";
            }
            else
            {
                StatusText = $"已切换至当前文档：共 {Rows.Count} 条核查记录";
            }
        }

        private void RemoveRowInternal(PipeRowVm row, string issueId, ObjectId targetId)
        {
            if (row == null) return;
            Rows.Remove(row);
            if (!string.IsNullOrWhiteSpace(issueId))
            {
                _issueIdToRowMap.Remove(issueId);
            }
            UnindexRowObjectIds(row, targetId);
        }

        /// <summary>
        /// 判断指定列表行是否为“孤立/多余属性块或文字标注”行（TargetObjectId 本身为属性块/文字，RelatedObjectIds 为参考邻近管线）。
        /// </summary>
        private static bool IsOrphanAttachmentRow(PipeRowVm row)
        {
            if (row?.SourceIssue == null) return false;
            if (row.SourceIssue.RulePayload is PipeAttachmentMatchItem matchPayload)
            {
                return matchPayload.Status == SpatialMatchStatus.OrphanAttachment;
            }
            return !string.IsNullOrWhiteSpace(row.SourceIssue.IssueId) &&
                   row.SourceIssue.IssueId.IndexOf(":ATT_", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// 判断指定列表行是否为“未配对管线（含多段共标）”行（其 RelatedObjectIds 指向邻居管线已占用的标注，不作为本管线的专属配对标注）。
        /// </summary>
        private static bool IsUnmatchedPipeRow(PipeRowVm row)
        {
            if (row?.SourceIssue == null) return false;
            if (row.SourceIssue.RulePayload is PipeAttachmentMatchItem matchPayload)
            {
                return matchPayload.Status == SpatialMatchStatus.NoMatchPipe;
            }
            return false;
        }

        /// <summary>
        /// 提取管线行所拥有的配对附属要素（属性块、文字标注、流向箭头）ObjectId 集合（Stage 7 Commit 7.6）：
        /// - 孤立属性块行（OrphanAttachment）与缺标/多段共标管线行（NoMatchPipe）不拥有专属配对属性块；
        /// - includeConflictCandidates 为 false 时仅返回 1:1 唯一配对/主配对要素；为 true 时包含一对多歧义候选要素。
        /// </summary>
        private static HashSet<ObjectId> GetRowPairedAttachmentIds(PipeRowVm row, bool includeConflictCandidates = true)
        {
            var result = new HashSet<ObjectId>();
            if (row?.SourceIssue == null || IsOrphanAttachmentRow(row) || IsUnmatchedPipeRow(row))
                return result;

            CheckIssueItem issue = row.SourceIssue;
            if (issue.RulePayload is PipeAttachmentMatchItem matchPayload)
            {
                if (matchPayload.MatchedAttachment != null && !matchPayload.MatchedAttachment.AttachmentId.IsNull)
                {
                    if (matchPayload.Status == SpatialMatchStatus.UniqueMatch ||
                        matchPayload.Status == SpatialMatchStatus.InvalidGroupStructure ||
                        includeConflictCandidates)
                    {
                        result.Add(matchPayload.MatchedAttachment.AttachmentId);
                    }
                }

                if (matchPayload.Status == SpatialMatchStatus.InvalidGroupStructure && issue.RelatedObjectIds != null)
                {
                    foreach (ObjectId relId in issue.RelatedObjectIds)
                    {
                        if (!relId.IsNull && relId != matchPayload.GroupId)
                        {
                            result.Add(relId);
                        }
                    }
                }

                if (includeConflictCandidates &&
                    matchPayload.Status == SpatialMatchStatus.OneToManyConflict &&
                    matchPayload.PossibleMatches != null)
                {
                    foreach (MatchItem cand in matchPayload.PossibleMatches)
                    {
                        if (!cand.Id.IsNull)
                        {
                            result.Add(cand.Id);
                        }
                    }
                }

                return result;
            }

            if (issue.RelatedObjectIds != null)
            {
                foreach (ObjectId relId in issue.RelatedObjectIds)
                {
                    if (!relId.IsNull)
                    {
                        result.Add(relId);
                    }
                }
            }

            if (includeConflictCandidates && issue.PossibleMatches != null)
            {
                foreach (MatchItem match in issue.PossibleMatches)
                {
                    if (!match.Id.IsNull)
                    {
                        result.Add(match.Id);
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// 将问题行的主目标图元（TargetObjectId）及专属配对附属要素（属性块、文字标注、流向箭头）
        /// 注册到 _objectIdToRowsMap 反向索引字典中（Stage 7 Commit 7.4 & Commit 7.6）。
        /// 孤立属性块行的参考邻近管线、以及多段共标缺标管线借用的邻居属性块不注册为归属索引，防止跨组误连带选中。
        /// </summary>
        private void IndexRowObjectIds(PipeRowVm row)
        {
            if (row == null) return;

            ObjectId targetId = row.TargetObjectId;
            if (!targetId.IsNull)
            {
                _objectIdToRowMap[targetId] = row;
                AddRowToObjectIdMap(targetId, row);
            }

            foreach (ObjectId pairedAttId in GetRowPairedAttachmentIds(row, includeConflictCandidates: true))
            {
                if (pairedAttId.IsNull) continue;
                AddRowToObjectIdMap(pairedAttId, row);
                if (!_objectIdToRowMap.ContainsKey(pairedAttId))
                {
                    _objectIdToRowMap[pairedAttId] = row;
                }
            }
        }

        private void AddRowToObjectIdMap(ObjectId oid, PipeRowVm row)
        {
            if (oid.IsNull || row == null) return;
            if (!_objectIdToRowsMap.TryGetValue(oid, out List<PipeRowVm> rowList) || rowList == null)
            {
                rowList = new List<PipeRowVm>();
                _objectIdToRowsMap[oid] = rowList;
            }
            if (!rowList.Contains(row))
            {
                rowList.Add(row);
            }
        }

        private void UnindexRowObjectIds(PipeRowVm row, ObjectId explicitTargetId = default)
        {
            if (row == null) return;

            var candidateIds = new HashSet<ObjectId>();
            if (!explicitTargetId.IsNull)
                candidateIds.Add(explicitTargetId);
            if (!row.TargetObjectId.IsNull)
                candidateIds.Add(row.TargetObjectId);

            var issue = row.SourceIssue;
            if (issue != null)
            {
                if (issue.RelatedObjectIds != null)
                {
                    foreach (ObjectId relId in issue.RelatedObjectIds)
                    {
                        if (!relId.IsNull) candidateIds.Add(relId);
                    }
                }
                if (issue.PossibleMatches != null)
                {
                    foreach (var match in issue.PossibleMatches)
                    {
                        if (!match.Id.IsNull) candidateIds.Add(match.Id);
                    }
                }
            }

            foreach (ObjectId oid in candidateIds)
            {
                if (_objectIdToRowsMap.TryGetValue(oid, out List<PipeRowVm> list) && list != null)
                {
                    list.Remove(row);
                    if (list.Count == 0)
                    {
                        _objectIdToRowsMap.Remove(oid);
                        _objectIdToRowMap.Remove(oid);
                    }
                    else
                    {
                        _objectIdToRowMap[oid] = list[list.Count - 1];
                    }
                }
                else if (_objectIdToRowMap.TryGetValue(oid, out PipeRowVm mappedRow) && ReferenceEquals(mappedRow, row))
                {
                    _objectIdToRowMap.Remove(oid);
                }
            }
        }

        /// <summary>
        /// 根据 CAD 图面选中的 ObjectId 集合（可为管线、配对属性块、文字标注或流向箭头）反查匹配的列表行（Stage 7 Commit 7.4 & Commit 7.5）。
        /// </summary>
        public IReadOnlyList<PipeRowVm> FindRowsByObjectIds(
            IEnumerable<ObjectId> objectIds,
            bool applyFilter = true,
            bool ignoreSelectedOnlyFilter = false)
        {
            var matchedRows = new List<PipeRowVm>();
            if (objectIds == null) return matchedRows;

            bool IsRowAllowed(PipeRowVm r)
            {
                if (r == null) return false;
                if (!applyFilter) return true;
                return ignoreSelectedOnlyFilter ? FilterRowByTreeAndKeyword(r) : FilterRow(r);
            }

            foreach (ObjectId id in objectIds)
            {
                if (id.IsNull) continue;

                if (_objectIdToRowsMap.TryGetValue(id, out List<PipeRowVm> rowsForId) && rowsForId != null)
                {
                    foreach (PipeRowVm row in rowsForId)
                    {
                        if (IsRowAllowed(row) && !matchedRows.Contains(row))
                        {
                            matchedRows.Add(row);
                        }
                    }
                }
                else if (_objectIdToRowMap.TryGetValue(id, out PipeRowVm matchedRow))
                {
                    if (IsRowAllowed(matchedRow) && !matchedRows.Contains(matchedRow))
                    {
                        matchedRows.Add(matchedRow);
                    }
                }
            }

            return matchedRows;
        }

        /// <summary>
        /// 构建“构想 1”二级导航树（Commit 5.2）：
        /// - 一级主节点：各【核查类型】（如“流向箭头核查”、“管段匹配核查”）；
        /// - 二级子节点：5 个带彩色矢量圆点的【核查状态】（待核查、待复核、已修改、已忽略、已修复）；
        /// - 底部节点：【按管线图层辅助筛选】及其各图层子节点。
        /// </summary>
        private void RebuildNavigationTreeNodes()
        {
            string prevRule = _selectedTreeNode?.RuleNameFilter;
            IssueReviewStatus? prevStatus = _selectedTreeNode?.StatusFilter;
            TreeFilterKind? prevKind = _selectedTreeNode?.FilterKind;
            string prevDataSource = _selectedTreeNode?.DataSourceFilter;
            string prevLayer = _selectedTreeNode?.LayerFilter;

            TreeNodes.Clear();

            var distinctRules = Rows
                .Select(r => r.RuleName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var targetDb = _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            var session = targetDb != null ? DocumentSessionManager.GetOrCreateSession(targetDb) : null;
            if (session != null)
            {
                if (session.ActiveRules != null && session.ActiveRules.Count > 0)
                {
                    foreach (ICheckRule rule in session.ActiveRules.Values)
                    {
                        if (rule == null) continue;
                        string ruleDisplayName = ResolveRuleDisplayName(
                            !string.IsNullOrWhiteSpace(rule.RuleId) ? rule.RuleId : rule.RuleName);
                        if (!string.IsNullOrWhiteSpace(ruleDisplayName) &&
                            !distinctRules.Any(r => string.Equals(r, ruleDisplayName, StringComparison.OrdinalIgnoreCase)))
                        {
                            distinctRules.Add(ruleDisplayName);
                        }
                    }
                }
                else if (session.ActiveRule != null)
                {
                    string ruleDisplayName = ResolveRuleDisplayName(
                        !string.IsNullOrWhiteSpace(session.ActiveRule.RuleId) ? session.ActiveRule.RuleId : session.ActiveRule.RuleName);
                    if (!string.IsNullOrWhiteSpace(ruleDisplayName) &&
                        !distinctRules.Any(r => string.Equals(r, ruleDisplayName, StringComparison.OrdinalIgnoreCase)))
                    {
                        distinctRules.Add(ruleDisplayName);
                    }
                }
            }

            if (distinctRules.Count == 0)
            {
                var emptyPlaceholderNode = new TreeNodeVm("暂未执行核查")
                {
                    FilterKind = TreeFilterKind.AllSummary,
                    IsExpanded = false,
                    IsSelected = true
                };
                TreeNodes.Add(emptyPlaceholderNode);
                SelectedTreeNode = emptyPlaceholderNode;
                StatusText = "当前文档尚未执行核查，请点击工具栏【一键基础核查】或【单项核查】";
                return;
            }

            TreeNodeVm nodeToSelect = null;

            // 1. 构建每个【核查类型】一级节点及其 5 个【核查状态】二级子节点
            foreach (string ruleName in distinctRules)
            {
                var ruleNode = new TreeNodeVm(ruleName)
                {
                    FilterKind = TreeFilterKind.RuleCategory,
                    RuleNameFilter = ruleName,
                    IsExpanded = true
                };

                var statusDefinitions = new (string Label, IssueReviewStatus Status)[]
                {
                    ("待核查", IssueReviewStatus.Pending),
                    ("待复核", IssueReviewStatus.ToRecheck),
                    ("已忽略", IssueReviewStatus.Ignored),
                    ("已修复", IssueReviewStatus.Resolved)
                };

                foreach (var def in statusDefinitions)
                {
                    var statusNode = new TreeNodeVm(def.Label)
                    {
                        FilterKind = TreeFilterKind.RuleStatus,
                        RuleNameFilter = ruleName,
                        StatusFilter = def.Status,
                        StatusBrush = StatusColorPalette.GetBrush(def.Status)
                    };
                    ruleNode.Children.Add(statusNode);

                    if (prevKind == TreeFilterKind.RuleStatus &&
                        string.Equals(prevRule, ruleName, StringComparison.OrdinalIgnoreCase) &&
                        prevStatus == def.Status)
                    {
                        nodeToSelect = statusNode;
                    }
                }

                if (prevKind == TreeFilterKind.RuleCategory &&
                    string.Equals(prevRule, ruleName, StringComparison.OrdinalIgnoreCase))
                {
                    nodeToSelect = ruleNode;
                }

                // 默认选中第一个核查类型下的“待核查”节点（或该核查类型根节点）
                if (nodeToSelect == null)
                {
                    nodeToSelect = ruleNode;
                }

                TreeNodes.Add(ruleNode);
            }

            // 2. 构建底部【图层】节点（按“数据源 -> 图层”两级分组，支持按数据源整组筛选与同名图层隔离）
            var layerRoot = new TreeNodeVm("图层")
            {
                FilterKind = TreeFilterKind.LayerRoot,
                IsExpanded = false
            };

            var dataSourceGroups = Rows
                .Where(r => r != null && !string.IsNullOrWhiteSpace(r.Type))
                .GroupBy(
                    r => !string.IsNullOrWhiteSpace(r.DataSourceName) ? r.DataSourceName.Trim() : "新版数据",
                    StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => GetDataSourceSortOrder(g.Key))
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

            foreach (var dsGroup in dataSourceGroups)
            {
                string dsName = dsGroup.Key;
                var dsNode = new TreeNodeVm(dsName)
                {
                    FilterKind = TreeFilterKind.DataSourceCategory,
                    DataSourceFilter = dsName,
                    IsExpanded = true
                };

                var distinctLayers = dsGroup
                    .Select(r => r.Type)
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Distinct(StringComparer.OrdinalIgnoreCase);

                foreach (string layer in distinctLayers)
                {
                    var layerNode = new TreeNodeVm(layer)
                    {
                        FilterKind = TreeFilterKind.LayerItem,
                        DataSourceFilter = dsName,
                        LayerFilter = layer
                    };
                    dsNode.Children.Add(layerNode);

                    if (prevKind == TreeFilterKind.LayerItem &&
                        string.Equals(prevDataSource, dsName, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(prevLayer, layer, StringComparison.OrdinalIgnoreCase))
                    {
                        layerRoot.IsExpanded = true;
                        dsNode.IsExpanded = true;
                        nodeToSelect = layerNode;
                    }
                }

                if (prevKind == TreeFilterKind.DataSourceCategory &&
                    string.Equals(prevDataSource, dsName, StringComparison.OrdinalIgnoreCase))
                {
                    layerRoot.IsExpanded = true;
                    nodeToSelect = dsNode;
                }

                layerRoot.Children.Add(dsNode);
            }

            if (prevKind == TreeFilterKind.LayerRoot)
            {
                nodeToSelect = layerRoot;
            }

            TreeNodes.Add(layerRoot);

            UpdateTreeCounts();

            if (nodeToSelect != null)
            {
                nodeToSelect.IsSelected = true;
                SelectedTreeNode = nodeToSelect;
            }
        }

        /// <summary>
        /// 实时重算左侧导航树所有节点的数量角标（不销毁树节点，保持选中状态；搜索激活时同步显示 命中/总数、高亮命中节点与右侧命中单元格，并自动展开含命中的父节点）。
        /// </summary>
        public void UpdateTreeCounts()
        {
            bool hasActiveSearch = _compiledSearchQuery != null && _compiledSearchQuery.HasActiveClauses;
            List<PipeRowVm> matchedRows = hasActiveSearch ? new List<PipeRowVm>() : null;
            HashSet<string> matchedFieldKeys = hasActiveSearch
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : null;

            foreach (PipeRowVm row in Rows)
            {
                if (row == null)
                    continue;

                if (!hasActiveSearch)
                {
                    row.ClearSearchMatchedFields();
                }
                else
                {
                    matchedFieldKeys.Clear();
                    if (_compiledSearchQuery.IsMatch(row, matchedFieldKeys))
                    {
                        matchedRows.Add(row);
                        row.ApplySearchMatchedFields(matchedFieldKeys);
                    }
                    else
                    {
                        row.ClearSearchMatchedFields();
                    }
                }
            }

            foreach (TreeNodeVm topNode in TreeNodes)
            {
                if (topNode.FilterKind == TreeFilterKind.RuleCategory)
                {
                    string ruleName = topNode.RuleNameFilter;
                    var ruleRows = Rows
                        .Where(r => string.Equals(r.RuleName, ruleName, StringComparison.OrdinalIgnoreCase))
                        .ToList();

                    int totalRuleCount = ruleRows.Count;
                    if (!hasActiveSearch)
                    {
                        int activeRuleCount = ruleRows.Count(r => (r.SourceIssue?.Status ?? IssueReviewStatus.Pending) != IssueReviewStatus.Resolved);
                        topNode.CountText = $"({activeRuleCount}/{totalRuleCount})";
                        topNode.ApplySearchState(hasActiveSearch: false, matchedCount: 0);

                        foreach (TreeNodeVm statusChild in topNode.Children)
                        {
                            if (statusChild.FilterKind == TreeFilterKind.RuleStatus && statusChild.StatusFilter.HasValue)
                            {
                                int cnt = ruleRows.Count(r => (r.SourceIssue?.Status ?? IssueReviewStatus.Pending) == statusChild.StatusFilter.Value);
                                statusChild.CountText = $"({cnt})";
                                statusChild.ApplySearchState(hasActiveSearch: false, matchedCount: 0);
                            }
                        }
                    }
                    else
                    {
                        var matchedRuleRows = matchedRows
                            .Where(r => string.Equals(r.RuleName, ruleName, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        int matchedRuleCount = matchedRuleRows.Count;
                        topNode.CountText = $"({matchedRuleCount}/{totalRuleCount})";
                        topNode.ApplySearchState(hasActiveSearch: true, matchedCount: matchedRuleCount);
                        if (matchedRuleCount > 0)
                        {
                            topNode.IsExpanded = true;
                        }

                        foreach (TreeNodeVm statusChild in topNode.Children)
                        {
                            if (statusChild.FilterKind == TreeFilterKind.RuleStatus && statusChild.StatusFilter.HasValue)
                            {
                                int totalStatusCnt = ruleRows.Count(r => (r.SourceIssue?.Status ?? IssueReviewStatus.Pending) == statusChild.StatusFilter.Value);
                                int matchedStatusCnt = matchedRuleRows.Count(r => (r.SourceIssue?.Status ?? IssueReviewStatus.Pending) == statusChild.StatusFilter.Value);
                                statusChild.CountText = $"({matchedStatusCnt}/{totalStatusCnt})";
                                statusChild.ApplySearchState(hasActiveSearch: true, matchedCount: matchedStatusCnt);
                            }
                        }
                    }
                }
                else if (topNode.FilterKind == TreeFilterKind.LayerRoot)
                {
                    int totalLayerActive = Rows.Count(r => (r.SourceIssue?.Status ?? IssueReviewStatus.Pending) != IssueReviewStatus.Resolved);
                    if (!hasActiveSearch)
                    {
                        topNode.CountText = $"({totalLayerActive})";
                        topNode.ApplySearchState(hasActiveSearch: false, matchedCount: 0);

                        foreach (TreeNodeVm child in topNode.Children)
                        {
                            if (child.FilterKind == TreeFilterKind.DataSourceCategory)
                            {
                                var dsRows = Rows
                                    .Where(r => string.Equals(r.DataSourceName, child.DataSourceFilter, StringComparison.OrdinalIgnoreCase))
                                    .ToList();
                                child.CountText = $"({dsRows.Count})";
                                child.ApplySearchState(hasActiveSearch: false, matchedCount: 0);

                                foreach (TreeNodeVm layerChild in child.Children)
                                {
                                    if (layerChild.FilterKind == TreeFilterKind.LayerItem)
                                    {
                                        int cnt = dsRows.Count(r => string.Equals(r.Type, layerChild.LayerFilter, StringComparison.OrdinalIgnoreCase));
                                        layerChild.CountText = $"({cnt})";
                                        layerChild.ApplySearchState(hasActiveSearch: false, matchedCount: 0);
                                    }
                                }
                            }
                            else if (child.FilterKind == TreeFilterKind.LayerItem)
                            {
                                int cnt = Rows.Count(r => string.Equals(r.Type, child.LayerFilter, StringComparison.OrdinalIgnoreCase));
                                child.CountText = $"({cnt})";
                                child.ApplySearchState(hasActiveSearch: false, matchedCount: 0);
                            }
                        }
                    }
                    else
                    {
                        int matchedLayerActive = matchedRows.Count(r => (r.SourceIssue?.Status ?? IssueReviewStatus.Pending) != IssueReviewStatus.Resolved);
                        topNode.CountText = $"({matchedLayerActive}/{totalLayerActive})";
                        topNode.ApplySearchState(hasActiveSearch: true, matchedCount: matchedLayerActive);

                        foreach (TreeNodeVm child in topNode.Children)
                        {
                            if (child.FilterKind == TreeFilterKind.DataSourceCategory)
                            {
                                var dsRows = Rows
                                    .Where(r => string.Equals(r.DataSourceName, child.DataSourceFilter, StringComparison.OrdinalIgnoreCase))
                                    .ToList();
                                var matchedDsRows = matchedRows
                                    .Where(r => string.Equals(r.DataSourceName, child.DataSourceFilter, StringComparison.OrdinalIgnoreCase))
                                    .ToList();
                                child.CountText = $"({matchedDsRows.Count}/{dsRows.Count})";
                                child.ApplySearchState(hasActiveSearch: true, matchedCount: matchedDsRows.Count);
                                if (matchedDsRows.Count > 0 && topNode.IsExpanded)
                                {
                                    child.IsExpanded = true;
                                }

                                foreach (TreeNodeVm layerChild in child.Children)
                                {
                                    if (layerChild.FilterKind == TreeFilterKind.LayerItem)
                                    {
                                        int totalCnt = dsRows.Count(r => string.Equals(r.Type, layerChild.LayerFilter, StringComparison.OrdinalIgnoreCase));
                                        int matchedCnt = matchedDsRows.Count(r => string.Equals(r.Type, layerChild.LayerFilter, StringComparison.OrdinalIgnoreCase));
                                        layerChild.CountText = $"({matchedCnt}/{totalCnt})";
                                        layerChild.ApplySearchState(hasActiveSearch: true, matchedCount: matchedCnt);
                                    }
                                }
                            }
                            else if (child.FilterKind == TreeFilterKind.LayerItem)
                            {
                                int totalCnt = Rows.Count(r => string.Equals(r.Type, child.LayerFilter, StringComparison.OrdinalIgnoreCase));
                                int matchedCnt = matchedRows.Count(r => string.Equals(r.Type, child.LayerFilter, StringComparison.OrdinalIgnoreCase));
                                child.CountText = $"({matchedCnt}/{totalCnt})";
                                child.ApplySearchState(hasActiveSearch: true, matchedCount: matchedCnt);
                            }
                        }
                    }
                }
            }
        }

        private static int GetDataSourceSortOrder(string dataSourceName)
        {
            if (string.Equals(dataSourceName, "新版数据", StringComparison.OrdinalIgnoreCase)) return 0;
            if (string.Equals(dataSourceName, "上版数据", StringComparison.OrdinalIgnoreCase)) return 1;
            if (string.Equals(dataSourceName, "勘测数据", StringComparison.OrdinalIgnoreCase)) return 2;
            return 3;
        }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        protected bool Set<T>(ref T field, T value, [CallerMemberName] string name = null)
        {
            if (Equals(field, value)) return false;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            if (name == nameof(Rows))
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowCountText)));
            return true;
        }

        /// <summary>
        /// 人工判读状态修改（支持单条与多选批量标记，Commit 4.3 & Commit 5.5）：
        /// 通过 HybridUndoRedoManager 封装为可逆操作 ChangeIssueStatusOperation，
        /// 支持单行或多行就地刷新以及单步 Ctrl+Z / Ctrl+Y 撤销与重做。
        /// </summary>
        public void ChangeSelectedRowStatus(IssueReviewStatus newStatus)
        {
            var targetRows = GetActionTargetRows()
                .Where(r => r?.SourceIssue != null && r.SourceIssue.Status != newStatus)
                .ToList();
            if (targetRows.Count == 0) return;

            var batchItems = new List<(CheckIssueItem Before, CheckIssueItem After, Action<CheckIssueItem> ApplyAction)>(targetRows.Count);
            foreach (PipeRowVm row in targetRows)
            {
                PipeRowVm capturedRow = row;
                CheckIssueItem beforeSnapshot = capturedRow.SourceIssue.CloneSnapshot();
                CheckIssueItem afterSnapshot = capturedRow.SourceIssue.CloneSnapshot();
                afterSnapshot.Status = newStatus;
                batchItems.Add((beforeSnapshot, afterSnapshot, snapshot => ApplyIssueSnapshotToRow(capturedRow, snapshot, refreshTreeAndFilter: false)));
            }

            var op = new ChangeIssueStatusOperation(
                batchItems,
                description: null,
                onBatchCompleted: () =>
                {
                    UpdateTreeCounts();
                    RefreshFilter();
                    NotifyUndoRedoStateChanged();
                });

            DispatchUndoableOperation(ResolveEffectiveDatabase(), op, () =>
            {
                PipeRowVm firstLiveRow = ResolveLiveRow(targetRows[0], targetRows[0].SourceIssue) ?? targetRows[0];
                if (targetRows.Count == 1)
                {
                    StatusText = $"已将管线 [{firstLiveRow.Id}] 标记为：{firstLiveRow.Status}";
                }
                else
                {
                    StatusText = $"已批量将 {targetRows.Count} 条管线标记为：{firstLiveRow.Status}";
                }
            });
        }

        /// <summary>
        /// 筛选当前目标行集合中所有适用于“翻转管线流向”的记录：
        /// 仅正向白名单放行 CHKFLOW（FlowArrow）未归档（非 Resolved）且为方向相反冲突的记录，
        /// 严禁向 CHKFLOW 已修复回显行（如 25C）或 CHKQUAL（成果质量核验）等其他规则误露翻转菜单（BUG-21）。
        /// </summary>
        public IReadOnlyList<PipeRowVm> GetReversibleTargetRows()
        {
            var targets = GetActionTargetRows();
            if (_cachedReversibleTargetsVersion == _actionTargetsCacheVersion)
            {
                return _cachedReversibleTargetRows;
            }

            _cachedReversibleTargetRows = targets
                .Where(r => r?.SourceIssue != null &&
                            string.Equals(r.SourceIssue.RuleId, FlowArrowService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) &&
                            r.SourceIssue.Status != IssueReviewStatus.Resolved &&
                            (r.SourceIssue.Type == ProblemType.DirectionConflict ||
                             (r.SourceIssue.Type == ProblemType.OneToMany &&
                              (r.SourceIssue.Description == null || !r.SourceIssue.Description.Contains("多箭头方向冲突")))))
                .ToList();
            _cachedReversibleTargetsVersion = _actionTargetsCacheVersion;
            return _cachedReversibleTargetRows;
        }

        /// <summary>
        /// 判断当前选中行集合中是否存在适用“翻转管线流向”修复操作的记录。
        /// </summary>
        public bool CanReverseSelectedPipe()
        {
            return GetReversibleTargetRows().Count > 0;
        }

        public bool CanResolveSelectedFlowConflict()
        {
            return TryGetSingleFlowConflictArrows(out _, out _, out _);
        }

        private bool TryGetSingleFlowConflictArrows(out PipeRowVm targetRow, out MatchItem bestSameArrow, out MatchItem bestReverseArrow)
        {
            targetRow = null;
            bestSameArrow = null;
            bestReverseArrow = null;

            var targets = GetActionTargetRows();
            if (targets == null || targets.Count != 1)
                return false;

            PipeRowVm row = targets[0];
            var issue = row?.SourceIssue;
            if (issue == null || row.TargetObjectId.IsNull)
                return false;

            if (!string.IsNullOrWhiteSpace(issue.RuleId) &&
                !string.Equals(issue.RuleId, "FlowArrow", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (issue.Type != ProblemType.OneToMany || issue.PossibleMatches == null || issue.PossibleMatches.Count < 2)
                return false;

            bestSameArrow = issue.PossibleMatches
                .Where(m => m != null && !m.IsReverse && !m.Id.IsNull)
                .OrderBy(m => m.Dist)
                .FirstOrDefault();

            bestReverseArrow = issue.PossibleMatches
                .Where(m => m != null && m.IsReverse && !m.Id.IsNull)
                .OrderBy(m => m.Dist)
                .FirstOrDefault();

            if (bestSameArrow == null || bestReverseArrow == null)
                return false;

            targetRow = row;
            return true;
        }

        /// <summary>
        /// 筛选当前目标行集合中所有适用于“绑定图属 Group 与 XData”的记录（Stage 3 Commit 3.2）。
        /// </summary>
        public IReadOnlyList<PipeRowVm> GetBindableGroupTargetRows()
        {
            var targets = GetActionTargetRows();
            if (_cachedBindableTargetsVersion == _actionTargetsCacheVersion)
            {
                return _cachedBindableGroupTargetRows;
            }

            _cachedBindableGroupTargetRows = targets
                .Where(r => r?.SourceIssue != null &&
                            string.Equals(r.SourceIssue.RuleId, MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) &&
                            r.SourceIssue.Status != IssueReviewStatus.Resolved &&
                            !(r.SourceIssue.RulePayload is PipeAttachmentMatchItem pmText && pmText.IsPlanningTextMode) &&
                            !(r.SourceIssue.RulePayload is PipeAttachmentMatchItem pmGrp && pmGrp.Status == SpatialMatchStatus.InvalidGroupStructure) &&
                            !IsOrphanAttachmentRow(r) &&
                            !IsUnmatchedPipeRow(r) &&
                            (r.SourceIssue.Description == null || !r.SourceIssue.Description.Contains("管径冲突")) &&
                            !r.TargetObjectId.IsNull &&
                            r.SourceIssue.RelatedObjectIds != null &&
                            r.SourceIssue.RelatedObjectIds.Count > 0 &&
                            !r.SourceIssue.RelatedObjectIds[0].IsNull)
                .ToList();
            _cachedBindableTargetsVersion = _actionTargetsCacheVersion;
            return _cachedBindableGroupTargetRows;
        }

        /// <summary>
        /// 判断当前选中行集合中是否存在可绑定图属 Group 与 XData 的记录。
        /// </summary>
        public bool CanBindSelectedGroup()
        {
            return GetBindableGroupTargetRows().Count > 0;
        }

        /// <summary>
        /// 获取当前右键目标行中可解散的异常 CAD Group（结构异常或重复引用，CHKATTR 2.7）。
        /// </summary>
        public IReadOnlyList<(ObjectId GroupId, string GroupName, PipeRowVm Row)> GetUngroupableInvalidGroupEntries()
        {
            var result = new List<(ObjectId, string, PipeRowVm)>();
            var seenGroupIds = new HashSet<ObjectId>();
            foreach (PipeRowVm row in GetActionTargetRows())
            {
                if (row?.SourceIssue == null ||
                    row.SourceIssue.Status == IssueReviewStatus.Resolved ||
                    !string.Equals(row.SourceIssue.RuleId, MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (row.SourceIssue.RulePayload is PipeAttachmentMatchItem pm &&
                    pm.Status == SpatialMatchStatus.InvalidGroupStructure &&
                    !pm.GroupId.IsNull && pm.GroupId.IsValid && !pm.GroupId.IsErased &&
                    seenGroupIds.Add(pm.GroupId))
                {
                    result.Add((pm.GroupId, pm.GroupName ?? string.Empty, row));
                }
            }
            return result;
        }

        public bool CanUngroupInvalidGroups() => GetUngroupableInvalidGroupEntries().Count > 0;

        /// <summary>
        /// 一键解散当前选中异常 CAD Group（支持单条与批量），解散后立即增量重检 CHKATTR 并联动 CHKRULE / PIPEATTR，
        /// 完整融入 AutoCAD 原生 Ctrl+Z / Ctrl+Y（CHKATTR 2.7）。
        /// </summary>
        public void UngroupSelectedInvalidGroups(AcadDb.Database explicitDb = null)
        {
            var entries = GetUngroupableInvalidGroupEntries();
            if (entries.Count == 0)
                return;

            AcadDb.Database targetDb = explicitDb
                ?? _activeDatabase
                ?? entries[0].GroupId.Database
                ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;

            ClearCadSelection();

            var op = new UngroupInvalidPipeGroupsOperation(
                entries.Select(e => (e.GroupId, e.GroupName)),
                (affectedIds, isUndo) =>
                {
                    var session = targetDb != null
                        ? DocumentSessionManager.TryGetSession(targetDb)
                        : DocumentSessionManager.GetActiveSession();
                    if (session != null)
                    {
                        UpdateFromIssueItems(session.GetAllIssueItems(), isIncremental: true);
                    }
                    if (affectedIds != null && affectedIds.Count > 0)
                    {
                        SyncRelatedMaintenanceRowsAfterPlanEdit(targetDb, affectedIds);
                    }
                    GraphicManager.ClearAuxiliaryGraphics();
                },
                targetDatabase: targetDb);

            DispatchUndoableOperation(targetDb, op, () =>
            {
                StatusText = entries.Count == 1
                    ? $"已解散异常编组 [{entries[0].GroupName}] 并自动重新核查"
                    : $"已批量解散 {entries.Count} 个异常编组并自动重新核查";
            });
        }

        /// <summary>
        /// 一键将当前选中管线与配对属性块绑定为 CAD Group 并写入 XData（支持单选与多选批量，Stage 3 Commit 3.2）。
        /// 封装为单事务可逆复合操作 BindPipeGroupOperation，支持按一次 Ctrl+Z 整批撤销。
        /// </summary>
        public void BindSelectedPipeGroups()
        {
            var bindableRows = GetBindableGroupTargetRows();
            if (bindableRows.Count == 0)
                return;

            var validRows = bindableRows
                .Where(r => !r.TargetObjectId.IsNull && r.TargetObjectId.IsValid && !r.TargetObjectId.IsErased &&
                            r.SourceIssue.RelatedObjectIds != null &&
                            r.SourceIssue.RelatedObjectIds.Count > 0 &&
                            r.SourceIssue.RelatedObjectIds[0].IsValid &&
                            !r.SourceIssue.RelatedObjectIds[0].IsErased)
                .ToList();

            if (validRows.Count == 0)
            {
                StatusText = "选中的记录未关联有效 CAD 管线或属性块图元，无法绑定 Group";
                return;
            }

            var rowsByPipeId = new Dictionary<ObjectId, List<(PipeRowVm Row, CheckIssueItem BeforeSnapshot)>>(validRows.Count);
            var batchItems = new List<(ObjectId PipeId, ObjectId AttachmentId, CheckIssueItem BeforeSnapshot)>(validRows.Count);
            var seenEntities = new HashSet<ObjectId>();

            foreach (PipeRowVm row in validRows)
            {
                ObjectId pipeId = row.TargetObjectId;
                ObjectId attId = row.SourceIssue.RelatedObjectIds[0];

                // 兼容孤立属性块行（IssueId 以 MatchGroup:ATT_ 开头，或 RulePayload 明确记录了 PipeId / AttachmentId）
                if (row.SourceIssue?.RulePayload is PipeAttachmentMatchItem matchPayload &&
                    matchPayload.Pipe != null && !matchPayload.Pipe.PipeId.IsNull &&
                    matchPayload.MatchedAttachment != null && !matchPayload.MatchedAttachment.AttachmentId.IsNull)
                {
                    pipeId = matchPayload.Pipe.PipeId;
                    attId = matchPayload.MatchedAttachment.AttachmentId;
                }

                if (pipeId.IsNull || attId.IsNull || !pipeId.IsValid || !attId.IsValid || pipeId.IsErased || attId.IsErased)
                    continue;

                CheckIssueItem snapshot = row.SourceIssue.CloneSnapshot();
                if (!rowsByPipeId.TryGetValue(pipeId, out var rowList))
                {
                    rowList = new List<(PipeRowVm Row, CheckIssueItem BeforeSnapshot)>();
                    rowsByPipeId[pipeId] = rowList;
                }
                rowList.Add((row, snapshot));

                // 确保每个管线与属性块在单次批量操作中只添加一次
                if (seenEntities.Add(pipeId) && seenEntities.Add(attId))
                {
                    batchItems.Add((pipeId, attId, snapshot));
                }
            }

            if (batchItems.Count == 0)
            {
                StatusText = "选中的记录未关联有效 CAD 管线或属性块图元，无法绑定 Group";
                return;
            }

            // 执行批量 Group 绑定前先清空 CAD Pickfirst 预选集与瞬态辅助线，防止 AcEdGripManager 在事务提交时重入
            ClearCadSelection();

            var op = new BindPipeGroupOperation(
                batchItems,
                (restoredList, isUndo) =>
                {
                    if (restoredList != null)
                    {
                        var affectedIds = new List<ObjectId>(restoredList.Count * 2);
                        foreach (var item in restoredList)
                        {
                            affectedIds.Add(item.PipeId);
                            if (rowsByPipeId.TryGetValue(item.PipeId, out var targetRowEntries))
                            {
                                foreach (var entry in targetRowEntries)
                                {
                                    PipeRowVm targetRow = entry.Row;
                                    if (targetRow?.SourceIssue?.RelatedObjectIds != null)
                                    {
                                        affectedIds.AddRange(targetRow.SourceIssue.RelatedObjectIds);
                                    }

                                    CheckIssueItem snapshotToApply = isUndo
                                        ? entry.BeforeSnapshot?.CloneSnapshot()
                                        : item.Snapshot?.CloneSnapshot();

                                    if (snapshotToApply != null)
                                    {
                                        if (!isUndo)
                                        {
                                            // 保持各自行的原始 IssueId / TargetObjectId，仅同步 Resolved 状态与备注
                                            CheckIssueItem rowSpecificSnapshot = entry.BeforeSnapshot?.CloneSnapshot() ?? snapshotToApply;
                                            rowSpecificSnapshot.Status = snapshotToApply.Status;
                                            rowSpecificSnapshot.Remark = snapshotToApply.Remark;
                                            ApplyIssueSnapshotToRow(targetRow, rowSpecificSnapshot, refreshTreeAndFilter: false);
                                        }
                                        else
                                        {
                                            ApplyIssueSnapshotToRow(targetRow, snapshotToApply, refreshTreeAndFilter: false);
                                        }
                                    }
                                }
                            }
                        }

                        PaletteRefreshManager.SuppressIds(affectedIds);
                        GraphicManager.ClearAuxiliaryGraphics();
                        UpdateTreeCounts();
                        RefreshFilter();
                    }
                });

            DispatchUndoableOperation(ResolveEffectiveDatabase(), op, () =>
            {
                if (batchItems.Count == 1)
                {
                    StatusText = $"已绑定管线 [{validRows[0].Id}] 的 Group 与 XData，并归档至【已修复】";
                }
                else
                {
                    StatusText = $"已批量绑定 {batchItems.Count} 组管线 Group 与 XData，并归档至【已修复】";
                }
            });
        }

        // ============================================================
        // 属性块模式多候选指定绑定、图面拾取属性块绑定及孤立属性块反绑/删除（CHKATTR 2.10 & 2.11）
        // ============================================================

        private readonly ObservableCollection<TextAnnotationMenuOptionVm> _blockAttrBindOptions =
            new ObservableCollection<TextAnnotationMenuOptionVm>();
        public ObservableCollection<TextAnnotationMenuOptionVm> BlockAttrBindOptions => _blockAttrBindOptions;

        private static bool IsBlockModeMatchGroupRow(PipeRowVm row)
        {
            if (row?.SourceIssue == null)
                return false;
            if (!string.Equals(row.SourceIssue.RuleId, MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
                return false;
            return !IsPlanningTextIssueRow(row);
        }

        private static bool IsInvalidGroupStructureRow(PipeRowVm row)
        {
            return row?.SourceIssue?.RulePayload is PipeAttachmentMatchItem pm &&
                   pm.Status == SpatialMatchStatus.InvalidGroupStructure;
        }

        /// <summary>
        /// 获取单选属性块模式管线行对应的全部有效候选属性块（用于 2.10 空间邻近歧义“绑定指定属性块 ▸”二级菜单）。
        /// </summary>
        public IReadOnlyList<(ObjectId BlockId, string Handle, string Label)> GetSingleRowBlockAttrCandidates(out PipeRowVm targetRow)
        {
            targetRow = null;
            var rows = GetActionTargetRows();
            if (rows.Count != 1)
                return Array.Empty<(ObjectId, string, string)>();

            PipeRowVm row = rows[0];
            if (!IsBlockModeMatchGroupRow(row) ||
                row.SourceIssue.Status == IssueReviewStatus.Resolved ||
                IsOrphanAttachmentRow(row) ||
                IsInvalidGroupStructureRow(row) ||
                row.TargetObjectId.IsNull)
            {
                return Array.Empty<(ObjectId, string, string)>();
            }

            var candidatePairs = new List<(ObjectId Id, double Dist)>();
            var seen = new HashSet<ObjectId>();

            if (row.SourceIssue.PossibleMatches != null)
            {
                foreach (MatchItem m in row.SourceIssue.PossibleMatches)
                {
                    if (!m.Id.IsNull && m.Id.IsValid && !m.Id.IsErased && m.Id != row.TargetObjectId && seen.Add(m.Id))
                    {
                        candidatePairs.Add((m.Id, m.Dist));
                    }
                }
            }
            if (row.SourceIssue.RelatedObjectIds != null)
            {
                foreach (ObjectId rid in row.SourceIssue.RelatedObjectIds)
                {
                    if (!rid.IsNull && rid.IsValid && !rid.IsErased && rid != row.TargetObjectId && seen.Add(rid))
                    {
                        candidatePairs.Add((rid, double.MaxValue));
                    }
                }
            }

            if (candidatePairs.Count < 2)
                return Array.Empty<(ObjectId, string, string)>();

            AcadDb.Database db = candidatePairs[0].Id.Database ?? _activeDatabase;
            var result = new List<(ObjectId, string, string)>(candidatePairs.Count);

            if (db != null && !db.IsDisposed)
            {
                try
                {
                    using (var tr = db.TransactionManager.StartOpenCloseTransaction())
                    {
                        foreach (var pair in candidatePairs)
                        {
                            if (!(tr.GetObject(pair.Id, AcadDb.OpenMode.ForRead, false) is BlockReference br) || br.IsErased)
                                continue;

                            string handle = br.Handle.ToString();
                            string blkName = br.Name ?? string.Empty;
                            string widthPart = string.Empty;
                            if (br.AttributeCollection != null)
                            {
                                foreach (ObjectId attId in br.AttributeCollection)
                                {
                                    if (attId.IsNull || attId.IsErased) continue;
                                    if (tr.GetObject(attId, AcadDb.OpenMode.ForRead, false) is AttributeReference ar &&
                                        string.Equals(ar.Tag?.Trim(), "WIDTH", StringComparison.OrdinalIgnoreCase) &&
                                        !string.IsNullOrWhiteSpace(ar.TextString))
                                    {
                                        widthPart = $" DN{ar.TextString.Trim()}";
                                        break;
                                    }
                                }
                            }
                            string distPart = pair.Dist >= 0 && pair.Dist < 1e6 ? $" (距{pair.Dist:F1}m)" : string.Empty;
                            string label = $"[{handle}] {blkName}{widthPart}{distPart}";
                            result.Add((pair.Id, handle, label));
                        }
                    }
                }
                catch
                {
                    // 忽略只读探测异常
                }
            }

            if (result.Count >= 2)
            {
                targetRow = row;
                return result;
            }
            return Array.Empty<(ObjectId, string, string)>();
        }

        public System.Windows.Visibility SubmenuBlockBindVisibility =>
            GetSingleRowBlockAttrCandidates(out _).Count >= 2
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public bool CanPickBlockAttrToBind()
        {
            var rows = GetActionTargetRows();
            if (rows.Count != 1)
                return false;

            PipeRowVm row = rows[0];
            return IsBlockModeMatchGroupRow(row) &&
                   !IsOrphanAttachmentRow(row) &&
                   !IsInvalidGroupStructureRow(row) &&
                   !row.TargetObjectId.IsNull &&
                   row.TargetObjectId.IsValid &&
                   !row.TargetObjectId.IsErased;
        }

        public System.Windows.Visibility PickBlockAttrMenuVisibility =>
            CanPickBlockAttrToBind()
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public string PickBlockAttrMenuHeader =>
            (CanBindSelectedGroup() || GetSingleRowBlockAttrCandidates(out _).Count >= 2)
                ? "图面拾取其他属性块绑定..."
                : "图面拾取属性块绑定...";

        /// <summary>
        /// 获取当前右键目标行中可删除或反绑的“孤立/多余属性块”行（CHKATTR 属性块模式、未归档且实体为有效 BlockReference，2.11）。
        /// </summary>
        public IReadOnlyList<PipeRowVm> GetFixableOrphanBlockRows()
        {
            var result = new List<PipeRowVm>();
            foreach (PipeRowVm row in GetActionTargetRows())
            {
                if (!IsBlockModeMatchGroupRow(row) ||
                    row.SourceIssue.Status == IssueReviewStatus.Resolved ||
                    !IsOrphanAttachmentRow(row))
                {
                    continue;
                }

                ObjectId id = row.TargetObjectId;
                if (id.IsNull || !id.IsValid || id.IsErased)
                    continue;

                string dxfName;
                try { dxfName = id.ObjectClass?.DxfName ?? string.Empty; }
                catch { continue; }

                if (string.Equals(dxfName, "INSERT", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(row);
                }
            }
            return result;
        }

        public bool CanEraseOrphanBlockAttrs() => GetFixableOrphanBlockRows().Count > 0;

        public System.Windows.Visibility EraseOrphanBlockAttrsVisibility =>
            CanEraseOrphanBlockAttrs()
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public string EraseOrphanBlockAttrsHeader
        {
            get
            {
                int count = GetFixableOrphanBlockRows().Count;
                return count > 1
                    ? $"批量删除选中多余属性块 (共 {count} 项)"
                    : "删除该多余属性块";
            }
        }

        public bool TryGetSingleOrphanBlockNearestPipe(
            out PipeRowVm orphanRow,
            out ObjectId blockId,
            out ObjectId nearestPipeId,
            out string nearestPipeHandle,
            out double distToCurve)
        {
            orphanRow = null;
            blockId = ObjectId.Null;
            nearestPipeId = ObjectId.Null;
            nearestPipeHandle = string.Empty;
            distToCurve = double.MaxValue;

            var rows = GetFixableOrphanBlockRows();
            if (rows.Count != 1)
                return false;

            PipeRowVm row = rows[0];
            ObjectId candPipeId = ObjectId.Null;
            string candPipeHandle = string.Empty;
            double candDist = double.MaxValue;

            if (row.SourceIssue.RulePayload is PipeAttachmentMatchItem pm)
            {
                if (pm.Pipe != null && !pm.Pipe.PipeId.IsNull)
                {
                    candPipeId = pm.Pipe.PipeId;
                    candPipeHandle = pm.Pipe.Handle ?? string.Empty;
                }
                candDist = pm.DistanceToCurve;
            }
            if (candPipeId.IsNull &&
                row.SourceIssue.RelatedObjectIds != null &&
                row.SourceIssue.RelatedObjectIds.Count > 0)
            {
                candPipeId = row.SourceIssue.RelatedObjectIds[0];
            }

            if (candPipeId.IsNull || !candPipeId.IsValid || candPipeId.IsErased || candPipeId == row.TargetObjectId)
                return false;

            string dxfName;
            try { dxfName = candPipeId.ObjectClass?.DxfName ?? string.Empty; }
            catch { return false; }

            if (!string.Equals(dxfName, "LWPOLYLINE", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(dxfName, "POLYLINE", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(dxfName, "LINE", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            orphanRow = row;
            blockId = row.TargetObjectId;
            nearestPipeId = candPipeId;
            nearestPipeHandle = !string.IsNullOrWhiteSpace(candPipeHandle)
                ? candPipeHandle
                : candPipeId.Handle.ToString();
            distToCurve = candDist;
            return true;
        }

        public bool CanBindOrphanBlockToNearestPipe() =>
            TryGetSingleOrphanBlockNearestPipe(out _, out _, out _, out _, out _);

        public System.Windows.Visibility BindOrphanBlockToNearestPipeVisibility =>
            CanBindOrphanBlockToNearestPipe()
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public string BindOrphanBlockToNearestPipeHeader
        {
            get
            {
                if (!TryGetSingleOrphanBlockNearestPipe(out _, out _, out _, out string pipeHandle, out double dist))
                    return "绑定至最近管线";
                string distPart = dist >= 0 && dist < 1e6 ? $" (距{dist:F1}m)" : string.Empty;
                return $"绑定至最近管线 [{pipeHandle}]{distPart}";
            }
        }

        public bool CanPickPipeForOrphanBlock() => GetFixableOrphanBlockRows().Count == 1;

        public System.Windows.Visibility PickPipeForOrphanBlockVisibility =>
            CanPickPipeForOrphanBlock()
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public string PickPipeForOrphanBlockHeader =>
            CanBindOrphanBlockToNearestPipe()
                ? "图面拾取其他管线绑定..."
                : "图面拾取管线绑定...";

        private void RefreshBlockAttrFixMenuState()
        {
            _blockAttrBindOptions.Clear();
            var cands = GetSingleRowBlockAttrCandidates(out PipeRowVm targetRow);
            if (targetRow != null && cands.Count >= 2)
            {
                foreach (var c in cands)
                {
                    ObjectId targetBlockId = c.BlockId;
                    _blockAttrBindOptions.Add(new TextAnnotationMenuOptionVm(
                        c.Label,
                        targetBlockId,
                        c.Handle,
                        () => BindPipeToSpecificBlockAttribute(targetRow, targetBlockId)));
                }
            }

            OnPropertyChanged(nameof(SubmenuBlockBindVisibility));
            OnPropertyChanged(nameof(PickBlockAttrMenuVisibility));
            OnPropertyChanged(nameof(PickBlockAttrMenuHeader));
            OnPropertyChanged(nameof(BindOrphanBlockToNearestPipeVisibility));
            OnPropertyChanged(nameof(BindOrphanBlockToNearestPipeHeader));
            OnPropertyChanged(nameof(PickPipeForOrphanBlockVisibility));
            OnPropertyChanged(nameof(PickPipeForOrphanBlockHeader));
            OnPropertyChanged(nameof(EraseOrphanBlockAttrsVisibility));
            OnPropertyChanged(nameof(EraseOrphanBlockAttrsHeader));
            OnPropertyChanged(nameof(GroupFixSeparatorVisibility));
        }

        private void ExecutePickBlockAttrToBind()
        {
            if (!CanPickBlockAttrToBind() || ConfigManager.IsHeadlessOrSuppressedUi)
                return;

            var doc = AcadApp.DocumentManager?.MdiActiveDocument;
            if (doc?.Editor == null)
                return;

            PipeRowVm pipeRow = GetActionTargetRows()[0];
            ClearCadSelection();

            try
            {
                try { AcadApp.MainWindow?.Focus(); } catch { }
                var peo = new Autodesk.AutoCAD.EditorInput.PromptEntityOptions(
                    $"\n请选择要绑定至管线 [{pipeRow.Id}] 的属性块: ");
                peo.SetRejectMessage("\n请选择有效的属性块（BlockReference）。");
                peo.AddAllowedClass(typeof(BlockReference), exactMatch: false);
                peo.AllowNone = false;

                var res = doc.Editor.GetEntity(peo);
                if (res.Status != Autodesk.AutoCAD.EditorInput.PromptStatus.OK || res.ObjectId.IsNull)
                {
                    StatusText = "已取消图面拾取属性块";
                    return;
                }

                BindPipeToSpecificBlockAttribute(pipeRow, res.ObjectId, doc.Database);
            }
            catch (Exception ex)
            {
                StatusText = $"图面拾取属性块失败：{ex.Message}";
            }
        }

        /// <summary>
        /// 将指定管线行与选定属性块执行 1:1 CAD Group + XData (PIPE_CHECK_LINK) 可逆绑定（CHKATTR 2.10 & 2.11）。
        /// </summary>
        public void BindPipeToSpecificBlockAttribute(
            PipeRowVm pipeRow,
            ObjectId targetBlockId,
            AcadDb.Database explicitDb = null)
        {
            if (pipeRow == null || pipeRow.TargetObjectId.IsNull || !pipeRow.TargetObjectId.IsValid || pipeRow.TargetObjectId.IsErased)
                return;
            if (targetBlockId.IsNull || !targetBlockId.IsValid || targetBlockId.IsErased || targetBlockId == pipeRow.TargetObjectId)
            {
                StatusText = "目标属性块已失效，无法绑定";
                return;
            }

            ObjectId pipeId = pipeRow.TargetObjectId;
            CheckIssueItem beforeSnapshot = pipeRow.SourceIssue.CloneSnapshot();
            string blockHandle = targetBlockId.Handle.ToString();

            // 同时查找该属性块是否存在待核查的孤立属性块行，绑定后一并归档并支持 Undo 恢复
            PipeRowVm matchingOrphanRow = null;
            CheckIssueItem orphanBeforeSnap = null;
            if (_objectIdToRowsMap.TryGetValue(targetBlockId, out var blkRows) && blkRows != null)
            {
                matchingOrphanRow = blkRows.FirstOrDefault(r =>
                    IsBlockModeMatchGroupRow(r) &&
                    IsOrphanAttachmentRow(r) &&
                    r.SourceIssue.Status != IssueReviewStatus.Resolved);
                orphanBeforeSnap = matchingOrphanRow?.SourceIssue?.CloneSnapshot();
            }

            AcadDb.Database targetDb = explicitDb
                ?? _activeDatabase
                ?? pipeId.Database
                ?? targetBlockId.Database
                ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;

            ClearCadSelection();

            var batchItems = new List<(ObjectId PipeId, ObjectId AttachmentId, CheckIssueItem BeforeSnapshot)>
            {
                (pipeId, targetBlockId, beforeSnapshot)
            };

            var op = new BindPipeGroupOperation(
                batchItems,
                (restoredList, isUndo) =>
                {
                    var affectedIds = new List<ObjectId> { pipeId, targetBlockId };
                    var session = targetDb != null
                        ? DocumentSessionManager.GetOrCreateSession(targetDb)
                        : DocumentSessionManager.GetActiveSession();

                    var item = restoredList?.FirstOrDefault(x => x.PipeId == pipeId);
                    CheckIssueItem targetSnap = isUndo
                        ? beforeSnapshot?.CloneSnapshot()
                        : item?.Snapshot?.CloneSnapshot();

                    if (targetSnap != null)
                    {
                        if (!isUndo)
                        {
                            targetSnap.RelatedObjectIds = new List<ObjectId> { targetBlockId };
                            targetSnap.PossibleMatches = new List<MatchItem>();
                        }
                        ApplyIssueSnapshotToRow(pipeRow, targetSnap, refreshTreeAndFilter: false);
                        if (session != null && !string.IsNullOrWhiteSpace(targetSnap.IssueId))
                        {
                            session.IssuesById[targetSnap.IssueId] = targetSnap;
                        }
                    }

                    if (matchingOrphanRow != null && orphanBeforeSnap != null)
                    {
                        CheckIssueItem orphanTarget = orphanBeforeSnap.CloneSnapshot();
                        if (!isUndo)
                        {
                            orphanTarget.Status = IssueReviewStatus.Resolved;
                            orphanTarget.Description = $"已将属性块 [{blockHandle}] 绑定至管线 [{pipeRow.Id}]";
                            orphanTarget.Remark = $"已绑定至管线 [{pipeRow.Id}]（已修复）";
                            orphanTarget.RelatedObjectIds = new List<ObjectId> { pipeId };
                            orphanTarget.PossibleMatches = new List<MatchItem>();
                        }
                        ApplyIssueSnapshotToRow(matchingOrphanRow, orphanTarget, refreshTreeAndFilter: false);
                        if (session != null && !string.IsNullOrWhiteSpace(orphanTarget.IssueId))
                        {
                            session.IssuesById[orphanTarget.IssueId] = orphanTarget;
                        }
                    }

                    PaletteRefreshManager.SuppressIds(affectedIds);
                    DocumentSessionManager.RaiseSessionDataChanged(targetDb, isUndo ? "CHKATTR:UndoBindBlock" : "CHKATTR:BindBlock");
                    GraphicManager.ClearAuxiliaryGraphics();
                    UpdateTreeCounts();
                    RefreshFilter();
                },
                targetDatabase: targetDb);

            DispatchUndoableOperation(targetDb, op, () =>
            {
                StatusText = $"已将管线 [{pipeRow.Id}] 与属性块 [{blockHandle}] 绑定为 Group 并写入 XData，归档至【已修复】";
            });
        }

        private void ExecuteBindOrphanBlockToNearestPipe()
        {
            if (!TryGetSingleOrphanBlockNearestPipe(out PipeRowVm orphanRow, out ObjectId blockId, out ObjectId nearestPipeId, out _, out _))
                return;

            BindOrphanBlockToPipe(blockId, nearestPipeId, orphanRow);
        }

        private void ExecutePickPipeForOrphanBlock()
        {
            var rows = GetFixableOrphanBlockRows();
            if (rows.Count != 1 || ConfigManager.IsHeadlessOrSuppressedUi)
                return;

            var doc = AcadApp.DocumentManager?.MdiActiveDocument;
            if (doc?.Editor == null)
                return;

            PipeRowVm orphanRow = rows[0];
            ObjectId blockId = orphanRow.TargetObjectId;
            ClearCadSelection();

            try
            {
                try { AcadApp.MainWindow?.Focus(); } catch { }
                var peo = new Autodesk.AutoCAD.EditorInput.PromptEntityOptions(
                    $"\n请选择要绑定属性块 [{orphanRow.Id}] 的目标管线: ");
                peo.SetRejectMessage("\n请选择有效的管线图元（多段线或直线）。");
                peo.AddAllowedClass(typeof(Curve), exactMatch: false);
                peo.AllowNone = false;

                var res = doc.Editor.GetEntity(peo);
                if (res.Status != Autodesk.AutoCAD.EditorInput.PromptStatus.OK || res.ObjectId.IsNull)
                {
                    StatusText = "已取消图面拾取管线";
                    return;
                }

                BindOrphanBlockToPipe(blockId, res.ObjectId, orphanRow, doc.Database);
            }
            catch (Exception ex)
            {
                StatusText = $"图面拾取管线失败：{ex.Message}";
            }
        }

        /// <summary>
        /// 将孤立/多余属性块反向绑定至指定管线（1:1 CAD Group + XData，同步归档孤立块行与管线行，支持原生 Undo/Redo，2.11）。
        /// </summary>
        public void BindOrphanBlockToPipe(
            ObjectId blockId,
            ObjectId targetPipeId,
            PipeRowVm explicitOrphanRow = null,
            AcadDb.Database explicitDb = null)
        {
            if (blockId.IsNull || !blockId.IsValid || blockId.IsErased ||
                targetPipeId.IsNull || !targetPipeId.IsValid || targetPipeId.IsErased ||
                blockId == targetPipeId)
            {
                StatusText = "目标属性块或管线已失效，无法绑定";
                return;
            }

            PipeRowVm orphanRow = explicitOrphanRow;
            if (orphanRow == null && _objectIdToRowsMap.TryGetValue(blockId, out var blkRows) && blkRows != null)
            {
                orphanRow = blkRows.FirstOrDefault(r => IsBlockModeMatchGroupRow(r) && IsOrphanAttachmentRow(r));
            }
            CheckIssueItem orphanBeforeSnap = orphanRow?.SourceIssue?.CloneSnapshot();

            PipeRowVm pipeAttrRow = null;
            CheckIssueItem pipeBeforeSnap = null;
            if (_objectIdToRowsMap.TryGetValue(targetPipeId, out var pipeRows) && pipeRows != null)
            {
                pipeAttrRow = pipeRows.FirstOrDefault(r =>
                    IsBlockModeMatchGroupRow(r) &&
                    !IsOrphanAttachmentRow(r));
                pipeBeforeSnap = pipeAttrRow?.SourceIssue?.CloneSnapshot();
            }

            AcadDb.Database targetDb = explicitDb
                ?? _activeDatabase
                ?? targetPipeId.Database
                ?? blockId.Database
                ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;

            string blockHandle = blockId.Handle.ToString();
            string pipeHandle = targetPipeId.Handle.ToString();

            ClearCadSelection();

            var batchItems = new List<(ObjectId PipeId, ObjectId AttachmentId, CheckIssueItem BeforeSnapshot)>
            {
                (targetPipeId, blockId, pipeBeforeSnap)
            };

            var op = new BindPipeGroupOperation(
                batchItems,
                (restoredList, isUndo) =>
                {
                    var affectedIds = new List<ObjectId> { targetPipeId, blockId };
                    var session = targetDb != null
                        ? DocumentSessionManager.GetOrCreateSession(targetDb)
                        : DocumentSessionManager.GetActiveSession();

                    if (orphanRow != null && orphanBeforeSnap != null)
                    {
                        CheckIssueItem orphanTarget = orphanBeforeSnap.CloneSnapshot();
                        if (!isUndo)
                        {
                            orphanTarget.Status = IssueReviewStatus.Resolved;
                            orphanTarget.Description = $"已将属性块 [{blockHandle}] 绑定至管线 [{pipeHandle}]";
                            orphanTarget.Remark = $"已绑定至管线 [{pipeHandle}]（已修复，可按 Ctrl+Z 撤销）";
                            orphanTarget.RelatedObjectIds = new List<ObjectId> { targetPipeId };
                            orphanTarget.PossibleMatches = new List<MatchItem>();
                        }
                        ApplyIssueSnapshotToRow(orphanRow, orphanTarget, refreshTreeAndFilter: false);
                        if (session != null && !string.IsNullOrWhiteSpace(orphanTarget.IssueId))
                        {
                            session.IssuesById[orphanTarget.IssueId] = orphanTarget;
                        }
                    }

                    if (pipeAttrRow != null && pipeBeforeSnap != null)
                    {
                        var pipeItem = restoredList?.FirstOrDefault(x => x.PipeId == targetPipeId);
                        CheckIssueItem pipeTarget = isUndo
                            ? pipeBeforeSnap.CloneSnapshot()
                            : pipeItem?.Snapshot?.CloneSnapshot();
                        if (pipeTarget != null)
                        {
                            if (!isUndo)
                            {
                                pipeTarget.RelatedObjectIds = new List<ObjectId> { blockId };
                                pipeTarget.PossibleMatches = new List<MatchItem>();
                            }
                            ApplyIssueSnapshotToRow(pipeAttrRow, pipeTarget, refreshTreeAndFilter: false);
                            if (session != null && !string.IsNullOrWhiteSpace(pipeTarget.IssueId))
                            {
                                session.IssuesById[pipeTarget.IssueId] = pipeTarget;
                            }
                        }
                    }

                    PaletteRefreshManager.SuppressIds(affectedIds);
                    DocumentSessionManager.RaiseSessionDataChanged(targetDb, isUndo ? "CHKATTR:UndoBindOrphanBlock" : "CHKATTR:BindOrphanBlock");
                    GraphicManager.ClearAuxiliaryGraphics();
                    UpdateTreeCounts();
                    RefreshFilter();
                },
                targetDatabase: targetDb);

            DispatchUndoableOperation(targetDb, op, () =>
            {
                StatusText = $"已将属性块 [{blockHandle}] 绑定至管线 [{pipeHandle}] 并归档至【已修复】";
            });
        }

        /// <summary>
        /// 一键删除选中的孤立/多余属性块（支持单条与批量及 AutoCAD 原生 Ctrl+Z / Ctrl+Y 完整恢复，2.11）。
        /// </summary>
        public void EraseSelectedOrphanBlockAttrs(AcadDb.Database explicitDb = null)
        {
            var targetRows = GetFixableOrphanBlockRows();
            if (targetRows.Count == 0)
                return;

            var rowsByEntityId = new Dictionary<ObjectId, List<(PipeRowVm Row, CheckIssueItem BeforeSnapshot)>>(targetRows.Count);
            var batchItems = new List<(ObjectId EntityId, CheckIssueItem BeforeSnapshot)>(targetRows.Count);
            var seenIds = new HashSet<ObjectId>();

            foreach (PipeRowVm row in targetRows)
            {
                ObjectId id = row.TargetObjectId;
                if (id.IsNull || !id.IsValid || id.IsErased)
                    continue;

                CheckIssueItem snapshot = row.SourceIssue.CloneSnapshot();
                if (!rowsByEntityId.TryGetValue(id, out var rowList))
                {
                    rowList = new List<(PipeRowVm, CheckIssueItem)>();
                    rowsByEntityId[id] = rowList;
                }
                rowList.Add((row, snapshot));

                if (seenIds.Add(id))
                {
                    batchItems.Add((id, snapshot));
                }
            }

            if (batchItems.Count == 0)
                return;

            if (batchItems.Count >= 2 && !ConfigManager.IsHeadlessOrSuppressedUi)
            {
                bool confirmed = CadDialogService.ShowConfirmation(
                    $"即将从当前图纸删除选中的 {batchItems.Count} 个多余属性块。\n删除后可随时按 Ctrl+Z 撤销恢复，是否继续？",
                    "批量删除多余属性块确认",
                    MessageBoxType.Warning);
                if (!confirmed)
                {
                    StatusText = "已取消批量删除多余属性块操作";
                    return;
                }
            }

            AcadDb.Database targetDb = explicitDb
                ?? _activeDatabase
                ?? batchItems[0].EntityId.Database
                ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;

            ClearCadSelection();

            var op = new ErasePlanEntitiesOperation(
                batchItems,
                (restoredList, isUndo) =>
                {
                    if (restoredList != null && restoredList.Count > 0)
                    {
                        var affectedIds = new List<ObjectId>(restoredList.Count);
                        var session = targetDb != null
                            ? DocumentSessionManager.GetOrCreateSession(targetDb)
                            : DocumentSessionManager.GetActiveSession();

                        foreach (var item in restoredList)
                        {
                            affectedIds.Add(item.EntityId);
                            if (rowsByEntityId.TryGetValue(item.EntityId, out var matchedRows))
                            {
                                foreach (var pair in matchedRows)
                                {
                                    CheckIssueItem targetSnap = isUndo
                                        ? pair.BeforeSnapshot?.CloneSnapshot()
                                        : item.Snapshot?.CloneSnapshot();
                                    if (targetSnap != null)
                                    {
                                        if (!isUndo)
                                        {
                                            targetSnap.Description = $"已删除多余属性块 [{pair.Row.Id}]";
                                            targetSnap.Remark = $"已删除多余属性块 [{pair.Row.Id}]（已修复，可按 Ctrl+Z 撤销恢复）";
                                        }
                                        ApplyIssueSnapshotToRow(pair.Row, targetSnap, refreshTreeAndFilter: false);
                                        if (session != null && !string.IsNullOrWhiteSpace(targetSnap.IssueId))
                                        {
                                            session.IssuesById[targetSnap.IssueId] = targetSnap;
                                        }
                                    }
                                }
                            }
                        }

                        PaletteRefreshManager.SuppressIds(affectedIds);
                        DocumentSessionManager.RaiseSessionDataChanged(targetDb, isUndo ? "CHKATTR:UndoEraseOrphanBlock" : "CHKATTR:EraseOrphanBlock");
                        GraphicManager.ClearAuxiliaryGraphics();
                        UpdateTreeCounts();
                        RefreshFilter();
                    }
                },
                targetDatabase: targetDb);

            DispatchUndoableOperation(targetDb, op, () =>
            {
                StatusText = batchItems.Count == 1
                    ? $"已删除多余属性块 [{targetRows[0].Id}] 并归档至【已修复】（可按 Ctrl+Z 撤销恢复）"
                    : $"已批量删除 {batchItems.Count} 个多余属性块并归档至【已修复】（可按 Ctrl+Z 撤销恢复）";
            });
        }

        // ============================================================
        // 规划文字标注单向共享关联（N 条管线可共享同一指示性文字标注，右键一键关联 / 多候选右展开子菜单 / 图面拾取）
        // ============================================================

        public sealed class TextAnnotationMenuOptionVm
        {
            public string Header { get; }
            public ObjectId AttachmentId { get; }
            public string Handle { get; }
            public ICommand SelectCommand { get; }

            public TextAnnotationMenuOptionVm(string header, ObjectId attachmentId, string handle, Action execute)
            {
                Header = header;
                AttachmentId = attachmentId;
                Handle = handle;
                SelectCommand = new RelayCommand(_ => execute?.Invoke());
            }
        }

        private readonly ObservableCollection<TextAnnotationMenuOptionVm> _textAnnotationLinkOptions =
            new ObservableCollection<TextAnnotationMenuOptionVm>();
        public ObservableCollection<TextAnnotationMenuOptionVm> TextAnnotationLinkOptions => _textAnnotationLinkOptions;

        /// <summary>
        /// 获取当前右键目标行中适用于“规划文字标注关联”的管线行：
        /// 1. CHKATTR 规划文字模式、非孤立文字行、未归档为已修复；
        /// 2. CHKRULE 中因前置缺文字标注/缺管径被短路阻断（PreconditionStage == MatchGroup）的未归档行，支持就地关联并自动重算。
        /// </summary>
        public IReadOnlyList<PipeRowVm> GetLinkablePlanningTextPipeRows()
        {
            return GetActionTargetRows()
                .Where(r => r?.SourceIssue != null &&
                            r.SourceIssue.Status != IssueReviewStatus.Resolved &&
                            !r.TargetObjectId.IsNull &&
                            IsLinkablePlanningTextRow(r))
                .ToList();
        }

        private static bool IsLinkablePlanningTextRow(PipeRowVm row)
        {
            if (row?.SourceIssue == null)
                return false;

            if (string.Equals(row.SourceIssue.RuleId, MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
            {
                return !IsOrphanAttachmentRow(row) && IsPlanningTextIssueRow(row);
            }

            if (string.Equals(row.SourceIssue.RuleId, MaintainPipeService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) &&
                row.SourceIssue.RulePayload is MaintenanceIssuePayload mp &&
                string.Equals(mp.PreconditionStage, MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private static bool IsPlanningTextIssueRow(PipeRowVm row)
        {
            if (row?.SourceIssue == null)
                return false;

            if (row.SourceIssue.RulePayload is PipeAttachmentMatchItem pm)
                return pm.IsPlanningTextMode;

            return false;
        }

        private static PipeAttachmentMatchItem TryGetTextMatchPayload(PipeRowVm row)
        {
            if (row?.SourceIssue?.RulePayload is PipeAttachmentMatchItem directPm)
                return directPm;

            if (row?.SourceIssue?.RulePayload is MaintenanceIssuePayload mp)
                return mp.PreconditionTextMatchItem;

            return null;
        }

        /// <summary>
        /// 获取单选规划管线行对应的全部有效候选文字标注列表（按距离排序、去重；同时兼容 CHKATTR 与 CHKRULE 前置短路行）。
        /// </summary>
        public IReadOnlyList<TextAnnotationCandidate> GetSingleRowTextAnnotationCandidates()
        {
            var rows = GetLinkablePlanningTextPipeRows();
            if (rows.Count != 1)
                return Array.Empty<TextAnnotationCandidate>();

            PipeRowVm row = rows[0];
            var result = new List<TextAnnotationCandidate>();
            var seen = new HashSet<ObjectId>();

            PipeAttachmentMatchItem pm = TryGetTextMatchPayload(row);
            if (pm != null)
            {
                if (pm.CandidateTextAnnotations != null)
                {
                    foreach (var cand in pm.CandidateTextAnnotations)
                    {
                        if (cand != null &&
                            !cand.AttachmentId.IsNull &&
                            cand.AttachmentId.IsValid &&
                            !cand.AttachmentId.IsErased &&
                            seen.Add(cand.AttachmentId))
                        {
                            result.Add(cand);
                        }
                    }
                }

                if (result.Count == 0 &&
                    pm.MatchedAttachment != null &&
                    !pm.MatchedAttachment.AttachmentId.IsNull &&
                    pm.MatchedAttachment.AttachmentId.IsValid &&
                    !pm.MatchedAttachment.AttachmentId.IsErased &&
                    seen.Add(pm.MatchedAttachment.AttachmentId))
                {
                    result.Add(new TextAnnotationCandidate
                    {
                        AttachmentId = pm.MatchedAttachment.AttachmentId,
                        Handle = pm.MatchedAttachment.Handle ?? pm.MatchedAttachment.AttachmentId.Handle.ToString(),
                        LabelText = pm.MatchedAttachment.BlockNameOrText ?? string.Empty,
                        DistanceToCurve = pm.DistanceToCurve < double.MaxValue ? pm.DistanceToCurve : 0.0
                    });
                }
            }

            return result;
        }

        public System.Windows.Visibility SingleDirectTextLinkVisibility =>
            GetSingleRowTextAnnotationCandidates().Count == 1
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public string SingleDirectTextLinkHeader
        {
            get
            {
                var cands = GetSingleRowTextAnnotationCandidates();
                if (cands.Count != 1)
                    return "关联文字标注";
                return $"关联标注：{FormatTextCandidateSummary(cands[0], includeDistance: false)}";
            }
        }

        public System.Windows.Visibility SubmenuTextLinkVisibility =>
            GetSingleRowTextAnnotationCandidates().Count >= 2
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        /// <summary>
        /// 获取当前右键目标行中已通过 XData（PIPE_TEXT_LINK 或兼容旧 PIPE_CHECK_LINK 指向文字）持久化关联了文字标注的规划管线行（BUG-16）。
        /// </summary>
        public IReadOnlyList<PipeRowVm> GetUnlinkableTextPipeRows()
        {
            var candidates = GetActionTargetRows()
                .Where(r => r?.SourceIssue != null &&
                            !r.TargetObjectId.IsNull &&
                            r.TargetObjectId.IsValid &&
                            !r.TargetObjectId.IsErased &&
                            IsLinkablePlanningTextRow(r))
                .ToList();
            if (candidates.Count == 0)
                return Array.Empty<PipeRowVm>();

            AcadDb.Database db = candidates[0].TargetObjectId.Database ?? _activeDatabase;
            if (db == null || db.IsDisposed)
                return Array.Empty<PipeRowVm>();

            var result = new List<PipeRowVm>(candidates.Count);
            try
            {
                using (var tr = db.TransactionManager.StartOpenCloseTransaction())
                {
                    foreach (var row in candidates)
                    {
                        if (row.TargetObjectId.Database != db)
                            continue;
                        var ent = tr.GetObject(row.TargetObjectId, AcadDb.OpenMode.ForRead, false) as AcadDb.Entity;
                        if (ent == null || ent.IsErased)
                            continue;
                        string linked = PipeSpatialMatcher.ReadVerifiedTextLinkedHandleFromXData(db, tr, ent, out _);
                        if (!string.IsNullOrWhiteSpace(linked))
                        {
                            result.Add(row);
                        }
                    }
                }
            }
            catch
            {
                // 忽略事务只读探测异常
            }

            return result;
        }

        public bool CanUnlinkSelectedTextAnnotation() => GetUnlinkableTextPipeRows().Count > 0;

        /// <summary>
        /// 获取支持“图面拾取标注关联 / 改绑”的规划管线行（含未归档行及已关联的【已修复】行，支持一步改绑）。
        /// </summary>
        public IReadOnlyList<PipeRowVm> GetPickablePlanningTextPipeRows()
        {
            var list = GetLinkablePlanningTextPipeRows().ToList();
            var seen = new HashSet<ObjectId>(list.Select(r => r.TargetObjectId));
            foreach (var r in GetUnlinkableTextPipeRows())
            {
                if (seen.Add(r.TargetObjectId))
                {
                    list.Add(r);
                }
            }
            return list;
        }

        public System.Windows.Visibility PickTextLinkMenuVisibility =>
            GetPickablePlanningTextPipeRows().Count > 0
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public string PickTextLinkMenuHeader
        {
            get
            {
                var rows = GetPickablePlanningTextPipeRows();
                if (rows.Count > 1)
                    return $"图面拾取标注批量关联 (共 {rows.Count} 条)...";
                return (GetSingleRowTextAnnotationCandidates().Count > 0 || CanUnlinkSelectedTextAnnotation())
                    ? "图面拾取其他标注关联..."
                    : "图面拾取标注关联...";
            }
        }

        public System.Windows.Visibility EditTextAnnotationMenuVisibility =>
            CanEditSelectedTextAnnotation()
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public string EditTextAnnotationMenuHeader =>
            TryGetSingleEditableTextAnnotation(out _, out _, out string textHandle, out _)
                ? $"修改标注文字 [{textHandle}]..."
                : "修改标注文字...";

        public System.Windows.Visibility UnlinkTextAnnotationMenuVisibility =>
            CanUnlinkSelectedTextAnnotation()
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public string UnlinkTextAnnotationMenuHeader
        {
            get
            {
                int count = GetUnlinkableTextPipeRows().Count;
                return count > 1 ? $"批量解除关联标注 (共 {count} 条)" : "解除关联标注";
            }
        }

        public System.Windows.Visibility TextLinkSeparatorVisibility =>
            (GetPickablePlanningTextPipeRows().Count > 0 ||
             CanEditSelectedTextAnnotation() ||
             CanUnlinkSelectedTextAnnotation() ||
             CanEraseOrphanTextAnnotations() ||
             CanLinkOrphanTextToNearestPipe() ||
             CanPickPipeForOrphanText())
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        /// <summary>
        /// 获取当前右键目标行中可删除或反绑的“孤立/超距/多余规划文字标注”行（CHKATTR 规划文字模式、未归档且实体为有效 DBText/MText，BUG-22）。
        /// </summary>
        public IReadOnlyList<PipeRowVm> GetFixableOrphanTextRows()
        {
            var result = new List<PipeRowVm>();
            foreach (PipeRowVm row in GetActionTargetRows())
            {
                if (row?.SourceIssue == null ||
                    row.SourceIssue.Status == IssueReviewStatus.Resolved ||
                    !string.Equals(row.SourceIssue.RuleId, MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) ||
                    !IsPlanningTextIssueRow(row) ||
                    !IsOrphanAttachmentRow(row))
                {
                    continue;
                }

                ObjectId id = row.TargetObjectId;
                if (id.IsNull || !id.IsValid || id.IsErased)
                    continue;

                string dxfName;
                try { dxfName = id.ObjectClass?.DxfName ?? string.Empty; }
                catch { continue; }

                if (string.Equals(dxfName, "TEXT", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(dxfName, "MTEXT", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(row);
                }
            }

            return result;
        }

        public bool CanEraseOrphanTextAnnotations() => GetFixableOrphanTextRows().Count > 0;

        public System.Windows.Visibility EraseOrphanTextAnnotationsVisibility =>
            CanEraseOrphanTextAnnotations()
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public string EraseOrphanTextAnnotationsHeader
        {
            get
            {
                int count = GetFixableOrphanTextRows().Count;
                return count > 1
                    ? $"批量删除选中多余标注 (共 {count} 项)"
                    : "删除该多余标注";
            }
        }

        /// <summary>
        /// 当单选孤立/多余文字标注行时，解析其最近参考规划管线（用于“关联至最近管线 [句柄]”一键反绑，BUG-22）。
        /// </summary>
        public bool TryGetSingleOrphanTextNearestPipe(
            out PipeRowVm orphanRow,
            out ObjectId textId,
            out ObjectId nearestPipeId,
            out string nearestPipeHandle,
            out double distToCurve)
        {
            orphanRow = null;
            textId = ObjectId.Null;
            nearestPipeId = ObjectId.Null;
            nearestPipeHandle = string.Empty;
            distToCurve = double.MaxValue;

            var rows = GetFixableOrphanTextRows();
            if (rows.Count != 1)
                return false;

            PipeRowVm row = rows[0];
            ObjectId candPipeId = ObjectId.Null;
            string candPipeHandle = string.Empty;
            double candDist = double.MaxValue;

            if (row.SourceIssue.RulePayload is PipeAttachmentMatchItem pm)
            {
                if (pm.Pipe != null && !pm.Pipe.PipeId.IsNull)
                {
                    candPipeId = pm.Pipe.PipeId;
                    candPipeHandle = pm.Pipe.Handle ?? string.Empty;
                }
                candDist = pm.DistanceToCurve;
            }

            if (candPipeId.IsNull &&
                row.SourceIssue.RelatedObjectIds != null &&
                row.SourceIssue.RelatedObjectIds.Count > 0)
            {
                candPipeId = row.SourceIssue.RelatedObjectIds[0];
            }

            if (candPipeId.IsNull || !candPipeId.IsValid || candPipeId.IsErased || candPipeId == row.TargetObjectId)
                return false;

            string dxfName;
            try { dxfName = candPipeId.ObjectClass?.DxfName ?? string.Empty; }
            catch { return false; }

            if (!string.Equals(dxfName, "LWPOLYLINE", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(dxfName, "POLYLINE", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(dxfName, "LINE", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(dxfName, "ARC", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(dxfName, "SPLINE", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            orphanRow = row;
            textId = row.TargetObjectId;
            nearestPipeId = candPipeId;
            nearestPipeHandle = !string.IsNullOrWhiteSpace(candPipeHandle)
                ? candPipeHandle
                : candPipeId.Handle.ToString();
            distToCurve = candDist;
            return true;
        }

        public bool CanLinkOrphanTextToNearestPipe() =>
            TryGetSingleOrphanTextNearestPipe(out _, out _, out _, out _, out _);

        public System.Windows.Visibility LinkOrphanTextToNearestPipeVisibility =>
            CanLinkOrphanTextToNearestPipe()
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public string LinkOrphanTextToNearestPipeHeader
        {
            get
            {
                if (!TryGetSingleOrphanTextNearestPipe(out _, out _, out _, out string pipeHandle, out double dist))
                    return "关联至最近管线";
                string distPart = dist >= 0 && dist < 1e6 ? $" (距{dist:F1}m)" : string.Empty;
                return $"关联至最近管线 [{pipeHandle}]{distPart}";
            }
        }

        public bool CanPickPipeForOrphanText() => GetFixableOrphanTextRows().Count == 1;

        public System.Windows.Visibility PickPipeForOrphanTextVisibility =>
            CanPickPipeForOrphanText()
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public string PickPipeForOrphanTextHeader =>
            CanLinkOrphanTextToNearestPipe()
                ? "图面拾取其他管线关联..."
                : "图面拾取管线关联...";

        /// <summary>
        /// 判断当前单选右键目标行是否可唯一解析到一个规划文字标注实体（DBText / MText）用于就地修改文字内容：
        /// 1. 孤立文字标注行（目标图元本身即 DBText/MText）；
        /// 2. 不规范文字标注行（即使同时存在多候选，优先定位其中不规范的标注实体）；
        /// 3. 仅有唯一明确关联文字标注的规划管线行（含已修复回显行）。
        /// 对含多个正常候选标注的歧义行（如 105）保持隐藏，避免菜单干扰。
        /// </summary>
        public bool TryGetSingleEditableTextAnnotation(
            out PipeRowVm targetRow,
            out ObjectId textId,
            out string textHandle,
            out ObjectId associatedPipeId)
        {
            targetRow = null;
            textId = ObjectId.Null;
            textHandle = string.Empty;
            associatedPipeId = ObjectId.Null;

            var rows = GetActionTargetRows();
            if (rows.Count != 1)
                return false;

            PipeRowVm row = rows[0];
            if (row?.SourceIssue == null)
                return false;

            bool isMatchGroupPlanText =
                string.Equals(row.SourceIssue.RuleId, MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) &&
                IsPlanningTextIssueRow(row);
            bool isMaintMatchGroupShortCircuit =
                string.Equals(row.SourceIssue.RuleId, MaintainPipeService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) &&
                row.SourceIssue.RulePayload is MaintenanceIssuePayload mp &&
                string.Equals(mp.PreconditionStage, MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase);

            if (!isMatchGroupPlanText && !isMaintMatchGroupShortCircuit)
                return false;

            ObjectId resolvedTextId = ObjectId.Null;
            ObjectId resolvedPipeId = ObjectId.Null;

            if (IsOrphanAttachmentRow(row))
            {
                resolvedTextId = row.TargetObjectId;
                if (row.SourceIssue.RelatedObjectIds != null && row.SourceIssue.RelatedObjectIds.Count > 0)
                {
                    resolvedPipeId = row.SourceIssue.RelatedObjectIds[0];
                }
            }
            else
            {
                resolvedPipeId = row.TargetObjectId;
                PipeAttachmentMatchItem pm = TryGetTextMatchPayload(row);
                if (pm != null)
                {
                    var validCandidates = new List<TextAnnotationCandidate>();
                    if (pm.CandidateTextAnnotations != null)
                    {
                        var seen = new HashSet<ObjectId>();
                        foreach (var cand in pm.CandidateTextAnnotations)
                        {
                            if (cand != null &&
                                !cand.AttachmentId.IsNull &&
                                cand.AttachmentId.IsValid &&
                                !cand.AttachmentId.IsErased &&
                                seen.Add(cand.AttachmentId))
                            {
                                validCandidates.Add(cand);
                            }
                        }
                    }

                    bool matchedIsIrregular =
                        pm.MatchedAttachment?.Attributes != null &&
                        pm.MatchedAttachment.Attributes.ContainsKey("IRREGULAR_LABEL");

                    var firstIrregular = validCandidates.FirstOrDefault(c => c.IsIrregular);
                    if (firstIrregular != null)
                    {
                        resolvedTextId = firstIrregular.AttachmentId;
                    }
                    else if (matchedIsIrregular &&
                             pm.MatchedAttachment != null &&
                             !pm.MatchedAttachment.AttachmentId.IsNull &&
                             pm.MatchedAttachment.AttachmentId.IsValid &&
                             !pm.MatchedAttachment.AttachmentId.IsErased)
                    {
                        resolvedTextId = pm.MatchedAttachment.AttachmentId;
                    }
                    else if (row.SourceIssue.Status == IssueReviewStatus.Resolved &&
                             pm.MatchedAttachment != null &&
                             !pm.MatchedAttachment.AttachmentId.IsNull &&
                             pm.MatchedAttachment.AttachmentId.IsValid &&
                             !pm.MatchedAttachment.AttachmentId.IsErased)
                    {
                        resolvedTextId = pm.MatchedAttachment.AttachmentId;
                    }
                }

                if (resolvedTextId.IsNull &&
                    row.SourceIssue.Status == IssueReviewStatus.Resolved &&
                    row.SourceIssue.RelatedObjectIds != null &&
                    row.SourceIssue.RelatedObjectIds.Count == 1)
                {
                    resolvedTextId = row.SourceIssue.RelatedObjectIds[0];
                }
            }

            if (resolvedTextId.IsNull || !resolvedTextId.IsValid || resolvedTextId.IsErased)
                return false;

            string dxfName;
            try
            {
                dxfName = resolvedTextId.ObjectClass?.DxfName ?? string.Empty;
            }
            catch
            {
                return false;
            }

            if (!string.Equals(dxfName, "TEXT", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(dxfName, "MTEXT", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            targetRow = row;
            textId = resolvedTextId;
            textHandle = resolvedTextId.Handle.ToString();
            associatedPipeId = resolvedPipeId;
            return true;
        }

        public bool CanEditSelectedTextAnnotation() =>
            TryGetSingleEditableTextAnnotation(out _, out _, out _, out _);

        /// <summary>
        /// 获取当前右键目标行中已通过 XData（PIPE_FLOW_ARROW）持久化关联了流向箭头的 CHKFLOW 管线行（BUG-16）。
        /// </summary>
        public IReadOnlyList<PipeRowVm> GetUnlinkableFlowArrowPipeRows()
        {
            var candidates = GetActionTargetRows()
                .Where(r => r?.SourceIssue != null &&
                            string.Equals(r.SourceIssue.RuleId, FlowArrowService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) &&
                            !r.TargetObjectId.IsNull &&
                            r.TargetObjectId.IsValid &&
                            !r.TargetObjectId.IsErased)
                .ToList();
            if (candidates.Count == 0)
                return Array.Empty<PipeRowVm>();

            AcadDb.Database db = candidates[0].TargetObjectId.Database ?? _activeDatabase;
            if (db == null || db.IsDisposed)
                return Array.Empty<PipeRowVm>();

            var result = new List<PipeRowVm>(candidates.Count);
            try
            {
                using (var tr = db.TransactionManager.StartOpenCloseTransaction())
                {
                    foreach (var row in candidates)
                    {
                        if (row.TargetObjectId.Database != db)
                            continue;
                        var ent = tr.GetObject(row.TargetObjectId, AcadDb.OpenMode.ForRead, false) as AcadDb.Entity;
                        if (ent == null || ent.IsErased)
                            continue;
                        string pinned = FlowArrowService.ReadLinkedArrowHandleFromXData(ent);
                        if (!string.IsNullOrWhiteSpace(pinned))
                        {
                            result.Add(row);
                        }
                    }
                }
            }
            catch
            {
                // 忽略只读探测异常
            }

            return result;
        }

        public bool CanUnlinkSelectedFlowArrow() => GetUnlinkableFlowArrowPipeRows().Count > 0;

        /// <summary>
        /// 获取当前右键目标行中支持“图面拾取流向箭头关联 / 改绑”的 CHKFLOW 管线行（覆盖 3.4 无匹配/超距超角箭头及已关联改绑）。
        /// </summary>
        public IReadOnlyList<PipeRowVm> GetPickableFlowArrowPipeRows()
        {
            return GetActionTargetRows()
                .Where(r => r?.SourceIssue != null &&
                            string.Equals(r.SourceIssue.RuleId, FlowArrowService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) &&
                            !r.TargetObjectId.IsNull &&
                            r.TargetObjectId.IsValid &&
                            !r.TargetObjectId.IsErased)
                .ToList();
        }

        public bool CanPickFlowArrowToLink() => GetPickableFlowArrowPipeRows().Count > 0;

        private static string FormatTextCandidateSummary(TextAnnotationCandidate cand, bool includeDistance)
        {
            if (cand == null)
                return string.Empty;

            string textPart = string.IsNullOrWhiteSpace(cand.LabelText)
                ? string.Empty
                : $" '{cand.LabelText.Trim()}'";
            string distPart = includeDistance && cand.DistanceToCurve > 0 && cand.DistanceToCurve < 1e6
                ? $" (距{cand.DistanceToCurve:F1}m)"
                : string.Empty;
            string irregPart = cand.IsIrregular ? " [不规范]" : string.Empty;
            return $"[{cand.Handle}]{textPart}{distPart}{irregPart}";
        }

        private void RefreshTextAnnotationLinkMenuState()
        {
            _textAnnotationLinkOptions.Clear();
            var cands = GetSingleRowTextAnnotationCandidates();
            if (cands.Count >= 2)
            {
                foreach (TextAnnotationCandidate cand in cands)
                {
                    ObjectId targetAttId = cand.AttachmentId;
                    string label = FormatTextCandidateSummary(cand, includeDistance: true);
                    _textAnnotationLinkOptions.Add(new TextAnnotationMenuOptionVm(
                        label,
                        targetAttId,
                        cand.Handle,
                        () => LinkSelectedPipesToTextAnnotation(targetAttId)));
                }
            }

            OnPropertyChanged(nameof(SingleDirectTextLinkVisibility));
            OnPropertyChanged(nameof(SingleDirectTextLinkHeader));
            OnPropertyChanged(nameof(SubmenuTextLinkVisibility));
            OnPropertyChanged(nameof(PickTextLinkMenuVisibility));
            OnPropertyChanged(nameof(PickTextLinkMenuHeader));
            OnPropertyChanged(nameof(EditTextAnnotationMenuVisibility));
            OnPropertyChanged(nameof(EditTextAnnotationMenuHeader));
            OnPropertyChanged(nameof(LinkOrphanTextToNearestPipeVisibility));
            OnPropertyChanged(nameof(LinkOrphanTextToNearestPipeHeader));
            OnPropertyChanged(nameof(PickPipeForOrphanTextVisibility));
            OnPropertyChanged(nameof(PickPipeForOrphanTextHeader));
            OnPropertyChanged(nameof(EraseOrphanTextAnnotationsVisibility));
            OnPropertyChanged(nameof(EraseOrphanTextAnnotationsHeader));
            OnPropertyChanged(nameof(UnlinkTextAnnotationMenuVisibility));
            OnPropertyChanged(nameof(UnlinkTextAnnotationMenuHeader));
            OnPropertyChanged(nameof(TextLinkSeparatorVisibility));
        }

        private void ExecuteLinkSingleDirectText()
        {
            var cands = GetSingleRowTextAnnotationCandidates();
            if (cands.Count != 1)
                return;

            LinkSelectedPipesToTextAnnotation(cands[0].AttachmentId);
        }

        private void ExecutePickTextAnnotationToLink()
        {
            var rows = GetPickablePlanningTextPipeRows();
            if (rows.Count == 0 || ConfigManager.IsHeadlessOrSuppressedUi)
                return;

            var doc = AcadApp.DocumentManager?.MdiActiveDocument;
            if (doc?.Editor == null)
                return;

            ClearCadSelection();

            try
            {
                try { AcadApp.MainWindow?.Focus(); } catch { }
                string prompt = rows.Count == 1
                    ? $"\n请选择要关联至管线 [{rows[0].Id}] 的规划文字标注: "
                    : $"\n请选择要批量关联至所选 {rows.Count} 条管线的共享文字标注: ";

                var peo = new Autodesk.AutoCAD.EditorInput.PromptEntityOptions(prompt);
                peo.SetRejectMessage("\n请选择有效的规划文字标注（单行文字 DBText 或多行文字 MText）。");
                peo.AddAllowedClass(typeof(DBText), exactMatch: false);
                peo.AddAllowedClass(typeof(MText), exactMatch: false);
                peo.AllowNone = false;

                var res = doc.Editor.GetEntity(peo);
                if (res.Status != Autodesk.AutoCAD.EditorInput.PromptStatus.OK || res.ObjectId.IsNull)
                {
                    StatusText = "已取消图面拾取文字标注";
                    return;
                }

                LinkSelectedPipesToTextAnnotation(res.ObjectId, doc.Database);
            }
            catch (Exception ex)
            {
                StatusText = $"图面拾取文字标注失败：{ex.Message}";
            }
        }

        /// <summary>
        /// 将当前选中规划管线（单条或多条）通过管线侧单向 XData 关联至指定共享文字标注（不建 Group、不抢占相邻管线、支持 Ctrl+Z 撤销）。
        /// </summary>
        public void LinkSelectedPipesToTextAnnotation(ObjectId targetTextId, Autodesk.AutoCAD.DatabaseServices.Database explicitDb = null)
        {
            if (targetTextId.IsNull || !targetTextId.IsValid || targetTextId.IsErased)
            {
                StatusText = "所选文字标注已失效或被删除，无法关联";
                return;
            }

            var targetRows = GetPickablePlanningTextPipeRows();
            if (targetRows.Count == 0)
                return;

            bool triggeredFromMaintRule = targetRows.All(r =>
                string.Equals(r?.SourceIssue?.RuleId, MaintainPipeService.DefaultRuleId, StringComparison.OrdinalIgnoreCase));

            var attrRowsByPipeId = new Dictionary<ObjectId, List<(PipeRowVm Row, CheckIssueItem BeforeSnapshot)>>(targetRows.Count);
            var batchItems = new List<(ObjectId PipeId, CheckIssueItem BeforeSnapshot)>(targetRows.Count);
            var seenPipes = new HashSet<ObjectId>();

            foreach (PipeRowVm row in targetRows)
            {
                ObjectId pipeId = row.TargetObjectId;
                if (pipeId.IsNull || !pipeId.IsValid || pipeId.IsErased || pipeId == targetTextId)
                    continue;

                // 同时捕获同一 pipeId 下已存在的 CHKATTR 行，使无论从 CHKATTR 还是 CHKRULE 触发关联都保持两边同步与完整可逆
                if (!attrRowsByPipeId.TryGetValue(pipeId, out var attrRowList))
                {
                    attrRowList = new List<(PipeRowVm, CheckIssueItem)>();
                    attrRowsByPipeId[pipeId] = attrRowList;
                }

                if (string.Equals(row.SourceIssue?.RuleId, MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
                {
                    if (!attrRowList.Any(x => ReferenceEquals(x.Row, row)))
                    {
                        attrRowList.Add((row, row.SourceIssue.CloneSnapshot()));
                    }
                }
                else if (_objectIdToRowsMap.TryGetValue(pipeId, out var siblingRows) && siblingRows != null)
                {
                    foreach (PipeRowVm sib in siblingRows)
                    {
                        if (sib?.SourceIssue != null &&
                            string.Equals(sib.SourceIssue.RuleId, MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) &&
                            sib.SourceIssue.Status != IssueReviewStatus.Resolved &&
                            !attrRowList.Any(x => ReferenceEquals(x.Row, sib)))
                        {
                            attrRowList.Add((sib, sib.SourceIssue.CloneSnapshot()));
                        }
                    }
                }

                if (seenPipes.Add(pipeId))
                {
                    CheckIssueItem snapshot = attrRowList.Count > 0
                        ? attrRowList[0].BeforeSnapshot.CloneSnapshot()
                        : row.SourceIssue.CloneSnapshot();
                    batchItems.Add((pipeId, snapshot));
                }
            }

            if (batchItems.Count == 0)
                return;

            Autodesk.AutoCAD.DatabaseServices.Database targetDb = explicitDb
                ?? _activeDatabase
                ?? targetTextId.Database
                ?? batchItems[0].PipeId.Database
                ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;

            ClearCadSelection();

            var op = new LinkPipeTextAnnotationOperation(
                batchItems,
                targetTextId,
                (restoredList, isUndo) =>
                {
                    if (restoredList != null && restoredList.Count > 0)
                    {
                        var affectedIds = new List<ObjectId>(restoredList.Count + 1) { targetTextId };
                        var session = targetDb != null ? DocumentSessionManager.GetOrCreateSession(targetDb) : DocumentSessionManager.GetActiveSession();

                        foreach (var item in restoredList)
                        {
                            affectedIds.Add(item.PipeId);
                            if (attrRowsByPipeId.TryGetValue(item.PipeId, out var matchedAttrRows))
                            {
                                foreach (var pair in matchedAttrRows)
                                {
                                    CheckIssueItem targetSnap = isUndo
                                        ? pair.BeforeSnapshot?.CloneSnapshot()
                                        : item.Snapshot?.CloneSnapshot();
                                    if (targetSnap != null)
                                    {
                                        ApplyIssueSnapshotToRow(pair.Row, targetSnap, refreshTreeAndFilter: false);
                                        if (session != null && !string.IsNullOrWhiteSpace(targetSnap.IssueId))
                                        {
                                            session.IssuesById[targetSnap.IssueId] = targetSnap;
                                        }
                                    }
                                }
                            }
                        }

                        PaletteRefreshManager.SuppressIds(affectedIds);
                        SyncRelatedMaintenanceRowsAfterPlanEdit(targetDb, affectedIds);
                        GraphicManager.ClearAuxiliaryGraphics();
                        UpdateTreeCounts();
                        RefreshFilter();
                    }
                },
                targetDatabase: targetDb);

            DispatchUndoableOperation(targetDb, op, () =>
            {
                string textDesc = string.IsNullOrWhiteSpace(op.LinkedTextDisplay)
                    ? $"[{op.LinkedTextHandle}]"
                    : $"[{op.LinkedTextHandle}] '{op.LinkedTextDisplay}'";

                if (triggeredFromMaintRule)
                {
                    StatusText = batchItems.Count == 1
                        ? $"已关联管线 [{targetRows[0].Id}] 至共享文字标注 {textDesc}，并自动重算业务规则"
                        : $"已批量关联 {batchItems.Count} 条管线至共享文字标注 {textDesc}，并自动重算业务规则";
                }
                else
                {
                    StatusText = batchItems.Count == 1
                        ? $"已关联管线 [{targetRows[0].Id}] 至共享文字标注 {textDesc}，并归档至【已修复】"
                        : $"已批量关联 {batchItems.Count} 条管线至共享文字标注 {textDesc}，并归档至【已修复】";
                }
            });
        }

        /// <summary>
        /// 解除当前选中规划管线（单条或多条）的文字标注持久化关联（清除 PIPE_TEXT_LINK / 兼容旧 PIPE_CHECK_LINK），
        /// 立即重检恢复至【待核查】并同步刷新 CHKRULE 与属性编辑面板，支持 Ctrl+Z 撤销（BUG-16）。
        /// </summary>
        public void UnlinkSelectedPipesTextAnnotation(Autodesk.AutoCAD.DatabaseServices.Database explicitDb = null)
        {
            var targetRows = GetUnlinkableTextPipeRows();
            if (targetRows.Count == 0)
                return;

            var pipeIds = targetRows
                .Select(r => r.TargetObjectId)
                .Where(id => !id.IsNull && id.IsValid && !id.IsErased)
                .Distinct()
                .ToList();
            if (pipeIds.Count == 0)
                return;

            Autodesk.AutoCAD.DatabaseServices.Database targetDb = explicitDb
                ?? _activeDatabase
                ?? pipeIds[0].Database
                ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;

            ClearCadSelection();

            var op = new UnlinkPipeTextAnnotationOperation(
                pipeIds,
                (touchedIds, isUndo) =>
                {
                    var session = targetDb != null ? DocumentSessionManager.TryGetSession(targetDb) : DocumentSessionManager.GetActiveSession();
                    if (session != null)
                    {
                        UpdateFromIssueItems(session.GetAllIssueItems(), isIncremental: true);
                    }
                    if (touchedIds != null && touchedIds.Count > 0)
                    {
                        SyncRelatedMaintenanceRowsAfterPlanEdit(targetDb, touchedIds);
                    }
                    GraphicManager.ClearAuxiliaryGraphics();
                },
                targetDatabase: targetDb);

            DispatchUndoableOperation(targetDb, op, () =>
            {
                StatusText = pipeIds.Count == 1
                    ? $"已解除管线 [{targetRows[0].Id}] 的关联标注并重新核查"
                    : $"已批量解除 {pipeIds.Count} 条管线的关联标注并重新核查";
            });
        }

        /// <summary>
        /// 右键弹出“修改文字标注”轻量对话框，就地修改 DBText / MText 内容并自动触发增量核查与跨面板联动。
        /// </summary>
        public void ExecuteEditTextAnnotation(AcadDb.Database explicitDb = null)
        {
            if (!TryGetSingleEditableTextAnnotation(out PipeRowVm row, out ObjectId textId, out string textHandle, out ObjectId associatedPipeId))
                return;

            AcadDb.Database targetDb = explicitDb
                ?? textId.Database
                ?? _activeDatabase
                ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (targetDb == null || targetDb.IsDisposed)
                return;

            string currentRawText = string.Empty;
            string displayInitialText = string.Empty;
            string textLayer = string.Empty;

            try
            {
                using (var tr = targetDb.TransactionManager.StartOpenCloseTransaction())
                {
                    var ent = tr.GetObject(textId, AcadDb.OpenMode.ForRead, false) as AcadDb.Entity;
                    if (ent == null || ent.IsErased)
                    {
                        StatusText = $"文字标注 [{textHandle}] 已失效或被删除";
                        return;
                    }

                    textLayer = ent.Layer ?? string.Empty;
                    if (ent is DBText dbText)
                    {
                        currentRawText = dbText.TextString ?? string.Empty;
                        displayInitialText = currentRawText;
                    }
                    else if (ent is MText mText)
                    {
                        currentRawText = mText.Contents ?? string.Empty;
                        displayInitialText = PipeLabelParser.CleanCadText(currentRawText);
                        if (string.IsNullOrWhiteSpace(displayInitialText))
                            displayInitialText = currentRawText;
                    }
                    else
                    {
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                StatusText = $"读取文字标注 [{textHandle}] 失败：{ex.Message}";
                return;
            }

            if (ConfigManager.IsHeadlessOrSuppressedUi)
                return;

            string pipeHandle = !associatedPipeId.IsNull && associatedPipeId.IsValid
                ? associatedPipeId.Handle.ToString()
                : string.Empty;

            var dlg = new TextAnnotationEditWindow(textHandle, textLayer, displayInitialText, pipeHandle);
            bool? dialogResult = null;
            try
            {
                dialogResult = AcadApp.ShowModalWindow(dlg);
            }
            catch
            {
                dialogResult = dlg.ShowDialog();
            }

            if (dialogResult != true)
                return;

            string nextText = (dlg.EditedText ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(nextText))
                return;

            if (string.Equals(nextText, currentRawText.Trim(), StringComparison.Ordinal))
            {
                StatusText = $"文字标注 [{textHandle}] 内容未变化";
                return;
            }

            var relatedPipes = !associatedPipeId.IsNull ? new[] { associatedPipeId } : null;
            EditTextAnnotationValue(textId, nextText, relatedPipes, targetDb);
        }

        /// <summary>
        /// 可逆地将指定文字标注（DBText / MText）修改为新内容，并立即触发 CHKATTR / CHKRULE / PIPEATTR 同步刷新（支持 Ctrl+Z / Ctrl+Y）。
        /// </summary>
        public EditTextAnnotationOperation EditTextAnnotationValue(
            ObjectId textId,
            string newText,
            IEnumerable<ObjectId> relatedPipeIds = null,
            AcadDb.Database explicitDb = null)
        {
            if (textId.IsNull || !textId.IsValid || textId.IsErased || string.IsNullOrWhiteSpace(newText))
                return null;

            AcadDb.Database targetDb = explicitDb
                ?? textId.Database
                ?? _activeDatabase
                ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (targetDb == null || targetDb.IsDisposed)
                return null;

            ClearCadSelection();

            var op = new EditTextAnnotationOperation(
                textId,
                newText,
                relatedPipeIds,
                (touchedIds, isUndo) =>
                {
                    var session = DocumentSessionManager.TryGetSession(targetDb) ?? DocumentSessionManager.GetActiveSession();
                    if (session != null)
                    {
                        UpdateFromIssueItems(session.GetAllIssueItems(), isIncremental: true);
                    }
                    if (touchedIds != null && touchedIds.Count > 0)
                    {
                        SyncRelatedMaintenanceRowsAfterPlanEdit(targetDb, touchedIds);
                    }
                    GraphicManager.ClearAuxiliaryGraphics();
                },
                targetDatabase: targetDb);

            DispatchUndoableOperation(targetDb, op, () =>
            {
                StatusText = $"已将文字标注 [{op.TextHandle}] 修改为 '{op.NewText}' 并自动重新核查";
            });
            return op;
        }

        private void ExecuteLinkOrphanTextToNearestPipe()
        {
            if (!TryGetSingleOrphanTextNearestPipe(out PipeRowVm orphanRow, out ObjectId textId, out ObjectId nearestPipeId, out _, out _))
                return;

            LinkOrphanTextToPipe(textId, nearestPipeId, orphanRow);
        }

        private void ExecutePickPipeForOrphanText()
        {
            var rows = GetFixableOrphanTextRows();
            if (rows.Count != 1 || ConfigManager.IsHeadlessOrSuppressedUi)
                return;

            var doc = AcadApp.DocumentManager?.MdiActiveDocument;
            if (doc?.Editor == null)
                return;

            PipeRowVm orphanRow = rows[0];
            ObjectId textId = orphanRow.TargetObjectId;
            ClearCadSelection();

            try
            {
                try { AcadApp.MainWindow?.Focus(); } catch { }
                var peo = new Autodesk.AutoCAD.EditorInput.PromptEntityOptions(
                    $"\n请选择要关联文字标注 [{orphanRow.Id}] 的目标管线: ");
                peo.SetRejectMessage("\n请选择有效的管线图元（多段线或直线）。");
                peo.AddAllowedClass(typeof(Curve), exactMatch: false);
                peo.AllowNone = false;

                var res = doc.Editor.GetEntity(peo);
                if (res.Status != Autodesk.AutoCAD.EditorInput.PromptStatus.OK || res.ObjectId.IsNull)
                {
                    StatusText = "已取消图面拾取管线";
                    return;
                }

                LinkOrphanTextToPipe(textId, res.ObjectId, orphanRow, doc.Database);
            }
            catch (Exception ex)
            {
                StatusText = $"图面拾取管线失败：{ex.Message}";
            }
        }

        /// <summary>
        /// 将孤立/超距/多余规划文字标注反向关联至指定管线（在目标管线写入单向 PIPE_TEXT_LINK，
        /// 同步归档该孤立标注行并联动更新目标管线的 CHKATTR / CHKRULE / PIPEATTR，支持原生 Ctrl+Z / Ctrl+Y，BUG-22）。
        /// </summary>
        public void LinkOrphanTextToPipe(
            ObjectId textId,
            ObjectId targetPipeId,
            PipeRowVm explicitOrphanRow = null,
            AcadDb.Database explicitDb = null)
        {
            if (textId.IsNull || !textId.IsValid || textId.IsErased)
            {
                StatusText = "目标文字标注已失效或被删除，无法关联";
                return;
            }
            if (targetPipeId.IsNull || !targetPipeId.IsValid || targetPipeId.IsErased || targetPipeId == textId)
            {
                StatusText = "目标管线已失效，无法关联文字标注";
                return;
            }

            PipeRowVm orphanRow = explicitOrphanRow;
            if (orphanRow == null && _objectIdToRowsMap.TryGetValue(textId, out var textRows) && textRows != null)
            {
                orphanRow = textRows.FirstOrDefault(r =>
                    r?.SourceIssue != null &&
                    string.Equals(r.SourceIssue.RuleId, MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) &&
                    IsOrphanAttachmentRow(r));
            }
            CheckIssueItem orphanBeforeSnapshot = orphanRow?.SourceIssue?.CloneSnapshot();

            var pipeAttrRows = new List<(PipeRowVm Row, CheckIssueItem BeforeSnapshot)>();
            if (_objectIdToRowsMap.TryGetValue(targetPipeId, out var siblingRows) && siblingRows != null)
            {
                foreach (PipeRowVm sib in siblingRows)
                {
                    if (sib?.SourceIssue != null &&
                        string.Equals(sib.SourceIssue.RuleId, MatchGroupService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) &&
                        !IsOrphanAttachmentRow(sib) &&
                        !pipeAttrRows.Any(x => ReferenceEquals(x.Row, sib)))
                    {
                        pipeAttrRows.Add((sib, sib.SourceIssue.CloneSnapshot()));
                    }
                }
            }

            CheckIssueItem pipeBeforeSnapshot = pipeAttrRows.Count > 0
                ? pipeAttrRows[0].BeforeSnapshot?.CloneSnapshot()
                : null;

            var batchItems = new List<(ObjectId PipeId, CheckIssueItem BeforeSnapshot)>
            {
                (targetPipeId, pipeBeforeSnapshot)
            };

            AcadDb.Database targetDb = explicitDb
                ?? _activeDatabase
                ?? targetPipeId.Database
                ?? textId.Database
                ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;

            string textHandle = textId.Handle.ToString();
            string pipeHandle = targetPipeId.Handle.ToString();

            ClearCadSelection();

            var op = new LinkPipeTextAnnotationOperation(
                batchItems,
                textId,
                (restoredList, isUndo) =>
                {
                    var affectedIds = new List<ObjectId> { textId, targetPipeId };
                    var session = targetDb != null
                        ? DocumentSessionManager.GetOrCreateSession(targetDb)
                        : DocumentSessionManager.GetActiveSession();

                    if (orphanRow != null && orphanBeforeSnapshot != null)
                    {
                        CheckIssueItem orphanTargetSnap;
                        if (isUndo)
                        {
                            orphanTargetSnap = orphanBeforeSnapshot.CloneSnapshot();
                        }
                        else
                        {
                            orphanTargetSnap = orphanBeforeSnapshot.CloneSnapshot();
                            orphanTargetSnap.Status = IssueReviewStatus.Resolved;
                            orphanTargetSnap.Description = $"已将文字标注 [{textHandle}] 关联至管线 [{pipeHandle}]";
                            orphanTargetSnap.Remark = $"已关联至管线 [{pipeHandle}]（已修复，可右键对管线解除或按 Ctrl+Z 撤销）";
                            orphanTargetSnap.RelatedObjectIds = new List<ObjectId> { targetPipeId };
                            orphanTargetSnap.PossibleMatches = new List<MatchItem>();
                        }

                        ApplyIssueSnapshotToRow(orphanRow, orphanTargetSnap, refreshTreeAndFilter: false);
                        if (session != null && !string.IsNullOrWhiteSpace(orphanTargetSnap.IssueId))
                        {
                            session.IssuesById[orphanTargetSnap.IssueId] = orphanTargetSnap;
                        }
                    }

                    if (restoredList != null && pipeAttrRows.Count > 0)
                    {
                        var pipeItem = restoredList.FirstOrDefault(x => x.PipeId == targetPipeId);
                        foreach (var pair in pipeAttrRows)
                        {
                            CheckIssueItem targetSnap = isUndo
                                ? pair.BeforeSnapshot?.CloneSnapshot()
                                : pipeItem.Snapshot?.CloneSnapshot();
                            if (targetSnap != null)
                            {
                                ApplyIssueSnapshotToRow(pair.Row, targetSnap, refreshTreeAndFilter: false);
                                if (session != null && !string.IsNullOrWhiteSpace(targetSnap.IssueId))
                                {
                                    session.IssuesById[targetSnap.IssueId] = targetSnap;
                                }
                            }
                        }
                    }

                    PaletteRefreshManager.SuppressIds(affectedIds);
                    SyncRelatedMaintenanceRowsAfterPlanEdit(targetDb, affectedIds);
                    GraphicManager.ClearAuxiliaryGraphics();
                    UpdateTreeCounts();
                    RefreshFilter();
                },
                targetDatabase: targetDb);

            DispatchUndoableOperation(targetDb, op, () =>
            {
                string textDesc = string.IsNullOrWhiteSpace(op.LinkedTextDisplay)
                    ? $"[{op.LinkedTextHandle}]"
                    : $"[{op.LinkedTextHandle}] '{op.LinkedTextDisplay}'";
                StatusText = $"已将文字标注 {textDesc} 关联至管线 [{pipeHandle}]，并归档至【已修复】";
            });
        }

        /// <summary>
        /// 一键删除选中的孤立/超距/多余规划文字标注（支持单条与批量及 AutoCAD 原生 Ctrl+Z / Ctrl+Y 完整恢复，BUG-22）。
        /// </summary>
        public void EraseSelectedOrphanTextAnnotations(AcadDb.Database explicitDb = null)
        {
            var targetRows = GetFixableOrphanTextRows();
            if (targetRows.Count == 0)
                return;

            var rowsByEntityId = new Dictionary<ObjectId, List<(PipeRowVm Row, CheckIssueItem BeforeSnapshot)>>(targetRows.Count);
            var batchItems = new List<(ObjectId EntityId, CheckIssueItem BeforeSnapshot)>(targetRows.Count);
            var seenIds = new HashSet<ObjectId>();

            foreach (PipeRowVm row in targetRows)
            {
                ObjectId id = row.TargetObjectId;
                if (id.IsNull || !id.IsValid || id.IsErased)
                    continue;

                CheckIssueItem snapshot = row.SourceIssue.CloneSnapshot();
                if (!rowsByEntityId.TryGetValue(id, out var rowList))
                {
                    rowList = new List<(PipeRowVm, CheckIssueItem)>();
                    rowsByEntityId[id] = rowList;
                }
                rowList.Add((row, snapshot));

                if (seenIds.Add(id))
                {
                    batchItems.Add((id, snapshot));
                }
            }

            if (batchItems.Count == 0)
                return;

            if (batchItems.Count >= 2 && !ConfigManager.IsHeadlessOrSuppressedUi)
            {
                bool confirmed = CadDialogService.ShowConfirmation(
                    $"即将从当前图纸删除选中的 {batchItems.Count} 个多余文字标注。\n删除后可随时按 Ctrl+Z 撤销恢复，是否继续？",
                    "批量删除多余标注确认",
                    MessageBoxType.Warning);
                if (!confirmed)
                {
                    StatusText = "已取消批量删除多余标注操作";
                    return;
                }
            }

            AcadDb.Database targetDb = explicitDb
                ?? _activeDatabase
                ?? batchItems[0].EntityId.Database
                ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;

            ClearCadSelection();

            var op = new EraseOrphanTextAnnotationsOperation(
                batchItems,
                (restoredList, isUndo) =>
                {
                    if (restoredList != null && restoredList.Count > 0)
                    {
                        var affectedIds = new List<ObjectId>(restoredList.Count);
                        var session = targetDb != null
                            ? DocumentSessionManager.GetOrCreateSession(targetDb)
                            : DocumentSessionManager.GetActiveSession();

                        foreach (var item in restoredList)
                        {
                            affectedIds.Add(item.EntityId);
                            if (rowsByEntityId.TryGetValue(item.EntityId, out var matchedRows))
                            {
                                foreach (var pair in matchedRows)
                                {
                                    CheckIssueItem targetSnap = isUndo
                                        ? pair.BeforeSnapshot?.CloneSnapshot()
                                        : item.Snapshot?.CloneSnapshot();
                                    if (targetSnap != null)
                                    {
                                        ApplyIssueSnapshotToRow(pair.Row, targetSnap, refreshTreeAndFilter: false);
                                        if (session != null && !string.IsNullOrWhiteSpace(targetSnap.IssueId))
                                        {
                                            session.IssuesById[targetSnap.IssueId] = targetSnap;
                                        }
                                    }
                                }
                            }
                        }

                        PaletteRefreshManager.SuppressIds(affectedIds);
                        GraphicManager.ClearAuxiliaryGraphics();
                        UpdateTreeCounts();
                        RefreshFilter();
                    }
                },
                targetDatabase: targetDb);

            DispatchUndoableOperation(targetDb, op, () =>
            {
                StatusText = batchItems.Count == 1
                    ? $"已删除多余文字标注 [{targetRows[0].Id}] 并归档至【已修复】（可按 Ctrl+Z 撤销恢复）"
                    : $"已批量删除 {batchItems.Count} 个多余文字标注并归档至【已修复】（可按 Ctrl+Z 撤销恢复）";
            });
        }

        /// <summary>
        /// 解除当前选中 CHKFLOW 管线（单条或多条）的流向箭头持久化关联（清除 PIPE_FLOW_ARROW XData），
        /// 立即重检恢复至【待核查】并同步刷新属性编辑面板，支持 Ctrl+Z 撤销（BUG-16）。
        /// </summary>
        public void UnlinkSelectedPipesFlowArrow(Autodesk.AutoCAD.DatabaseServices.Database explicitDb = null)
        {
            var targetRows = GetUnlinkableFlowArrowPipeRows();
            if (targetRows.Count == 0)
                return;

            var pipeIds = targetRows
                .Select(r => r.TargetObjectId)
                .Where(id => !id.IsNull && id.IsValid && !id.IsErased)
                .Distinct()
                .ToList();
            if (pipeIds.Count == 0)
                return;

            Autodesk.AutoCAD.DatabaseServices.Database targetDb = explicitDb
                ?? _activeDatabase
                ?? pipeIds[0].Database
                ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;

            ClearCadSelection();

            var op = new UnlinkPipeFlowArrowOperation(
                pipeIds,
                (touchedIds, isUndo) =>
                {
                    var session = targetDb != null ? DocumentSessionManager.TryGetSession(targetDb) : DocumentSessionManager.GetActiveSession();
                    if (session != null)
                    {
                        UpdateFromIssueItems(session.GetAllIssueItems(), isIncremental: true);
                    }
                    GraphicManager.ClearAuxiliaryGraphics();
                },
                targetDatabase: targetDb);

            DispatchUndoableOperation(targetDb, op, () =>
            {
                StatusText = pipeIds.Count == 1
                    ? $"已解除管线 [{targetRows[0].Id}] 的关联流向箭头并重新核查"
                    : $"已批量解除 {pipeIds.Count} 条管线的关联流向箭头并重新核查";
            });
        }

        private void ExecutePickFlowArrowToLink()
        {
            var rows = GetPickableFlowArrowPipeRows();
            if (rows.Count == 0 || ConfigManager.IsHeadlessOrSuppressedUi)
                return;

            var doc = AcadApp.DocumentManager?.MdiActiveDocument;
            if (doc?.Editor == null)
                return;

            ClearCadSelection();

            try
            {
                try { AcadApp.MainWindow?.Focus(); } catch { }
                string prompt = rows.Count == 1
                    ? $"\n请选择要关联至管线 [{rows[0].Id}] 的流向箭头图元: "
                    : $"\n请选择要批量关联至所选 {rows.Count} 条管线的流向箭头图元: ";

                var peo = new Autodesk.AutoCAD.EditorInput.PromptEntityOptions(prompt);
                peo.SetRejectMessage("\n请选择有效的流向箭头（块参照、多段线或直线）。");
                peo.AddAllowedClass(typeof(BlockReference), exactMatch: false);
                peo.AddAllowedClass(typeof(Curve), exactMatch: false);
                peo.AllowNone = false;

                var res = doc.Editor.GetEntity(peo);
                if (res.Status != Autodesk.AutoCAD.EditorInput.PromptStatus.OK || res.ObjectId.IsNull)
                {
                    StatusText = "已取消图面拾取流向箭头";
                    return;
                }

                if (!FlowArrowService.TryGetArrowDirectionInfo(doc.Database, res.ObjectId, out Autodesk.AutoCAD.Geometry.Point3d arrowPos, out double arrowAngle))
                {
                    StatusText = "所选图元无法解析流向角度，请重新拾取有效的流向箭头";
                    return;
                }

                // 探测是否存在与所选箭头反向的管线，交互模式下提示用户是否同步翻转
                int oppositeCount = CountOppositePipesForArrow(doc.Database, rows.Select(r => r.TargetObjectId), arrowPos, arrowAngle);
                bool autoReverse = true;
                if (oppositeCount > 0)
                {
                    string lxCode = GeometryHelper.ClassifyFlowDirectionCode(arrowAngle);
                    string lxLabel = Core.AttributeEditor.PipeAttributeSchemaReader.FormatForUiDisplay("LX", lxCode);
                    autoReverse = CadDialogService.ShowConfirmation(
                        $"所选流向箭头 [{res.ObjectId.Handle}] 朝向为「{lxLabel}」，其中 {oppositeCount} 条选中管线走向与之相反。\n是否同时自动翻转反向管线，使其流向立即一致？（可按 Ctrl+Z 一键撤销）",
                        "流向箭头关联确认",
                        MessageBoxType.Info);
                }

                LinkSelectedPipesToFlowArrow(res.ObjectId, autoReverseIfOpposite: autoReverse, explicitDb: doc.Database);
            }
            catch (Exception ex)
            {
                StatusText = $"图面拾取流向箭头失败：{ex.Message}";
            }
        }

        private static int CountOppositePipesForArrow(
            AcadDb.Database db,
            IEnumerable<ObjectId> pipeIds,
            Autodesk.AutoCAD.Geometry.Point3d arrowPos,
            double arrowAngle)
        {
            if (db == null || pipeIds == null)
                return 0;

            int count = 0;
            try
            {
                using (var tr = db.TransactionManager.StartOpenCloseTransaction())
                {
                    foreach (ObjectId pid in pipeIds)
                    {
                        if (pid.IsNull || !pid.IsValid || pid.IsErased)
                            continue;
                        if (!(tr.GetObject(pid, OpenMode.ForRead, false) is Curve cv) || cv.IsErased)
                            continue;

                        if (FlowArrowService.IsPipeOppositeToPinnedArrow(cv, arrowPos, arrowAngle, out _, out _, out _))
                            count++;
                    }
                }
            }
            catch
            {
                // 忽略只读探测异常
            }
            return count;
        }

        /// <summary>
        /// 将当前选中 CHKFLOW 管线（单条或批量）关联至指定流向箭头（写入 PIPE_FLOW_ARROW，按需自动翻转反向管线，
        /// 联动刷新 CHKFLOW 与 PIPEATTR LX 字段，完整支持原生 Ctrl+Z / Ctrl+Y）。
        /// </summary>
        public void LinkSelectedPipesToFlowArrow(
            ObjectId targetArrowId,
            bool autoReverseIfOpposite = true,
            AcadDb.Database explicitDb = null)
        {
            if (targetArrowId.IsNull || !targetArrowId.IsValid || targetArrowId.IsErased)
            {
                StatusText = "目标流向箭头已失效或被删除，无法关联";
                return;
            }

            var targetRows = GetPickableFlowArrowPipeRows();
            if (targetRows.Count == 0)
                return;

            var pipeIds = targetRows
                .Select(r => r.TargetObjectId)
                .Where(id => !id.IsNull && id.IsValid && !id.IsErased && id != targetArrowId)
                .Distinct()
                .ToList();
            if (pipeIds.Count == 0)
                return;

            AcadDb.Database targetDb = explicitDb
                ?? _activeDatabase
                ?? targetArrowId.Database
                ?? pipeIds[0].Database
                ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;

            if (!FlowArrowService.TryGetArrowDirectionInfo(targetDb, targetArrowId, out Autodesk.AutoCAD.Geometry.Point3d arrowPos, out double arrowAngle))
            {
                StatusText = "无法解析所选流向箭头的方向角度，关联取消";
                return;
            }

            ClearCadSelection();

            var op = new LinkPipeFlowArrowOperation(
                pipeIds,
                targetArrowId,
                arrowPos,
                arrowAngle,
                autoReverseIfOpposite: autoReverseIfOpposite,
                onAfterExecuteOrUndo: (touchedIds, isUndo) =>
                {
                    var session = targetDb != null
                        ? DocumentSessionManager.TryGetSession(targetDb)
                        : DocumentSessionManager.GetActiveSession();
                    if (session != null)
                    {
                        UpdateFromIssueItems(session.GetAllIssueItems(), isIncremental: true);
                    }
                    GraphicManager.ClearAuxiliaryGraphics();
                },
                targetDatabase: targetDb);

            DispatchUndoableOperation(targetDb, op, () =>
            {
                string lxCode = GeometryHelper.ClassifyFlowDirectionCode(arrowAngle);
                string lxLabel = Core.AttributeEditor.PipeAttributeSchemaReader.FormatForUiDisplay("LX", lxCode);
                string flipNote = op.LastReversedCount > 0 ? $"（已自动翻转 {op.LastReversedCount} 条反向管线）" : string.Empty;
                StatusText = pipeIds.Count == 1
                    ? $"已关联管线 [{targetRows[0].Id}] 至流向箭头 [{op.LinkedArrowHandle}]（{lxLabel}）{flipNote}"
                    : $"已批量关联 {pipeIds.Count} 条管线至流向箭头 [{op.LinkedArrowHandle}]（{lxLabel}）{flipNote}";
            });
        }

        /// <summary>
        /// 当某批规划管线在 CHKATTR（关联文字标注）或 CHKCUR（移入标准图层）完成修改或 Ctrl+Z/Y 回滚后，
        /// 毫秒级联动更新同会话中已存在的 CHKRULE（业务规则核查）对应行，杜绝跨核查节点状态割裂（BUG-13）。
        /// </summary>
        private void SyncRelatedMaintenanceRowsAfterPlanEdit(AcadDb.Database targetDb, IEnumerable<ObjectId> editedPipeIds)
        {
            if (editedPipeIds == null)
                return;

            var session = targetDb != null
                ? DocumentSessionManager.TryGetSession(targetDb)
                : DocumentSessionManager.GetActiveSession();
            var datasetCtx = session?.DatasetContext;
            if (session == null || datasetCtx == null)
                return;

            var uniquePipeIds = editedPipeIds.Where(id => !id.IsNull && id.IsValid && !id.IsErased).Distinct().ToList();
            if (uniquePipeIds.Count == 0)
                return;

            RouteCandidateMatcher matcher = null;
            foreach (ObjectId pipeId in uniquePipeIds)
            {
                EnrichedPlanPipeInfo planInfo = null;
                if (!datasetCtx.PlanPipesById.TryGetValue(pipeId, out planInfo) || planInfo == null)
                {
                    string h = pipeId.Handle.ToString();
                    datasetCtx.PlanPipesByHandle.TryGetValue(h, out planInfo);
                }
                if (planInfo == null)
                    continue;

                // 收集同一 pipeId 下属于 MaintainPipe 的全部行与会话记录
                var matchedMaintRows = new List<PipeRowVm>();
                if (_objectIdToRowsMap.TryGetValue(pipeId, out var indexedRows) && indexedRows != null)
                {
                    foreach (PipeRowVm r in indexedRows)
                    {
                        if (r?.SourceIssue != null &&
                            string.Equals(r.SourceIssue.RuleId, MaintainPipeService.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedMaintRows.Add(r);
                        }
                    }
                }

                var processedIssueIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (PipeRowVm maintRow in matchedMaintRows)
                {
                    CheckIssueItem issue = maintRow.SourceIssue;
                    if (issue == null ||
                        issue.Status == IssueReviewStatus.Resolved ||
                        issue.Status == IssueReviewStatus.Ignored)
                    {
                        continue;
                    }

                    if (issue.RulePayload is MaintenanceIssuePayload payload && payload.MatchContext?.PlanA != null)
                    {
                        RouteCandidateMatcher.SyncPlanFeatureFromEnrichedInfo(payload.MatchContext.PlanA, planInfo);
                        matcher = matcher ?? new RouteCandidateMatcher();
                        matcher.ReevaluateSingleIssue(issue);
                        issue.Diameter = payload.MatchContext.PlanA.Diameter?.WidthMm ?? planInfo.EffectiveDiameter ?? 0.0;
                        issue.LayerName = planInfo.LayerName ?? issue.LayerName;
                        ApplyIssueSnapshotToRow(maintRow, issue, refreshTreeAndFilter: false);
                        if (!string.IsNullOrWhiteSpace(issue.IssueId))
                        {
                            session.IssuesById[issue.IssueId] = issue;
                            processedIssueIds.Add(issue.IssueId);
                        }
                    }
                }

                // 若 CHKRULE 记录存在于会话中但尚未加载到当前面板行，也同步刷新会话字典
                foreach (CheckIssueItem sessIssue in session.GetIssuesByObjectId(pipeId))
                {
                    if (sessIssue == null ||
                        !string.Equals(sessIssue.RuleId, MaintainPipeService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) ||
                        (!string.IsNullOrWhiteSpace(sessIssue.IssueId) && processedIssueIds.Contains(sessIssue.IssueId)) ||
                        sessIssue.Status == IssueReviewStatus.Resolved ||
                        sessIssue.Status == IssueReviewStatus.Ignored)
                    {
                        continue;
                    }

                    if (sessIssue.RulePayload is MaintenanceIssuePayload payload && payload.MatchContext?.PlanA != null)
                    {
                        RouteCandidateMatcher.SyncPlanFeatureFromEnrichedInfo(payload.MatchContext.PlanA, planInfo);
                        matcher = matcher ?? new RouteCandidateMatcher();
                        matcher.ReevaluateSingleIssue(sessIssue);
                        sessIssue.Diameter = payload.MatchContext.PlanA.Diameter?.WidthMm ?? planInfo.EffectiveDiameter ?? 0.0;
                        sessIssue.LayerName = planInfo.LayerName ?? sessIssue.LayerName;
                    }
                }
            }
        }

        // ============================================================
        // 新版数据核查（CHKCUR）上下文感知一键修复：移入标准图层（自动随层 ByLayer）与删除异常/残留/退化图元
        // 严禁提供“一键打上已入库标记”以防绕过 CHKRULE 与 B.dwg 同步写入。
        // ============================================================

        public sealed class PlanLayerMenuOptionVm : INotifyPropertyChanged
        {
            private System.Windows.Media.Color _swatchColor;
            private PlanLayerColorSwatch _swatch;

            public string Header { get; }
            public string TargetLayerName { get; }
            public System.Windows.Media.Color SwatchColor => _swatchColor;
            public PlanLayerColorSwatch Swatch => _swatch;
            public ICommand SelectCommand { get; }

            public event PropertyChangedEventHandler PropertyChanged;

            public PlanLayerMenuOptionVm(
                string header,
                string targetLayerName,
                System.Windows.Media.Color swatchColor,
                Action execute)
            {
                Header = header;
                TargetLayerName = targetLayerName;
                _swatchColor = swatchColor;
                var brush = new SolidColorBrush(swatchColor);
                brush.Freeze();
                _swatch = new PlanLayerColorSwatch(brush);
                SelectCommand = new RelayCommand(_ => execute?.Invoke());
            }

            public bool UpdateSwatchIfChanged(System.Windows.Media.Color newColor)
            {
                if (_swatchColor == newColor)
                    return false;

                _swatchColor = newColor;
                var brush = new SolidColorBrush(newColor);
                brush.Freeze();
                _swatch = new PlanLayerColorSwatch(brush);
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SwatchColor)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Swatch)));
                return true;
            }
        }

        private readonly ObservableCollection<PlanLayerMenuOptionVm> _planLayerMoveOptions =
            new ObservableCollection<PlanLayerMenuOptionVm>();
        public ObservableCollection<PlanLayerMenuOptionVm> PlanLayerMoveOptions => _planLayerMoveOptions;

        private int _planFixCacheVersion = -1;
        private List<PipeRowVm> _cachedMovablePlanRows = new List<PipeRowVm>();
        private List<PipeRowVm> _cachedErasablePlanRows = new List<PipeRowVm>();
        private string _recommendedPlanLayerName = string.Empty;
        private bool _recommendedIsPureColorFix = false;
        private bool _erasableAllDegenerate = false;

        public string RecommendedPlanLayerName
        {
            get
            {
                EnsurePlanFixCacheCurrent();
                return _recommendedPlanLayerName;
            }
        }

        public System.Windows.Visibility MoveToRecommendedPlanLayerVisibility
        {
            get
            {
                EnsurePlanFixCacheCurrent();
                return !string.IsNullOrWhiteSpace(_recommendedPlanLayerName) && _cachedMovablePlanRows.Count > 0
                    ? System.Windows.Visibility.Visible
                    : System.Windows.Visibility.Collapsed;
            }
        }

        public string MoveToRecommendedPlanLayerHeader
        {
            get
            {
                EnsurePlanFixCacheCurrent();
                if (string.IsNullOrWhiteSpace(_recommendedPlanLayerName) || _cachedMovablePlanRows.Count == 0)
                    return "移入推荐图层";

                int count = _cachedMovablePlanRows.Count;
                if (_recommendedIsPureColorFix)
                {
                    return count > 1
                        ? $"批量修正颜色为随层：{_recommendedPlanLayerName} (共 {count} 条)"
                        : $"修正颜色为随层：{_recommendedPlanLayerName}";
                }

                return count > 1
                    ? $"批量移入推荐图层：{_recommendedPlanLayerName} (共 {count} 条)"
                    : $"移入推荐图层：{_recommendedPlanLayerName}";
            }
        }

        public System.Windows.Visibility MoveToSpecificPlanLayerVisibility
        {
            get
            {
                EnsurePlanFixCacheCurrent();
                return _cachedMovablePlanRows.Count > 0 && _planLayerMoveOptions.Count > 0
                    ? System.Windows.Visibility.Visible
                    : System.Windows.Visibility.Collapsed;
            }
        }

        public string MoveToSpecificPlanLayerHeader
        {
            get
            {
                EnsurePlanFixCacheCurrent();
                return _cachedMovablePlanRows.Count > 1
                    ? $"批量移入指定图层 (共 {_cachedMovablePlanRows.Count} 条)"
                    : "移入指定图层";
            }
        }

        public System.Windows.Visibility ErasePlanEntitiesVisibility
        {
            get
            {
                EnsurePlanFixCacheCurrent();
                return _cachedErasablePlanRows.Count > 0
                    ? System.Windows.Visibility.Visible
                    : System.Windows.Visibility.Collapsed;
            }
        }

        public string ErasePlanEntitiesHeader
        {
            get
            {
                EnsurePlanFixCacheCurrent();
                int count = _cachedErasablePlanRows.Count;
                if (count > 1)
                {
                    return _erasableAllDegenerate
                        ? $"批量删除选中退化图元 (共 {count} 项)"
                        : $"批量删除选中残留/异常图元 (共 {count} 项)";
                }

                return _erasableAllDegenerate
                    ? "删除该退化图元"
                    : "删除该残留图元";
            }
        }

        public System.Windows.Visibility PlanFixSeparatorVisibility =>
            MoveToRecommendedPlanLayerVisibility == System.Windows.Visibility.Visible ||
            MoveToSpecificPlanLayerVisibility == System.Windows.Visibility.Visible ||
            ErasePlanEntitiesVisibility == System.Windows.Visibility.Visible
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public IReadOnlyList<PipeRowVm> GetFixableCheckPlanRows()
        {
            return GetActionTargetRows()
                .Where(r => r?.SourceIssue != null &&
                            r.SourceIssue.Status != IssueReviewStatus.Resolved &&
                            !r.TargetObjectId.IsNull &&
                            r.TargetObjectId.IsValid &&
                            !r.TargetObjectId.IsErased &&
                            (string.Equals(r.SourceIssue.RuleId, PlanDataCheckService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) ||
                             (string.Equals(r.SourceIssue.RuleId, MaintainPipeService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) &&
                              r.SourceIssue.RulePayload is MaintenanceIssuePayload mp &&
                              string.Equals(mp.PreconditionStage, PlanDataCheckService.DefaultRuleId, StringComparison.OrdinalIgnoreCase))))
                .ToList();
        }

        public bool CanMoveToRecommendedPlanLayer()
        {
            EnsurePlanFixCacheCurrent();
            return !string.IsNullOrWhiteSpace(_recommendedPlanLayerName) && _cachedMovablePlanRows.Count > 0;
        }

        public bool CanEraseSelectedPlanEntities()
        {
            EnsurePlanFixCacheCurrent();
            return _cachedErasablePlanRows.Count > 0;
        }

        private void EnsurePlanFixCacheCurrent()
        {
            if (_planFixCacheVersion == _actionTargetsCacheVersion)
                return;
            RecomputePlanFixMenuState();
        }

        private void RefreshPlanFixMenuState()
        {
            RecomputePlanFixMenuState();
            OnPropertyChanged(nameof(RecommendedPlanLayerName));
            OnPropertyChanged(nameof(MoveToRecommendedPlanLayerVisibility));
            OnPropertyChanged(nameof(MoveToRecommendedPlanLayerHeader));
            OnPropertyChanged(nameof(MoveToSpecificPlanLayerVisibility));
            OnPropertyChanged(nameof(MoveToSpecificPlanLayerHeader));
            OnPropertyChanged(nameof(ErasePlanEntitiesVisibility));
            OnPropertyChanged(nameof(ErasePlanEntitiesHeader));
            OnPropertyChanged(nameof(PlanFixSeparatorVisibility));
        }

        private void RecomputePlanFixMenuState()
        {
            _planFixCacheVersion = _actionTargetsCacheVersion;
            _cachedMovablePlanRows = new List<PipeRowVm>();
            _cachedErasablePlanRows = new List<PipeRowVm>();
            _recommendedPlanLayerName = string.Empty;
            _recommendedIsPureColorFix = false;
            _erasableAllDegenerate = false;

            var planRows = GetFixableCheckPlanRows();
            if (planRows.Count == 0)
                return;

            var cfg = CadConfig.PlanningData;
            var standardPipeLayers = cfg?.GetAllPipeLayers() ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            AcadDb.Database db = ResolvePlanFixDatabase(planRows);

            var movable = new List<PipeRowVm>();
            var erasable = new List<PipeRowVm>();
            bool allDegenerate = true;
            var recLayers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool allHaveRec = true;
            bool allPureColorFix = true;

            if (db != null)
            {
                try
                {
                    using (var tr = db.TransactionManager.StartOpenCloseTransaction())
                    {
                        // 仅按选中实体的 LayerId 做 O(1) 定点读取并去重缓存，严禁全表遍历 LayerTable
                        var selectedLayerColorById = new Dictionary<ObjectId, Autodesk.AutoCAD.Colors.Color>();

                        foreach (PipeRowVm row in planRows)
                        {
                            ClassifyCheckPlanRow(row, tr, selectedLayerColorById, cfg, standardPipeLayers,
                                out bool isMovableCurve, out bool isErasable, out bool isDegenerate,
                                out string recLayer, out bool isPureColorFix);

                            if (isMovableCurve)
                            {
                                movable.Add(row);
                                if (!string.IsNullOrWhiteSpace(recLayer))
                                {
                                    recLayers.Add(recLayer);
                                    if (!isPureColorFix)
                                        allPureColorFix = false;
                                }
                                else
                                {
                                    allHaveRec = false;
                                }
                            }

                            if (isErasable)
                            {
                                erasable.Add(row);
                                if (!isDegenerate)
                                    allDegenerate = false;
                            }
                        }

                        tr.Commit();
                    }
                }
                catch
                {
                    movable.Clear();
                    erasable.Clear();
                }
            }

            // 仅当选中 CHKCUR 集合中全部条目均可移入标准管线图层时，才开放移入操作（防止误将属性块移至管线图层）
            if (movable.Count > 0 && movable.Count == planRows.Count)
            {
                _cachedMovablePlanRows = movable;

                if (allHaveRec && recLayers.Count == 1)
                {
                    _recommendedPlanLayerName = recLayers.First();
                    _recommendedIsPureColorFix = allPureColorFix;
                }

                // 仅在首次为空时同步初始化 5 个标准图层项；后续仅在右键弹出前（RefreshPlanLayerSwatches）做 O(5) 色值差量校验
                if (_planLayerMoveOptions.Count == 0)
                {
                    SyncPlanLayerMoveOptionsCore(db, cfg);
                }
            }

            // 仅当选中 CHKCUR 集合中全部条目均属于退化图元或维护图层未入库残留图元时，才开放一键删除
            if (erasable.Count > 0 && erasable.Count == planRows.Count)
            {
                _cachedErasablePlanRows = erasable;
                _erasableAllDegenerate = allDegenerate;
            }
        }

        /// <summary>
        /// 在右键菜单弹出前执行极速 O(5) 定点图层色校验：
        /// 通过 LayerTable 哈希直查仅读取 5 个标准图层的真实颜色，未变化时零分配复用原项，变化时原地更新色块。
        /// </summary>
        public void RefreshPlanLayerSwatches()
        {
            EnsurePlanFixCacheCurrent();
            if (_cachedMovablePlanRows.Count == 0)
                return;

            var cfg = CadConfig.PlanningData;
            AcadDb.Database db = ResolvePlanFixDatabase(_cachedMovablePlanRows);
            SyncPlanLayerMoveOptionsCore(db, cfg);
        }

        private AcadDb.Database ResolvePlanFixDatabase(IReadOnlyList<PipeRowVm> planRows)
        {
            AcadDb.Database db = _activeDatabase;
            if (db == null && planRows != null)
            {
                var firstWithDb = planRows.FirstOrDefault(r => !r.TargetObjectId.IsNull && r.TargetObjectId.Database != null);
                db = firstWithDb?.TargetObjectId.Database;
            }
            if (db == null)
            {
                try { db = AcadApp.DocumentManager?.MdiActiveDocument?.Database; } catch { }
            }
            return db;
        }

        private void SyncPlanLayerMoveOptionsCore(AcadDb.Database db, PlanningDataSettings cfg)
        {
            if (cfg?.Categories == null)
                return;

            var desired = new List<(string LayerName, string Label, PlanPipeCategoryRule Category)>();
            var addedLayers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var cat in cfg.Categories)
            {
                if (cat?.PipeLayers == null)
                    continue;

                foreach (string rawLayer in cat.PipeLayers)
                {
                    string layerName = rawLayer?.Trim();
                    if (string.IsNullOrWhiteSpace(layerName) || !addedLayers.Add(layerName))
                        continue;

                    string label = string.IsNullOrWhiteSpace(cat.CategoryName)
                        ? layerName
                        : $"{layerName}（{cat.CategoryName}）";
                    desired.Add((layerName, label, cat));
                }
            }

            // O(5) 哈希直查当前图纸这 5 个标准图层的实时颜色（不遍历整张 LayerTable）
            Dictionary<string, Autodesk.AutoCAD.Colors.Color> standardLayerColors = null;
            if (db != null && desired.Count > 0)
            {
                try
                {
                    using (var tr = db.TransactionManager.StartOpenCloseTransaction())
                    {
                        if (tr.GetObject(db.LayerTableId, OpenMode.ForRead) is LayerTable lt)
                        {
                            standardLayerColors = new Dictionary<string, Autodesk.AutoCAD.Colors.Color>(desired.Count, StringComparer.OrdinalIgnoreCase);
                            foreach (var entry in desired)
                            {
                                if (lt.Has(entry.LayerName) &&
                                    tr.GetObject(lt[entry.LayerName], OpenMode.ForRead, false) is LayerTableRecord ltr &&
                                    ltr.Color != null)
                                {
                                    standardLayerColors[entry.LayerName] = ltr.Color;
                                }
                            }
                        }
                        tr.Commit();
                    }
                }
                catch
                {
                    standardLayerColors = null;
                }
            }

            // 检查现有集合的图层顺序与标题是否完全一致：一致则原地差量更新色块（零 WPF 容器重建）
            bool structureMatches = _planLayerMoveOptions.Count == desired.Count;
            if (structureMatches)
            {
                for (int i = 0; i < desired.Count; i++)
                {
                    if (!string.Equals(_planLayerMoveOptions[i].TargetLayerName, desired[i].LayerName, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(_planLayerMoveOptions[i].Header, desired[i].Label, StringComparison.Ordinal))
                    {
                        structureMatches = false;
                        break;
                    }
                }
            }

            if (structureMatches)
            {
                for (int i = 0; i < desired.Count; i++)
                {
                    System.Windows.Media.Color liveColor = ResolvePlanLayerSwatchColor(
                        desired[i].LayerName,
                        desired[i].Category,
                        standardLayerColors);
                    _planLayerMoveOptions[i].UpdateSwatchIfChanged(liveColor);
                }
                return;
            }

            _planLayerMoveOptions.Clear();
            foreach (var entry in desired)
            {
                string capturedLayer = entry.LayerName;
                System.Windows.Media.Color liveColor = ResolvePlanLayerSwatchColor(
                    capturedLayer,
                    entry.Category,
                    standardLayerColors);
                _planLayerMoveOptions.Add(new PlanLayerMenuOptionVm(
                    entry.Label,
                    capturedLayer,
                    liveColor,
                    () => MoveSelectedPlanEntitiesToLayer(capturedLayer)));
            }
        }

        private static void ClassifyCheckPlanRow(
            PipeRowVm row,
            OpenCloseTransaction tr,
            Dictionary<ObjectId, Autodesk.AutoCAD.Colors.Color> selectedLayerColorById,
            PlanningDataSettings cfg,
            HashSet<string> standardPipeLayers,
            out bool isMovableCurve,
            out bool isErasable,
            out bool isDegenerate,
            out string recommendedLayer,
            out bool isPureColorFix)
        {
            isMovableCurve = false;
            isErasable = false;
            isDegenerate = false;
            recommendedLayer = string.Empty;
            isPureColorFix = false;

            var issue = row?.SourceIssue;
            if (issue == null || row.TargetObjectId.IsNull || !row.TargetObjectId.IsValid || row.TargetObjectId.IsErased)
                return;

            var payload = issue.RulePayload as PreCheckItem
                ?? (issue.RulePayload as MaintenanceIssuePayload)?.PreconditionPlanCheckItem;
            string code = payload?.Code ?? string.Empty;
            string desc = (issue.Description ?? string.Empty) + " " + (issue.Remark ?? string.Empty);

            isDegenerate = payload?.PlanIssueKind == PlanIssueKind.DegenerateGeometry ||
                           string.Equals(code, "PLAN_DEGENERATE_GEOMETRY", StringComparison.OrdinalIgnoreCase) ||
                           desc.Contains("退化") || desc.Contains("零长度");

            bool isUncommittedMaint = string.Equals(code, "PLAN_UNCOMMITTED_MAINT_LAYER", StringComparison.OrdinalIgnoreCase) ||
                                      desc.Contains("缺少已入库标记") || desc.Contains("未标记入库");

            bool isColorMismatch = payload?.PlanIssueKind == PlanIssueKind.ColorLayerMismatch ||
                                   string.Equals(code, "PLAN_COLOR_LAYER_MISMATCH", StringComparison.OrdinalIgnoreCase) ||
                                   desc.Contains("颜色与图层不一致");

            Entity ent = null;
            try
            {
                ent = tr.GetObject(row.TargetObjectId, OpenMode.ForRead, false) as Entity;
            }
            catch { }

            if (ent == null || ent.IsErased)
                return;

            if (isDegenerate || isUncommittedMaint)
            {
                isErasable = true;
            }

            if (ent is Curve && !isDegenerate)
            {
                isMovableCurve = true;
                string currentLayer = (ent.Layer ?? string.Empty).Trim();

                Dictionary<string, Autodesk.AutoCAD.Colors.Color> singleLayerMap = null;
                if (!ent.LayerId.IsNull && ent.LayerId.IsValid && !ent.LayerId.IsErased)
                {
                    if (!selectedLayerColorById.TryGetValue(ent.LayerId, out Autodesk.AutoCAD.Colors.Color layerColor))
                    {
                        try
                        {
                            if (tr.GetObject(ent.LayerId, OpenMode.ForRead, false) is LayerTableRecord ltr)
                            {
                                layerColor = ltr.Color;
                            }
                        }
                        catch { }
                        selectedLayerColorById[ent.LayerId] = layerColor;
                    }

                    if (layerColor != null && !string.IsNullOrWhiteSpace(currentLayer))
                    {
                        singleLayerMap = new Dictionary<string, Autodesk.AutoCAD.Colors.Color>(1, StringComparer.OrdinalIgnoreCase)
                        {
                            [currentLayer] = layerColor
                        };
                    }
                }

                short effectiveAci = PlanDataCheckService.ResolveEffectiveColor(ent, singleLayerMap, out string effectiveRgb);
                PlanPipeCategoryRule matchedCat = MatchPlanCategoryByColor(cfg, effectiveAci, effectiveRgb);

                if (matchedCat?.PipeLayers != null && matchedCat.PipeLayers.Count > 0)
                {
                    string matchedSameLayer = matchedCat.PipeLayers
                        .FirstOrDefault(l => !string.IsNullOrWhiteSpace(l) &&
                                             string.Equals(l.Trim(), currentLayer, StringComparison.OrdinalIgnoreCase));

                    recommendedLayer = !string.IsNullOrWhiteSpace(matchedSameLayer)
                        ? matchedSameLayer.Trim()
                        : matchedCat.PipeLayers.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? string.Empty;
                    isPureColorFix = string.Equals(currentLayer, recommendedLayer, StringComparison.OrdinalIgnoreCase);
                }
                else if (isColorMismatch && standardPipeLayers.Contains(currentLayer))
                {
                    recommendedLayer = currentLayer;
                    isPureColorFix = true;
                }
            }
        }

        private static PlanPipeCategoryRule MatchPlanCategoryByColor(
            PlanningDataSettings cfg,
            short effectiveAci,
            string effectiveRgb)
        {
            if (cfg?.Categories == null)
                return null;

            string normRgb = string.IsNullOrWhiteSpace(effectiveRgb) ? string.Empty : effectiveRgb.Replace(" ", "").Trim();
            if (!string.IsNullOrWhiteSpace(normRgb))
            {
                foreach (var cat in cfg.Categories)
                {
                    if (cat == null || string.IsNullOrWhiteSpace(cat.ColorRgb))
                        continue;
                    if (string.Equals(cat.ColorRgb.Replace(" ", "").Trim(), normRgb, StringComparison.OrdinalIgnoreCase))
                        return cat;
                }
            }

            if (effectiveAci > 0)
            {
                foreach (var cat in cfg.Categories)
                {
                    if (cat != null && cat.ColorAci == effectiveAci)
                        return cat;
                }
            }

            return null;
        }

        private static System.Windows.Media.Color ResolvePlanLayerSwatchColor(
            string layerName,
            PlanPipeCategoryRule cat,
            Dictionary<string, Autodesk.AutoCAD.Colors.Color> layerColorMap)
        {
            // 1. 优先读取当前 DWG 图层表中该图层的真实颜色（与 CAD 原生图层管理器保持一致）
            if (!string.IsNullOrWhiteSpace(layerName) &&
                layerColorMap != null &&
                layerColorMap.TryGetValue(layerName.Trim(), out Autodesk.AutoCAD.Colors.Color acadLayerColor) &&
                acadLayerColor != null)
            {
                try
                {
                    var cv = acadLayerColor.ColorValue;
                    return System.Windows.Media.Color.FromRgb(cv.R, cv.G, cv.B);
                }
                catch { }
            }

            // 2. 回退解析配置中的标准 RGB（如 "255,0,0" / "0,0,255" / "255,0,255"）
            if (!string.IsNullOrWhiteSpace(cat?.ColorRgb))
            {
                string[] parts = cat.ColorRgb.Split(',');
                if (parts.Length == 3 &&
                    byte.TryParse(parts[0].Trim(), out byte r) &&
                    byte.TryParse(parts[1].Trim(), out byte g) &&
                    byte.TryParse(parts[2].Trim(), out byte b))
                {
                    return System.Windows.Media.Color.FromRgb(r, g, b);
                }
            }

            // 3. 回退转换标准 ACI 颜色索引
            if (cat != null && cat.ColorAci > 0 && cat.ColorAci <= 255)
            {
                try
                {
                    var aciColor = Autodesk.AutoCAD.Colors.Color.FromColorIndex(
                        Autodesk.AutoCAD.Colors.ColorMethod.ByAci, cat.ColorAci);
                    var cv = aciColor.ColorValue;
                    return System.Windows.Media.Color.FromRgb(cv.R, cv.G, cv.B);
                }
                catch { }
            }

            return Colors.White;
        }

        private void ExecuteMoveToRecommendedPlanLayer()
        {
            EnsurePlanFixCacheCurrent();
            if (string.IsNullOrWhiteSpace(_recommendedPlanLayerName) || _cachedMovablePlanRows.Count == 0)
                return;

            MoveSelectedPlanEntitiesToLayer(_recommendedPlanLayerName, _recommendedIsPureColorFix);
        }

        /// <summary>
        /// 一键将选中的新版数据异常管线（单条或批量）移入指定标准规划图层并设为随层 ByLayer（支持 Ctrl+Z / Ctrl+Y）。
        /// </summary>
        public void MoveSelectedPlanEntitiesToLayer(
            string targetLayerName,
            bool isPureColorFix = false,
            Autodesk.AutoCAD.DatabaseServices.Database explicitDb = null)
        {
            if (string.IsNullOrWhiteSpace(targetLayerName))
                return;

            EnsurePlanFixCacheCurrent();
            var targetRows = _cachedMovablePlanRows.Count > 0
                ? _cachedMovablePlanRows.ToList()
                : GetFixableCheckPlanRows().ToList();

            if (targetRows.Count == 0)
                return;

            var rowsByEntityId = new Dictionary<ObjectId, List<(PipeRowVm Row, CheckIssueItem BeforeSnapshot)>>(targetRows.Count);
            var batchItems = new List<(ObjectId EntityId, CheckIssueItem BeforeSnapshot)>(targetRows.Count);
            var seenIds = new HashSet<ObjectId>();

            foreach (PipeRowVm row in targetRows)
            {
                ObjectId id = row.TargetObjectId;
                if (id.IsNull || !id.IsValid || id.IsErased)
                    continue;

                CheckIssueItem snapshot = row.SourceIssue.CloneSnapshot();
                if (!rowsByEntityId.TryGetValue(id, out var rowList))
                {
                    rowList = new List<(PipeRowVm, CheckIssueItem)>();
                    rowsByEntityId[id] = rowList;
                }
                rowList.Add((row, snapshot));

                if (seenIds.Add(id))
                {
                    batchItems.Add((id, snapshot));
                }
            }

            if (batchItems.Count == 0)
                return;

            AcadDb.Database targetDb = explicitDb
                ?? _activeDatabase
                ?? batchItems[0].EntityId.Database
                ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;

            ClearCadSelection();

            var op = new MoveEntitiesToPlanLayerOperation(
                batchItems,
                targetLayerName,
                isPureColorFix,
                (restoredList, isUndo) =>
                {
                    if (restoredList != null && restoredList.Count > 0)
                    {
                        var affectedIds = new List<ObjectId>(restoredList.Count);
                        var session = targetDb != null
                            ? DocumentSessionManager.GetOrCreateSession(targetDb)
                            : DocumentSessionManager.GetActiveSession();

                        foreach (var item in restoredList)
                        {
                            affectedIds.Add(item.EntityId);
                            if (rowsByEntityId.TryGetValue(item.EntityId, out var matchedRows))
                            {
                                foreach (var pair in matchedRows)
                                {
                                    // 仅对 CHKCUR 行直接覆盖为 Resolved 快照；CHKRULE 行交由下方 SyncRelatedMaintenanceRowsAfterPlanEdit 自动重评
                                    if (!string.Equals(pair.Row?.SourceIssue?.RuleId, PlanDataCheckService.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
                                        continue;

                                    CheckIssueItem targetSnap = isUndo
                                        ? pair.BeforeSnapshot?.CloneSnapshot()
                                        : item.Snapshot?.CloneSnapshot();
                                    if (targetSnap != null)
                                    {
                                        ApplyIssueSnapshotToRow(pair.Row, targetSnap, refreshTreeAndFilter: false);
                                        if (session != null && !string.IsNullOrWhiteSpace(targetSnap.IssueId))
                                        {
                                            session.IssuesById[targetSnap.IssueId] = targetSnap;
                                        }
                                    }
                                }
                            }
                        }

                        PaletteRefreshManager.SuppressIds(affectedIds);
                        SyncRelatedMaintenanceRowsAfterPlanEdit(targetDb, affectedIds);
                        GraphicManager.ClearAuxiliaryGraphics();
                        UpdateTreeCounts();
                        RefreshFilter();
                    }
                },
                targetDatabase: targetDb);

            DispatchUndoableOperation(targetDb, op, () =>
            {
                StatusText = batchItems.Count == 1
                    ? (isPureColorFix
                        ? $"已修正管线 [{targetRows[0].Id}] 颜色为随层 ByLayer（[{targetLayerName}]），并归档至【已修复】"
                        : $"已将管线 [{targetRows[0].Id}] 移入标准图层 [{targetLayerName}] 并设为随层 ByLayer，可继续执行图属标注核查")
                    : (isPureColorFix
                        ? $"已批量修正 {batchItems.Count} 条管线颜色为随层 ByLayer（[{targetLayerName}]），并归档至【已修复】"
                        : $"已批量将 {batchItems.Count} 条管线移入标准图层 [{targetLayerName}] 并设为随层 ByLayer");
            });
        }

        private void ExecuteEraseSelectedPlanEntities()
        {
            EraseSelectedPlanEntities();
        }

        /// <summary>
        /// 一键删除选中的退化图元或 0{专业}-* 未入库残留图元（支持单条与批量及 Ctrl+Z / Ctrl+Y 完整恢复）。
        /// </summary>
        public void EraseSelectedPlanEntities(Autodesk.AutoCAD.DatabaseServices.Database explicitDb = null)
        {
            EnsurePlanFixCacheCurrent();
            var targetRows = _cachedErasablePlanRows.ToList();
            if (targetRows.Count == 0)
                return;

            var rowsByEntityId = new Dictionary<ObjectId, List<(PipeRowVm Row, CheckIssueItem BeforeSnapshot)>>(targetRows.Count);
            var batchItems = new List<(ObjectId EntityId, CheckIssueItem BeforeSnapshot)>(targetRows.Count);
            var seenIds = new HashSet<ObjectId>();

            foreach (PipeRowVm row in targetRows)
            {
                ObjectId id = row.TargetObjectId;
                if (id.IsNull || !id.IsValid || id.IsErased)
                    continue;

                CheckIssueItem snapshot = row.SourceIssue.CloneSnapshot();
                if (!rowsByEntityId.TryGetValue(id, out var rowList))
                {
                    rowList = new List<(PipeRowVm, CheckIssueItem)>();
                    rowsByEntityId[id] = rowList;
                }
                rowList.Add((row, snapshot));

                if (seenIds.Add(id))
                {
                    batchItems.Add((id, snapshot));
                }
            }

            if (batchItems.Count == 0)
                return;

            if (batchItems.Count >= 2 && !ConfigManager.IsHeadlessOrSuppressedUi)
            {
                bool confirmed = CadDialogService.ShowConfirmation(
                    $"即将从当前图纸删除选中的 {batchItems.Count} 个异常/残留图元。\n删除后可随时按 Ctrl+Z 撤销恢复，是否继续？",
                    "批量删除确认",
                    MessageBoxType.Warning);
                if (!confirmed)
                {
                    StatusText = "已取消批量删除操作";
                    return;
                }
            }

            AcadDb.Database targetDb = explicitDb
                ?? _activeDatabase
                ?? batchItems[0].EntityId.Database
                ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;

            ClearCadSelection();

            var op = new ErasePlanEntitiesOperation(
                batchItems,
                (restoredList, isUndo) =>
                {
                    if (restoredList != null && restoredList.Count > 0)
                    {
                        var affectedIds = new List<ObjectId>(restoredList.Count);
                        var session = targetDb != null
                            ? DocumentSessionManager.GetOrCreateSession(targetDb)
                            : DocumentSessionManager.GetActiveSession();

                        foreach (var item in restoredList)
                        {
                            affectedIds.Add(item.EntityId);
                            if (rowsByEntityId.TryGetValue(item.EntityId, out var matchedRows))
                            {
                                foreach (var pair in matchedRows)
                                {
                                    // 仅对 CHKCUR 行直接覆盖为 Resolved 快照；CHKRULE 行交由下方 SyncRelatedMaintenanceRowsAfterPlanEdit 自动重评
                                    if (!string.Equals(pair.Row?.SourceIssue?.RuleId, PlanDataCheckService.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
                                        continue;

                                    CheckIssueItem targetSnap = isUndo
                                        ? pair.BeforeSnapshot?.CloneSnapshot()
                                        : item.Snapshot?.CloneSnapshot();
                                    if (targetSnap != null)
                                    {
                                        ApplyIssueSnapshotToRow(pair.Row, targetSnap, refreshTreeAndFilter: false);
                                        if (session != null && !string.IsNullOrWhiteSpace(targetSnap.IssueId))
                                        {
                                            session.IssuesById[targetSnap.IssueId] = targetSnap;
                                        }
                                    }
                                }
                            }
                        }

                        PaletteRefreshManager.SuppressIds(affectedIds);
                        SyncRelatedMaintenanceRowsAfterPlanEdit(targetDb, affectedIds);
                        GraphicManager.ClearAuxiliaryGraphics();
                        UpdateTreeCounts();
                        RefreshFilter();
                    }
                },
                targetDatabase: targetDb);

            DispatchUndoableOperation(targetDb, op, () =>
            {
                StatusText = batchItems.Count == 1
                    ? $"已删除异常图元 [{targetRows[0].Id}] 并归档至【已修复】（可按 Ctrl+Z 撤销恢复）"
                    : $"已批量删除 {batchItems.Count} 个异常图元并归档至【已修复】（可按 Ctrl+Z 撤销恢复）";
            });
        }

        /// <summary>
        /// 一键翻转当前选中管线（支持单选与多选批量，Commit 4.3 & Commit 5.5）：
        /// 封装为单事务可逆复合操作 ReverseCurveOperation，翻转后自动归档，按一次 Ctrl+Z 即可整批撤销。
        /// </summary>
        public void ReverseSelectedPipe()
        {
            var reversibleRows = GetReversibleTargetRows();
            if (reversibleRows.Count == 0)
                return;

            var validRows = reversibleRows
                .Where(r => !r.TargetObjectId.IsNull && r.TargetObjectId.IsValid && !r.TargetObjectId.IsErased)
                .ToList();

            if (validRows.Count == 0)
            {
                StatusText = "选中的管线未关联有效 CAD 图元，无法翻转";
                return;
            }

            var rowsByCurveId = new Dictionary<ObjectId, List<(PipeRowVm Row, CheckIssueItem BeforeSnapshot)>>(validRows.Count);
            var batchItems = new List<(ObjectId CurveId, CheckIssueItem BeforeSnapshot)>(validRows.Count);
            var seenCurves = new HashSet<ObjectId>();

            foreach (PipeRowVm row in validRows)
            {
                ObjectId curveId = row.TargetObjectId;
                CheckIssueItem snapshot = row.SourceIssue.CloneSnapshot();

                if (!rowsByCurveId.TryGetValue(curveId, out var rowList))
                {
                    rowList = new List<(PipeRowVm Row, CheckIssueItem BeforeSnapshot)>();
                    rowsByCurveId[curveId] = rowList;
                }
                rowList.Add((row, snapshot));

                // 确保每根管线在单次事务中仅翻转一次，防止同一管线重复翻转相互抵消
                if (seenCurves.Add(curveId))
                {
                    batchItems.Add((curveId, snapshot));
                }
            }

            if (batchItems.Count == 0)
                return;

            // 执行批量翻转前先清空 CAD Pickfirst 预选集与瞬态辅助线，防止 AcEdGripManager / TransientManager 在事务提交时冲突
            ClearCadSelection();

            var op = new ReverseCurveOperation(
                batchItems,
                (restoredList, isUndo) =>
                {
                    if (restoredList != null)
                    {
                        foreach (var item in restoredList)
                        {
                            if (rowsByCurveId.TryGetValue(item.CurveId, out var targetRowEntries))
                            {
                                foreach (var entry in targetRowEntries)
                                {
                                    CheckIssueItem snapshotToApply = isUndo
                                        ? entry.BeforeSnapshot?.CloneSnapshot()
                                        : item.Snapshot?.CloneSnapshot();
                                    if (snapshotToApply != null)
                                    {
                                        ApplyIssueSnapshotToRow(entry.Row, snapshotToApply, refreshTreeAndFilter: false);
                                    }
                                }
                            }
                        }
                        // 抑制由本操作自身事务引发的后台 Idle 二次重算，防止覆盖 Undo/Redo 恢复的精确快照
                        PaletteRefreshManager.SuppressIds(restoredList.Select(x => x.CurveId));
                        GraphicManager.ClearAuxiliaryGraphics();
                        UpdateTreeCounts();
                        RefreshFilter();
                        NotifyUndoRedoStateChanged();
                    }
                });

            DispatchUndoableOperation(ResolveEffectiveDatabase(), op, () =>
            {
                if (batchItems.Count == 1)
                {
                    StatusText = $"已翻转管线 [{validRows[0].Id}] 流向，并归档至【已修复】";
                }
                else
                {
                    StatusText = $"已批量翻转 {batchItems.Count} 条管线流向，并归档至【已修复】";
                }
            });
        }

        /// <summary>
        /// 裁定单条“一管多箭头方向冲突”管线：选择采用同向箭头（写入 PIPE_FLOW_ARROW），
        /// 或采用反向箭头并同步翻转管线几何（写入 PIPE_FLOW_ARROW + ReverseCurve），完整接入撤销栈与属性表同步。
        /// </summary>
        public void ResolveSelectedFlowArrowConflict(bool useReverseArrow)
        {
            if (!TryGetSingleFlowConflictArrows(out PipeRowVm targetRow, out MatchItem bestSame, out MatchItem bestReverse))
                return;

            ObjectId pipeId = targetRow.TargetObjectId;
            if (pipeId.IsNull || !pipeId.IsValid || pipeId.IsErased)
            {
                StatusText = "选中的管线未关联有效 CAD 图元，无法裁定流向冲突";
                return;
            }

            MatchItem chosenArrow = useReverseArrow ? bestReverse : bestSame;
            if (chosenArrow == null || chosenArrow.Id.IsNull)
                return;

            string arrowHandle = chosenArrow.Id.Handle.ToString();
            CheckIssueItem beforeSnapshot = targetRow.SourceIssue.CloneSnapshot();

            ClearCadSelection();

            var op = new ResolveFlowArrowConflictOperation(
                pipeId,
                arrowHandle,
                chosenArrow.ArrowRot,
                reversePipe: useReverseArrow,
                beforeSnapshot: beforeSnapshot,
                onStateRestoredOrChanged: (curveId, snapshot, isUndo) =>
                {
                    if (snapshot != null)
                    {
                        ApplyIssueSnapshotToRow(targetRow, snapshot, refreshTreeAndFilter: false);
                    }
                    PaletteRefreshManager.SuppressIds(new[] { curveId });
                    GraphicManager.ClearAuxiliaryGraphics();
                    UpdateTreeCounts();
                    RefreshFilter();
                    NotifyUndoRedoStateChanged();
                });

            DispatchUndoableOperation(ResolveEffectiveDatabase(), op, () =>
            {
                string lxCode = GeometryHelper.ClassifyFlowDirectionCode(chosenArrow.ArrowRot);
                string lxLabel = Core.AttributeEditor.PipeAttributeSchemaReader.FormatForUiDisplay("LX", lxCode);
                StatusText = useReverseArrow
                    ? $"管线 [{targetRow.Id}] 已采用反向箭头 [{arrowHandle}]（{lxLabel}）并翻转流向，归档至【已修复】"
                    : $"管线 [{targetRow.Id}] 已确认采用同向箭头 [{arrowHandle}]（{lxLabel}），归档至【已修复】";
            });
        }

        /// <summary>
        /// 执行统一单轨撤销（交互式 AutoCAD 直接驱动原生 `_.U`，无头/离线库走本地撤销栈，BUG-20）。
        /// </summary>
        public void ExecuteUndo()
        {
            if (!CanUndo) return;

            _lastUndoRedoTimestampUtc = DateTime.UtcNow;
            try
            {
                GraphicManager.ClearAuxiliaryGraphics();
                CadNativeUndoBridge.RequestUndo(
                    ResolveEffectiveDatabase(),
                    onBusyBlocked: msg => StatusText = msg,
                    onLocalUndone: undoneOp =>
                    {
                        if (undoneOp != null)
                        {
                            StatusText = $"已撤销：{undoneOp.Description}";
                        }
                    });
            }
            catch (Exception ex)
            {
                NLog.LogManager.GetCurrentClassLogger().Error(ex, "ExecuteUndo 执行异常");
                StatusText = $"撤销操作失败：{ex.Message}";
            }
            finally
            {
                NotifyUndoRedoStateChanged();
            }
        }

        /// <summary>
        /// 执行统一单轨重做（交互式 AutoCAD 直接驱动原生 `_.MREDO 1`，无头/离线库走本地重做栈，BUG-20）。
        /// </summary>
        public void ExecuteRedo()
        {
            if (!CanRedo) return;

            _lastUndoRedoTimestampUtc = DateTime.UtcNow;
            try
            {
                GraphicManager.ClearAuxiliaryGraphics();
                CadNativeUndoBridge.RequestRedo(
                    ResolveEffectiveDatabase(),
                    onBusyBlocked: msg => StatusText = msg,
                    onLocalRedone: redoneOp =>
                    {
                        if (redoneOp != null)
                        {
                            StatusText = $"已重做：{redoneOp.Description}";
                        }
                    });
            }
            catch (Exception ex)
            {
                NLog.LogManager.GetCurrentClassLogger().Error(ex, "ExecuteRedo 执行异常");
                StatusText = $"重做操作失败：{ex.Message}";
            }
            finally
            {
                NotifyUndoRedoStateChanged();
            }
        }

        /// <summary>
        /// 当用户在 AutoCAD 宿主中按下 Ctrl+Z / Ctrl+Y 或点击 CAD 顶部撤销/重做按钮触发 U / UNDO / REDO / MREDO 命令时，
        /// 自动同步执行面板的 Undo / Redo 栈（带 300ms 去重防抖保护，避免与面板内部快捷键重复触发）。
        /// </summary>
        public bool SyncCadUndoRedoCommand(string cmdName)
        {
            if (string.IsNullOrWhiteSpace(cmdName))
                return false;

            if ((DateTime.UtcNow - _lastUndoRedoTimestampUtc).TotalMilliseconds < 300.0)
                return true;

            if (string.Equals(cmdName, "U", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cmdName, "UNDO", StringComparison.OrdinalIgnoreCase))
            {
                if (ActiveUndoRedoManager.CanUndo)
                {
                    ExecuteUndo();
                    return true;
                }
            }
            else if (string.Equals(cmdName, "REDO", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(cmdName, "MREDO", StringComparison.OrdinalIgnoreCase))
            {
                if (ActiveUndoRedoManager.CanRedo)
                {
                    ExecuteRedo();
                    return true;
                }
            }

            return false;
        }

        private PipeRowVm ResolveLiveRow(PipeRowVm candidateRow, CheckIssueItem snapshot)
        {
            if (candidateRow != null && Rows.Contains(candidateRow))
                return candidateRow;

            if (snapshot != null)
            {
                if (!string.IsNullOrWhiteSpace(snapshot.IssueId) &&
                    _issueIdToRowMap.TryGetValue(snapshot.IssueId, out PipeRowVm byIssueId) &&
                    byIssueId != null)
                {
                    return byIssueId;
                }

                if (!snapshot.TargetObjectId.IsNull &&
                    _objectIdToRowMap.TryGetValue(snapshot.TargetObjectId, out PipeRowVm byOid) &&
                    byOid != null)
                {
                    return byOid;
                }
            }

            if (candidateRow?.SourceIssue != null &&
                !string.IsNullOrWhiteSpace(candidateRow.SourceIssue.IssueId) &&
                _issueIdToRowMap.TryGetValue(candidateRow.SourceIssue.IssueId, out PipeRowVm byCandidateIssueId) &&
                byCandidateIssueId != null)
            {
                return byCandidateIssueId;
            }

            return candidateRow;
        }

        private void ApplyIssueSnapshotToRow(PipeRowVm row, CheckIssueItem snapshot, bool refreshTreeAndFilter = true)
        {
            if (snapshot == null) return;

            PipeRowVm liveRow = ResolveLiveRow(row, snapshot);
            if (liveRow == null) return;

            if (row != null && !ReferenceEquals(row, liveRow) && _selectedFilterSnapshot.Remove(row))
            {
                _selectedFilterSnapshot.Add(liveRow);
            }

            UnindexRowObjectIds(liveRow);
            liveRow.ApplyFromIssue(snapshot);
            if (!string.IsNullOrWhiteSpace(snapshot.IssueId))
            {
                _issueIdToRowMap[snapshot.IssueId] = liveRow;
            }
            IndexRowObjectIds(liveRow);
            var activeSession = DocumentSessionManager.GetActiveSession();

            if (!string.IsNullOrWhiteSpace(snapshot.IssueId) && activeSession != null)
            {
                activeSession.IssuesById[snapshot.IssueId] = snapshot;
            }

            if (!snapshot.TargetObjectId.IsNull)
            {
                _currentIssues[snapshot.TargetObjectId] = snapshot;
                if (activeSession != null)
                {
                    activeSession.CurrentIssues[snapshot.TargetObjectId] = snapshot;
                }
            }

            if (refreshTreeAndFilter)
            {
                UpdateTreeCounts();
                RefreshFilter();
            }
        }

        public void NotifyUndoRedoStateChanged()
        {
            InvalidateActionTargetsCache();
            OnPropertyChanged(nameof(UndoMenuHeader));
            OnPropertyChanged(nameof(RedoMenuHeader));
            OnPropertyChanged(nameof(UndoToolTipText));
            OnPropertyChanged(nameof(RedoToolTipText));
            OnPropertyChanged(nameof(ReversePipeMenuVisibility));
            OnPropertyChanged(nameof(ResolveFlowConflictMenuVisibility));
            OnPropertyChanged(nameof(PickFlowArrowMenuVisibility));
            OnPropertyChanged(nameof(PickFlowArrowMenuHeader));
            OnPropertyChanged(nameof(UnlinkFlowArrowMenuVisibility));
            OnPropertyChanged(nameof(UnlinkFlowArrowMenuHeader));
            OnPropertyChanged(nameof(FlowArrowFixSeparatorVisibility));
            OnPropertyChanged(nameof(ResolveFlowSameArrowMenuHeader));
            OnPropertyChanged(nameof(ResolveFlowReverseArrowMenuHeader));
            (ResolveFlowWithSameArrowCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (ResolveFlowWithReverseArrowCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (PickFlowArrowToLinkCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (UnlinkFlowArrowCommand as RelayCommand)?.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(EditInAttributePaletteVisibility));
            (EditSelectedInAttributePaletteCommand as RelayCommand)?.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(ReversePipeMenuHeader));
            OnPropertyChanged(nameof(BindGroupMenuVisibility));
            OnPropertyChanged(nameof(BindGroupMenuHeader));
            OnPropertyChanged(nameof(UngroupInvalidGroupMenuVisibility));
            OnPropertyChanged(nameof(UngroupInvalidGroupMenuHeader));
            RefreshBlockAttrFixMenuState();
            RefreshTextAnnotationLinkMenuState();
            RefreshPlanFixMenuState();
            OnPropertyChanged(nameof(ExecuteMaintenanceMenuVisibility));
            OnPropertyChanged(nameof(ExecuteMaintenanceMenuHeader));
            OnPropertyChanged(nameof(ConfirmNoBAndNoCMenuVisibility));
            OnPropertyChanged(nameof(ConfirmNoPreviousBMenuVisibility));
            OnPropertyChanged(nameof(ConfirmNoSurveyCMenuVisibility));
            OnPropertyChanged(nameof(MaintOption1Visibility));
            OnPropertyChanged(nameof(MaintOption1Header));
            OnPropertyChanged(nameof(MaintOption2Visibility));
            OnPropertyChanged(nameof(MaintOption2Header));
            OnPropertyChanged(nameof(MaintOption3Visibility));
            OnPropertyChanged(nameof(MaintOption3Header));
            RefreshManualMaintCaseMenuState();
            OnPropertyChanged(nameof(SyncQualityLengthMenuVisibility));
            OnPropertyChanged(nameof(SyncQualityLengthMenuHeader));
            OnPropertyChanged(nameof(MaintenanceSeparatorVisibility));
            OnPropertyChanged(nameof(MarkPendingMenuVisibility));
            OnPropertyChanged(nameof(MarkToRecheckMenuVisibility));
            OnPropertyChanged(nameof(MarkIgnoredMenuVisibility));
            OnPropertyChanged(nameof(MarkResolvedMenuVisibility));
            OnPropertyChanged(nameof(StatusMarkSeparatorVisibility));

            (UndoCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (RedoCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (MarkPendingCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (MarkToRecheckCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (MarkIgnoredCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (MarkModifiedCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (ReverseSelectedPipeCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (BindSelectedGroupCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (PickBlockAttrToBindCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (BindOrphanBlockToNearestPipeCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (PickPipeForOrphanBlockCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (EraseOrphanBlockAttrsCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (UngroupInvalidGroupCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (LinkSingleDirectTextCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (PickTextAnnotationToLinkCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (EditTextAnnotationCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (LinkOrphanTextToNearestPipeCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (PickPipeForOrphanTextCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (EraseOrphanTextAnnotationsCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (UnlinkTextAnnotationCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (MoveToRecommendedPlanLayerCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (EraseSelectedPlanEntitiesCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (ExecuteSelectedMaintenanceCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (ConfirmNoBAndNoCCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (ConfirmNoPreviousBCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (ConfirmNoSurveyCCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (MaintOption1Command as RelayCommand)?.RaiseCanExecuteChanged();
            (MaintOption2Command as RelayCommand)?.RaiseCanExecuteChanged();
            (MaintOption3Command as RelayCommand)?.RaiseCanExecuteChanged();
            (VerifyMaintenanceQualityCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (SyncQualityLengthCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (DetachMaintenanceXrefsCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }

        // ============================================================
        // Stage 8 Commit 8.10：市政管线“一张图”动态维护上下文感知菜单、人机确认与双图执行闭环
        // ============================================================
        public sealed class ManualMaintCaseOptionVm
        {
            public string Header { get; }
            public string CaseId { get; }
            public ICommand SelectCommand { get; }

            public ManualMaintCaseOptionVm(string header, string caseId, Action execute)
            {
                Header = header;
                CaseId = caseId;
                SelectCommand = new RelayCommand(_ => execute?.Invoke());
            }
        }

        private readonly RouteCandidateMatcher _maintReevaluator = new RouteCandidateMatcher();
        private readonly MaintenanceRuleEngine _manualCaseBuilder = new MaintenanceRuleEngine();
        private readonly ObservableCollection<ManualMaintCaseOptionVm> _manualMaintCaseOptions =
            new ObservableCollection<ManualMaintCaseOptionVm>();
        public ObservableCollection<ManualMaintCaseOptionVm> ManualMaintCaseOptions => _manualMaintCaseOptions;

        public IReadOnlyList<PipeRowVm> GetExecutableMaintenanceRows()
        {
            return GetActionTargetRows()
                .Where(r => r?.SourceIssue != null &&
                            string.Equals(r.SourceIssue.RuleId, MaintainPipeService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) &&
                            r.SourceIssue.Status == IssueReviewStatus.ToRecheck &&
                            (r.SourceIssue.RulePayload as MaintenanceIssuePayload)?.ResolveSelectedCandidate() != null)
                .ToList();
        }

        private IReadOnlyList<PipeRowVm> GetPendingOrActiveMaintenanceRows()
        {
            return GetActionTargetRows()
                .Where(r => r?.SourceIssue != null &&
                            string.Equals(r.SourceIssue.RuleId, MaintainPipeService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) &&
                            r.SourceIssue.Status != IssueReviewStatus.Resolved &&
                            r.SourceIssue.RulePayload is MaintenanceIssuePayload)
                .ToList();
        }

        public bool HasMaintenanceSessionRecords()
        {
            return Rows.Any(r => r?.SourceIssue != null &&
                                 string.Equals(r.SourceIssue.RuleId, MaintainPipeService.DefaultRuleId, StringComparison.OrdinalIgnoreCase));
        }

        public System.Windows.Visibility ExecuteMaintenanceMenuVisibility =>
            GetExecutableMaintenanceRows().Count > 0 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public string ExecuteMaintenanceMenuHeader
        {
            get
            {
                var rows = GetExecutableMaintenanceRows();
                if (rows.Count == 0)
                    return "确认并执行推荐方案";
                if (rows.Count == 1)
                {
                    var cand = (rows[0].SourceIssue.RulePayload as MaintenanceIssuePayload)?.ResolveSelectedCandidate();
                    return cand != null
                        ? $"确认并执行推荐方案 ({cand.CaseId} -> {cand.PlanResultCategory})"
                        : "确认并执行推荐方案";
                }
                return $"批量确认并执行推荐方案 (共 {rows.Count} 条)";
            }
        }

        public bool CanConfirmNoBAndNoC()
        {
            var rows = GetPendingOrActiveMaintenanceRows();
            return rows.Count > 0 && rows.Any(r =>
            {
                var mp = r.SourceIssue.RulePayload as MaintenanceIssuePayload;
                return mp?.MatchContext != null &&
                       !mp.MatchContext.HasResolvedSingleB &&
                       !mp.MatchContext.HasResolvedSingleC &&
                       (!mp.MatchContext.IsConfirmedNoB || !mp.MatchContext.IsConfirmedNoC);
            });
        }

        public bool CanConfirmNoPreviousB()
        {
            var rows = GetPendingOrActiveMaintenanceRows();
            return rows.Count > 0 && rows.Any(r =>
            {
                var mp = r.SourceIssue.RulePayload as MaintenanceIssuePayload;
                return mp?.MatchContext != null && !mp.MatchContext.IsConfirmedNoB;
            });
        }

        public bool CanConfirmNoSurveyC()
        {
            var rows = GetPendingOrActiveMaintenanceRows();
            return rows.Count > 0 && rows.Any(r =>
            {
                var mp = r.SourceIssue.RulePayload as MaintenanceIssuePayload;
                return mp?.MatchContext != null && !mp.MatchContext.IsConfirmedNoC;
            });
        }

        public System.Windows.Visibility ConfirmNoBAndNoCMenuVisibility =>
            CanConfirmNoBAndNoC() ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public System.Windows.Visibility ConfirmNoPreviousBMenuVisibility =>
            CanConfirmNoPreviousB() ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public System.Windows.Visibility ConfirmNoSurveyCMenuVisibility =>
            CanConfirmNoSurveyC() ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        private List<(string Label, Action Apply)> GetDynamicMaintOptions()
        {
            var opts = new List<(string Label, Action Apply)>();
            var rows = GetPendingOrActiveMaintenanceRows();
            if (rows.Count != 1)
                return opts;

            PipeRowVm singleRow = rows[0];
            var mp = singleRow.SourceIssue.RulePayload as MaintenanceIssuePayload;
            if (mp?.MatchContext == null)
                return opts;

            // 1. E005 规则交叉时，展示候选 CASE 供人工唯一选定
            if (mp.Evaluation?.ErrorCode == MaintenanceRuleEngine.ErrorRuleConflictOrUncovered &&
                mp.Evaluation.Candidates != null &&
                mp.Evaluation.Candidates.Count > 0)
            {
                foreach (ReviewCaseCandidate cand in mp.Evaluation.Candidates.Take(3))
                {
                    string cid = cand.CaseId;
                    opts.Add(($"选定处置方案：{cand.CaseId}（{cand.CaseTitle}）", () => SelectConflictCase(cid, singleRow)));
                }
                return opts;
            }

            // 2. E002 一对多候选 B 时，展示未被其他已修复管线占用的具体 B 句柄与管径供人工指定
            if ((mp.MatchContext.CandidatesB?.Count > 1 || mp.MatchContext.HasMultiPlanContentionOnB) &&
                mp.MatchContext.CandidatesB != null)
            {
                string planH = mp.MatchContext.PlanA?.Handle ?? string.Empty;
                foreach (PipeFeature bCand in mp.MatchContext.CandidatesB)
                {
                    if (bCand == null || string.IsNullOrWhiteSpace(bCand.Handle))
                        continue;

                    if (mp.ClaimedPreviousBByHandle != null &&
                        mp.ClaimedPreviousBByHandle.TryGetValue(bCand.Handle, out string ownerA) &&
                        !string.Equals(ownerA, planH, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string bh = bCand.Handle;
                    opts.Add(($"指定唯一同路由 B[{bh}] ({bCand.Diameter?.FormatDisplayText()})", () => SelectSpecificPreviousB(bh, singleRow)));
                    if (opts.Count >= 3)
                        break;
                }
                return opts;
            }

            // 3. E002 一对多候选 C 时，展示具体 C 句柄与管径供人工指定
            if (mp.MatchContext.CandidatesC != null && mp.MatchContext.CandidatesC.Count > 1)
            {
                foreach (PipeFeature cCand in mp.MatchContext.CandidatesC.Take(3))
                {
                    string ch = cCand.Handle;
                    opts.Add(($"指定唯一同路由 C[{ch}] ({cCand.Diameter?.FormatDisplayText()})", () => SelectSpecificSurveyC(ch, singleRow)));
                }
            }

            return opts;
        }

        public System.Windows.Visibility MaintOption1Visibility => GetDynamicMaintOptions().Count > 0 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        public string MaintOption1Header => GetDynamicMaintOptions().Count > 0 ? GetDynamicMaintOptions()[0].Label : string.Empty;

        public System.Windows.Visibility MaintOption2Visibility => GetDynamicMaintOptions().Count > 1 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        public string MaintOption2Header => GetDynamicMaintOptions().Count > 1 ? GetDynamicMaintOptions()[1].Label : string.Empty;

        public System.Windows.Visibility MaintOption3Visibility => GetDynamicMaintOptions().Count > 2 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        public string MaintOption3Header => GetDynamicMaintOptions().Count > 2 ? GetDynamicMaintOptions()[2].Label : string.Empty;

        /// <summary>
        /// 获取当前单选 CHKRULE 记录的手工指定处置方案候选列表（面向 E001 非圆管如 1D1、E005 零候选/三方冲突及已人工选定改选场景，BUG-23）。
        /// </summary>
        public IReadOnlyList<ReviewCaseCandidate> GetManualMaintCaseCandidates(out PipeRowVm targetRow)
        {
            targetRow = null;
            var rows = GetPendingOrActiveMaintenanceRows();
            if (rows.Count != 1)
                return Array.Empty<ReviewCaseCandidate>();

            PipeRowVm singleRow = rows[0];
            var mp = singleRow.SourceIssue.RulePayload as MaintenanceIssuePayload;
            if (mp?.MatchContext == null)
                return Array.Empty<ReviewCaseCandidate>();

            // 若因前置 CHKCUR（未知图层）或 CHKATTR（缺文字标注）被短路，保持前置修复透传，不混出手工 CASE 菜单
            if (!string.IsNullOrWhiteSpace(mp.PreconditionStage))
                return Array.Empty<ReviewCaseCandidate>();

            string errCode = mp.Evaluation?.ErrorCode ?? string.Empty;
            int evalCandCount = mp.Evaluation?.Candidates?.Count ?? 0;
            bool isNonPreconditionE001 = string.Equals(errCode, MaintenanceRuleEngine.ErrorUncomparableDiameter, StringComparison.OrdinalIgnoreCase);
            bool isZeroOrThreeWayE005 =
                string.Equals(errCode, MaintenanceRuleEngine.ErrorRuleConflictOrUncovered, StringComparison.OrdinalIgnoreCase) &&
                (evalCandCount == 0 ||
                 (mp.Evaluation?.ObjectiveDescription != null &&
                  mp.Evaluation.ObjectiveDescription.Contains("三方管径冲突")));
            bool isAlreadyManuallySelected = !string.IsNullOrWhiteSpace(mp.UserOverride?.SelectedCaseId);

            if (!isNonPreconditionE001 && !isZeroOrThreeWayE005 && !isAlreadyManuallySelected)
                return Array.Empty<ReviewCaseCandidate>();

            var candidates = _manualCaseBuilder.BuildManualOverrideCandidates(mp.MatchContext, mp.SpecialtyCode);
            if (candidates.Count == 0)
                return Array.Empty<ReviewCaseCandidate>();

            targetRow = singleRow;
            return candidates;
        }

        public System.Windows.Visibility ManualMaintCaseMenuVisibility =>
            GetManualMaintCaseCandidates(out _).Count > 0
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        private void RefreshManualMaintCaseMenuState()
        {
            _manualMaintCaseOptions.Clear();
            var candidates = GetManualMaintCaseCandidates(out PipeRowVm singleRow);
            if (singleRow != null && candidates.Count > 0)
            {
                foreach (ReviewCaseCandidate cand in candidates)
                {
                    string cid = cand.CaseId;
                    string label = !string.IsNullOrWhiteSpace(cand.CaseTitle)
                        ? cand.CaseTitle
                        : $"{cand.CaseId}：{cand.PlanResultCategory}";
                    _manualMaintCaseOptions.Add(new ManualMaintCaseOptionVm(
                        label,
                        cid,
                        () => SelectConflictCase(cid, singleRow)));
                }
            }
            OnPropertyChanged(nameof(ManualMaintCaseMenuVisibility));
        }

        /// <summary>
        /// 获取当前右键目标行中可一键同步管长基准与关联 ws 属性块 LEN 字段的 CHKQUAL 5.3 长度漂移行。
        /// </summary>
        public IReadOnlyList<PipeRowVm> GetSyncableQualityLengthRows()
        {
            return GetActionTargetRows()
                .Where(r => r?.SourceIssue != null &&
                            string.Equals(r.SourceIssue.RuleId, QualityCheckService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) &&
                            r.SourceIssue.Status != IssueReviewStatus.Resolved &&
                            !r.TargetObjectId.IsNull &&
                            r.TargetObjectId.IsValid &&
                            !r.TargetObjectId.IsErased &&
                            !string.IsNullOrWhiteSpace(r.SourceIssue.IssueId) &&
                            r.SourceIssue.IssueId.EndsWith(":LEN_DRIFT", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        public bool CanSyncSelectedQualityPipeLengths() => GetSyncableQualityLengthRows().Count > 0;

        public System.Windows.Visibility SyncQualityLengthMenuVisibility =>
            CanSyncSelectedQualityPipeLengths()
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public string SyncQualityLengthMenuHeader
        {
            get
            {
                var rows = GetSyncableQualityLengthRows();
                if (rows.Count > 1)
                    return $"批量同步更新 ws 属性块管长 (共 {rows.Count} 条)";
                if (rows.Count == 1)
                {
                    bool hasBlock = rows[0].SourceIssue.RelatedObjectIds != null &&
                                    rows[0].SourceIssue.RelatedObjectIds.Count > 0 &&
                                    !rows[0].SourceIssue.RelatedObjectIds[0].IsNull;
                    return hasBlock
                        ? "同步更新 ws 属性块管长 (LEN)"
                        : "同步更新已入库管线管长基准";
                }
                return "同步更新 ws 属性块管长 (LEN)";
            }
        }

        /// <summary>
        /// 一键同步更新选中 CHKQUAL 5.3 长度漂移行的入库管长基准与关联 ws 属性块 LEN 字段（支持批量及原生 Ctrl+Z / Ctrl+Y）。
        /// </summary>
        public void SyncSelectedQualityPipeLengths(AcadDb.Database explicitDb = null)
        {
            var targetRows = GetSyncableQualityLengthRows();
            if (targetRows.Count == 0)
                return;

            var rowsByPipeId = new Dictionary<ObjectId, List<(PipeRowVm Row, CheckIssueItem BeforeSnapshot)>>(targetRows.Count);
            var batchItems = new List<(ObjectId PipeId, ObjectId BlockId, CheckIssueItem BeforeSnapshot)>(targetRows.Count);
            var seenPipes = new HashSet<ObjectId>();

            foreach (PipeRowVm row in targetRows)
            {
                ObjectId pipeId = row.TargetObjectId;
                ObjectId blockId = (row.SourceIssue.RelatedObjectIds != null && row.SourceIssue.RelatedObjectIds.Count > 0)
                    ? row.SourceIssue.RelatedObjectIds[0]
                    : ObjectId.Null;

                CheckIssueItem snapshot = row.SourceIssue.CloneSnapshot();
                if (!rowsByPipeId.TryGetValue(pipeId, out var rowList))
                {
                    rowList = new List<(PipeRowVm, CheckIssueItem)>();
                    rowsByPipeId[pipeId] = rowList;
                }
                rowList.Add((row, snapshot));

                if (seenPipes.Add(pipeId))
                {
                    batchItems.Add((pipeId, blockId, snapshot));
                }
            }

            if (batchItems.Count == 0)
                return;

            AcadDb.Database targetDb = explicitDb
                ?? _activeDatabase
                ?? batchItems[0].PipeId.Database
                ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;

            ClearCadSelection();

            var op = new SyncQualityPipeLengthOperation(
                batchItems,
                (restoredList, isUndo) =>
                {
                    if (restoredList != null && restoredList.Count > 0)
                    {
                        var affectedIds = new List<ObjectId>(restoredList.Count * 2);
                        var session = targetDb != null
                            ? DocumentSessionManager.GetOrCreateSession(targetDb)
                            : DocumentSessionManager.GetActiveSession();

                        foreach (var item in restoredList)
                        {
                            affectedIds.Add(item.PipeId);
                            if (rowsByPipeId.TryGetValue(item.PipeId, out var matchedRows))
                            {
                                foreach (var pair in matchedRows)
                                {
                                    if (pair.Row?.SourceIssue?.RelatedObjectIds != null)
                                    {
                                        affectedIds.AddRange(pair.Row.SourceIssue.RelatedObjectIds);
                                    }

                                    CheckIssueItem targetSnap = isUndo
                                        ? pair.BeforeSnapshot?.CloneSnapshot()
                                        : item.Snapshot?.CloneSnapshot();
                                    if (targetSnap != null)
                                    {
                                        ApplyIssueSnapshotToRow(pair.Row, targetSnap, refreshTreeAndFilter: false);
                                        if (session != null && !string.IsNullOrWhiteSpace(targetSnap.IssueId))
                                        {
                                            session.IssuesById[targetSnap.IssueId] = targetSnap;
                                        }
                                    }
                                }
                            }
                        }

                        PaletteRefreshManager.SuppressIds(affectedIds);
                        GraphicManager.ClearAuxiliaryGraphics();
                        UpdateTreeCounts();
                        RefreshFilter();
                    }
                },
                targetDatabase: targetDb);

            DispatchUndoableOperation(targetDb, op, () =>
            {
                StatusText = batchItems.Count == 1
                    ? $"已同步更新管线 [{targetRows[0].Id}] 管长基准与 ws 属性块 LEN 并归档至【已修复】"
                    : $"已批量同步更新 {batchItems.Count} 条管线的管长基准与 ws 属性块 LEN";
            });
        }

        public System.Windows.Visibility MaintenanceSeparatorVisibility =>
            (ExecuteMaintenanceMenuVisibility == System.Windows.Visibility.Visible ||
             ConfirmNoBAndNoCMenuVisibility == System.Windows.Visibility.Visible ||
             ConfirmNoPreviousBMenuVisibility == System.Windows.Visibility.Visible ||
             ConfirmNoSurveyCMenuVisibility == System.Windows.Visibility.Visible ||
             MaintOption1Visibility == System.Windows.Visibility.Visible ||
             ManualMaintCaseMenuVisibility == System.Windows.Visibility.Visible ||
             SyncQualityLengthMenuVisibility == System.Windows.Visibility.Visible)
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        private void ExecuteDynamicMaintOption(int index)
        {
            var opts = GetDynamicMaintOptions();
            if (index >= 0 && index < opts.Count)
            {
                opts[index].Apply?.Invoke();
            }
        }

        /// <summary>
        /// 人工确认选中动态维护记录“无对应上版 B”或“无对应勘测 C”，实时重评规则进入待复核。
        /// </summary>
        public void ConfirmMaintenanceNoPeer(bool confirmNoB, bool confirmNoC)
        {
            var targetRows = GetPendingOrActiveMaintenanceRows();
            if (targetRows.Count == 0)
                return;

            foreach (PipeRowVm row in targetRows)
            {
                if (!(row.SourceIssue.RulePayload is MaintenanceIssuePayload mp))
                    continue;

                if (confirmNoB)
                {
                    mp.UserOverride.ConfirmNoB = true;
                    mp.UserOverride.SelectedBHandle = null;
                }
                if (confirmNoC)
                {
                    mp.UserOverride.ConfirmNoC = true;
                    mp.UserOverride.SelectedCHandle = null;
                }

                _maintReevaluator.ReevaluateSingleIssue(row.SourceIssue);
                row.ApplyFromIssue(row.SourceIssue);
            }

            UpdateTreeCounts();
            RefreshFilter();
            NotifyUndoRedoStateChanged();

            string targetDesc = confirmNoB && confirmNoC ? "无对应 B 与 C" : (confirmNoB ? "无对应上版 B" : "无对应勘测 C");
            StatusText = targetRows.Count == 1
                ? $"管线 [{targetRows[0].Id}] 已确认{targetDesc}，状态更新为：{targetRows[0].Status}"
                : $"已批量为 {targetRows.Count} 条记录确认{targetDesc}";
        }

        public void SelectSpecificPreviousB(string bHandle, PipeRowVm explicitRow = null)
        {
            PipeRowVm row = explicitRow ?? GetPendingOrActiveMaintenanceRows().FirstOrDefault();
            if (row == null || !(row.SourceIssue?.RulePayload is MaintenanceIssuePayload mp))
                return;

            mp.UserOverride.ConfirmNoB = false;
            mp.UserOverride.SelectedBHandle = bHandle;
            _maintReevaluator.ReevaluateSingleIssue(row.SourceIssue);
            row.ApplyFromIssue(row.SourceIssue);
            UpdateTreeCounts();
            RefreshFilter();
            NotifyUndoRedoStateChanged();
            StatusText = $"管线 [{row.Id}] 已指定同路由上版 B[{bHandle}]，当前状态：{row.Status}";
        }

        public void SelectSpecificSurveyC(string cHandle, PipeRowVm explicitRow = null)
        {
            PipeRowVm row = explicitRow ?? GetPendingOrActiveMaintenanceRows().FirstOrDefault();
            if (row == null || !(row.SourceIssue?.RulePayload is MaintenanceIssuePayload mp))
                return;

            mp.UserOverride.ConfirmNoC = false;
            mp.UserOverride.SelectedCHandle = cHandle;
            _maintReevaluator.ReevaluateSingleIssue(row.SourceIssue);
            row.ApplyFromIssue(row.SourceIssue);
            UpdateTreeCounts();
            RefreshFilter();
            NotifyUndoRedoStateChanged();
            StatusText = $"管线 [{row.Id}] 已指定同路由勘测 C[{cHandle}]，当前状态：{row.Status}";
        }

        public void SelectConflictCase(string caseId, PipeRowVm explicitRow = null)
        {
            PipeRowVm row = explicitRow ?? GetPendingOrActiveMaintenanceRows().FirstOrDefault();
            if (row == null || !(row.SourceIssue?.RulePayload is MaintenanceIssuePayload mp))
                return;

            mp.UserOverride.SelectedCaseId = caseId;
            _maintReevaluator.ReevaluateSingleIssue(row.SourceIssue);
            row.ApplyFromIssue(row.SourceIssue);
            UpdateTreeCounts();
            RefreshFilter();
            NotifyUndoRedoStateChanged();
            StatusText = $"管线 [{row.Id}] 已人工选定处置方案 [{caseId}]，进入【待复核】";
        }

        /// <summary>
        /// 单条或批量执行已处于【待复核 (ToRecheck)】状态的动态维护方案（含 CASE-07 / CASE-08 二次确认拦截与双库同步 Undo/Redo）。
        /// </summary>
        public IReadOnlyList<MaintenanceExecutionReceipt> ExecuteSelectedMaintenanceCases(AcadDb.Database explicitPlanDb = null)
        {
            var execRows = GetExecutableMaintenanceRows();
            if (execRows.Count == 0)
            {
                StatusText = "当前未选中可执行的【待复核】动态维护记录";
                return Array.Empty<MaintenanceExecutionReceipt>();
            }

            var planDb = explicitPlanDb ?? _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (planDb == null)
            {
                StatusText = "当前无活动主图数据库，无法执行动态维护方案";
                return Array.Empty<MaintenanceExecutionReceipt>();
            }

            // 检查是否包含需二次确认的高风险转层操作（CASE-07 旧 B 转待补测 / CASE-08 旧 B 转删除标记）
            var secondaryConfirmRows = execRows
                .Where(r => (r.SourceIssue.RulePayload as MaintenanceIssuePayload)?.ResolveSelectedCandidate()?.RequiresSecondaryConfirmation == true)
                .ToList();

            if (secondaryConfirmRows.Count > 0)
            {
                var previews = secondaryConfirmRows
                    .Take(5)
                    .Select(r =>
                    {
                        var mp = (MaintenanceIssuePayload)r.SourceIssue.RulePayload;
                        var cand = mp.ResolveSelectedCandidate();
                        return $"• 管线 A[{r.Id}] -> {cand.CaseId}：{cand.CaseTitle}（上版 B[{mp.MatchContext?.MatchedB?.Handle}]）";
                    });

                string confirmTitle = "动态维护上版管线转层二次确认";
                string confirmMsg =
                    $"[Title]即将执行 {secondaryConfirmRows.Count} 项涉及上版数据(B.dwg)转待补测或删除标记的操作\n" +
                    $"{string.Join("\n", previews)}\n" +
                    "[Hint]上版管线不会物理删除，将转入待补测或已入库管线删除图层并支持 Ctrl+Z 同步撤销。是否确认继续？";

                bool confirmed = true;
                if (CustomMaintenanceConfirmationLauncher != null)
                {
                    confirmed = CustomMaintenanceConfirmationLauncher(confirmTitle, confirmMsg);
                }
                else if (!ConfigManager.IsHeadlessOrSuppressedUi)
                {
                    confirmed = CadDialogService.ShowConfirmation(confirmMsg, confirmTitle, MessageBoxType.Warning);
                }

                if (!confirmed)
                {
                    StatusText = "已取消动态维护方案执行";
                    return Array.Empty<MaintenanceExecutionReceipt>();
                }
            }

            var session = DocumentSessionManager.GetOrCreateSession(planDb);
            var issueList = execRows.Select(r => r.SourceIssue).ToList();
            var rowByIssueId = execRows.ToDictionary(r => r.SourceIssue.IssueId, r => r, StringComparer.OrdinalIgnoreCase);

            ClearCadSelection();

            var op = new ExecuteMaintenanceCaseOperation(
                planDb,
                issueList,
                session?.MaintenanceExecutor ?? new CadMaintenanceExecutor(),
                explicitPreviousDb: ExplicitPreviousDatabaseForMaintenance,
                roleRegistry: session?.MaintenanceRoleRegistry,
                onBatchCompleted: (affectedIssues, isUndo) =>
                {
                    foreach (CheckIssueItem item in issueList)
                    {
                        if (item != null && rowByIssueId.TryGetValue(item.IssueId, out PipeRowVm rowVm))
                        {
                            PipeRowVm live = ResolveLiveRow(rowVm, item) ?? rowVm;
                            live.ApplyFromIssue(item);
                        }
                    }

                    if (affectedIssues != null)
                    {
                        PaletteRefreshManager.SuppressIds(affectedIssues.Select(i => i.TargetObjectId).Where(id => !id.IsNull));
                    }
                    GraphicManager.ClearAuxiliaryGraphics();
                    UpdateTreeCounts();
                    RefreshFilter();
                    NotifyUndoRedoStateChanged();
                },
                onReceiptProduced: (issue, receipt) =>
                {
                    if (session != null && receipt != null)
                    {
                        if (receipt.Succeeded && !receipt.SkippedAsAlreadyExecuted)
                        {
                            session.RecordCommittedReceipt(receipt);
                        }
                        session.MaintenanceAuditLogger.LogExecution(issue, receipt);
                    }
                });

            DispatchUndoableOperation(planDb, op, () =>
            {
                int okCount = op.LastReceipts.Count(r => r.Succeeded);
                int failCount = op.LastReceipts.Count - okCount;
                if (failCount == 0)
                {
                    StatusText = okCount == 1
                        ? $"已执行管线 [{execRows[0].Id}] 维护方案并同步更新 A/B 图纸（已归档至【已修复】）"
                        : $"已批量执行 {okCount} 条动态维护方案并同步更新 A/B 图纸";
                }
                else
                {
                    var firstErr = op.LastReceipts.FirstOrDefault(r => !r.Succeeded);
                    StatusText = $"执行完成：成功 {okCount} 条，拦截 {failCount} 条（{firstErr?.Message}）";
                }
            });

            return op.LastReceipts;
        }

        /// <summary>
        /// 执行当前会话的动态维护六项成果质量与四类结果图层长度守恒核验（E007）。
        /// </summary>
        public MaintenanceQualityReport ExecuteVerifyMaintenanceQuality(AcadDb.Database explicitPlanDb = null)
        {
            var planDb = explicitPlanDb ?? _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (planDb == null)
            {
                StatusText = "当前无活动主图数据库，无法执行成果质量核验";
                return null;
            }

            var session = DocumentSessionManager.GetOrCreateSession(planDb);
            string prevPath = session?.DatasetContext?.PreviousDataSource?.FilePath;
            var checker = new MaintenanceQualityChecker();
            MaintenanceQualityReport report = checker.VerifyOutcomes(
                planDb,
                session?.InitialPlanLengthsByHandle,
                session?.ExecutedMaintenanceReceipts,
                prevPath,
                ExplicitPreviousDatabaseForMaintenance);

            if (session != null)
            {
                session.LastMaintenanceQualityReport = report;
            }

            StatusText = report.SummaryMessage;
            if (!ConfigManager.IsHeadlessOrSuppressedUi)
            {
                CadDialogService.ShowMessage(
                    $"[Title]{(report.IsAllPassed ? "年度动态维护成果质量与长度守恒核验通过" : "成果质量核验检出异常")}\n[Info]{report.SummaryMessage}",
                    "动态维护成果质量核验",
                    report.IsAllPassed ? MessageBoxType.Info : MessageBoxType.Warning);
            }

            return report;
        }

        /// <summary>
        /// 一键卸载主图中的全部动态维护参考底图（REF_上版数据、REF_勘测数据），恢复独立纯净 DWG 成果状态。
        /// </summary>
        public int ExecuteDetachMaintenanceXrefs(AcadDb.Database explicitPlanDb = null)
        {
            var planDb = explicitPlanDb ?? _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            IsReferenceXrefMenuOpen = false;
            if (planDb == null)
            {
                StatusText = "当前无活动主图数据库，无法卸载外部参照";
                return 0;
            }

            var xrefMgr = new WorkbenchXrefManager();
            int count = xrefMgr.DetachReferenceXrefs(planDb);
            RefreshReferenceXrefState(planDb);
            StatusText = count > 0
                ? $"已成功卸载 {count} 个外部参照底图，当前主图已恢复独立纯净成果状态"
                : "当前主图中无已挂载的参考底图外部参照";
            return count;
        }

        private bool _isReferenceXrefMenuOpen;
        private bool _isReferenceXrefVisible;
        private bool _isPreviousXrefAttached;
        private bool _isPreviousXrefVisible;
        private bool _isSurveyXrefAttached;
        private bool _isSurveyXrefVisible;
        private int _attachedReferenceXrefCount;
        private string _attachedReferenceXrefNamesText = string.Empty;

        /// <summary>
        /// 顶部工具栏【参考底图 ▾】下拉菜单是否处于展开状态（展开时自动同步 CAD 原生 LAYER 状态，Stage 11 Commit 11.3）。
        /// </summary>
        public bool IsReferenceXrefMenuOpen
        {
            get => _isReferenceXrefMenuOpen;
            set
            {
                if (Set(ref _isReferenceXrefMenuOpen, value) && value)
                {
                    RefreshReferenceXrefState();
                }
            }
        }

        /// <summary>
        /// 当前活动主图中是否存在任一处于可见状态的参考底图（驱动顶部【参考底图 ▾】按钮透蓝激活膜）。
        /// </summary>
        public bool IsReferenceXrefVisible => _isReferenceXrefVisible;

        public bool IsPreviousXrefAttached => _isPreviousXrefAttached;
        public bool IsPreviousXrefVisible => _isPreviousXrefVisible;
        public bool IsSurveyXrefAttached => _isSurveyXrefAttached;
        public bool IsSurveyXrefVisible => _isSurveyXrefVisible;
        public bool HasAnyAttachedReferenceXref => _isPreviousXrefAttached || _isSurveyXrefAttached;

        public string PreviousXrefAttachToolTip => _isPreviousXrefAttached
            ? "上版数据（当前：已加载）\n点击取消勾选，单独卸载 REF_上版数据 外部参照及依赖图层。"
            : "上版数据（当前：未加载）\n点击勾选，按数据源路径单独加载并显示 REF_上版数据 外部参照。";

        public string PreviousXrefBulbToolTip => !_isPreviousXrefAttached
            ? "上版数据显隐（当前：未加载）\n点击灯泡可直接加载并显示上版数据参考底图。"
            : (_isPreviousXrefVisible
                ? "上版数据显隐（当前：显示中）\n点击关闭 REF_上版数据 全部参照图层（保持外部参照加载状态，与原生 LAYER 同步）。"
                : "上版数据显隐（当前：已隐藏）\n点击重新开启 REF_上版数据 全部参照图层（与原生 LAYER 同步）。");

        public string SurveyXrefAttachToolTip => _isSurveyXrefAttached
            ? "勘测管（当前：已加载）\n点击取消勾选，单独卸载 REF_勘测数据 外部参照及依赖图层。"
            : "勘测管（当前：未加载）\n点击勾选，按数据源路径单独加载并显示 REF_勘测数据 外部参照。";

        public string SurveyXrefBulbToolTip => !_isSurveyXrefAttached
            ? "勘测管显隐（当前：未加载）\n点击灯泡可直接加载并显示勘测管参考底图。"
            : (_isSurveyXrefVisible
                ? "勘测管显隐（当前：显示中）\n点击关闭 REF_勘测数据 全部参照图层（保持外部参照加载状态，与原生 LAYER 同步）。"
                : "勘测管显隐（当前：已隐藏）\n点击重新开启 REF_勘测数据 全部参照图层（与原生 LAYER 同步）。");

        /// <summary>
        /// 顶部工具栏 `[参考底图 ▾]` 下拉按钮的双层卡片悬停提示文本（Stage 11 Commit 11.3）。
        /// </summary>
        public string ReferenceXrefToolTipText
        {
            get
            {
                if (_attachedReferenceXrefCount <= 0)
                {
                    return "参考底图管理（当前：未加载）\n点击展开下拉菜单，可分别按需加载/卸载或开关显示【上版数据】与【勘测管】参考底图。";
                }

                if (_isReferenceXrefVisible)
                {
                    return $"参考底图管理（当前：已显示 {_attachedReferenceXrefNamesText}）\n点击展开下拉菜单：左侧复选框控制单套加载/卸载，右侧灯泡控制单套图层显隐（与原生 LAYER 同步），底部支持一键卸载全部底图。";
                }

                return $"参考底图管理（当前：已加载但均隐藏 — {_attachedReferenceXrefNamesText}）\n点击展开下拉菜单，可点亮对应灯泡恢复显示，或点击底部一键卸载全部外部参照。";
            }
        }

        public bool HasAttachedReferenceXrefs(AcadDb.Database explicitPlanDb = null)
        {
            var planDb = explicitPlanDb ?? _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (planDb == null)
                return false;

            try
            {
                var summary = new WorkbenchXrefManager().GetReferenceXrefVisibilitySummary(planDb);
                return summary.AttachedCount > 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 同步刷新当前文档的分项参考底图挂载与可见性状态（驱动下拉菜单复选框、灯泡明暗与顶部按钮激活膜更新）。
        /// </summary>
        public void RefreshReferenceXrefState(AcadDb.Database explicitPlanDb = null)
        {
            var planDb = explicitPlanDb ?? _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            bool prevAttached = false, prevVisible = false;
            bool survAttached = false, survVisible = false;
            var attachedNames = new List<string>(2);

            if (planDb != null)
            {
                try
                {
                    var xrefMgr = new WorkbenchXrefManager();
                    var pairState = xrefMgr.GetReferenceXrefPairState(planDb);

                    prevAttached = pairState.Previous.IsAttached;
                    prevVisible = pairState.Previous.IsVisible;
                    survAttached = pairState.Survey.IsAttached;
                    survVisible = pairState.Survey.IsVisible;

                    if (prevAttached) attachedNames.Add(WorkbenchXrefManager.DefaultPreviousXrefName);
                    if (survAttached) attachedNames.Add(WorkbenchXrefManager.DefaultSurveyXrefName);
                }
                catch
                {
                    // 忽略瞬态读取异常
                }
            }

            int attachedCount = attachedNames.Count;
            bool newVisible = prevVisible || survVisible;
            string namesText = attachedNames.Count > 0 ? string.Join("、", attachedNames) : string.Empty;

            bool changed = (_isReferenceXrefVisible != newVisible) ||
                           (_isPreviousXrefAttached != prevAttached) ||
                           (_isPreviousXrefVisible != prevVisible) ||
                           (_isSurveyXrefAttached != survAttached) ||
                           (_isSurveyXrefVisible != survVisible) ||
                           (_attachedReferenceXrefCount != attachedCount) ||
                           !string.Equals(_attachedReferenceXrefNamesText, namesText, StringComparison.Ordinal);

            _isPreviousXrefAttached = prevAttached;
            _isPreviousXrefVisible = prevVisible;
            _isSurveyXrefAttached = survAttached;
            _isSurveyXrefVisible = survVisible;
            _isReferenceXrefVisible = newVisible;
            _attachedReferenceXrefCount = attachedCount;
            _attachedReferenceXrefNamesText = namesText;

            if (changed)
            {
                OnPropertyChanged(nameof(IsPreviousXrefAttached));
                OnPropertyChanged(nameof(IsPreviousXrefVisible));
                OnPropertyChanged(nameof(IsSurveyXrefAttached));
                OnPropertyChanged(nameof(IsSurveyXrefVisible));
                OnPropertyChanged(nameof(HasAnyAttachedReferenceXref));
                OnPropertyChanged(nameof(IsReferenceXrefVisible));
                OnPropertyChanged(nameof(ReferenceXrefToolTipText));
                OnPropertyChanged(nameof(PreviousXrefAttachToolTip));
                OnPropertyChanged(nameof(PreviousXrefBulbToolTip));
                OnPropertyChanged(nameof(SurveyXrefAttachToolTip));
                OnPropertyChanged(nameof(SurveyXrefBulbToolTip));
                CommandManager.InvalidateRequerySuggested();
            }
        }

        /// <summary>
        /// 响应参考底图下拉菜单单行左侧复选框：单独加载（Attach）或单独卸载（Detach）指定套参考底图（Stage 11 Commit 11.3）。
        /// </summary>
        public bool ExecuteToggleSingleReferenceXrefAttach(bool isPreviousData, AcadDb.Database explicitPlanDb = null)
        {
            var planDb = explicitPlanDb ?? _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            string label = isPreviousData ? "上版数据" : "勘测管";
            string xrefName = isPreviousData
                ? WorkbenchXrefManager.DefaultPreviousXrefName
                : WorkbenchXrefManager.DefaultSurveyXrefName;

            if (planDb == null)
            {
                StatusText = $"当前无活动 CAD 文档，无法操作{label}参考底图";
                return false;
            }

            _activeDatabase = planDb;
            var xrefMgr = new WorkbenchXrefManager();
            var curState = xrefMgr.GetSingleReferenceXrefState(planDb, xrefName);

            if (curState.IsAttached)
            {
                xrefMgr.DetachSingleReferenceXref(planDb, xrefName);
                RefreshReferenceXrefState(planDb);
                StatusText = $"已卸载{label}参考底图（{xrefName}）";
                return false;
            }

            var session = DocumentSessionManager.GetOrCreateSession(planDb);
            var ctx = session?.DatasetContext ?? new Core.DataSource.PipeDatasetContext();
            var targetDs = isPreviousData ? ctx.PreviousDataSource : ctx.SurveyDataSource;

            if (targetDs == null || !targetDs.IsValid)
            {
                new Core.DataSource.DataSourceService().TryAutoResolveDataSources(
                    planDb,
                    ctx,
                    needPreviousData: isPreviousData,
                    needSurveyData: !isPreviousData);
                targetDs = isPreviousData ? ctx.PreviousDataSource : ctx.SurveyDataSource;
            }

            if ((targetDs == null || !targetDs.IsValid) &&
                (!ConfigManager.IsHeadlessOrSuppressedUi || CustomDataSourceDialogLauncher != null))
            {
                IsReferenceXrefMenuOpen = false;
                bool confirmed = CheckPipelineCoordinator.OpenDataSourceSettings(planDb, ctx, CustomDataSourceDialogLauncher);
                RefreshDataSourceSummaryText(planDb);
                targetDs = isPreviousData ? ctx.PreviousDataSource : ctx.SurveyDataSource;
                if (!confirmed || targetDs == null || !targetDs.IsValid)
                {
                    RefreshReferenceXrefState(planDb);
                    StatusText = $"尚未配置有效的{label}文件路径，已取消加载";
                    return false;
                }
            }

            xrefMgr.AttachSingleReferenceXref(planDb, ctx, isPreviousData: isPreviousData, forceVisible: true);
            RefreshReferenceXrefState(planDb);

            bool nowAttached = isPreviousData ? _isPreviousXrefAttached : _isSurveyXrefAttached;
            if (nowAttached)
            {
                string warnSuffix = xrefMgr.LastWarnings.Count > 0
                    ? $"（注意：{string.Join("；", xrefMgr.LastWarnings)}）"
                    : string.Empty;
                StatusText = $"已加载并显示{label}参考底图（{xrefName}）{warnSuffix}";
                return true;
            }

            StatusText = xrefMgr.LastWarnings.Count > 0
                ? $"加载{label}参考底图失败：{string.Join("；", xrefMgr.LastWarnings)}"
                : $"尚未配置有效的{label}外部图纸，请先点击工具栏【数据源】配置路径";
            return false;
        }

        /// <summary>
        /// 响应参考底图下拉菜单单行右侧灯泡按钮：在保持挂载状态前提下单独切换图层显隐；若尚未挂载则便捷加载并点亮（Stage 11 Commit 11.3）。
        /// </summary>
        public bool ExecuteToggleSingleReferenceXrefVisibility(bool isPreviousData, AcadDb.Database explicitPlanDb = null)
        {
            var planDb = explicitPlanDb ?? _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            string label = isPreviousData ? "上版数据" : "勘测管";
            string xrefName = isPreviousData
                ? WorkbenchXrefManager.DefaultPreviousXrefName
                : WorkbenchXrefManager.DefaultSurveyXrefName;

            if (planDb == null)
            {
                StatusText = $"当前无活动 CAD 文档，无法切换{label}参考底图显示状态";
                return false;
            }

            _activeDatabase = planDb;
            var xrefMgr = new WorkbenchXrefManager();
            var curState = xrefMgr.GetSingleReferenceXrefState(planDb, xrefName);

            if (!curState.IsAttached)
            {
                return ExecuteToggleSingleReferenceXrefAttach(isPreviousData, planDb);
            }

            bool targetVisible = !curState.IsVisible;
            try
            {
                xrefMgr.SetSingleReferenceXrefVisibility(planDb, xrefName, targetVisible);
            }
            catch (Exception ex)
            {
                StatusText = $"切换{label}参考底图显隐失败：{ex.Message}";
                return curState.IsVisible;
            }

            RefreshReferenceXrefState(planDb);
            bool nowVisible = isPreviousData ? _isPreviousXrefVisible : _isSurveyXrefVisible;
            StatusText = nowVisible
                ? $"已显示{label}参考底图（{xrefName}）"
                : $"已隐藏{label}参考底图（{xrefName}，保持加载状态）";
            return nowVisible;
        }

        /// <summary>
        /// 响应工具栏 `[参考底图]` 快捷显隐切换按钮（Stage 9 Commit 9.3）：
        /// 1. 若当前主图尚未挂载参考底图，自动按当前会话或 Config.json 记忆数据源挂载并显示；
        /// 2. 若当前底图处于显示状态，毫秒级切换为隐藏；
        /// 3. 若当前底图处于隐藏状态，毫秒级恢复显示。
        /// </summary>
        public bool ExecuteToggleReferenceXrefs(AcadDb.Database explicitPlanDb = null)
        {
            var planDb = explicitPlanDb ?? _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (planDb == null)
            {
                StatusText = "当前无活动 CAD 文档，无法切换参考底图显示状态";
                return false;
            }

            _activeDatabase = planDb;
            var xrefMgr = new WorkbenchXrefManager();
            var summary = xrefMgr.GetReferenceXrefVisibilitySummary(planDb);

            if (summary.AttachedCount == 0)
            {
                var session = DocumentSessionManager.GetOrCreateSession(planDb);
                var ctx = session?.DatasetContext ?? new Core.DataSource.PipeDatasetContext();
                bool hasValidSource = (ctx.PreviousDataSource != null && ctx.PreviousDataSource.IsValid) ||
                                      (ctx.SurveyDataSource != null && ctx.SurveyDataSource.IsValid);
                if (!hasValidSource)
                {
                    var dsSvc = new Core.DataSource.DataSourceService();
                    dsSvc.TryAutoResolveDataSources(planDb, ctx, needPreviousData: true, needSurveyData: true);
                }

                xrefMgr.EnsureDataSourceOverlayXrefs(planDb, ctx, includePrevious: true, includeSurvey: true, forceVisible: true);
                RefreshReferenceXrefState(planDb);

                if (_attachedReferenceXrefCount > 0)
                {
                    string warnSuffix = xrefMgr.LastWarnings.Count > 0
                        ? $"（注意：{string.Join("；", xrefMgr.LastWarnings)}）"
                        : string.Empty;
                    StatusText = $"已自动挂载并显示参考底图：{_attachedReferenceXrefNamesText}{warnSuffix}";
                    return true;
                }

                StatusText = xrefMgr.LastWarnings.Count > 0
                    ? $"挂载参考底图失败：{string.Join("；", xrefMgr.LastWarnings)}"
                    : "尚未关联有效的外部上版或勘测图纸，请先点击工具栏【数据源】配置路径";
                return false;
            }

            bool targetVisible = summary.VisibleCount == 0;
            try
            {
                xrefMgr.SetReferenceXrefsVisibility(planDb, targetVisible);
            }
            catch (Exception ex)
            {
                RefreshReferenceXrefState(planDb);
                StatusText = $"切换参考底图显示状态失败：{ex.Message}";
                return _isReferenceXrefVisible;
            }

            RefreshReferenceXrefState(planDb);
            StatusText = targetVisible
                ? $"已开启参考底图图层（{_attachedReferenceXrefNamesText}），与 CAD 原生 LAYER 图层管理器实时同步"
                : $"已关闭参考底图图层（{_attachedReferenceXrefNamesText}），再次点击【参考底图】按钮或在 LAYER 中可随时点亮任意子图层";
            return _isReferenceXrefVisible;
        }

        private static bool IsEntityValidForDatabase(ObjectId id, AcadDb.Database targetDb)
        {
            return !id.IsNull &&
                   id.IsValid &&
                   !id.IsErased &&
                   targetDb != null &&
                   !targetDb.IsDisposed &&
                   WorkbenchXrefManager.IsSameDatabase(id.Database, targetDb);
        }

        /// <summary>
        /// 选中或缩放定位到当前选中行（单行或多行）对应的全部 CAD 实体，并按需绘制一对多瞬态辅助线（Commit 5.5 & Stage 2 Commit 2.3）。
        /// 当记录对应上版缺失管段（TargetObjectId == ObjectId.Null）但包含有效坐标时，支持直接按代表点坐标缩放 CAD 视口。
        /// </summary>
        public void ZoomToSelectedRow(bool isZoomTo)
        {
            if (_isSyncingSelection) return;

            var targetRows = GetActionTargetRows();
            if (targetRows.Count == 0) return;

            var doc = AcadApp.DocumentManager?.MdiActiveDocument;
            if (doc == null || doc.IsDisposed || doc.Database == null || doc.Database.IsDisposed)
                return;

            // 严防异步回调或切图临界期将旧文档的问题高亮/选集写入到当前新活动文档
            if (_activeDatabase != null && !WorkbenchXrefManager.IsSameDatabase(doc.Database, _activeDatabase))
                return;

            // 真实交互模式下若当前命令行正在执行 CAD 命令（如 LINE/MOVE/ZOOM），禁止无模式面板抢占图面选集与视口
            if (!ConfigManager.IsHeadlessOrSuppressedUi && !string.IsNullOrEmpty(doc.CommandInProgress))
                return;

            AcadDb.Database activeDb = doc.Database;

            var primaryPipeIds = targetRows
                .Select(r => r.TargetObjectId)
                .Where(id => IsEntityValidForDatabase(id, activeDb))
                .Distinct()
                .ToArray();

            var validIds = targetRows
                .SelectMany(r =>
                {
                    var ids = new List<ObjectId>();
                    if (!r.TargetObjectId.IsNull)
                        ids.Add(r.TargetObjectId);
                    if (r.SourceIssue?.RelatedObjectIds != null)
                        ids.AddRange(r.SourceIssue.RelatedObjectIds);
                    if (r.SourceIssue?.PossibleMatches != null)
                        ids.AddRange(r.SourceIssue.PossibleMatches.Select(m => m.Id));
                    return ids;
                })
                .Where(id => IsEntityValidForDatabase(id, activeDb))
                .Distinct()
                .ToArray();

            if (validIds.Length == 0)
            {
                var selectedIssuesFallback = targetRows
                    .Select(r => r?.SourceIssue)
                    .Where(i => i != null)
                    .ToList();
                using (isZoomTo
                    ? WorkbenchXrefManager.AcquireDocumentLockIfNeeded(activeDb)
                    : WorkbenchXrefManager.AcquireReadDocumentLockIfNeeded(activeDb))
                {
                    if (selectedIssuesFallback.Count > 0)
                    {
                        GraphicManager.DrawIssueHighlights(activeDb, selectedIssuesFallback);
                        try { doc.Editor.UpdateScreen(); } catch { }
                    }

                    var firstWithLoc = targetRows.FirstOrDefault(r =>
                        r?.SourceIssue != null &&
                        (Math.Abs(r.SourceIssue.Location.X) > 1e-3 || Math.Abs(r.SourceIssue.Location.Y) > 1e-3));

                    if (isZoomTo && firstWithLoc != null)
                    {
                        try
                        {
                            var loc = firstWithLoc.SourceIssue.Location;
                            double halfSpan = 25.0;
                            var ext = new Extents3d(
                                new Autodesk.AutoCAD.Geometry.Point3d(loc.X - halfSpan, loc.Y - halfSpan, 0),
                                new Autodesk.AutoCAD.Geometry.Point3d(loc.X + halfSpan, loc.Y + halfSpan, 0));
                            doc.Editor.ZoomToExtents(ext);
                            StatusText = $"已按坐标定位到缺失/外部记录 [{firstWithLoc.Id}] ({firstWithLoc.LocationText})";
                            return;
                        }
                        catch
                        {
                            // 忽略视口缩放异常
                        }
                    }

                    StatusText = firstWithLoc != null
                        ? $"已高亮缺失/外部记录 [{firstWithLoc.Id}] ({firstWithLoc.LocationText})"
                        : $"管线 [{targetRows[0].Id}] 为示例数据或未关联当前图纸图元";
                }
                return;
            }

            _isSyncingSelection = true;
            try
            {
                using (isZoomTo
                    ? WorkbenchXrefManager.AcquireDocumentLockIfNeeded(activeDb)
                    : WorkbenchXrefManager.AcquireReadDocumentLockIfNeeded(activeDb))
                using (CadSelectionSyncBehavior.SuppressSyncScope())
                {
                    var selector = new SelectByHandleService(activeDb, doc.Editor);
                    var impliedSelectIds = primaryPipeIds.Length > 0 ? primaryPipeIds : validIds;
                    selector.SelectByHandles(impliedSelectIds, isZoomTo, additionalZoomObjs: validIds);

                    var selectedIssues = targetRows
                        .Select(r => r.SourceIssue)
                        .Where(i => i != null)
                        .ToList();
                    GraphicManager.DrawIssueHighlights(activeDb, selectedIssues);

                    try { doc.Editor.UpdateScreen(); } catch { }
                }

                if (targetRows.Count == 1)
                {
                    StatusText = isZoomTo ? $"已定位到管线 [{targetRows[0].Id}]" : $"已选中管线 [{targetRows[0].Id}]";
                }
                else
                {
                    int displayCount = primaryPipeIds.Length > 0 ? primaryPipeIds.Length : targetRows.Count;
                    StatusText = isZoomTo
                        ? $"已批量定位到 {displayCount} 条管线"
                        : $"已批量选中 {displayCount} 条管线";
                }
            }
            finally
            {
                _isSyncingSelection = false;
            }
        }

        /// <summary>
        /// 清空 CAD 图面当前的预选集与瞬态辅助线。
        /// </summary>
        public void ClearCadSelection()
        {
            if (_isSyncingSelection) return;
            var doc = AcadApp.DocumentManager?.MdiActiveDocument;
            if (doc == null || doc.IsDisposed || doc.Database == null || doc.Database.IsDisposed)
                return;

            _isSyncingSelection = true;
            try
            {
                GraphicManager.ClearAuxiliaryGraphics(doc);
                if (ConfigManager.IsHeadlessOrSuppressedUi || string.IsNullOrEmpty(doc.CommandInProgress))
                {
                    using (WorkbenchXrefManager.AcquireReadDocumentLockIfNeeded(doc.Database))
                    using (CadSelectionSyncBehavior.SuppressSyncScope())
                    {
                        doc.Editor.SetImpliedSelection(Array.Empty<ObjectId>());
                        try { doc.Editor.UpdateScreen(); } catch { }
                    }
                }
                StatusText = "已清空选择";
            }
            catch
            {
                // 忽略选择集清理异常
            }
            finally
            {
                _isSyncingSelection = false;
            }
        }

        /// <summary>
        /// 刷新底部状态栏与工具栏按钮提示中的数据源摘要文本（Stage 6 Commit 6.3）。
        /// </summary>
        public void RefreshDataSourceSummaryText(AcadDb.Database targetDb = null)
        {
            var db = targetDb ?? _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (db == null)
            {
                DataSourceSummaryText = "数据源: 未关联活动文档";
                RefreshReferenceXrefState(null);
                return;
            }

            if (targetDb != null && _activeDatabase == null)
            {
                _activeDatabase = targetDb;
            }

            var session = DocumentSessionManager.GetOrCreateSession(db);
            DataSourceSummaryText = CheckPipelineCoordinator.FormatDataSourceSummary(session?.DatasetContext);
            RefreshReferenceXrefState(db);
        }

        /// <summary>
        /// 响应工具栏 `[数据源]` 按钮：打开多数据源核查配置窗口并持久化保存至 Config.json（Stage 6 Commit 6.3）。
        /// </summary>
        public void ExecuteOpenDataSourceSettings(AcadDb.Database targetDb = null)
        {
            var db = targetDb ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (db == null)
            {
                StatusText = "当前无活动 CAD 文档，无法配置数据源";
                return;
            }

            var session = DocumentSessionManager.GetOrCreateSession(db);
            bool confirmed = CheckPipelineCoordinator.OpenDataSourceSettings(
                db,
                session?.DatasetContext,
                CustomDataSourceDialogLauncher);

            RefreshDataSourceSummaryText(db);
            StatusText = confirmed
                ? $"已保存数据源配置（{DataSourceSummaryText}）"
                : "已取消数据源配置更改";
        }

        /// <summary>
        /// 响应工具栏 `[一键基础核查]` 按钮（CHKBASE）：静默嗅探数据源并顺序执行三项基础核查规则汇聚展示（Stage 10 Commit 10.1）。
        /// </summary>
        public FullPipelineCheckSummary ExecuteRunFullCheck(AcadDb.Database targetDb = null, Editor targetEd = null, bool showPalette = false)
        {
            var doc = AcadApp.DocumentManager?.MdiActiveDocument;
            var db = targetDb ?? doc?.Database;
            var ed = targetEd ?? doc?.Editor;
            if (db == null)
            {
                StatusText = "当前无活动 CAD 文档，无法执行基础核查";
                return new FullPipelineCheckSummary();
            }

            _activeDatabase = db;

            FullPipelineCheckSummary summary = CheckPipelineCoordinator.ExecuteFullPipelineCheck(
                db,
                ed,
                allowInteractiveDialog: true,
                showPalette: showPalette,
                customDialogLauncher: CustomDataSourceDialogLauncher);

            if (summary.PreCheckBlocked)
            {
                UpdateFromIssueItems(Array.Empty<CheckIssueItem>(), isIncremental: false);
                RefreshDataSourceSummaryText(db);
                StatusText = "当前图纸未检测到合规的新版数据管线，已中止基础核查";
                return summary;
            }

            UpdateFromIssueItems(summary.AllMergedIssues, isIncremental: false);
            RefreshDataSourceSummaryText(db);
            StatusText = $"一键基础核查完成：共执行 {summary.ExecutedRuleIds.Count} 项基础规则，检出 {Rows.Count} 条记录（{summary.ElapsedMilliseconds}ms）";
            return summary;
        }

        /// <summary>
        /// 响应工具栏 `[单项核查]` 按钮：执行当前选中的单项规则（跨图规则先智能嗅探数据源，无法确定时弹窗，Stage 6 Commit 6.3）。
        /// </summary>
        public IReadOnlyList<CheckIssueItem> ExecuteRunSingleCheck(AcadDb.Database targetDb = null, Editor targetEd = null, bool showPalette = false)
        {
            var ruleOption = SelectedSingleRule ?? AvailableSingleRules.FirstOrDefault();
            if (ruleOption == null)
            {
                StatusText = "请先选择要执行的单项核查规则";
                return Array.Empty<CheckIssueItem>();
            }

            var doc = AcadApp.DocumentManager?.MdiActiveDocument;
            var db = targetDb ?? doc?.Database;
            var ed = targetEd ?? doc?.Editor;
            if (db == null)
            {
                StatusText = "当前无活动 CAD 文档，无法执行单项核查";
                return Array.Empty<CheckIssueItem>();
            }

            _activeDatabase = db;

            IReadOnlyList<CheckIssueItem> mergedIssues = CheckPipelineCoordinator.ExecuteSingleRule(
                db,
                ed,
                ruleOption.RuleId,
                out _,
                out bool ruleExecuted,
                allowInteractiveDialog: true,
                showPalette: showPalette,
                customDialogLauncher: CustomDataSourceDialogLauncher);

            RefreshDataSourceSummaryText(db);

            var sessionAfterRun = DocumentSessionManager.GetOrCreateSession(db);
            if (ruleExecuted)
            {
                UpdateFromIssueItems(mergedIssues ?? Array.Empty<CheckIssueItem>(), isIncremental: false);
                ActivateRuleInView(ruleOption.RuleId);
                int ruleIssueCount = Rows.Count(r =>
                    r?.SourceIssue != null &&
                    string.Equals(r.SourceIssue.RuleId, ruleOption.RuleId, StringComparison.OrdinalIgnoreCase));
                int activeRuleIssueCount = Rows.Count(r =>
                    r?.SourceIssue != null &&
                    string.Equals(r.SourceIssue.RuleId, ruleOption.RuleId, StringComparison.OrdinalIgnoreCase) &&
                    r.SourceIssue.Status != IssueReviewStatus.Resolved);

                if (string.Equals(ruleOption.RuleId, QualityCheckService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) &&
                    sessionAfterRun?.LastMaintenanceQualityReport != null &&
                    activeRuleIssueCount == 0 &&
                    sessionAfterRun.LastMaintenanceQualityReport.IsAllPassed)
                {
                    StatusText = sessionAfterRun.LastMaintenanceQualityReport.SummaryMessage;
                }
                else
                {
                    StatusText = $"单项核查 [{ruleOption.DisplayName}] 完成：共 {ruleIssueCount} 条记录（当前文档总计 {Rows.Count} 条）";
                }
            }
            else
            {
                if (Rows.Count == 0 && mergedIssues != null && mergedIssues.Count > 0)
                {
                    UpdateFromIssueItems(mergedIssues, isIncremental: false);
                }

                if (string.Equals(ruleOption.RuleId, QualityCheckService.DefaultRuleId, StringComparison.OrdinalIgnoreCase) &&
                    sessionAfterRun?.LastMaintenanceQualityReport != null &&
                    !sessionAfterRun.LastMaintenanceQualityReport.IsMaintenanceStarted)
                {
                    StatusText = sessionAfterRun.LastMaintenanceQualityReport.SummaryMessage;
                }
                else
                {
                    StatusText = $"当前图纸未满足 [{ruleOption.DisplayName}] 的前置数据条件，已中止执行";
                }
            }
            return mergedIssues;
        }

        /// <summary>
        /// 重新调用当前文档已激活的核查规则刷新数据（若当前文档尚未执行过任何核查规则，则提示先执行核查，不凭空构造默认规则）。
        /// </summary>
        public void RefreshByRule(AcadDb.Database targetDb = null)
        {
            var doc = AcadApp.DocumentManager?.MdiActiveDocument;
            var db = targetDb ?? doc?.Database;
            if (db == null)
            {
                StatusText = "当前无活动 CAD 文档，无法刷新核查数据";
                return;
            }

            var session = DocumentSessionManager.GetOrCreateSession(db);
            bool hasActiveRules = session != null &&
                                  ((session.ActiveRules != null && session.ActiveRules.Count > 0) ||
                                   session.ActiveRule != null);
            if (!hasActiveRules)
            {
                StatusText = "当前文档尚未执行过核查规则，请先执行全量核查或单项核查";
                return;
            }

            if (targetDb != null)
            {
                var rulesToRun = session.ActiveRules != null && session.ActiveRules.Count > 0
                    ? session.ActiveRules.Values.Where(r => r != null).ToList()
                    : new List<ICheckRule> { session.ActiveRule };

                using (var progress = ProgressContext.StartScope("正在刷新核查数据"))
                {
                    for (int i = 0; i < rulesToRun.Count; i++)
                    {
                        ICheckRule activeRule = rulesToRun[i];
                        if (activeRule == null) continue;
                        if (rulesToRun.Count > 1)
                        {
                            progress.SetStage($"正在刷新核查数据 ({i + 1}/{rulesToRun.Count}): {activeRule.RuleName ?? activeRule.RuleId}");
                        }

                        try
                        {
                            var ruleIssues = activeRule.CheckAll(progress);
                            if (ruleIssues != null &&
                                CheckPipelineCoordinator.IsDictionaryBasedRule(activeRule.RuleId))
                            {
                                session.MergeRuleIssues(activeRule.RuleId, ruleIssues, isIncremental: false);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }
                }

                UpdateFromIssueItems(session.GetAllIssueItems(), isIncremental: false);
                StatusText = $"已刷新当前文档已激活的 {rulesToRun.Count} 项核查规则（共 {Rows.Count} 条记录）";
                return;
            }

            palCheckPipe.Instance.RefreshData();
        }

        /// <summary>
        /// 按左侧导航树【核查类型】根节点顺序构建导出工作表数据列表。
        /// 每个 <see cref="TreeFilterKind.RuleCategory"/> 根节点对应 Excel 中的一个 Sheet。
        /// </summary>
        public IReadOnlyList<CheckReportSheetData> BuildExportSheetDataList()
        {
            var sheets = new List<CheckReportSheetData>();
            var addedRules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (TreeNodeVm node in TreeNodes)
            {
                if (node == null || node.FilterKind != TreeFilterKind.RuleCategory)
                    continue;

                string ruleName = !string.IsNullOrWhiteSpace(node.RuleNameFilter) ? node.RuleNameFilter : node.Name;
                if (string.IsNullOrWhiteSpace(ruleName) || !addedRules.Add(ruleName))
                    continue;

                var ruleRows = Rows
                    .Where(r => r != null && string.Equals(r.RuleName, ruleName, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                sheets.Add(new CheckReportSheetData
                {
                    RuleName = ruleName,
                    Rows = ruleRows
                });
            }

            foreach (var group in Rows.Where(r => r != null && !string.IsNullOrWhiteSpace(r.RuleName))
                                      .GroupBy(r => r.RuleName, StringComparer.OrdinalIgnoreCase))
            {
                if (addedRules.Add(group.Key))
                {
                    sheets.Add(new CheckReportSheetData
                    {
                        RuleName = group.Key,
                        Rows = group.ToList()
                    });
                }
            }

            return sheets;
        }

        private IReadOnlyList<GenericTabularSheetData> BuildMaintenanceExtraExportSheets()
        {
            var maintIssues = Rows
                .Where(r => r?.SourceIssue != null &&
                            string.Equals(r.SourceIssue.RuleId, process_pipeline.Core.Maintenance.RouteCandidateMatcher.DefaultRuleId, StringComparison.OrdinalIgnoreCase))
                .Select(r => r.SourceIssue)
                .ToList();

            var db = _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            var session = db != null ? DocumentSessionManager.GetOrCreateSession(db) : null;

            if (maintIssues.Count == 0 && (session?.MaintenanceAuditLogger == null || session.MaintenanceAuditLogger.Records.Count == 0))
            {
                return Array.Empty<GenericTabularSheetData>();
            }

            var extras = new List<GenericTabularSheetData>();
            if (db != null && session != null && session.InitialPlanLengthsByHandle.Count > 0)
            {
                var checker = new process_pipeline.Core.Maintenance.MaintenanceQualityChecker();
                string prevPath = session.DatasetContext?.PreviousDataSource?.FilePath;
                var qReport = checker.VerifyOutcomes(
                    db,
                    session.InitialPlanLengthsByHandle,
                    session.ExecutedMaintenanceReceipts,
                    prevPath);
                session.LastMaintenanceQualityReport = qReport;
                var lenSheet = process_pipeline.Core.Maintenance.MaintenanceAuditLogger.BuildLengthAccountingSheetData(qReport);
                if (lenSheet != null)
                    extras.Add(lenSheet);
            }

            var auditLogger = session?.MaintenanceAuditLogger ?? new process_pipeline.Core.Maintenance.MaintenanceAuditLogger();
            extras.Add(auditLogger.BuildAuditSheetData(maintIssues));
            return extras;
        }

        /// <summary>
        /// 响应工具栏 `[导出报表]` 按钮：
        /// 1. 若当前文档尚未执行过任何核查（左侧树无核查类型根节点），不弹出文件选择框，直接在状态栏给出明确引导提示；
        /// 2. 支持在保存对话框中选择导出 <c>.xlsx</c>（默认，按左侧树核查类型根节点分 Sheet）或 <c>.csv</c>（带 UTF-8 BOM 合并单表，Excel 打开中文零乱码）。
        /// </summary>
        public bool ExecuteExportReport(string explicitFilePath = null)
        {
            IReadOnlyList<CheckReportSheetData> sheets = BuildExportSheetDataList();
            if (sheets.Count == 0)
            {
                StatusText = "当前文档尚未执行核查，暂无可导出的核查记录，请先点击工具栏【一键基础核查】或【单项核查】";
                return false;
            }

            string targetFilePath = explicitFilePath;
            if (string.IsNullOrWhiteSpace(targetFilePath))
            {
                string docBaseName = "管线图纸";
                try
                {
                    var db = _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
                    if (db != null && !string.IsNullOrWhiteSpace(db.Filename))
                    {
                        docBaseName = System.IO.Path.GetFileNameWithoutExtension(db.Filename);
                    }
                }
                catch
                {
                    // 忽略文件名读取异常
                }

                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "导出管线核查报表",
                    Filter = "Excel 工作簿 (*.xlsx)|*.xlsx|CSV 逗号分隔值 (*.csv)|*.csv",
                    DefaultExt = ".xlsx",
                    FilterIndex = 1,
                    AddExtension = true,
                    OverwritePrompt = true,
                    FileName = $"{docBaseName}_管线核查报表_{DateTime.Now:yyyyMMdd_HHmm}.xlsx"
                };

                if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FileName))
                {
                    StatusText = "已取消导出核查报表";
                    return false;
                }

                targetFilePath = dlg.FileName;
            }

            try
            {
                string ext = System.IO.Path.GetExtension(targetFilePath) ?? string.Empty;
                int totalRecords = sheets.Sum(s => s?.Rows?.Count ?? 0);
                string shortFileName = System.IO.Path.GetFileName(targetFilePath);
                IReadOnlyList<GenericTabularSheetData> extraMaintSheets = BuildMaintenanceExtraExportSheets();

                using (var progress = ProgressContext.StartScope("正在导出核查报表"))
                {
                    if (string.Equals(ext, ".csv", StringComparison.OrdinalIgnoreCase))
                    {
                        CheckReportExporter.ExportToCsv(targetFilePath, sheets, progress, extraMaintSheets);
                        StatusText = $"已导出 CSV 核查报表：{shortFileName}（共 {sheets.Count} 类核查、{totalRecords} 条记录）";
                    }
                    else
                    {
                        CheckReportExporter.ExportToExcelXlsx(targetFilePath, sheets, progress, extraMaintSheets);
                        int totalSheetNum = sheets.Count + (extraMaintSheets?.Count ?? 0);
                        StatusText = $"已导出 Excel 核查报表：{shortFileName}（共 {totalSheetNum} 个工作表、{totalRecords} 条记录）";
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                StatusText = $"导出核查报表失败：{ex.Message}";
                return false;
            }
        }

        /// <summary>
        /// 解析 CAD 图面选中的 ObjectId 集合（可包含多根管线、多个属性块/文字/箭头，或成对匹配的管线+属性块组合），
        /// 按“管线-属性块配对组”逻辑归一化反查对应的列表行（Stage 7 Commit 7.6）：
        /// 1. 若同时选中了一对匹配的管线与属性块（1:1 配对组），在按管线排列的列表中合并计为 1 组（仅选中对应的 1 行）；
        /// 2. 若在图面上框选或点选了一堆管线与属性块（其中可能包含若干配对成功的组，也可能包含未选中配对另一半的独立管线、独立属性块或孤立属性块），
        ///    自动识别配对组并汇总所有独立命中的行，在列表中完整多选高亮展示。
        /// </summary>
        public IReadOnlyList<PipeRowVm> ResolveRowsFromCadSelection(
            IEnumerable<ObjectId> selectedIds,
            out int matchedPairGroupCount)
        {
            matchedPairGroupCount = 0;
            var result = new List<PipeRowVm>();
            if (selectedIds == null)
                return result;

            var selectedSet = new HashSet<ObjectId>();
            foreach (ObjectId id in selectedIds)
            {
                if (!id.IsNull && !id.IsErased)
                {
                    selectedSet.Add(id);
                }
            }
            if (selectedSet.Count == 0)
                return result;

            var keywordRows = Rows.Where(r => r != null && FilterRowByKeyword(r)).ToList();
            if (keywordRows.Count == 0)
                return result;

            // 若当前导航树正处于某一具体核查规则下（如“图属关系与Group核查”），且该规则下存在能命中本次图面选择的记录，
            // 优先在当前规则范围内解析，防止同一管线在全量核查多规则并存时把其他规则的重复行一并拉入列表。
            List<PipeRowVm> candidatePool = keywordRows;
            string currentRuleFilter = _selectedTreeNode?.RuleNameFilter;
            if (!string.IsNullOrWhiteSpace(currentRuleFilter))
            {
                var currentRuleRows = keywordRows
                    .Where(r => string.Equals(r.RuleName, currentRuleFilter, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (TryResolveRowsFromPool(currentRuleRows, selectedSet, out _) .Count > 0)
                {
                    candidatePool = currentRuleRows;
                }
            }

            // 除非当前树节点正停留在“已修复”节点上，否则若存在未归档的活动记录（Status != Resolved），优先在活动记录中匹配
            bool isViewingResolvedNode = _selectedTreeNode != null &&
                                         _selectedTreeNode.FilterKind == TreeFilterKind.RuleStatus &&
                                         _selectedTreeNode.StatusFilter == IssueReviewStatus.Resolved;
            if (!isViewingResolvedNode)
            {
                var activePool = candidatePool
                    .Where(r => (r.SourceIssue?.Status ?? IssueReviewStatus.Pending) != IssueReviewStatus.Resolved)
                    .ToList();
                if (TryResolveRowsFromPool(activePool, selectedSet, out _).Count > 0)
                {
                    candidatePool = activePool;
                }
            }

            return TryResolveRowsFromPool(candidatePool, selectedSet, out matchedPairGroupCount);
        }

        private List<PipeRowVm> TryResolveRowsFromPool(
            IReadOnlyList<PipeRowVm> pool,
            HashSet<ObjectId> selectedSet,
            out int matchedPairGroupCount)
        {
            matchedPairGroupCount = 0;
            var resolvedSet = new HashSet<PipeRowVm>();
            if (pool == null || pool.Count == 0 || selectedSet == null || selectedSet.Count == 0)
                return new List<PipeRowVm>();

            var matchedPipeIds = new HashSet<ObjectId>();
            var consumedAttachmentIds = new HashSet<ObjectId>();
            var pairedGroupRows = new HashSet<PipeRowVm>();

            // 第一阶段：识别图面直接选中的管线行（TargetObjectId 命中），并判断其配对属性块是否也同时被选中（若同时选中则合并为 1 组）
            foreach (PipeRowVm row in pool)
            {
                if (row == null || IsOrphanAttachmentRow(row))
                    continue;

                ObjectId pipeId = row.TargetObjectId;
                if (pipeId.IsNull || !selectedSet.Contains(pipeId))
                    continue;

                resolvedSet.Add(row);
                matchedPipeIds.Add(pipeId);

                HashSet<ObjectId> pairedAtts = GetRowPairedAttachmentIds(row, includeConflictCandidates: true);
                bool hasPairedAttSelected = false;
                foreach (ObjectId attId in pairedAtts)
                {
                    if (selectedSet.Contains(attId))
                    {
                        consumedAttachmentIds.Add(attId);
                        hasPairedAttSelected = true;
                    }
                }

                if (hasPairedAttSelected)
                {
                    pairedGroupRows.Add(row);
                }
            }

            // 第二阶段：识别图面直接选中的孤立/多余属性块行（IssueId 为 ATT_ 的独立属性块行）
            foreach (PipeRowVm row in pool)
            {
                if (row == null || !IsOrphanAttachmentRow(row))
                    continue;

                ObjectId orphanAttId = row.TargetObjectId;
                if (orphanAttId.IsNull || !selectedSet.Contains(orphanAttId) || consumedAttachmentIds.Contains(orphanAttId))
                    continue;

                resolvedSet.Add(row);
                consumedAttachmentIds.Add(orphanAttId);
            }

            // 第三阶段：处理图面选中但尚未被消费的独立属性块/文字标注/流向箭头（例如用户仅点选/框选了属性块，或选中的属性块与选中的管线不属于同一组）
            foreach (ObjectId selId in selectedSet)
            {
                if (matchedPipeIds.Contains(selId) || consumedAttachmentIds.Contains(selId))
                    continue;

                // 3.1 优先匹配以该属性块作为 1:1 唯一/主配对要素的管线行
                var primaryOwnerRows = pool
                    .Where(r => r != null &&
                                !IsOrphanAttachmentRow(r) &&
                                GetRowPairedAttachmentIds(r, includeConflictCandidates: false).Contains(selId))
                    .ToList();

                if (primaryOwnerRows.Count > 0)
                {
                    foreach (PipeRowVm ownerRow in primaryOwnerRows)
                    {
                        resolvedSet.Add(ownerRow);
                    }
                    consumedAttachmentIds.Add(selId);
                    continue;
                }

                // 3.2 其次匹配以该属性块作为一对多歧义候选（PossibleMatches）的管线行
                var conflictOwnerRows = pool
                    .Where(r => r != null &&
                                !IsOrphanAttachmentRow(r) &&
                                GetRowPairedAttachmentIds(r, includeConflictCandidates: true).Contains(selId))
                    .ToList();

                if (conflictOwnerRows.Count > 0)
                {
                    foreach (PipeRowVm conflictRow in conflictOwnerRows)
                    {
                        resolvedSet.Add(conflictRow);
                    }
                    consumedAttachmentIds.Add(selId);
                    continue;
                }

                // 3.3 兜底：若没有任何管线行专属拥有该属性块，检查是否有“多段共标”行引用了该属性块
                var sharedFallbackRows = pool
                    .Where(r => r != null &&
                                IsUnmatchedPipeRow(r) &&
                                r.SourceIssue?.RelatedObjectIds != null &&
                                r.SourceIssue.RelatedObjectIds.Contains(selId))
                    .ToList();

                if (sharedFallbackRows.Count > 0)
                {
                    foreach (PipeRowVm fallbackRow in sharedFallbackRows)
                    {
                        resolvedSet.Add(fallbackRow);
                    }
                    consumedAttachmentIds.Add(selId);
                }
            }

            matchedPairGroupCount = pairedGroupRows.Count;

            // 按列表原有的管线排列顺序输出命中的全部行
            return pool.Where(r => resolvedSet.Contains(r)).ToList();
        }

        /// <summary>
        /// 应用来自 CAD 图面的 ObjectId 选择集，执行图属配对组归并、跨节点自动上卷、选中快照更新、列表多行选中、滚动定位与瞬态高亮（Stage 7 Commit 7.4 ~ 7.6）。
        /// </summary>
        public IReadOnlyList<PipeRowVm> ApplyCadObjectIdSelection(
            IEnumerable<ObjectId> selectedIds,
            AcadDb.Database targetDb = null,
            Editor targetEd = null)
        {
            _pendingFilterSelectionGuard = true;
            bool prevSync = _isSyncingSelection;
            _isSyncingSelection = true;
            try
            {
                IReadOnlyList<PipeRowVm> matchedRows = ResolveRowsFromCadSelection(selectedIds, out int matchedPairGroupCount);

                bool treeAutoSwitched = false;
                if (matchedRows.Count > 0)
                {
                    treeAutoSwitched = EnsureTreeNodeEnclosesRows(matchedRows);
                }

                UpdateSelectionSnapshotWithSameFeatureRows(matchedRows, clearExisting: true);

                if (_isShowSelectedOnly || treeAutoSwitched)
                {
                    if (_grid != null)
                    {
                        _grid.SelectedItems.Clear();
                    }
                    _rowsView?.Refresh();
                }

                var visibleMatchedRows = Rows
                    .Where(r => r != null && _selectedFilterSnapshot.Contains(r) && FilterRow(r))
                    .Distinct()
                    .ToList();

                ApplyRowsToGridSelection(visibleMatchedRows, scrollIntoView: true);

                if (targetDb != null)
                {
                    if (_selectedRows.Count > 0)
                    {
                        var selectedIssues = _selectedRows
                            .Select(r => r.SourceIssue)
                            .Where(i => i != null)
                            .ToList();
                        GraphicManager.DrawIssueHighlights(targetDb, selectedIssues);
                        try { targetEd?.UpdateScreen(); } catch { }
                    }
                    else
                    {
                        GraphicManager.ClearAuxiliaryGraphics();
                        try { targetEd?.UpdateScreen(); } catch { }
                    }
                }

                if (_selectedRows.Count > 0)
                {
                    string nodeSuffix = treeAutoSwitched && _selectedTreeNode != null
                        ? $"（已自动切换导航树至 [{_selectedTreeNode.Name}]）"
                        : string.Empty;

                    string pairSuffix = matchedPairGroupCount > 0
                        ? $"（含 {matchedPairGroupCount} 组配对图属）"
                        : string.Empty;

                    StatusText = _selectedRows.Count == 1
                        ? $"图面已选中记录 [{_selectedRows[0].Id}]{pairSuffix}{nodeSuffix}"
                        : $"图面已批量选中 {_selectedRows.Count} 条记录{pairSuffix}{nodeSuffix}";
                }

                return _selectedRows;
            }
            finally
            {
                _isSyncingSelection = prevSync;
            }
        }

        public void OnImpliedSelectionChanged()
        {
            if (_isSyncingSelection || CadSelectionSyncBehavior.IsSyncSuppressed) return;
            if (_grid == null) return;
            var doc = AcadApp.DocumentManager?.MdiActiveDocument;
            if (doc == null || doc.IsDisposed || doc.Database == null || doc.Database.IsDisposed) return;

            AcadDb.Database expectedDb = doc.Database;
            _grid.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isSyncingSelection || CadSelectionSyncBehavior.IsSyncSuppressed) return;
                var activeDoc = AcadApp.DocumentManager?.MdiActiveDocument;
                if (activeDoc == null || activeDoc.IsDisposed || activeDoc.Database == null || activeDoc.Database.IsDisposed)
                    return;

                if (!WorkbenchXrefManager.IsSameDatabase(activeDoc.Database, expectedDb) ||
                    (_activeDatabase != null && !WorkbenchXrefManager.IsSameDatabase(_activeDatabase, expectedDb)))
                    return;

                _isSyncingSelection = true;
                try
                {
                    var psr = activeDoc.Editor.SelectImplied();
                    IEnumerable<ObjectId> selectedIds;
                    using (SelectionSet ss = psr.Value)
                    {
                        selectedIds = (psr.Status == PromptStatus.OK && ss != null)
                            ? ss.GetObjectIds()
                            : Array.Empty<ObjectId>();
                    }

                    ApplyCadObjectIdSelection(selectedIds, activeDoc.Database, activeDoc.Editor);
                }
                catch
                {
                    // 忽略选择集瞬态读取异常
                }
                finally
                {
                    _isSyncingSelection = false;
                }
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        private void OnImpliedSelectionChangedPlaceholder()
        {

        }
    }

    public sealed class GridLengthCache
    {
        public double LastLeftWidth { get; set; } = 320;
    }

    /// <summary>
    /// 左侧导航树节点的过滤维度类型（Commit 5.2）。
    /// </summary>
    public enum TreeFilterKind
    {
        AllSummary = 0,
        RuleCategory = 1,
        RuleStatus = 2,
        LayerRoot = 3,
        LayerItem = 4,
        DataSourceCategory = 5
    }

    /// <summary>
    /// 核查状态对应的标准色彩画刷工具类（Commit 5.2）。
    /// 使用冻结（Frozen）的 SolidColorBrush，支持跨线程与高性能 WPF 矢量圆点渲染。
    /// </summary>
    public static class StatusColorPalette
    {
        public static readonly Brush PendingBrush = CreateFrozenBrush(0xFF, 0x52, 0x52);   // 醒目红：待核查
        public static readonly Brush ToRecheckBrush = CreateFrozenBrush(0xFF, 0xB3, 0x00); // 琥珀黄：待复核
        public static readonly Brush ModifiedBrush = CreateFrozenBrush(0x40, 0xC4, 0xFF);  // 亮天蓝：已修改
        public static readonly Brush IgnoredBrush = CreateFrozenBrush(0xCF, 0xD8, 0xDC);   // 柔和灰白：已忽略
        public static readonly Brush ResolvedBrush = CreateFrozenBrush(0x69, 0xF0, 0xAE);  // 翠绿：已修复

        private static Brush CreateFrozenBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        public static Brush GetBrush(IssueReviewStatus status)
        {
            switch (status)
            {
                case IssueReviewStatus.Pending:
                    return PendingBrush;
                case IssueReviewStatus.ToRecheck:
                    return ToRecheckBrush;
                case IssueReviewStatus.Modified:
                    return ModifiedBrush;
                case IssueReviewStatus.Ignored:
                    return IgnoredBrush;
                case IssueReviewStatus.Resolved:
                    return ResolvedBrush;
                default:
                    return PendingBrush;
            }
        }
    }

    /// <summary>
    /// 左侧“核查类型 -> 核查状态 / 管线图层”导航树节点视图模型（Commit 5.2）。
    /// </summary>
    public class TreeNodeVm : INotifyPropertyChanged
    {
        private string _name;
        private string _countText = string.Empty;
        private Brush _statusBrush;
        private bool _isExpanded = true;
        private bool _isSelected;
        private bool _hasSearchHit;
        private bool _isDimmedBySearch;
        private int _searchHitCount;

        private static readonly Brush DarkSearchHitBrush = CreateFrozenBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
        private static readonly Brush LightSearchHitBrush = CreateFrozenBrush(Color.FromRgb(0x00, 0x78, 0xD7));

        private static Brush CreateFrozenBrush(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        public bool HasSearchHit
        {
            get => _hasSearchHit;
            private set
            {
                if (_hasSearchHit != value)
                {
                    _hasSearchHit = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(SearchHitBadgeVisibility));
                    OnPropertyChanged(nameof(NodeFontWeight));
                    OnPropertyChanged(nameof(CountOpacity));
                    OnPropertyChanged(nameof(SearchHitBrush));
                }
            }
        }

        public bool IsDimmedBySearch
        {
            get => _isDimmedBySearch;
            private set
            {
                if (_isDimmedBySearch != value)
                {
                    _isDimmedBySearch = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(NodeOpacity));
                }
            }
        }

        public int SearchHitCount => _searchHitCount;

        public Brush SearchHitBrush =>
            !string.Equals(CadThemes.CadThemeName(), "Light", StringComparison.OrdinalIgnoreCase)
                ? DarkSearchHitBrush
                : LightSearchHitBrush;

        public System.Windows.Visibility SearchHitBadgeVisibility =>
            _hasSearchHit ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public FontWeight NodeFontWeight => _hasSearchHit ? FontWeights.SemiBold : FontWeights.Normal;
        public double NodeOpacity => _isDimmedBySearch ? 0.48 : 1.0;
        public double CountOpacity => _hasSearchHit ? 1.0 : 0.75;

        public void ApplySearchState(bool hasActiveSearch, int matchedCount)
        {
            _searchHitCount = hasActiveSearch ? matchedCount : 0;
            HasSearchHit = hasActiveSearch && matchedCount > 0;
            IsDimmedBySearch = hasActiveSearch && matchedCount == 0;
        }

        public string Name
        {
            get => _name;
            set
            {
                if (_name != value)
                {
                    _name = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(DisplayText));
                }
            }
        }

        /// <summary>
        /// 节点右侧括号内的实时数量文本，如 "(25)" 或 "(25/36)"。
        /// </summary>
        public string CountText
        {
            get => _countText;
            set
            {
                if (_countText != value)
                {
                    _countText = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(DisplayText));
                }
            }
        }

        /// <summary>
        /// 组合后的完整显示文本（兼容单 TextBlock 绑定）。
        /// </summary>
        public string DisplayText =>
            string.IsNullOrWhiteSpace(_countText) ? _name : $"{_name} {_countText}";

        /// <summary>
        /// 状态圆点颜色画刷（仅二级状态节点非 null，一级节点与图层节点为 null）。
        /// </summary>
        public Brush StatusBrush
        {
            get => _statusBrush;
            set
            {
                if (_statusBrush != value)
                {
                    _statusBrush = value;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(DotVisibility));
                }
            }
        }

        /// <summary>
        /// 控制节点前彩色圆点是否显示。
        /// </summary>
        public System.Windows.Visibility DotVisibility =>
            _statusBrush != null ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded != value)
                {
                    _isExpanded = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    OnPropertyChanged();
                }
            }
        }

        public TreeFilterKind FilterKind { get; set; } = TreeFilterKind.AllSummary;
        public string RuleNameFilter { get; set; }
        public IssueReviewStatus? StatusFilter { get; set; }
        public string DataSourceFilter { get; set; }
        public string LayerFilter { get; set; }

        public ObservableCollection<TreeNodeVm> Children { get; set; } = new ObservableCollection<TreeNodeVm>();

        public TreeNodeVm(string name) => _name = name;

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    /// <summary>
    /// 主核查窗口表格单行视图模型（Commit 2.1 & Commit 5.2）。
    /// 
    /// 架构设计说明：
    /// 1. 实现 INotifyPropertyChanged，支持单行就地刷新与 Undo/Redo 状态回滚。
    /// 2. 暴露 RuleName（核查类型）、LocationText（坐标文本）与 StatusBrush（彩色状态圆点画刷）。
    /// </summary>
    public class PipeRowVm : INotifyPropertyChanged, ISearchableRecord
    {
        public string GetSearchRawValue(string fieldKey)
        {
            switch (fieldKey)
            {
                case "ID": return Id ?? string.Empty;
                case "RULE": return RuleName ?? string.Empty;
                case "SOURCE": return DataSourceName ?? string.Empty;
                case "LAYER": return Type ?? string.Empty;
                case "STATUS": return Status ?? string.Empty;
                case "LOC": return LocationText ?? string.Empty;
                case "REMARK": return Remark ?? string.Empty;
                default: return string.Empty;
            }
        }

        public string GetSearchDisplayValue(string fieldKey) => null;
        private string _id;
        private string _ruleName;
        private string _dataSourceName = "新版数据";
        private string _type;
        private string _status;
        private string _locationText;
        private double _diameter;
        private double _height;
        private string _remark;

        private bool _isIdSearchMatched;
        private bool _isRuleNameSearchMatched;
        private bool _isStatusSearchMatched;
        private bool _isDataSourceSearchMatched;
        private bool _isLayerSearchMatched;
        private bool _isLocationSearchMatched;
        private bool _isRemarkSearchMatched;
        private bool _hasAnySearchMatch;

        private static readonly Brush DarkSearchMatchBorderBrush = CreateFrozenBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
        private static readonly Brush LightSearchMatchBorderBrush = CreateFrozenBrush(Color.FromRgb(0x00, 0x78, 0xD7));
        private static readonly Brush DarkSearchMatchBackgroundBrush = CreateFrozenBrush(Color.FromArgb(0x28, 0x38, 0xBD, 0xF8));
        private static readonly Brush LightSearchMatchBackgroundBrush = CreateFrozenBrush(Color.FromArgb(0x24, 0x00, 0x78, 0xD7));

        private static Brush CreateFrozenBrush(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private static bool IsDarkThemeActive()
        {
            try
            {
                return !string.Equals(CadThemes.CadThemeName(), "Light", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return true;
            }
        }

        public Brush SearchMatchBorderBrush => IsDarkThemeActive() ? DarkSearchMatchBorderBrush : LightSearchMatchBorderBrush;
        public Brush SearchMatchBackgroundBrush => IsDarkThemeActive() ? DarkSearchMatchBackgroundBrush : LightSearchMatchBackgroundBrush;

        public bool IsIdSearchMatched
        {
            get => _isIdSearchMatched;
            private set => SetField(ref _isIdSearchMatched, value);
        }

        public bool IsRuleNameSearchMatched
        {
            get => _isRuleNameSearchMatched;
            private set => SetField(ref _isRuleNameSearchMatched, value);
        }

        public bool IsStatusSearchMatched
        {
            get => _isStatusSearchMatched;
            private set => SetField(ref _isStatusSearchMatched, value);
        }

        public bool IsDataSourceSearchMatched
        {
            get => _isDataSourceSearchMatched;
            private set => SetField(ref _isDataSourceSearchMatched, value);
        }

        public bool IsLayerSearchMatched
        {
            get => _isLayerSearchMatched;
            private set => SetField(ref _isLayerSearchMatched, value);
        }

        public bool IsLocationSearchMatched
        {
            get => _isLocationSearchMatched;
            private set => SetField(ref _isLocationSearchMatched, value);
        }

        public bool IsRemarkSearchMatched
        {
            get => _isRemarkSearchMatched;
            private set => SetField(ref _isRemarkSearchMatched, value);
        }

        public void ApplySearchMatchedFields(ISet<string> matchedFieldKeys)
        {
            if (matchedFieldKeys == null || matchedFieldKeys.Count == 0)
            {
                ClearSearchMatchedFields();
                return;
            }

            bool idHit = matchedFieldKeys.Contains("ID");
            bool ruleHit = matchedFieldKeys.Contains("RULE");
            bool statusHit = matchedFieldKeys.Contains("STATUS");
            bool sourceHit = matchedFieldKeys.Contains("SOURCE");
            bool layerHit = matchedFieldKeys.Contains("LAYER");
            bool locHit = matchedFieldKeys.Contains("LOC");
            bool remarkHit = matchedFieldKeys.Contains("REMARK");

            IsIdSearchMatched = idHit;
            IsRuleNameSearchMatched = ruleHit;
            IsStatusSearchMatched = statusHit;
            IsDataSourceSearchMatched = sourceHit;
            IsLayerSearchMatched = layerHit;
            IsLocationSearchMatched = locHit;
            IsRemarkSearchMatched = remarkHit;
            _hasAnySearchMatch = idHit || ruleHit || statusHit || sourceHit || layerHit || locHit || remarkHit;
        }

        public void ClearSearchMatchedFields()
        {
            if (!_hasAnySearchMatch)
                return;

            IsIdSearchMatched = false;
            IsRuleNameSearchMatched = false;
            IsStatusSearchMatched = false;
            IsDataSourceSearchMatched = false;
            IsLayerSearchMatched = false;
            IsLocationSearchMatched = false;
            IsRemarkSearchMatched = false;
            _hasAnySearchMatch = false;
        }

        /// <summary>
        /// 关联的底层统一核查问题领域模型。
        /// </summary>
        public CheckIssueItem SourceIssue { get; private set; }

        /// <summary>
        /// 对应 CAD 图元的运行时 ObjectId（用于双击定位与图面联动高亮）。
        /// </summary>
        public ObjectId TargetObjectId => SourceIssue != null ? SourceIssue.TargetObjectId : ObjectId.Null;

        public string Id
        {
            get => _id;
            set
            {
                if (SetField(ref _id, value))
                {
                    OnPropertyChanged(nameof(IdToolTipText));
                    OnPropertyChanged(nameof(RuleNameToolTipText));
                    OnPropertyChanged(nameof(DataSourceToolTipText));
                    OnPropertyChanged(nameof(StatusToolTipText));
                    OnPropertyChanged(nameof(LayerToolTipText));
                    OnPropertyChanged(nameof(LocationToolTipText));
                    OnPropertyChanged(nameof(RemarkToolTipText));
                }
            }
        }

        /// <summary>
        /// 核查类型中文名称（如 "流向箭头核查"、"管段匹配核查"）。
        /// </summary>
        public string RuleName
        {
            get => _ruleName;
            set
            {
                if (SetField(ref _ruleName, value))
                {
                    if (SourceIssue != null) SourceIssue.RuleName = value;
                    OnPropertyChanged(nameof(RuleNameToolTipText));
                    OnPropertyChanged(nameof(RemarkToolTipText));
                }
            }
        }

        /// <summary>
        /// 问题所属数据源名称（新版数据 / 上版数据 / 勘测数据）。
        /// </summary>
        public string DataSourceName
        {
            get => _dataSourceName;
            set
            {
                string normalized = !string.IsNullOrWhiteSpace(value) ? value.Trim() : "新版数据";
                if (SetField(ref _dataSourceName, normalized))
                {
                    if (SourceIssue != null) SourceIssue.DataSourceName = normalized;
                    OnPropertyChanged(nameof(DataSourceToolTipText));
                    OnPropertyChanged(nameof(LayerToolTipText));
                }
            }
        }

        /// <summary>
        /// 管线所属 CAD 图层名称。
        /// </summary>
        public string Type
        {
            get => _type;
            set
            {
                if (SetField(ref _type, value))
                {
                    if (SourceIssue != null) SourceIssue.LayerName = value;
                    OnPropertyChanged(nameof(LayerToolTipText));
                }
            }
        }

        public string Status
        {
            get => _status;
            set
            {
                if (SetField(ref _status, value))
                {
                    OnPropertyChanged(nameof(StatusBrush));
                    OnPropertyChanged(nameof(StatusToolTipText));
                    OnPropertyChanged(nameof(SolutionText));
                    OnPropertyChanged(nameof(RemarkToolTipText));
                }
            }
        }

        /// <summary>
        /// 当前状态对应的彩色圆点画刷（红/黄/蓝/灰白/翠绿）。
        /// </summary>
        public Brush StatusBrush =>
            StatusColorPalette.GetBrush(SourceIssue?.Status ?? IssueReviewStatus.Pending);

        /// <summary>
        /// 格式化代表点坐标文本。
        /// </summary>
        public string LocationText
        {
            get => _locationText;
            set
            {
                if (SetField(ref _locationText, value))
                {
                    OnPropertyChanged(nameof(LocationToolTipText));
                }
            }
        }

        public double Diameter
        {
            get => _diameter;
            set
            {
                if (SetField(ref _diameter, value) && SourceIssue != null)
                {
                    SourceIssue.Diameter = value;
                }
            }
        }
        public double Height
        {
            get => _height;
            set
            {
                if (SetField(ref _height, value) && SourceIssue != null)
                {
                    SourceIssue.Height = value;
                }
            }
        }
        public string Remark
        {
            get => _remark;
            set
            {
                if (SetField(ref _remark, value))
                {
                    if (SourceIssue != null) SourceIssue.Remark = value;
                    OnPropertyChanged(nameof(SolutionText));
                    OnPropertyChanged(nameof(RemarkToolTipText));
                }
            }
        }

        /// <summary>
        /// 当前问题对应的推荐解决方案 / 操作指南文本（与客观问题描述分离）。
        /// </summary>
        public string SolutionText => SourceIssue?.GetEffectiveSolution();

        /// <summary>
        /// 编号单元格双层卡片悬停提示文本。
        /// </summary>
        public string IdToolTipText =>
            string.IsNullOrWhiteSpace(_id) ? null : $"图元编号\n{_id}";

        /// <summary>
        /// 核查类型单元格双层卡片悬停提示文本。
        /// </summary>
        public string RuleNameToolTipText =>
            string.IsNullOrWhiteSpace(_ruleName) ? null : $"核查类型 [{_id}]\n{_ruleName}";

        /// <summary>
        /// 状态单元格双层卡片悬停提示文本。
        /// </summary>
        public string StatusToolTipText =>
            string.IsNullOrWhiteSpace(_status) ? null : $"核查状态 [{_id}]\n{_status}";

        /// <summary>
        /// 数据源单元格双层卡片悬停提示文本。
        /// </summary>
        public string DataSourceToolTipText =>
            string.IsNullOrWhiteSpace(_dataSourceName) ? null : $"数据来源 [{_id}]\n{_dataSourceName}";

        /// <summary>
        /// 图层单元格双层卡片悬停提示文本。
        /// </summary>
        public string LayerToolTipText =>
            string.IsNullOrWhiteSpace(_type)
                ? null
                : $"所属图层 [{_id}]\n{(string.IsNullOrWhiteSpace(_dataSourceName) ? _type : $"{_dataSourceName} · {_type}")}";

        /// <summary>
        /// 位置坐标单元格双层卡片悬停提示文本。
        /// </summary>
        public string LocationToolTipText =>
            string.IsNullOrWhiteSpace(_locationText) ? null : $"位置坐标 [{_id}]\n{_locationText}";

        /// <summary>
        /// 问题描述/备注单元格双层卡片悬停提示文本（第一段展示完整问题描述，第二段展示推荐解决方案）。
        /// </summary>
        public string RemarkToolTipText
        {
            get
            {
                if (string.IsNullOrWhiteSpace(_remark))
                    return null;

                string sol = SolutionText;
                return string.IsNullOrWhiteSpace(sol)
                    ? $"[{_id}] {_ruleName} · {_status}\n{_remark}"
                    : $"[{_id}] {_ruleName} · {_status}\n【问题描述】{_remark}\n【解决方案】{sol}";
            }
        }

        public PipeRowVm(CheckIssueItem issue)
        {
            ApplyFromIssue(issue);
        }

        /// <summary>
        /// 从统一问题领域模型就地刷新当前行各列属性（不销毁行实例）。
        /// </summary>
        public void ApplyFromIssue(CheckIssueItem issue)
        {
            if (issue == null) return;

            SourceIssue = issue;
            Id = !string.IsNullOrWhiteSpace(issue.TargetHandle) ? issue.TargetHandle : issue.IssueId;
            RuleName = issue.GetRuleDisplayName();
            DataSourceName = issue.GetDataSourceDisplayName();
            Type = !string.IsNullOrWhiteSpace(issue.LayerName) ? issue.LayerName : issue.GetRuleDisplayName();
            Status = issue.GetStatusDisplayText();
            LocationText = issue.LocationText;
            Diameter = issue.Diameter;
            Height = issue.Height;
            Remark = !string.IsNullOrWhiteSpace(issue.Remark) ? issue.Remark : issue.Description;
            OnPropertyChanged(nameof(StatusBrush));
        }

        /// <summary>
        /// 更新人工核查状态并同步刷新 Status 显示文本与彩色圆点画刷。
        /// </summary>
        public void UpdateReviewStatus(IssueReviewStatus newStatus, string newRemark = null)
        {
            if (SourceIssue != null)
            {
                SourceIssue.Status = newStatus;
                Status = SourceIssue.GetStatusDisplayText();
                OnPropertyChanged(nameof(StatusBrush));
            }
            if (newRemark != null)
            {
                Remark = newRemark;
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        protected void OnPropertyChanged([CallerMemberName] string propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        protected bool SetField<T>(ref T field, T value, [CallerMemberName] string propertyName = null)
        {
            if (Equals(field, value)) return false;
            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }

        public PipeRowVm(string id, string type, string status, double diameter, double height, string remark)
        {
            Id = id;
            RuleName = "流向箭头核查";
            Type = type;
            Status = status;
            LocationText = "-";
            Diameter = diameter;
            Height = height;
            Remark = remark;
            SourceIssue = new CheckIssueItem
            {
                IssueId = id,
                RuleId = "FlowArrow",
                RuleName = "流向箭头核查",
                TargetHandle = id,
                LayerName = type,
                Diameter = diameter,
                Height = height,
                Remark = remark,
                Description = remark
            };
        }
    }

    public class palCheckPipe : PaletteSetBase<ucMainCheckWindow, Dictionary<ObjectId, CheckIssueItem>>
    {
        // 子类单例（不变）
        private static readonly Lazy<palCheckPipe> _instance = new Lazy<palCheckPipe>(() => new palCheckPipe());
        public static palCheckPipe Instance => _instance.Value;
        public static bool IsCreatedAndVisible => _instance.IsValueCreated && _instance.Value.IsVisible;

        /// <summary>
        /// 若主核查面板当前已实例化且加载了对应图纸，则从 DocumentCheckSession 增量同步最新核查结果（不主动触发面板创建，无界面安全）。
        /// </summary>
        public static void SyncFromSessionIfOpen(AcadDb.Database db)
        {
            if (!_instance.IsValueCreated || db == null || db.IsDisposed)
                return;

            try
            {
                var inst = _instance.Value;
                if (inst?._currentControl == null)
                    return;

                var session = DocumentSessionManager.TryGetSession(db);
                if (session == null)
                    return;

                inst.UpdateIssueItems(session.GetAllIssueItems(), isIncremental: true);
            }
            catch
            {
                // 静默忽略跨面板非关键同步异常
            }
        }

        private palCheckPipe() : base() { }

        // 【新增】：实现抽象属性，提供唯一 GUID（生成新 GUID，避免与基类冲突）
        protected override Guid PaletteGuid => new Guid("9b3f8c21-7d12-4e5a-b98c-07f8e29d1a6c");

        // 实现其他抽象方法（不变）
        protected override string GetPaletteTitle() => "管线检查";
        protected override string GetPaletteName() => "PipeCheckPalette";
        public IReadOnlyDictionary<ObjectId, CheckIssueItem> CurrentIssues =>
            _currentControl?.CurrentIssues ?? new Dictionary<ObjectId, CheckIssueItem>();

        protected override Dictionary<ObjectId, CheckIssueItem> GetInitialData() => new Dictionary<ObjectId, CheckIssueItem>();

        /// <summary>
        /// 当用户在多个 DWG 文档标签页之间切换时，自动从目标文档的 DocumentCheckSession 恢复核查列表与文档专属上下文。
        /// </summary>
        protected override void OnActiveDocumentChanged(Autodesk.AutoCAD.ApplicationServices.Document newDoc)
        {
            if (newDoc?.Database == null) return;
            if (_currentControl != null)
            {
                if (!_currentControl.Dispatcher.CheckAccess())
                {
                    _currentControl.Dispatcher.BeginInvoke(new Action(() => _currentControl?.OnActiveDocumentSwitched(newDoc)));
                }
                else
                {
                    _currentControl.OnActiveDocumentSwitched(newDoc);
                }
                return;
            }

            var session = DocumentSessionManager.GetOrCreateSession(newDoc.Database);
            if (session != null && session.IssuesById.Count > 0)
            {
                UpdateIssueItems(session.GetAllIssueItems(), isIncremental: false);
            }
            else if (session != null && session.CurrentIssues.Count > 0)
            {
                UpdateData(session.CurrentIssues);
            }
            else
            {
                UpdateIssueItems(Array.Empty<CheckIssueItem>(), isIncremental: false);
            }
        }

        /// <summary>
        /// 局部增量更新面板数据（单行就地刷新，不清空全表）。
        /// </summary>
        public void UpdateIncrementalData(Dictionary<ObjectId, CheckIssueItem> incrementalData)
        {
            if (_currentControl == null || incrementalData == null) return;

            if (!_currentControl.Dispatcher.CheckAccess())
            {
                _currentControl.Dispatcher.BeginInvoke(new Action(() => _currentControl?.UpdateIncrementalData(incrementalData)));
            }
            else
            {
                _currentControl.UpdateIncrementalData(incrementalData);
            }
        }

        /// <summary>
        /// 按唯一 IssueId 列表更新面板数据（支持单管线多规则/多折线段并存及 ObjectId.Null 缺失问题，Stage 2 Commit 2.3）。
        /// </summary>
        public void UpdateIssueItems(IEnumerable<CheckIssueItem> items, bool isIncremental = false, string activeRuleId = null)
        {
            if (items == null) return;
            if (_currentControl == null)
            {
                Show(new Dictionary<ObjectId, CheckIssueItem>());
            }
            if (_currentControl == null) return;

            var materializedItems = items as IList<CheckIssueItem> ?? items.ToList();
            Action updateAction = () =>
            {
                if (_currentControl == null) return;
                _currentControl.UpdateIssueItems(materializedItems, isIncremental);
                if (!isIncremental)
                {
                    var vm = _currentControl.DataContext as MainCheckWindowViewModel;
                    if (!ConfigManager.IsHeadlessOrSuppressedUi)
                    {
                        vm?.RefreshDataSourceSummaryText(AcadApp.DocumentManager?.MdiActiveDocument?.Database);
                    }
                    if (!string.IsNullOrWhiteSpace(activeRuleId))
                    {
                        vm?.ActivateRuleInView(activeRuleId);
                    }
                }
            };

            if (!_currentControl.Dispatcher.CheckAccess())
            {
                _currentControl.Dispatcher.BeginInvoke(updateAction);
            }
            else
            {
                updateAction();
            }
        }

        /// <summary>
        /// 打开核查主面板并按唯一 IssueId 列表展示核查结果（Stage 2 Commit 2.3）。
        /// </summary>
        public void ShowIssueItems(IEnumerable<CheckIssueItem> items, string activeRuleId = null)
        {
            Show(new Dictionary<ObjectId, CheckIssueItem>());
            UpdateIssueItems(items, isIncremental: false, activeRuleId: activeRuleId);
        }

        /// <summary>
        /// 当用户在 CAD 原生 LAYER 管理器中手动开关/冻结 REF_*|* 外部参照图层时，实时同步工具栏 `[参考底图]` 按钮激活状态。
        /// </summary>
        public void SyncReferenceXrefToolbarState(AcadDb.Database targetDb = null)
        {
            if (_currentControl == null)
                return;

            Action syncAction = () =>
            {
                (_currentControl?.DataContext as MainCheckWindowViewModel)?.RefreshReferenceXrefState(targetDb);
            };

            if (!_currentControl.Dispatcher.CheckAccess())
            {
                _currentControl.Dispatcher.BeginInvoke(syncAction);
            }
            else
            {
                syncAction();
            }
        }

        /// <summary>
        /// 同步响应 AutoCAD 宿主的 U / UNDO / REDO / MREDO 命令，将其桥接至面板的混合 Undo/Redo 栈。
        /// </summary>
        public bool SyncCadUndoRedoCommand(string cmdName)
        {
            if (_currentControl == null || string.IsNullOrWhiteSpace(cmdName))
                return false;

            if (!_currentControl.Dispatcher.CheckAccess())
            {
                return _currentControl.Dispatcher.Invoke(() => _currentControl.SyncCadUndoRedoCommand(cmdName));
            }

            return _currentControl.SyncCadUndoRedoCommand(cmdName);
        }

        public override void RefreshData()
        {
            var doc = AcadApp.DocumentManager.MdiActiveDocument;
            if (doc == null) return;

            var session = DocumentSessionManager.GetOrCreateSession(doc.Database);
            try
            {
                new WorkbenchXrefManager().ReloadModifiedReferenceXrefsIfNeeded(doc.Database, session?.DatasetContext);
            }
            catch { }
            var activeRules = new List<ICheckRule>();
            if (session?.ActiveRules != null && session.ActiveRules.Count > 0)
            {
                activeRules.AddRange(session.ActiveRules.Values.Where(r => r != null));
            }
            else if (session?.ActiveRule != null)
            {
                activeRules.Add(session.ActiveRule);
            }

            if (activeRules.Count == 0)
            {
                if (_currentControl?.DataContext is MainCheckWindowViewModel vm)
                {
                    vm.StatusText = "当前文档尚未执行过核查规则，请先执行全量核查或单项核查";
                }
                return;
            }

            if (activeRules.Count > 1)
            {
                using (var progress = ProgressContext.StartScope("正在刷新核查数据"))
                {
                    for (int i = 0; i < activeRules.Count; i++)
                    {
                        ICheckRule activeRule = activeRules[i];
                        if (activeRule == null) continue;
                        progress.SetStage($"正在刷新核查数据 ({i + 1}/{activeRules.Count}): {activeRule.RuleName ?? activeRule.RuleId}");
                        try
                        {
                            var ruleIssues = activeRule.CheckAll(progress);
                            if (ruleIssues != null &&
                                CheckPipelineCoordinator.IsDictionaryBasedRule(activeRule.RuleId))
                            {
                                session.MergeRuleIssues(activeRule.RuleId, ruleIssues, isIncremental: false);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            NLog.LogManager.GetCurrentClassLogger().Error(ex, $"刷新规则 [{activeRule.RuleId}] 时发生异常");
                        }
                    }
                }

                var mergedAfterRefresh = session.GetAllIssueItems();
                UpdateIssueItems(mergedAfterRefresh, isIncremental: false);
                if (_currentControl?.DataContext is MainCheckWindowViewModel refreshedVm)
                {
                    refreshedVm.StatusText = $"已刷新当前文档已激活的 {activeRules.Count} 项核查规则（共 {mergedAfterRefresh.Count} 条记录）";
                }
                return;
            }

            ICheckRule rule = activeRules[0];
            Dictionary<ObjectId, CheckIssueItem> newProblems = null;
            using (var progress = ProgressContext.StartScope($"正在刷新 [{rule.RuleName ?? rule.RuleId}]"))
            {
                try
                {
                    newProblems = rule.CheckAll(progress);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            if (newProblems != null)
            {
                if (session != null &&
                    CheckPipelineCoordinator.IsDictionaryBasedRule(rule.RuleId))
                {
                    session.MergeRuleIssues(rule.RuleId, newProblems, isIncremental: false);
                }

                if (session != null && session.IssuesById.Count > 0)
                {
                    UpdateIssueItems(session.GetAllIssueItems(), isIncremental: false);
                }
                else
                {
                    UpdateData(newProblems);
                }
            }
        }
    }
}
