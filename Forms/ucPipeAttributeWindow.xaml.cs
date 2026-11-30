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
using Autodesk.AutoCAD.DatabaseServices;
using process_pipeline.Core;
using process_pipeline.Core.AttributeEditor;
using process_pipeline.Models;
using process_pipeline.Themes;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;
using Visibility = System.Windows.Visibility;

namespace process_pipeline.Forms
{
    /// <summary>
    /// ArcGIS Identify 风格侧边管线属性编辑面板（Stage 12 里程碑 12.1 UI 框架与基础展示）。
    /// </summary>
    public partial class ucPipeAttributeWindow : UserControl
    {
        private readonly PipeAttributeWindowViewModel _vm = new PipeAttributeWindowViewModel();

        public PipeAttributeWindowViewModel ViewModel => _vm;

        public ucPipeAttributeWindow()
        {
            InitializeComponent();
            CadThemes.ApplyCadTheme(this);
            DataContext = _vm;
        }

        public void LoadFromDatabase(Database db, Database explicitTemplateDb = null, string explicitTemplateDwgPath = null)
        {
            _vm.LoadFromDatabase(db, explicitTemplateDb, explicitTemplateDwgPath);
        }

        public void LoadSnapshot(PipeAttributeSnapshot snapshot)
        {
            _vm.LoadSnapshot(snapshot);
        }

        private void TreeView_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
        {
            _vm.OnTreeSelectionChanged(e.NewValue as PipeAttrTreeNodeVm);
        }
    }

    /// <summary>
    /// 管线属性编辑面板视图模型（承载顶部图层筛选、关键字检索、左侧三态树与右侧原序两列属性表）。
    /// </summary>
    public sealed class PipeAttributeWindowViewModel : INotifyPropertyChanged
    {
        public const string AllLayersOption = "全部图层";

        private Database _activeDatabase;
        private PipeAttributeSnapshot _snapshot;
        private string _selectedLayerFilter = AllLayersOption;
        private string _searchKeyword = string.Empty;
        private PipeAttrTreeNodeVm _selectedTreeNode;
        private string _pipeListHeaderText = "管线列表 (0)";
        private string _statusSummaryText = "暂未加载管线数据";
        private string _emptyDetailHintText = "请点击左侧管线编号查看属性";
        private Visibility _emptyDetailHintVisibility = Visibility.Visible;

        public ObservableCollection<string> LayerFilterOptions { get; } = new ObservableCollection<string> { AllLayersOption };
        public ObservableCollection<PipeAttrTreeNodeVm> TreeNodes { get; } = new ObservableCollection<PipeAttrTreeNodeVm>();
        public ObservableCollection<PipeAttrFieldRowVm> CurrentAttributeRows { get; } = new ObservableCollection<PipeAttrFieldRowVm>();

        public ICommand RefreshCommand { get; }
        public ICommand ClearSearchCommand { get; }

        public PipeAttributeWindowViewModel()
        {
            RefreshCommand = new RelayCommand(_ => RefreshCurrentDatabase());
            ClearSearchCommand = new RelayCommand(_ => SearchKeyword = string.Empty);
            RebuildEmptyPlaceholderTree();
        }

        public string SelectedLayerFilter
        {
            get => _selectedLayerFilter;
            set
            {
                string next = string.IsNullOrWhiteSpace(value) ? AllLayersOption : value;
                if (SetField(ref _selectedLayerFilter, next))
                {
                    RebuildFilteredTree();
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
                    OnPropertyChanged(nameof(SearchPlaceholderVisibility));
                    OnPropertyChanged(nameof(ClearSearchVisibility));
                    RebuildFilteredTree();
                }
            }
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

        public void LoadFromDatabase(Database db, Database explicitTemplateDb = null, string explicitTemplateDwgPath = null)
        {
            _activeDatabase = db;
            if (db == null)
            {
                LoadSnapshot(new PipeAttributeSnapshot());
                return;
            }

            var snapshot = PipeAttributeBasicLoader.LoadSnapshot(db, explicitTemplateDb, explicitTemplateDwgPath);
            LoadSnapshot(snapshot);
        }

        public void RefreshCurrentDatabase()
        {
            Database targetDb = _activeDatabase ?? AcadApp.DocumentManager?.MdiActiveDocument?.Database;
            if (targetDb == null)
            {
                StatusSummaryText = "当前无活动图纸，无法刷新属性台账";
                return;
            }

            LoadFromDatabase(targetDb);
        }

        public void LoadSnapshot(PipeAttributeSnapshot snapshot)
        {
            _snapshot = snapshot ?? new PipeAttributeSnapshot();

            string prevLayer = _selectedLayerFilter;
            LayerFilterOptions.Clear();
            LayerFilterOptions.Add(AllLayersOption);
            if (_snapshot.AvailableLayers != null)
            {
                foreach (string layer in _snapshot.AvailableLayers)
                {
                    if (!string.IsNullOrWhiteSpace(layer))
                    {
                        LayerFilterOptions.Add(layer);
                    }
                }
            }

            if (LayerFilterOptions.Contains(prevLayer))
            {
                _selectedLayerFilter = prevLayer;
            }
            else
            {
                _selectedLayerFilter = AllLayersOption;
            }
            OnPropertyChanged(nameof(SelectedLayerFilter));

            RebuildFilteredTree();
        }

        public void OnTreeSelectionChanged(PipeAttrTreeNodeVm node)
        {
            SelectedTreeNode = node;
            CurrentAttributeRows.Clear();

            if (node == null)
            {
                EmptyDetailHintText = "请点击左侧管线编号查看属性";
                EmptyDetailHintVisibility = Visibility.Visible;
                return;
            }

            if (node.IsGroupHeader)
            {
                EmptyDetailHintText = node.Children.Count == 0
                    ? $"【{node.Title}】当前无管线记录"
                    : $"【{node.Title}】共 {node.Children.Count} 条管线\n请展开并点击具体管线编号查看全部 19 项属性";
                EmptyDetailHintVisibility = Visibility.Visible;
                return;
            }

            if (node.Record?.Fields == null || node.Record.Fields.Count == 0)
            {
                EmptyDetailHintText = $"管线 [{node.Record?.PipeHandle}] 暂无可展示字段";
                EmptyDetailHintVisibility = Visibility.Visible;
                return;
            }

            foreach (var field in node.Record.Fields.OrderBy(f => f.OrderIndex))
            {
                CurrentAttributeRows.Add(new PipeAttrFieldRowVm(field));
            }
            EmptyDetailHintVisibility = Visibility.Collapsed;
        }

        private void RebuildFilteredTree()
        {
            string prevSelectedHandle = _selectedTreeNode?.Record?.PipeHandle;

            TreeNodes.Clear();
            CurrentAttributeRows.Clear();

            var allRecords = _snapshot?.Records ?? new List<PipeAttributeRecord>();
            var filtered = allRecords.Where(MatchesFilter).ToList();

            var pendingCheckNode = PipeAttrTreeNodeVm.CreateGroupNode("待核查", PipeAttributeGroupState.PendingCheck);
            var pendingUpdateNode = PipeAttrTreeNodeVm.CreateGroupNode("待更新", PipeAttributeGroupState.PendingUpdate);
            var updatedNode = PipeAttrTreeNodeVm.CreateGroupNode("已更新", PipeAttributeGroupState.Updated);

            PipeAttrTreeNodeVm nodeToSelect = null;

            foreach (var rec in filtered)
            {
                var leaf = PipeAttrTreeNodeVm.CreatePipeNode(rec);
                switch (rec.GroupState)
                {
                    case PipeAttributeGroupState.PendingCheck:
                        pendingCheckNode.Children.Add(leaf);
                        break;
                    case PipeAttributeGroupState.PendingUpdate:
                        pendingUpdateNode.Children.Add(leaf);
                        break;
                    case PipeAttributeGroupState.Updated:
                        updatedNode.Children.Add(leaf);
                        break;
                }

                if (!string.IsNullOrEmpty(prevSelectedHandle) &&
                    string.Equals(rec.PipeHandle, prevSelectedHandle, StringComparison.OrdinalIgnoreCase))
                {
                    nodeToSelect = leaf;
                }
            }

            pendingCheckNode.UpdateCount();
            pendingUpdateNode.UpdateCount();
            updatedNode.UpdateCount();

            pendingCheckNode.IsExpanded = pendingCheckNode.Children.Count > 0;
            pendingUpdateNode.IsExpanded = pendingUpdateNode.Children.Count > 0;
            updatedNode.IsExpanded = updatedNode.Children.Count > 0 && pendingCheckNode.Children.Count == 0 && pendingUpdateNode.Children.Count == 0;

            TreeNodes.Add(pendingCheckNode);
            TreeNodes.Add(pendingUpdateNode);
            TreeNodes.Add(updatedNode);

            // 若未恢复原选中句柄，自动默认选中第一条可用管线以便立即可见右侧 19 项属性
            if (nodeToSelect == null)
            {
                nodeToSelect = pendingCheckNode.Children.FirstOrDefault()
                    ?? pendingUpdateNode.Children.FirstOrDefault()
                    ?? updatedNode.Children.FirstOrDefault();
            }

            int total = allRecords.Count;
            int shown = filtered.Count;
            PipeListHeaderText = shown == total
                ? $"管线列表 ({total})"
                : $"管线列表 ({shown}/{total})";

            StatusSummaryText = shown == 0
                ? (total == 0 ? "当前图纸未检测到目标管线" : $"筛选结果 0 / 共 {total} 条")
                : $"共{shown}条：待核查{pendingCheckNode.Children.Count} · 待更新{pendingUpdateNode.Children.Count} · 已更新{updatedNode.Children.Count}";

            if (nodeToSelect != null)
            {
                nodeToSelect.IsSelected = true;
                OnTreeSelectionChanged(nodeToSelect);
            }
            else
            {
                SelectedTreeNode = null;
                EmptyDetailHintText = total == 0
                    ? "当前图纸未检测到有效管线\n请确认已打开包含目标管线图层的图纸"
                    : "当前筛选条件下无匹配管线";
                EmptyDetailHintVisibility = Visibility.Visible;
            }
        }

        private void RebuildEmptyPlaceholderTree()
        {
            TreeNodes.Clear();
            TreeNodes.Add(PipeAttrTreeNodeVm.CreateGroupNode("待核查", PipeAttributeGroupState.PendingCheck));
            TreeNodes.Add(PipeAttrTreeNodeVm.CreateGroupNode("待更新", PipeAttributeGroupState.PendingUpdate));
            TreeNodes.Add(PipeAttrTreeNodeVm.CreateGroupNode("已更新", PipeAttributeGroupState.Updated));
            foreach (var n in TreeNodes)
            {
                n.UpdateCount();
            }
        }

        private bool MatchesFilter(PipeAttributeRecord rec)
        {
            if (rec == null)
                return false;

            if (!string.IsNullOrWhiteSpace(_selectedLayerFilter) &&
                !string.Equals(_selectedLayerFilter, AllLayersOption, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(rec.LayerName, _selectedLayerFilter, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            if (!string.IsNullOrWhiteSpace(_searchKeyword))
            {
                string kw = _searchKeyword.Trim();
                bool match =
                    (rec.PipeHandle != null && rec.PipeHandle.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (rec.LayerName != null && rec.LayerName.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (rec.BlockHandle != null && rec.BlockHandle.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (rec.SummarySuffix != null && rec.SummarySuffix.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0);

                if (!match && rec.Fields != null)
                {
                    match = rec.Fields.Any(f =>
                        (f.Value != null && f.Value.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) ||
                        (f.Tag != null && f.Tag.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0));
                }

                if (!match)
                    return false;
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
    /// 左侧 TreeView 节点视图模型（一级状态分组节点 / 二级具体管线句柄节点）。
    /// </summary>
    public sealed class PipeAttrTreeNodeVm : INotifyPropertyChanged
    {
        private bool _isExpanded;
        private bool _isSelected;
        private string _countText = string.Empty;

        public bool IsGroupHeader { get; private set; }
        public PipeAttributeGroupState GroupState { get; private set; }
        public PipeAttributeRecord Record { get; private set; }
        public string Title { get; private set; }
        public Brush IndicatorBrush { get; private set; }
        public Visibility IndicatorVisibility { get; private set; }
        public string NodeToolTip { get; private set; }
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

        public void UpdateCount()
        {
            if (IsGroupHeader)
            {
                CountText = $"({Children.Count})";
            }
        }

        public static PipeAttrTreeNodeVm CreateGroupNode(string title, PipeAttributeGroupState state)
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

            return new PipeAttrTreeNodeVm
            {
                IsGroupHeader = true,
                GroupState = state,
                Title = title,
                IndicatorBrush = brush,
                IndicatorVisibility = Visibility.Visible,
                NodeToolTip = tip
            };
        }

        public static PipeAttrTreeNodeVm CreatePipeNode(PipeAttributeRecord record)
        {
            string blockDesc = record.HasBoundBlock ? $"已绑定 ws 块 [{record.BlockHandle}]" : "尚未生成 ws 属性块";
            return new PipeAttrTreeNodeVm
            {
                IsGroupHeader = false,
                GroupState = record.GroupState,
                Record = record,
                Title = record.TreeNodeDisplayText,
                IndicatorBrush = Brushes.Transparent,
                IndicatorVisibility = Visibility.Collapsed,
                NodeToolTip = $"管线 [{record.PipeHandle}] · {record.LayerName}\n长度：{record.GeometryLengthMeters:0.00} m\n块状态：{blockDesc}"
            };
        }

        public event PropertyChangedEventHandler PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    /// <summary>
    /// 右侧两列属性表行视图模型（属性名 | 属性值 + 四色来源视觉样式）。
    /// </summary>
    public sealed class PipeAttrFieldRowVm
    {
        public PipeAttributeFieldEntry Entry { get; }
        public string Tag => Entry.Tag;
        public string DisplayName => Entry.DisplayName;
        public string RawValue => Entry.Value ?? string.Empty;
        public PipeAttributeFieldState State => Entry.State;

        public string DisplayValue =>
            string.IsNullOrEmpty(RawValue) && State == PipeAttributeFieldState.MissingOrConflict
                ? "[待填写]"
                : RawValue;

        public Brush AccentBrush => PipeAttributeVisualPalette.GetAccentBrush(State);
        public Brush CellBackgroundBrush => PipeAttributeVisualPalette.GetCellBackgroundBrush(State);
        public Brush ValueForegroundBrush => PipeAttributeVisualPalette.GetValueForegroundBrush(State);
        public FontStyle ValueFontStyle =>
            string.IsNullOrEmpty(RawValue) && State == PipeAttributeFieldState.MissingOrConflict
                ? FontStyles.Italic
                : FontStyles.Normal;

        public string RowToolTipText
        {
            get
            {
                string stateLabel = PipeAttributeVisualPalette.GetStateDisplayName(State);
                string valueText = string.IsNullOrEmpty(RawValue) ? "(空)" : RawValue;
                string summary = !string.IsNullOrWhiteSpace(Entry.SourceSummary) ? Entry.SourceSummary : "无额外说明";
                return $"{DisplayName} · {stateLabel}\n当前值：{valueText}\n【来源说明】{summary}";
            }
        }

        public PipeAttrFieldRowVm(PipeAttributeFieldEntry entry)
        {
            Entry = entry ?? throw new ArgumentNullException(nameof(entry));
        }
    }

    /// <summary>
    /// 管线属性四色视觉画刷表（深浅主题高对比度自适应，与 CAD 图纸 ACI 8/3/40/1 语义同源）。
    /// </summary>
    public static class PipeAttributeVisualPalette
    {
        public static readonly SolidColorBrush InheritedAccentBrush = FreezeBrush(Color.FromRgb(0x9A, 0xA2, 0xAC));
        public static readonly SolidColorBrush AutoMatchedAccentBrush = FreezeBrush(Color.FromRgb(0x3C, 0xC9, 0x78));
        public static readonly SolidColorBrush DefaultPendingAccentBrush = FreezeBrush(Color.FromRgb(0xE5, 0x99, 0x33));
        public static readonly SolidColorBrush MissingAccentBrush = FreezeBrush(Color.FromRgb(0xF1, 0x4C, 0x4C));

        private static readonly SolidColorBrush InheritedBgBrush = FreezeBrush(Color.FromArgb(0x00, 0x00, 0x00, 0x00));
        private static readonly SolidColorBrush AutoMatchedBgBrush = FreezeBrush(Color.FromArgb(0x28, 0x3C, 0xC9, 0x78));
        private static readonly SolidColorBrush DefaultPendingBgBrush = FreezeBrush(Color.FromArgb(0x28, 0xE5, 0x99, 0x33));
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
                case PipeAttributeFieldState.AutoMatched: return "自动匹配待核查";
                case PipeAttributeFieldState.DefaultPending: return "默认占位待补全";
                case PipeAttributeFieldState.MissingOrConflict: return "无法自动匹配/缺项";
                default: return "直接继承无修改";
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
