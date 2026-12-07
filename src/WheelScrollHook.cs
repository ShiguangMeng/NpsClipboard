using System.Runtime.InteropServices;
using SkiaSharp;

namespace NpsClipboard;

/// <summary>
/// 低层鼠标钩子：详情页展开期间接管悬浮在其上的滚轮，滚动历史列表。
///
/// ★ 为什么必须自己装钩子 ★
/// 宿主插件契约不向插件转发滚轮消息（IDetailPage 只有 MouseDown / Move / Up / Leave），
/// 契约内没有滚轮出口，只能由插件在自己进程内装 WH_MOUSE_LL（低层钩子回调在本进程执行）。
///
/// ★ 接管范围严格受限 ★
/// 只有同时满足「详情页目标矩形新鲜（≤500ms 前还在上报，收起后自动失效）」
/// 且「光标落在详情页屏幕矩形内」且「光标处收鼠标输入的窗口确实是岛体」三条，
/// 滚轮才被截获转为列表滚动；其余一律原样放行。
///
/// ★ 钩子回调绝不做重活 ★
/// 低层钩子位于系统鼠标输入路径上，回调慢直接表现为鼠标发涩。
/// 回调只做「判位置 → 投一条消息」，滚动落地在钩子线程消息循环里完成。
///
/// ★ 生命周期（宿主可回收 ALC 的硬约束）★
/// 钩子回调委托用 GCHandle 钉住到 Dispose；Dispose 后钩子线程确定性地退出，
/// 杜绝「ALC 已卸载而钩子仍指向旧程序集代码」的悬空状态。
/// </summary>
internal sealed class WheelScrollHook : IDisposable
{
    private const string IslandWindowClass = "NotchPeninsulaClass";
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_QUIT = 0x0012;
    private const uint WM_APP_SCROLL_TICK = 0x8000; // WM_APP 段，语义只在本线程有效
    private const int HookThreadJoinMs = 1000;

    /// <summary>详情页矩形上报的新鲜期：收起后 Draw 不再被调用，超过此时长自动放行滚轮。</summary>
    public const int StaleAfterMs = 500;

    private readonly Action<int> _applyRows;
    private readonly Func<long> _nowTick;

    private Thread? _thread;
    private uint _threadId;
    private IntPtr _hook;
    private HookProc? _hookProc;
    private GCHandle _hookProcKeepAlive;
    private volatile bool _running;
    private volatile IntPtr _islandWindow;

    // 详情页屏幕矩形快照（引用赋值原子，渲染线程每帧替换）；钩子线程只读。
    private volatile Snapshot? _snapshot;

    private sealed class Snapshot
    {
        public SKRectI Rect;
        public long Stamp;
    }

    public WheelScrollHook(Action<int> applyRows)
    {
        _applyRows = applyRows;
        _nowTick = () => Environment.TickCount64;
    }

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    public void Start()
    {
        if (_thread is not null) return;
        _running = true;
        _thread = new Thread(ThreadMain)
        {
            IsBackground = true,
            Name = "NpsClipboard.WheelHook",
        };
        _thread.Start();
    }

    /// <summary>
    /// 渲染线程每帧调用（详情页 Draw 末尾）：上报详情页的岛内逻辑矩形，内部换算成屏幕物理坐标。
    /// 传 null 即清除（换算失败时不接管任何滚轮）。
    /// </summary>
    public void ReportDetailRect(SKRect? islandRect)
    {
        if (islandRect is null || !TryGetIslandMap(out double scale, out double ox, out double oy))
        {
            _snapshot = null;
            return;
        }

        var r = islandRect.Value;
        var screen = new SKRectI(
            (int)Math.Round(ox + r.Left * scale), (int)Math.Round(oy + r.Top * scale),
            (int)Math.Round(ox + r.Right * scale), (int)Math.Round(oy + r.Bottom * scale));
        _snapshot = new Snapshot { Rect = screen, Stamp = Environment.TickCount64 };
    }

    /// <summary>取岛体窗口的 DPI 缩放与屏幕原点；窗口不存在返回 false。</summary>
    private bool TryGetIslandMap(out double scale, out double originX, out double originY)
    {
        scale = 1.0;
        originX = originY = 0;
        IntPtr island = _islandWindow;
        if (island == IntPtr.Zero || !GetWindowRect(island, out var win)) return false;

        uint dpi = GetDpiForWindow(island);
        scale = dpi > 0 ? dpi / 96.0 : 1.0;   // 宿主 Per-Monitor V2：物理尺寸 = 逻辑尺寸 × 缩放
        originX = win.left;
        originY = win.top;
        return true;
    }

    public void Dispose()
    {
        _running = false;
        try
        {
            if (_threadId != 0) PostThreadMessageW(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }
        catch { }

        try { _thread?.Join(HookThreadJoinMs); } catch { }
        _thread = null;
        _threadId = 0;
        _hook = IntPtr.Zero;
        if (_hookProcKeepAlive.IsAllocated) _hookProcKeepAlive.Free();
        _snapshot = null;
    }

    // ── 路由判定（纯函数，internal 供自检验证） ──────────────────────────

    /// <summary>
    /// 滚轮路由：详情页快照新鲜且光标在其矩形内 → 接管滚动；否则放行。
    /// </summary>
    internal static bool ShouldCapture(long nowTick, int x, int y, SKRectI rect, long stamp)
        => nowTick - stamp <= StaleAfterMs && rect.Contains(x, y);

    // ── 钩子线程 ────────────────────────────────────────────────────────

    private void ThreadMain()
    {
        _threadId = GetCurrentThreadId();
        _hookProc = OnMouseEvent;

        _hook = SetWindowsHookExW(WH_MOUSE_LL, _hookProc, GetModuleHandleW(null), 0);
        if (_hook == IntPtr.Zero)
        {
            _running = false;
            return;
        }

        // 后台节拍刷新岛体窗口句柄（岛体重启后自动恢复换算基准）。
        while (_running)
        {
            IntPtr found = FindWindowW(IslandWindowClass, null);
            _islandWindow = found != IntPtr.Zero && IsWindow(found) ? found : IntPtr.Zero;

            if (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == WM_APP_SCROLL_TICK)
                {
                    int rows = msg.lParam.ToInt32();
                    if (rows != 0)
                    {
                        try { _applyRows(rows); } catch { }
                    }
                    continue;   // 自定义消息不派发
                }
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }

            // 无消息时短暂让渡：节拍刷新不追求即时，拿到消息优先。
            if (WaitMessage()) { /* 立即回到 GetMessage */ }
            else Thread.Sleep(200);
        }

        if (_hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
    }

    /// <summary>
    /// 钩子回调：位于系统鼠标输入路径上，只做「判位置 + 投递」，任何异常都必须吞掉。
    /// </summary>
    private IntPtr OnMouseEvent(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0 && wParam.ToInt32() == WM_MOUSEWHEEL)
            {
                var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                short delta = (short)((data.mouseData >> 16) & 0xFFFF); // HIWORD 有符号滚轮档数
                if (delta != 0)
                {
                    var snap = _snapshot;
                    if (snap is not null &&
                        ShouldCapture(Environment.TickCount64, data.pt.x, data.pt.y, snap.Rect, snap.Stamp) &&
                        _islandWindow != IntPtr.Zero &&
                        WindowFromPoint(data.pt.x, data.pt.y) == _islandWindow)
                    {
                        int dir = delta > 0 ? 1 : -1;
                        // 滚轮向下（delta<0）= 视口向列表深处（更旧记录）滚动 = 偏移量增加；
                        // SubmitWheelRows 的正数即「偏移量增加」方向，故取反投递。
                        PostThreadMessageW(_threadId, WM_APP_SCROLL_TICK, IntPtr.Zero, (IntPtr)(-dir));
                        return new IntPtr(1);   // 吃掉：不传给目标窗口
                    }
                }
            }
        }
        catch { }

        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    // ---- Win32 ----

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public nuint wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    private const int WH_MOUSE_LL = 14;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WaitMessage();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessageW(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindowW(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    private static IntPtr WindowFromPoint(int x, int y) => WindowFromPoint(new POINT { x = x, y = y });
}
