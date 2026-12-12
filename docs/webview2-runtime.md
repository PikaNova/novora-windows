# WebView2 Runtime 分发策略

Novora 控制中心的界面由 `controlcenter-web` 构建为静态资源，再由 WPF 宿主通过 WebView2 加载。宿主仍负责单实例、服务通信、更新、备份和 UAC；网页不会直接获得 Windows 系统权限。

## 离线安装策略

完整安装包携带 Microsoft 官方 **Evergreen Standalone Installer (x64)**，文件名为 `webview2-runtime-installer.exe`。构建脚本从 Microsoft fwlink 下载并缓存到 `artifacts/windows/webview2-runtime-installer.exe`，然后复制到 payload 根目录。构建机首次打包需要联网；生成的安装包把运行时安装器一并带入，目标学校电脑安装时不需要联网。

官方 x64 Standalone Installer 地址：

`https://go.microsoft.com/fwlink/?linkid=2124701`

这是 Evergreen 方案：运行时由 Microsoft 维护更新，安装器使用构建时获取的当前版本。Inno 在首次安装预检通过后、复制应用文件前检查 x64 Runtime 常见安装目录；已找到 `msedgewebview2.exe` 时跳过安装，否则从 payload 静默执行 Standalone Installer。全新安装、升级和修复都经过该检查，不能在控制中心启动后才依赖网络补装。

## 构建流程

`build.ps1` 在发布 `Novora.ControlCenter` 前执行：

1. 在 `controlcenter-web` 执行 `npm ci`。
2. 执行 `npm run build`，Vite 输出到 `Novora.ControlCenter/Web`。
3. 发布 WPF 控制中心；项目文件将 `Web` 静态资源打入 `NovoraLauncher.exe` 的发布目录。
4. 下载或复用缓存的 WebView2 Standalone Installer，并写入 stage 根目录。

`build-info.json` 记录 `webView2Runtime: "Evergreen Standalone x64"`。`payload-files.json` 会包含该安装器，便于升级、修复和回滚校验。

## 运行时边界

- 目标架构为 Windows x64；Windows 最低版本沿用仓库 README 的 Windows 10 基线。
- Evergreen Runtime 的具体版本随构建时 Microsoft 安装器变化；发布前应保留对应的构建缓存和安装包记录。
- 不使用 Bootstrapper，因为 Bootstrapper 需要联网下载运行时；不把 Fixed Version Runtime 放入应用目录，因为它会显著增大安装包并改变运行时更新责任。
- 不能只引用 WebView2 loader 或 NuGet 包。没有 Runtime 时，安装器必须先完成离线安装并报告失败，否则控制中心不可用。
