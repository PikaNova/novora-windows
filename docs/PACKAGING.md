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

完整安装包的新装和覆盖安装均由 Inno Setup 将载荷暂存到 {app}\.novora-staging\<版本>-<本次标识>，然后在 Setup 退出后启动暂存目录中的 NovoraUpdater。Updater 持有维护互斥锁并启动暂存包内的安装 runner；runner 根据安装类型执行各自的完整安装任务。运行库需要重启时，Inno 保存续跑脚本并通过 RunOnce 在重启后继续。

新装先校验目标环境，再复制受管载荷并运行基础安装，随后打开初始化向导。覆盖安装先对运行中的现有 PostgreSQL 创建并验证保护备份，再停止 Novora、保存旧应用文件快照并部署新应用文件；PG 程序目录、服务和数据目录均从部署与恢复清单中排除，正常成功路径不恢复或导入备份。更新失败时，持久化恢复状态用于回滚旧应用文件并恢复 Novora 原运行状态；暂存与恢复材料在失败时保留；Updater 进程中断后，同目标、同安装类型的计划会按旧快照回滚并续跑覆盖安装，或从暂存载荷重做新装。

Updater 的完整安装、在线客户端/应用更新、应用恢复、`/NOVORAREPAIR` 和 Inno 卸载入口均由 Novora.MaintenanceCore 维护协调器持有共享锁并记录事务；各操作仍使用独立步骤。修复失败自动调用脚本回退，进程中断后先恢复同类事务。完整安装同目标、同安装类型中断后回滚覆盖快照或从载荷重做新装；不匹配事务会阻止继续。卸载分为默认保留 ProgramData 的计划和需非静默用户明确确认的完整删除计划；静默卸载默认保留。完整删除的 journal 存在数据目录外，成功后删除。完整安装成功后由 `launch-setup.ps1` 在 Updater 进程退出并验证成功回执后清理本次暂存目录；失败时保留恢复材料。旧 Maintenance WPF 宿主已从源码及打包链移除。Updater 构建通过；Inno 编译及真实 Windows VM 新装、修复和卸载验收尚未完成。

## Windows 诊断包

控制中心“服务日志”页的“收集诊断包”会生成本机 ZIP，包含 Novora 日志、安装/Updater 状态、近期 Inno 日志、服务/进程摘要及近 14 天相关 Windows 事件。它不上传文件；常见凭据模式会脱敏，但日志仍可能包含请求或业务错误内容，分享前应检查。完整收集范围、大小限制、隐私说明及控制中心无法启动时的手工取证路径见 [Windows 诊断包说明](WINDOWS-DIAGNOSTICS.md)。
