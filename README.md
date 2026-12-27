# MineGo Launcher

**MLC** · 一个干净、离线可用的 Minecraft Java 版启动器

> A lightweight Minecraft: Java Edition launcher for Windows, built with C# + Avalonia.
> Offline launch, vanilla installer, Fabric / Forge support, automatic Java & `.minecraft` detection.

<p>
  <img alt="License" src="https://img.shields.io/badge/license-MIT-4CC38A">
  <img alt=".NET" src="https://img.shields.io/badge/.NET-8.0-512BD4">
  <img alt="Avalonia" src="https://img.shields.io/badge/Avalonia-11.3.24-8B44AC">
  <img alt="Version" src="https://img.shields.io/badge/version-1.0.0-4CC38A">
  <img alt="Platform" src="https://img.shields.io/badge/platform-Windows%20x64-4CC38A">
</p>

`MineGo` = Mine + Go，取「挖到就出发」的意思；缩写 **MLC** 用于日志文件名、进程名等短标识。

---

## 截图

| 启动 | 版本管理 |
| :---: | :---: |
| ![启动页](screenshots/main.png) | ![版本页](screenshots/versions.png) |

| Java 管理 | 设置 / 个性化 |
| :---: | :---: |
| ![Java 页](screenshots/java.png) | ![设置页](screenshots/settings.png) |

| 安装 | 崩溃报告 |
| :---: | :---: |
| ![安装窗](screenshots/install.png) | ![崩溃窗](screenshots/crash.png) |

> 截图由 `tools/PreviewShot`（Avalonia Headless + Skia 真实渲染）生成，不是手绘。

---

## 功能

**启动与版本**

- 离线模式启动，玩家名自定义，UUID 由 `MD5("OfflinePlayer:" + name)` 按 RFC 4122 生成
- 原版版本下载安装：版本 JSON、客户端 jar、依赖库、资源文件（objects）、日志配置
- `inheritsFrom` 继承合并：父库在前、子库覆盖同名，`arguments.game` / `arguments.jvm` 拼接
- Fabric：从 `meta.fabricmc.net` 拉 loader 列表与 profile
- Forge：下载官方 installer 执行 `--installClient`，输出接管到界面日志
- 启动前完整性检查：逐个核对 jar / 库 / 资源（含大小校验），缺失可一键只补缺的部分
- 版本管理：搜索过滤、打开版本目录 / mods / 存档、复制启动命令、删除（二次确认）

**环境探测**

- 首次打开自动全盘找 `.minecraft`：常见位置 → 按盘广度优先扫目录名（深度 4）→ 用 `versions` / `launcher_profiles.json` 特征校验；找到多个按「版本数 → 修改时间」排序，一个都没有就新建
- Java 双档探测：快速检测（注册表、常见目录、官方启动器 runtime、PATH）+ 全盘扫描（跳过系统目录，实时进度、可取消、按真实路径去重）
- 自动选用：优先完整运行时，在满足版本要求的里取最低版本（没有满足的就取最高）
- 精简运行时识别：跑 `java --list-modules` 检查，缺 `jdk.unsupported` 的 jlink 裁剪版打「⚠ 精简运行时」标，Forge 启动时自动避开

**下载**

- 下载源三选：自动测速 / BMCLAPI 镜像 / 官方源
- 断点续传（`.part`）、SHA1 校验、16 并发、实时速度与剩余时间

**体验**

- 四页签分离：启动 / 版本 / Java / 设置，各自的活儿不打架
- 崩溃兜底：异常退出弹窗给诊断结论 + 桌面生成 `MLC-崩溃日志-*.txt` + 自动打开
- 个性化：6 种主题色、卡片阴影开关、崩溃后是否自动打开日志
- 便携配置：`config.json` 就在 exe 旁边，整个文件夹可以拷着走

---

## 快速开始

1. 下载 Release 里的 `MineGoLauncher-1.0.0-win-x64.zip`，解压到任意目录（不要放在需要管理员权限的路径下）
2. 双击 `MineGo.exe`
3. 首次启动它会自己找 `.minecraft` 和 Java，扫完弹一个小窗告诉你结果，不满意可以在「设置」和「Java」页改
4. 「版本」页装一个版本（或者直接用已有的）→「启动」页点「▶ 启动游戏」

> 未签名 exe，首次运行 SmartScreen 会拦一下，点「更多信息 → 仍要运行」。

---

## 构建

环境要求：**.NET 8 SDK**（开发用 8.0.428 验证过）。

```bash
# 编译
dotnet build src/MineGo/MineGo.csproj -c Release

# 发布 Windows 单文件（自包含，目标机无需装 .NET）
dotnet publish src/MineGo/MineGo.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -p:DebugType=none -o dist/win-x64
```

Linux / macOS 上交叉编译 win-x64 需要 `EnableWindowsTargeting`（csproj 里已开）。
`Avalonia` 版本锁在 **11.3.24**，升级前请先在 Windows 上过一遍三个版本的启动冒烟。

两个开发工具：

```bash
# 渲染真实界面截图（需要当前目录下有 config.json，WindowWidth/Height 置 0 才不会被覆盖）
dotnet run --project tools/PreviewShot -c Release -- ./out

# 无界面验证启动链路，跑真 Java 看能不能到 Setting user
SMOKE_JAVA=/path/to/java dotnet run --project tools/LaunchSmoke -c Release -- 1.20.1 /path/to/.minecraft
```

---

## 目录结构

```
src/MineGo/
├── MineGo.csproj
├── Program.cs
├── App.axaml / App.axaml.cs          深色主题、按钮 / 卡片 / 徽章样式
├── app.manifest                      PerMonitorV2 DPI
├── Assets/icon.ico, icon.png
├── Services/
│   ├── HttpDownloader.cs             镜像映射、测速选源、断点续传、SHA1、并发
│   ├── VersionMeta.cs                版本 JSON 解析、继承合并、rules 过滤、参数拼装
│   ├── Installer.cs                  原版 / Fabric / Forge 安装、assets、natives、版本扫描
│   ├── LaunchBuilder.cs              命令行拼装 + 游戏进程封装
│   ├── JavaFinder.cs                 探测、主版本识别、模块完整性、全盘扫描
│   ├── MinecraftFinder.cs            找 .minecraft（常见位置 + 按盘 BFS + 特征校验）
│   ├── Bootstrapper.cs               首次初始化：定目录、收集 Java、自动选用
│   ├── CrashReporter.cs              崩溃报告生成、诊断、写桌面、打开
│   └── AppConfig.cs                  配置读写
└── Views/
    ├── MainWindow.axaml              四页签主界面
    ├── MainWindow.axaml.cs           字段、初始化、日志、进度、配置
    ├── MainWindow.Actions.cs         四页的交互逻辑
    ├── JavaItem.cs                   下拉框 / 列表用的 Java 展示项
    ├── InstallWindow.axaml(.cs)      安装窗口
    ├── ConfirmWindow.axaml(.cs)      通用确认对话框
    └── CrashWindow.axaml(.cs)        崩溃报告窗口

tools/PreviewShot/    Avalonia Headless + Skia，把真实界面渲染成 png
tools/LaunchSmoke/    无界面跑 Java，验证启动命令对不对
```

---

## 实现要点

### 下载源镜像

把官方 URL 按前缀替换到 BMCLAPI：

| 官方 | 镜像 |
| --- | --- |
| `launchermeta.mojang.com` / `piston-meta` / `piston-data` / `launcher.mojang.com` | `bmclapi2.bangbang93.com` |
| `libraries.minecraft.net` / `maven.minecraftforge.net` 等 | `bmclapi2.bangbang93.com/maven` |
| `meta.fabricmc.net` | `bmclapi2.bangbang93.com/fabric-meta` |

资源文件（`resources.download.minecraft.net`）实测官方源更快（5.23 MB/s vs 镜像 43% 的 503 率），**不走镜像**。
测速取两端 manifest 前 64 KB 计时；镜像连续失败 6 次后冷却 45 秒直接走官方。

### Forge 的 `${version_name}`

Forge 1.17+ 的 jvm 参数里有 `-DignoreList=...,forge-,${version_name}.`，这里必须替换成 **客户端 jar 所属的原版版本号**
（如 `1.20.1`），而不是完整版本 id（`1.20.1-forge-47.0.1`），否则 `Module minecraft contains package net.minecraft.client` 直接崩。
`BuildJvmArgs` 的 `jarVersion` 参数干这个，`VersionMeta.LoadMergedAsync` 判断版本目录下有没有自己的 jar 来决定 jar 归属。

### 精简 Java 导致 Forge 起不来

整合包爱附 jlink 裁剪过的 runtime，缺 `jdk.unsupported`，Forge 1.17+ 的 `BootstrapLauncher` 第一步就抛
`java.lang.module.FindException: Module jdk.unsupported not found, required by cpw.mods.securejarhandler`。
处理：`HasModule()` 探测 → `Pick()` 只从完整运行时里选 → UI 标 `⚠ 精简运行时` → 启动时自动换 → 崩溃诊断里识别并跳到 Java 页。

### 其它

- **natives**：带 `natives-windows` 分类（或 `Natives` 字典命中当前平台）的库解压到 `versions/<id>/natives`，跳过 `META-INF/`
- **崩溃诊断**：`CrashReporter.Diagnose()` 按日志特征匹配 10 类（精简 Java / OOM / class 版本 / 缺库 / 重复 mod / Mixin / 显卡 / 主 jar / 权限 / 网络）
- **主题换色**：直接改 `Application.Resources` 里 `AccentBrush` 等 Brush 实例的 `Color` 和渐变的 `GradientStop`，因为 XAML 用 `StaticResource` 引用同一实例，切换即时生效、不用重建界面

---

## 验证记录

在 Linux 上用同一份 `Services`（`tools/LaunchSmoke`）跑真实 Java，三条链路都跑到 `Setting user`：

| 版本 | 主类 | 关键日志 |
| --- | --- | --- |
| 1.20.1 原版 | `net.minecraft.client.main.Main` | `Setting user: TestPlayer`、`Backend library: LWJGL 3.3.1` |
| fabric-loader-0.20.1-1.20.1 | `net.fabricmc.loader.impl.launch.knot.KnotClient` | `Loading Minecraft 1.20.1 with Fabric Loader 0.20.1` |
| 1.20.1-forge-47.0.1 | `cpw.mods.bootstraplauncher.BootstrapLauncher` | `Launching target 'forgeclient'`、`Setting user` |

全盘 Java 扫描：7604 个目录 / 3.1 秒，正确识别 Java 17 与 11，符号链接去重有效。
完整性检查：删掉一个 intermediary jar 后 `Verify` 报缺失 1，`RepairAsync` 从镜像补回并复检缺失 0。
首次初始化：3.6 秒，从空目录自动定位到 `.minecraft` 并扫出两个 Java。

---

## 已知限制

- 只有离线模式，没有微软正版登录（也没打算做）
- 只发布 win-x64，没有 arm64 / 32 位
- 未签名，会触发 SmartScreen 提示
- 安装过程不能中途取消（关闭按钮会提示等装完）

## 路线图

- [ ] 多语言（英文界面）
- [ ] 整合包（zip / mrpack）导入
- [ ] 背景风格切换（渐变 / 纯色 / 浅灰）——配置字段已预留
- [ ] 便携模式的相对路径支持（U 盘换盘符可用）

---

## 贡献

见 [CONTRIBUTING.md](CONTRIBUTING.md)。Issues 和 PR 都欢迎，提 bug 时请附上启动器生成的 `MLC-崩溃日志-*.txt`。

## 许可

[MIT](LICENSE)

## 免责声明

MineGo Launcher 是**非官方**第三方启动器，与 Mojang Studios / Microsoft 无关，未获其授权或认可。
「Minecraft」及相关名称、素材、商标归 Mojang Studios / Microsoft 所有。
本项目不提供、不分发任何游戏本体文件，所有游戏资源均由使用者本机从官方或镜像源下载。
