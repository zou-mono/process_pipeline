using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using process_pipeline.Commands;
using process_pipeline.Core;
using process_pipeline.Core.AttributeEditor;
using process_pipeline.Core.Config;
using process_pipeline.Core.Maintenance;
using process_pipeline.Core.Search;
using process_pipeline.Models;
using process_pipeline.Themes;
using process_pipeline.Utils;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;
using Database = Autodesk.AutoCAD.DatabaseServices.Database;
using Visibility = System.Windows.Visibility;

namespace process_pipeline.Forms
{
    /// <summary>
    /// ArcGIS Identify 风格侧边管线属性编辑面板（Stage 12 里程碑 12.1 UI 框架与基础展示）。
    /// </summary>
    public partial class ucPipeAttributeWindow : UserControl
    {
        private readonly PipeAttributeWindowViewModel _vm = new PipeAttributeWindowViewModel();
        private bool _isUserKeyboardNavigatingTree;
        private bool _isHandlingMouseTreeSelect;
        private bool _isAdjustingTreeBringIntoView;
        private bool _isLoadingTreeBatch;
        private TextBox _activeInlineTextBox;
        private ComboBox _activeInlineComboBox;
        private bool _isComboInitializing;
        private bool _isCommittingInlineEdit;
        private bool _isCancelingInlineEdit;

        public PipeAttributeWindowViewModel ViewModel => _vm;

        public ucPipeAttributeWindow()
        {
            InitializeComponent();
            CadThemes.ApplyCadTheme(this);
            DataContext = _vm;
            _vm.RequestBringNodeIntoView += OnRequestBringNodeIntoView;
            _vm.RequestScrollAttributeRowIntoView += OnRequestScrollAttributeRowIntoView;
        }

        private void OnRequestScrollAttributeRowIntoView(PipeAttrFieldRowVm row)
        {
            if (row == null || dgAttributes == null)
                return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    if (dgAttributes.Items.Contains(row))
                    {
                        dgAttributes.ScrollIntoView(row);
                    }
                }
                catch
                {
                    // 忽略无界面或视觉树未就绪时的滚动异常
                }
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        public void LoadFromDatabase(Database db, Database explicitTemplateDb = null, string explicitTemplateDwgPath = null)
        {
            _vm.LoadFromDatabase(db, explicitTemplateDb, explicitTemplateDwgPath);
            EnsureLayerComboBoxSynced();
        }

        public void LoadSnapshot(PipeAttributeSnapshot snapshot)
        {
            _vm.LoadSnapshot(snapshot);
            EnsureLayerComboBoxSynced();
        }

        private void EnsureLayerComboBoxSynced()
        {
            if (cmbLayerFilter == null)
                return;

            string expected = string.IsNullOrWhiteSpace(_vm.SelectedLayerFilter)
                ? PipeAttributeWindowViewModel.AllLayersOption
                : _vm.SelectedLayerFilter;

            if (!string.Equals(cmbLayerFilter.SelectedItem as string, expected, StringComparison.Ordinal))
            {
                cmbLayerFilter.SelectedItem = expected;
            }
            if (cmbLayerFilter.SelectedIndex < 0 && cmbLayerFilter.Items.Count > 0)
            {
                cmbLayerFilter.SelectedIndex = 0;
            }
        }

        private void TreeView_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
        {
            if (_vm.IsHandlingMultiSelectClick || _isHandlingMouseTreeSelect)
                return;

            var newNode = e.NewValue as PipeAttrTreeNodeVm;
            if (newNode != null && newNode.IsPlaceholder)
                return;

            if (newNode != null && newNode.IsLoadMoreSentinel)
            {
                if (_isUserKeyboardNavigatingTree && newNode.ParentGroup != null)
                {
                    _vm.LoadNextBatchForGroup(newNode.ParentGroup);
                }
                return;
            }

            // 仅键盘方向键导航触发 SelectedItemChanged 时视为用户主动操作；
            // 初次打开 PIPEATTR、刷新、筛选或程序化同步产生的异步 SelectedItemChanged 绝不自动跳转 CAD 视图
            _vm.OnTreeSelectionChanged(newNode, userInitiated: _isUserKeyboardNavigatingTree);
        }

        private void TreeView_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Up || e.Key == Key.Down || e.Key == Key.Left || e.Key == Key.Right ||
                e.Key == Key.Home || e.Key == Key.End || e.Key == Key.PageUp || e.Key == Key.PageDown)
            {
                _isUserKeyboardNavigatingTree = true;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _isUserKeyboardNavigatingTree = false;
                }), System.Windows.Threading.DispatcherPriority.Input);
            }
        }

        private void TreeView_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // 若点击在展开三角 ToggleButton 上则放行原生展开/收起逻辑
            var checkDep = e.OriginalSource as DependencyObject;
            while (checkDep != null && !(checkDep is TreeViewItem))
            {
                if (checkDep is System.Windows.Controls.Primitives.ToggleButton)
                    return;
                checkDep = VisualTreeHelper.GetParent(checkDep);
            }

            if (checkDep is TreeViewItem item && item.DataContext is PipeAttrTreeNodeVm node)
            {
                if (node.IsPlaceholder)
                {
                    e.Handled = true;
                    return;
                }

                if (node.IsLoadMoreSentinel)
                {
                    _vm.LoadNextBatchForGroup(node.ParentGroup);
                    e.Handled = true;
                    return;
                }

                bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
                bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
                HandleTreeItemLeftClick(item, node, ctrl, shift);
                e.Handled = true;
            }
        }

        private void TreeView_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            var dep = e.OriginalSource as DependencyObject;
            while (dep != null && !(dep is TreeViewItem))
            {
                dep = VisualTreeHelper.GetParent(dep);
            }

            if (dep is TreeViewItem item && item.DataContext is PipeAttrTreeNodeVm node)
            {
                if (node.IsPlaceholder || node.IsLoadMoreSentinel)
                    return;

                HandleTreeItemRightClick(item, node);
            }
        }

        /// <summary>
        /// 统一处理 TreeViewItem 左键点击：先屏蔽原生 Focus() 引发的同步 SelectedItemChanged，再执行 Ctrl/Shift 多选逻辑。
        /// </summary>
        public void HandleTreeItemLeftClick(TreeViewItem item, PipeAttrTreeNodeVm node, bool ctrlPressed, bool shiftPressed)
        {
            _isHandlingMouseTreeSelect = true;
            try
            {
                item?.Focus();
                _vm.HandleTreeNodeClick(node, ctrlPressed, shiftPressed, userInitiated: true);
            }
            finally
            {
                _isHandlingMouseTreeSelect = false;
            }
        }

        /// <summary>
        /// 统一处理 TreeViewItem 右键点击：若目标节点已处于多选集合中，仅聚焦不清空当前多选状态。
        /// </summary>
        public void HandleTreeItemRightClick(TreeViewItem item, PipeAttrTreeNodeVm node)
        {
            _isHandlingMouseTreeSelect = true;
            try
            {
                item?.Focus();
                if (!node.IsMultiSelected)
                {
                    _vm.HandleTreeNodeClick(node, ctrlPressed: false, shiftPressed: false, userInitiated: false);
                }
            }
            finally
            {
                _isHandlingMouseTreeSelect = false;
            }
        }

        /// <summary>
        /// 获取指定树节点对应的 WPF TreeViewItem 容器（用于界面定位及 WPF 交互回归测试）。
        /// </summary>
        public TreeViewItem GetTreeViewItemContainer(PipeAttrTreeNodeVm node)
        {
            return FindTreeViewItemContainer(tvPipes, node);
        }

        /// <summary>
        /// 获取左侧管线树当前水平滚动偏移量（用于验证点击/定位绝不触发自动横向滚动）。
        /// </summary>
        public double GetTreeScrollViewerHorizontalOffset()
        {
            return FindVisualChild<ScrollViewer>(tvPipes)?.HorizontalOffset ?? 0.0;
        }

        private void TreeView_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            var item = FindVisualAncestor<TreeViewItem>(e.OriginalSource as DependencyObject);
            if (item?.DataContext is PipeAttrTreeNodeVm node && node.IsLoadMoreSentinel)
            {
                e.Handled = true;
            }
        }

        private void TreeView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (_vm.SelectedTreeNode != null && _vm.SelectedTreeNode.IsPipeLeaf)
            {
                _vm.LocateSelectedPipe(forceZoom: true);
                e.Handled = true;
            }
        }

        private void TreeViewItem_RequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
        {
            if (_isAdjustingTreeBringIntoView || !(sender is TreeViewItem tvi) || tvPipes == null)
                return;

            // 拦截 WPF 默认按整行宽度自动横向滚动的行为：
            // 仅以当前水平视口内 1px 宽目标区域请求滚动，保留纵向自动滚动，横向默认始终贴左且完全由用户手动控制
            var sv = FindVisualChild<ScrollViewer>(tvPipes);
            double savedHorizontalOffset = sv?.HorizontalOffset ?? 0.0;

            e.Handled = true;
            _isAdjustingTreeBringIntoView = true;
            try
            {
                double targetX = 0.0;
                if (sv != null && savedHorizontalOffset > 0.0)
                {
                    try
                    {
                        Point posInViewport = tvi.TranslatePoint(new Point(0, 0), sv);
                        double maxX = Math.Max(0.0, tvi.ActualWidth - 1.0);
                        targetX = Math.Max(0.0, Math.Min(maxX, -posInViewport.X + 2.0));
                    }
                    catch
                    {
                        targetX = 0.0;
                    }
                }

                double targetHeight = tvi.ActualHeight > 0.0 ? Math.Min(tvi.ActualHeight, 26.0) : 22.0;
                tvi.BringIntoView(new Rect(targetX, 0.0, 1.0, targetHeight));

                if (sv != null && Math.Abs(sv.HorizontalOffset - savedHorizontalOffset) > 0.1)
                {
                    sv.ScrollToHorizontalOffset(savedHorizontalOffset);
                }
            }
            catch
            {
                // 忽略布局尚未稳定时的坐标换算异常
            }
            finally
            {
                _isAdjustingTreeBringIntoView = false;
            }
        }

        private void TreeView_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (_isLoadingTreeBatch || tvPipes == null)
                return;

            // 仅响应用户向下滚动或滚到底部附近的操作，避免加载新批次触发 ExtentHeightChange 时递归连续展开
            if (e.VerticalChange <= 0 || e.ExtentHeight <= e.ViewportHeight)
                return;

            var sv = e.OriginalSource as ScrollViewer;
            _isLoadingTreeBatch = true;
            try
            {
                bool loadedAny = false;

                // 1. 若任意已展开分组的“加载更多…”哨兵节点已进入可视区附近，则精准续载该分组下一批
                if (sv != null && sv.ActualHeight > 0)
                {
                    foreach (var group in _vm.TreeNodes)
                    {
                        if (!group.IsExpanded || !group.HasMoreRecords || group.Children.Count == 0)
                            continue;

                        var sentinel = group.Children[group.Children.Count - 1];
                        if (!sentinel.IsLoadMoreSentinel)
                            continue;

                        if (tvPipes.ItemContainerGenerator.ContainerFromItem(group) is TreeViewItem groupTvi &&
                            groupTvi.ItemContainerGenerator.ContainerFromItem(sentinel) is TreeViewItem sentinelTvi &&
                            sentinelTvi.IsVisible)
                        {
                            Point pos = sentinelTvi.TranslatePoint(new Point(0, 0), sv);
                            if (pos.Y >= -40 && pos.Y <= sv.ActualHeight + 100)
                            {
                                if (_vm.LoadNextBatchForGroup(group) > 0)
                                {
                                    loadedAny = true;
                                }
                            }
                        }
                    }
                }

                // 2. 回退策略：若已滚动接近滚动条底部且哨兵容器尚未虚拟化生成，则续载最末一个待续载的已展开分组
                if (!loadedAny)
                {
                    bool isLogicalScroll = sv != null ? sv.CanContentScroll : ScrollViewer.GetCanContentScroll(tvPipes);
                    double threshold = isLogicalScroll ? 5.0 : 120.0;
                    if (e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - threshold)
                    {
                        for (int i = _vm.TreeNodes.Count - 1; i >= 0; i--)
                        {
                            var group = _vm.TreeNodes[i];
                            if (group.IsExpanded && group.HasMoreRecords)
                            {
                                _vm.LoadNextBatchForGroup(group);
                                break;
                            }
                        }
                    }
                }
            }
            catch
            {
                // 忽略虚拟化容器切换瞬间的视觉坐标换算异常
            }
            finally
            {
                _isLoadingTreeBatch = false;
            }
        }

        private void UserControl_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (_activeInlineTextBox == null && _activeInlineComboBox == null)
                return;

            var clicked = e.OriginalSource as DependencyObject;
            if (_activeInlineTextBox != null && !IsDescendantOf(clicked, _activeInlineTextBox))
            {
                CommitActiveInlineTextBox(_activeInlineTextBox);
            }
            else if (_activeInlineComboBox != null &&
                     !IsDescendantOf(clicked, _activeInlineComboBox) &&
                     !IsInsideComboBoxPopup(clicked))
            {
                CommitActiveInlineComboBox(_activeInlineComboBox, _activeInlineComboBox.Text);
            }
        }

        private void DataGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            var dep = e.OriginalSource as DependencyObject;

            // 若当前点击位于正在编辑的文本框、可编辑下拉框或其弹出列表内部，绝对不抢焦点，直接放行原生交互
            if (_activeInlineTextBox != null && IsDescendantOf(dep, _activeInlineTextBox))
                return;
            if (IsInsideComboBoxPopup(dep))
                return;
            if (_activeInlineComboBox != null && IsDescendantOf(dep, _activeInlineComboBox))
                return;

            // 先提交尚未结束的内联编辑（点击属性表空白处或切到其他单元格时立即生效）
            if (_activeInlineTextBox != null)
            {
                CommitActiveInlineTextBox(_activeInlineTextBox);
            }
            else if (_activeInlineComboBox != null)
            {
                CommitActiveInlineComboBox(_activeInlineComboBox, _activeInlineComboBox.Text);
            }

            // 查找是否点在具体单元格上
            var cell = FindVisualAncestor<DataGridCell>(dep);
            if (cell == null)
            {
                // 点击了属性表空白区域：让表格获得焦点以彻底结束编辑
                dgAttributes.Focus();
                return;
            }

            bool hasMultiRowModifiers =
                (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control ||
                (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
            if (hasMultiRowModifiers)
                return;

            // 单击“属性值”列即直接进入编辑态（分类字段弹出可自由录入的下拉列表，文本字段直接可输入）
            if (cell.Column != null && !cell.Column.IsReadOnly && !cell.IsEditing)
            {
                var row = FindVisualAncestor<DataGridRow>(cell);
                if (row != null)
                {
                    dgAttributes.SelectedItems.Clear();
                    row.IsSelected = true;
                }

                dgAttributes.CurrentCell = new DataGridCellInfo(cell);
                cell.Focus();
                dgAttributes.BeginEdit(e);
                e.Handled = true;
            }
        }

        private void DataGrid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_activeInlineTextBox != null)
            {
                CommitActiveInlineTextBox(_activeInlineTextBox);
            }
            else if (_activeInlineComboBox != null)
            {
                CommitActiveInlineComboBox(_activeInlineComboBox, _activeInlineComboBox.Text);
            }

            var row = FindVisualAncestor<DataGridRow>(e.OriginalSource as DependencyObject);
            if (row == null)
            {
                // 右键点击在属性表空白处或表头：不选中行，交由 ContextMenuOpening 拦截菜单弹出
                return;
            }

            if (!row.IsSelected)
            {
                dgAttributes.SelectedItems.Clear();
                row.IsSelected = true;
                row.Focus();
            }

            _vm.UpdateActiveAttributeRowContext(GetSelectedAttributeRows().FirstOrDefault());
        }

        private void DataGrid_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            var row = FindVisualAncestor<DataGridRow>(e.OriginalSource as DependencyObject);
            if (row == null || dgAttributes.SelectedItems.Count == 0)
            {
                // 空白区域或表头不弹出针对属性行的右键菜单
                e.Handled = true;
            }
        }

        private void DataGrid_BeginningEdit(object sender, DataGridBeginningEditEventArgs e)
        {
            if (e.Column != null && e.Column.IsReadOnly)
            {
                e.Cancel = true;
            }
        }

        private void InlineEditor_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is TextBox tb && tb.Visibility == Visibility.Visible)
            {
                _activeInlineTextBox = tb;
                _activeInlineComboBox = null;
                _isCancelingInlineEdit = false;
                tb.Focus();
                tb.SelectAll();
            }
            else if (sender is ComboBox cb && cb.Visibility == Visibility.Visible)
            {
                _activeInlineComboBox = cb;
                _activeInlineTextBox = null;
                _isCancelingInlineEdit = false;
                _isComboInitializing = true;

                cb.ApplyTemplate();
                var editTb = cb.Template?.FindName("PART_EditableTextBox", cb) as TextBox;
                if (editTb != null)
                {
                    editTb.Focus();
                    editTb.SelectAll();
                }
                else
                {
                    cb.Focus();
                }

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _isComboInitializing = false;
                    if (cb.IsLoaded && cb.Visibility == Visibility.Visible && ReferenceEquals(_activeInlineComboBox, cb))
                    {
                        cb.IsDropDownOpen = true;
                    }
                }), System.Windows.Threading.DispatcherPriority.Background);
            }
        }

        private void InlineTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (!(sender is TextBox tb))
                return;

            if (e.Key == Key.Enter)
            {
                CommitActiveInlineTextBox(tb);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                _isCancelingInlineEdit = true;
                _activeInlineTextBox = null;
                try
                {
                    dgAttributes.CancelEdit(DataGridEditingUnit.Cell);
                    dgAttributes.CancelEdit(DataGridEditingUnit.Row);
                }
                finally
                {
                    _isCancelingInlineEdit = false;
                }
                e.Handled = true;
            }
        }

        private void InlineTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (_isCancelingInlineEdit)
                return;

            if (sender is TextBox tb)
            {
                CommitActiveInlineTextBox(tb);
            }
        }

        private void InlineCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isComboInitializing || _isCommittingInlineEdit || _isCancelingInlineEdit)
                return;

            if (sender is ComboBox cb && cb.Visibility == Visibility.Visible && cb.SelectedItem is string chosen)
            {
                CommitActiveInlineComboBox(cb, chosen);
            }
        }

        private void InlineCombo_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (!(sender is ComboBox cb))
                return;

            if (e.Key == Key.Enter)
            {
                CommitActiveInlineComboBox(cb, cb.Text);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                _isCancelingInlineEdit = true;
                _activeInlineComboBox = null;
                try
                {
                    cb.IsDropDownOpen = false;
                    dgAttributes.CancelEdit(DataGridEditingUnit.Cell);
                    dgAttributes.CancelEdit(DataGridEditingUnit.Row);
                }
                finally
                {
                    _isCancelingInlineEdit = false;
                }
                e.Handled = true;
            }
        }

        private void InlineCombo_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (_isComboInitializing || _isCommittingInlineEdit || _isCancelingInlineEdit)
                return;

            if (!(sender is ComboBox cb))
                return;

            // 焦点仍在可编辑下拉框内部（例如文本框与弹出列表项之间切换）时不提交，仅在焦点真正离开下拉框时提交生效
            var newFocusDep = e.NewFocus as DependencyObject;
            if (cb.IsKeyboardFocusWithin || IsDescendantOf(newFocusDep, cb) || IsInsideComboBoxPopup(newFocusDep))
                return;

            CommitActiveInlineComboBox(cb, cb.Text);
        }

        private void CommitActiveInlineTextBox(TextBox tb)
        {
            if (_isCommittingInlineEdit || tb == null)
                return;

            _isCommittingInlineEdit = true;
            try
            {
                string editedText = tb.Text ?? string.Empty;
                var rowVm = tb.DataContext as PipeAttrFieldRowVm;
                _activeInlineTextBox = null;

                // 先结束 DataGrid 编辑态，再通过 ViewModel 提交值，避免刷新行集合与 DataGrid 编辑态冲突
                dgAttributes.CommitEdit(DataGridEditingUnit.Cell, true);
                dgAttributes.CommitEdit(DataGridEditingUnit.Row, true);

                if (rowVm != null)
                {
                    rowVm.EditValue = editedText;
                }
            }
            catch
            {
                // 忽略控件已卸载时的提交异常
            }
            finally
            {
                _isCommittingInlineEdit = false;
            }
        }

        private void CommitActiveInlineComboBox(ComboBox cb, string finalText)
        {
            if (_isCommittingInlineEdit || cb == null)
                return;

            _isCommittingInlineEdit = true;
            try
            {
                string valueToCommit = finalText ?? cb.Text ?? string.Empty;
                var rowVm = cb.DataContext as PipeAttrFieldRowVm;
                _activeInlineComboBox = null;
                cb.IsDropDownOpen = false;

                dgAttributes.CommitEdit(DataGridEditingUnit.Cell, true);
                dgAttributes.CommitEdit(DataGridEditingUnit.Row, true);

                if (rowVm != null)
                {
                    rowVm.EditValue = valueToCommit;
                }
            }
            catch
            {
                // 忽略控件已卸载时的提交异常
            }
            finally
            {
                _isCommittingInlineEdit = false;
            }
        }

        private static DependencyObject GetParentSafe(DependencyObject dep)
        {
            if (dep == null)
                return null;

            if (dep is Visual || dep is System.Windows.Media.Media3D.Visual3D)
            {
                DependencyObject visualParent = VisualTreeHelper.GetParent(dep);
                if (visualParent != null)
                    return visualParent;
            }

            if (dep is ContentElement ce)
            {
                DependencyObject contentParent = ContentOperations.GetParent(ce);
                if (contentParent != null)
                    return contentParent;
                return LogicalTreeHelper.GetParent(ce);
            }

            if (dep is FrameworkElement fe)
            {
                return fe.Parent;
            }

            return null;
        }

        private static T FindVisualAncestor<T>(DependencyObject dep) where T : DependencyObject
        {
            while (dep != null)
            {
                if (dep is T typed)
                    return typed;
                dep = GetParentSafe(dep);
            }
            return null;
        }

        private static bool IsDescendantOf(DependencyObject child, DependencyObject ancestor)
        {
            if (child == null || ancestor == null)
                return false;

            DependencyObject cur = child;
            while (cur != null)
            {
                if (ReferenceEquals(cur, ancestor))
                    return true;
                cur = GetParentSafe(cur);
            }
            return false;
        }

        private static bool IsInsideComboBoxPopup(DependencyObject dep)
        {
            DependencyObject cur = dep;
            while (cur != null)
            {
                if (cur is ComboBoxItem)
                    return true;
                if (cur is FrameworkElement fe && string.Equals(fe.Name, "DropDownBorder", StringComparison.Ordinal))
                    return true;
                if (cur.GetType().Name.IndexOf("PopupRoot", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;

                cur = GetParentSafe(cur);
            }
            return false;
        }

        private List<PipeAttrFieldRowVm> GetSelectedAttributeRows()
        {
            var selected = new List<PipeAttrFieldRowVm>();
            if (dgAttributes?.SelectedItems != null)
            {
                foreach (object obj in dgAttributes.SelectedItems)
                {
                    if (obj is PipeAttrFieldRowVm row)
                        selected.Add(row);
                }
            }
            return selected.OrderBy(r => r.OrderIndex).ToList();
        }

        private void CtxCopyValues_Click(object sender, RoutedEventArgs e)
        {
            string text = PipeAttributeCopyHelper.FormatValues(GetSelectedAttributeRows());
            PipeAttributeCopyHelper.TryCopyToClipboard(text);
        }

        private void CtxCopyRows_Click(object sender, RoutedEventArgs e)
        {
            string text = PipeAttributeCopyHelper.FormatRows(GetSelectedAttributeRows());
            PipeAttributeCopyHelper.TryCopyToClipboard(text);
        }

        private void DataGrid_ExecuteCopy(object sender, ExecutedRoutedEventArgs e)
        {
            string text = PipeAttributeCopyHelper.FormatRows(GetSelectedAttributeRows());
            PipeAttributeCopyHelper.TryCopyToClipboard(text);
            e.Handled = true;
        }

        private void CtxResetFieldToAuto_Click(object sender, RoutedEventArgs e)
        {
            foreach (var row in GetSelectedAttributeRows())
            {
                _vm.ResetFieldToAuto(row.Tag);
            }
        }

        private void CtxLocateFieldSource_Click(object sender, RoutedEventArgs e)
        {
            var first = GetSelectedAttributeRows().FirstOrDefault();
            if (first != null)
            {
                _vm.LocateFieldSourceEntity(first);
            }
        }

        private void CtxUnlinkTextAnnotation_Click(object sender, RoutedEventArgs e)
        {
            _vm.UnlinkSelectedPipeTextAnnotation();
        }

        private void CtxUnlinkFlowArrow_Click(object sender, RoutedEventArgs e)
        {
            _vm.UnlinkSelectedPipeFlowArrow();
        }

        private void OnRequestBringNodeIntoView(PipeAttrTreeNodeVm targetNode)
        {
            if (targetNode == null || tvPipes == null)
                return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    var tvi = FindTreeViewItemContainer(tvPipes, targetNode);
                    if (tvi == null && targetNode.ParentGroup != null)
                    {
                        if (tvPipes.ItemContainerGenerator.ContainerFromItem(targetNode.ParentGroup) is TreeViewItem groupTvi)
                        {
                            groupTvi.IsExpanded = true;
                            groupTvi.ApplyTemplate();
                            int idx = targetNode.ParentGroup.Children.IndexOf(targetNode);
                            if (idx >= 0)
                            {
                                var itemsHost = FindVisualChild<VirtualizingStackPanel>(groupTvi);
                                itemsHost?.BringIndexIntoViewPublic(idx);
                                groupTvi.UpdateLayout();
                                tvi = groupTvi.ItemContainerGenerator.ContainerFromItem(targetNode) as TreeViewItem;
                            }
                        }
                    }

                    tvi?.BringIntoView();
                }
                catch
                {
                    // 忽略容器尚未生成时的滚动定位异常
                }
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        private static T FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            if (parent == null)
                return null;

            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T typed)
                    return typed;
                var nested = FindVisualChild<T>(child);
                if (nested != null)
                    return nested;
            }
            return null;
        }

        private static TreeViewItem FindTreeViewItemContainer(ItemsControl parent, object targetItem)
        {
            if (parent == null || targetItem == null)
                return null;

            if (parent.ItemContainerGenerator.ContainerFromItem(targetItem) is TreeViewItem direct)
                return direct;

            for (int i = 0; i < parent.Items.Count; i++)
            {
                if (parent.ItemContainerGenerator.ContainerFromIndex(i) is TreeViewItem childContainer)
                {
                    childContainer.ApplyTemplate();
                    var found = FindTreeViewItemContainer(childContainer, targetItem);
                    if (found != null)
                        return found;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// 管线属性编辑面板视图模型（承载顶部图层筛选、关键字检索、左侧三态树与右侧原序两列属性表）。
    /// </summary>
    public sealed class PipeAttributeWindowViewModel : INotifyPropertyChanged
    {
        public const string AllLayersOption = "全部图层";
        public const int AutoExpandSearchThreshold = 50;

        private Database _activeDatabase;
        private Database _explicitTemplateDb;
        private string _explicitTemplateDwgPath;
        private PipeAttributeSnapshot _snapshot;
        private int? _pageSizeOverride;
        private string _selectedLayerFilter = AllLayersOption;
        private bool _isUpdatingLayerFilterOptions;
        private bool _isShowSelectedOnly;
        private readonly HashSet<string> _selectedFilterHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private string _searchKeyword = string.Empty;
        private FieldSearchSchema _searchSchema;
        private FieldSearchQuery _compiledSearchQuery;
        private readonly SearchHistoryBuffer _searchHistory = new SearchHistoryBuffer(SearchHistoryBuffer.DefaultMaxCount);
        private PipeAttrTreeNodeVm _selectedTreeNode;
        private PipeAttrTreeNodeVm _selectionAnchorNode;
        private readonly List<PipeAttrTreeNodeVm> _selectedPipeNodes = new List<PipeAttrTreeNodeVm>();
        private readonly Dictionary<string, Dictionary<string, string>> _preservedManualEdits =
            new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        private PipeAttrFieldRowVm _activeContextFieldRow;
        private bool _autoZoomOnSelect = true;
        private bool _isSyncingTreeToCad;
        private bool _isSyncingCadToTree;
        private bool _isHandlingMultiSelectClick;
        private bool _isInternalSessionMutation;

        public bool IsInternalSessionMutation => _isInternalSessionMutation;

        /// <summary>
        /// 左侧管线树单批渐进加载条数（默认读取 Config.json 的 Ui.PipeAttributeTreePageSize，默认 100，支持范围 10~2000）。
        /// </summary>
        public int TreePageSize
        {
            get
            {
                if (_pageSizeOverride.HasValue)
                    return ClampPageSize(_pageSizeOverride.Value);
                return ConfigManager.Current?.Ui?.GetEffectivePipeAttributeTreePageSize()
                    ?? UiSettings.DefaultPipeAttributeTreePageSize;
            }
            set => _pageSizeOverride = ClampPageSize(value);
        }

        private static int ClampPageSize(int value)
        {
            if (value <= 0)
                return UiSettings.DefaultPipeAttributeTreePageSize;
            if (value < UiSettings.MinPipeAttributeTreePageSize)
                return UiSettings.MinPipeAttributeTreePageSize;
            if (value > UiSettings.MaxPipeAttributeTreePageSize)
                return UiSettings.MaxPipeAttributeTreePageSize;
            return value;
        }

        private string _pipeListHeaderText = "管线列表 (0)";
        private string _statusSummaryText = "暂未加载管线数据";
        private string _emptyDetailHintText = "请展开左侧分类点击管线 ID，或在图面点选管线查看属性";
        private Visibility _emptyDetailHintVisibility = Visibility.Visible;

        public event Action<PipeAttrTreeNodeVm> RequestBringNodeIntoView;
        public event Action<PipeAttrFieldRowVm> RequestScrollAttributeRowIntoView;

        /// <summary>
        /// 当用户在右侧属性表提交字段修改后触发（供里程碑 12.4 策略 A 接入已有 ws 块即时写回）。
        /// </summary>
        public event Action<IReadOnlyList<PipeAttributeRecord>, string, string> FieldValueCommitted;

        public bool IsHandlingMultiSelectClick => _isHandlingMultiSelectClick;

        public IReadOnlyList<PipeAttrTreeNodeVm> SelectedPipeNodes => _selectedPipeNodes;

        /// <summary>
        /// 测试可注入定位钩子（为 null 时调用真实 AutoCAD 定位与瞬态高亮）。
        /// </summary>
        public Action<PipeAttributeRecord, bool> LocateInCadHook { get; set; }

        /// <summary>
        /// 测试可注入导出保存对话框委托（参数为默认文件名与默认 1-based 版本索引，返回目标路径与版本；返回 null 表示取消）。
        /// </summary>
        public Func<string, int, (string OutputPath, DwgVersion Version)?> CustomExportDwgDialogLauncher { get; set; }

        /// <summary>
        /// 测试可注入 Shapefile 导出保存对话框委托（参数为默认文件名与默认 1-based 编码索引，返回目标路径与编码；返回 null 表示取消）。
        /// </summary>
        public Func<string, int, (string OutputPath, ShapefileEncodingOption EncodingOption)?> CustomExportShapefileDialogLauncher { get; set; }

        public ObservableCollection<string> LayerFilterOptions { get; } = new ObservableCollection<string> { AllLayersOption };
        public ObservableCollection<string> SearchHistoryItems => _searchHistory.Items;
        public ObservableCollection<PipeAttrTreeNodeVm> TreeNodes { get; } = new ObservableCollection<PipeAttrTreeNodeVm>();
        public ObservableCollection<PipeAttrFieldRowVm> CurrentAttributeRows { get; } = new ObservableCollection<PipeAttrFieldRowVm>();

        public ICommand RefreshCommand { get; }
        public ICommand ExportStandardDwgCommand { get; }
        public ICommand ExportShapefileCommand { get; }
        public ICommand ClearSearchCommand { get; }
        public ICommand CommitSearchHistoryCommand { get; }
        public ICommand LocateSelectedPipeCommand { get; }
        public ICommand ToggleAutoZoomCommand { get; }
        public ICommand ShowAllPipesCommand { get; }
        public ICommand ShowSelectedOnlyCommand { get; }
        public ICommand CadSelectionChangedCommand { get; }
        public ICommand UpsertSelectedBlocksCommand { get; }
        public ICommand ResetSelectedPipeToAutoCommand { get; }
        public ICommand ResetSelectedBlockColorsCommand { get; }
        public ICommand ResetAllBlockColorsCommand { get; }
        public ICommand UndoCommand { get; }
        public ICommand RedoCommand { get; }

        public PipeAttributeWindowViewModel()
        {
            _searchSchema = BuildPipeAttributeSearchSchema(null);
            _compiledSearchQuery = FieldSearchQuery.Parse(string.Empty, _searchSchema);

            RefreshCommand = new RelayCommand(_ => RefreshCurrentDatabase());
            ExportStandardDwgCommand = new RelayCommand(_ => ExportStandardDwg());
            ExportShapefileCommand = new RelayCommand(_ => ExportShapefile());
            ClearSearchCommand = new RelayCommand(_ => SearchKeyword = string.Empty);
            CommitSearchHistoryCommand = new RelayCommand(p => RecordSearchHistory(p as string ?? _searchKeyword));
            LocateSelectedPipeCommand = new RelayCommand(_ => LocateSelectedPipe(forceZoom: true), _ => HasSinglePipeSelection);
            ToggleAutoZoomCommand = new RelayCommand(_ => AutoZoomOnSelect = !AutoZoomOnSelect);
            ShowAllPipesCommand = new RelayCommand(_ => SetShowSelectedOnlyMode(false));
            ShowSelectedOnlyCommand = new RelayCommand(_ => SetShowSelectedOnlyMode(true));
            CadSelectionChangedCommand = new RelayCommand(_ => OnCadImpliedSelectionChanged());
            UpsertSelectedBlocksCommand = new RelayCommand(_ => ExecuteUpsertSelectedBlocks(), _ => GetTargetRecordsForUpsert().Count > 0);
            ResetSelectedPipeToAutoCommand = new RelayCommand(_ => ResetSelectedPipesToAuto(), _ => HasAnyManualEditsInSelection());
            ResetSelectedBlockColorsCommand = new RelayCommand(_ => ExecuteResetSelectedBlockColors(), _ => GetSelectedBoundBlockIds().Count > 0);
            ResetAllBlockColorsCommand = new RelayCommand(_ => ExecuteResetAllBlockColors(), _ => GetAllBoundBlockIds().Count > 0);
            UndoCommand = new RelayCommand(_ => ExecuteUndo(), _ => CanExecuteUndo());
            RedoCommand = new RelayCommand(_ => ExecuteRedo(), _ => CanExecuteRedo());
            RebuildEmptyPlaceholderTree();
        }

        public bool AutoZoomOnSelect
        {
            get => _autoZoomOnSelect;
            set
            {
                if (SetField(ref _autoZoomOnSelect, value))
                {
                    OnPropertyChanged(nameof(AutoZoomCheckVisibility));
                }
            }
        }

        public Visibility AutoZoomCheckVisibility =>
            _autoZoomOnSelect ? Visibility.Visible : Visibility.Hidden;

        public bool HasSinglePipeSelection =>
            _selectedTreeNode != null && _selectedTreeNode.IsPipeLeaf;

        public Visibility HasSinglePipeSelectionVisibility =>
            HasSinglePipeSelection ? Visibility.Visible : Visibility.Collapsed;

        public Visibility UpsertBlocksMenuVisibility =>
            GetTargetRecordsForUpsert().Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        public Visibility ResetSelectedPipeToAutoVisibility =>
            HasAnyManualEditsInSelection() ? Visibility.Visible : Visibility.Collapsed;

        public Visibility CanResetSelectedFieldVisibility =>
            _activeContextFieldRow != null && _activeContextFieldRow.CanResetToAuto
                ? Visibility.Visible
                : Visibility.Collapsed;

        public Visibility CanLocateFieldSourceVisibility =>
            _activeContextFieldRow != null && !string.IsNullOrWhiteSpace(_activeContextFieldRow.SourceHandle)
                ? Visibility.Visible
                : Visibility.Collapsed;

        public Visibility CanUnlinkTextAnnotationVisibility =>
            CanUnlinkActiveFieldTextAnnotation() ? Visibility.Visible : Visibility.Collapsed;

        public Visibility CanUnlinkFlowArrowVisibility =>
            CanUnlinkActiveFieldFlowArrow() ? Visibility.Visible : Visibility.Collapsed;

        public Visibility SelectedFieldActionSeparatorVisibility =>
            CanResetSelectedFieldVisibility == Visibility.Visible ||
            CanLocateFieldSourceVisibility == Visibility.Visible ||
            CanUnlinkTextAnnotationVisibility == Visibility.Visible ||
            CanUnlinkFlowArrowVisibility == Visibility.Visible
                ? Visibility.Visible
                : Visibility.Collapsed;

        public void UpdateActiveAttributeRowContext(PipeAttrFieldRowVm row)
        {
            _activeContextFieldRow = row;
            OnPropertyChanged(nameof(CanResetSelectedFieldVisibility));
            OnPropertyChanged(nameof(CanLocateFieldSourceVisibility));
            OnPropertyChanged(nameof(CanUnlinkTextAnnotationVisibility));
            OnPropertyChanged(nameof(CanUnlinkFlowArrowVisibility));
            OnPropertyChanged(nameof(SelectedFieldActionSeparatorVisibility));
        }

        private bool CanUnlinkActiveFieldTextAnnotation()
        {
            if (_activeContextFieldRow == null || _selectedPipeNodes.Count != 1)
                return false;

            var rec = _selectedPipeNodes[0]?.Record;
            if (rec == null || rec.PipeId.IsNull || !rec.PipeId.IsValid || rec.PipeId.IsErased)
                return false;

            Database db = rec.PipeId.Database ?? _activeDatabase;
            if (db == null || db.IsDisposed || rec.PipeId.Database != db)
                return false;

            string tag = _activeContextFieldRow.Tag ?? string.Empty;
            bool isTextDerivedTag =
                string.Equals(tag, "WIDTH", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(tag, "PD", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(tag, "LEN", StringComparison.OrdinalIgnoreCase);

            try
            {
                using (var tr = db.TransactionManager.StartOpenCloseTransaction())
                {
                    var ent = tr.GetObject(rec.PipeId, OpenMode.ForRead, false) as Entity;
                    if (ent == null || ent.IsErased)
                        return false;
                    string linked = process_pipeline.Geometry.PipeSpatialMatcher.ReadVerifiedTextLinkedHandleFromXData(db, tr, ent, out _);
                    if (string.IsNullOrWhiteSpace(linked))
                        return false;

                    return isTextDerivedTag ||
                           string.Equals(_activeContextFieldRow.SourceHandle, linked, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                return false;
            }
        }

        private bool CanUnlinkActiveFieldFlowArrow()
        {
            if (_activeContextFieldRow == null || _selectedPipeNodes.Count != 1)
                return false;

            if (!string.Equals(_activeContextFieldRow.Tag, "LX", StringComparison.OrdinalIgnoreCase))
                return false;

            var rec = _selectedPipeNodes[0]?.Record;
            if (rec == null || rec.PipeId.IsNull || !rec.PipeId.IsValid || rec.PipeId.IsErased)
                return false;

            Database db = rec.PipeId.Database ?? _activeDatabase;
            if (db == null || db.IsDisposed || rec.PipeId.Database != db)
                return false;

            try
            {
                using (var tr = db.TransactionManager.StartOpenCloseTransaction())
                {
                    var ent = tr.GetObject(rec.PipeId, OpenMode.ForRead, false) as Entity;
                    if (ent == null || ent.IsErased)
                        return false;
                    string pinned = process_pipeline.Commands.FlowArrowService.ReadLinkedArrowHandleFromXData(ent);
                    return !string.IsNullOrWhiteSpace(pinned);
                }
            }
            catch
            {
                return false;
            }
        }

        public Visibility ResetSelectedColorsMenuVisibility =>
            GetSelectedBoundBlockIds().Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        public Visibility ResetAllColorsMenuVisibility =>
            GetAllBoundBlockIds().Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        public string ResetSelectedColorsMenuHeader
        {
            get
            {
                int count = GetSelectedBoundBlockIds().Count;
                return count <= 1
                    ? "恢复标准随层色 (ByLayer)"
                    : $"批量恢复标准随层色 ({count} 个块)";
            }
        }

        public string UpsertBlocksMenuHeader
        {
            get
            {
                var targets = GetTargetRecordsForUpsert();
                if (targets.Count == 0)
                    return "生成/更新 ws 属性块";

                if (_selectedTreeNode != null && _selectedTreeNode.IsGroupHeader)
                {
                    if (_selectedTreeNode.GroupState == PipeAttributeGroupState.PendingCheck)
                        return $"批量强制生成全部待核查 ws 块 ({targets.Count} 条)";
                    if (_selectedTreeNode.GroupState == PipeAttributeGroupState.PendingUpdate)
                        return $"批量生成/更新全部待更新 ws 块 ({targets.Count} 条)";
                    return $"同步更新全部已更新 ws 块 ({targets.Count} 条)";
                }

                if (targets.Count == 1)
                {
                    var rec = targets[0];
                    if (rec.GroupState == PipeAttributeGroupState.PendingCheck && !rec.HasBoundBlock)
                        return "强制按当前值生成 ws 属性块";
                    return rec.HasBoundBlock ? "更新 ws 属性块" : "生成 ws 属性块";
                }

                bool allPendingCheckUnblocked = targets.All(r => r.GroupState == PipeAttributeGroupState.PendingCheck && !r.HasBoundBlock);
                return allPendingCheckUnblocked
                    ? $"批量强制生成 ws 属性块 ({targets.Count} 条)"
                    : $"批量生成/更新 ws 属性块 ({targets.Count} 条)";
            }
        }

        /// <summary>
        /// 是否处于“仅显示选中管线”模式（与主核查窗口双模式切换保持一致）。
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
                    // 单选页签行为：重复点击已激活的“仅显示选中管线”按钮保持激活，切回全部由“显示所有管线”按钮触发
                    OnPropertyChanged(nameof(IsShowSelectedOnly));
                    OnPropertyChanged(nameof(IsShowAllPipes));
                }
            }
        }

        /// <summary>
        /// 是否处于“显示所有管线”模式（默认激活）。
        /// </summary>
        public bool IsShowAllPipes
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
                    // 单选页签行为：重复点击已激活的“显示所有管线”按钮保持激活
                    OnPropertyChanged(nameof(IsShowAllPipes));
                    OnPropertyChanged(nameof(IsShowSelectedOnly));
                }
            }
        }

        public Visibility ShowAllPipesCheckVisibility =>
            !_isShowSelectedOnly ? Visibility.Visible : Visibility.Hidden;

        public Visibility ShowSelectedOnlyCheckVisibility =>
            _isShowSelectedOnly ? Visibility.Visible : Visibility.Hidden;

        /// <summary>
        /// 当前“仅显示选中管线”模式下持久保留的选中管线句柄集合。
        /// </summary>
        public IReadOnlyCollection<string> SelectedFilterHandles => _selectedFilterHandles;

        /// <summary>
        /// 切换左侧管线树右键菜单中的“显示所有管线 / 仅显示选中管线”过滤模式。
        /// 切换至“仅显示选中管线”时优先同步当前 CAD 图纸选择集（或面板已选中节点）并自动展开非空分组罗列。
        /// </summary>
        public void SetShowSelectedOnlyMode(bool showSelectedOnly)
        {
            if (showSelectedOnly)
            {
                // 1. 优先探测 CAD 图面当前选中的管线或绑定属性块，便于“先图面选管、再点菜单快速罗列”
                var cadHandles = TryReadActiveCadSelectedPipeHandles();
                if (cadHandles.Count > 0)
                {
                    _selectedFilterHandles.Clear();
                    foreach (string h in cadHandles)
                    {
                        _selectedFilterHandles.Add(h);
                    }
                }
                else
                {
                    var treeHandles = _selectedPipeNodes
                        .Where(n => n?.Record != null && !string.IsNullOrWhiteSpace(n.Record.PipeHandle))
                        .Select(n => n.Record.PipeHandle)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (treeHandles.Count == 0 &&
                        _selectedTreeNode?.Record != null &&
                        !string.IsNullOrWhiteSpace(_selectedTreeNode.Record.PipeHandle))
                    {
                        treeHandles.Add(_selectedTreeNode.Record.PipeHandle);
                    }

                    if (treeHandles.Count > 0)
                    {
                        _selectedFilterHandles.Clear();
                        foreach (string h in treeHandles)
                        {
                            _selectedFilterHandles.Add(h);
                        }
                    }
                }

                _isShowSelectedOnly = true;
                OnPropertyChanged(nameof(IsShowSelectedOnly));
                OnPropertyChanged(nameof(IsShowAllPipes));
                OnPropertyChanged(nameof(ShowAllPipesCheckVisibility));
                OnPropertyChanged(nameof(ShowSelectedOnlyCheckVisibility));
                RebuildFilteredTree(preserveSelectedHandle: true);
            }
            else
            {
                _isShowSelectedOnly = false;
                OnPropertyChanged(nameof(IsShowSelectedOnly));
                OnPropertyChanged(nameof(IsShowAllPipes));
                OnPropertyChanged(nameof(ShowAllPipesCheckVisibility));
                OnPropertyChanged(nameof(ShowSelectedOnlyCheckVisibility));
                RebuildFilteredTree(preserveSelectedHandle: true);
            }
        }

        private List<string> TryReadActiveCadSelectedPipeHandles()
        {
            var handles = new List<string>();
            if (ConfigManager.IsHeadlessOrSuppressedUi || _snapshot?.Records == null || _snapshot.Records.Count == 0)
                return handles;

            try
            {
                Document doc = AcadApp.DocumentManager?.MdiActiveDocument;
                if (doc == null || doc.Editor == null)
                    return handles;

                if (_activeDatabase != null && !WorkbenchXrefManager.IsSameDatabase(doc.Database, _activeDatabase))
                    return handles;

                PromptSelectionResult sel = doc.Editor.SelectImplied();
                if (sel == null || sel.Status != PromptStatus.OK || sel.Value == null || sel.Value.Count == 0)
                    return handles;

                var idSet = new HashSet<ObjectId>(sel.Value.GetObjectIds().Where(id => !id.IsNull));
                if (idSet.Count == 0)
                    return handles;

                foreach (var rec in _snapshot.Records)
                {
                    if (rec == null || string.IsNullOrWhiteSpace(rec.PipeHandle))
                        continue;

                    if ((!rec.PipeId.IsNull && idSet.Contains(rec.PipeId)) ||
                        (!rec.BlockId.IsNull && idSet.Contains(rec.BlockId)))
                    {
                        handles.Add(rec.PipeHandle);
                    }
                }
            }
            catch
            {
                // 忽略 CAD 选择集瞬间不可用异常
            }

            return handles;
        }

        public string SelectedLayerFilter
        {
            get => _selectedLayerFilter;
            set
            {
                if (_isUpdatingLayerFilterOptions && string.IsNullOrWhiteSpace(value))
                    return;

                string next = string.IsNullOrWhiteSpace(value) ? AllLayersOption : value;
                if (SetField(ref _selectedLayerFilter, next))
                {
                    RebuildFilteredTree();
                }
                else if (string.IsNullOrWhiteSpace(value))
                {
                    // 当 ComboBox 意外推回 null 时强制通知其回显当前合法图层（默认“全部图层”），杜绝空白显示
                    OnPropertyChanged(nameof(SelectedLayerFilter));
                }
            }
        }

        public string SearchKeyword
        {
            get => _searchKeyword;
            set
            {
                string next = value ?? string.Empty;
                if (SetField(ref _searchKeyword, next))
                {
                    RecompileSearchQuery();
                    OnPropertyChanged(nameof(SearchPlaceholderVisibility));
                    OnPropertyChanged(nameof(ClearSearchVisibility));
                    RebuildFilteredTree();
                }
            }
        }

        public string ActiveSearchFuzzyHint => _compiledSearchQuery?.FuzzyHintSummary ?? string.Empty;

        public void RecordSearchHistory(string query = null)
        {
            _searchHistory.Record(query ?? _searchKeyword);
        }

        private void RecompileSearchQuery()
        {
            if (_searchSchema == null)
            {
                _searchSchema = BuildPipeAttributeSearchSchema(_snapshot?.FieldSchemas);
            }
            _compiledSearchQuery = FieldSearchQuery.Parse(_searchKeyword, _searchSchema);
            OnPropertyChanged(nameof(ActiveSearchFuzzyHint));
        }

        private static readonly HashSet<string> NumericAttributeTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "QSBG", "MDBG", "QSMS", "MDMS", "PD", "LEN", "WIDTH", "HEITH", "YWIDTH", "YHEITH"
        };

        private static FieldSearchSchema BuildPipeAttributeSearchSchema(IReadOnlyList<PipeAttributeFieldSchema> fieldSchemas)
        {
            var defs = new List<FieldSearchFieldDefinition>
            {
                new FieldSearchFieldDefinition("__HANDLE__", "ID", new[] { "编号", "管线ID", "HANDLE", "句柄", "管线句柄" }, includeInFreeText: true, isHighlightable: false, matchMode: FieldMatchMode.ExactIdentifier),
                new FieldSearchFieldDefinition("__LAYER__", "图层", new[] { "LAYER", "图层名" }, includeInFreeText: true, isHighlightable: false),
                new FieldSearchFieldDefinition("__BLOCK__", "属性块ID", new[] { "BLOCK", "块ID", "块句柄", "属性块句柄" }, includeInFreeText: true, isHighlightable: false, matchMode: FieldMatchMode.ExactIdentifier),
                new FieldSearchFieldDefinition("__GROUP__", "状态", new[] { "GROUP", "分组", "状态分类" }, includeInFreeText: false, isHighlightable: false),
                new FieldSearchFieldDefinition("__SUMMARY__", "状态摘要", new[] { "SUMMARY", "缺项", "冲突" }, includeInFreeText: true, isHighlightable: false)
            };

            var extraAliasesByTag = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["WIDTH"] = new[] { "口径", "DN", "管径" },
                ["HEITH"] = new[] { "断面高度", "高" },
                ["YWIDTH"] = new[] { "原管径", "原口径" },
                ["YHEITH"] = new[] { "原断面高度" },
                ["LEN"] = new[] { "管长", "长度" },
                ["TYPE"] = new[] { "管材", "管线类型" },
                ["LX"] = new[] { "方向", "水流方向" },
                ["PD"] = new[] { "管坡" },
                ["GHZT"] = new[] { "规划", "建设状态" },
                ["SJLY"] = new[] { "来源" },
                ["BZRQ"] = new[] { "日期" },
                ["BZH"] = new[] { "说明" }
            };

            var effectiveSchemas = fieldSchemas != null && fieldSchemas.Count > 0
                ? fieldSchemas
                : PipeAttributeSchemaReader.CreateDefaultSchemas();

            foreach (var fs in effectiveSchemas)
            {
                if (fs == null || string.IsNullOrWhiteSpace(fs.Tag))
                    continue;

                string tag = fs.Tag.Trim();
                string rawDisplay = PipeAttributeSchemaReader.GetChineseDisplayName(tag);
                extraAliasesByTag.TryGetValue(tag, out string[] extras);
                var catMap = PipeAttributeSchemaReader.GetCategoryDictionary(tag);
                FieldMatchMode mode = NumericAttributeTags.Contains(tag)
                    ? FieldMatchMode.NumericPrefix
                    : FieldMatchMode.Substring;

                defs.Add(new FieldSearchFieldDefinition(
                    key: tag,
                    displayName: rawDisplay,
                    extraAliases: extras,
                    includeInFreeText: true,
                    isHighlightable: true,
                    categoryCodeToLabel: catMap,
                    matchMode: mode));
            }

            return new FieldSearchSchema(defs);
        }

        public Visibility SearchPlaceholderVisibility =>
            string.IsNullOrEmpty(_searchKeyword) ? Visibility.Visible : Visibility.Collapsed;

        public Visibility ClearSearchVisibility =>
            string.IsNullOrEmpty(_searchKeyword) ? Visibility.Collapsed : Visibility.Visible;

        public string PipeListHeaderText
        {
            get => _pipeListHeaderText;
            private set => SetField(ref _pipeListHeaderText, value);
        }

        public string StatusSummaryText
        {
            get => _statusSummaryText;
            private set => SetField(ref _statusSummaryText, value);
        }

        public string EmptyDetailHintText
        {
            get => _emptyDetailHintText;
            private set => SetField(ref _emptyDetailHintText, value);
        }

        public Visibility EmptyDetailHintVisibility
        {
            get => _emptyDetailHintVisibility;
            private set => SetField(ref _emptyDetailHintVisibility, value);
        }

        public PipeAttrTreeNodeVm SelectedTreeNode
        {
            get => _selectedTreeNode;
            private set => SetField(ref _selectedTreeNode, value);
        }

        private NativeUndoTimelineState _subscribedTimeline;

        private void EnsureTimelineSubscribed(DocumentCheckSession session)
        {
            var next = session?.NativeUndoTimeline;
            if (ReferenceEquals(_subscribedTimeline, next))
                return;

            if (_subscribedTimeline != null)
            {
                _subscribedTimeline.StateChanged -= OnNativeTimelineStateChanged;
            }
            _subscribedTimeline = next;
            if (_subscribedTimeline != null)
            {
                _subscribedTimeline.StateChanged += OnNativeTimelineStateChanged;
            }
        }

        private void OnNativeTimelineStateChanged(object sender, EventArgs e)
        {
            var disp = System.Windows.Application.Current?.Dispatcher;
            if (disp != null && !disp.CheckAccess())
            {
                disp.BeginInvoke(new Action(NotifyUndoRedoCommandsCanExecute));
                return;
            }
            NotifyUndoRedoCommandsCanExecute();
        }

        public void LoadFromDatabase(
            Database db,
            Database explicitTemplateDb = null,
            string explicitTemplateDwgPath = null,
            bool preserveSelectedHandle = false)
        {
            if (_activeDatabase != null && db != null && !WorkbenchXrefManager.IsSameDatabase(_activeDatabase, db))
            {
                _preservedManualEdits.Clear();
            }

            _activeDatabase = db;
            _explicitTemplateDb = explicitTemplateDb;
            _explicitTemplateDwgPath = explicitTemplateDwgPath;
            if (db == null)
            {
                EnsureTimelineSubscribed(null);
                LoadSnapshot(new PipeAttributeSnapshot(), preserveSelectedHandle: false);
                return;
            }

            var session = DocumentSessionManager.GetOrCreateSession(db);
            EnsureTimelineSubscribed(session);
            var snapshot = PipeAttributeAggregator.BuildAggregatedSnapshot(
                db,
                session,
                explicitTemplateDb,
                explicitTemplateDwgPath,
                _preservedManualEdits);
            LoadSnapshot(snapshot, preserveSelectedHandle: preserveSelectedHandle);
        }

        public void RefreshCurrentDatabase()
        {
            Database targetDb = _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (targetDb == null)
            {
                StatusSummaryText = "当前无活动图纸，无法刷新属性台账";
                return;
            }

            LoadFromDatabase(targetDb, _explicitTemplateDb, _explicitTemplateDwgPath, preserveSelectedHandle: true);
        }

        /// <summary>
        /// 将当前台账中的新版管线与关联属性块导出为与上版数据标准一致的独立纯净 DWG（含 5 个标准业务图层，支持 AutoCAD 2004～2019 全版本）：
        /// 已更新管线正常导出，待更新与待核查管线仅在导出文件内强制绑定属性块，绝不改动当前正在编辑的源图纸。
        /// </summary>
        public PipeStandardDwgExportResult ExportStandardDwg(string explicitOutputPath = null, DwgVersion? explicitVersion = null)
        {
            Database sourceDb = _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (sourceDb == null || sourceDb.IsDisposed)
            {
                StatusSummaryText = "当前无活动图纸，无法导出标准成果 DWG";
                return null;
            }

            if (_snapshot == null || _snapshot.Records == null || _snapshot.Records.Count == 0)
            {
                StatusSummaryText = "当前图纸暂无可导出的管线数据，请先加载或刷新属性台账";
                return null;
            }

            if (PipeStandardDwgBackgroundExporter.IsBackgroundExportRunning)
            {
                StatusSummaryText = "已有标准成果 DWG 正在后台导出，请等待当前任务完成或右键 CAD 右下角状态栏取消";
                return null;
            }

            string templatePath = ResolveActivePreviousTemplatePath(sourceDb);
            int defaultFilterIndex = PipeStandardDwgExporter.ResolveDefaultFilterIndex(templatePath, _explicitTemplateDb);

            string targetPath = explicitOutputPath;
            DwgVersion targetVersion = explicitVersion ?? PipeStandardDwgExporter.ResolveOptionByFilterIndex(defaultFilterIndex).Version;

            if (string.IsNullOrWhiteSpace(targetPath))
            {
                string defaultFileName = BuildDefaultExportDwgFileName(sourceDb);
                if (CustomExportDwgDialogLauncher != null)
                {
                    var dialogResult = CustomExportDwgDialogLauncher(defaultFileName, defaultFilterIndex);
                    if (!dialogResult.HasValue || string.IsNullOrWhiteSpace(dialogResult.Value.OutputPath))
                    {
                        StatusSummaryText = "已取消导出标准成果 DWG";
                        return null;
                    }
                    targetPath = dialogResult.Value.OutputPath;
                    targetVersion = explicitVersion ?? dialogResult.Value.Version;
                }
                else
                {
                    if (ConfigManager.IsHeadlessOrSuppressedUi)
                    {
                        StatusSummaryText = "无界面测试模式须显式指定导出文件路径";
                        return null;
                    }

                    var dlg = new Microsoft.Win32.SaveFileDialog
                    {
                        Title = "导出标准成果 DWG（与上版数据标准一致）",
                        Filter = PipeStandardDwgExporter.BuildSaveFileDialogFilter(),
                        FilterIndex = defaultFilterIndex,
                        DefaultExt = ".dwg",
                        AddExtension = true,
                        OverwritePrompt = true,
                        FileName = defaultFileName
                    };

                    try
                    {
                        string srcFile = sourceDb.Filename;
                        if (!string.IsNullOrWhiteSpace(srcFile))
                        {
                            string srcDir = System.IO.Path.GetDirectoryName(srcFile);
                            if (!string.IsNullOrEmpty(srcDir) && System.IO.Directory.Exists(srcDir))
                            {
                                dlg.InitialDirectory = srcDir;
                            }
                        }
                    }
                    catch
                    {
                        // 忽略未保存内存图的初始路径读取
                    }

                    if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FileName))
                    {
                        StatusSummaryText = "已取消导出标准成果 DWG";
                        return null;
                    }

                    targetPath = dlg.FileName;
                    targetVersion = explicitVersion ?? PipeStandardDwgExporter.ResolveOptionByFilterIndex(dlg.FilterIndex).Version;
                }
            }

            try
            {
                var profile = CadConfig.Maintenance?.GetSpecialtyProfile();
                bool useBackground = string.IsNullOrWhiteSpace(explicitOutputPath) &&
                                     PipeStandardDwgBackgroundExporter.ShouldUseBackgroundExport(_snapshot.Records.Count);

                if (useBackground)
                {
                    PipeStandardDwgExporter.PipeStandardDwgExportPackage package;
                    using (var captureProgress = ProgressContext.StartScope("正在采集导出数据包", allowCancel: true))
                    {
                        package = PipeStandardDwgExporter.CaptureExportPackage(
                            sourceDb,
                            _snapshot,
                            targetPath,
                            targetVersion,
                            profile: profile,
                            explicitTemplateDb: _explicitTemplateDb,
                            explicitTemplateDwgPath: templatePath,
                            progressContext: captureProgress,
                            cancellationToken: captureProgress.Token);
                    }

                    bool started = PipeStandardDwgBackgroundExporter.TryStartBackgroundExportWithStatusBar(
                        package,
                        System.Windows.Threading.Dispatcher.CurrentDispatcher,
                        status => StatusSummaryText = status);

                    return started
                        ? new PipeStandardDwgExportResult
                        {
                            Succeeded = true,
                            ExportedInBackground = true,
                            OutputPath = package.OutputPath,
                            TargetVersion = (DwgVersion)package.TargetVersion,
                            TargetVersionDisplayName = package.TargetVersionDisplayName,
                            TotalExportedCount = package.Items?.Count ?? 0,
                            SummaryMessage = StatusSummaryText
                        }
                        : null;
                }

                PipeStandardDwgExportResult exportResult;
                using (var progress = ProgressContext.StartScope("正在导出标准成果 DWG", allowCancel: true))
                {
                    exportResult = PipeStandardDwgExporter.Export(
                        sourceDb,
                        _snapshot,
                        targetPath,
                        targetVersion,
                        profile: profile,
                        explicitTemplateDb: _explicitTemplateDb,
                        explicitTemplateDwgPath: templatePath,
                        progressStageCallback: stage => progress?.SetStage(stage),
                        progressContext: progress,
                        cancellationToken: progress.Token);
                }

                StatusSummaryText = exportResult.SummaryMessage;
                if (exportResult.Succeeded && string.IsNullOrWhiteSpace(explicitOutputPath))
                {
                    PipeStandardDwgBackgroundExporter.ShowCompletionBubble(
                        exportResult,
                        System.Windows.Threading.Dispatcher.CurrentDispatcher);
                }
                return exportResult;
            }
            catch (OperationCanceledException)
            {
                StatusSummaryText = "已取消导出标准成果 DWG";
                return new PipeStandardDwgExportResult
                {
                    Succeeded = false,
                    WasCancelled = true,
                    SummaryMessage = StatusSummaryText
                };
            }
            catch (Exception ex)
            {
                NLog.LogManager.GetCurrentClassLogger().Error(ex, "导出标准成果 DWG 失败");
                StatusSummaryText = $"导出标准成果 DWG 失败：{ex.Message}";
                return null;
            }
        }

        /// <summary>
        /// 将当前台账中的全部有效管线图形及 19 项强类型属性合并导出为单个 GIS Shapefile（.shp/.shx/.dbf/.cpg）：
        /// 附带 LAYER 业务图层列与 MISS_FLDS 缺值质检列，默认 UTF-8 可切换 GBK；互动模式在纯 C# 后台线程执行并弹出右下角常驻气泡。
        /// </summary>
        public PipeShapefileExportResult ExportShapefile(
            string explicitOutputPath = null,
            ShapefileEncodingOption? explicitEncoding = null)
        {
            Database sourceDb = _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (sourceDb == null || sourceDb.IsDisposed)
            {
                StatusSummaryText = "当前无活动图纸，无法导出 GIS Shapefile";
                return null;
            }

            if (_snapshot == null || _snapshot.Records == null || _snapshot.Records.Count == 0)
            {
                StatusSummaryText = "当前图纸暂无可导出的管线数据，请先加载或刷新属性台账";
                return null;
            }

            if (PipeStandardDwgBackgroundExporter.IsBackgroundExportRunning)
            {
                StatusSummaryText = "已有导出任务正在后台运行，请等待当前任务完成或右键 CAD 右下角状态栏取消";
                return null;
            }

            string targetPath = explicitOutputPath;
            ShapefileEncodingOption targetEncoding = explicitEncoding ?? ShapefileEncodingOption.Utf8;

            if (string.IsNullOrWhiteSpace(targetPath))
            {
                string defaultFileName = BuildDefaultExportShapefileName(sourceDb);
                if (CustomExportShapefileDialogLauncher != null)
                {
                    var dialogResult = CustomExportShapefileDialogLauncher(defaultFileName, 1);
                    if (!dialogResult.HasValue || string.IsNullOrWhiteSpace(dialogResult.Value.OutputPath))
                    {
                        StatusSummaryText = "已取消导出 GIS Shapefile";
                        return null;
                    }
                    targetPath = dialogResult.Value.OutputPath;
                    targetEncoding = explicitEncoding ?? dialogResult.Value.EncodingOption;
                }
                else
                {
                    if (ConfigManager.IsHeadlessOrSuppressedUi)
                    {
                        StatusSummaryText = "无界面测试模式须显式指定 Shapefile 导出路径";
                        return null;
                    }

                    var dlg = new Microsoft.Win32.SaveFileDialog
                    {
                        Title = "导出 GIS Shapefile（含 LAYER 图层列与 MISS_FLDS 缺值列）",
                        Filter = PipeShapefileExporter.BuildSaveFileDialogFilter(),
                        FilterIndex = 1, // 默认 UTF-8
                        DefaultExt = ".shp",
                        AddExtension = true,
                        OverwritePrompt = true,
                        FileName = defaultFileName
                    };

                    try
                    {
                        string srcFile = sourceDb.Filename;
                        if (!string.IsNullOrWhiteSpace(srcFile))
                        {
                            string srcDir = System.IO.Path.GetDirectoryName(srcFile);
                            if (!string.IsNullOrEmpty(srcDir) && System.IO.Directory.Exists(srcDir))
                            {
                                dlg.InitialDirectory = srcDir;
                            }
                        }
                    }
                    catch
                    {
                        // 忽略未保存内存图的初始路径读取
                    }

                    if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FileName))
                    {
                        StatusSummaryText = "已取消导出 GIS Shapefile";
                        return null;
                    }

                    targetPath = dlg.FileName;
                    targetEncoding = explicitEncoding ?? PipeShapefileExporter.ResolveEncodingByFilterIndex(dlg.FilterIndex).EncodingOption;
                }
            }

            string templatePath = ResolveActivePreviousTemplatePath(sourceDb);
            var profile = CadConfig.Maintenance?.GetSpecialtyProfile();

            try
            {
                bool runAsyncInUi = string.IsNullOrWhiteSpace(explicitOutputPath) && !ConfigManager.IsHeadlessOrSuppressedUi;
                if (runAsyncInUi)
                {
                    PipeStandardDwgExporter.PipeStandardDwgExportPackage package;
                    using (var captureProgress = ProgressContext.StartScope("正在采集 Shapefile 导出数据", allowCancel: true))
                    {
                        package = PipeStandardDwgExporter.CaptureExportPackage(
                            sourceDb,
                            _snapshot,
                            targetPath,
                            DwgVersion.AC1021,
                            profile: profile,
                            explicitTemplateDb: _explicitTemplateDb,
                            explicitTemplateDwgPath: templatePath,
                            progressContext: captureProgress,
                            cancellationToken: captureProgress.Token);
                    }

                    bool started = PipeShapefileExporter.TryStartBackgroundExportWithStatusBar(
                        package,
                        targetPath,
                        targetEncoding,
                        System.Windows.Threading.Dispatcher.CurrentDispatcher,
                        status => StatusSummaryText = status);

                    return started
                        ? new PipeShapefileExportResult
                        {
                            Succeeded = true,
                            ExportedInBackground = true,
                            OutputPath = targetPath,
                            EncodingOption = targetEncoding,
                            EncodingDisplayName = PipeShapefileExporter.FindEncodingOption(targetEncoding).DisplayName,
                            TotalExportedCount = package.Items?.Count ?? 0,
                            SummaryMessage = StatusSummaryText
                        }
                        : null;
                }

                var shpResult = PipeShapefileExporter.Export(
                    sourceDb,
                    _snapshot,
                    targetPath,
                    encodingOption: targetEncoding,
                    profile: profile,
                    explicitTemplateDb: _explicitTemplateDb,
                    explicitTemplateDwgPath: templatePath);

                StatusSummaryText = shpResult.SummaryMessage;
                return shpResult;
            }
            catch (OperationCanceledException)
            {
                StatusSummaryText = "已取消导出 GIS Shapefile";
                return new PipeShapefileExportResult
                {
                    Succeeded = false,
                    WasCancelled = true,
                    SummaryMessage = StatusSummaryText
                };
            }
            catch (Exception ex)
            {
                NLog.LogManager.GetCurrentClassLogger().Error(ex, "导出 GIS Shapefile 失败");
                StatusSummaryText = $"导出 GIS Shapefile 失败：{ex.Message}";
                return null;
            }
        }

        private static string BuildDefaultExportShapefileName(Database sourceDb)
        {
            try
            {
                string srcFile = sourceDb?.Filename;
                if (!string.IsNullOrWhiteSpace(srcFile))
                {
                    string stem = System.IO.Path.GetFileNameWithoutExtension(srcFile);
                    if (!string.IsNullOrWhiteSpace(stem))
                        return $"{stem}_GIS成果.shp";
                }
            }
            catch
            {
                // 忽略异常回退默认名
            }
            return "管线GIS成果.shp";
        }

        private string ResolveActivePreviousTemplatePath(Database sourceDb)
        {
            if (!string.IsNullOrWhiteSpace(_explicitTemplateDwgPath))
                return _explicitTemplateDwgPath;

            var session = DocumentSessionManager.TryGetSession(sourceDb);
            string sessionPrevPath = session?.DatasetContext?.PreviousDataSource?.FilePath;
            if (!string.IsNullOrWhiteSpace(sessionPrevPath))
                return sessionPrevPath;

            return CadConfig.DataSources?.LastPreviousDataDwgPath ?? string.Empty;
        }

        private static string BuildDefaultExportDwgFileName(Database sourceDb)
        {
            try
            {
                string srcFile = sourceDb?.Filename;
                if (!string.IsNullOrWhiteSpace(srcFile))
                {
                    string stem = System.IO.Path.GetFileNameWithoutExtension(srcFile);
                    if (!string.IsNullOrWhiteSpace(stem))
                        return $"{stem}_标准成果.dwg";
                }
            }
            catch
            {
                // 忽略异常回退默认名
            }
            return "管线标准成果.dwg";
        }

        /// <summary>
        /// 响应主核查窗口会话级变更事件（核查刷新、右键就地修复或原生 CAD Undo/Redo）：
        /// 1. 若仅涉及少量既有管线的非结构变更（如修改文字标注、关联/解除标注、流向翻转），走毫秒级原地热刷新，不重建整棵树；
        /// 2. 涉及结构变更（新增/删除/撤销新建管线或 ws 块）或未知句柄时自动回退全量汇总，确保零漏检；
        /// 3. 始终保留用户对未建块管线的手工编辑不被覆盖（BUG-20）。
        /// </summary>
        public void HandleExternalSessionDataChanged(
            Database changedDb,
            string reason = null,
            IReadOnlyCollection<string> affectedPipeHandles = null,
            bool forceFullReload = false)
        {
            if (changedDb == null || changedDb.IsDisposed || _isInternalSessionMutation)
                return;

            if (_activeDatabase != null && !WorkbenchXrefManager.IsSameDatabase(_activeDatabase, changedDb))
                return;

            if (!forceFullReload &&
                _snapshot != null &&
                affectedPipeHandles != null &&
                affectedPipeHandles.Count > 0 &&
                PipeAttributeAggregator.TryRefreshRecordsInPlace(
                    changedDb,
                    _snapshot,
                    affectedPipeHandles,
                    DocumentSessionManager.TryGetSession(changedDb),
                    _preservedManualEdits,
                    out bool anyGroupChanged,
                    out List<PipeAttributeRecord> refreshedRecords))
            {
                if (anyGroupChanged)
                {
                    RebuildFilteredTree(preserveSelectedHandle: true);
                }
                else
                {
                    // 原地同步左侧树节点后缀与右侧属性表（若当前正选中被改管线）
                    var refreshedSet = new HashSet<string>(
                        refreshedRecords.Select(r => r.PipeHandle),
                        StringComparer.OrdinalIgnoreCase);
                    bool selectedAffected = _selectedPipeNodes.Any(n =>
                        n?.Record != null && refreshedSet.Contains(n.Record.PipeHandle));
                    foreach (var grp in TreeNodes)
                    {
                        if (grp?.Children == null) continue;
                        foreach (var child in grp.Children)
                        {
                            if (child?.Record != null && refreshedSet.Contains(child.Record.PipeHandle))
                            {
                                child.RefreshRecordMetadata();
                            }
                        }
                    }
                    if (selectedAffected)
                    {
                        RebuildAttributeRowsForSelection();
                    }
                    UpdateStatusSummaryText();
                }
                NotifyUndoRedoCommandsCanExecute();
                return;
            }

            LoadFromDatabase(changedDb, _explicitTemplateDb, _explicitTemplateDwgPath, preserveSelectedHandle: true);
            NotifyUndoRedoCommandsCanExecute();
        }

        public void LoadSnapshot(PipeAttributeSnapshot snapshot, bool preserveSelectedHandle = false)
        {
            _snapshot = snapshot ?? new PipeAttributeSnapshot();
            _searchSchema = BuildPipeAttributeSearchSchema(_snapshot.FieldSchemas);
            RecompileSearchQuery();

            string prevLayer = string.IsNullOrWhiteSpace(_selectedLayerFilter) ? AllLayersOption : _selectedLayerFilter;
            var desiredLayers = new List<string> { AllLayersOption };
            var seenLayers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AllLayersOption };
            if (_snapshot.AvailableLayers != null)
            {
                foreach (string layer in _snapshot.AvailableLayers)
                {
                    string trimmed = layer?.Trim();
                    if (!string.IsNullOrEmpty(trimmed) && seenLayers.Add(trimmed))
                    {
                        desiredLayers.Add(trimmed);
                    }
                }
            }

            string targetLayer = desiredLayers.FirstOrDefault(l => string.Equals(l, prevLayer, StringComparison.OrdinalIgnoreCase))
                ?? AllLayersOption;

            // 原地差量更新 LayerFilterOptions 且始终保留第 0 项“全部图层”不被 Clear 移除，
            // 避免 WPF ComboBox 因 Reset 触发 SelectedItem=null 而显示空白
            _isUpdatingLayerFilterOptions = true;
            try
            {
                if (LayerFilterOptions.Count == 0)
                {
                    LayerFilterOptions.Add(AllLayersOption);
                }
                else if (!string.Equals(LayerFilterOptions[0], AllLayersOption, StringComparison.Ordinal))
                {
                    LayerFilterOptions[0] = AllLayersOption;
                }

                if (!string.Equals(targetLayer, prevLayer, StringComparison.Ordinal))
                {
                    _selectedLayerFilter = AllLayersOption;
                    OnPropertyChanged(nameof(SelectedLayerFilter));
                }

                bool listSame = LayerFilterOptions.Count == desiredLayers.Count;
                if (listSame)
                {
                    for (int i = 0; i < desiredLayers.Count; i++)
                    {
                        if (!string.Equals(LayerFilterOptions[i], desiredLayers[i], StringComparison.Ordinal))
                        {
                            listSame = false;
                            break;
                        }
                    }
                }

                if (!listSame)
                {
                    for (int i = LayerFilterOptions.Count - 1; i >= 1; i--)
                    {
                        LayerFilterOptions.RemoveAt(i);
                    }
                    for (int i = 1; i < desiredLayers.Count; i++)
                    {
                        LayerFilterOptions.Add(desiredLayers[i]);
                    }
                }

                _selectedLayerFilter = targetLayer;
            }
            finally
            {
                _isUpdatingLayerFilterOptions = false;
            }
            OnPropertyChanged(nameof(SelectedLayerFilter));

            // 清理已不在当前快照中的旧选中过滤句柄
            if (_selectedFilterHandles.Count > 0)
            {
                var validHandles = new HashSet<string>(
                    (_snapshot.Records ?? new List<PipeAttributeRecord>())
                        .Where(r => r != null && !string.IsNullOrWhiteSpace(r.PipeHandle))
                        .Select(r => r.PipeHandle),
                    StringComparer.OrdinalIgnoreCase);
                _selectedFilterHandles.RemoveWhere(h => !validHandles.Contains(h));
            }

            RebuildFilteredTree(preserveSelectedHandle: preserveSelectedHandle);
        }

        public void OnTreeSelectionChanged(PipeAttrTreeNodeVm node, bool userInitiated = false)
        {
            HandleTreeNodeClick(node, ctrlPressed: false, shiftPressed: false, userInitiated: userInitiated);
        }

        /// <summary>
        /// 为指定一级分组按配置条数追加加载下一批管线节点，返回本次新加载的条数。
        /// </summary>
        public int LoadNextBatchForGroup(PipeAttrTreeNodeVm group)
        {
            if (group == null || !group.IsGroupHeader || !group.HasMoreRecords)
                return 0;

            return group.LoadNextBatch(TreePageSize);
        }

        private void OnGroupExpandedChanged(PipeAttrTreeNodeVm group, bool isExpanded)
        {
            if (group == null || !group.IsGroupHeader)
                return;

            if (isExpanded)
            {
                group.EnsureInitialBatchLoaded(TreePageSize);
                return;
            }

            // 分组收起时回收已实例化的子管线节点，保持大图纸内存与渲染轻量
            bool removedSelected = false;
            if (_selectedPipeNodes.Count > 0)
            {
                int before = _selectedPipeNodes.Count;
                _selectedPipeNodes.RemoveAll(n => ReferenceEquals(n.ParentGroup, group));
                removedSelected = _selectedPipeNodes.Count != before;
            }

            if (_selectionAnchorNode != null && ReferenceEquals(_selectionAnchorNode.ParentGroup, group))
            {
                _selectionAnchorNode = _selectedPipeNodes.LastOrDefault();
            }

            if (_selectedTreeNode != null && ReferenceEquals(_selectedTreeNode.ParentGroup, group))
            {
                SelectedTreeNode = _selectedPipeNodes.LastOrDefault();
                removedSelected = true;
            }

            group.ReclaimChildrenOnCollapse();

            if (removedSelected)
            {
                RebuildAttributeRowsForSelection();
            }
        }

        /// <summary>
        /// 处理左侧树点击与 Ctrl/Shift 多选逻辑，并联动刷新右侧两列属性表（单选显示完整 19 项，多选显示公共值或 &lt;多种&gt;）。
        /// </summary>
        public void HandleTreeNodeClick(PipeAttrTreeNodeVm node, bool ctrlPressed, bool shiftPressed, bool userInitiated = true)
        {
            if (node != null && node.IsPlaceholder)
                return;

            if (node != null && node.IsLoadMoreSentinel)
            {
                LoadNextBatchForGroup(node.ParentGroup);
                return;
            }

            _isHandlingMultiSelectClick = true;
            try
            {
                if (node == null)
                {
                    ClearAllTreeSelectionFlags();
                    _selectedPipeNodes.Clear();
                    SelectedTreeNode = null;
                    _selectionAnchorNode = null;
                    RebuildAttributeRowsForSelection();
                    return;
                }

                if (node.IsGroupHeader)
                {
                    ClearAllTreeSelectionFlags();
                    _selectedPipeNodes.Clear();
                    node.IsSelected = true;
                    SelectedTreeNode = node;
                    _selectionAnchorNode = null;
                    RebuildAttributeRowsForSelection();
                    return;
                }

                if (!node.IsPipeLeaf)
                    return;

                if (userInitiated && !string.IsNullOrWhiteSpace(_searchKeyword))
                {
                    RecordSearchHistory(_searchKeyword);
                }

                if (ctrlPressed)
                {
                    foreach (var g in TreeNodes)
                    {
                        g.IsSelected = false;
                    }

                    if (_selectedPipeNodes.Contains(node))
                    {
                        _selectedPipeNodes.Remove(node);
                        node.IsMultiSelected = false;
                        node.IsSelected = false;
                        var fallbackSelected = _selectedPipeNodes.LastOrDefault();
                        if (fallbackSelected != null)
                        {
                            fallbackSelected.IsSelected = true;
                        }
                        SelectedTreeNode = fallbackSelected;
                    }
                    else
                    {
                        _selectedPipeNodes.Add(node);
                        node.IsMultiSelected = true;
                        node.IsSelected = true;
                        SelectedTreeNode = node;
                    }
                    _selectionAnchorNode = node;
                }
                else if (shiftPressed && _selectionAnchorNode != null && _selectionAnchorNode.IsPipeLeaf)
                {
                    var flatLeaves = GetAllVisibleLeafNodes();
                    int idxA = flatLeaves.IndexOf(_selectionAnchorNode);
                    int idxB = flatLeaves.IndexOf(node);
                    ClearAllTreeSelectionFlags();
                    _selectedPipeNodes.Clear();

                    if (idxA >= 0 && idxB >= 0)
                    {
                        int start = Math.Min(idxA, idxB);
                        int end = Math.Max(idxA, idxB);
                        for (int i = start; i <= end; i++)
                        {
                            flatLeaves[i].IsMultiSelected = true;
                            _selectedPipeNodes.Add(flatLeaves[i]);
                        }
                        node.IsSelected = true;
                        SelectedTreeNode = node;
                    }
                    else
                    {
                        node.IsMultiSelected = true;
                        node.IsSelected = true;
                        _selectedPipeNodes.Add(node);
                        _selectionAnchorNode = node;
                        SelectedTreeNode = node;
                    }
                }
                else
                {
                    ClearAllTreeSelectionFlags();
                    _selectedPipeNodes.Clear();
                    node.IsMultiSelected = true;
                    node.IsSelected = true;
                    _selectedPipeNodes.Add(node);
                    _selectionAnchorNode = node;
                    SelectedTreeNode = node;
                }

                RebuildAttributeRowsForSelection();

                // 单选具体管线编号时自动定位高亮；多选时不强制跳转缩放
                if (userInitiated && !_isSyncingCadToTree && _selectedPipeNodes.Count == 1 && _selectedPipeNodes[0].Record != null)
                {
                    LocateRecordInCad(_selectedPipeNodes[0].Record, zoomToExtents: _autoZoomOnSelect);
                }
            }
            finally
            {
                _isHandlingMultiSelectClick = false;
            }
        }

        private List<PipeAttrTreeNodeVm> GetAllVisibleLeafNodes()
        {
            var list = new List<PipeAttrTreeNodeVm>();
            foreach (var group in TreeNodes)
            {
                if (!group.IsExpanded)
                    continue;

                foreach (var child in group.Children)
                {
                    if (child.IsPipeLeaf)
                    {
                        list.Add(child);
                    }
                }
            }
            return list;
        }

        public void RebuildAttributeRowsForSelection()
        {
            OnPropertyChanged(nameof(HasSinglePipeSelection));
            OnPropertyChanged(nameof(HasSinglePipeSelectionVisibility));
            OnPropertyChanged(nameof(UpsertBlocksMenuVisibility));
            OnPropertyChanged(nameof(UpsertBlocksMenuHeader));
            OnPropertyChanged(nameof(ResetSelectedPipeToAutoVisibility));
            OnPropertyChanged(nameof(ResetSelectedColorsMenuVisibility));
            OnPropertyChanged(nameof(ResetSelectedColorsMenuHeader));
            OnPropertyChanged(nameof(ResetAllColorsMenuVisibility));
            (LocateSelectedPipeCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (UpsertSelectedBlocksCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (ResetSelectedPipeToAutoCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (ResetSelectedBlockColorsCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (ResetAllBlockColorsCommand as RelayCommand)?.RaiseCanExecuteChanged();
            CurrentAttributeRows.Clear();

            if (_selectedPipeNodes.Count == 0)
            {
                if (_selectedTreeNode == null)
                {
                    EmptyDetailHintText = "请展开左侧分类点击管线 ID，或在图面点选管线查看属性";
                }
                else if (_selectedTreeNode.IsGroupHeader)
                {
                    EmptyDetailHintText = _selectedTreeNode.TotalRecordCount == 0
                        ? $"【{_selectedTreeNode.Title}】当前无管线记录"
                        : $"【{_selectedTreeNode.Title}】共 {_selectedTreeNode.TotalRecordCount} 条管线\n请展开并点击具体管线 ID 查看全部 19 项属性";
                }
                EmptyDetailHintVisibility = Visibility.Visible;
                return;
            }

            if (_selectedPipeNodes.Count == 1)
            {
                var rec = _selectedPipeNodes[0].Record;
                if (rec?.Fields == null || rec.Fields.Count == 0)
                {
                    EmptyDetailHintText = $"管线 [{rec?.PipeHandle}] 暂无可展示字段";
                    EmptyDetailHintVisibility = Visibility.Visible;
                    return;
                }

                var matchedFieldKeys = ComputeMatchedFieldKeys(new[] { rec });
                PipeAttrFieldRowVm firstMatchedRow = null;
                foreach (var field in rec.Fields.OrderBy(f => f.OrderIndex))
                {
                    bool isSearchMatched = matchedFieldKeys.Contains(field.Tag);
                    var rowVm = PipeAttrFieldRowVm.ForSingle(field, ApplyFieldEdit, isSearchMatched);
                    CurrentAttributeRows.Add(rowVm);
                    if (isSearchMatched && firstMatchedRow == null)
                    {
                        firstMatchedRow = rowVm;
                    }
                }
                EmptyDetailHintVisibility = Visibility.Collapsed;
                UpdateStatusSummaryText();
                if (firstMatchedRow != null)
                {
                    RequestScrollAttributeRowIntoView?.Invoke(firstMatchedRow);
                }
                return;
            }

            // 多选模式：按 ws 原序合并展示各字段公共值或 <多种>，支持一次性批量赋值
            var selectedRecords = _selectedPipeNodes
                .Where(n => n.Record != null)
                .Select(n => n.Record)
                .ToList();

            var multiMatchedKeys = ComputeMatchedFieldKeys(selectedRecords);
            PipeAttrFieldRowVm firstMultiMatchedRow = null;
            var schemas = _snapshot?.FieldSchemas ?? PipeAttributeSchemaReader.CreateDefaultSchemas();
            foreach (var schema in schemas.OrderBy(s => s.OrderIndex))
            {
                var entries = selectedRecords
                    .Select(r => r.GetField(schema.Tag))
                    .Where(e => e != null)
                    .ToList();
                if (entries.Count == 0)
                    continue;

                bool isSearchMatched = multiMatchedKeys.Contains(schema.Tag);
                var rowVm = PipeAttrFieldRowVm.ForMulti(schema, entries, ApplyFieldEdit, isSearchMatched);
                CurrentAttributeRows.Add(rowVm);
                if (isSearchMatched && firstMultiMatchedRow == null)
                {
                    firstMultiMatchedRow = rowVm;
                }
            }

            EmptyDetailHintVisibility = CurrentAttributeRows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
            if (firstMultiMatchedRow != null)
            {
                RequestScrollAttributeRowIntoView?.Invoke(firstMultiMatchedRow);
            }
            UpdateStatusSummaryText();
        }

        /// <summary>
        /// 将右侧属性表单元格修改同步写入当前选中的单条或多条管线记录（支持批量赋值）。
        /// </summary>
        public void ApplyFieldEdit(string tag, string newValue)
        {
            if (string.IsNullOrWhiteSpace(tag) || _selectedPipeNodes.Count == 0)
                return;

            string trimmedVal = (newValue ?? string.Empty).Trim();
            if (string.Equals(trimmedVal, PipeAttrFieldRowVm.MultipleValuesPlaceholder, StringComparison.Ordinal))
                return;

            // 分类字段统一归一化为内部编号存储（如 "3 - 新增入库" 或 "新增入库" -> "3"），非分类字段原样保留
            string storedVal = PipeAttributeSchemaReader.NormalizeToStoredCode(tag, trimmedVal);
            string displayVal = PipeAttributeSchemaReader.FormatForUiDisplay(tag, storedVal);

            var affectedRecords = new List<PipeAttributeRecord>();
            foreach (var node in _selectedPipeNodes)
            {
                var rec = node.Record;
                var field = rec?.GetField(tag);
                if (field == null)
                    continue;

                if (string.Equals(field.Value ?? string.Empty, storedVal, StringComparison.Ordinal))
                    continue;

                field.Value = storedVal;
                field.IsManuallyEdited = true;
                RecordManualEdit(rec.PipeHandle, tag, storedVal);
                string autoOriginNote = FormatOriginalAutoNote(tag, field.OriginalAutoValue, field.OriginalAutoState);
                field.SourceSummary = string.IsNullOrEmpty(storedVal)
                    ? $"人工清空该字段{autoOriginNote}"
                    : $"人工编辑为 \"{displayVal}\"{autoOriginNote}";

                if (field.IsRequired && IsMissingRequiredFieldValue(tag, storedVal))
                {
                    field.State = PipeAttributeFieldState.MissingOrConflict;
                }
                else
                {
                    field.State = PipeAttributeFieldState.ManuallyEdited;
                }

                affectedRecords.Add(rec);
            }

            if (affectedRecords.Count > 0)
            {
                // 策略 A：对于图纸上已存在绑定 ws 块的管线，修改确认后立即实时同步写回图纸属性块（并纳入原生 CAD Undo 单轨时间轴）
                Database targetDb = _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
                var boundRecords = affectedRecords.Where(r => r.HasBoundBlock).ToList();
                string syncStatusMessage = null;
                if (targetDb != null && !targetDb.IsDisposed && boundRecords.Count > 0)
                {
                    try
                    {
                        var op = new UpsertPipeAttributeBlockOperation(
                            targetDb,
                            boundRecords,
                            description: boundRecords.Count == 1
                                ? $"同步更新管线 [{boundRecords[0].PipeHandle}] 属性 {tag}={displayVal}"
                                : $"批量同步更新 {boundRecords.Count} 条管线属性 {tag}={displayVal}",
                            explicitTemplateDb: _explicitTemplateDb,
                            explicitTemplateDwgPath: _explicitTemplateDwgPath);

                        _isInternalSessionMutation = true;
                        bool dispatched = CadNativeUndoBridge.ExecuteOperation(
                            targetDb,
                            op,
                            onAfterExecuted: () =>
                            {
                                // 已持久化写入图纸 ws 块（含 PIPE_ATTR_STATE），清除对应内存覆盖确保 CAD 原生 Undo/Redo 能准确回滚（BUG-20）
                                foreach (var br in boundRecords)
                                {
                                    ClearManualEdit(br.PipeHandle);
                                }
                                StatusSummaryText = $"已实时更新 {boundRecords.Count} 个图纸 ws 属性块（{tag}={displayVal}）";
                                NotifyUndoRedoCommandsCanExecute();
                            },
                            onBusyBlocked: msg => StatusSummaryText = msg);
                        if (dispatched)
                        {
                            syncStatusMessage = $"已实时更新 {boundRecords.Count} 个图纸 ws 属性块（{tag}={displayVal}）";
                        }
                    }
                    catch (Exception ex)
                    {
                        syncStatusMessage = $"同步更新 ws 块失败：{ex.Message}";
                    }
                    finally
                    {
                        _isInternalSessionMutation = false;
                    }
                }

                bool anyGroupChanged = false;
                foreach (var rec in affectedRecords)
                {
                    if (RecalculateRecordGroupState(rec))
                    {
                        anyGroupChanged = true;
                    }
                }

                if (anyGroupChanged)
                {
                    RebuildFilteredTree(preserveSelectedHandle: true);
                }
                else
                {
                    RebuildAttributeRowsForSelection();
                }

                if (!string.IsNullOrEmpty(syncStatusMessage))
                {
                    StatusSummaryText = syncStatusMessage;
                }

                FieldValueCommitted?.Invoke(affectedRecords, tag, storedVal);
            }
        }

        private void RecordManualEdit(string pipeHandle, string tag, string value)
        {
            if (string.IsNullOrWhiteSpace(pipeHandle) || string.IsNullOrWhiteSpace(tag))
                return;

            if (!_preservedManualEdits.TryGetValue(pipeHandle, out var map))
            {
                map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                _preservedManualEdits[pipeHandle] = map;
            }
            map[tag] = value ?? string.Empty;
        }

        private void ClearManualEdit(string pipeHandle, string tag = null)
        {
            if (string.IsNullOrWhiteSpace(pipeHandle))
                return;

            if (string.IsNullOrWhiteSpace(tag))
            {
                _preservedManualEdits.Remove(pipeHandle);
            }
            else if (_preservedManualEdits.TryGetValue(pipeHandle, out var map))
            {
                map.Remove(tag);
                if (map.Count == 0)
                    _preservedManualEdits.Remove(pipeHandle);
            }
        }

        private bool HasAnyManualEditsInSelection()
        {
            return GetTargetRecordsForUpsert().Any(r =>
                r.Fields != null && r.Fields.Any(f => f != null && f.IsManuallyEdited));
        }

        /// <summary>
        /// 将当前选中管线的指定字段恢复为前置核查自动匹配值（策略 A：若已有 ws 块同步写回）。
        /// </summary>
        public void ResetFieldToAuto(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag) || _selectedPipeNodes.Count == 0)
                return;

            var affected = new List<PipeAttributeRecord>();
            foreach (var node in _selectedPipeNodes)
            {
                var rec = node.Record;
                var field = rec?.GetField(tag);
                if (field == null)
                    continue;

                ClearManualEdit(rec.PipeHandle, tag);
                field.Value = field.OriginalAutoValue ?? string.Empty;
                field.State = field.OriginalAutoState;
                field.IsManuallyEdited = false;
                field.SourceSummary = $"已恢复为自动匹配值：{(string.IsNullOrEmpty(field.Value) ? "空" : field.Value)}";
                affected.Add(rec);
            }

            if (affected.Count > 0)
            {
                SyncBoundBlocksAfterEdit(affected, tag, "恢复自动匹配值");
                bool anyGroupChanged = false;
                foreach (var rec in affected)
                {
                    if (RecalculateRecordGroupState(rec))
                    {
                        anyGroupChanged = true;
                    }
                }

                if (anyGroupChanged)
                {
                    RebuildFilteredTree(preserveSelectedHandle: true);
                }
                else
                {
                    RebuildAttributeRowsForSelection();
                }
            }
        }

        public void ResetSelectedPipesToAuto()
        {
            var targets = GetTargetRecordsForUpsert();
            if (targets.Count == 0)
                return;

            var affected = new List<PipeAttributeRecord>();
            foreach (var rec in targets)
            {
                ClearManualEdit(rec.PipeHandle);
                bool touched = false;
                foreach (var f in rec.Fields)
                {
                    if (f != null && f.IsManuallyEdited)
                    {
                        f.Value = f.OriginalAutoValue ?? string.Empty;
                        f.State = f.OriginalAutoState;
                        f.IsManuallyEdited = false;
                        f.SourceSummary = $"已恢复为自动匹配值：{(string.IsNullOrEmpty(f.Value) ? "空" : f.Value)}";
                        touched = true;
                    }
                }
                if (touched)
                    affected.Add(rec);
            }

            if (affected.Count > 0)
            {
                SyncBoundBlocksAfterEdit(affected, "ALL", "全部恢复自动匹配值");
                bool anyGroupChanged = false;
                foreach (var rec in affected)
                {
                    if (RecalculateRecordGroupState(rec))
                    {
                        anyGroupChanged = true;
                    }
                }

                if (anyGroupChanged)
                {
                    RebuildFilteredTree(preserveSelectedHandle: true);
                }
                else
                {
                    RebuildAttributeRowsForSelection();
                }

                StatusSummaryText = $"已将 {affected.Count} 条管线重置为前置核查自动匹配值";
            }
        }

        /// <summary>
        /// 解除当前选中管线的持久化文字标注关联（清除 PIPE_TEXT_LINK / 兼容旧 PIPE_CHECK_LINK），
        /// 纳入 Ctrl+Z 撤销栈并双向同步刷新属性面板与主核查面板（BUG-16）。
        /// </summary>
        public void UnlinkSelectedPipeTextAnnotation()
        {
            if (_selectedPipeNodes.Count != 1)
                return;

            var rec = _selectedPipeNodes[0]?.Record;
            if (rec == null || rec.PipeId.IsNull || !rec.PipeId.IsValid || rec.PipeId.IsErased)
                return;

            Database targetDb = _activeDatabase ?? rec.PipeId.Database ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (targetDb == null || targetDb.IsDisposed)
                return;

            try
            {
                _isInternalSessionMutation = true;
                var op = new UnlinkPipeTextAnnotationOperation(
                    new[] { rec.PipeId },
                    (touchedIds, isUndo) =>
                    {
                        palCheckPipe.SyncFromSessionIfOpen(targetDb);
                        if (isUndo)
                        {
                            RefreshCurrentDatabase();
                        }
                    },
                    targetDatabase: targetDb);
                CadNativeUndoBridge.ExecuteOperation(
                    targetDb,
                    op,
                    onAfterExecuted: () =>
                    {
                        RefreshCurrentDatabase();
                        StatusSummaryText = $"已解除管线 [{rec.PipeHandle}] 的关联标注";
                        NotifyUndoRedoCommandsCanExecute();
                    },
                    onBusyBlocked: msg => StatusSummaryText = msg);
            }
            catch (Exception ex)
            {
                StatusSummaryText = $"解除关联标注失败：{ex.Message}";
                return;
            }
            finally
            {
                _isInternalSessionMutation = false;
            }
        }

        /// <summary>
        /// 解除当前选中管线的持久化流向箭头关联（清除 PIPE_FLOW_ARROW XData），
        /// 纳入原生 CAD Undo 单轨时间轴并双向同步刷新属性面板与主核查面板（BUG-16 & BUG-20）。
        /// </summary>
        public void UnlinkSelectedPipeFlowArrow()
        {
            if (_selectedPipeNodes.Count != 1)
                return;

            var rec = _selectedPipeNodes[0]?.Record;
            if (rec == null || rec.PipeId.IsNull || !rec.PipeId.IsValid || rec.PipeId.IsErased)
                return;

            Database targetDb = _activeDatabase ?? rec.PipeId.Database ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (targetDb == null || targetDb.IsDisposed)
                return;

            try
            {
                _isInternalSessionMutation = true;
                var op = new UnlinkPipeFlowArrowOperation(
                    new[] { rec.PipeId },
                    (touchedIds, isUndo) =>
                    {
                        palCheckPipe.SyncFromSessionIfOpen(targetDb);
                        if (isUndo)
                        {
                            RefreshCurrentDatabase();
                        }
                    },
                    targetDatabase: targetDb);
                CadNativeUndoBridge.ExecuteOperation(
                    targetDb,
                    op,
                    onAfterExecuted: () =>
                    {
                        RefreshCurrentDatabase();
                        StatusSummaryText = $"已解除管线 [{rec.PipeHandle}] 的关联流向箭头";
                        NotifyUndoRedoCommandsCanExecute();
                    },
                    onBusyBlocked: msg => StatusSummaryText = msg);
            }
            catch (Exception ex)
            {
                StatusSummaryText = $"解除关联流向箭头失败：{ex.Message}";
                return;
            }
            finally
            {
                _isInternalSessionMutation = false;
            }
        }

        private static string FormatOriginalAutoNote(string tag, string originalAutoValue, PipeAttributeFieldState originalAutoState)
        {
            if (string.IsNullOrWhiteSpace(originalAutoValue))
                return string.Empty;

            string dispAuto = PipeAttributeSchemaReader.FormatForUiDisplay(tag, originalAutoValue);
            if (originalAutoState == PipeAttributeFieldState.AutoMatched)
                return $"（原自动识别值：{dispAuto}）";
            if (originalAutoState == PipeAttributeFieldState.Inherited)
                return $"（原上版继承值：{dispAuto}）";
            return $"（原值：{dispAuto}）";
        }

        private static bool IsMissingRequiredFieldValue(string tag, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return true;

            string trimmed = value.Trim();
            if (string.Equals(tag, "WIDTH", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(tag, "HEITH", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(tag, "LEN", StringComparison.OrdinalIgnoreCase))
            {
                if (double.TryParse(trimmed, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double num))
                {
                    return num <= 1e-6;
                }
                return string.Equals(trimmed, "0", StringComparison.Ordinal);
            }

            return false;
        }

        private static bool RecalculateRecordGroupState(PipeAttributeRecord rec)
        {
            if (rec == null)
                return false;

            var missingTags = new List<string>();
            int manualCount = 0;

            if (rec.Fields != null)
            {
                foreach (var f in rec.Fields)
                {
                    if (f == null)
                        continue;

                    if (f.IsManuallyEdited)
                        manualCount++;

                    if (f.State == PipeAttributeFieldState.MissingOrConflict ||
                        (f.IsRequired && IsMissingRequiredFieldValue(f.Tag, f.Value)))
                    {
                        missingTags.Add(f.Tag);
                    }
                }
            }

            PipeAttributeGroupState nextState;
            string nextSuffix;
            if (missingTags.Count > 0)
            {
                nextState = PipeAttributeGroupState.PendingCheck;
                nextSuffix = missingTags.Count == 1
                    ? $"缺{missingTags[0]}"
                    : $"缺{missingTags[0]}等{missingTags.Count}项";
            }
            else if (!rec.HasBoundBlock)
            {
                nextState = PipeAttributeGroupState.PendingUpdate;
                nextSuffix = manualCount > 0 ? $"已改{manualCount}项" : "待建块";
            }
            else
            {
                nextState = PipeAttributeGroupState.Updated;
                nextSuffix = $"块[{rec.BlockHandle}]";
            }

            bool stateChanged = rec.GroupState != nextState;
            rec.GroupState = nextState;
            rec.SummarySuffix = nextSuffix;
            return stateChanged;
        }

        private void SyncBoundBlocksAfterEdit(List<PipeAttributeRecord> affectedRecords, string tag, string actionLabel)
        {
            Database targetDb = _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            var boundRecords = affectedRecords.Where(r => r.HasBoundBlock).ToList();
            if (targetDb == null || targetDb.IsDisposed || boundRecords.Count == 0)
                return;

            try
            {
                _isInternalSessionMutation = true;
                var op = new UpsertPipeAttributeBlockOperation(
                    targetDb,
                    boundRecords,
                    description: $"{actionLabel} ({tag})",
                    explicitTemplateDb: _explicitTemplateDb,
                    explicitTemplateDwgPath: _explicitTemplateDwgPath);
                CadNativeUndoBridge.ExecuteOperation(
                    targetDb,
                    op,
                    onAfterExecuted: () =>
                    {
                        foreach (var br in boundRecords)
                        {
                            ClearManualEdit(br.PipeHandle);
                        }
                        NotifyUndoRedoCommandsCanExecute();
                    },
                    onBusyBlocked: msg => StatusSummaryText = msg);
            }
            catch (Exception ex)
            {
                StatusSummaryText = $"同步更新 ws 块失败：{ex.Message}";
            }
            finally
            {
                _isInternalSessionMutation = false;
            }
        }

        public void LocateFieldSourceEntity(PipeAttrFieldRowVm row)
        {
            if (row == null || string.IsNullOrWhiteSpace(row.SourceHandle) || ConfigManager.IsHeadlessOrSuppressedUi)
                return;

            Document doc = AcadApp.DocumentManager?.MdiActiveDocument;
            if (doc == null || doc.Database == null || doc.Editor == null)
                return;

            if (!long.TryParse(row.SourceHandle.Trim(), System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out long handleVal) || handleVal == 0)
                return;

            try
            {
                using (WorkbenchXrefManager.AcquireDocumentLockIfNeeded(doc.Database))
                {
                    if (doc.Database.TryGetObjectId(new Handle(handleVal), out ObjectId srcId) &&
                        !srcId.IsNull && srcId.IsValid && !srcId.IsErased)
                    {
                        using (CadSelectionSyncBehavior.SuppressSyncScope())
                        {
                            var selector = new SelectByHandleService(doc.Database, doc.Editor);
                            selector.SelectByHandles(new[] { srcId }, bZoomToExtent: true);
                        }
                        StatusSummaryText = $"已定位至来源对象 [{row.SourceHandle}]";
                    }
                    else
                    {
                        StatusSummaryText = $"来源对象 [{row.SourceHandle}] 位于外部参考上版图纸中，请定位管线对照查看";
                    }
                }
            }
            catch
            {
                // 忽略外部句柄定位失败
            }
        }

        public List<PipeAttributeRecord> GetTargetRecordsForUpsert()
        {
            if (_selectedPipeNodes.Count > 0)
            {
                return _selectedPipeNodes
                    .Where(n => n.Record != null && !n.Record.PipeId.IsNull)
                    .Select(n => n.Record)
                    .ToList();
            }

            if (_selectedTreeNode != null && _selectedTreeNode.IsGroupHeader)
            {
                return _selectedTreeNode.BackingRecords
                    .Where(r => r != null && !r.PipeId.IsNull)
                    .ToList();
            }

            return new List<PipeAttributeRecord>();
        }

        public bool ExecuteUpsertSelectedBlocks()
        {
            var targets = GetTargetRecordsForUpsert();
            Database targetDb = _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (targetDb == null || targetDb.IsDisposed || targets.Count == 0)
                return false;

            try
            {
                _isInternalSessionMutation = true;
                var op = new UpsertPipeAttributeBlockOperation(
                    targetDb,
                    targets,
                    explicitTemplateDb: _explicitTemplateDb,
                    explicitTemplateDwgPath: _explicitTemplateDwgPath,
                    afterChangedCallback: () =>
                    {
                        foreach (var rec in targets)
                        {
                            RecalculateRecordGroupState(rec);
                        }
                    });
                bool dispatched = CadNativeUndoBridge.ExecuteOperation(
                    targetDb,
                    op,
                    onAfterExecuted: () =>
                    {
                        foreach (var rec in targets)
                        {
                            if (rec.HasBoundBlock)
                            {
                                ClearManualEdit(rec.PipeHandle);
                            }
                        }
                        RebuildFilteredTree(preserveSelectedHandle: true);
                        StatusSummaryText = $"已生成/更新 {targets.Count} 条管线的 ws 属性块（支持 Ctrl+Z 撤销）";
                        NotifyUndoRedoCommandsCanExecute();
                    },
                    onBusyBlocked: msg => StatusSummaryText = msg);
                return dispatched;
            }
            catch (Exception ex)
            {
                StatusSummaryText = $"生成/更新 ws 块失败：{ex.Message}";
                return false;
            }
            finally
            {
                _isInternalSessionMutation = false;
            }
        }

        private List<ObjectId> GetSelectedBoundBlockIds()
        {
            return GetTargetRecordsForUpsert()
                .Where(r => r.HasBoundBlock && !r.BlockId.IsNull && !r.BlockId.IsErased)
                .Select(r => r.BlockId)
                .Distinct()
                .ToList();
        }

        private List<ObjectId> GetAllBoundBlockIds()
        {
            if (_snapshot?.Records == null)
                return new List<ObjectId>();

            return _snapshot.Records
                .Where(r => r != null && r.HasBoundBlock && !r.BlockId.IsNull && !r.BlockId.IsErased)
                .Select(r => r.BlockId)
                .Distinct()
                .ToList();
        }

        public bool ExecuteResetSelectedBlockColors()
        {
            return ExecuteResetBlockColorsInternal(GetSelectedBoundBlockIds(), "恢复选中 ws 属性块为标准随层色 (ByLayer)");
        }

        public bool ExecuteResetAllBlockColors()
        {
            return ExecuteResetBlockColorsInternal(GetAllBoundBlockIds(), "恢复全图全部 ws 属性块为标准随层色 (ByLayer)");
        }

        private bool ExecuteResetBlockColorsInternal(List<ObjectId> blockIds, string description)
        {
            Database targetDb = _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (targetDb == null || targetDb.IsDisposed || blockIds == null || blockIds.Count == 0)
                return false;

            try
            {
                var op = new ResetAttributeBlockColorsOperation(targetDb, blockIds, description);
                return CadNativeUndoBridge.ExecuteOperation(
                    targetDb,
                    op,
                    onAfterExecuted: () =>
                    {
                        StatusSummaryText = $"已将 {blockIds.Count} 个 ws 属性块恢复为标准随层色 (ByLayer)（支持 Ctrl+Z 撤销）";
                        NotifyUndoRedoCommandsCanExecute();
                    },
                    onBusyBlocked: msg => StatusSummaryText = msg);
            }
            catch (Exception ex)
            {
                StatusSummaryText = $"恢复标准随层色失败：{ex.Message}";
                return false;
            }
        }

        private bool CanExecuteUndo()
        {
            Database targetDb = _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (targetDb == null)
                return false;

            if (CadNativeUndoBridge.IsNativeUndoActive(targetDb))
            {
                var timeline = DocumentSessionManager.TryGetSession(targetDb)?.NativeUndoTimeline;
                return timeline == null || timeline.CanNativeUndo || true;
            }

            return DocumentSessionManager.TryGetSession(targetDb)?.UndoRedoManager?.CanUndo == true;
        }

        private bool CanExecuteRedo()
        {
            Database targetDb = _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (targetDb == null)
                return false;

            if (CadNativeUndoBridge.IsNativeUndoActive(targetDb))
            {
                return DocumentSessionManager.TryGetSession(targetDb)?.NativeUndoTimeline?.CanNativeRedo == true;
            }

            return DocumentSessionManager.TryGetSession(targetDb)?.UndoRedoManager?.CanRedo == true;
        }

        private void ExecuteUndo()
        {
            Database targetDb = _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (targetDb == null)
                return;

            CadNativeUndoBridge.RequestUndo(
                targetDb,
                onBusyBlocked: msg => StatusSummaryText = msg,
                onLocalUndone: _ => RefreshCurrentDatabase());
        }

        private void ExecuteRedo()
        {
            Database targetDb = _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (targetDb == null)
                return;

            CadNativeUndoBridge.RequestRedo(
                targetDb,
                onBusyBlocked: msg => StatusSummaryText = msg,
                onLocalRedone: _ => RefreshCurrentDatabase());
        }

        private void NotifyUndoRedoCommandsCanExecute()
        {
            (UndoCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (RedoCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }

        private void UpdateStatusSummaryText()
        {
            var allRecords = _snapshot?.Records ?? new List<PipeAttributeRecord>();
            int pendingCheck = TreeNodes.Count > 0 ? TreeNodes[0].TotalRecordCount : 0;
            int pendingUpdate = TreeNodes.Count > 1 ? TreeNodes[1].TotalRecordCount : 0;
            int updated = TreeNodes.Count > 2 ? TreeNodes[2].TotalRecordCount : 0;
            int shown = pendingCheck + pendingUpdate + updated;

            if (_selectedPipeNodes.Count > 1)
            {
                StatusSummaryText = $"已多选 {_selectedPipeNodes.Count} 条管线（可批量修改或右键更新块）";
            }
            else if (shown == 0)
            {
                StatusSummaryText = allRecords.Count == 0 ? "当前图纸未检测到目标管线" : $"筛选结果 0 / 共 {allRecords.Count} 条";
            }
            else
            {
                StatusSummaryText = $"共{shown}条：待核查{pendingCheck} · 待更新{pendingUpdate} · 已更新{updated}";
            }
        }

        public void LocateSelectedPipe(bool forceZoom = true)
        {
            if (_selectedTreeNode == null || !_selectedTreeNode.IsPipeLeaf || _selectedTreeNode.Record == null)
                return;

            LocateRecordInCad(_selectedTreeNode.Record, zoomToExtents: forceZoom);
        }

        private void LocateRecordInCad(PipeAttributeRecord record, bool zoomToExtents)
        {
            if (record == null)
                return;

            if (LocateInCadHook != null)
            {
                LocateInCadHook(record, zoomToExtents);
                return;
            }

            if (ConfigManager.IsHeadlessOrSuppressedUi)
                return;

            Document doc = AcadApp.DocumentManager?.MdiActiveDocument;
            if (doc == null || doc.Database == null || doc.Editor == null)
                return;

            if (record.PipeId.IsNull || !record.PipeId.IsValid || record.PipeId.IsErased)
                return;

            if (!WorkbenchXrefManager.IsSameDatabase(record.PipeId.Database, doc.Database))
                return;

            _isSyncingTreeToCad = true;
            try
            {
                using (zoomToExtents
                    ? WorkbenchXrefManager.AcquireDocumentLockIfNeeded(doc.Database)
                    : WorkbenchXrefManager.AcquireReadDocumentLockIfNeeded(doc.Database))
                {
                    // 1. 仅高亮主目标管线本体（不再给 ws 块叠加核查风绿色外框与 [句柄] 徽章，避免遮挡 ws 块自身四色文字）
                    var issuePreview = new CheckIssueItem
                    {
                        IssueId = $"PIPEATTR:{record.PipeHandle}",
                        RuleId = "PIPEATTR",
                        RuleName = "管线属性编辑",
                        TargetObjectId = record.PipeId,
                        TargetHandle = record.PipeHandle,
                        LayerName = record.LayerName
                    };
                    GraphicManager.DrawIssueHighlights(doc.Database, new[] { issuePreview });

                    // 2. 选中并按需缩放跳转至管线空间范围（屏蔽跨面板 ImpliedSelectionChanged 回响，防止核查窗口抢占选中与覆写高亮）
                    using (CadSelectionSyncBehavior.SuppressSyncScope())
                    {
                        var selector = new SelectByHandleService(doc.Database, doc.Editor);
                        var extraZoomIds = record.HasBoundBlock && !record.BlockId.IsNull && record.BlockId.IsValid && !record.BlockId.IsErased
                            ? new[] { record.BlockId }
                            : null;
                        selector.SelectByHandles(new[] { record.PipeId }, bZoomToExtent: zoomToExtents, additionalZoomObjs: extraZoomIds);
                    }
                }
            }
            catch (Exception ex)
            {
                NLog.LogManager.GetCurrentClassLogger().Warn(ex, $"定位管线 [{record.PipeHandle}] 失败");
            }
            finally
            {
                _isSyncingTreeToCad = false;
            }
        }

        private void OnCadImpliedSelectionChanged()
        {
            if (_isSyncingTreeToCad || CadSelectionSyncBehavior.IsSyncSuppressed || ConfigManager.IsHeadlessOrSuppressedUi)
                return;

            Document doc = AcadApp.DocumentManager?.MdiActiveDocument;
            if (doc == null || doc.Editor == null)
                return;

            if (_activeDatabase != null && !WorkbenchXrefManager.IsSameDatabase(doc.Database, _activeDatabase))
                return;

            try
            {
                PromptSelectionResult sel = doc.Editor.SelectImplied();
                if (sel == null || sel.Status != PromptStatus.OK || sel.Value == null || sel.Value.Count == 0)
                    return;

                ObjectId[] ids = sel.Value.GetObjectIds();
                if (ids != null && ids.Length > 0)
                {
                    SelectByCadObjectIds(ids);
                }
            }
            catch
            {
                // 忽略 CAD 选择集瞬间不可用异常
            }
        }

        /// <summary>
        /// CAD 图面点选/框选同步至属性面板：支持通过管线 ObjectId 或其已绑定 ws 块 ObjectId 反向定位。
        /// 若目标管线被当前图层或搜索条件隐藏，自动放宽筛选确保图面选中项 100% 可见。
        /// </summary>
        public bool SelectByCadObjectIds(IReadOnlyCollection<ObjectId> selectedIds)
        {
            if (selectedIds == null || selectedIds.Count == 0 || _snapshot?.Records == null || _snapshot.Records.Count == 0)
                return false;

            var idSet = new HashSet<ObjectId>(selectedIds.Where(id => !id.IsNull));
            if (idSet.Count == 0)
                return false;

            var matchedRecords = _snapshot.Records.Where(r =>
                r != null &&
                ((!r.PipeId.IsNull && idSet.Contains(r.PipeId)) ||
                 (!r.BlockId.IsNull && idSet.Contains(r.BlockId)))).ToList();

            if (matchedRecords.Count == 0)
                return false;

            if (matchedRecords.Count == 1)
            {
                return SelectPipeByHandle(matchedRecords[0].PipeHandle, fromCadSelection: true);
            }

            // 图面框选多条管线：同步更新选区过滤快照、多选左侧树并展示 <多种> 公共属性表（支持跨收起分组或未加载批次自动展开定位）
            var matchedHandles = new HashSet<string>(matchedRecords.Select(r => r.PipeHandle), StringComparer.OrdinalIgnoreCase);
            _selectedFilterHandles.Clear();
            foreach (string h in matchedHandles)
            {
                _selectedFilterHandles.Add(h);
            }

            if (_isShowSelectedOnly)
            {
                // 仅显示选中模式下，按新选中的管线集合重筛列表；若当前图层/搜索条件隐藏了部分选中管线则自动放宽
                RebuildFilteredTree();
                int visibleMatchedCount = matchedRecords.Count(r => FindGroupContainingHandle(r.PipeHandle) != null);
                if (visibleMatchedCount < matchedRecords.Count)
                {
                    _selectedLayerFilter = AllLayersOption;
                    _searchKeyword = string.Empty;
                    OnPropertyChanged(nameof(SelectedLayerFilter));
                    OnPropertyChanged(nameof(SearchKeyword));
                    OnPropertyChanged(nameof(SearchPlaceholderVisibility));
                    OnPropertyChanged(nameof(ClearSearchVisibility));
                    RebuildFilteredTree();
                }
            }
            else
            {
                int availableInCurrentFilter = matchedRecords.Count(r => FindGroupContainingHandle(r.PipeHandle) != null);
                if (availableInCurrentFilter < matchedRecords.Count)
                {
                    _selectedLayerFilter = AllLayersOption;
                    _searchKeyword = string.Empty;
                    OnPropertyChanged(nameof(SelectedLayerFilter));
                    OnPropertyChanged(nameof(SearchKeyword));
                    OnPropertyChanged(nameof(SearchPlaceholderVisibility));
                    OnPropertyChanged(nameof(ClearSearchVisibility));
                    RebuildFilteredTree();
                }
            }

            var matchedNodes = new List<PipeAttrTreeNodeVm>();
            foreach (var rec in matchedRecords)
            {
                if (!matchedHandles.Contains(rec.PipeHandle))
                    continue;
                var grp = FindGroupContainingHandle(rec.PipeHandle);
                var leaf = grp?.EnsureRecordMaterialized(rec.PipeHandle, TreePageSize);
                if (leaf != null)
                {
                    matchedNodes.Add(leaf);
                }
            }

            if (matchedNodes.Count == 0)
                return false;

            _isSyncingCadToTree = true;
            _isHandlingMultiSelectClick = true;
            try
            {
                ClearAllTreeSelectionFlags();
                _selectedPipeNodes.Clear();

                foreach (var leaf in matchedNodes)
                {
                    leaf.IsMultiSelected = true;
                    _selectedPipeNodes.Add(leaf);
                }

                matchedNodes[0].IsSelected = true;
                _selectionAnchorNode = matchedNodes[0];
                SelectedTreeNode = matchedNodes[0];
                RebuildAttributeRowsForSelection();
                RequestBringNodeIntoView?.Invoke(matchedNodes[0]);
                return true;
            }
            finally
            {
                _isHandlingMultiSelectClick = false;
                _isSyncingCadToTree = false;
            }
        }

        /// <summary>
        /// 按句柄在左侧树中定位并选中指定管线（若当前筛选隐藏了该管线则自动清除冲突筛选；
        /// 若目标管线位于收起分组或尚未渐进加载的批次中，自动展开并加载至目标所在批次）。
        /// </summary>
        public bool SelectPipeByHandle(string pipeHandle, bool fromCadSelection = false)
        {
            if (string.IsNullOrWhiteSpace(pipeHandle))
                return false;

            string targetHandle = pipeHandle.Trim();
            bool existsInAll = _snapshot?.Records != null &&
                _snapshot.Records.Any(r => r != null && string.Equals(r.PipeHandle, targetHandle, StringComparison.OrdinalIgnoreCase));
            if (!existsInAll)
                return false;

            if (fromCadSelection)
            {
                _selectedFilterHandles.Clear();
                _selectedFilterHandles.Add(targetHandle);
                if (_isShowSelectedOnly)
                {
                    RebuildFilteredTree();
                }
            }
            else if (_isShowSelectedOnly && !_selectedFilterHandles.Contains(targetHandle))
            {
                _selectedFilterHandles.Add(targetHandle);
                RebuildFilteredTree();
            }

            PipeAttrTreeNodeVm targetGroup = FindGroupContainingHandle(targetHandle);

            if (targetGroup == null)
            {
                // 自动放宽图层与搜索条件，确保目标管线可见
                _selectedLayerFilter = AllLayersOption;
                _searchKeyword = string.Empty;
                OnPropertyChanged(nameof(SelectedLayerFilter));
                OnPropertyChanged(nameof(SearchKeyword));
                OnPropertyChanged(nameof(SearchPlaceholderVisibility));
                OnPropertyChanged(nameof(ClearSearchVisibility));
                RebuildFilteredTree();

                targetGroup = FindGroupContainingHandle(targetHandle);
                if (targetGroup == null)
                    return false;
            }

            PipeAttrTreeNodeVm foundLeaf = targetGroup.EnsureRecordMaterialized(targetHandle, TreePageSize);
            if (foundLeaf == null)
                return false;

            _isSyncingCadToTree = fromCadSelection;
            try
            {
                ClearAllTreeSelectionFlags();
                foundLeaf.IsSelected = true;
                OnTreeSelectionChanged(foundLeaf, userInitiated: !fromCadSelection);
                RequestBringNodeIntoView?.Invoke(foundLeaf);
                return true;
            }
            finally
            {
                _isSyncingCadToTree = false;
            }
        }

        private PipeAttrTreeNodeVm FindGroupContainingHandle(string handle)
        {
            if (string.IsNullOrWhiteSpace(handle))
                return null;

            foreach (var group in TreeNodes)
            {
                if (group.ContainsBackingHandle(handle))
                {
                    return group;
                }
            }
            return null;
        }

        private void ClearAllTreeSelectionFlags()
        {
            foreach (var group in TreeNodes)
            {
                group.IsSelected = false;
                group.IsMultiSelected = false;
                foreach (var child in group.Children)
                {
                    child.IsSelected = false;
                    child.IsMultiSelected = false;
                }
            }
        }

        private void RebuildFilteredTree(bool preserveSelectedHandle = false)
        {
            // 在建块、刷新或跨窗口联动时保留用户当前的分组展开状态、已加载批次数与选中上下文，避免操作后突然全部收拢
            var prevExpandedLoadedCounts = new Dictionary<PipeAttributeGroupState, int>();
            var prevSelectedPipeHandles = new List<string>();
            PipeAttributeGroupState? prevSelectedGroupState = null;

            if (preserveSelectedHandle)
            {
                foreach (var grp in TreeNodes)
                {
                    if (grp.IsGroupHeader && grp.IsExpanded)
                    {
                        prevExpandedLoadedCounts[grp.GroupState] = Math.Max(TreePageSize, grp.LoadedCount);
                    }
                }

                if (_selectedPipeNodes.Count > 0)
                {
                    foreach (var n in _selectedPipeNodes)
                    {
                        if (n.Record != null && !string.IsNullOrWhiteSpace(n.Record.PipeHandle))
                        {
                            prevSelectedPipeHandles.Add(n.Record.PipeHandle);
                        }
                    }
                }
                else if (_selectedTreeNode != null && _selectedTreeNode.IsGroupHeader)
                {
                    prevSelectedGroupState = _selectedTreeNode.GroupState;
                }
            }

            string prevSelectedHandle = preserveSelectedHandle ? _selectedTreeNode?.Record?.PipeHandle : null;

            _selectedPipeNodes.Clear();
            _selectionAnchorNode = null;
            SelectedTreeNode = null;
            TreeNodes.Clear();
            CurrentAttributeRows.Clear();

            var allRecords = _snapshot?.Records ?? new List<PipeAttributeRecord>();
            bool hasActiveSearch = _compiledSearchQuery != null && _compiledSearchQuery.HasActiveClauses;

            int basePendingCheckTotal = 0;
            int basePendingUpdateTotal = 0;
            int baseUpdatedTotal = 0;
            var filtered = new List<PipeAttributeRecord>();

            foreach (var rec in allRecords)
            {
                if (!MatchesNonSearchScope(rec))
                    continue;

                switch (rec.GroupState)
                {
                    case PipeAttributeGroupState.PendingCheck: basePendingCheckTotal++; break;
                    case PipeAttributeGroupState.PendingUpdate: basePendingUpdateTotal++; break;
                    case PipeAttributeGroupState.Updated: baseUpdatedTotal++; break;
                }

                if (!hasActiveSearch || _compiledSearchQuery.IsMatch(rec))
                {
                    filtered.Add(rec);
                }
            }

            var pendingCheckRecords = new List<PipeAttributeRecord>();
            var pendingUpdateRecords = new List<PipeAttributeRecord>();
            var updatedRecords = new List<PipeAttributeRecord>();

            foreach (var rec in filtered)
            {
                switch (rec.GroupState)
                {
                    case PipeAttributeGroupState.PendingCheck:
                        pendingCheckRecords.Add(rec);
                        break;
                    case PipeAttributeGroupState.PendingUpdate:
                        pendingUpdateRecords.Add(rec);
                        break;
                    case PipeAttributeGroupState.Updated:
                        updatedRecords.Add(rec);
                        break;
                }
            }

            var pendingCheckNode = PipeAttrTreeNodeVm.CreateGroupNode("待核查", PipeAttributeGroupState.PendingCheck, OnGroupExpandedChanged);
            var pendingUpdateNode = PipeAttrTreeNodeVm.CreateGroupNode("待更新", PipeAttributeGroupState.PendingUpdate, OnGroupExpandedChanged);
            var updatedNode = PipeAttrTreeNodeVm.CreateGroupNode("已更新", PipeAttributeGroupState.Updated, OnGroupExpandedChanged);

            // 默认全部收拢，仅挂载全量筛选后的数据列表与 1 个轻量占位子节点，零叶子节点实例化
            pendingCheckNode.SetBackingRecords(pendingCheckRecords, hasActiveSearch, basePendingCheckTotal);
            pendingUpdateNode.SetBackingRecords(pendingUpdateRecords, hasActiveSearch, basePendingUpdateTotal);
            updatedNode.SetBackingRecords(updatedRecords, hasActiveSearch, baseUpdatedTotal);

            TreeNodes.Add(pendingCheckNode);
            TreeNodes.Add(pendingUpdateNode);
            TreeNodes.Add(updatedNode);

            int total = allRecords.Count;
            int shown = filtered.Count;
            string fuzzySuffix = _compiledSearchQuery != null && !string.IsNullOrEmpty(_compiledSearchQuery.FuzzyHintSummary)
                ? $" | {_compiledSearchQuery.FuzzyHintSummary}"
                : string.Empty;

            if (_isShowSelectedOnly)
            {
                PipeListHeaderText = $"已选管线 ({shown}/{total})";
                StatusSummaryText = (shown == 0
                    ? (total == 0 ? "当前图纸未检测到目标管线" : "仅显示选中管线：当前未选中匹配管线")
                    : $"已选{shown}条：待核查{pendingCheckNode.TotalRecordCount} · 待更新{pendingUpdateNode.TotalRecordCount} · 已更新{updatedNode.TotalRecordCount}") + fuzzySuffix;
            }
            else
            {
                PipeListHeaderText = shown == total
                    ? $"管线列表 ({total})"
                    : $"管线列表 ({shown}/{total})";

                StatusSummaryText = (shown == 0
                    ? (total == 0 ? "当前图纸未检测到目标管线" : $"筛选结果 0 / 共 {total} 条")
                    : $"共{shown}条：待核查{pendingCheckNode.TotalRecordCount} · 待更新{pendingUpdateNode.TotalRecordCount} · 已更新{updatedNode.TotalRecordCount}") + fuzzySuffix;
            }

            // 恢复此前已展开的分组及其已加载批次数（非空分组才展开）
            if (prevExpandedLoadedCounts.Count > 0)
            {
                foreach (var grp in TreeNodes)
                {
                    if (prevExpandedLoadedCounts.TryGetValue(grp.GroupState, out int prevLoaded) && grp.TotalRecordCount > 0)
                    {
                        grp.IsExpanded = true;
                        int targetLoaded = Math.Min(prevLoaded, grp.TotalRecordCount);
                        while (grp.LoadedCount < targetLoaded && grp.HasMoreRecords)
                        {
                            if (grp.LoadNextBatch(TreePageSize) <= 0)
                                break;
                        }
                    }
                }
            }

            // 在“仅显示选中管线”模式或关键字搜索有命中结果时，自动展开命中的非空分组直接列出匹配管线
            // （每个分组仍按 TreePageSize 分批渐进加载首批节点，兼顾大量命中时的瞬时可见与零卡顿）
            bool shouldAutoExpand =
                (_isShowSelectedOnly && shown > 0) ||
                (!string.IsNullOrWhiteSpace(_searchKeyword) && shown > 0);
            if (shouldAutoExpand)
            {
                foreach (var grp in TreeNodes)
                {
                    if (grp.TotalRecordCount > 0)
                    {
                        grp.IsExpanded = true;
                    }
                }
            }

            // 恢复此前选中的单条/多条管线或一级分组节点
            var restoredLeaves = new List<PipeAttrTreeNodeVm>();
            if (prevSelectedPipeHandles.Count > 0)
            {
                foreach (string h in prevSelectedPipeHandles)
                {
                    var targetGroup = FindGroupContainingHandle(h);
                    if (targetGroup != null)
                    {
                        // 仅当目标分组已展开或原单选句柄仍在树中时，确保目标节点实例化并恢复选中
                        var leaf = targetGroup.EnsureRecordMaterialized(h, TreePageSize);
                        if (leaf != null)
                        {
                            restoredLeaves.Add(leaf);
                        }
                    }
                }
            }
            else if (!string.IsNullOrEmpty(prevSelectedHandle))
            {
                var targetGroup = FindGroupContainingHandle(prevSelectedHandle);
                var leaf = targetGroup?.EnsureRecordMaterialized(prevSelectedHandle, TreePageSize);
                if (leaf != null)
                {
                    restoredLeaves.Add(leaf);
                }
            }

            if (restoredLeaves.Count == 1)
            {
                restoredLeaves[0].IsSelected = true;
                OnTreeSelectionChanged(restoredLeaves[0], userInitiated: false);
            }
            else if (restoredLeaves.Count > 1)
            {
                _isHandlingMultiSelectClick = true;
                try
                {
                    foreach (var leaf in restoredLeaves)
                    {
                        leaf.IsMultiSelected = true;
                        _selectedPipeNodes.Add(leaf);
                    }
                    restoredLeaves[0].IsSelected = true;
                    _selectionAnchorNode = restoredLeaves[0];
                    SelectedTreeNode = restoredLeaves[0];
                    RebuildAttributeRowsForSelection();
                }
                finally
                {
                    _isHandlingMultiSelectClick = false;
                }
            }
            else if (prevSelectedGroupState.HasValue)
            {
                var grpNode = TreeNodes.FirstOrDefault(g => g.GroupState == prevSelectedGroupState.Value);
                if (grpNode != null)
                {
                    grpNode.IsSelected = true;
                    OnTreeSelectionChanged(grpNode, userInitiated: false);
                }
            }
            else
            {
                RebuildAttributeRowsForSelection();
                if (total == 0)
                {
                    EmptyDetailHintText = "当前图纸未检测到有效管线\n请确认已打开包含目标管线图层的图纸";
                }
                else if (shown == 0)
                {
                    EmptyDetailHintText = _isShowSelectedOnly
                        ? "当前未选中任何管线\n请在图纸中点选或框选管线，或点击上方/左侧右键【显示所有管线】切回全量列表"
                        : "当前筛选条件下无匹配管线";
                }
                else
                {
                    EmptyDetailHintText = "请展开左侧分类点击管线 ID，或在图面点选管线查看属性";
                }
                EmptyDetailHintVisibility = Visibility.Visible;
            }
        }

        private void RebuildEmptyPlaceholderTree()
        {
            TreeNodes.Clear();
            TreeNodes.Add(PipeAttrTreeNodeVm.CreateGroupNode("待核查", PipeAttributeGroupState.PendingCheck, OnGroupExpandedChanged));
            TreeNodes.Add(PipeAttrTreeNodeVm.CreateGroupNode("待更新", PipeAttributeGroupState.PendingUpdate, OnGroupExpandedChanged));
            TreeNodes.Add(PipeAttrTreeNodeVm.CreateGroupNode("已更新", PipeAttributeGroupState.Updated, OnGroupExpandedChanged));
            foreach (var n in TreeNodes)
            {
                n.SetBackingRecords(new List<PipeAttributeRecord>());
            }
        }

        private HashSet<string> ComputeMatchedFieldKeys(IReadOnlyList<PipeAttributeRecord> records)
        {
            var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_compiledSearchQuery == null || !_compiledSearchQuery.HasActiveClauses || records == null || records.Count == 0)
                return matched;

            for (int i = 0; i < records.Count; i++)
            {
                var rec = records[i];
                if (rec != null)
                {
                    _compiledSearchQuery.IsMatch(rec, matched);
                }
            }
            return matched;
        }

        private bool MatchesNonSearchScope(PipeAttributeRecord rec)
        {
            if (rec == null)
                return false;

            if (_isShowSelectedOnly &&
                (string.IsNullOrWhiteSpace(rec.PipeHandle) || !_selectedFilterHandles.Contains(rec.PipeHandle)))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(_selectedLayerFilter) &&
                !string.Equals(_selectedLayerFilter, AllLayersOption, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(rec.LayerName, _selectedLayerFilter, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            return true;
        }

        private bool MatchesFilter(PipeAttributeRecord rec)
        {
            if (!MatchesNonSearchScope(rec))
                return false;

            if (_compiledSearchQuery != null && _compiledSearchQuery.HasActiveClauses)
            {
                return _compiledSearchQuery.IsMatch(rec);
            }

            return true;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        private bool SetField<T>(ref T field, T value, [CallerMemberName] string propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
                return false;

            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }
    }

    /// <summary>
    /// 左侧 TreeView 节点视图模型（一级状态分组节点 / 二级具体管线句柄节点 / 懒加载占位与续载哨兵节点）。
    /// </summary>
    public sealed class PipeAttrTreeNodeVm : INotifyPropertyChanged
    {
        private readonly Action<PipeAttrTreeNodeVm, bool> _expandedChangedCallback;
        private List<PipeAttributeRecord> _backingRecords = new List<PipeAttributeRecord>();
        private bool _isExpanded;
        private bool _isSelected;
        private bool _isMultiSelected;
        private string _countText = string.Empty;

        private PipeAttrTreeNodeVm(Action<PipeAttrTreeNodeVm, bool> expandedChangedCallback = null)
        {
            _expandedChangedCallback = expandedChangedCallback;
        }

        public bool IsGroupHeader { get; private set; }
        public bool IsPlaceholder { get; private set; }
        public bool IsLoadMoreSentinel { get; private set; }
        public bool IsPipeLeaf => !IsGroupHeader && !IsPlaceholder && !IsLoadMoreSentinel && Record != null;
        public PipeAttrTreeNodeVm ParentGroup { get; private set; }
        public PipeAttributeGroupState GroupState { get; private set; }
        public PipeAttributeRecord Record { get; private set; }
        public string Title { get; private set; }
        public Brush IndicatorBrush { get; private set; }
        public Visibility IndicatorVisibility { get; private set; }
        public string NodeToolTip { get; private set; }
        public FontStyle TitleFontStyle => IsLoadMoreSentinel ? FontStyles.Italic : FontStyles.Normal;
        public double TitleOpacity => IsLoadMoreSentinel ? 0.78 : 1.0;

        private bool _hasSearchHit;
        private bool _isDimmedBySearch;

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

        public Brush SearchHitBrush =>
            !string.Equals(CadThemes.CadThemeName(), "Light", StringComparison.OrdinalIgnoreCase)
                ? DarkSearchHitBrush
                : LightSearchHitBrush;

        public Visibility SearchHitBadgeVisibility => HasSearchHit ? Visibility.Visible : Visibility.Collapsed;
        public FontWeight NodeFontWeight => HasSearchHit ? FontWeights.SemiBold : FontWeights.Normal;
        public double NodeOpacity => IsDimmedBySearch ? 0.48 : 1.0;
        public double CountOpacity => HasSearchHit ? 1.0 : 0.72;

        /// <summary>
        /// 分组节点对应的全量筛选后记录集合（无论分组是否展开、加载了多少批，批量操作与计数均基于全量集合）。
        /// </summary>
        public IReadOnlyList<PipeAttributeRecord> BackingRecords => _backingRecords;

        /// <summary>
        /// 分组节点下当前筛选匹配的总记录数。
        /// </summary>
        public int TotalRecordCount => IsGroupHeader ? _backingRecords.Count : 0;

        /// <summary>
        /// 分组节点当前已在 UI 树中实例化的管线节点条数。
        /// </summary>
        public int LoadedCount { get; private set; }

        /// <summary>
        /// 分组节点是否还有尚未加载的剩余管线记录。
        /// </summary>
        public bool HasMoreRecords => IsGroupHeader && LoadedCount < _backingRecords.Count;

        public ObservableCollection<PipeAttrTreeNodeVm> Children { get; } = new ObservableCollection<PipeAttrTreeNodeVm>();

        public string CountText
        {
            get => _countText;
            private set
            {
                if (_countText != value)
                {
                    _countText = value;
                    OnPropertyChanged();
                }
            }
        }

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded != value)
                {
                    _isExpanded = value;
                    OnPropertyChanged();
                    if (IsGroupHeader)
                    {
                        _expandedChangedCallback?.Invoke(this, value);
                    }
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

        public bool IsMultiSelected
        {
            get => _isMultiSelected;
            set
            {
                if (_isMultiSelected != value)
                {
                    _isMultiSelected = value;
                    OnPropertyChanged();
                }
            }
        }

        public void SetBackingRecords(List<PipeAttributeRecord> records, bool isSearchActive = false, int baseTotalBeforeSearch = -1)
        {
            if (!IsGroupHeader)
                return;

            _backingRecords = records ?? new List<PipeAttributeRecord>();
            LoadedCount = 0;
            _isExpanded = false;
            OnPropertyChanged(nameof(IsExpanded));
            OnPropertyChanged(nameof(TotalRecordCount));
            OnPropertyChanged(nameof(LoadedCount));
            OnPropertyChanged(nameof(HasMoreRecords));

            Children.Clear();
            if (_backingRecords.Count > 0)
            {
                Children.Add(CreatePlaceholderNode(this));
            }

            if (isSearchActive && baseTotalBeforeSearch >= 0)
            {
                CountText = $"({_backingRecords.Count}/{baseTotalBeforeSearch})";
                HasSearchHit = _backingRecords.Count > 0;
                IsDimmedBySearch = _backingRecords.Count == 0;
            }
            else
            {
                HasSearchHit = false;
                IsDimmedBySearch = false;
                UpdateCount();
            }
        }

        public bool ContainsBackingHandle(string pipeHandle)
        {
            if (!IsGroupHeader || string.IsNullOrWhiteSpace(pipeHandle) || _backingRecords.Count == 0)
                return false;

            for (int i = 0; i < _backingRecords.Count; i++)
            {
                var rec = _backingRecords[i];
                if (rec != null && string.Equals(rec.PipeHandle, pipeHandle, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public void EnsureInitialBatchLoaded(int pageSize)
        {
            if (!IsGroupHeader || _backingRecords.Count == 0 || LoadedCount > 0)
                return;

            Children.Clear();
            LoadNextBatch(pageSize);
        }

        public int LoadNextBatch(int pageSize)
        {
            if (!IsGroupHeader || LoadedCount >= _backingRecords.Count)
                return 0;

            if (Children.Count > 0 && Children[Children.Count - 1].IsLoadMoreSentinel)
            {
                Children.RemoveAt(Children.Count - 1);
            }
            if (Children.Count == 1 && Children[0].IsPlaceholder)
            {
                Children.Clear();
            }

            int batchSize = Math.Max(1, pageSize);
            int start = LoadedCount;
            int end = Math.Min(_backingRecords.Count, start + batchSize);
            for (int i = start; i < end; i++)
            {
                Children.Add(CreatePipeNode(_backingRecords[i], this));
            }

            LoadedCount = end;
            if (LoadedCount < _backingRecords.Count)
            {
                Children.Add(CreateLoadMoreSentinelNode(this, LoadedCount, _backingRecords.Count));
            }

            OnPropertyChanged(nameof(LoadedCount));
            OnPropertyChanged(nameof(HasMoreRecords));
            return end - start;
        }

        public PipeAttrTreeNodeVm EnsureRecordMaterialized(string pipeHandle, int pageSize)
        {
            if (!IsGroupHeader || string.IsNullOrWhiteSpace(pipeHandle))
                return null;

            int targetIndex = -1;
            for (int i = 0; i < _backingRecords.Count; i++)
            {
                if (_backingRecords[i] != null &&
                    string.Equals(_backingRecords[i].PipeHandle, pipeHandle, StringComparison.OrdinalIgnoreCase))
                {
                    targetIndex = i;
                    break;
                }
            }

            if (targetIndex < 0)
                return null;

            if (!IsExpanded)
            {
                IsExpanded = true;
            }
            else if (LoadedCount == 0)
            {
                EnsureInitialBatchLoaded(pageSize);
            }

            while (LoadedCount <= targetIndex && HasMoreRecords)
            {
                if (LoadNextBatch(pageSize) <= 0)
                    break;
            }

            if (targetIndex < Children.Count &&
                Children[targetIndex].IsPipeLeaf &&
                string.Equals(Children[targetIndex].Record.PipeHandle, pipeHandle, StringComparison.OrdinalIgnoreCase))
            {
                return Children[targetIndex];
            }

            return Children.FirstOrDefault(c =>
                c.IsPipeLeaf && string.Equals(c.Record.PipeHandle, pipeHandle, StringComparison.OrdinalIgnoreCase));
        }

        public void ReclaimChildrenOnCollapse()
        {
            if (!IsGroupHeader)
                return;

            Children.Clear();
            LoadedCount = 0;
            if (_backingRecords.Count > 0)
            {
                Children.Add(CreatePlaceholderNode(this));
            }
            OnPropertyChanged(nameof(LoadedCount));
            OnPropertyChanged(nameof(HasMoreRecords));
        }

        public void UpdateCount()
        {
            if (IsGroupHeader)
            {
                CountText = $"({_backingRecords.Count})";
            }
        }

        public static PipeAttrTreeNodeVm CreateGroupNode(
            string title,
            PipeAttributeGroupState state,
            Action<PipeAttrTreeNodeVm, bool> expandedChangedCallback = null)
        {
            Brush brush;
            string tip;
            switch (state)
            {
                case PipeAttributeGroupState.PendingCheck:
                    brush = StatusColorPalette.GetBrush(IssueReviewStatus.Pending);
                    tip = "待核查\n包含存在无法自动匹配的必填缺项或前置冲突的管线。";
                    break;
                case PipeAttributeGroupState.PendingUpdate:
                    brush = StatusColorPalette.GetBrush(IssueReviewStatus.ToRecheck);
                    tip = "待更新\n包含属性齐备待生成 ws 块，或与图面已有 ws 块存在差异待同步的管线。";
                    break;
                default:
                    brush = StatusColorPalette.GetBrush(IssueReviewStatus.Resolved);
                    tip = "已更新\n包含图面已绑定 ws 属性块且全部属性字段已同步一致的管线。";
                    break;
            }

            return new PipeAttrTreeNodeVm(expandedChangedCallback)
            {
                IsGroupHeader = true,
                GroupState = state,
                Title = title,
                IndicatorBrush = brush,
                IndicatorVisibility = Visibility.Visible,
                NodeToolTip = tip
            };
        }

        public static PipeAttrTreeNodeVm CreatePipeNode(PipeAttributeRecord record, PipeAttrTreeNodeVm parentGroup = null)
        {
            string blockDesc = record.HasBoundBlock ? $"已绑定 ws 块 [{record.BlockHandle}]" : "尚未生成 ws 属性块";
            return new PipeAttrTreeNodeVm
            {
                IsGroupHeader = false,
                ParentGroup = parentGroup,
                GroupState = record.GroupState,
                Record = record,
                Title = record.TreeNodeDisplayText,
                IndicatorBrush = Brushes.Transparent,
                IndicatorVisibility = Visibility.Collapsed,
                NodeToolTip = $"管线 [{record.PipeHandle}] · {record.LayerName}\n长度：{record.GeometryLengthMeters:0.00} m\n块状态：{blockDesc}"
            };
        }

        public void RefreshRecordMetadata()
        {
            if (Record == null)
                return;

            string blockDesc = Record.HasBoundBlock ? $"已绑定 ws 块 [{Record.BlockHandle}]" : "尚未生成 ws 属性块";
            GroupState = Record.GroupState;
            Title = Record.TreeNodeDisplayText;
            NodeToolTip = $"管线 [{Record.PipeHandle}] · {Record.LayerName}\n长度：{Record.GeometryLengthMeters:0.00} m\n块状态：{blockDesc}";
            OnPropertyChanged(nameof(GroupState));
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(NodeToolTip));
        }

        private static PipeAttrTreeNodeVm CreatePlaceholderNode(PipeAttrTreeNodeVm parentGroup)
        {
            return new PipeAttrTreeNodeVm
            {
                IsPlaceholder = true,
                ParentGroup = parentGroup,
                GroupState = parentGroup.GroupState,
                Title = string.Empty,
                IndicatorBrush = Brushes.Transparent,
                IndicatorVisibility = Visibility.Collapsed
            };
        }

        private static PipeAttrTreeNodeVm CreateLoadMoreSentinelNode(PipeAttrTreeNodeVm parentGroup, int loadedCount, int totalCount)
        {
            return new PipeAttrTreeNodeVm
            {
                IsLoadMoreSentinel = true,
                ParentGroup = parentGroup,
                GroupState = parentGroup.GroupState,
                Title = $"加载更多…（已显示 {loadedCount} / 共 {totalCount} 条）",
                IndicatorBrush = Brushes.Transparent,
                IndicatorVisibility = Visibility.Collapsed,
                NodeToolTip = "向下滚动或点击此处继续加载下一批管线（可在 Config.json 中修改 Ui.PipeAttributeTreePageSize 调整单批加载条数）。"
            };
        }

        public event PropertyChangedEventHandler PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    /// <summary>
    /// 右侧两列属性表行视图模型（支持单条与多选 &lt;多种&gt; 批量编辑 + 规范枚举下拉 + 四色视觉样式）。
    /// </summary>
    public sealed class PipeAttrFieldRowVm : INotifyPropertyChanged
    {
        public const string MultipleValuesPlaceholder = "<多种>";

        private readonly Action<string, string> _commitCallback;
        private string _editValue;

        public PipeAttributeFieldEntry Entry { get; private set; }
        public string Tag { get; private set; }
        public string DisplayName { get; private set; }
        public int OrderIndex { get; private set; }
        public string RawValue { get; private set; }
        public bool IsMultipleValues { get; private set; }
        public PipeAttributeFieldState State { get; private set; }
        public string SourceSummary { get; private set; }
        public string SourceHandle { get; private set; }
        public string PreviousValue { get; private set; }
        public bool IsManuallyEdited { get; private set; }
        public string OriginalAutoValue { get; private set; }
        public PipeAttributeFieldState OriginalAutoState { get; private set; }
        public bool CanResetToAuto { get; private set; }
        public bool IsSearchMatched { get; private set; }
        public IReadOnlyList<string> EnumSuggestions { get; private set; }

        private static readonly Brush DarkSearchHighlightBrush = CreateFrozenBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
        private static readonly Brush LightSearchHighlightBrush = CreateFrozenBrush(Color.FromRgb(0x00, 0x78, 0xD7));

        private static Brush CreateFrozenBrush(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        public Visibility SearchMatchIndicatorVisibility => IsSearchMatched ? Visibility.Visible : Visibility.Collapsed;
        public Thickness SearchHighlightBorderThickness => IsSearchMatched ? new Thickness(1.5) : new Thickness(0);
        public Brush SearchHighlightBorderBrush => IsSearchMatched
            ? (!string.Equals(CadThemes.CadThemeName(), "Light", StringComparison.OrdinalIgnoreCase)
                ? DarkSearchHighlightBrush
                : LightSearchHighlightBrush)
            : Brushes.Transparent;

        public bool HasEnumSuggestions => EnumSuggestions != null && EnumSuggestions.Count > 0;
        public Visibility ComboEditorVisibility => HasEnumSuggestions ? Visibility.Visible : Visibility.Collapsed;
        public Visibility TextEditorVisibility => HasEnumSuggestions ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>
        /// 可编辑下拉框进入编辑态时的初始文本（缺项为空便于直接输入，分类项显示“编号 - 中文名”）。
        /// </summary>
        public string EditDisplayText
        {
            get
            {
                if (IsMultipleValues)
                    return MultipleValuesPlaceholder;
                return PipeAttributeSchemaReader.FormatForUiDisplay(Tag, _editValue);
            }
        }

        public string DisplayValue
        {
            get
            {
                if (IsMultipleValues)
                    return MultipleValuesPlaceholder;
                if (string.IsNullOrEmpty(RawValue) && State == PipeAttributeFieldState.MissingOrConflict)
                    return "[待填写]";
                return PipeAttributeSchemaReader.FormatForUiDisplay(Tag, RawValue);
            }
        }

        public string EditValue
        {
            get => _editValue;
            set
            {
                string next = value ?? string.Empty;
                string normalizedNext = PipeAttributeSchemaReader.NormalizeToStoredCode(Tag, next);
                string normalizedCur = PipeAttributeSchemaReader.NormalizeToStoredCode(Tag, _editValue);
                if (string.Equals(normalizedCur, normalizedNext, StringComparison.Ordinal))
                    return;

                _editValue = normalizedNext;
                OnPropertyChanged();
                OnPropertyChanged(nameof(EditDisplayText));
                OnPropertyChanged(nameof(SelectedEnumOption));
                _commitCallback?.Invoke(Tag, normalizedNext);
            }
        }

        /// <summary>
        /// 下拉框当前选中项（与 AttrCellComboBoxStyle 绑定，单击选中 "编号 - 中文名" 即写入内部编号并触发提交）。
        /// </summary>
        public string SelectedEnumOption
        {
            get
            {
                if (IsMultipleValues || EnumSuggestions == null || string.IsNullOrEmpty(_editValue))
                    return null;
                string formatted = PipeAttributeSchemaReader.FormatForUiDisplay(Tag, _editValue);
                return EnumSuggestions.FirstOrDefault(opt =>
                    string.Equals(opt, formatted, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(opt, _editValue, StringComparison.OrdinalIgnoreCase));
            }
            set
            {
                if (value == null)
                    return;
                EditValue = value;
            }
        }

        public Brush AccentBrush => PipeAttributeVisualPalette.GetAccentBrush(State);
        public Brush CellBackgroundBrush => PipeAttributeVisualPalette.GetCellBackgroundBrush(State);
        public Brush ValueForegroundBrush => PipeAttributeVisualPalette.GetValueForegroundBrush(State);

        public FontStyle ValueFontStyle =>
            IsMultipleValues || (string.IsNullOrEmpty(RawValue) && State == PipeAttributeFieldState.MissingOrConflict)
                ? FontStyles.Italic
                : FontStyles.Normal;

        public string RowToolTipText
        {
            get
            {
                string stateLabel = PipeAttributeVisualPalette.GetStateDisplayName(State);
                string formattedCurrent = PipeAttributeSchemaReader.FormatForUiDisplay(Tag, RawValue);
                string formattedPrev = PipeAttributeSchemaReader.FormatForUiDisplay(Tag, PreviousValue);
                string valueText = IsMultipleValues ? MultipleValuesPlaceholder : (string.IsNullOrEmpty(formattedCurrent) ? "(空)" : formattedCurrent);
                string summary = !string.IsNullOrWhiteSpace(SourceSummary) ? SourceSummary : "无额外说明";
                string diffLine = !IsMultipleValues &&
                                  !string.IsNullOrWhiteSpace(PreviousValue) &&
                                  !string.Equals(PreviousValue, RawValue, StringComparison.OrdinalIgnoreCase)
                    ? $"\n上版原值：{formattedPrev} → 当前值：{valueText}"
                    : $"\n当前值：{valueText}";
                string autoOriginLine = string.Empty;
                if (!IsMultipleValues &&
                    IsManuallyEdited &&
                    OriginalAutoState == PipeAttributeFieldState.AutoMatched &&
                    !string.IsNullOrWhiteSpace(OriginalAutoValue))
                {
                    string formattedAuto = PipeAttributeSchemaReader.FormatForUiDisplay(Tag, OriginalAutoValue);
                    autoOriginLine = $"\n原自动识别值：{formattedAuto}";
                }
                string guide = State == PipeAttributeFieldState.MissingOrConflict
                    ? "单击单元格直接输入或下拉选择（焦点离开自动生效），或在核查视图关联文字标注"
                    : "单击单元格可修改或下拉选择（焦点离开自动生效）；右键可复制、恢复自动值或定位来源对象";
                return $"{DisplayName} · {stateLabel}{diffLine}{autoOriginLine}\n【来源说明】{summary}\n【操作指引】{guide}";
            }
        }

        public static PipeAttrFieldRowVm ForSingle(
            PipeAttributeFieldEntry entry,
            Action<string, string> commitCallback,
            bool isSearchMatched = false)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            string raw = PipeAttributeSchemaReader.NormalizeToStoredCode(entry.Tag, entry.Value);
            return new PipeAttrFieldRowVm(commitCallback)
            {
                Entry = entry,
                Tag = entry.Tag,
                DisplayName = entry.DisplayName,
                OrderIndex = entry.OrderIndex,
                RawValue = raw,
                _editValue = raw,
                IsMultipleValues = false,
                State = entry.State,
                SourceSummary = entry.SourceSummary,
                SourceHandle = entry.SourceHandle ?? string.Empty,
                PreviousValue = entry.PreviousValue ?? string.Empty,
                IsManuallyEdited = entry.IsManuallyEdited,
                OriginalAutoValue = entry.OriginalAutoValue ?? string.Empty,
                OriginalAutoState = entry.OriginalAutoState,
                CanResetToAuto = entry.IsManuallyEdited,
                IsSearchMatched = isSearchMatched,
                EnumSuggestions = PipeAttributeSchemaReader.GetFieldSuggestions(entry.Tag)
            };
        }

        public static PipeAttrFieldRowVm ForMulti(
            PipeAttributeFieldSchema schema,
            IReadOnlyList<PipeAttributeFieldEntry> entries,
            Action<string, string> commitCallback,
            bool isSearchMatched = false)
        {
            var distinctVals = entries
                .Select(e => PipeAttributeSchemaReader.NormalizeToStoredCode(schema.Tag, e.Value))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            bool isMultiple = distinctVals.Count > 1;
            string commonVal = isMultiple ? string.Empty : (distinctVals.FirstOrDefault() ?? string.Empty);

            // 聚合最高优先级状态：缺项 > 默认待补 > 自动识别 > 人工编辑 > 继承
            PipeAttributeFieldState aggState = PipeAttributeFieldState.Inherited;
            foreach (var e in entries)
            {
                if ((int)e.State > (int)aggState)
                    aggState = e.State;
            }

            string summary = isMultiple
                ? $"已选中 {entries.Count} 条管线，该字段存在 {distinctVals.Count} 个不同值；直接输入新值可一次性批量赋值"
                : $"已选中 {entries.Count} 条管线，该字段当前值一致；修改后将同步批量赋值";

            return new PipeAttrFieldRowVm(commitCallback)
            {
                Entry = entries[0],
                Tag = schema.Tag,
                DisplayName = schema.DisplayLabel,
                OrderIndex = schema.OrderIndex,
                RawValue = commonVal,
                _editValue = isMultiple ? MultipleValuesPlaceholder : commonVal,
                IsMultipleValues = isMultiple,
                State = aggState,
                SourceSummary = summary,
                SourceHandle = string.Empty,
                PreviousValue = string.Empty,
                CanResetToAuto = entries.Any(e => e.IsManuallyEdited),
                IsSearchMatched = isSearchMatched,
                EnumSuggestions = PipeAttributeSchemaReader.GetFieldSuggestions(schema.Tag)
            };
        }

        private PipeAttrFieldRowVm(Action<string, string> commitCallback)
        {
            _commitCallback = commitCallback;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    /// <summary>
    /// 右侧属性表双模式复制工具（支持仅复制属性值与制表符分隔整行复制）。
    /// </summary>
    public static class PipeAttributeCopyHelper
    {
        public static string FormatValues(IEnumerable<PipeAttrFieldRowVm> rows)
        {
            if (rows == null)
                return string.Empty;

            return string.Join(Environment.NewLine, rows.Where(r => r != null).Select(FormatCopyValue));
        }

        public static string FormatRows(IEnumerable<PipeAttrFieldRowVm> rows)
        {
            if (rows == null)
                return string.Empty;

            return string.Join(Environment.NewLine, rows.Where(r => r != null).Select(r =>
                $"{r.DisplayName}\t{FormatCopyValue(r)}"));
        }

        private static string FormatCopyValue(PipeAttrFieldRowVm r)
        {
            if (r.IsMultipleValues)
                return PipeAttrFieldRowVm.MultipleValuesPlaceholder;
            return PipeAttributeSchemaReader.FormatForUiDisplay(r.Tag, r.RawValue);
        }

        public static void TryCopyToClipboard(string text)
        {
            if (text == null)
                return;

            try
            {
                Clipboard.SetText(text);
            }
            catch
            {
                // 剪贴板被其他进程短暂占用时静默忽略，防止 UI 崩溃
            }
        }
    }

    /// <summary>
    /// 管线属性五色视觉画刷表（深浅主题高对比度自适应，与 CAD 图纸 ACI 8/3/2/30/1 语义同源）。
    /// </summary>
    public static class PipeAttributeVisualPalette
    {
        public static readonly SolidColorBrush InheritedAccentBrush = FreezeBrush(Color.FromRgb(0x9A, 0xA2, 0xAC));
        public static readonly SolidColorBrush ManuallyEditedAccentBrush = FreezeBrush(Color.FromRgb(0x3F, 0xB9, 0x50));
        public static readonly SolidColorBrush AutoMatchedAccentBrush = FreezeBrush(Color.FromRgb(0xF2, 0xD0, 0x24));
        public static readonly SolidColorBrush DefaultPendingAccentBrush = FreezeBrush(Color.FromRgb(0xF0, 0x7C, 0x28));
        public static readonly SolidColorBrush MissingAccentBrush = FreezeBrush(Color.FromRgb(0xF1, 0x4C, 0x4C));

        private static readonly SolidColorBrush InheritedBgBrush = FreezeBrush(Color.FromArgb(0x00, 0x00, 0x00, 0x00));
        private static readonly SolidColorBrush ManuallyEditedBgBrush = FreezeBrush(Color.FromArgb(0x2A, 0x3F, 0xB9, 0x50));
        private static readonly SolidColorBrush AutoMatchedBgBrush = FreezeBrush(Color.FromArgb(0x2C, 0xF2, 0xD0, 0x24));
        private static readonly SolidColorBrush DefaultPendingBgBrush = FreezeBrush(Color.FromArgb(0x2A, 0xF0, 0x7C, 0x28));
        private static readonly SolidColorBrush MissingBgBrush = FreezeBrush(Color.FromArgb(0x30, 0xF1, 0x4C, 0x4C));

        private static readonly SolidColorBrush InheritedFgDark = FreezeBrush(Color.FromRgb(0xC8, 0xCE, 0xD4));
        private static readonly SolidColorBrush InheritedFgLight = FreezeBrush(Color.FromRgb(0x55, 0x5A, 0x60));
        private static readonly SolidColorBrush NormalFgDark = FreezeBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
        private static readonly SolidColorBrush NormalFgLight = FreezeBrush(Color.FromRgb(0x18, 0x18, 0x18));
        private static readonly SolidColorBrush MissingFgDark = FreezeBrush(Color.FromRgb(0xFF, 0x8F, 0x8F));
        private static readonly SolidColorBrush MissingFgLight = FreezeBrush(Color.FromRgb(0xC6, 0x28, 0x28));

        public static Brush GetAccentBrush(PipeAttributeFieldState state)
        {
            switch (state)
            {
                case PipeAttributeFieldState.ManuallyEdited: return ManuallyEditedAccentBrush;
                case PipeAttributeFieldState.AutoMatched: return AutoMatchedAccentBrush;
                case PipeAttributeFieldState.DefaultPending: return DefaultPendingAccentBrush;
                case PipeAttributeFieldState.MissingOrConflict: return MissingAccentBrush;
                default: return InheritedAccentBrush;
            }
        }

        public static Brush GetCellBackgroundBrush(PipeAttributeFieldState state)
        {
            switch (state)
            {
                case PipeAttributeFieldState.ManuallyEdited: return ManuallyEditedBgBrush;
                case PipeAttributeFieldState.AutoMatched: return AutoMatchedBgBrush;
                case PipeAttributeFieldState.DefaultPending: return DefaultPendingBgBrush;
                case PipeAttributeFieldState.MissingOrConflict: return MissingBgBrush;
                default: return InheritedBgBrush;
            }
        }

        public static Brush GetValueForegroundBrush(PipeAttributeFieldState state)
        {
            bool isDark = !string.Equals(CadThemes.CadThemeName(), "Light", StringComparison.OrdinalIgnoreCase);
            switch (state)
            {
                case PipeAttributeFieldState.Inherited:
                    return isDark ? InheritedFgDark : InheritedFgLight;
                case PipeAttributeFieldState.MissingOrConflict:
                    return isDark ? MissingFgDark : MissingFgLight;
                default:
                    return isDark ? NormalFgDark : NormalFgLight;
            }
        }

        public static string GetStateDisplayName(PipeAttributeFieldState state)
        {
            switch (state)
            {
                case PipeAttributeFieldState.ManuallyEdited: return "人工编辑";
                case PipeAttributeFieldState.AutoMatched: return "自动识别待核查";
                case PipeAttributeFieldState.DefaultPending: return "默认占位待补全";
                case PipeAttributeFieldState.MissingOrConflict: return "无法自动匹配/缺项";
                default: return "继承上版数据";
            }
        }

        private static SolidColorBrush FreezeBrush(Color color)
        {
            var b = new SolidColorBrush(color);
            b.Freeze();
            return b;
        }
    }
}
