# 贡献指南

感谢你愿意花时间改进 **MineGo Launcher（MLC）**。这是个单人维护的小项目，任何形式的帮助都有用：提 bug、补文案、改界面、写文档、做翻译，都算。

开始之前，请先读 [README.md](README.md) 和发行包里的 `使用说明.txt`——大部分「启动没反应 / 找不到 Java / Forge 崩了」的问题在里面都有答案。

## 目录

- [行为准则](#行为准则)
- [报告问题](#报告问题)
- [提功能建议](#提功能建议)
- [搭开发环境](#搭开发环境)
- [代码地图](#代码地图)
- [提交 PR](#提交-pr)
- [代码约定](#代码约定)
- [提交信息格式](#提交信息格式)
- [不接受的方向](#不接受的方向)
- [安全漏洞](#安全漏洞)
- [联系作者](#联系作者)
- [许可](#许可)

---

## 行为准则

- 对人不对代码：可以尖锐地批评实现，不要攻击提交者
- 一次 PR 只做一件事，混着改会让 review 变成猜谜
- 不确定的先去 Discussions / Issue 问，别默默写两千行再提
- 本项目不欢迎任何形式的破解、盗版分发、绕过正版验证的讨论

---

## 报告问题

提 Issue 前请先确认：用的不是自己改过的版本、已经拉过最新的 `main`。

一个能被修掉的 bug 报告至少要有：

| 信息 | 从哪来 |
| --- | --- |
| 启动器版本 | 「设置 → 个性化 → 程序目录」上方，或顶栏右侧胶囊 |
| Windows 版本 | `winver` |
| Java 路径与版本 | 「Java」页列表里当前选中的那条 |
| 复现步骤 | 「点启动 → 几秒后窗口闪退 → 日志出现最后一行 X」这种程度 |
| **崩溃日志** | 桌面上的 `MLC-崩溃日志-*.txt`，直接拖进 Issue |

崩溃日志里已经有版本、退出码、内存、Java、游戏目录、诊断结论和最后 200 行输出，**有它基本能省掉三轮问答**。日志里如果含你的用户名或路径，可以先把 `C:\Users\你的名字` 打码再贴。

如果是「安装到一半失败」，请附上启动器「设置 → 运行日志」里那一段（复制按钮可一键进剪贴板）。

不想开 GitHub 账号也没关系，直接把上面的信息发到邮箱或 B 站私信（见[联系作者](#联系作者)），附件同样处理。

---

## 提功能建议

写清三件事，比「加个 XX 功能」有用得多：

1. **场景**：你本来想做什么（「我想把整合包拖进来直接装」）
2. **现在卡在哪**：当前版本里你被迫怎么绕（「只能手动解压到 versions 再改 json」）
3. **期望行为**：一句话描述你希望点哪个按钮发生什么

可以直接说「不做也行」，我会告诉你是不是在路线图里。

---

## 搭开发环境

需要 **.NET 8 SDK**（开发机上用 8.0.428 验证）。

```bash
git clone https://github.com/<your-name>/minego-launcher.git
cd minego-launcher

# 编译
dotnet build src/MineGo/MineGo.csproj -c Release

# 本机直接跑（Windows 上会弹出界面；Linux/macOS 需要 X11，仅用于调试）
dotnet run --project src/MineGo/MineGo.csproj
```

在 Linux 上也能开发和验证大部分逻辑（服务层与 UI 分离），只有最终 exe 交叉编译：

```bash
dotnet publish src/MineGo/MineGo.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -p:DebugType=none -o dist/win-x64
```

两个自带工具，改完东西请至少跑一遍相关的那个：

```bash
# 1) 渲染真实界面截图（Avalonia Headless + Skia，不是手绘）
#    注意：运行目录下的 config.json 里 WindowWidth / WindowHeight 必须是 0，
#    否则会用配置里的尺寸覆盖 XAML，截出来的图跟实际窗口对不上
dotnet run --project tools/PreviewShot -c Release -- ./screenshots

# 2) 无界面跑真实 Java，验证启动命令拼得对不对
SMOKE_JAVA=/path/to/java \
dotnet run --project tools/LaunchSmoke -c Release -- 1.20.1 /path/to/.minecraft
```

`LaunchSmoke` 至少要跑到 `Setting user` 才算通过；跑到 `Backend library: LWJGL` 更好（说明 natives 也解压对了）。

测试用的 `.minecraft` 建议自己装一份原版 + 一份 Fabric，穷举加载器差异（Forge 的 `-DignoreList` 是历史上最容易翻车的地方）。

---

## 代码地图

改东西前先找到该改哪个文件：

| 想改什么 | 去这里 |
| --- | --- |
| 颜色、圆角、阴影、按钮样式、页签样式 | `src/MineGo/App.axaml` |
| 某个页面的布局 | `src/MineGo/Views/MainWindow.axaml` |
| 某个按钮点了之后干什么 | `src/MineGo/Views/MainWindow.Actions.cs` |
| 窗口初始化、日志、进度、配置读写 | `src/MineGo/Views/MainWindow.axaml.cs` |
| 下载、镜像、测速、校验 | `Services/HttpDownloader.cs` |
| 版本 JSON 解析 / 继承合并 / 参数拼装 | `Services/VersionMeta.cs` |
| 安装原版 / Fabric / Forge、完整性检查 | `Services/Installer.cs` |
| 拼启动命令、起游戏进程 | `Services/LaunchBuilder.cs` |
| Java 探测、模块检查、全盘扫描 | `Services/JavaFinder.cs` |
| 找 .minecraft | `Services/MinecraftFinder.cs` |
| 首次初始化流程 | `Services/Bootstrapper.cs` |
| 崩溃诊断与报告 | `Services/CrashReporter.cs` |
| 配置项 | `Services/AppConfig.cs` |
| 崩溃窗口 | `Views/CrashWindow.axaml(.cs)` |

服务层（`Services/`）**不允许引用任何 UI 类型**——`tools/LaunchSmoke` 就是靠这一点才能在命令行里复用整套启动逻辑。这条是硬约束，PR 里引用了 `Avalonia.*` 会被打回。

---

## 提交 PR

1. Fork → 从 `main` 切分支，命名 `fix/java-detect`、`feat/modpack-import`、`ui/settings-columns` 之类
2. 改完，对照下面的清单自查
3. 开 PR，标题写成提交信息的样子（见下节），正文里贴一张改动前后的截图（界面改动）或冒烟日志（启动链路改动）

**自查清单**（PR 描述里可以勾选）：

- [ ] `dotnet build src/MineGo/MineGo.csproj -c Release` 零警告零错误
- [ ] 动了启动链路 → `LaunchSmoke` 跑到 `Setting user`
- [ ] 动了界面 → `screenshots/` 里对应图片已重新渲染替换
- [ ] 新增配置项 → 已加进 `AppConfig`，并在「恢复默认」里复位
- [ ] 新增文案 → 中文，专有名词（Java / Forge / Fabric / Mixin / natives）保留原文
- [ ] 没有把 `config.json`、`logs/`、`*.exe` 一起提交（`.gitignore` 已覆盖，别强推）
- [ ] 单一主题：一个 PR 不夹带无关的重构或格式化

大改动（新增模块、改架构、换 UI 框架）请先开 Issue 聊，避免白写。

---

## 代码约定

- 目标框架 **.NET 8**，`Nullable=enable`，`LangVersion=latest`，`InvariantGlobalization=false`
- **Avalonia 锁定 11.3.24**。升级必须单独 PR，并附上原版 / Fabric / Forge 三个版本的启动验证
- 界面样式写在 `App.axaml` 的样式类里（`Button.primary`、`Border.card`、`TextBlock.h1`……），XAML 只描述结构；不要在单个控件上堆属性
- 已知的 Avalonia 坑，别踩：
  - `Button` 没有 `BoxShadow` 和 `LetterSpacing` 属性（编译期 AVLN2000），要设在 `ContentPresenter` / `Border` / `TextBlock` 上
  - `TabControl.SelectionChanged` 在 `InitializeComponent()` 期间就会触发，此时字段还没初始化，处理器首行要判空
  - `Grid` 里用了 `Grid.Column="6"` 就必须有第 7 列，否则控件被裁掉还不报错
- 配置全部走 `AppConfig`（便携模式，`config.json` 与 exe 同目录），不要另建配置文件
- 日志统一走 `AppendLog()`，玩家看得懂的写人话，技术细节跟在后面（例：`已临时改用 Java 17（C:\...\java.exe）`）
- 异常不要静默吞掉：要么写日志，要么弹 `ConfirmWindow`，要么进崩溃报告
- 注释和 UI 文案用中文；代码标识符用英文

---

## 提交信息格式

`type: 简短说明`，一行说完；需要展开就在正文空一行再写。

| type | 用于 |
| --- | --- |
| `feat` | 新功能 |
| `fix` | 修 bug |
| `ui` | 纯界面 / 样式改动 |
| `docs` | 文档、使用说明 |
| `refactor` | 不改行为的重构 |
| `perf` | 性能 |
| `chore` | 构建、依赖、杂务 |

例：

```
fix: Forge 1.20.1 的 ignoreList 改用原版版本号

完整版本 id 会让 BootstrapLauncher 报 Module minecraft contains package
net.minecraft.client，必须传 jar 所属的原版版本号。
```

---

## 不接受的方向

以下提案我不会合并，先说明省得你白做：

- **微软正版登录 / OAuth**：不是不想做，是**申请不下来**。启动器要接微软账号，得先向 Microsoft 注册 launcher 应用、等审批通过后拿到 client id 和回调白名单，我的申请没通过，所以只能做离线模式。哪天批了会重新考虑；在那之前相关的 PR 合不进来，抱歉。
- **Electron / 纯网页 / 套壳浏览器**：这个项目就是为了不背 Electron
- **内嵌游戏本体或任何 Mojang 资源文件**：法律风险，所有资源必须由使用者本机下载
- **绕过正版验证、破解相关功能**
- **引入需要付费授权或闭源二进制的依赖**

---

## 安全漏洞

不要开公开 Issue。请用 GitHub 的 **Security → Report a vulnerability** 私密提交，或在 Issue 里只写「有安全问题，请给个联系方式」。涉及下载链路（镜像替换、SHA1 校验、路径拼接）的问题优先处理。

---

## 联系作者

项目就一个人在做，回得不算快，但都会看。

| 渠道 | 地址 | 适合什么 |
| --- | --- | --- |
| 邮箱 | **yunwua@motmail.com** | 崩溃日志、安装失败、需要带附件的问题；也接合作与授权询问 |
| B 站 | **Mistveil-雾纱**（私信） | 问一句就能说清的、界面和使用上的疑问、更新催更 |

发邮件时建议标题写成 `[MLC] 一句话说问题`，正文附上崩溃日志和复现步骤；只发「启动不了」四个字的话，我只能回你一个问号。

## 许可

本项目以 **MIT** 许可发布（见 [LICENSE](LICENSE)）。提交 PR 即表示你同意自己的贡献以同一许可发布，并且你有权提交这部分代码（不要贴来源不明或 GPL 的代码片段）。
