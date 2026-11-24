using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using process_pipeline.Geometry;

namespace process_pipeline.Core.Maintenance
{
    /// <summary>
    /// 管径数值大小比较结果枚举。
    /// </summary>
    public enum DiameterCompareOutcome
    {
        /// <summary>
        /// 存在缺失、非圆管、组合规格或单位不明，无法做数值大小比较（对应错误码 E001）。
        /// </summary>
        Uncomparable = 0,

        /// <summary>
        /// 在容差范围内相等（d1 == d2）。
        /// </summary>
        Equal = 1,

        /// <summary>
        /// 左值大于右值（d1 &gt; d2）。
        /// </summary>
        Greater = 2,

        /// <summary>
        /// 左值小于右值（d1 &lt; d2）。
        /// </summary>
        Less = 3
    }

    /// <summary>
    /// 单根管线的管径标准化解析结果（Stage 8 Commit 8.2，覆盖 P1-01 &amp; E001 / T11）。
    /// </summary>
    public class DiameterNormalizationResult
    {
        /// <summary>
        /// 是否为可直接参与数值大小比较的合法单一圆形管径（毫米）。
        /// </summary>
        public bool IsComparableCircular { get; set; }

        /// <summary>
        /// 标准化后的单一圆形管径数值（毫米，如 400、500、700；不可比时为 null）。
        /// </summary>
        public double? WidthMm { get; set; }

        /// <summary>
        /// 原始输入的断面宽度数值（如渠箱宽度，供参考展示）。
        /// </summary>
        public double? RawWidth { get; set; }

        /// <summary>
        /// 原始输入的断面高度数值（圆管为 0，矩形渠箱 &gt; 0）。
        /// </summary>
        public double? RawHeight { get; set; }

        /// <summary>
        /// 原始规格文本描述。
        /// </summary>
        public string RawText { get; set; } = string.Empty;

        /// <summary>
        /// 当不可直接比较时产出的标准错误码（如 "E001"；正常可比时为空字符串）。
        /// </summary>
        public string ErrorCode { get; set; } = string.Empty;

        /// <summary>
        /// 不可比较或异常的具体原因说明（供待核查列表展示）。
        /// </summary>
        public string DiagnosticMessage { get; set; } = string.Empty;

        public string FormatDisplayText()
        {
            if (IsComparableCircular && WidthMm.HasValue)
                return $"DN{WidthMm.Value:0}";

            if (!string.IsNullOrWhiteSpace(RawText))
                return RawText;

            return "无有效管径";
        }
    }

    /// <summary>
    /// 管径标准化与可比性校验器（Stage 8 Commit 8.2）。
    /// 
    /// 严格执行《开发实施计划 v1.0》第 1.2、3.1、5.2、8.3 节规定：
    /// 1. 将 DN700 / d700 / Φ700 / 700 等单一圆管规格统一标准化为毫米（mm）数值；
    /// 2. 对管径缺失、数值非法、单位不明（如 m/cm 或过小小数）、矩形管沟/渠箱（HEITH &gt; 0 或 BxH）、
    ///    组合多管（如 2DN1000）或变径范围（如 d600-700）一律标记 IsComparableCircular = false 并输出错误码 E001（覆盖 T11）。
    /// </summary>
    public static class DiameterNormalizer
    {
        public const string ErrorUncomparableDiameter = "E001";

        /// <summary>
        /// 允许的合理市政圆管管径下限与上限（毫米：50mm ~ 10000mm）。
        /// </summary>
        public const double MinValidCircularMm = 50.0;
        public const double MaxValidCircularMm = 10000.0;

        // 纯数值（可选末尾 mm 单位）正则：如 "700", "400.0", "500mm", "DN700"
        private static readonly Regex PureMmNumberRegex = new Regex(
            @"^(?:DN|dn|Dn|dN|d|D|Φ|φ)?\s*(?<num>\d+(?:\.\d+)?)\s*(?<unit>[A-Za-z\u4e00-\u9fa5]*)$",
            RegexOptions.Compiled);

        // 含加号或多规格拼接检测（如 "DN400+DN500"、"d300,d400"）
        private static readonly Regex MultiSpecConcatRegex = new Regex(
            @"(?:DN|dn|d|D|Φ|φ)?\s*\d{2,5}\s*[\+&/,，、]\s*(?:DN|dn|d|D|Φ|φ)?\s*\d{2,5}",
            RegexOptions.Compiled);

        /// <summary>
        /// 从原始管径文本（文字标注如 "d700-i2.0-L900" 或块属性值如 "700"）及可选断面高度文本标准化解析圆管管径。
        /// </summary>
        public static DiameterNormalizationResult Normalize(string rawWidthOrLabel, string rawHeight = null)
        {
            string cleanedWidth = PipeLabelParser.CleanCadText(rawWidthOrLabel);
            string cleanedHeight = PipeLabelParser.CleanCadText(rawHeight);

            if (string.IsNullOrWhiteSpace(cleanedWidth))
            {
                return Fail("管径缺失或为空");
            }

            // 1. 若显式传入了非零的断面高度（如勘测管或上版渠箱 HEITH='2100'），判定为矩形渠箱/管沟，禁止强制按圆管比大小
            if (!string.IsNullOrWhiteSpace(cleanedHeight))
            {
                if (!double.TryParse(cleanedHeight, NumberStyles.Float, CultureInfo.InvariantCulture, out double hVal) || hVal < 0)
                {
                    return Fail($"断面高度 HEITH('{cleanedHeight}') 数值不合法", cleanedWidth);
                }

                if (hVal > 1e-3)
                {
                    double.TryParse(cleanedWidth, NumberStyles.Float, CultureInfo.InvariantCulture, out double wBox);
                    return new DiameterNormalizationResult
                    {
                        IsComparableCircular = false,
                        WidthMm = null,
                        RawWidth = wBox > 0 ? (double?)wBox : null,
                        RawHeight = hVal,
                        RawText = $"{cleanedWidth}x{cleanedHeight}",
                        ErrorCode = ErrorUncomparableDiameter,
                        DiagnosticMessage = $"矩形管沟/渠箱断面({cleanedWidth}x{cleanedHeight})不参与单一圆管管径大小自动比较"
                    };
                }
            }

            // 2. 检测明显的组合多规格拼接（如 "DN400+DN500"）
            if (MultiSpecConcatRegex.IsMatch(cleanedWidth))
            {
                return Fail($"存在多规格组合标注('{cleanedWidth}')，无法作为单一圆管比较", cleanedWidth);
            }

            // 3. 优先检查是否为纯数字或带简单单位的属性值（如属性块 WIDTH="500"、"500mm"、"0.5m"、"0"）
            Match pureMatch = PureMmNumberRegex.Match(cleanedWidth);
            if (pureMatch.Success &&
                double.TryParse(pureMatch.Groups["num"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double pureNum))
            {
                string unit = pureMatch.Groups["unit"].Value?.Trim() ?? string.Empty;

                // 若带有非 mm 单位（如 m、cm、inch、米、厘米），按文档 3.1/8.3 标记“单位不明/非标准毫米单位”转人工确认
                if (!string.IsNullOrEmpty(unit) &&
                    !string.Equals(unit, "mm", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(unit, "毫米", StringComparison.OrdinalIgnoreCase))
                {
                    return Fail($"管径单位非标准毫米('{cleanedWidth}')，需人工核实单位", cleanedWidth);
                }

                if (pureNum <= 0)
                {
                    return Fail($"管径数值无效('{cleanedWidth}')", cleanedWidth);
                }

                if (pureNum < MinValidCircularMm || pureNum > MaxValidCircularMm)
                {
                    return Fail($"管径数值({pureNum})超出合理圆管毫米范围[{MinValidCircularMm:0}~{MaxValidCircularMm:0}mm]，疑似单位不明或异常值", cleanedWidth);
                }

                return new DiameterNormalizationResult
                {
                    IsComparableCircular = true,
                    WidthMm = pureNum,
                    RawWidth = pureNum,
                    RawHeight = 0.0,
                    RawText = cleanedWidth
                };
            }

            // 4. 调用图面文字标注解析器解析复合工程标注（如 "d600-i5.6-L1080", "2DN1000", "d600-700", "1200x1000"）
            PipeLabelParseResult labelParsed = PipeLabelParser.Parse(cleanedWidth);
            if (labelParsed == null || !labelParsed.IsSuccess || !labelParsed.Diameter.HasValue)
            {
                return Fail($"无法从文本('{cleanedWidth}')解析出有效管径或单位不明", cleanedWidth);
            }

            // 4.1 拦截矩形渠箱标注（如 "1200x1000"）
            if (string.Equals(labelParsed.Prefix, "BxH", StringComparison.OrdinalIgnoreCase) ||
                (labelParsed.Height.HasValue && labelParsed.Height.Value > 1e-3))
            {
                return new DiameterNormalizationResult
                {
                    IsComparableCircular = false,
                    WidthMm = null,
                    RawWidth = labelParsed.Diameter,
                    RawHeight = labelParsed.Height,
                    RawText = cleanedWidth,
                    ErrorCode = ErrorUncomparableDiameter,
                    DiagnosticMessage = $"矩形渠箱规格('{cleanedWidth}')不参与单一圆管管径大小自动比较"
                };
            }

            // 4.2 拦截并排多管（如 "2DN1000"）或变径范围标注（如 "d600-700"）
            if (labelParsed.HasIrregularFormat || labelParsed.PipeCount > 1 || labelParsed.SecondaryDiameter.HasValue)
            {
                string reason = !string.IsNullOrWhiteSpace(labelParsed.IrregularReason)
                    ? labelParsed.IrregularReason
                    : $"复合或不规范规格('{cleanedWidth}')";
                return new DiameterNormalizationResult
                {
                    IsComparableCircular = false,
                    WidthMm = null,
                    RawWidth = labelParsed.Diameter,
                    RawHeight = 0.0,
                    RawText = cleanedWidth,
                    ErrorCode = ErrorUncomparableDiameter,
                    DiagnosticMessage = $"{reason}，需转人工核查确认"
                };
            }

            double resolvedMm = labelParsed.Diameter.Value;
            if (resolvedMm < MinValidCircularMm || resolvedMm > MaxValidCircularMm)
            {
                return Fail($"管径数值({resolvedMm})超出合理圆管毫米范围[{MinValidCircularMm:0}~{MaxValidCircularMm:0}mm]", cleanedWidth);
            }

            return new DiameterNormalizationResult
            {
                IsComparableCircular = true,
                WidthMm = resolvedMm,
                RawWidth = resolvedMm,
                RawHeight = 0.0,
                RawText = cleanedWidth
            };
        }

        /// <summary>
        /// 从管线挂载的属性字典（如 ws 块、勘测 1 块或规划文字提取字典）中标准化提取圆管管径。
        /// </summary>
        public static DiameterNormalizationResult NormalizeFromAttributes(IDictionary<string, object> attributes)
        {
            if (attributes == null || attributes.Count == 0)
            {
                return Fail("未关联任何管径属性或文字标注");
            }

            // 若规划文字标注已识别出不规范标识（如 2DN1000 或 d600-700），直接按原始标注走严格拦截
            if (attributes.TryGetValue("RAW_LABEL", out object rawLabelObj) &&
                rawLabelObj != null &&
                !string.IsNullOrWhiteSpace(rawLabelObj.ToString()))
            {
                string rawHeightForLabel = TryGetString(attributes, "HEITH") ?? TryGetString(attributes, "HEIGHT");
                return Normalize(rawLabelObj.ToString(), rawHeightForLabel);
            }

            string widthStr = TryGetString(attributes, "WIDTH") ?? TryGetString(attributes, "DN");
            string heightStr = TryGetString(attributes, "HEITH") ?? TryGetString(attributes, "HEIGHT");

            return Normalize(widthStr, heightStr);
        }

        /// <summary>
        /// 比较两个已标准化管径的大小关系（任一方不可比较时返回 Uncomparable）。
        /// </summary>
        public static DiameterCompareOutcome Compare(
            DiameterNormalizationResult left,
            DiameterNormalizationResult right,
            double toleranceMm = 1.0)
        {
            if (left == null || right == null ||
                !left.IsComparableCircular || !right.IsComparableCircular ||
                !left.WidthMm.HasValue || !right.WidthMm.HasValue)
            {
                return DiameterCompareOutcome.Uncomparable;
            }

            double diff = left.WidthMm.Value - right.WidthMm.Value;
            if (Math.Abs(diff) <= Math.Max(0.0, toleranceMm))
                return DiameterCompareOutcome.Equal;

            return diff > 0 ? DiameterCompareOutcome.Greater : DiameterCompareOutcome.Less;
        }

        private static string TryGetString(IDictionary<string, object> dict, string key)
        {
            if (dict != null && dict.TryGetValue(key, out object val) && val != null)
            {
                string s = val.ToString().Trim();
                if (!string.IsNullOrEmpty(s))
                    return s;
            }
            return null;
        }

        private static DiameterNormalizationResult Fail(string message, string rawText = "")
        {
            return new DiameterNormalizationResult
            {
                IsComparableCircular = false,
                WidthMm = null,
                RawText = rawText ?? string.Empty,
                ErrorCode = ErrorUncomparableDiameter,
                DiagnosticMessage = message
            };
        }
    }
}
