using System;
using System.Collections.ObjectModel;

namespace process_pipeline.Core.Search
{
    /// <summary>
    /// 通用纯内存最近搜索历史缓冲（默认保留最近 10 条，LRU 去重置顶，不持久化到磁盘）。
    /// 供属性编辑面板与主核查窗口共享复用。
    /// </summary>
    public sealed class SearchHistoryBuffer
    {
        public const int DefaultMaxCount = 10;

        public int MaxCount { get; }

        public ObservableCollection<string> Items { get; } = new ObservableCollection<string>();

        public bool HasItems => Items.Count > 0;

        public SearchHistoryBuffer(int maxCount = DefaultMaxCount)
        {
            MaxCount = Math.Max(1, maxCount);
        }

        /// <summary>
        /// 记录一条已确认的搜索查询：自动去首尾空格、大小写不敏感去重并置顶，超过上限移除最旧记录。
        /// </summary>
        public bool Record(string query)
        {
            string normalized = (query ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(normalized))
                return false;

            int existingIndex = -1;
            for (int i = 0; i < Items.Count; i++)
            {
                if (string.Equals(Items[i], normalized, StringComparison.OrdinalIgnoreCase))
                {
                    existingIndex = i;
                    break;
                }
            }

            if (existingIndex == 0)
            {
                if (!string.Equals(Items[0], normalized, StringComparison.Ordinal))
                {
                    Items[0] = normalized;
                }
                return false;
            }

            if (existingIndex > 0)
            {
                Items.RemoveAt(existingIndex);
            }

            Items.Insert(0, normalized);

            while (Items.Count > MaxCount)
            {
                Items.RemoveAt(Items.Count - 1);
            }

            return true;
        }

        public void Clear()
        {
            Items.Clear();
        }
    }
}
