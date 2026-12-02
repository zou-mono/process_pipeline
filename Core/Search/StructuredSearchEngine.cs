using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace process_pipeline.Core.Search
{
    /// <summary>
    /// 可被通用结构化搜索引擎高效检索的记录接口（避免遍历每条记录时分配闭包对象）。
    /// </summary>
    public interface ISearchableRecord
    {
        /// <summary>
        /// 按字段键读取原始存储值（如 "600"、"3"、"105"）。
        /// </summary>
        string GetSearchRawValue(string fieldKey);

        /// <summary>
        /// 按字段键读取界面展示文本（如分类字段 "3 - 新增入库"；无特殊展示文本时返回 null 或空）。
        /// </summary>
        string GetSearchDisplayValue(string fieldKey);
    }

    /// <summary>
    /// 字段搜索匹配模式：区分普通文本、严格编号/句柄与数值/坐标前缀匹配。
    /// </summary>
    public enum FieldMatchMode
    {
        /// <summary>普通文本字段：不区分大小写子串模糊匹配。</summary>
        Substring = 0,
        /// <summary>编号/句柄字段：严格完全一致（忽略大小写），避免搜 99 误命中 199。</summary>
        ExactIdentifier = 1,
        /// <summary>数值与坐标字段：整数部分须完全一致，若含小数则小数部分须从第一位起连续前缀匹配。</summary>
        NumericPrefix = 2
    }

    /// <summary>
    /// 单个可搜索字段的模式定义（含英文代号、中文显示名、同义别名、匹配模式及可选分类字典）。
    /// </summary>
    public sealed class FieldSearchFieldDefinition
    {
        public string Key { get; }
        public string DisplayName { get; }
        public bool IncludeInFreeText { get; }
        public bool IsHighlightable { get; }
        public FieldMatchMode MatchMode { get; }
        public IReadOnlyList<string> Aliases { get; }
        public IReadOnlyDictionary<string, string> CategoryCodeToLabel { get; }

        internal List<NormalizedAliasEntry> CompiledAliases { get; } = new List<NormalizedAliasEntry>();
        internal List<CategoryEntry> CompiledCategories { get; } = new List<CategoryEntry>();

        public FieldSearchFieldDefinition(
            string key,
            string displayName,
            IEnumerable<string> extraAliases = null,
            bool includeInFreeText = true,
            bool isHighlightable = true,
            IReadOnlyDictionary<string, string> categoryCodeToLabel = null,
            FieldMatchMode matchMode = FieldMatchMode.Substring)
        {
            Key = (key ?? string.Empty).Trim();
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? Key : displayName.Trim();
            IncludeInFreeText = includeInFreeText;
            IsHighlightable = isHighlightable;
            MatchMode = matchMode;
            CategoryCodeToLabel = categoryCodeToLabel;

            var aliasList = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddAlias(string raw)
            {
                string t = (raw ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(t) && seen.Add(t))
                {
                    aliasList.Add(t);
                }
            }

            AddAlias(Key);
            AddAlias(DisplayName);

            // 自动拆解括号同义词，例如 "管径（宽度）" -> "管径" + "宽度"，"原管径（宽度）" -> "原管径" + "原宽度"
            foreach (string split in StructuredSearchTextHelper.ExtractParentheticalAliases(DisplayName))
            {
                AddAlias(split);
            }

            if (extraAliases != null)
            {
                foreach (string a in extraAliases)
                {
                    AddAlias(a);
                }
            }

            Aliases = aliasList;
            foreach (string a in aliasList)
            {
                string norm = StructuredSearchTextHelper.NormalizeIdentifier(a);
                if (!string.IsNullOrEmpty(norm))
                {
                    CompiledAliases.Add(new NormalizedAliasEntry
                    {
                        Original = a,
                        Normalized = norm,
                        PinyinInitials = StructuredSearchTextHelper.GetPinyinInitials(norm)
                    });
                }
            }

            if (categoryCodeToLabel != null)
            {
                foreach (var kv in categoryCodeToLabel)
                {
                    string code = (kv.Key ?? string.Empty).Trim();
                    string label = (kv.Value ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(code) && string.IsNullOrEmpty(label))
                        continue;

                    string normLabel = StructuredSearchTextHelper.NormalizeIdentifier(label);
                    CompiledCategories.Add(new CategoryEntry
                    {
                        Code = code,
                        Label = label,
                        NormalizedLabel = normLabel,
                        PinyinInitials = StructuredSearchTextHelper.GetPinyinInitials(normLabel)
                    });
                }
            }
        }
    }

    internal sealed class NormalizedAliasEntry
    {
        public string Original;
        public string Normalized;
        public string PinyinInitials;
    }

    internal sealed class CategoryEntry
    {
        public string Code;
        public string Label;
        public string NormalizedLabel;
        public string PinyinInitials;
    }

    /// <summary>
    /// 窗体级搜索字段模式集合（随快照/窗体预构建一次并缓存，避免每次击键重建索引）。
    /// </summary>
    public sealed class FieldSearchSchema
    {
        public IReadOnlyList<FieldSearchFieldDefinition> Fields { get; }
        public IReadOnlyList<FieldSearchFieldDefinition> FreeTextFields { get; }
        private readonly Dictionary<string, FieldSearchFieldDefinition> _byKey;

        public FieldSearchSchema(IEnumerable<FieldSearchFieldDefinition> fields)
        {
            var list = (fields ?? Enumerable.Empty<FieldSearchFieldDefinition>())
                .Where(f => f != null && !string.IsNullOrWhiteSpace(f.Key))
                .ToList();

            Fields = list;
            FreeTextFields = list.Where(f => f.IncludeInFreeText).ToList();
            _byKey = new Dictionary<string, FieldSearchFieldDefinition>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in list)
            {
                if (!_byKey.ContainsKey(f.Key))
                {
                    _byKey[f.Key] = f;
                }
            }
        }

        public FieldSearchFieldDefinition GetByKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return null;
            return _byKey.TryGetValue(key.Trim(), out var def) ? def : null;
        }

        /// <summary>
        /// 按“精确/同义词 → 简称包含 → 拼音首字母与编辑距离容错”三层解析字段名。
        /// </summary>
        public FieldSearchFieldDefinition ResolveField(string rawFieldName, out bool isFuzzyMatch)
        {
            isFuzzyMatch = false;
            string normInput = StructuredSearchTextHelper.NormalizeIdentifier(rawFieldName);
            if (string.IsNullOrEmpty(normInput))
                return null;

            // Tier 1：精确命中 Key 或任意规范化同义别名
            foreach (var field in Fields)
            {
                for (int i = 0; i < field.CompiledAliases.Count; i++)
                {
                    if (string.Equals(field.CompiledAliases[i].Normalized, normInput, StringComparison.OrdinalIgnoreCase))
                    {
                        return field;
                    }
                }
            }

            // Tier 2：前缀或子串简称匹配（如 "来源" -> "数据来源"、"长度" -> "管线长度"）
            FieldSearchFieldDefinition bestSubField = null;
            int bestSubScore = int.MinValue;
            if (normInput.Length >= 2)
            {
                foreach (var field in Fields)
                {
                    for (int i = 0; i < field.CompiledAliases.Count; i++)
                    {
                        string alias = field.CompiledAliases[i].Normalized;
                        int idx = alias.IndexOf(normInput, StringComparison.OrdinalIgnoreCase);
                        if (idx >= 0)
                        {
                            // 前缀命中优先，长度越接近得分越高
                            int score = (idx == 0 ? 200 : 100) - Math.Abs(alias.Length - normInput.Length) * 5;
                            if (score > bestSubScore)
                            {
                                bestSubScore = score;
                                bestSubField = field;
                            }
                        }
                    }
                }
            }
            if (bestSubField != null)
                return bestSubField;

            // Tier 3：容错匹配（23 境界 GB2312 拼音首字母 + Damerau-Levenshtein 编辑距离）
            string inputInitials = StructuredSearchTextHelper.GetPinyinInitials(normInput);
            FieldSearchFieldDefinition bestFuzzy = null;
            double bestFuzzyScore = 0.0;

            foreach (var field in Fields)
            {
                for (int i = 0; i < field.CompiledAliases.Count; i++)
                {
                    var alias = field.CompiledAliases[i];
                    double score = ComputeFuzzyScore(normInput, inputInitials, alias.Normalized, alias.PinyinInitials);
                    if (score > bestFuzzyScore)
                    {
                        bestFuzzyScore = score;
                        bestFuzzy = field;
                    }
                }
            }

            if (bestFuzzy != null && bestFuzzyScore >= 0.55)
            {
                isFuzzyMatch = true;
                return bestFuzzy;
            }

            return null;
        }

        internal static double ComputeFuzzyScore(string normInput, string inputInitials, string normTarget, string targetInitials)
        {
            if (string.IsNullOrEmpty(normInput) || string.IsNullOrEmpty(normTarget))
                return 0.0;

            double best = 0.0;
            int maxLen = Math.Max(normInput.Length, normTarget.Length);
            int dist = StructuredSearchTextHelper.DamerauLevenshteinDistance(normInput, normTarget);
            double charSim = 1.0 - (double)dist / maxLen;

            // 1. 拼音首字母完全一致（如 "管经" GJ == "管径" GJ、"数句来源" SJLY == "数据来源" SJLY、"流项" LX == "流向" LX）
            if (!string.IsNullOrEmpty(inputInitials) &&
                inputInitials.Length >= 2 &&
                string.Equals(inputInitials, targetInitials, StringComparison.OrdinalIgnoreCase))
            {
                // 若同时共享至少 1 个汉字/字符或全是中文同音词，给予极高置信度
                int sharedChars = CountSharedCharacters(normInput, normTarget);
                double pinyinScore = 0.85 + Math.Min(0.14, sharedChars * 0.05) + charSim * 0.05;
                if (pinyinScore > best)
                    best = pinyinScore;
            }

            // 2. 英文或中文编辑距离容错（如 SJYL -> SJLY 距离 1，WDIHT -> WIDTH 距离 1，数据来 -> 数据来源 距离 1）
            int allowedDist = maxLen <= 4 ? 1 : 2;
            if (dist <= allowedDist && normInput.Length >= 2)
            {
                // 对于 2 字中文词，防止“管经”与“管长”仅靠共享 1 字误判：2 字词仅编辑距离 1 且首字母不匹配时降权到阈值以下
                bool isShortNonHomophone = maxLen == 2 &&
                                           StructuredSearchTextHelper.ContainsCjk(normInput) &&
                                           StructuredSearchTextHelper.ContainsCjk(normTarget) &&
                                           !string.Equals(inputInitials, targetInitials, StringComparison.OrdinalIgnoreCase);

                if (!isShortNonHomophone)
                {
                    double editScore = charSim;
                    if (editScore > best)
                        best = editScore;
                }
            }

            return best;
        }

        private static int CountSharedCharacters(string a, string b)
        {
            int count = 0;
            for (int i = 0; i < a.Length; i++)
            {
                if (b.IndexOf(a[i]) >= 0)
                    count++;
            }
            return count;
        }
    }

    public enum SearchCompareOperator
    {
        FreeText,
        Equal,
        NotEqual,
        GreaterThan,
        GreaterOrEqual,
        LessThan,
        LessOrEqual,
        Contains
    }

    /// <summary>
    /// 预编译后的结构化搜索查询（每次关键字变化仅编译 1 次，遍历数据记录时 O(1) 零分配求值）。
    /// </summary>
    public sealed class FieldSearchQuery
    {
        private readonly FieldSearchSchema _schema;
        private readonly List<CompiledClause> _clauses;

        public string RawQuery { get; }
        public bool IsEmpty => _clauses.Count == 0;
        public bool HasActiveClauses => _clauses.Any(c => !c.IsIncomplete);
        public IReadOnlyList<string> FuzzyCorrectionNotes { get; }

        /// <summary>
        /// 容错识别提示摘要（未触发错别字猜测时为空字符串）。
        /// </summary>
        public string FuzzyHintSummary =>
            FuzzyCorrectionNotes.Count == 0
                ? string.Empty
                : $"容错识别：{string.Join("，", FuzzyCorrectionNotes)}";

        private FieldSearchQuery(
            FieldSearchSchema schema,
            string rawQuery,
            List<CompiledClause> clauses,
            List<string> fuzzyNotes)
        {
            _schema = schema;
            RawQuery = rawQuery ?? string.Empty;
            _clauses = clauses ?? new List<CompiledClause>();
            FuzzyCorrectionNotes = fuzzyNotes ?? new List<string>();
        }

        public static FieldSearchQuery Parse(string rawQuery, FieldSearchSchema schema)
        {
            if (schema == null)
                throw new ArgumentNullException(nameof(schema));

            string trimmed = (rawQuery ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed))
                return new FieldSearchQuery(schema, string.Empty, new List<CompiledClause>(), new List<string>());

            string normalized = StructuredSearchTextHelper.NormalizeOperatorsAndSpaces(trimmed);
            List<string> tokens = TokenizeCoalescingOperators(normalized);

            var clauses = new List<CompiledClause>(tokens.Count);
            var fuzzyNotes = new List<string>();
            var seenFuzzyNotes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddFuzzyNote(string fromText, string toText)
            {
                string note = $"“{fromText}”→“{toText}”";
                if (seenFuzzyNotes.Add(note))
                {
                    fuzzyNotes.Add(note);
                }
            }

            foreach (string token in tokens)
            {
                if (string.IsNullOrWhiteSpace(token))
                    continue;

                if (string.Equals(token, "AND", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(token, "&&", StringComparison.Ordinal))
                {
                    continue;
                }

                if (TrySplitOperator(token, out string leftRaw, out SearchCompareOperator op, out string rightRaw))
                {
                    string fieldToken = StripQuotes(leftRaw).Trim();
                    string valueToken = rightRaw.Trim();

                    if (string.IsNullOrEmpty(valueToken))
                    {
                        // 用户正在输入（如刚打到 "SJLY=" 或 "WIDTH>="），暂忽略未完成条件避免列表闪烁清零
                        clauses.Add(new CompiledClause { IsIncomplete = true });
                        continue;
                    }

                    var resolvedField = schema.ResolveField(fieldToken, out bool isFuzzyField);
                    if (resolvedField != null)
                    {
                        if (isFuzzyField)
                        {
                            AddFuzzyNote(fieldToken, resolvedField.DisplayName);
                        }

                        var targetValues = CompileTargetValues(valueToken, resolvedField, AddFuzzyNote);
                        clauses.Add(new CompiledClause
                        {
                            Operator = op,
                            TargetField = resolvedField,
                            TargetValues = targetValues
                        });
                        continue;
                    }
                }

                // 自由关键字条件
                string freeText = StripQuotes(token).Trim();
                if (!string.IsNullOrEmpty(freeText))
                {
                    clauses.Add(new CompiledClause
                    {
                        Operator = SearchCompareOperator.FreeText,
                        FreeText = freeText
                    });
                }
            }

            return new FieldSearchQuery(schema, trimmed, clauses, fuzzyNotes);
        }

        /// <summary>
        /// 判定记录是否满足所有有效搜索条件；若传入 matchedFieldKeys 且整体命中，同时返回命中的字段键集合供 UI 高亮。
        /// </summary>
        public bool IsMatch(ISearchableRecord record, ISet<string> matchedFieldKeys = null)
        {
            if (record == null)
                return false;

            if (!HasActiveClauses)
                return true;

            List<string> localMatched = matchedFieldKeys != null ? new List<string>(4) : null;

            for (int i = 0; i < _clauses.Count; i++)
            {
                CompiledClause clause = _clauses[i];
                if (clause.IsIncomplete)
                    continue;

                if (clause.Operator == SearchCompareOperator.FreeText)
                {
                    if (!EvaluateFreeText(record, clause.FreeText, localMatched))
                        return false;
                }
                else
                {
                    if (!EvaluateFieldClause(record, clause))
                        return false;

                    if (localMatched != null && clause.TargetField != null && clause.TargetField.IsHighlightable)
                    {
                        localMatched.Add(clause.TargetField.Key);
                    }
                }
            }

            if (matchedFieldKeys != null && localMatched != null)
            {
                for (int i = 0; i < localMatched.Count; i++)
                {
                    matchedFieldKeys.Add(localMatched[i]);
                }
            }

            return true;
        }

        private bool EvaluateFreeText(ISearchableRecord record, string kw, List<string> matchedCollector)
        {
            bool anyMatched = false;
            var fields = _schema.FreeTextFields;

            for (int i = 0; i < fields.Count; i++)
            {
                var field = fields[i];
                string rawVal = record.GetSearchRawValue(field.Key);
                bool fieldHit = false;

                switch (field.MatchMode)
                {
                    case FieldMatchMode.ExactIdentifier:
                        fieldHit = !string.IsNullOrEmpty(rawVal) &&
                                   string.Equals(rawVal.Trim(), kw, StringComparison.OrdinalIgnoreCase);
                        break;

                    case FieldMatchMode.NumericPrefix:
                        fieldHit = !string.IsNullOrEmpty(rawVal) &&
                                   StructuredSearchTextHelper.MatchesNumericPrefix(rawVal, kw);
                        break;

                    default:
                        fieldHit = !string.IsNullOrEmpty(rawVal) &&
                                   rawVal.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0;

                        if (!fieldHit)
                        {
                            string dispVal = record.GetSearchDisplayValue(field.Key);
                            if (!string.IsNullOrEmpty(dispVal) &&
                                dispVal.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                fieldHit = true;
                            }
                        }
                        break;
                }

                if (fieldHit)
                {
                    anyMatched = true;
                    if (matchedCollector != null)
                    {
                        if (field.IsHighlightable)
                        {
                            matchedCollector.Add(field.Key);
                        }
                    }
                    else
                    {
                        // 无需收集全部命中字段时立即短路返回，最大化过滤吞吐量
                        return true;
                    }
                }
            }

            return anyMatched;
        }

        private static bool EvaluateFieldClause(ISearchableRecord record, CompiledClause clause)
        {
            var field = clause.TargetField;
            if (field == null || clause.TargetValues == null || clause.TargetValues.Count == 0)
                return true;

            string rawVal = (record.GetSearchRawValue(field.Key) ?? string.Empty).Trim();
            string dispVal = (record.GetSearchDisplayValue(field.Key) ?? string.Empty).Trim();
            bool isEmptyVal = string.IsNullOrEmpty(rawVal) && string.IsNullOrEmpty(dispVal);

            // NotEqual 对逗号多值表示“不等于其中任意一个”（AND）；其余运算符对逗号多值表示“满足任意一个”（OR）
            if (clause.Operator == SearchCompareOperator.NotEqual)
            {
                for (int i = 0; i < clause.TargetValues.Count; i++)
                {
                    if (MatchesSingleTargetEqual(field.MatchMode, rawVal, dispVal, isEmptyVal, clause.TargetValues[i]))
                        return false;
                }
                return true;
            }

            for (int i = 0; i < clause.TargetValues.Count; i++)
            {
                if (MatchesSingleTarget(field.MatchMode, clause.Operator, rawVal, dispVal, isEmptyVal, clause.TargetValues[i]))
                    return true;
            }

            return false;
        }

        private static bool MatchesSingleTarget(
            FieldMatchMode matchMode,
            SearchCompareOperator op,
            string rawVal,
            string dispVal,
            bool isEmptyVal,
            CompiledTargetValue target)
        {
            switch (op)
            {
                case SearchCompareOperator.Equal:
                    return MatchesSingleTargetEqual(matchMode, rawVal, dispVal, isEmptyVal, target);

                case SearchCompareOperator.Contains:
                    if (target.IsEmptyMarker)
                        return isEmptyVal;
                    if (!string.IsNullOrEmpty(rawVal) &&
                        rawVal.IndexOf(target.RawText, StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                    if (!string.IsNullOrEmpty(dispVal) &&
                        dispVal.IndexOf(target.RawText, StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                    if (!string.IsNullOrEmpty(target.NormalizedCategoryCode) &&
                        string.Equals(rawVal, target.NormalizedCategoryCode, StringComparison.OrdinalIgnoreCase))
                        return true;
                    return false;

                case SearchCompareOperator.GreaterThan:
                case SearchCompareOperator.GreaterOrEqual:
                case SearchCompareOperator.LessThan:
                case SearchCompareOperator.LessOrEqual:
                    if (!target.NumericValue.HasValue || isEmptyVal)
                        return false;
                    if (!TryParseDoubleFlexible(rawVal, out double actualNum))
                        return false;
                    double targetNum = target.NumericValue.Value;
                    const double eps = 1e-6;
                    switch (op)
                    {
                        case SearchCompareOperator.GreaterThan: return actualNum > targetNum + eps;
                        case SearchCompareOperator.GreaterOrEqual: return actualNum >= targetNum - eps;
                        case SearchCompareOperator.LessThan: return actualNum < targetNum - eps;
                        case SearchCompareOperator.LessOrEqual: return actualNum <= targetNum + eps;
                    }
                    return false;

                default:
                    return false;
            }
        }

        private static bool MatchesSingleTargetEqual(
            FieldMatchMode matchMode,
            string rawVal,
            string dispVal,
            bool isEmptyVal,
            CompiledTargetValue target)
        {
            if (target.IsEmptyMarker)
                return isEmptyVal;

            if (isEmptyVal)
                return false;

            if (!string.IsNullOrEmpty(target.NormalizedCategoryCode))
            {
                if (string.Equals(rawVal, target.NormalizedCategoryCode, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (!string.IsNullOrEmpty(target.NormalizedCategoryLabel) &&
                    !string.IsNullOrEmpty(dispVal) &&
                    dispVal.IndexOf(target.NormalizedCategoryLabel, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
                return false;
            }

            if (matchMode == FieldMatchMode.NumericPrefix)
            {
                if (StructuredSearchTextHelper.MatchesNumericPrefix(rawVal, target.RawText))
                    return true;
            }

            if (string.Equals(rawVal, target.RawText, StringComparison.OrdinalIgnoreCase))
                return true;

            if (!string.IsNullOrEmpty(dispVal) &&
                string.Equals(dispVal, target.RawText, StringComparison.OrdinalIgnoreCase))
                return true;

            if (target.NumericValue.HasValue && TryParseDoubleFlexible(rawVal, out double actualNum))
            {
                return Math.Abs(actualNum - target.NumericValue.Value) <= 1e-6;
            }

            return false;
        }

        private static List<CompiledTargetValue> CompileTargetValues(
            string rawValueExpr,
            FieldSearchFieldDefinition field,
            Action<string, string> addFuzzyNote)
        {
            var result = new List<CompiledTargetValue>();
            string[] parts = SplitCommaRespectingQuotes(rawValueExpr);

            foreach (string rawPart in parts)
            {
                string unquoted = StripQuotes(rawPart).Trim();
                bool isExplicitEmptyQuotes = rawPart.Trim() == "\"\"" || rawPart.Trim() == "''";
                bool isEmptyMarker = isExplicitEmptyQuotes ||
                                     string.Equals(unquoted, "空", StringComparison.Ordinal) ||
                                     string.Equals(unquoted, "空值", StringComparison.Ordinal) ||
                                     string.Equals(unquoted, "null", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(unquoted, "empty", StringComparison.OrdinalIgnoreCase);

                if (isEmptyMarker)
                {
                    result.Add(new CompiledTargetValue { RawText = string.Empty, IsEmptyMarker = true });
                    continue;
                }

                if (string.IsNullOrEmpty(unquoted))
                    continue;

                var tv = new CompiledTargetValue
                {
                    RawText = unquoted
                };

                if (TryParseDoubleFlexible(unquoted, out double num))
                {
                    tv.NumericValue = num;
                }

                // 若字段配置了分类字典，预解析分类编号（支持编号、中文名、"编号 - 中文" 及同音/编辑距离容错）
                if (field.CompiledCategories.Count > 0)
                {
                    if (TryResolveCategory(unquoted, field.CompiledCategories, out CategoryEntry cat, out bool isFuzzyCat))
                    {
                        tv.NormalizedCategoryCode = cat.Code;
                        tv.NormalizedCategoryLabel = cat.Label;
                        if (isFuzzyCat && addFuzzyNote != null)
                        {
                            addFuzzyNote(unquoted, cat.Label);
                        }
                    }
                }

                result.Add(tv);
            }

            return result;
        }

        private static bool TryResolveCategory(
            string rawInput,
            List<CategoryEntry> categories,
            out CategoryEntry matched,
            out bool isFuzzy)
        {
            matched = null;
            isFuzzy = false;
            string trimmed = (rawInput ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed))
                return false;

            // 1. 精确匹配编号或 "编号 - 中文" 或中文名
            for (int i = 0; i < categories.Count; i++)
            {
                var c = categories[i];
                if (string.Equals(c.Code, trimmed, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(c.Label, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    matched = c;
                    return true;
                }
            }

            int dashIdx = trimmed.IndexOf(" - ", StringComparison.Ordinal);
            if (dashIdx > 0)
            {
                string codePart = trimmed.Substring(0, dashIdx).Trim();
                for (int i = 0; i < categories.Count; i++)
                {
                    if (string.Equals(categories[i].Code, codePart, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = categories[i];
                        return true;
                    }
                }
            }

            // 2. 子串包含唯一命中（如 "新建" -> "规划新建"，"西向东" -> "自西向东"）
            string normInput = StructuredSearchTextHelper.NormalizeIdentifier(trimmed);
            if (normInput.Length >= 2)
            {
                CategoryEntry subHit = null;
                int subCount = 0;
                for (int i = 0; i < categories.Count; i++)
                {
                    if (categories[i].NormalizedLabel.IndexOf(normInput, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        subHit = categories[i];
                        subCount++;
                    }
                }
                if (subCount == 1)
                {
                    matched = subHit;
                    return true;
                }
            }

            // 3. 容错匹配（如 "自西向冬" -> "自西向东"、"新曾入库" -> "新增入库"）
            string inputInitials = StructuredSearchTextHelper.GetPinyinInitials(normInput);
            CategoryEntry bestCat = null;
            double bestScore = 0.0;
            for (int i = 0; i < categories.Count; i++)
            {
                var c = categories[i];
                double score = FieldSearchSchema.ComputeFuzzyScore(normInput, inputInitials, c.NormalizedLabel, c.PinyinInitials);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestCat = c;
                }
            }

            if (bestCat != null && bestScore >= 0.60)
            {
                matched = bestCat;
                isFuzzy = true;
                return true;
            }

            return false;
        }

        private static bool TryParseDoubleFlexible(string text, out double value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            string cleaned = text.Trim();
            if (cleaned.EndsWith("%", StringComparison.Ordinal))
                cleaned = cleaned.Substring(0, cleaned.Length - 1).Trim();

            return double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        private static bool TrySplitOperator(
            string token,
            out string left,
            out SearchCompareOperator op,
            out string right)
        {
            left = null;
            right = null;
            op = SearchCompareOperator.FreeText;

            bool inQuote = false;
            char quoteChar = '\0';

            for (int i = 0; i < token.Length; i++)
            {
                char ch = token[i];
                if (inQuote)
                {
                    if (ch == quoteChar)
                        inQuote = false;
                    continue;
                }

                if (ch == '"' || ch == '\'')
                {
                    inQuote = true;
                    quoteChar = ch;
                    continue;
                }

                if (i == 0)
                    continue;

                // 双字符运算符优先
                if (i + 1 < token.Length)
                {
                    char next = token[i + 1];
                    if (ch == '>' && next == '=')
                    {
                        left = token.Substring(0, i);
                        op = SearchCompareOperator.GreaterOrEqual;
                        right = token.Substring(i + 2);
                        return true;
                    }
                    if (ch == '<' && next == '=')
                    {
                        left = token.Substring(0, i);
                        op = SearchCompareOperator.LessOrEqual;
                        right = token.Substring(i + 2);
                        return true;
                    }
                    if ((ch == '!' && next == '=') || (ch == '<' && next == '>'))
                    {
                        left = token.Substring(0, i);
                        op = SearchCompareOperator.NotEqual;
                        right = token.Substring(i + 2);
                        return true;
                    }
                    if (ch == '=' && next == '=')
                    {
                        left = token.Substring(0, i);
                        op = SearchCompareOperator.Equal;
                        right = token.Substring(i + 2);
                        return true;
                    }
                }

                if (ch == '=')
                {
                    left = token.Substring(0, i);
                    op = SearchCompareOperator.Equal;
                    right = token.Substring(i + 1);
                    return true;
                }
                if (ch == '>')
                {
                    left = token.Substring(0, i);
                    op = SearchCompareOperator.GreaterThan;
                    right = token.Substring(i + 1);
                    return true;
                }
                if (ch == '<')
                {
                    left = token.Substring(0, i);
                    op = SearchCompareOperator.LessThan;
                    right = token.Substring(i + 1);
                    return true;
                }
                if (ch == '~')
                {
                    left = token.Substring(0, i);
                    op = SearchCompareOperator.Contains;
                    right = token.Substring(i + 1);
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 按空白分词（保留引号内空格），并自动合并运算符两侧多余空格（如 "SJLY = 3" -> "SJLY=3"、"WIDTH >= 600" -> "WIDTH>=600"）。
        /// </summary>
        private static List<string> TokenizeCoalescingOperators(string input)
        {
            var rawTokens = new List<string>();
            var sb = new StringBuilder();
            bool inQuote = false;
            char quoteChar = '\0';

            for (int i = 0; i < input.Length; i++)
            {
                char ch = input[i];
                if (inQuote)
                {
                    sb.Append(ch);
                    if (ch == quoteChar)
                        inQuote = false;
                    continue;
                }

                if (ch == '"' || ch == '\'')
                {
                    inQuote = true;
                    quoteChar = ch;
                    sb.Append(ch);
                    continue;
                }

                if (char.IsWhiteSpace(ch))
                {
                    if (sb.Length > 0)
                    {
                        rawTokens.Add(sb.ToString());
                        sb.Clear();
                    }
                    continue;
                }

                sb.Append(ch);
            }
            if (sb.Length > 0)
                rawTokens.Add(sb.ToString());

            // 合并运算符两侧被空格拆散的片段（如 ["SJLY", "=", "3"] 或 ["SJLY=", "3"] 或 ["SJLY", "=3"]）
            var merged = new List<string>(rawTokens.Count);
            for (int i = 0; i < rawTokens.Count; i++)
            {
                string cur = rawTokens[i];
                if (IsStandaloneOperator(cur) && merged.Count > 0)
                {
                    string combined = merged[merged.Count - 1] + cur;
                    if (i + 1 < rawTokens.Count && !IsStandaloneOperator(rawTokens[i + 1]))
                    {
                        combined += rawTokens[++i];
                    }
                    merged[merged.Count - 1] = combined;
                }
                else if (StartsWithOperator(cur) && merged.Count > 0 && !ContainsOperatorOutsideQuotes(merged[merged.Count - 1]))
                {
                    merged[merged.Count - 1] = merged[merged.Count - 1] + cur;
                }
                else if (EndsWithOperator(cur) && i + 1 < rawTokens.Count && !IsStandaloneOperator(rawTokens[i + 1]))
                {
                    merged.Add(cur + rawTokens[++i]);
                }
                else
                {
                    merged.Add(cur);
                }
            }

            return merged;
        }

        private static bool IsStandaloneOperator(string s)
        {
            return s == "=" || s == "==" || s == "!=" || s == "<>" ||
                   s == ">" || s == ">=" || s == "<" || s == "<=" || s == "~";
        }

        private static bool StartsWithOperator(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            char c = s[0];
            return c == '=' || c == '>' || c == '<' || c == '~' || (c == '!' && s.Length > 1 && s[1] == '=');
        }

        private static bool EndsWithOperator(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            char c = s[s.Length - 1];
            return c == '=' || c == '>' || c == '<' || c == '~';
        }

        private static bool ContainsOperatorOutsideQuotes(string s)
        {
            return TrySplitOperator(s, out _, out _, out _);
        }

        private static string[] SplitCommaRespectingQuotes(string text)
        {
            var list = new List<string>();
            var sb = new StringBuilder();
            bool inQuote = false;
            char quoteChar = '\0';

            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (inQuote)
                {
                    sb.Append(ch);
                    if (ch == quoteChar)
                        inQuote = false;
                    continue;
                }
                if (ch == '"' || ch == '\'')
                {
                    inQuote = true;
                    quoteChar = ch;
                    sb.Append(ch);
                    continue;
                }
                if (ch == ',')
                {
                    list.Add(sb.ToString());
                    sb.Clear();
                    continue;
                }
                sb.Append(ch);
            }
            list.Add(sb.ToString());
            return list.ToArray();
        }

        private static string StripQuotes(string s)
        {
            if (string.IsNullOrEmpty(s))
                return string.Empty;
            string t = s.Trim();
            if (t.Length >= 2 && ((t[0] == '"' && t[t.Length - 1] == '"') || (t[0] == '\'' && t[t.Length - 1] == '\'')))
            {
                return t.Substring(1, t.Length - 2);
            }
            return t;
        }

        private sealed class CompiledClause
        {
            public bool IsIncomplete;
            public SearchCompareOperator Operator;
            public FieldSearchFieldDefinition TargetField;
            public List<CompiledTargetValue> TargetValues;
            public string FreeText;
        }

        private sealed class CompiledTargetValue
        {
            public string RawText;
            public bool IsEmptyMarker;
            public double? NumericValue;
            public string NormalizedCategoryCode;
            public string NormalizedCategoryLabel;
        }
    }

    /// <summary>
    /// 轻量中英文文本归一化、括号同义词拆解、23 境界 GB2312 拼音首字母与 Damerau-Levenshtein 编辑距离工具（零外部依赖）。
    /// </summary>
    public static class StructuredSearchTextHelper
    {
        private static readonly Encoding Gb2312Encoding = CreateGb2312Encoding();

        // GB2312 一级汉字 3755 字严格按拼音音序排列的 23 个首字母分界码点
        private static readonly int[] Gb2312InitialBounds =
        {
            45217, 45253, 45761, 46318, 46826, 47010, 47297, 47614,
            48119, 49062, 49324, 49896, 50371, 50614, 50622, 50906,
            51387, 51446, 52218, 52698, 52980, 53689, 54481, 55290
        };

        private static readonly char[] Gb2312InitialLetters =
        {
            'A', 'B', 'C', 'D', 'E', 'F', 'G', 'H',
            'J', 'K', 'L', 'M', 'N', 'O', 'P', 'Q',
            'R', 'S', 'T', 'W', 'X', 'Y', 'Z'
        };

        private static Encoding CreateGb2312Encoding()
        {
            try
            {
                return Encoding.GetEncoding("GB2312");
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 将中文全角比较符、逗号、空格规范为半角，方便中文输入法直接录入表达式（如 "管径＝600"）。
        /// </summary>
        public static string NormalizeOperatorsAndSpaces(string input)
        {
            if (string.IsNullOrEmpty(input))
                return string.Empty;

            var sb = new StringBuilder(input.Length);
            for (int i = 0; i < input.Length; i++)
            {
                char ch = input[i];
                switch (ch)
                {
                    case '＝': sb.Append('='); break;
                    case '！': sb.Append('!'); break;
                    case '＞': sb.Append('>'); break;
                    case '＜': sb.Append('<'); break;
                    case '～': sb.Append('~'); break;
                    case '，':
                    case '、': sb.Append(','); break;
                    case '　': sb.Append(' '); break;
                    default: sb.Append(ch); break;
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// 规范化字段标识：去除空白与中英文括号，英文统一大写。
        /// </summary>
        public static string NormalizeIdentifier(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;

            var sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (char.IsWhiteSpace(ch) || ch == '(' || ch == ')' || ch == '（' || ch == '）' || ch == ':' || ch == '：')
                    continue;
                sb.Append(char.ToUpperInvariant(ch));
            }
            return sb.ToString();
        }

        /// <summary>
        /// 从含括号的显示名自动拆解同义别名，例如 "管径（宽度）" -> ["管径", "宽度"]，"原管径（宽度）" -> ["原管径", "宽度", "原宽度"]。
        /// </summary>
        public static IEnumerable<string> ExtractParentheticalAliases(string displayName)
        {
            if (string.IsNullOrWhiteSpace(displayName))
                yield break;

            string norm = displayName.Replace('（', '(').Replace('）', ')');
            int openIdx = norm.IndexOf('(');
            int closeIdx = openIdx >= 0 ? norm.IndexOf(')', openIdx + 1) : -1;
            if (openIdx <= 0 || closeIdx <= openIdx + 1)
                yield break;

            string outer = norm.Substring(0, openIdx).Trim();
            string inner = norm.Substring(openIdx + 1, closeIdx - openIdx - 1).Trim();
            if (!string.IsNullOrEmpty(outer))
                yield return outer;
            if (!string.IsNullOrEmpty(inner))
            {
                // 若外层带“原”字前缀（如“原管径（宽度）”），仅派生“原宽度”，避免裸词“宽度”与 WIDTH 混淆
                if (outer.StartsWith("原", StringComparison.Ordinal) && !inner.StartsWith("原", StringComparison.Ordinal))
                {
                    yield return "原" + inner;
                }
                else
                {
                    yield return inner;
                }
            }
        }

        /// <summary>
        /// 提取中英文混合字符串的拼音首字母串（ASCII 字母/数字保留，常用汉字通过 23 境界 GB2312 映射为 A~Z）。
        /// </summary>
        public static string GetPinyinInitials(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            var sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
                {
                    sb.Append(char.ToUpperInvariant(ch));
                }
                else if (ch >= 0x4E00 && ch <= 0x9FFF && Gb2312Encoding != null)
                {
                    char initial = GetSingleChinesePinyinInitial(ch);
                    if (initial != '\0')
                    {
                        sb.Append(initial);
                    }
                }
            }
            return sb.ToString();
        }

        private static char GetSingleChinesePinyinInitial(char ch)
        {
            byte[] bytes = Gb2312Encoding.GetBytes(new[] { ch });
            if (bytes.Length != 2)
                return '\0';

            int code = bytes[0] * 256 + bytes[1];
            if (code < Gb2312InitialBounds[0] || code >= Gb2312InitialBounds[Gb2312InitialBounds.Length - 1])
                return '\0';

            for (int i = 0; i < Gb2312InitialLetters.Length; i++)
            {
                if (code >= Gb2312InitialBounds[i] && code < Gb2312InitialBounds[i + 1])
                    return Gb2312InitialLetters[i];
            }
            return '\0';
        }

        public static bool ContainsCjk(string s)
        {
            if (string.IsNullOrEmpty(s))
                return false;
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] >= 0x4E00 && s[i] <= 0x9FFF)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 数值与坐标精确前缀匹配：
        /// 1. 查询词须为合法数值串（支持负号与小数点），否则返回 false；
        /// 2. 扫描字段值中的所有数值片段（支持单数值如 "199.25" 及坐标如 "(13235.123, 34567.23)"）；
        /// 3. 整数部分必须完全一致（如 235 不匹配 13235.123、99 不匹配 199.25），若查询含小数部分则须从小数第一位起连续前缀匹配（如 123.34567 匹配 123 / 123.3 / 123.34 / 123.345，但不匹配 123.4）。
        /// </summary>
        public static bool MatchesNumericPrefix(string fieldText, string queryToken)
        {
            if (string.IsNullOrWhiteSpace(fieldText) || string.IsNullOrWhiteSpace(queryToken))
                return false;

            string cleanedQuery = queryToken.Trim().Trim('(', ')', '（', '）', ',', '，');
            if (string.IsNullOrEmpty(cleanedQuery))
                return false;

            // 支持直接粘贴或逗号分隔坐标查询（如 "13235.12,34567.2"）
            if (cleanedQuery.IndexOf(',') >= 0 || cleanedQuery.IndexOf('，') >= 0)
            {
                string[] subParts = cleanedQuery.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries);
                if (subParts.Length == 0)
                    return false;
                for (int p = 0; p < subParts.Length; p++)
                {
                    if (!MatchesNumericPrefix(fieldText, subParts[p]))
                        return false;
                }
                return true;
            }

            if (!TrySplitNumericParts(cleanedQuery, out bool qNeg, out string qInt, out string qFrac))
                return false;

            int len = fieldText.Length;
            int idx = 0;
            while (idx < len)
            {
                // 找到数值片段起始位置（可选负号紧跟数字，或直接数字）
                while (idx < len && !(char.IsDigit(fieldText[idx]) ||
                                      ((fieldText[idx] == '-' || fieldText[idx] == '+') && idx + 1 < len && char.IsDigit(fieldText[idx + 1]))))
                {
                    idx++;
                }

                if (idx >= len)
                    break;

                int start = idx;
                if (fieldText[idx] == '-' || fieldText[idx] == '+')
                    idx++;

                while (idx < len && char.IsDigit(fieldText[idx]))
                    idx++;

                if (idx < len && fieldText[idx] == '.')
                {
                    idx++;
                    while (idx < len && char.IsDigit(fieldText[idx]))
                        idx++;
                }

                string candidate = fieldText.Substring(start, idx - start);
                if (TrySplitNumericParts(candidate, out bool vNeg, out string vInt, out string vFrac))
                {
                    if (MatchesParsedNumericPrefix(qNeg, qInt, qFrac, vNeg, vInt, vFrac))
                        return true;
                }
            }

            return false;
        }

        private static bool MatchesParsedNumericPrefix(
            bool qNeg, string qInt, string qFrac,
            bool vNeg, string vInt, string vFrac)
        {
            bool bothZero = qInt == "0" && vInt == "0" && IsAllZeros(qFrac) && IsAllZeros(vFrac);
            if (!bothZero && qNeg != vNeg)
                return false;

            if (!string.Equals(qInt, vInt, StringComparison.Ordinal))
                return false;

            if (string.IsNullOrEmpty(qFrac))
                return true;

            if (vFrac.StartsWith(qFrac, StringComparison.Ordinal))
                return true;

            if (IsAllZeros(qFrac) && IsAllZeros(vFrac))
                return true;

            return false;
        }

        private static bool TrySplitNumericParts(string token, out bool isNegative, out string intPart, out string fracPart)
        {
            isNegative = false;
            intPart = string.Empty;
            fracPart = string.Empty;

            if (string.IsNullOrEmpty(token))
                return false;

            int i = 0;
            if (token[i] == '-')
            {
                isNegative = true;
                i++;
            }
            else if (token[i] == '+')
            {
                i++;
            }

            int intStart = i;
            while (i < token.Length && char.IsDigit(token[i]))
                i++;

            int intEnd = i;
            if (intEnd == intStart)
                return false;

            int fracStart = -1;
            int fracEnd = -1;
            if (i < token.Length)
            {
                if (token[i] != '.')
                    return false;
                i++;
                fracStart = i;
                while (i < token.Length && char.IsDigit(token[i]))
                    i++;
                fracEnd = i;
                if (i != token.Length)
                    return false;
            }

            string rawInt = token.Substring(intStart, intEnd - intStart).TrimStart('0');
            intPart = rawInt.Length == 0 ? "0" : rawInt;
            fracPart = (fracStart >= 0 && fracEnd > fracStart)
                ? token.Substring(fracStart, fracEnd - fracStart)
                : string.Empty;
            return true;
        }

        private static bool IsAllZeros(string s)
        {
            if (string.IsNullOrEmpty(s))
                return true;
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] != '0')
                    return false;
            }
            return true;
        }

        /// <summary>
        /// 带相邻换位权的 Damerau-Levenshtein 编辑距离（支持 SJYL ↔ SJLY 单步容错）。
        /// </summary>
        public static int DamerauLevenshteinDistance(string a, string b)
        {
            if (string.IsNullOrEmpty(a)) return b?.Length ?? 0;
            if (string.IsNullOrEmpty(b)) return a.Length;

            int lenA = a.Length;
            int lenB = b.Length;
            int[,] d = new int[lenA + 1, lenB + 1];

            for (int i = 0; i <= lenA; i++) d[i, 0] = i;
            for (int j = 0; j <= lenB; j++) d[0, j] = j;

            for (int i = 1; i <= lenA; i++)
            {
                for (int j = 1; j <= lenB; j++)
                {
                    int cost = char.ToUpperInvariant(a[i - 1]) == char.ToUpperInvariant(b[j - 1]) ? 0 : 1;
                    int del = d[i - 1, j] + 1;
                    int ins = d[i, j - 1] + 1;
                    int sub = d[i - 1, j - 1] + cost;
                    int val = del < ins ? (del < sub ? del : sub) : (ins < sub ? ins : sub);

                    if (i > 1 && j > 1 &&
                        char.ToUpperInvariant(a[i - 1]) == char.ToUpperInvariant(b[j - 2]) &&
                        char.ToUpperInvariant(a[i - 2]) == char.ToUpperInvariant(b[j - 1]))
                    {
                        int trans = d[i - 2, j - 2] + 1;
                        if (trans < val)
                            val = trans;
                    }

                    d[i, j] = val;
                }
            }

            return d[lenA, lenB];
        }
    }
}
