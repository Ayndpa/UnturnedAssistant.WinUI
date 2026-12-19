# Unturned Assistant (WinUI 3)

基于 **WinUI 3** 与 **.NET 10** 构建的原生 Windows 11 风格 Unturned 游戏助手，提供物品百科与 3D 预览、汉化补丁管理、AI 汉化工作台、P2P 联机管理、Steam 创意工坊上传管理与系统优化等功能。

A native Windows 11 Fluent Design desktop assistant for Unturned built with WinUI 3 and .NET 10.

## 功能特性 / Features

| 模块 | 说明 |
|---|---|
| **物品百科** | 扫描本地 Unturned 与模组 `.dat` 数据建立索引，支持分类/稀有度筛选、指令模板一键复制、图标缩略图与 Direct3D 11 实时 3D 模型预览 |
| **汉化补丁** | 在线浏览与一键安装/更新社区汉化补丁 |
| **AI 翻译工作台** | 扫描缺失中文的模组与地图词条，支持多组 OpenAI 兼容 API 配置、批量 AI 翻译、Token/延迟统计以及汉化包导出 |
| **P2P 联机** | 一键安装/更新 P2P 联机模块、可视化编辑 `config.json` 配置、无 BattlEye 启动游戏 |
| **Steam 创意工坊** | 通过本机已登录的 Steam 客户端工作（无需输入密码）：<br>• **我的作品**：查看发布列表、统计数据、编辑更新、在 Steam 中查看、删除<br>• **订阅管理**：查看安装状态与下载进度、按 ID/链接订阅、打开本地目录、强制更新、取消订阅<br>• **上传 / 更新**：新建或更新物品，支持标题、BBCode 描述、内容目录、预览图（< 1 MB）、标签、可见性与更新说明 |
| **系统优化** | Windows 输入法兼容模式一键开关与重启、系统分页文件（虚拟内存）状态检测与调整 |

## 下载与安装 / Download

前往 [GitHub Releases](https://github.com/Ayndpa/UnturnedAssistant.WinUI/releases) 下载最新版本：

- **离线完整安装包** (`UnturnedAssistant-Setup-Offline-v*-x64.exe`)：单文件安装包，内置完整运行文件，推荐首选。
- **在线安装器** (`UnturnedAssistant-Setup-Online-x64.exe`)：体积小巧，自动拉取最新 Release 安装。
- **绿色便携版** (`UnturnedAssistant-WinUI-v*-win-x64.zip`)：解压后直接运行 `UnturnedAssistant.WinUI.exe`。

### 运行要求
- Windows 10 (1809 / 17763) 或 Windows 11（64 位 x64）
- 使用「创意工坊」功能需要本机已启动并登录拥有 Unturned 的 Steam 客户端

## 从源码构建 / Build from Source

### 环境要求
- [.NET 10 SDK](https://dotnet.microsoft.com/)
- Windows 10/11 SDK

### 编译命令

```powershell
# Debug / Release 编译
dotnet build UnturnedAssistant.WinUI.csproj -c Release -p:Platform=x64

# 发布自包含版本 (win-x64)
dotnet publish UnturnedAssistant.WinUI.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -o .\publish
```

> 仓库中的 `Native/win-x64/steam_api64.dll` 会在构建与发布时自动复制到输出目录。

## 主要技术栈

- **UI 框架**：WinUI 3 (`Microsoft.WindowsAppSDK`) + Mica 材质
- **运行时**：.NET 10 (`net10.0-windows10.0.19041.0`)
- **3D 渲染与资源解析**：`Vortice.Direct3D11`、`AssetsTools.NET`
- **Steam 集成**：`Steamworks.NET` + Steamworks SDK `steam_api64.dll`

## 许可证 / License

本项目采用 [MIT License](LICENSE) 开源协议。
