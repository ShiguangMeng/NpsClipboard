using System.Reflection;
using Microsoft.Win32;
using NotchPeninsula;
using NotchPeninsula.Plugins;

namespace NpsClipboard;

/// <summary>
/// 插件入口：注册常驻岛图标（含详情页），启动剪贴板监听线程，负责持久化编排。
/// 业务规则都在 <see cref="ClipboardStore"/>；界面在 <see cref="IslandWidget"/> / <see cref="HistoryDetailPage"/>。
/// </summary>
public sealed class NpsClipboardPlugin : INotchPlugin, IDisposable
{
    public const string PluginId = "com.nps.clipboard";

    private const string SettingHistoryKey = "history_v1";
    private const int MaxUnpinnedItems = 50;

    // 与宿主 PluginHost 的设置存储约定保持一致：HKCU\SOFTWARE\NotchPeninsula 下，
    // 值名 = "Plugin.<插件Id>.<key>"。前缀含结尾点，保证不会误匹配同前缀的其他插件 Id。
    private const string RegistryBase = @"SOFTWARE\NotchPeninsula";
    private const string SettingValuePrefix = "Plugin." + PluginId + ".";

    private IPluginHost? _host;
    private ClipboardStore? _store;
    private ClipboardMonitor? _monitor;
    private WheelScrollHook? _wheelHook;
    private IslandWidget? _widget;
    private HistoryDetailPage? _detail;

    public string Id => PluginId;
    public string DisplayName => "剪贴板历史";
    public string Author => "拾光梦";

    // 版本号唯一真源在 csproj 的 <Version>，这里读编译进程序集的值，避免出现第二份。
    public string Version =>
        Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion.Split('+')[0] ?? "1.0.0";

    public void Initialize(IPluginHost host)
    {
        _host = host;

        _store = new ClipboardStore(MaxUnpinnedItems, ClipboardStore.DefaultMaxChars);
        _store.Changed += OnStoreChanged;
        _store.LoadFromJson(host.GetSetting(SettingHistoryKey, ""));

        // 单击条目复制：写回剪贴板后监听线程会收到自己的写入，走去重置顶 —— 条目自然成为「最新」。
        _detail = new HistoryDetailPage(
            _store,
            copyToClipboard: text => ClipboardInterop.WriteText(text),
            postReminder: (title, body) => host.PostReminder(new ReminderData { Title = title, Body = body }));

        // 详情页滚轮：宿主契约不转发滚轮消息，由低层鼠标钩子接管（悬浮详情页时滚动列表）。
        _wheelHook = new WheelScrollHook(rows => _detail!.SubmitWheelRows(rows));
        _detail.DetailRectReporter = rect => _wheelHook.ReportDetailRect(rect);
        _wheelHook.Start();

        _widget = new IslandWidget(TogglePanel, _detail);
        host.RegisterWidget(_widget);

        // 监听回调在监听线程执行：AddOrUpdate 内部有锁，持久化经 Changed 事件回到本类。
        _monitor = new ClipboardMonitor(text => _store.AddOrUpdate(text));
        _monitor.Start();

        // 卸载前清理登记：只在用户真正卸载本插件时执行一次（禁用 / 重载 / 宿主退出都不执行），
        // 删除写入宿主注册表的全部持久化值 —— 这是插件卸载后宿主不会替我们清理的系统残留。
        host.RegisterUninstallAction(CleanRegistryResidue);

        host.PostReminder(new ReminderData
        {
            Title = "剪贴板历史已启动",
            Body = "点击岛上的剪贴板图标查看与复制历史记录",
        });
    }

    /// <summary>
    /// 卸载前清理：删除 HKCU\SOFTWARE\NotchPeninsula 下本插件前缀（Plugin.com.nps.clipboard.*）
    /// 的全部值。只动自己的前缀，宿主与其他插件的数据不受影响；失败只影响清理完整度，不挡卸载。
    /// </summary>
    private void CleanRegistryResidue()
    {
        try
        {
            using RegistryKey? reg = Registry.CurrentUser.OpenSubKey(RegistryBase, writable: true);
            if (reg is null) return;
            foreach (string name in reg.GetValueNames())
            {
                if (IsOwnSettingName(name))
                    reg.DeleteValue(name, throwOnMissingValue: false);
            }
        }
        catch
        {
            // 注册表不可写等异常：清理失败不挡卸载，宿主对动作异常另有日志兜底。
        }
    }

    /// <summary>值名是否属于本插件的设置存储（带结尾点的前缀匹配，杜绝 Id 前缀误伤）。</summary>
    internal static bool IsOwnSettingName(string name) =>
        name.StartsWith(SettingValuePrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>岛上图标被左键点击：开合历史面板（与右键行为一致）。</summary>
    internal void TogglePanel()
    {
        if (_host is not null && _widget is not null)
            _host.ToggleDetailPage(_widget.Id);
    }

    // 岛上图标为固定 18px 纯图标，宽度不随内容 / 字体变化，无需布局失效通知。

    private void OnStoreChanged()
    {
        if (_host is null || _store is null) return;
        try { _host.SetSetting(SettingHistoryKey, _store.Serialize()); }
        catch { // 持久化失败不影响本次会话使用，下次变更会再写
        }
    }

    /// <summary>
    /// 每次关闭（禁用 / 重载 / 宿主退出）同步关闭全部运行时资源：低层鼠标钩子、message-only
    /// 窗口与其线程、剪贴板监听线程、GCHandle —— 关闭后系统内不留任何活性残留。
    /// 注册表持久化值不在本方法清理（历史要跨会话保留），其删除登记在卸载动作里。
    /// </summary>
    public void Dispose()
    {
        // 钩子先拆（它引用 _detail 的滚动通道），再收监听与存储，避免卸载竞态。
        _wheelHook?.Dispose();
        _wheelHook = null;
        _detail?.DetailRectReporter = null;

        if (_store is not null) _store.Changed -= OnStoreChanged;
        _monitor?.Dispose();
        _monitor = null;
        _widget = null;
        _detail = null;
        _store = null;
        _host = null;
    }
}
