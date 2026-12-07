using NotchPeninsula;
using SkiaSharp;

namespace NpsClipboard;

/// <summary>
/// 字体解析器：直接用宿主的字体，插件不自带任何字体文件。
/// 每次现取、绝不缓存 —— 宿主换字体会 Dispose 旧字体面，缓存下来就是 use-after-dispose；
/// 借来的字体面也绝不能 Dispose（进程级共享资源）。
/// </summary>
internal static class PluginFont
{
    /// <summary>借一个当前可用的字体面；拿不到时返回 null，调用方保持 Skia 默认字体。</summary>
    public static SKTypeface? Resolve()
    {
        try { return FontConfig.Normal; }   // 与岛上其余文字同一套
        catch { }                           // 旧宿主没有 FontConfig 这个类型 → 降级
        try { return FontConfig.Fallback; }
        catch { return null; }
    }

    /// <summary>半粗字重（标题类文字用），铁律与 <see cref="Resolve"/> 相同。</summary>
    public static SKTypeface? ResolveSemiBold()
    {
        try { return FontConfig.SemiBold; }
        catch { }
        return Resolve();
    }
}
