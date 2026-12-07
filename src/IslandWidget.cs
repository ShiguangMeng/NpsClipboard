using NotchPeninsula.Plugins;
using SkiaSharp;

namespace NpsClipboard;

/// <summary>
/// 岛上常驻组件：一枚紧凑的剪贴板图标，仅图标、无预览文字。
/// 上报宽度即图标本体加左右各 1px 呼吸空间，不留多余空白。
/// 图标整体是唯一命中区：左键 / 右键都开合历史面板。
/// </summary>
internal sealed class IslandWidget : IAutoWidthWidget
{
    private const float IconSize = 16f;          // 图标绘制区域（宽 = 高）

    private readonly Action _togglePanel;
    private readonly HistoryDetailPage _detail;

    private IPluginHost? _host;

    /// <param name="togglePanel">左键点击图标时的开合动作（入口类转调 host.ToggleDetailPage）。</param>
    public IslandWidget(Action togglePanel, HistoryDetailPage detail)
    {
        _togglePanel = togglePanel;
        _detail = detail;
    }

    public string Id => NpsClipboardPlugin.PluginId + ".widget";
    public string DisplayName => "剪贴板历史";
    public IDetailPage? DetailPage => _detail;

    /// <summary>
    /// AutoWidth 协议：内容只有一枚固定 16px 的图标，槽位宽由宿主加两侧留白（各 1px）。
    /// 宽度恒定，<see cref="WidthVaries"/> 保持 false，无额外重测开销。
    /// </summary>
    public Box? Layout(float availableHeight) => WidgetKit.Icon(IconSize);

    /// <summary>老协议兜底：宿主只在 <see cref="Layout"/> 抛异常时才会问到它，与 AutoWidth 同口径。</summary>
    public float MeasureWidth(float availableHeight) => WidgetKit.Measure(Layout(availableHeight));

    public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
    {
        if (frame.Alpha == 0) return;

        // 槽位左右各有 AutoPadX 留白，排版以「内容区」为基准（量盒子与画图标同一份口径）。
        var content = WidgetKit.ContentRect(rect);
        canvas.Save();
        try
        {
            // 图标按自己那块底色取色：宿主逐元素网格（实体 / 亚克力 / 液态玻璃都建）
            var line = PluginTone.ColorFor(canvas, content, frame.Theme.TextColor).WithAlpha(frame.Alpha);
            DrawClipboardIcon(canvas, content.Left, content.MidY - IconSize / 2f, IconSize, line);
        }
        finally
        {
            canvas.Restore();
        }
    }

    /// <summary>整块区域命中，左键开合面板。</summary>
    public WidgetHit HitTest(float x, float y, SKRect rect)
        => x >= 0 && x <= rect.Width && y >= 0 && y <= rect.Height
            ? new WidgetHit("open")
            : WidgetHit.None;

    public void OnLeftClick(string? action, float x, float y) => _togglePanel();
    public void OnRightClick() { }

    public void OnActivate(IPluginHost host) => _host = host;
    public void OnDeactivate() { }

    /// <summary>剪贴板形状：圆角板 + 顶部夹片，描边风格，与岛体主题线色一致。</summary>
    private static void DrawClipboardIcon(SKCanvas canvas, float x, float y, float size, SKColor line)
    {
        using var stroke = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.4f,
            Color = line,
        };
        float boardW = size * 0.78f;
        float boardH = size;
        var board = new SKRoundRect(new SKRect(x + (size - boardW) / 2f, y, x + (size + boardW) / 2f, y + boardH), 2.5f, 2.5f);
        canvas.DrawRoundRect(board, stroke);

        using var clipFill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = line };
        float clipW = size * 0.42f;
        float clipH = size * 0.24f;
        var clip = new SKRoundRect(
            new SKRect(x + (size - clipW) / 2f, y - clipH / 2f, x + (size + clipW) / 2f, y + clipH / 2f),
            1.6f, 1.6f);
        canvas.DrawRoundRect(clip, clipFill);
    }
}
