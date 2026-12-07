using NotchPeninsula.Plugins;
using SkiaSharp;

namespace NpsClipboard;

/// <summary>
/// 历史面板：固定显示 4 行 + 滚动（底部 ▲▼ 逐行步进 / 列表区按住拖动），单击行把该条复制回剪贴板，
/// 每行带固定（图钉）与删除（×）按钮，标题行带一键清空（固定条目保留）。
///
/// 交互通道划分（两条通道并存，必须划清地盘）：
///   · HitTest / OnAction —— 只负责按钮（清空 / 翻页 / 图钉 / 删除）；宿主在按下瞬间即派发点击。
///   · OnMouseDown / Move / Up —— 列表区按下后位移超阈值进入拖动滚动；
///     单击行的判定放在抬起时（未拖动、位移小、不在按钮区）——这样「按下-拖动-松手」不会被当成复制。
///     行主体在 HitTest 里返回 None，自动从点击通道摘出，不会双重触发。
/// 排版恒按目标尺寸（LayoutW × LayoutH）计算，绘制时整体缩放对齐当前 rect（展开 / 收起动画期间 rect 是插值值）。
/// </summary>
internal sealed class HistoryDetailPage : IDetailPage
{
    // ---- 目标坐标系常量（原点 = 面板左上角） ----
    public const float LayoutW = 380f;
    public const float LayoutH = 248f;

    private const float HeaderH = 40f;
    private const float RowH = 44f;
    private const int VisibleRows = 4;
    private const float ListTop = HeaderH;                 // 40
    private const float ListBottom = ListTop + RowH * VisibleRows; // 216
    private const float ListH = ListBottom - ListTop;

    private const float RowX = 8f;
    private const float RowW = LayoutW - 16f;              // 364
    private const float PinBtnX = 12f;
    private const float PinBtnW = 22f;
    private const float DelBtnX = LayoutW - 12f - 22f;     // 346
    private const float DelBtnW = 22f;
    private const float TimeX = 40f;
    private const float PreviewX = 86f;
    private const float PreviewRight = DelBtnX - 8f;       // 338

    private static readonly SKRect ClearBtnRect = new(LayoutW - 12f - 56f, 8f, LayoutW - 12f, 32f); // 312..368
    private static readonly SKRect UpBtnRect = new(316f, 220f, 340f, 244f);
    private static readonly SKRect DownBtnRect = new(344f, 220f, 368f, 244f);

    private const long FlashDurationMs = 1200;
    private const float DragThreshold = 5f;

    private readonly ClipboardStore _store;
    private readonly Func<string, bool> _copyToClipboard;
    private readonly Action<string, string> _postReminder;

    private float _scrollOffset;
    private bool _pressed;
    private bool _dragging;
    private float _lastY;
    private float _movedDist;
    private volatile int _hoverRow = -1;

    private string _flashText = "";
    private long _flashTick;

    // 滚轮钩子线程投递的待吸收滚动档数；只在渲染线程的 Draw 里吸收并清零，
    // 保证 _scrollOffset 的全部写操作都在渲染线程，无需加锁。
    private int _pendingWheelRows;

    /// <summary>滚轮钩子线程调用：投递 n 档滚动（+1 = 视口向列表深处 / 更旧记录，-1 = 向顶部），Draw 时生效。</summary>
    internal void SubmitWheelRows(int rows) => Interlocked.Add(ref _pendingWheelRows, rows);

    /// <summary>
    /// 渲染线程每帧 Draw 末尾回调（可空）：上报详情页当前帧的岛内逻辑矩形，
    /// 供滚轮钩子换算屏幕坐标做悬浮判定。收起后不再被调用，钩子侧按新鲜期自动放行。
    /// </summary>
    internal Action<SKRect>? DetailRectReporter;

    public HistoryDetailPage(
        ClipboardStore store,
        Func<string, bool> copyToClipboard,
        Action<string, string> postReminder)
    {
        _store = store;
        _copyToClipboard = copyToClipboard;
        _postReminder = postReminder;
    }

    /// <summary>复制成功后的行内高亮反馈（由入口类在复制路径上触发）。</summary>
    public void Flash(string text)
    {
        _flashText = text;
        _flashTick = Environment.TickCount64;
    }

    /// <summary>验证工程读取当前滚动位置用；运行时逻辑不依赖它。</summary>
    internal float TestOnly_ScrollOffset => _scrollOffset;

    // 鼠标移开 3 秒自动收起：给「复制后去别处粘贴」留一点余量，又不会久挂不收。
    TimeSpan IDetailPage.AutoCollapseDelay => TimeSpan.FromSeconds(3);

    public float MeasureWidth() => LayoutW;
    public float MeasureHeight() => LayoutH;

    // ---- 命中：只有按钮走点击通道 ----

    public WidgetHit HitTest(float x, float y, SKRect rect)
    {
        // 展开 / 收起动画期间 rect 是插值尺寸，命中直接不响应，避免误触。
        if (rect.Height < LayoutH - 2f) return WidgetHit.None;
        if (x < 0 || y < 0 || x > LayoutW || y > LayoutH) return WidgetHit.None;

        if (ClearBtnRect.Contains(x, y)) return new WidgetHit("clear");
        if (UpBtnRect.Contains(x, y)) return new WidgetHit("up");
        if (DownBtnRect.Contains(x, y)) return new WidgetHit("down");

        int row = VisibleRowFromY(y);
        if (row >= 0)
        {
            if (x >= PinBtnX && x <= PinBtnX + PinBtnW) return new WidgetHit("pin:" + row);
            if (x >= DelBtnX && x <= DelBtnX + DelBtnW) return new WidgetHit("del:" + row);
        }
        return WidgetHit.None; // 行主体：走鼠标事件通道（拖动滚动 / 单击复制）
    }

    public void OnAction(string? action, float x, float y)
    {
        if (string.IsNullOrEmpty(action)) return;
        var snap = _store.Snapshot();

        switch (action)
        {
            case "clear":
            {
                int removed = _store.ClearUnpinned();
                int kept = _store.PinnedCount;
                _postReminder("剪贴板历史",
                    removed > 0 ? $"已清空 {removed} 条记录，固定的 {kept} 条保留" : "没有可清空的未固定记录");
                break;
            }
            case "up": ScrollBy(-RowH); break;
            case "down": ScrollBy(RowH); break;
            default:
            {
                int sep = action.IndexOf(':');
                if (sep < 1 || !int.TryParse(action[(sep + 1)..], out int row)) return;
                if (row < 0 || row >= snap.Count) return;
                if (action.StartsWith("pin:", StringComparison.Ordinal))
                    _store.TogglePin(snap[row].Text);
                else if (action.StartsWith("del:", StringComparison.Ordinal))
                    _store.Remove(snap[row].Text);
                break;
            }
        }
    }

    // ---- 鼠标事件：列表区的拖动滚动与单击复制 ----

    public void OnMouseDown(float x, float y)
    {
        if (y < ListTop || y >= ListBottom) return;
        _pressed = true;
        _dragging = false;
        _lastY = y;
        _movedDist = 0f;
    }

    public void OnMouseMove(float x, float y)
    {
        _hoverRow = (y >= ListTop && y < ListBottom) ? VisibleRowFromY(y) : -1;

        if (!_pressed) return;
        float dy = y - _lastY;
        _lastY = y;
        _movedDist += Math.Abs(dy);
        if (_movedDist > DragThreshold) _dragging = true;
        if (_dragging)
        {
            _scrollOffset = ClampScroll(_scrollOffset - dy);
        }
    }

    public void OnMouseUp(float x, float y)
    {
        bool wasClick = _pressed && !_dragging;
        _pressed = false;
        _dragging = false;
        if (!wasClick) return;
        if (y < ListTop || y >= ListBottom) return;
        if (IsOverButton(x, y)) return; // 按钮的点击已由点击通道处理，不能在这里再复制一条

        int row = VisibleRowFromY(y);
        var snap = _store.Snapshot();
        if (row < 0 || row >= snap.Count) return;

        string text = snap[row].Text;
        if (_copyToClipboard(text))
        {
            Flash(text);
        }
        else
        {
            _postReminder("剪贴板历史", "复制失败：剪贴板被其他程序占用");
        }
    }

    public void OnMouseLeave()
    {
        _hoverRow = -1;
        _pressed = false;
        _dragging = false;
    }

    // ---- 绘制 ----

    public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
    {
        if (frame.Alpha == 0)
        {
            Interlocked.Exchange(ref _pendingWheelRows, 0); // 不可见时丢弃残留滚动，避免下次展开跳变
            return;
        }

        // 吸收滚轮钩子线程投递的滚动（每档滚一行），随后与 ▲▼ / 拖动共用同一偏移量。
        int wheelRows = Interlocked.Exchange(ref _pendingWheelRows, 0);
        if (wheelRows != 0) ScrollBy(wheelRows * RowH);

        var snap = _store.Snapshot();
        _scrollOffset = ClampScroll(_scrollOffset);

        // 按目标尺寸排版，再整体缩放对齐当前 rect（弹簧动画期间 rect 是插值值）。
        float scale = Math.Min(rect.Height / LayoutH, Math.Min(rect.Width / LayoutW, 1f));
        canvas.Save();
        canvas.Translate(rect.MidX, rect.MidY);
        canvas.Scale(scale);
        canvas.Translate(-LayoutW / 2f, -LayoutH / 2f);
        try
        {
            DrawHeader(canvas, frame, snap.Count);
            DrawList(canvas, frame, snap);
            DrawFooter(canvas, frame, snap.Count);
        }
        finally
        {
            canvas.Restore();
        }

        DetailRectReporter?.Invoke(rect);
    }

    private void DrawHeader(SKCanvas canvas, WidgetFrame frame, int count)
    {
        byte a = frame.Alpha;
        // 标题在左上、清空按钮在右上：各自按自己身后的底色取色（玻璃下左右可能是两种亮度）
        var text = frame.Theme.TextColor.WithAlpha(a);
        var sub = PluginTone.ColorFor(canvas, ClearBtnRect, frame.Theme.SubTextColor, sub: true).WithAlpha(a);

        using var title = new SKPaint
        {
            IsAntialias = true,
            TextSize = 13.5f,
            Typeface = PluginFont.ResolveSemiBold(),
            Color = text,
        };
        PluginTone.DrawText(canvas, frame.Theme, "剪贴板历史", 12f, 25f, title);

        // 清空按钮：圆角描边 + 文本，一键移除全部未固定条目。
        using var btnStroke = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.2f,
            Color = sub,
        };
        var btn = new SKRoundRect(ClearBtnRect, 12f, 12f);
        canvas.DrawRoundRect(btn, btnStroke);
        using var btnText = new SKPaint
        {
            IsAntialias = true,
            TextSize = 11.5f,
            Typeface = PluginFont.Resolve(),
            Color = sub,
            TextAlign = SKTextAlign.Center,
        };
        PluginTone.DrawText(canvas, frame.Theme, "清空", ClearBtnRect.MidX, 24f, btnText, sub: true);
    }

    private void DrawList(SKCanvas canvas, WidgetFrame frame, List<ClipboardItem> snap)
    {
        byte a = frame.Alpha;
        long now = Environment.TickCount64;
        bool flashActive = now - _flashTick < FlashDurationMs;

        canvas.Save();
        canvas.ClipRect(new SKRect(0f, ListTop, LayoutW, ListBottom));

        if (snap.Count == 0)
        {
            using var empty = new SKPaint
            {
                IsAntialias = true,
                TextSize = 12f,
                Typeface = PluginFont.Resolve(),
                Color = frame.Theme.SubTextColor.WithAlpha((byte)(a * 3 / 4)),
                TextAlign = SKTextAlign.Center,
            };
            PluginTone.DrawText(canvas, frame.Theme, "暂无记录 · 复制任意文本后会出现在这里",
                LayoutW / 2f, ListTop + ListH / 2f + 4f, empty, sub: true);
        }
        else
        {
            int firstRow = (int)(_scrollOffset / RowH);
            int lastRow = Math.Min(snap.Count, firstRow + VisibleRows + 1);
            for (int i = firstRow; i < lastRow; i++)
            {
                float itemY = ListTop + i * RowH - _scrollOffset;
                DrawRow(canvas, frame, snap[i], itemY, i == _hoverRow,
                    flashActive && snap[i].Text == _flashText, now);
            }
        }
        canvas.Restore();

        DrawScrollbar(canvas, frame, snap.Count);
    }

    private void DrawRow(SKCanvas canvas, WidgetFrame frame, ClipboardItem item, float itemY, bool hovered, bool flashed, long now)
    {
        byte a = frame.Alpha;
        // 每一行按自己那条的底色取色：上方一行压在浅色缩略图上、下方一行压在深色壁纸上都能看清
        var rowRect = new SKRect(RowX, itemY + 2f, RowX + RowW, itemY + RowH - 2f);
        var sub = PluginTone.ColorFor(canvas, rowRect, frame.Theme.SubTextColor, sub: true).WithAlpha(a);
        var text = frame.Theme.TextColor.WithAlpha(a);
        float flashFade = flashed ? 1f - (now - _flashTick) / (float)FlashDurationMs : 0f;

        // 行背景：常态极淡；悬停加深；刚复制成功的行叠加绿色渐隐。
        var bgColor = frame.Theme.TextColor.WithAlpha((byte)(hovered ? 26 : 12));
        using (var bg = new SKPaint { IsAntialias = true, Color = bgColor })
        {
            canvas.DrawRoundRect(new SKRoundRect(new SKRect(RowX, itemY + 2f, RowX + RowW, itemY + RowH - 2f), 8f, 8f), bg);
        }
        if (flashFade > 0f)
        {
            using var flashPaint = new SKPaint
            {
                IsAntialias = true,
                Color = new SKColor(76, 200, 120).WithAlpha((byte)(90 * flashFade)),
            };
            canvas.DrawRoundRect(new SKRoundRect(new SKRect(RowX, itemY + 2f, RowX + RowW, itemY + RowH - 2f), 8f, 8f), flashPaint);
        }

        // 固定条目：左侧琥珀强调条 + 实心图钉；未固定为空心。
        var pinRect = new SKRect(PinBtnX, itemY, PinBtnX + PinBtnW, itemY + RowH);
        var pinColor = item.Pinned
            ? PluginTone.AccentColor(canvas, pinRect, new SKColor(255, 176, 32).WithAlpha(a))
            : sub;
        if (item.Pinned)
        {
            var barRect = new SKRect(RowX + 3f, itemY + 9f, RowX + 5.5f, itemY + RowH - 9f);
            using var accent = new SKPaint
            {
                IsAntialias = true,
                Color = PluginTone.AccentColor(canvas, barRect, new SKColor(255, 176, 32).WithAlpha(a)),
            };
            canvas.DrawRect(barRect, accent);
        }
        DrawPin(canvas, PinBtnX + PinBtnW / 2f, itemY + RowH / 2f, item.Pinned, pinColor);

        // 复制时间（HH:mm）
        using (var time = new SKPaint
        {
            IsAntialias = true,
            TextSize = 10.5f,
            Typeface = PluginFont.Resolve(),
            Color = sub,
        })
        {
            PluginTone.DrawText(canvas, frame.Theme, item.CreatedAt.ToString("HH:mm"), TimeX, itemY + 26f, time, sub: true);
        }

        // 内容预览：单行省略
        string preview = item.Text.Replace("\r", " ").Replace("\n", " ").Trim();
        float maxWidth = PreviewRight - PreviewX;
        using (var prev = new SKPaint
        {
            IsAntialias = true,
            TextSize = 12.5f,
            Typeface = PluginFont.Resolve(),
            Color = text,
        })
        {
            PluginTone.DrawText(canvas, frame.Theme, Ellipsize(prev, preview, maxWidth), PreviewX, itemY + 27f, prev);
        }

        // 删除按钮 ×
        var delRect = new SKRect(DelBtnX, itemY, DelBtnX + DelBtnW, itemY + RowH);
        using (var del = new SKPaint
        {
            IsAntialias = true,
            StrokeWidth = 1.5f,
            Color = PluginTone.ColorFor(canvas, delRect, frame.Theme.SubTextColor, sub: true).WithAlpha(a),
        })
        {
            float cx = DelBtnX + DelBtnW / 2f, cy = itemY + RowH / 2f;
            canvas.DrawLine(cx - 4f, cy - 4f, cx + 4f, cy + 4f, del);
            canvas.DrawLine(cx - 4f, cy + 4f, cx + 4f, cy - 4f, del);
        }
    }

    private void DrawScrollbar(SKCanvas canvas, WidgetFrame frame, int count)
    {
        float contentH = count * RowH;
        if (contentH <= ListH) return;
        byte a = frame.Alpha;
        float thumbH = Math.Max(24f, ListH * ListH / contentH);
        float thumbY = ListTop + (_scrollOffset / (contentH - ListH)) * (ListH - thumbH);
        var thumbRect = new SKRect(LayoutW - 5f, thumbY, LayoutW - 2f, thumbY + thumbH);
        using var bar = new SKPaint
        {
            IsAntialias = true,
            Color = PluginTone.ColorFor(canvas, thumbRect, frame.Theme.TextColor).WithAlpha((byte)(a / 4)),
        };
        canvas.DrawRoundRect(new SKRoundRect(thumbRect, 1.5f, 1.5f), bar);
    }

    private void DrawFooter(SKCanvas canvas, WidgetFrame frame, int count)
    {
        byte a = frame.Alpha;
        var sub = frame.Theme.SubTextColor.WithAlpha(a);

        using var info = new SKPaint
        {
            IsAntialias = true,
            TextSize = 11f,
            Typeface = PluginFont.Resolve(),
            Color = sub,
        };
        PluginTone.DrawText(canvas, frame.Theme, $"{count} 条 · 固定 {_store.PinnedCount}", 12f, 237f, info, sub: true);

        float maxScroll = MaxScroll(count);
        DrawArrow(canvas, UpBtnRect.MidX, UpBtnRect.MidY, up: true, enabled: _scrollOffset > 0.5f, frame: frame);
        DrawArrow(canvas, DownBtnRect.MidX, DownBtnRect.MidY, up: false, enabled: _scrollOffset < maxScroll - 0.5f, frame: frame);
    }

    private void DrawArrow(SKCanvas canvas, float cx, float cy, bool up, bool enabled, WidgetFrame frame)
    {
        byte a = frame.Alpha;
        byte arrowAlpha = (byte)(enabled ? a : a / 3);
        var arrowRect = new SKRect(cx - 5f, cy - 5f, cx + 5f, cy + 5f);
        var c = PluginTone.ColorFor(canvas, arrowRect, frame.Theme.SubTextColor, sub: true).WithAlpha(arrowAlpha);
        using var fill = new SKPaint { IsAntialias = true, Color = c };
        float dy = up ? 3.5f : -3.5f;
        var tri = new SKPath();
        tri.MoveTo(cx - 5f, cy + dy);
        tri.LineTo(cx + 5f, cy + dy);
        tri.LineTo(cx, cy - dy * 0.9f);
        tri.Close();
        canvas.DrawPath(tri, fill);
    }

    // ---- 工具 ----

    private static void DrawPin(SKCanvas canvas, float cx, float cy, bool filled, SKColor color)
    {
        using var p = new SKPaint
        {
            IsAntialias = true,
            Style = filled ? SKPaintStyle.Fill : SKPaintStyle.Stroke,
            StrokeWidth = 1.3f,
            Color = color,
        };
        canvas.DrawCircle(cx, cy - 2f, 3.2f, p);
        using var stem = new SKPaint
        {
            IsAntialias = true,
            StrokeWidth = 1.3f,
            Color = color,
        };
        canvas.DrawLine(cx, cy + 1.5f, cx, cy + 7f, stem);
    }

    private static string Ellipsize(SKPaint paint, string text, float maxWidth)
    {
        if (paint.MeasureText(text) <= maxWidth) return text;
        while (text.Length > 1 && paint.MeasureText(text + "…") > maxWidth)
            text = text[..^1];
        return text + "…";
    }

    private int VisibleRowFromY(float y)
    {
        if (y < ListTop || y >= ListBottom) return -1;
        return (int)((y - ListTop + _scrollOffset) / RowH);
    }

    private bool IsOverButton(float x, float y)
    {
        if (ClearBtnRect.Contains(x, y) || UpBtnRect.Contains(x, y) || DownBtnRect.Contains(x, y)) return true;
        int row = VisibleRowFromY(y);
        if (row < 0) return false;
        return (x >= PinBtnX && x <= PinBtnX + PinBtnW) || (x >= DelBtnX && x <= DelBtnX + DelBtnW);
    }

    private float MaxScroll(int count) => Math.Max(0f, count * RowH - ListH);

    private float ClampScroll(float value)
    {
        float max = MaxScroll(_store.Count);
        return value < 0f ? 0f : (value > max ? max : value);
    }

    private void ScrollBy(float delta)
    {
        _scrollOffset = ClampScroll(_scrollOffset + delta);
    }
}
