using System.Text.Json;

namespace NpsClipboard;

/// <summary>一条剪贴板历史记录。文本在存储内全局唯一（同文本去重），因此用文本本身作条目标识。</summary>
public sealed class ClipboardItem
{
    public string Text { get; set; } = "";
    public bool Pinned { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// 剪贴板历史存储：线程安全（lock 保护），承载全部业务规则：
///   · 去重置顶 —— 相同文本不新增条目，只刷新时间并移到同组最前；
///   · 分组排序 —— 固定条目在前（新→旧），未固定在后（新→旧），固定条目不会被新内容冲走；
///   · 上限淘汰 —— 未固定条目超过上限时淘汰组内最旧的，固定条目永不自动淘汰；
///   · 序列化 —— 注册表存的是 JSON 字符串，往返无损。
/// 变更通过 Changed 事件（lock 外触发）通知上层做持久化与布局失效。
/// </summary>
public sealed class ClipboardStore
{
    /// <summary>单条记录的默认字符上限（超出截断，复制回去的即截断文本）。</summary>
    public const int DefaultMaxChars = 5000;

    private readonly object _gate = new();
    private readonly List<ClipboardItem> _items = new();
    private readonly int _maxUnpinned;
    private readonly int _maxChars;

    public ClipboardStore(int maxUnpinned, int maxChars)
    {
        _maxUnpinned = Math.Max(1, maxUnpinned);
        _maxChars = Math.Max(1, maxChars);
    }

    /// <summary>变更版本号：每次结构变更 +1，渲染侧用它判断「要不要重建快照」。</summary>
    public int Version { get; private set; }

    /// <summary>在 lock 外触发；频率为用户级操作频率（复制 / 固定 / 删除 / 清空），无节流压力。</summary>
    public event Action? Changed;

    public int Count { get { lock (_gate) return _items.Count; } }
    public int PinnedCount { get { lock (_gate) { int n = 0; foreach (var it in _items) if (it.Pinned) n++; return n; } } }

    /// <summary>
    /// 记录一次剪贴板新内容。行为：
    ///   · 文本超长时按上限截断后入库（复制回去的也是截断文本，教程已说明）；
    ///   · 与既有条目相同 → 该条移到其所在组最前并刷新时间，条目总数不变；
    ///   · 全新文本 → 未固定条目插入「固定组之后、未固定组最前」，随后对未固定组做上限淘汰。
    /// 返回 true 表示结构发生了变化。
    /// </summary>
    public bool AddOrUpdate(string rawText)
    {
        string text = rawText.Length > _maxChars ? rawText[.._maxChars] : rawText;
        bool changed;
        lock (_gate)
        {
            int existing = FindIndex(text);
            if (existing >= 0)
            {
                var item = _items[existing];
                _items.RemoveAt(existing);
                item.CreatedAt = DateTime.Now;
                InsertInGroup(item);
                changed = true;
            }
            else
            {
                // 新条目是未固定的：插到「固定组之后、未固定组最前」，保持固定条目置顶不被冲走。
                int insertAt = 0;
                while (insertAt < _items.Count && _items[insertAt].Pinned) insertAt++;
                _items.Insert(insertAt, new ClipboardItem
                {
                    Text = text,
                    Pinned = false,
                    CreatedAt = DateTime.Now,
                });
                // 新条目已就位，淘汰只可能发生在未固定组的尾部。
                EvictOverflowUnpinned();
                changed = true;
            }
            if (changed) Version++;
        }
        if (changed) RaiseChanged();
        return changed;
    }

    /// <summary>切换固定状态；切换后条目在「固定在前」的排序规则下移动位置。返回切换后的状态。</summary>
    public bool TogglePin(string text)
    {
        bool nowPinned;
        lock (_gate)
        {
            int idx = FindIndex(text);
            if (idx < 0) return false;
            var item = _items[idx];
            _items.RemoveAt(idx);
            item.Pinned = !item.Pinned;
            InsertInGroup(item);
            if (!item.Pinned) EvictOverflowUnpinned(); // 取消固定后可能超出未固定上限
            nowPinned = item.Pinned;
            Version++;
        }
        RaiseChanged();
        return nowPinned;
    }

    /// <summary>删除指定条目。返回是否存在并删除。</summary>
    public bool Remove(string text)
    {
        bool removed;
        lock (_gate)
        {
            int idx = FindIndex(text);
            removed = idx >= 0;
            if (removed)
            {
                _items.RemoveAt(idx);
                Version++;
            }
        }
        if (removed) RaiseChanged();
        return removed;
    }

    /// <summary>
    /// 一键清空：移除所有未固定条目，固定条目原样保留。返回清除的条数。
    /// </summary>
    public int ClearUnpinned()
    {
        int removed;
        lock (_gate)
        {
            removed = _items.RemoveAll(it => !it.Pinned);
            if (removed > 0) Version++;
        }
        if (removed > 0) RaiseChanged();
        return removed;
    }

    /// <summary>当前展示顺序的只读快照（固定在前，组内新→旧）。</summary>
    public List<ClipboardItem> Snapshot()
    {
        lock (_gate) return new List<ClipboardItem>(_items);
    }

    // ---- 持久化 ----

    private const string JsonFieldText = "t";
    private const string JsonFieldPinned = "p";
    private const string JsonFieldTime = "ts";

    public string Serialize()
    {
        lock (_gate)
        {
            var rows = _items.Select(it => new Dictionary<string, object?>
            {
                [JsonFieldText] = it.Text,
                [JsonFieldPinned] = it.Pinned,
                [JsonFieldTime] = it.CreatedAt.ToString("O"),
            });
            return JsonSerializer.Serialize(rows);
        }
    }

    /// <summary>从 JSON 恢复；格式不合法时静默得到空库（首启 / 数据损坏均走此路径）。</summary>
    public void LoadFromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var loaded = new List<ClipboardItem>();
            foreach (var row in doc.RootElement.EnumerateArray())
            {
                string text = row.TryGetProperty(JsonFieldText, out var t) && t.ValueKind == JsonValueKind.String
                    ? t.GetString() ?? "" : "";
                if (text.Length == 0) continue;
                bool pinned = row.TryGetProperty(JsonFieldPinned, out var p) && p.ValueKind == JsonValueKind.True;
                DateTime time = row.TryGetProperty(JsonFieldTime, out var ts) && ts.ValueKind == JsonValueKind.String
                    && DateTime.TryParse(ts.GetString(), out var parsed) ? parsed : DateTime.Now;
                loaded.Add(new ClipboardItem { Text = text, Pinned = pinned, CreatedAt = time });
            }

            lock (_gate)
            {
                _items.Clear();
                // 恢复顺序：固定在前、组内新→旧，与运行期排序规则一致。
                foreach (var it in loaded.Where(i => i.Pinned).OrderByDescending(i => i.CreatedAt)) _items.Add(it);
                foreach (var it in loaded.Where(i => !i.Pinned).OrderByDescending(i => i.CreatedAt))
                {
                    if (_items.Count(i2 => !i2.Pinned) >= _maxUnpinned) break; // 超上限的历史直接丢弃
                    _items.Add(it);
                }
                Version++;
            }
            RaiseChanged();
        }
        catch (JsonException)
        {
            // 损坏数据按空库处理，不让插件加载失败。
        }
    }

    // ---- 内部 ----

    private int FindIndex(string text)
    {
        for (int i = 0; i < _items.Count; i++)
            if (string.Equals(_items[i].Text, text, StringComparison.Ordinal))
                return i;
        return -1;
    }

    /// <summary>按「固定在前，组内新→旧」把条目插到正确位置（CreatedAt 用于稳定排序）。</summary>
    private void InsertInGroup(ClipboardItem item)
    {
        int insertAt = 0;
        if (!item.Pinned)
        {
            while (insertAt < _items.Count && _items[insertAt].Pinned) insertAt++;
        }
        while (insertAt < _items.Count && _items[insertAt].Pinned == item.Pinned
               && _items[insertAt].CreatedAt >= item.CreatedAt)
        {
            insertAt++;
        }
        _items.Insert(insertAt, item);
    }

    /// <summary>未固定条目超出上限时从组尾（最旧）淘汰；固定条目永不淘汰。</summary>
    private void EvictOverflowUnpinned()
    {
        int unpinned = 0;
        for (int i = _items.Count - 1; i >= 0; i--)
            if (!_items[i].Pinned) unpinned++;

        while (unpinned > _maxUnpinned)
        {
            int victim = -1;
            for (int i = _items.Count - 1; i >= 0; i--)
            {
                if (!_items[i].Pinned) { victim = i; break; }
            }
            if (victim < 0) break;
            _items.RemoveAt(victim);
            unpinned--;
        }
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); }
        catch { // 订阅方异常不反噬存储
        }
    }
}
