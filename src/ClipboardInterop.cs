using System.Runtime.InteropServices;

namespace NpsClipboard;

/// <summary>
/// Win32 剪贴板互操作：读写 CF_UNICODETEXT 文本。
/// 直接走 user32 裸 API，不依赖 WinForms/WPF 的 Clipboard —— 它们要求调用线程是 STA，
/// 而本插件的调用方（监听线程、宿主回调线程）套间不确定；裸 API 对线程套间没有要求。
///
/// 剪贴板是全系统独占资源，本类遵守三条纪律：
///   · OpenClipboard 成功后必须 CloseClipboard —— try/finally 覆盖所有返回与异常路径；
///   · OpenClipboard 返回 false 即放弃，不重试不等待 —— 下一次 WM_CLIPBOARDUPDATE 会再给机会，
///     循环等待只会同时拖住自己的线程和正持有剪贴板的写入方；
///   · 持有期间只做「把内容拷进托管堆」这一件事，查重 / 入库 / 持久化一律在 Close 之后。
/// </summary>
internal static class ClipboardInterop
{
    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;

    /// <summary>读取剪贴板文本。打开失败 / 无文本 / 空内容返回 false。</summary>
    public static bool ReadText(out string text)
    {
        text = ReadOnce();
        return text.Length > 0;
    }

    /// <summary>单次读取，不重试。拿不到（占用失败 / 格式不符 / 空内容）返回空串。</summary>
    private static string ReadOnce()
    {
        if (!OpenClipboard(IntPtr.Zero)) return "";
        string raw;
        try
        {
            if (!IsClipboardFormatAvailable(CF_UNICODETEXT)) return "";
            IntPtr handle = GetClipboardData(CF_UNICODETEXT);
            if (handle == IntPtr.Zero) return "";

            IntPtr ptr = GlobalLock(handle);
            if (ptr == IntPtr.Zero) return "";
            try
            {
                nuint bytes = GlobalSize(handle);
                // 数据保证以 '\0' 结尾；按实际块大小拷出。
                int charCount = (int)Math.Min(bytes / 2, int.MaxValue / 2 - 1);
                if (charCount <= 0) return "";
                // 持有剪贴板期间的唯一工作：把字节拷进托管堆。
                raw = Marshal.PtrToStringUni(ptr, charCount) ?? "";
            }
            finally
            {
                GlobalUnlock(handle);
            }
        }
        finally
        {
            CloseClipboard();
        }

        // 已不持有剪贴板：修剪内存块按 2 字节对齐带出的尾部 '\0'。
        int nullAt = raw.IndexOf('\0');
        return nullAt >= 0 ? raw[..nullAt] : raw;
    }

    /// <summary>把文本写入剪贴板（覆盖式）。打开失败即放弃，返回 false。</summary>
    public static bool WriteText(string text)
    {
        if (!OpenClipboard(IntPtr.Zero)) return false;
        try
        {
            EmptyClipboard();
            int bytes = (text.Length + 1) * 2;
            IntPtr handle = GlobalAlloc(GMEM_MOVEABLE, (nuint)bytes);
            if (handle == IntPtr.Zero) return false;

            IntPtr ptr = GlobalLock(handle);
            if (ptr == IntPtr.Zero)
            {
                GlobalFree(handle);
                return false;
            }
            try
            {
                Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
                Marshal.WriteInt16(ptr, text.Length * 2, 0); // '\0' 结尾
            }
            finally
            {
                GlobalUnlock(handle);
            }

            // 成功后所有权移交系统，不再 GlobalFree；失败则自己回收。
            if (SetClipboardData(CF_UNICODETEXT, handle) == IntPtr.Zero)
            {
                GlobalFree(handle);
                return false;
            }
            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll")]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint uFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern nuint GlobalSize(IntPtr hMem);
}
