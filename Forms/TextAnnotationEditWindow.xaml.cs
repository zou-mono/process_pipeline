using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using process_pipeline.Geometry;
using process_pipeline.Themes;

namespace process_pipeline.Forms
{
    public enum TextAnnotationPreviewKind
    {
        Compliant,
        Irregular,
        Invalid
    }

    /// <summary>
    /// 轻量级规划文字标注编辑弹窗（AutoCAD 2019 原生明暗双主题适配）。
    /// 支持实时调用 <see cref="PipeLabelParser.Parse"/> 预览管径/坡度/管长与规范性判定。
    /// </summary>
    public partial class TextAnnotationEditWindow : Window, INotifyPropertyChanged
    {
        private static readonly Brush CompliantBrush = CreateFrozenBrush(46, 158, 91);
        private static readonly Brush IrregularBrush = CreateFrozenBrush(230, 138, 0);
        private static readonly Brush InvalidBrush = CreateFrozenBrush(217, 83, 79);

        private string _editedText;
        private string _previewStatusText;
        private TextAnnotationPreviewKind _previewKind;
        private Brush _previewIndicatorBrush = CompliantBrush;

        public event PropertyChangedEventHandler PropertyChanged;

        public string TargetHandle { get; }
        public string TargetLayer { get; }
        public string AssociatedPipeHandle { get; }
        public string OriginalText { get; }

        public string TargetMetaText { get; }

        public string EditedText
        {
            get => _editedText;
            set
            {
                string next = value ?? string.Empty;
                if (string.Equals(_editedText, next, StringComparison.Ordinal))
                    return;

                _editedText = next;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanConfirm));
                UpdateLivePreview();
            }
        }

        public bool CanConfirm => !string.IsNullOrWhiteSpace(_editedText);

        public string PreviewStatusText
        {
            get => _previewStatusText;
            private set
            {
                if (string.Equals(_previewStatusText, value, StringComparison.Ordinal))
                    return;
                _previewStatusText = value;
                OnPropertyChanged();
            }
        }

        public TextAnnotationPreviewKind PreviewKind
        {
            get => _previewKind;
            private set
            {
                if (_previewKind == value)
                    return;
                _previewKind = value;
                OnPropertyChanged();
            }
        }

        public Brush PreviewIndicatorBrush
        {
            get => _previewIndicatorBrush;
            private set
            {
                if (ReferenceEquals(_previewIndicatorBrush, value))
                    return;
                _previewIndicatorBrush = value;
                OnPropertyChanged();
            }
        }

        public TextAnnotationEditWindow(
            string targetHandle,
            string targetLayer,
            string initialText,
            string associatedPipeHandle = null)
        {
            InitializeComponent();

            TargetHandle = targetHandle ?? string.Empty;
            TargetLayer = targetLayer ?? string.Empty;
            AssociatedPipeHandle = associatedPipeHandle ?? string.Empty;
            OriginalText = initialText ?? string.Empty;

            var metaParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(TargetHandle))
                metaParts.Add($"标注 ID：[{TargetHandle}]");
            if (!string.IsNullOrWhiteSpace(TargetLayer))
                metaParts.Add($"图层：{TargetLayer}");
            if (!string.IsNullOrWhiteSpace(AssociatedPipeHandle))
                metaParts.Add($"关联管线：[{AssociatedPipeHandle}]");
            TargetMetaText = string.Join("  ·  ", metaParts);

            _editedText = OriginalText;
            UpdateLivePreview();
            DataContext = this;
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            CadThemes.ApplyCadTheme(this);
            if (txtAnnotation != null)
            {
                txtAnnotation.Focus();
                txtAnnotation.SelectAll();
            }
        }

        private void ConfirmButton_Click(object sender, RoutedEventArgs e)
        {
            if (!CanConfirm)
                return;

            try
            {
                DialogResult = true;
            }
            catch
            {
                // 非模态调用场景安全忽略
            }
            Close();
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                DialogResult = false;
            }
            catch
            {
                // 非模态调用场景安全忽略
            }
            Close();
        }

        private void UpdateLivePreview()
        {
            if (string.IsNullOrWhiteSpace(_editedText))
            {
                PreviewKind = TextAnnotationPreviewKind.Invalid;
                PreviewIndicatorBrush = InvalidBrush;
                PreviewStatusText = "标注文字不能为空，请输入有效的管线规格标注";
                return;
            }

            PipeLabelParseResult parsed = PipeLabelParser.Parse(_editedText);
            if (parsed == null || !parsed.IsSuccess || !parsed.Diameter.HasValue)
            {
                PreviewKind = TextAnnotationPreviewKind.Invalid;
                PreviewIndicatorBrush = InvalidBrush;
                PreviewStatusText = "未识别到有效管径/渠箱规格（保存后对应管线可能变为缺标待核查）";
                return;
            }

            string specDesc = BuildSpecDescription(parsed);
            if (parsed.HasIrregularFormat)
            {
                PreviewKind = TextAnnotationPreviewKind.Irregular;
                PreviewIndicatorBrush = IrregularBrush;
                PreviewStatusText = $"不规范标注：{parsed.IrregularReason}（仍可保存，但将继续保留在待核查列表）";
                return;
            }

            PreviewKind = TextAnnotationPreviewKind.Compliant;
            PreviewIndicatorBrush = CompliantBrush;
            PreviewStatusText = $"规范标注 · {specDesc}（保存后将自动重新核查并同步属性面板）";
        }

        private static string BuildSpecDescription(PipeLabelParseResult parsed)
        {
            var parts = new List<string>();
            if (parsed.Height.HasValue && parsed.Height.Value > 0)
            {
                parts.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "渠箱 {0:0.##}×{1:0.##}mm",
                    parsed.Diameter.Value,
                    parsed.Height.Value));
            }
            else
            {
                string prefix = string.IsNullOrWhiteSpace(parsed.Prefix) ? "d" : parsed.Prefix;
                parts.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "圆管 {0}{1:0.##}mm",
                    prefix,
                    parsed.Diameter.Value));
            }

            if (parsed.Slope.HasValue)
            {
                parts.Add(string.Format(CultureInfo.InvariantCulture, "坡度 i={0:0.###}", parsed.Slope.Value));
            }

            if (parsed.Length.HasValue)
            {
                parts.Add(string.Format(CultureInfo.InvariantCulture, "管长 L={0:0.##}m", parsed.Length.Value));
            }

            return string.Join("，", parts);
        }

        private static Brush CreateFrozenBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private void OnPropertyChanged([CallerMemberName] string propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
