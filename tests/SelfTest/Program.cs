using System.Diagnostics;
using NotchPeninsula.Plugins;
using SkiaSharp;

namespace NpsClipboard.SelfTest;

/// <summary>
/// 独立验证工程入口：跑五组探针 ——
///   ① ClipboardStore 纯业务规则（去重置顶 / 分组排序 / 上限淘汰 / 固定保护 / 序列化往返）；
///   ② HistoryDetailPage 几何与交互（命中 / 拖动 / 单击复制 / 清空与固定保护 / 滚轮吸收）；
///   ③ IslandWidget 命中与恒定纯图标宽度；
///   ④ ClipboardMonitor 生命周期确定性（启动后立即 Dispose 快速收线；连续两轮模拟热重载）；
///   ⑤ WheelScrollHook 路由纯函数与生命周期确定性。
/// 详情页绘制探针用 Left=137 的岛内绝对坐标矩形离屏跑一遍，钉住「局部排版 + 平移绘制」的实现方式。
/// 全部通过退出码 0；任一失败退出码 1。
/// </summary>
internal static class Program
{
    private static int _failures;

    private static void Main()
    {
        Console.WriteLine("== NpsClipboard SelfTest ==");

        RunStoreProbes();
        RunDetailPageProbes();
        RunIslandWidgetProbes();
        RunMonitorLifecycleProbes();
        RunWheelHookProbes();
        RunUninstallResidueProbes();

        if (_failures > 0)
        {
            Console.WriteLine($"\nRESULT: FAIL ({_failures} failed)");
            Environment.Exit(1);
        }
        Console.WriteLine("\nRESULT: PASS");
    }

    private static void Check(string name, bool ok, string detail = "")
    {
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}{(ok || detail.Length == 0 ? "" : "  —— " + detail)}");
        if (!ok) _failures++;
    }

    // ================= ClipboardStore =================

    private static void RunStoreProbes()
    {
        Console.WriteLine("-- ClipboardStore --");

        // 去重置顶：同文本不新增条目，只刷新时间并移到未固定组最前
        {
            var s = new ClipboardStore(maxUnpinned: 10, maxChars: 5000);
            s.AddOrUpdate("A");
            Thread.Sleep(5);
            s.AddOrUpdate("B");
            Thread.Sleep(5);
            s.AddOrUpdate("A");
            var snap = s.Snapshot();
            Check("去重：相同文本不重复计数", s.Count == 2 && snap.Count == 2);
            Check("置顶：重复文本回到未固定组最前", snap[0].Text == "A" && snap[1].Text == "B");
        }

        // 固定分组：固定条目在前，组内新→旧
        {
            var s = new ClipboardStore(10, 5000);
            s.AddOrUpdate("a1"); Thread.Sleep(5);
            s.AddOrUpdate("a2"); Thread.Sleep(5);
            s.AddOrUpdate("a3"); Thread.Sleep(5);
            s.TogglePin("a2");
            s.AddOrUpdate("a4");
            var snap = s.Snapshot();
            Check("固定条目置顶", snap[0].Text == "a2");
            Check("未固定组内新→旧", snap[1].Text == "a4" && snap[2].Text == "a3" && snap[3].Text == "a1");
        }

        // 上限淘汰：未固定超出上限时淘汰组内最旧；固定条目永不自动淘汰
        {
            var s = new ClipboardStore(maxUnpinned: 3, maxChars: 5000);
            s.AddOrUpdate("p1"); s.TogglePin("p1");
            foreach (var t in new[] { "x1", "x2", "x3", "x4", "x5" }) { s.AddOrUpdate(t); Thread.Sleep(2); }
            var snap = s.Snapshot();
            Check("未固定超限淘汰最旧", !snap.Any(i => i.Text == "x1") && snap.Count(i => !i.Pinned) == 3);
            Check("固定条目存活", snap.Any(i => i.Text == "p1" && i.Pinned));
        }

        // 一键清空：只清未固定
        {
            var s = new ClipboardStore(10, 5000);
            s.AddOrUpdate("keep1"); s.TogglePin("keep1");
            s.AddOrUpdate("keep2"); s.TogglePin("keep2");
            s.AddOrUpdate("drop1"); Thread.Sleep(2); s.AddOrUpdate("drop2");
            int removed = s.ClearUnpinned();
            var snap = s.Snapshot();
            Check("清空返回清除条数", removed == 2);
            Check("固定条目全部保留", snap.Count == 2 && snap.All(i => i.Pinned));
        }

        // 取消固定后回落未固定组，并立即参与上限淘汰
        {
            var s = new ClipboardStore(maxUnpinned: 2, maxChars: 5000);
            s.AddOrUpdate("u1"); Thread.Sleep(2); s.AddOrUpdate("u2"); Thread.Sleep(2);
            s.AddOrUpdate("p"); s.TogglePin("p"); Thread.Sleep(2);
            s.TogglePin("p"); // 取消固定 → 未固定 3 条 > 上限 2 → u1（最旧）被淘汰
            var snap = s.Snapshot();
            Check("取消固定后参与淘汰", snap.Count == 2 && !snap.Any(i => i.Text == "u1"));
        }

        // 序列化往返
        {
            var s = new ClipboardStore(5, 5000);
            s.AddOrUpdate("json-A 中文 😀 \"quote\""); Thread.Sleep(2);
            s.AddOrUpdate("json-B");
            s.TogglePin("json-B");
            s.AddOrUpdate("json-C");
            string json = s.Serialize();

            var s2 = new ClipboardStore(5, 5000);
            s2.LoadFromJson(json);
            var a = s.Snapshot(); var b = s2.Snapshot();
            bool same = a.Count == b.Count
                        && a.Zip(b).All(p => p.First.Text == p.Second.Text && p.First.Pinned == p.Second.Pinned);
            Check("序列化往返无损（含中文/emoji/引号）", same);
        }

        // 损坏数据：静默空库，不抛异常
        {
            var s = new ClipboardStore(5, 5000);
            s.LoadFromJson("{not json");
            Check("损坏 JSON 静默按空库处理", s.Count == 0);
        }

        // 超长截断
        {
            var s = new ClipboardStore(5, maxChars: 10);
            s.AddOrUpdate(new string('z', 100));
            Check("单条内容按上限截断", s.Snapshot()[0].Text.Length == 10);
        }

        // Changed 事件只在真实变更时触发
        {
            var s = new ClipboardStore(5, 5000);
            int fired = 0;
            s.Changed += () => fired++;
            s.AddOrUpdate("e1"); s.AddOrUpdate("e1"); s.ClearUnpinned(); s.ClearUnpinned();
            Check("Changed 事件在真实变更时触发", fired == 3, $"fired={fired}");
        }
    }

    // ================= HistoryDetailPage =================

    private static void RunDetailPageProbes()
    {
        Console.WriteLine("-- HistoryDetailPage --");

        var store = new ClipboardStore(20, 5000);
        var copied = new List<string>();
        var reminders = new List<string>();
        var page = new HistoryDetailPage(
            store,
            copyToClipboard: text => { copied.Add(text); return true; },
            postReminder: (t, b) => reminders.Add(t + "|" + b));

        for (int i = 1; i <= 8; i++) store.AddOrUpdate("item-" + i); // item-8 最新，占第一行

        Check("报尺寸 = 目标布局尺寸", page.MeasureWidth() == HistoryDetailPage.LayoutW
                                        && page.MeasureHeight() == HistoryDetailPage.LayoutH);
        Check("自动收起延迟 = 3 秒", ((IDetailPage)page).AutoCollapseDelay == TimeSpan.FromSeconds(3));

        // 离屏绘制：rect.Left = 137 的岛内绝对坐标矩形，验证局部排版 + 缩放路径不抛异常
        try
        {
            using var surface = SKSurface.Create(new SKImageInfo(700, 400));
            page.Draw(surface.Canvas, new SKRect(137f, 50f, 137f + HistoryDetailPage.LayoutW, 50f + HistoryDetailPage.LayoutH), MakeFrame());
            Check("Left=137 矩形离屏绘制不抛异常", true);
        }
        catch (Exception ex)
        {
            Check("Left=137 矩形离屏绘制不抛异常", false, ex.GetType().Name + ": " + ex.Message);
        }

        // 命中：按钮区命中动作名；行主体返回 None（点击判定走鼠标事件通道）
        float row0Y = 40f + 22f; // 列表第一行中线
        Check("清空按钮命中", page.HitTest(340f, 20f, FullRect()).Action == "clear");
        Check("▲ 按钮命中", page.HitTest(328f, 232f, FullRect()).Action == "up");
        Check("▼ 按钮命中", page.HitTest(356f, 232f, FullRect()).Action == "down");
        Check("图钉按钮命中", page.HitTest(23f, row0Y, FullRect()).Action == "pin:0");
        Check("删除按钮命中", page.HitTest(357f, row0Y, FullRect()).Action == "del:0");
        Check("行主体不进点击通道", page.HitTest(200f, row0Y, FullRect()) == WidgetHit.None);
        Check("动画期 rect 不响应", page.HitTest(340f, 20f, new SKRect(0, 0, 380, 120)) == WidgetHit.None);

        // 单击行 → 复制该行文本（第一行 = 最新条目 item-8）
        page.OnMouseDown(200f, row0Y);
        page.OnMouseMove(201f, row0Y + 1f); // 位移 1px，不构成拖动
        page.OnMouseUp(200f, row0Y);
        Check("单击行复制该条内容", copied.Count == 1 && copied[0] == "item-8");

        // 按下-拖动-松手：不复制，滚动位置改变（向下拖 = 查看更早内容）
        page.OnMouseDown(200f, 120f);
        page.OnMouseMove(200f, 90f);  // dy=-30 → offset += 30
        page.OnMouseUp(200f, 90f);
        Check("拖动不触发复制", copied.Count == 1);
        Check("拖动改变滚动位置", Math.Abs(page.TestOnly_ScrollOffset - 30f) < 0.01f,
              $"offset={page.TestOnly_ScrollOffset}");

        // ▲▼ 按钮逐行步进（RowH=44）
        page.OnAction("up", 0, 0);
        Check("▲ 单行上滚", Math.Abs(page.TestOnly_ScrollOffset - 0f) < 0.01f, $"offset={page.TestOnly_ScrollOffset}");
        page.OnAction("down", 0, 0);
        page.OnAction("down", 0, 0);
        Check("▼ 连续下滚", Math.Abs(page.TestOnly_ScrollOffset - 88f) < 0.01f, $"offset={page.TestOnly_ScrollOffset}");

        // 拖出岛体松手：OnMouseUp 不来，OnMouseLeave 兜底复位（之后不残留拖动态、不复制）
        page.OnMouseDown(200f, 100f);
        page.OnMouseMove(200f, 60f);  // dy=-40 → offset=128
        page.OnMouseLeave();
        page.OnMouseMove(200f, 100f); // 复位后 move 只更新 hover
        page.OnMouseUp(200f, 100f);   // 杂散 up：_pressed 已被 leave 复位 → 不复制
        Check("OnMouseLeave 复位拖动态", copied.Count == 1 && Math.Abs(page.TestOnly_ScrollOffset - 128f) < 0.01f);

        // 滚动回顶部，固定第一行后清空：固定条目保留
        page.OnAction("up", 0, 0);
        page.OnAction("up", 0, 0);
        page.OnAction("up", 0, 0);    // 128 - 132 → clamp 0
        Check("回滚夹到上边界", Math.Abs(page.TestOnly_ScrollOffset - 0f) < 0.01f);
        page.OnAction("pin:0", 0, 0);
        Check("图钉动作固定第一行", store.Snapshot()[0].Pinned && store.Snapshot()[0].Text == "item-8");
        page.OnAction("clear", 0, 0);
        Check("一键清空跳过固定条目", store.Count == 1 && store.Snapshot()[0].Text == "item-8");
        Check("清空弹出提醒反馈", reminders.Count > 0 && reminders[^1].Contains("已清空"));

        // 删除按钮：固定条目唯一移除途径
        page.OnAction("del:0", 0, 0);
        Check("删除按钮可移除固定条目", store.Count == 0);

        // 鼠标 up 在按钮区：不复制（避免与点击通道双重触发）
        store.AddOrUpdate("btn-guard");
        page.OnMouseDown(23f, row0Y);      // 图钉区按下
        page.OnMouseUp(23f, row0Y);
        Check("按钮区抬起不触发复制", copied.Count == 1);

        // 空状态绘制
        store.ClearUnpinned();
        try
        {
            using var surface = SKSurface.Create(new SKImageInfo(700, 400));
            page.Draw(surface.Canvas, FullRect(), MakeFrame());
            Check("空状态绘制不抛异常", true);
        }
        catch (Exception ex)
        {
            Check("空状态绘制不抛异常", false, ex.GetType().Name + ": " + ex.Message);
        }
    }

    // ================= IslandWidget =================

    private static void RunIslandWidgetProbes()
    {
        Console.WriteLine("-- IslandWidget --");

        var store = new ClipboardStore(10, 5000);
        store.AddOrUpdate("hello island preview");

        var page = new HistoryDetailPage(store,
            copyToClipboard: _ => true, postReminder: (_, _) => { });
        var widget = new IslandWidget(() => { }, page);

        // 岛图标命中：整块区域开合面板（局部坐标，与 rect.Left 无关）
        Check("岛图标全域命中", widget.HitTest(30f, 10f, new SKRect(0, 0, 90, 30)).Action == "open");
        Check("岛图标边界外不命中", widget.HitTest(95f, 10f, new SKRect(0, 0, 90, 30)) == WidgetHit.None);

        // 纯图标：宽度恒定 18px（图标 16 + 左右各 1px 呼吸空间），不随历史内容变化
        float w1 = widget.MeasureWidth(30f);
        Check("纯图标宽度 = 18", w1 == 18f, $"w={w1}");
        store.ClearUnpinned();
        float w2 = widget.MeasureWidth(30f);
        Check("清空后宽度不变", w2 == w1, $"w={w2}");

        // 岛图标离屏绘制（Left=137 岛内绝对坐标）
        try
        {
            using var surface = SKSurface.Create(new SKImageInfo(200, 60));
            widget.Draw(surface.Canvas, new SKRect(137f, 0f, 137f + w2, 30f), MakeFrame());
            Check("岛图标离屏绘制不抛异常", true);
        }
        catch (Exception ex)
        {
            Check("岛图标离屏绘制不抛异常", false, ex.GetType().Name + ": " + ex.Message);
        }
    }

    // ================= ClipboardMonitor 生命周期 =================

    private static void RunMonitorLifecycleProbes()
    {
        Console.WriteLine("-- ClipboardMonitor lifecycle --");

        // 启动后立即 Dispose：窗口线程必须确定性收线 —— 这是宿主可回收 ALC 卸载插件的前提，
        // 线程滞留会导致 ALC 回收后窗口过程指向已卸载代码（本次闪退的根因）。
        {
            var sw = Stopwatch.StartNew();
            var m = new ClipboardMonitor(_ => { });
            m.Start();
            m.Dispose();
            sw.Stop();
            Check("启动后立即 Dispose 快速收线", sw.ElapsedMilliseconds < 2000, $"{sw.ElapsedMilliseconds} ms");
        }

        // 连续两轮 Start/Dispose 模拟宿主热重载：类名唯一化后每轮注册自己的窗口类，互不干扰。
        {
            bool ok = true;
            string detail = "";
            for (int round = 1; round <= 2 && ok; round++)
            {
                try
                {
                    using var m = new ClipboardMonitor(_ => { });
                    m.Start();
                    Thread.Sleep(50);   // 给窗口创建 / 监听注册留出时间
                }
                catch (Exception ex) { ok = false; detail = $"round {round}: {ex.Message}"; }
            }
            Check("连续两轮 Start/Dispose（热重载模拟）", ok, detail);
        }
    }

    // ================= WheelScrollHook =================

    private static void RunWheelHookProbes()
    {
        Console.WriteLine("-- WheelScrollHook --");

        // 路由纯函数：快照新鲜且光标在矩形内才接管
        long now = Environment.TickCount64;
        var rect = new SKRectI(100, 200, 480, 448);
        Check("矩形内且新鲜 → 接管", WheelScrollHook.ShouldCapture(now, 200, 300, rect, now));
        Check("矩形外 → 放行", !WheelScrollHook.ShouldCapture(now, 50, 100, rect, now));
        Check("快照过期 → 放行", !WheelScrollHook.ShouldCapture(now, 200, 300, rect, now - WheelScrollHook.StaleAfterMs - 1));

        // 生命周期：装钩子后 Dispose 必须快速拆干净 —— 低层钩子悬空会拖累全系统鼠标
        {
            var sw = Stopwatch.StartNew();
            using (var hook = new WheelScrollHook(_ => { }))
            {
                hook.Start();
            }
            sw.Stop();
            Check("钩子 Dispose 快速收线", sw.ElapsedMilliseconds < 2000, $"{sw.ElapsedMilliseconds} ms");
        }

        // 详情页吸收滚轮档数：Submit 后下一次 Draw 生效（+1 档 = 一行），且方向为「向更旧记录」
        {
            var store = new ClipboardStore(10, 5000);
            for (int i = 0; i < 10; i++) store.AddOrUpdate($"item-{i}");
            var page = new HistoryDetailPage(store, copyToClipboard: _ => true, postReminder: (_, _) => { });
            page.SubmitWheelRows(2);
            using var surface = SKSurface.Create(new SKImageInfo(400, 260));
            page.Draw(surface.Canvas, FullRect(), MakeFrame());
            Check("滚轮 2 档 = 滚动 2 行", page.TestOnly_ScrollOffset == 2f * 44f, $"offset={page.TestOnly_ScrollOffset}");
        }
    }

    // ================= 卸载前清理 =================

    /// <summary>
    /// 卸载前注册表清理的纯逻辑：只允许命中本插件前缀（Plugin.com.nps.clipboard. 带结尾点）的
    /// 值名 —— 同前缀的其他插件 Id（如 clipboardx）与宿主自身的值都必须被排除。
    /// 注册表实删依赖真实系统状态，不在离线探针内执行。
    /// </summary>
    private static void RunUninstallResidueProbes()
    {
        Console.WriteLine("-- Uninstall residue --");

        Check("本插件历史键命中", NpsClipboardPlugin.IsOwnSettingName("Plugin.com.nps.clipboard.history_v1"));
        Check("其他插件前缀不命中", !NpsClipboardPlugin.IsOwnSettingName("Plugin.com.nps.volumecontrol.x"));
        Check("同前缀插件 Id 不命中（防误伤）", !NpsClipboardPlugin.IsOwnSettingName("Plugin.com.nps.clipboardx.y"));
        Check("宿主自身键不命中", !NpsClipboardPlugin.IsOwnSettingName("SomeHostSetting"));
    }

    private static SKRect FullRect() => new(0f, 0f, HistoryDetailPage.LayoutW, HistoryDetailPage.LayoutH);

    private static WidgetFrame MakeFrame() => new(
        new RenderTheme(
            TextColor: new SKColor(240, 240, 240),
            SubTextColor: new SKColor(160, 160, 160),
            BackgroundColor: new SKColor(24, 24, 28),
            GlobalDpi: 1f,
            NotchBottomRadius: 28f),
        Alpha: 255,
        TextOffsetY: 0f,
        Bars: null,
        IsHovered: false);
}
