# NpsClipboard — 剪贴板历史

只要插件在加载，它就把你复制的每一段文本记下来（默认最多 50 条，重启后仍在）。岛上常驻一枚剪贴板图标，点开是一页 4 条的历史列表。

| 项 | 值 |
| --- | --- |
| 插件标识 | `com.nps.clipboard` |
| 程序集 | `NpsClipboard.dll` |
| 宿主要求 | NotchPeninsula 现代插件契约（`net10.0-windows10.0.19041.0`） |

## 主要能力

- **持续监听**：基于剪贴板格式监听（不做轮询），复制即入列
- **一页 4 条**：单击任意一条立刻重新复制；常用的「钉住」置顶
- **一键清空**：只清未固定的条目，置顶内容不受影响
- **翻阅**：▲ ▼ 与滚轮翻页，按住可拖动滚动
- **常驻内存**：历史写在本机，重启宿主后仍在

## 安装

1. 从[插件市场](https://nps.georgewu.top/market)搜索「剪贴板历史」安装，或下载 `NpsClipboard.dll`；
2. 放进 NotchPeninsula 安装目录的 `plugins\` 文件夹；
3. 重启宿主。

## 文档

- 配置教程：<https://nps-plugins.yzhdemeng.dpdns.org/guide/clipboard>
- 更新日志：<https://nps-plugins.yzhdemeng.dpdns.org/changelog/clipboard>

## 从源码构建

```powershell
dotnet build -c Release --no-dependencies
```

需要 .NET 10 SDK，且先把宿主编译到 `bin\Release`。产物在 `bin\Release\net10.0-windows10.0.19041.0\NpsClipboard.dll`。

## 目录

```
src/            插件源码（监听、存储、组件、详情页）
tests/          探针工程
配置教程.md     面向用户的使用说明
```

## 说明

本插件只通过宿主公开的插件契约交互，**不修改宿主任何源码**。宿主为开源项目：[GEORGEWWWU/NotchPeninsula](https://github.com/GEORGEWWWU/NotchPeninsula)。
