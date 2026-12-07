using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace NpsClipboard;

/// <summary>
/// 剪贴板监听器：message-only 窗口 + AddClipboardFormatListener 接收 WM_CLIPBOARDUPDATE。
///
/// 线程模型（本类是宿主进程稳定性的关键，约束如下）：
///   · 窗口线程只做一件事——把「有剪贴板更新」投进队列后立即返回（微秒级），
///     绝不在窗口线程读剪贴板或做任何可能阻塞的工作。读文本与入库由专用工作线程串行处理，
///     且工作线程固定延迟 150ms 再读：WM_CLIPBOARDUPDATE 到达时写入方可能仍在
///     SetClipboardData 之后、CloseClipboard 之前，此刻读取必然与写入方撞车。
///     这样 Dispose 的 PostMessage(WM_APP_QUIT) 必然被及时处理，线程必然快速退出 ——
///     宿主卸载插件时可回收 ALC 要求「线程已脱离」，窗口线程长时间滞留会导致
///     ALC 回收后 native 窗口过程指向已卸载代码，下一次剪贴板更新即触发 coreclr 访问冲突。
///   · 窗口类名带进程内唯一后缀：每实例注册自己的类，绝不沿用旧实例（旧 ALC）的
///     WndProc，杜绝热重载后跨程序集的悬空函数指针。
///   · WndProc 委托用 GCHandle 显式钉住到 Dispose，防止「窗口仍在而委托已被 GC」的窗口期。
/// </summary>
internal sealed class ClipboardMonitor : IDisposable
{
    // WM_CLIPBOARDUPDATE 由系统定义；WM_APP_QUIT 是自己的退出指令。
    private const uint WM_CLIPBOARDUPDATE = 0x031D;
    private const uint WM_APP_QUIT = 0x8000; // WM_APP 段，语义只在本窗口内有效

    private const string WindowClassPrefix = "NpsClipboard_MonitorWnd_";
    private const int WindowThreadJoinMs = 2000;
    private const int WorkerThreadJoinMs = 1000;

    private readonly Action<string> _onText;
    private readonly WndProcDelegate _wndProc;
    private readonly string _windowClassName = WindowClassPrefix + Guid.NewGuid().ToString("N");
    private GCHandle _wndProcKeepAlive;

    // 剪贴板更新队列：窗口线程入队，工作线程串行消费，保证入库顺序与更新顺序一致。
    private readonly BlockingCollection<int> _updates = new();

    private Thread? _windowThread;
    private Thread? _workerThread;
    private volatile IntPtr _hwnd;
    private volatile bool _quitRequested;

    public ClipboardMonitor(Action<string> onText)
    {
        _onText = onText;
        _wndProc = WndProc;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, nuint wParam, IntPtr lParam);

    public void Start()
    {
        if (_windowThread is not null) return;
        _wndProcKeepAlive = GCHandle.Alloc(_wndProc);

        _workerThread = new Thread(WorkerBody)
        {
            Name = "NpsClipboard.Worker",
            IsBackground = true,
        };
        _workerThread.Start();

        _windowThread = new Thread(WindowThreadBody)
        {
            Name = "NpsClipboard.Monitor",
            IsBackground = true,
        };
        _windowThread.Start();
    }

    private void WindowThreadBody()
    {
        IntPtr hwnd = CreateMessageOnlyWindow();
        _hwnd = hwnd;
        if (hwnd == IntPtr.Zero) { _updates.CompleteAdding(); return; }

        // 监听注册放在窗口创建之后；失败时窗口仍在（不投递消息而已），不视为致命。
        // Dispose 在窗口创建完成前到来时 PostMessage 会落空（此刻 _hwnd 还是 0），
        // 循环条件里的 _quitRequested 就是那条竞态的退出通道。
        bool listening = _quitRequested ? false : AddClipboardFormatListener(hwnd);

        while (!_quitRequested && GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        if (listening) RemoveClipboardFormatListener(hwnd);
        DestroyWindow(hwnd);
        _hwnd = IntPtr.Zero;
        UnregisterClassW(_windowClassName, GetModuleHandleW(null));
        _updates.CompleteAdding();
    }

    private IntPtr CreateMessageOnlyWindow()
    {
        IntPtr hInstance = GetModuleHandleW(null);

        var wc = new WNDCLASSW
        {
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInstance,
            lpszClassName = _windowClassName,
        };
        // 类名带唯一后缀，注册失败即环境异常，直接放弃而不是沿用来源不明的同名类。
        if (RegisterClassW(ref wc) == 0)
            return IntPtr.Zero;

        // HWND_MESSAGE：message-only 窗口，不出现在任务栏 / 枚举列表，只收定向消息。
        return CreateWindowExW(
            0, _windowClassName, "NpsClipboard", 0,
            0, 0, 0, 0,
            new IntPtr(-3) /* HWND_MESSAGE */, IntPtr.Zero, hInstance, IntPtr.Zero);
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, nuint wParam, IntPtr lParam)
    {
        if (msg == WM_CLIPBOARDUPDATE)
        {
            // 只入队，绝不做可能阻塞的工作 —— 窗口线程的快速返回是确定性退出的前提。
            try { _updates.Add(0); } catch (InvalidOperationException) { }
            return IntPtr.Zero;
        }
        if (msg == WM_APP_QUIT)
        {
            // 在窗口所属线程内结束消息循环，清理动作（销毁窗口 / 注销类）都在同一线程执行。
            PostQuitMessage(0);
            return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    /// <summary>
    /// 工作线程：延迟 → 读文本 → 回调入库，串行处理，异常不外泄。
    /// 延迟让过写入方的 CloseClipboard 窗口；延迟期间新到的更新一并吸收（一批只读一次），
    /// 连续复制不积压，重复内容由入库去重兜底。
    /// </summary>
    private void WorkerBody()
    {
        const int ReadDelayMs = 150;
        foreach (int unused in _updates.GetConsumingEnumerable())
        {
            try
            {
                Thread.Sleep(ReadDelayMs);
                while (_updates.TryTake(out int _)) { }
                if (ClipboardInterop.ReadText(out string text) && text.Length > 0)
                    _onText(text);
            }
            catch
            {
                // 剪贴板读取失败（占用竞争 / 权限）只影响本次记录，不能让工作线程挂掉。
            }
        }
    }

    public void Dispose()
    {
        // 先置退出标志再投递：窗口线程在创建窗口前后来到都能收到退出指令
        // （已入消息循环的靠 WM_APP_QUIT 唤醒，还没进的靠循环条件自检）。
        _quitRequested = true;
        IntPtr hwnd = _hwnd;
        if (hwnd != IntPtr.Zero) PostMessageW(hwnd, WM_APP_QUIT, 0, 0);
        // 窗口线程每条消息微秒级返回，WM_APP_QUIT 必然被及时处理；Join 只是等它收尾。
        _windowThread?.Join(WindowThreadJoinMs);
        _windowThread = null;

        _updates.CompleteAdding();
        _workerThread?.Join(WorkerThreadJoinMs);
        _workerThread = null;

        if (_wndProcKeepAlive.IsAllocated) _wndProcKeepAlive.Free();
    }

    // ---- Win32 ----

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSW
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassW(ref WNDCLASSW lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int width, int height,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, nuint wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hwnd, uint msg, nuint wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);
}
