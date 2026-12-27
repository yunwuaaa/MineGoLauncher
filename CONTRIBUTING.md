# 贡献指南

感谢你愿意花时间改进 MineGo Launcher（MLC）。

## 提 Issue

- **Bug**：请附上启动器自动生成的 `MLC-崩溃日志-*.txt`（桌面或程序目录里），它已经包含版本、Java、内存、最后 200 行日志，能省掉很多来回
- **功能建议**：说清使用场景（你本来想做什么、现在卡在哪），比单纯说「加个 XX 功能」有用得多
- **不要**在 Issue 里贴完整的游戏本体或整合包下载链接

## 提 PR

1. Fork → 从 `main` 切一个分支（`fix/java-detect`、`feat/modpack-import` 之类）
2. 改完确保 `dotnet build src/MineGo/MineGo.csproj -c Release` 零警告零错误
3. **涉及启动链路的改动**，请跑一遍冒烟：

   ```bash
   SMOKE_JAVA=/path/to/java dotnet run --project tools/LaunchSmoke -c Release -- 1.20.1 /path/to/.minecraft
   ```

   至少要看到 `Setting user` 才能证明命令拼装没坏。

4. **涉及界面的改动**，请重新渲染截图并替换 `screenshots/`：

   ```bash
   dotnet run --project tools/PreviewShot -c Release -- ./screenshots
   ```

   （当前目录的 `config.json` 里 `WindowWidth` / `WindowHeight` 必须是 `0`，否则会覆盖 XAML 里的窗口尺寸）

## 代码约定

- 目标框架 .NET 8，可空引用开启，`LangVersion=latest`
- Avalonia 版本**锁定 11.3.24**，升级需要单独 PR 并附上三个版本的启动验证
- 服务层（`Services/`）不引用任何 UI 类型，这样才能被 `LaunchSmoke` 这种无界面工具复用
- 界面样式尽量写在 `App.axaml` 的样式类里，XAML 只描述结构；不要在 `Button` 上直接设 `BoxShadow`（Avalonia 不支持，编译期报 AVLN2000）
- 新增配置项记得加进 `AppConfig`，并在「恢复默认」里复位
- 中文注释、中文界面文案，专有名词（Java / Forge / Fabric / Mixin）保留原文

## 提交信息

`type: 简短说明`，type 用 `feat` / `fix` / `ui` / `docs` / `refactor` / `chore`。
例：`fix: Forge 1.20.1 的 ignoreList 用原版版本号`
