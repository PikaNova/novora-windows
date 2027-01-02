# Novora Windows 打包流程

本文是 Windows 安装包、应用更新包和签名资产的完整操作手册。安装器、服务、托盘、控制中心、更新器与维护宿主都在本仓库；Web/API 业务源码不复制进来，构建时从独立的 Novora 源码 checkout 读取。

## 1. 准备环境

| 依赖 | 版本/说明 |
| --- | --- |
| Windows | x64，Windows 10 及以上 |
| PowerShell | 构建使用 PowerShell 7；目标机器的安装脚本兼容 Windows PowerShell 5.1 |
| Node.js | 24（构建机需要；安装后的学校电脑不需要） |
| .NET SDK | 10 |
| Inno Setup | 6（提供 `ISCC.exe`） |
| 网络 | 首次构建下载 Node.js、PostgreSQL 与 VC++ 运行库压缩包 |

还需要一份 Novora 主项目源码 checkout：

- 本地：`G:/Documents/Codex/Novora-Develop/Novora-development/novora-main-latest`
- 或任意 `PikaNova/Novora` 的 release/tag checkout；私有 `Novora-future` 可用于测试工作流，不能作为正式候选或免费签名申请的公开构建来源

该 checkout 必须包含 `package.json` 与 `package-lock.json`；`dist/`、`server-build/` 由构建过程生成。

## 2. 一次完整打包

在 Windows 仓库根目录用 PowerShell 7 执行：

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
| `-FullInstallSigningKeyFile <PEM 文件>` | 签名完整安装载荷，编译强制验签的 Updater；公钥须匹配 `Assets/full-install-release-public.pem` |
| `-DatabaseMigrationDirectory <目录>` | 可选；只接受经过评审的兼容 SQL，用于已有独立数据库的覆盖安装。常规新装包不传此项 |

### GitHub 测试包

在 [Windows 仓库 Actions](https://github.com/PikaNova/novora-windows/actions/workflows/build-test-installer.yml) 手动运行 **Build Windows test installer**。工作流分支选包含本轮 Windows 改动的远端分支；先在 `source_repository` 选择公开的 `PikaNova/Novora` 或私有的 `PikaNova/Novora-future`，再在 `source_ref` 填对应的业务源码分支、标签或提交。下载安装 artifact（仅含 EXE）；另行保留同次构建的 diagnostics artifact，其中 `build-info.json` 对应源码提交。选择私有 `Novora-future` 时需要隐藏的只读源码凭据 `NOVORA_SOURCE_TOKEN`。Actions Secret `NOVORA_UPDATE_SIGNING_KEY_PEM` 可选（仓库级或 `windows-release` 环境级）；有密钥时 runner 派生公钥并注入 `updater/trust.json`，私钥不写入 payload 或 artifact。未配置密钥时继续生成禁用在线更新的 unsigned candidate；已配置但格式错误时构建失败。测试工作流不使用完整安装载荷签名私钥、不创建 Release；产物仅供隔离 VM 测试。

### GitHub 正式安装包候选构建

在 Windows 仓库 Actions 中手动运行 **Build Windows release installer**，`source_ref` 填公开仓库 `PikaNova/Novora` 的稳定分支、标签或提交。该流程只从公开仓库取业务源码，不使用本地 `Novora-future` checkout。默认 `include_update_assets=true`：同一次完整构建生成 Setup 和全部分发资产，分别上传完整分发、单独安装包、构建诊断三个 artifact，保留 30 天。安装 artifact 仍仅含 EXE，方便学校直接取包；完整分发 artifact 含下节列出的全部更新资产。诊断 artifact 含 build-info、清单/可选签名、公钥信任材料、release-status 和体积报告；不含私钥、stage 副本或第二份完整安装载荷 ZIP。

完整分发需要 Actions Secret `NOVORA_UPDATE_SIGNING_KEY_PEM`（仓库级或 `windows-release` 环境级；同名时环境级优先）。它用于更新包签名，不是正在申请的 Windows 代码签名证书；缺失时明确失败，不上传假签名或缺件套件。只需隔离 VM 安装候选时，显式选 `include_update_assets=false`，仍保留未配置更新密钥也能构建的原用法。`NOVORA_FULL_INSTALL_SIGNING_KEY_PEM` 继续可选；Setup Authenticode 未配置也不阻断构建。该流程不创建公开 Release 或启用作者端推荐。

更新密钥预检在安装器编译前执行：支持 `PRIVATE KEY`（PKCS#8）、`RSA PRIVATE KEY`（PKCS#1）及字面量 `\n` 换行；同时提供公私钥时选择唯一私钥，不再截取第一个 PEM 块。多个私钥会被拒绝，完整分发仅有公钥也会明确失败。私钥通过临时数据签名和公钥验签后才写入 runner 临时文件，日志不输出密钥正文；仅安装候选仍允许公钥或不配置密钥。直接调用 `build-distribution.ps1` 也会在复制 Setup、压缩业务包前检查实际签名能力。

正式签名构建只在可信发行环境进行。载荷签名覆盖产品、版本、应用 build ID 和完整文件清单；它不等于 Setup EXE 的 Authenticode 签名。状态文件分别记录更新公钥信任、完整安装载荷签名和 Setup Authenticode，不能把“全部更新资产已签名”当成 EXE 已有发布者证书；测试 workflow 当前不使用完整安装载荷签名私钥。

### 完整分发产物

完整 artifact 名称为 `novora-windows-distribution-<version>-<sourceCommit>`；内部是可逐个上传到同一个 `PikaNova/Novora` Release `v<version>` 的平铺文件，不需要先合并不同 run 的产物。

| 文件 | 用途 |
| --- | --- |
| `Novora-Setup-<version>.exe` | 完整离线新装、升级、修复；软件内下载并校验后由管理员手动运行 |
| `Novora-App-<version>-win-x64.zip` / `.nvu` | 传统 server 安装的在线 payload / 离线导入容器 |
| `release-manifest.json` / `.sig` | 传统应用推荐和 GitHub 兜底的标准签名清单，包含同次完整 EXE 的 URL、大小和摘要 |
| `Novora-Client-<version>-win-x64.zip` / `.nvu` | 完整桌面客户端更新 |
| `Novora-Web-<version>-win-x64.zip` / `.nvu` | Web 组件；只接受配套 API 恰好为本次版本 |
| `Novora-Api-<version>-win-x64.zip` / `.nvu` | API 组件；只接受配套 Web 恰好为本次版本 |
| `Novora-WebApi-<version>-win-x64.zip` / `.nvu` | 组合业务更新；旧独立组件版本优先选此包，不猜测跨版本兼容范围 |
| `<type>-payload-manifest.json` / `.sig` | client、web、api、web-api 对应的原始业务签名清单；与 `.nvu` 内标准清单字节一致 |
| `control-center-<version>-win-x64.zip`、`launcher-<version>-win-x64.zip` | Windows 桌面组件；前者不含 tray，后者包含完整桌面 |
| `service-host-<version>-win-x64.zip` | 仅兼容旧平铺安装；已注册到版本目录的 ServiceHost 必须走完整 Setup |
| `updater-<updaterVersion>-win-x64.zip` | Updater 和独立 helper；不包含 trust.json、事务状态或私钥 |
| `Novora-NodeRuntime-<nodeVersion>-win-x64.nvu` | Node 24 运行时，不包含 PostgreSQL、配置或业务数据 |
| `<component>-release-manifest.json` / `.sig` | 八种组件的作者端推荐清单；与上述 payload 清单使用不同名字，避免相互覆盖 |
| `build-info.json`、`release-notes.md`、`PUBLISHING.md`、`distribution-index.json` | 同源构建身份、版本说明、发布操作和完整文件索引 |

Updater 用暂存 EXE 的实际产品版本，Node 用构建记录中的运行时版本，不把它们伪装成应用版本。产物齐全不代表每个组件都有新版本，也不代表应该同时推荐所有组件。选择实际发生变化的组件；安装器、恢复、卸载或维护协议变更走完整 Setup。

`minimum_version` 填本次实际验收过的最低源版本，必须低于目标版本；不要把表单预填值当成兼容性验收。各业务清单绑定同一完整 EXE；签名私钥必须匹配该 EXE 暂存目录中的更新公钥。输出索引只在全部包打完后生成；任何组件缺失或打包失败都会终止，不把半套文件上传成完整分发。

发布时先上传同目录中的正式下载文件，再把原始清单字节和二进制签名导入对应作者端推荐服务。默认 URL 指向上述 GitHub Release；换签名内 URL 必须重新打包签名。业务组件的 `.nvu` 是组件入口消费的容器，不代表旧软件更新页已支持直接导入所有组件。作者端推荐、GitHub Release 和真实客户端在线升级验收仍是单独的发布动作。

本地已有完整 stage 和同次 EXE 时，可以复用它们生成套件，不重建安装器：

```powershell
./build-distribution.ps1 -Stage artifacts/windows/stage `
  -SetupFile artifacts/windows/installer/Novora-Setup-2.8.6.exe `
  -Output artifacts/windows/distribution -MinimumVersion 2.8.5 `
  -NotesFile <本版更新说明> -SigningKeyFile <发行私钥文件>
```

`./smoke-distribution-packaging.ps1` 用隔离小型输入和临时测试密钥，执行实际打包器、更新消费者验签、在线/离线一致性和全部组件资产校验；不会接触已安装服务、数据库或正式私钥。

`build.ps1` 依次完成：

1. 从 `-SourceRoot` 读取 `package.json` 版本，校验 `major.minor.patch`。
2. 在该源码目录执行 `npm ci`、`npm run build`、`npm run serve:build`。
3. 创建 `artifacts/windows/stage`，复制 `dist/`、`server-build/`、`package.json`、`package-lock.json`，并安装生产依赖。
4. 发布 `Novora.ServiceHost`、`Novora.Tray`、`Novora.ControlCenter`（输出到 `desktop/`，主程序名 `NovoraLauncher.exe`）、`Novora.Updater`，以及 single-file/self-contained 的稳定 `NovoraRecovery.exe` 和 `NovoraUninstall.exe`。稳定工具进入受管清单、唯一完整安装 payload，但不参与版本化应用的 buildId 文件集合。
5. 下载并解压固定版本的 Node.js、PostgreSQL 运行库与 VC++ Redistributable。
6. 复制安装/初始化/备份/恢复/维修脚本与图标。
7. 把版本号写入暂存 `operation-progress.ps1` 的两个标记（产品版本、PostgreSQL 版本），并保持 UTF-8 BOM；标记数量不为 1 会直接失败。
8. 生成 `build-info.json`、`payload-files.json` 和逐文件 `payload-hashes.json`；提供发行密钥时另写 `payload-hashes.sig`。
9. 调用 Inno Setup，传入 stage、产物目录、应用版本及 manifest、Updater、交接脚本摘要；不再生成或嵌入 `installer-payload.zip`。
10. 在输出根目录生成 `installer-size-report.json` / `.md`，记录 EXE 与 stage 字节数，以及应用、PostgreSQL、WebView2、桌面依赖、维护工具等分项和最大文件。分项是未压缩大小，不当作各项对压缩 EXE 的贡献；报告不进入 stage，不改变清单或 buildId。

## 3. 产物位置

```text
artifacts/windows/
  stage/                          # 完整安装器 payload
    build-info.json               # 版本、commit、构建时间、Node/PG 版本
    payload-files.json            # 受管文件清单
    active-version.json           # 有则参与版本指针校验
    dist/ server-build/ node_modules/
    NovoraServiceHost.exe  desktop/NovoraLauncher.exe  desktop/tray/  updater/
    NovoraLauncher.exe         # 稳定桌面入口，随 active-version 选择实际客户端
    NovoraRecovery.exe  NovoraUninstall.exe
    runtime/node.exe  postgres/  vc_redist.x64.exe
  installer/
    Novora-Setup-<version>.exe    # 学校电脑上的完整安装包
  installer-size-report.json     # EXE/stage 总量、分项和最大文件
  installer-size-report.md       # 可读报告，Actions summary 同步展示
  node-v*-win-x64.zip             # 下载缓存，可复用
  postgresql-*-windows-x64-binaries.zip
  vc_redist.x64.exe
```

`artifacts/` 已被 Git 忽略，不得提交安装包或运行库。

## 桌面客户端与稳定入口

完整包将控制中心、WebView2/.NET 依赖、Web 资源和托盘整体放在 `desktop/`。部署端把它们纳入构建身份并安装到 `versions/<version>-<buildId>/desktop/`，实际运行客户端不再在安装根原地覆盖。

快捷方式、登录启动及任务栏跳转统一指向 `NovoraLauncher.exe`；该 single-file/self-contained 入口按 `active-version.json` 启动实际控制中心，`--tray-host` 启动同一客户端目录下的托盘。保留根目录入口兼容旧桌面、登录和任务栏快捷方式；不新增 bin 入口。实际客户端和稳定入口必须一起进入完整载荷；新装、升级和修复接收同一套文件。

活动指针的可选 `clientDirectory` 与应用目录分开。例如：

```json
{"version":"2.8.5","directory":"versions/2.8.5-111111111111","buildId":"111111111111","clientDirectory":"versions/2.8.5-111111111111/desktop"}
```

完整安装同时选择该构建的桌面目录；应用/服务端单独更新时保留所选客户端。客户端包和 control-center/launcher 组件包保持原有签名与内部路径格式，在新的 `versions/client-<version>-<transactionId>/` 中准备完整客户端，再原子切换 `clientDirectory`；失败或中断恢复原指针，旧目录不被原地修改。旧平铺安装仍走原来的更新路径，不新增 active 指针前置条件。

制作传统 client 包仍向 Packager 传完整 stage；它会识别 `desktop/`。制作 control-center/launcher 组件包时，源目录使用 `stage/desktop/`（control-center 包不包含 `tray/`，launcher 包可包含）。

控制中心的页面资源与实际运行的客户端一起部署：版本化安装使用 `versions/<build>/desktop/Web/`，独立客户端使用其自身 `Web/`，旧平铺安装使用安装根的 `Web/`。WebView 始终加载当前控制中心 EXE 同级资源；安装根仍供维护脚本、配置和服务操作使用，不从旧目录回退加载另一版页面。

## 安装与部署流程

Inno 先做新装只读预检和运行库检查，再由 Inno 将唯一一份完整载荷释放到受保护的 `%ProgramData%\Novora\Updates\attempt-*`。新装、覆盖升级、修复和静默模式使用同一释放规则，确保交接前已有 `launch-setup.ps1`、Updater 和完整清单。释放时保持 Inno 进度可见，之后切换到原 Updater 事务进度；静默和修复不依赖可视窗口解包。旧 attempt 的 ZIP 消费逻辑仅保留兼容，新包不生成这种归档。client/server/component 在线更新 ZIP 格式不变。运行库报告需重启时，Setup 在释放载荷前退出，管理员重启后手动重跑同一个包；不注册自动续跑。正常情况下 Setup 在 `ssPostInstall` 校验交接文件后启动独立后台交接进程，由后者启动并等待 Host，通过真实退出码和同 attempt、同版本的成功回执确认结果。进度窗口不再拥有 Host 的进程生命周期。交互窗口与 worker 复用 Setup 的提权，使用与载荷分开的本次专用 .NET 解包目录；静默模式不打开 WPF，事务失败时保留恢复材料。

安装准备阶段在 Inno 原生页面显示当前步骤和滚动进度：恢复状态检查、新装预检或旧客户端检查、WebView2 / VC 运行库检测、离线运行库解压与安装、受保护目录准备。未知总量不显示百分比。小型准备脚本排在运行库之前，两个离线运行库与正式载荷使用独立固实压缩块，保留全包压缩而避免提取后置脚本时重复解压大型前序文件。

交接时 Inno 继续显示“正在启动并执行安装事务”。只有本次 Updater 窗口触发 `ContentRendered`、通过本次专用的命名事件回报后，交接脚本才隐藏 Inno；进程启动不等于窗口就绪。30 秒未收到窗口就绪回报或子进程提前退出时保留 Inno 可见，不据此判定事务失败。静默和修复沿用原 worker 路径，不创建窗口就绪事件。准备步骤的起止、结果及 `elapsedMs` 写入 Inno 日志；`installer-handoff.log` 另记 `window-starting`、`window-ready` / `window-not-ready` 与窗口等待耗时。完整安装分阶段脚本、修复脚本及完整安装回滚脚本均以 `UseShellExecute=false`、`CreateNoWindow=true` 和隐藏窗口样式启动 PowerShell，不依赖事后关闭控制台；退出码和原有文件日志保持可用，正常 UAC 与业务进度窗口不隐藏。运行库要求重启、安装结果校验及失败恢复边界不变。

控制中心的环境检查、初始化、备份／恢复及系统信息读取使用页面内的任务进度区，不依赖覆盖 WebView2 的原生浮层。检查脚本的 stdout JSON 与 stderr 中文进度均按 UTF-8 读取；有总量时显示实际比例，无总量时显示滚动进度并更新当前步骤与等待时间，后续无总量步骤会清除上一项百分比。初始化确认后禁用重复提交和返回，进度保留到健康验证、安装提交与最终状态刷新结束；只有应用成功才进入完成页，失败留在确认页展示错误并允许重试。这里的百分比表示当前步骤，不把数据库等子任务完成当成整个初始化完成。进度区随内容滚动保持可见。

安装准备阶段会同时保护数据根和承载维护 journal 的 `config/` 目录。旧 ProgramData 默认继承的 Users 目录写入权限，仅在识别为既有默认权限时改为对子目录继承，不再作用于 `config` 本身；保留现有文件内容及文件和无关业务目录的有效权限；Windows 可重算继承元数据或合并等价 ACE，不保证 SDDL 字符串不变。不递归重置业务数据。陌生写入授权、非可信所有者或重解析点仍会阻断。校验失败消息包含具体路径，便于定位。

覆盖安装冻结 Novora 业务写入，为现有 PostgreSQL 创建保护备份。版本部署不会改动 PostgreSQL 的运行时或服务路径。静态自检通过后先执行清单声明的[兼容迁移](PHASE2-DATABASE-PROTECTION.md)或 no-op，再切换指针、更新 Novora 服务路径并验证目标健康。服务禁用或数据库不可用会阻断，不改变启动策略。新装退出 10，必须从初始化向导验证服务和数据库后才提交并写 ARP。运行同一包可按原 attempt 的持久证据续跑，证据不足时先安全回滚。详细入口见[阶段 2 实现记录](PHASE2-IMPLEMENTATION-RECORD.md)。

提交后登记失败不会回滚已提交程序；同一构建与载荷且活动指针仍匹配时，重跑完整包只补登记。ARP 的卸载命令指向安装根下稳定的 `NovoraUninstall.exe`；新包使用 `Uninstallable=no`，不再生成 Inno 卸载器。稳定入口持锁准备外部执行副本并发布 pending locator，再交给同一个 Coordinator 完成系统入口、受管程序和所选数据的清理。默认保留数据，完整删除须显式选择；中断后从保留的外部 attempt 重试，沿用原选择。旧版同步 Inno 入口只能兼容交接，启动器退出不代表卸载完成，最终结果以外部 `updater/result.json` 为准。具体阶段、待验收差异及复现命令见 [阶段进度](WINDOWS-UPDATE-PHASE-PROGRESS.md) 和 [测试报告](WINDOWS-UPDATE-PHASE2-TEST-REPORT.md)。

阶段 3 的恢复任务在首次维护阶段之前准备；恢复失败会停止自动重试。当前候选的本地证据、外部卸载重试及按日期保留的 VM 验收状态见[阶段 3 验收记录](WINDOWS-UPDATE-PHASE3-ACCEPTANCE-REPORT.md)。正式发布默认通过上述 Actions 生成完整包；用户明确授权的本地候选可使用相同 `build.ps1` 与载荷校验入口生成，并记录应用源码、Windows 源码和更新信任配置。两者均需 Windows VM 验收，本地隔离检查不代替覆盖升级和断电恢复验收。

### 关闭进度窗口与 Setup 等待上限

交互安装可关闭进度窗口，Host 与后台交接继续运行。需要再次查看时，打开 `%ProgramData%\Novora\Updates`，双击 `install-progress-<attemptId>.lnk`；它只读取原事务，不再启动第二个 Host。每个 attempt 同时只显示一个观察窗口。收尾后删除此临时入口；失败结果和原有恢复材料规则不变。

Setup 总等待上限为两小时（区别于窗口首次渲染的 30 秒等待）。超时使用退出码 **11** 和“安装仍在后台进行”完成页，不返回成功回执，不删除 attempt/bundle。后台交接继续校验结果、启动原桌面会话中的客户端并提交启动回执；关闭 Inno 也不会中止这条收尾链。静默和修复模式同样受总等待上限约束，不创建进度窗口。正常的 0／10／失败退出码含义保持不变，旧 `--full-install-ui` 默认启动合同仍兼容；新安装器显式使用 `--observe-only true`，并绑定原 attemptId、后台交接进程 PID 和启动时间。

原候选的 VM 验收已获用户确认通过；本轮只增量检查关闭／重连和后台收尾，不重跑既有矩阵。

## Windows 诊断包

控制中心“服务日志”页的“收集诊断包”会生成本机 ZIP，包含 Novora 日志、安装/Updater 状态、近期 Inno 日志、服务/进程摘要及近 14 天相关 Windows 事件。它不上传文件；常见凭据模式会脱敏，但日志仍可能包含请求或业务错误内容，分享前应检查。完整收集范围、大小限制、隐私说明及控制中心无法启动时的手工取证路径见 [Windows 诊断包说明](WINDOWS-DIAGNOSTICS.md)。
