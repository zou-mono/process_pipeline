using System;
using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace process_pipeline.Forms.Controls
{
    /// <summary>
    /// 通用 AutoCAD 2019 风格带最近历史下拉记录的搜索输入框控件（供属性编辑面板与主核查窗口复用）。
    /// 支持内置 150ms 输入防抖、回车/清空/选历史即时生效，以及最近 10 条纯内存搜索历史下拉复用。
    /// </summary>
    public partial class SearchHistoryBox : UserControl
    {
        public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
            nameof(Text),
            typeof(string),
            typeof(SearchHistoryBox),
            new FrameworkPropertyMetadata(
                string.Empty,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                OnTextPropertyChanged));

        public static readonly DependencyProperty PlaceholderTextProperty = DependencyProperty.Register(
            nameof(PlaceholderText),
            typeof(string),
            typeof(SearchHistoryBox),
            new PropertyMetadata("搜索..."));

        public static readonly DependencyProperty HistoryItemsProperty = DependencyProperty.Register(
            nameof(HistoryItems),
            typeof(IEnumerable),
            typeof(SearchHistoryBox),
            new PropertyMetadata(null));

        public static readonly DependencyProperty CommitCommandProperty = DependencyProperty.Register(
            nameof(CommitCommand),
            typeof(ICommand),
            typeof(SearchHistoryBox),
            new PropertyMetadata(null));

        public static readonly DependencyProperty ClearCommandProperty = DependencyProperty.Register(
            nameof(ClearCommand),
            typeof(ICommand),
            typeof(SearchHistoryBox),
            new PropertyMetadata(null));

        public string Text
        {
            get => (string)GetValue(TextProperty);
            set => SetValue(TextProperty, value);
        }

        public string PlaceholderText
        {
            get => (string)GetValue(PlaceholderTextProperty);
            set => SetValue(PlaceholderTextProperty, value);
        }

        public IEnumerable HistoryItems
        {
            get => (IEnumerable)GetValue(HistoryItemsProperty);
            set => SetValue(HistoryItemsProperty, value);
        }

        public ICommand CommitCommand
        {
            get => (ICommand)GetValue(CommitCommandProperty);
            set => SetValue(CommitCommandProperty, value);
        }

        public ICommand ClearCommand
        {
            get => (ICommand)GetValue(ClearCommandProperty);
            set => SetValue(ClearCommandProperty, value);
        }

        public SearchHistoryBox()
        {
            InitializeComponent();
            UpdateEmptyDecorations();
        }

        private static void OnTextPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SearchHistoryBox box)
            {
                box.UpdateEmptyDecorations();
            }
        }

        private void UpdateEmptyDecorations()
        {
            string current = PART_TextBox != null ? PART_TextBox.Text : Text;
            bool isEmpty = string.IsNullOrEmpty(current);
            if (PART_Placeholder != null)
            {
                PART_Placeholder.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
            }
            if (PART_ClearButton != null)
            {
                PART_ClearButton.Visibility = isEmpty ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        private void PART_TextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateEmptyDecorations();
        }

        private void PART_TextBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                FlushTextImmediately(PART_TextBox.Text);
                InvokeCommitCommand(PART_TextBox.Text);
                PART_HistoryPopup.IsOpen = false;
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                if (PART_HistoryPopup.IsOpen)
                {
                    PART_HistoryPopup.IsOpen = false;
                }
                else if (!string.IsNullOrEmpty(PART_TextBox.Text))
                {
                    ClearSearchText();
                }
                e.Handled = true;
            }
            else if (e.Key == Key.Down && !PART_HistoryPopup.IsOpen && HasAnyHistoryItem())
            {
                PART_HistoryPopup.IsOpen = true;
                e.Handled = true;
            }
        }

        private void PART_TextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (PART_HistoryPopup.IsOpen)
                return;

            string current = PART_TextBox.Text;
            if (!string.IsNullOrWhiteSpace(current))
            {
                FlushTextImmediately(current);
                InvokeCommitCommand(current);
            }
        }

        private void PART_ClearButton_Click(object sender, RoutedEventArgs e)
        {
            ClearSearchText();
            PART_TextBox.Focus();
        }

        private void ClearSearchText()
        {
            PART_HistoryPopup.IsOpen = false;
            PART_TextBox.Text = string.Empty;
            FlushTextImmediately(string.Empty);
            if (ClearCommand != null && ClearCommand.CanExecute(null))
            {
                ClearCommand.Execute(null);
            }
            UpdateEmptyDecorations();
        }

        private void PART_HistoryPopup_Opened(object sender, EventArgs e)
        {
            bool hasItems = HasAnyHistoryItem();
            PART_HistoryList.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
            PART_EmptyHistoryText.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
            PART_HistoryList.SelectedIndex = -1;
        }

        private void PART_HistoryList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            var dep = e.OriginalSource as DependencyObject;
            while (dep != null && !(dep is ListBoxItem))
            {
                dep = VisualTreeHelper.GetParent(dep);
            }

            if (dep is ListBoxItem item && item.DataContext is string chosen && !string.IsNullOrWhiteSpace(chosen))
            {
                PART_HistoryPopup.IsOpen = false;
                PART_TextBox.Text = chosen;
                PART_TextBox.CaretIndex = chosen.Length;
                FlushTextImmediately(chosen);
                InvokeCommitCommand(chosen);
                UpdateEmptyDecorations();
                e.Handled = true;
            }
        }

        private void FlushTextImmediately(string value)
        {
            string next = value ?? string.Empty;
            var bindingExpr = PART_TextBox.GetBindingExpression(TextBox.TextProperty);
            if (bindingExpr != null)
            {
                bindingExpr.UpdateSource();
            }
            if (!string.Equals(Text, next, StringComparison.Ordinal))
            {
                Text = next;
            }
        }

        private void InvokeCommitCommand(string value)
        {
            string trimmed = (value ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed))
                return;

            if (CommitCommand != null && CommitCommand.CanExecute(trimmed))
            {
                CommitCommand.Execute(trimmed);
            }
        }

        private bool HasAnyHistoryItem()
        {
            if (HistoryItems == null)
                return false;

            foreach (object _ in HistoryItems)
            {
                return true;
            }
            return false;
        }
    }
}
