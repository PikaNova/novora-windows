# Novora Windows 打包流程

本文是 Windows 安装包、应用更新包和签名资产的完整操作手册。安装器、服务、托盘、控制中心、更新器与维护宿主都在本仓库；Web/API 业务源码不复制进来，构建时从独立的 Novora 源码 checkout 读取。

## 1. 准备环境

| 依赖 | 版本/说明 |
| --- | --- |
| Windows | x64，Windows 10 及以上 |
| PowerShell | 5.1 或 PowerShell 7 |
| Node.js | 24（构建机需要；安装后的学校电脑不需要） |
| .NET SDK | 10 |
| Inno Setup | 6（提供 `ISCC.exe`） |
| 网络 | 首次构建下载 Node.js、PostgreSQL 与 VC++ 运行库压缩包 |

还需要一份 Novora 主项目源码 checkout：

- 本地：`G:/Documents/Codex/Novora-Develop/Novora-development/novora-main-latest`
- 或任意 `PikaNova/Novora`、`PikaNova/Novora-future` 的 release/tag checkout

该 checkout 必须包含 `package.json` 与 `package-lock.json`；`dist/`、`server-build/` 由构建过程生成。

## 2. 一次完整打包

在 Windows 仓库根目录执行：

```powershell
./build.ps1 -SourceRoot <Novora 源码目录>
```

也可以设置环境变量代替参数：

```powershell
$env:NOVORA_SOURCE_ROOT = 'G:/Documents/Codex/Novora-Develop/Novora-development/novora-main-latest'
./build.ps1
```

常用可选参数：

| 参数 | 作用 |
| --- | --- |
| `-OutputRoot <目录>` | 构建输出根目录，默认 `artifacts/windows` |
| `-NodeVersion` | 打包的 Node.js 版本，默认 `24.18.0` |
| `-PostgresVersion` | 打包的 PostgreSQL 版本，默认 `16.10` |
| `-UpdateTrustFile <trust.json>` | 注入更新公钥信任配置；不传则更新通道保持关闭 |

GitHub Actions 的测试安装包使用 `windows-release` environment 中的 `NOVORA_UPDATE_SIGNING_KEY_PEM`。Action 在 runner 内从该私钥派生公钥，生成临时 `trust.json` 并传给 `-UpdateTrustFile`；安装包只包含公钥信任配置，私钥不会写入 payload 或 artifact。缺少密钥、密钥格式错误或信任配置校验失败时，打包直接失败。

`build.ps1` 依次完成：

1. 从 `-SourceRoot` 读取 `package.json` 版本，校验 `major.minor.patch`。
2. 在该源码目录执行 `npm ci`、`npm run build`、`npm run serve:build`。
3. 创建 `artifacts/windows/stage`，复制 `dist/`、`server-build/`、`package.json`、`package-lock.json`，并安装生产依赖。
4. 发布 `Novora.ServiceHost`、`Novora.Tray`、`Novora.ControlCenter`（输出名 `NovoraLauncher.exe`）、`Novora.Updater`。
5. 下载并解压固定版本的 Node.js、PostgreSQL 运行库与 VC++ Redistributable。
6. 复制安装/初始化/备份/恢复/维修脚本与图标。
7. 把版本号写入暂存 `operation-progress.ps1` 的两个标记（产品版本、PostgreSQL 版本），并保持 UTF-8 BOM；标记数量不为 1 会直接失败。
8. 生成 `build-info.json` 与 `payload-files.json`。
9. 调用 Inno Setup：`Novora.iss /DPayloadDir=<stage> /DInstallerOutputDir=<out>/installer /DAppVersion=<version>`。

## 3. 产物位置

```text
artifacts/windows/
  stage/                          # 完整安装器 payload
    build-info.json               # 版本、commit、构建时间、Node/PG 版本
    payload-files.json            # 受管文件清单
    active-version.json           # 有则参与版本指针校验
    dist/ server-build/ node_modules/
    NovoraServiceHost.exe  NovoraLauncher.exe  tray/  updater/
    runtime/node.exe  postgres/  vc_redist.x64.exe
  installer/
    Novora-Setup-<version>.exe    # 学校电脑上的完整安装包
  node-v*-win-x64.zip             # 下载缓存，可复用
  postgresql-*-windows-x64-binaries.zip
  vc_redist.x64.exe
```

`artifacts/` 已被 Git 忽略，不得提交安装包或运行库。

## 安装与部署流程

完整安装包的新装仍由 Inno 将载荷暂存到 `%ProgramData%\Novora\install-staging\<版本>-<本次标识>`，再启动暂存目录内的 NovoraUpdater。覆盖安装在 Inno 的 `ssInstall` 阶段先显示 Novora「安装与更新」窗口并隐藏 Inno 向导；Inno 仅在后台将完整载荷暂存到 ProgramData，不向旧程序目录运行常规安装复制。窗口等 Inno 完成暂存后启动 elevated offline worker，并保持到本次 attempt 的 result.json 终态。Updater 持有维护互斥锁并启动暂存包内的安装 runner；运行库需重启时仍通过 RunOnce 续跑。

新装先校验目标环境，再复制受管载荷并运行基础安装，随后打开初始化向导。覆盖安装要求用户明确确认；拒绝或静默覆盖安装均不改动旧版。确认后窗口先出现，再关闭旧控制中心/托盘；worker 停止 Novora 服务、创建并验证 PostgreSQL 保护备份，完整移除旧程序文件和服务注册，再部署新版、恢复数据与服务。健康检查通过后才启动并确认新版控制中心与托盘。失败时保留备份和恢复材料，显示失败阶段及旧版回滚结果。

Updater 的完整安装、在线客户端/应用更新、应用恢复、`/NOVORAREPAIR` 和 Inno 卸载入口均由 Novora.MaintenanceCore 维护协调器持有共享锁并记录事务；各操作仍使用独立步骤。修复失败自动调用脚本回退，进程中断后先恢复同类事务。完整安装同目标、同安装类型中断后回滚覆盖快照或从载荷重做新装；不匹配事务会阻止继续。卸载分为默认保留 ProgramData 的计划和需非静默用户明确确认的完整删除计划；静默卸载默认保留。完整删除的 journal 存在数据目录外，成功后删除。完整安装成功后由 `launch-setup.ps1` 在 Updater 进程退出并验证成功回执后清理本次暂存目录；失败时保留恢复材料。旧 Maintenance WPF 宿主已从源码及打包链移除。Updater 构建通过；Inno 编译及真实 Windows VM 新装、修复和卸载验收尚未完成。

## Windows 诊断包

控制中心“服务日志”页的“收集诊断包”会生成本机 ZIP，包含 Novora 日志、安装/Updater 状态、近期 Inno 日志、服务/进程摘要及近 14 天相关 Windows 事件。它不上传文件；常见凭据模式会脱敏，但日志仍可能包含请求或业务错误内容，分享前应检查。完整收集范围、大小限制、隐私说明及控制中心无法启动时的手工取证路径见 [Windows 诊断包说明](WINDOWS-DIAGNOSTICS.md)。
