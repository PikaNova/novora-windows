# Windows 更新阶段 3：实现与验收记录

日期：2027-01-01（更新：2027-01-02）
工作树：`_scratch/windows-current-main-20261230-183806`（main；源码提交见 Git 历史）
依据：`G:/Documents/Codex/Novora-windows-update-architecture.md` v1.1，§7、§8、§12、§13。

## 当前结论

阶段 3 的可信恢复、并发身份和统一卸载已实现；既有候选 VM 验收已经用户确认通过。2027-01-02 继续补齐完整安装观察窗口重连与 Setup 总等待上限，当前新增路径及证据见下节。第三项保持“统一卸载事务，完成保留数据／完整删除及失败恢复”。最新完整包仍在本地交付；本次针对用户反馈的 CI 失败运行 Actions 验证，结果见下节。

## 2027-01-02 最新交付：非中文系统重连入口修复，Actions 全部通过

- CI 诊断明确显示 Host 与观察器已启动，失败来自 WScript 保存中文快捷方式文件名时转成 `????`。已改为 `install-progress-<attemptId>.lnk`，保留中文说明与原事务绑定；16 秒慢启动、真实重连、单 Host、客户端最终回执及退出 Setup 后独立收尾检查通过。
- 修复提交：`8284ddd35c670e1ae96df7363b5738fbbecd6134`。Actions run `53271534488` 已完成且为 `success`，包括全部更新／恢复合同检查、完整构建、候选状态与阶段 3 载荷校验，以及安装包／诊断产物上传。
- **使用此本地包**：`G:/Documents/Codex/Novora-Develop/Novora-windows-develop/releases/2.8.5-local-shortcut-fix-20270102/Novora-Setup-2.8.5.exe`，**634,044,665 bytes（604.67 MiB）**，buildId `885294ceb231`；公开应用仍固定最新 `d516bbb29d38a15e25733a91faa96a18ca109775`。标准完整构建约 449.46 秒，其中 Inno 编译 277.985 秒；最终载荷合同校验通过，staged launcher 与修复源码一致。
- 更新验证公钥与原配置一致且已入载荷；`fullInstallPayloadSignature=not-configured`、`setupAuthenticode=NotSigned`，延续用户允许的未签名交付。既有 VM 通过结论保持；本次快捷方式修复未重新安装到 VM。证据：`artifacts/observer-ci-complete/` 与 `artifacts/windows-local-shortcut-fix-20270102/`，交付目录附 `release-status.json`、`installer-size-report.md`、`remote-run-result.json`。

## 2027-01-02 此前 r2 候选：既有 VM 验收通过，补齐两项交互缺口

用户已确认“VM 验收都已经通过，正常进入新版”，沿用该结论；下文按日期保留的“待 VM”属于当时记录，不再作为既有候选的发布阻断。本轮不要求重跑整套 VM 矩阵。

- 完整安装改由独立后台交接进程启动并等待 Host，进度窗口用 `--observe-only true` 读取同一 attempt。窗口可关闭，`%ProgramData%\Novora\Updates\install-progress-<attemptId>.lnk` 可重连原事务；后台交接进程 PID 加启动时间防止误认复用 PID；观察持续到客户端启动回执提交完成，不在 Host 返回交接状态时停住。旧版不带观察参数的调用继续保留原先的 worker 启动及关闭前最小化合同。
- Setup 的总等待上限为两小时；超时返回 **11（后台进行中）**，Inno 显示明确状态且保留 attempt/bundle，不把超时当安装成功。独立交接进程继续等 Host、校验回执、在原桌面会话启动客户端并调用客户端回执 finalizer。该收尾不依赖窗口保持打开。
- 10 项 C# 观察器检查通过；真实 PS5.1 交接／快捷方式集成验证覆盖窗口退出、同 attempt 重连且仅一个 Host、无窗口客户端收尾，以及实际退出 Setup/watchdog 后的继续收尾。总等待用缩短的测试期限验证，不空等两小时；原窗口就绪及无控制台检查、原静默／修复交接检查通过。证据在 `artifacts/windows-local-observer-timeout-20270102/`。
- **本轮最终本地包（r2）**：`G:/Documents/Codex/Novora-Develop/Novora-windows-develop/releases/2.8.5-local-observer-timeout-20270102-r2/Novora-Setup-2.8.5.exe`，**634,048,921 bytes（604.68 MiB）**，buildId `b2abe69c2167`。标准 `build.ps1`、Inno 完整编译（241.031 秒）与完整载荷合同校验通过；Windows 基线为 `b9887c2` 加当前工作树修改，公开应用固定 `d516bbb29d38a15e25733a91faa96a18ca109775`。更新公钥配置与原候选一致且已入载荷；`fullInstallPayloadSignature=not-configured`、`setupAuthenticode=NotSigned`。未触发 Actions、未发布 Release/tag；本轮源码提交与推送记录见 main 历史及工作区更新记录。
- 最终定向证据：`observer-fixtures-final.log`（10 项）、`observer-handoff-normal-final.log`、`observer-handoff-close-final.log`、`continuation-smoke-final.log`（缩短时限验证超时），以及 `payload-validation.log`、`final-verification.log`、`release-status.json`。关闭／重连使用真实生产交接脚本和真实独立进程，Updater／桌面客户端为隔离适配器；940 与 680 宽度的 WPF 离屏渲染已检查，未显示或操作用户桌面窗口。
- **新增路径的 VM 增量确认**：关闭进度窗口后从快捷方式重连；确认同一次事务仍在继续并可正常进入新版。旧矩阵通过结论不撤销。两小时超时、Setup 退出后的存活和收尾由隔离定向检查覆盖；交接状态不会终止观察，最终回执到达后才显示完成。
- 历史版本／保护备份的自动保留数量仍与原计划有差异；本轮不引入自动删除，保留策略范围例外尚未由用户确认。签名按用户要求排除在本轮完成条件之外。


## 2027-01-02 安装反馈、检查编码与初始化进度（此前候选，VM 已确认通过）

- Inno 准备页显示运行库检测、解压、安装和受保护目录准备的真实步骤及滚动进度；小脚本前置，运行库与完整载荷分固实压缩块。Updater 首次渲染并回报本次事件后才隐藏 Inno；30 秒未就绪或提前退出则保持 Inno。安装、修复与回滚的后台 PowerShell 从创建时禁止控制台，保留正常 UAC、事务窗口、日志和退出码。
- 修复检查脚本 stderr 未显式使用 UTF-8 的问题。通过真实 Windows PowerShell 5.1 子进程执行临时脚本，中文进度与 stdout JSON 同时正确解码，不执行真实系统检查或安装。
- 在 Web 页面中显示连续任务进度，避开原生 WPF 浮层与 WebView2 的显示层冲突。有总量时显示真实比例（修复整数除法），无总量时滚动，切换阶段清除过期百分比；等待秒数持续更新。任务区在滚动时保持可见，覆盖确认初始化、授权等待、脚本步骤、健康验证／安装提交和最终状态刷新。失败不再误报初始化完成，保留错误并允许重试。
- 本轮控制中心 **41 项检查通过**；Release 编译通过；生产 Web 资源的无头 Edge 页面检查覆盖中文环境检查、两类进度、忙碌时按钮禁用、最终刷新、失败重试和成功完成，1366×768 与 1000×680 已截图检查，未操作用户桌面。网页检查使用模拟宿主状态，不等同于 VM 中真实服务初始化。
- Inno 小载荷编译、六路径载荷库存与 pre-worker 交接、原交接 smoke、就绪信号／超时／提前退出及无控制台子进程检查通过。证据目录：`artifacts/windows-local-setup-feedback-20270102/`，包括 `window-ready-smoke.log`、`payload-layout-smoke.log`、`install-handoff-smoke.log`、`controlcenter-tests.log`、`controlcenter-web-build.log`、`ui-check.log` 与 `ui-*.png`。
- 标准 `build.ps1` 与 Inno 完整编译通过，最终包 **634,047,535 bytes（604.67 MiB）**，buildId `d15f6aa2e889`。产物：`G:/Documents/Codex/Novora-Develop/Novora-windows-develop/releases/2.8.5-local-setup-feedback-20270102/Novora-Setup-2.8.5.exe`。固定公开应用 `d516bbb29d38a15e25733a91faa96a18ca109775`；Windows 基线 `d7dfd8b` 加本轮工作树修复。完整载荷合同与清单验证通过；stage 页面资源与实际检查的生产资源一致，包含任务条及固定显示样式。更新公钥、仓库与作者端地址匹配原配置，公钥已入清单且不含私钥。`onlineUpdateTrust=configured`、`fullInstallPayloadSignature=not-configured`、`setupAuthenticode=NotSigned`。不触发 Actions，不创建 Release/tag。该候选后续已获用户确认 VM 验收通过；新增交互范围见当前结论。

## 2027-01-02 控制中心页面资源定位修复（本地候选）

VM 的 Inno 日志确认 `desktop/Web/index.html` 已释放；恢复日志确认 Novora 2.8.5 HTTP 健康检查通过，安装交接也已完成。控制中心将 `Runtime.Root` 改为安装根目录后，WebView 仍从 `Root/Web` 读取页面，与版本化桌面目录不一致，导致“WebView2 assets are missing”。

- 区分安装根和正在运行的客户端目录：维护脚本、配置和服务入口继续使用原安装根；页面资源从当前控制中心 EXE 同级 `Web/` 加载，不跟随其他构建的活动指针或旧根目录资源。缺失错误包含实际查找的 `index.html` 路径。
- 控制中心 35 项检查通过，包含新增的版本化布局、独立客户端目录、旧平铺布局和缺失资源不回退检查；Release 编译通过。隔离版本化目录中启动实际 WPF/WebView2，根目录无 `Web/`，可访问树确认 `https://appassets.novora/index.html` 和运行总览内容已加载；未启动或修改本机业务服务。用户按 Esc 停止桌面自动化后未继续操作桌面。
- 本次本地完整包沿用公开应用 `PikaNova/Novora@d516bbb29d38a15e25733a91faa96a18ca109775`（2.8.5），Windows 源码包含当前 main 与本节修复。使用独立干净应用工作树，不混入较新主应用工作树的未发布改动。
- 本地 `build.ps1` 完整执行及 Inno 编译成功，Windows 修复源码提交 `d101035`，buildId `f71f565874b6`。安装 EXE **634,036,925 bytes（604.66 MiB）**；产物：`G:/Documents/Codex/Novora-Develop/Novora-windows-develop/releases/2.8.5-local-webroot-20270102/Novora-Setup-2.8.5.exe`。无 GitHub Actions 构建或 Release/tag 发布。
- `validate-installer-payload.ps1` 通过：稳定入口库存、完整应用载荷完整性及 buildId 与部署消费者一致。额外检查确认 `desktop/Web/index.html` 及其本地引用资源齐全，`updater/trust.json` 已入清单；该公钥、仓库和作者端地址与上一候选一致，公钥配置不含私钥。
- `onlineUpdateTrust=configured`、`updateTrustMatchesPreviousCandidate=true`、`fullInstallPayloadSignature=not-configured`、`setupAuthenticode=NotSigned`。这是本地未签名 VM 候选；用户应关闭旧控制中心/托盘后在原 VM 覆盖升级，不需重装 WebView2 或重置数据库。该候选后续已获用户确认 VM 验收通过。
- 保留固定公开 2.8.5 的依赖；构建期间生产依赖审计报告 4 项（1 moderate、3 high），本轮未改动主应用依赖。Inno 既有 per-user area 与 FileCopy 重命名提示仍在，均未阻止编译。
- 本地证据：`artifacts/client-webroot-tests.log`、`artifacts/client-webroot-build.log`、`artifacts/windows-local-webroot-20270102/build.log`、`payload-validation.log`、`release-status.json` 与 JSON/Markdown 体积报告（均在同一输出目录）。

## 2027-01-01 VM 权限阻断修复（前一候选）

VM 的 `config` ACL 包含继承的 Users `DCLCRPCR`（0x116，目录 Write）授权；它在 `MaintenanceRecoveryTask.Register` 验证 journal 父目录时被拒绝。attempt 和 bundle 权限正常。旧准备脚本仅收紧数据根，未迁移已存在的 config，隔离事务测试也未覆盖此真实继承组合。阻断发生在首个维护阶段之前，因此这次没有生成 `maintenance.log`。

准备脚本现使用同一已识别的旧权限迁移策略处理 data/config 两个目录，通过同对象句柄固定后操作并重新校验；保留对子目录的授权、既有文件内容及文件和无关业务目录的有效权限。Windows 可能重算继承元数据或合并等价 ACE，不保证 SDDL 字符串不变。共享权限校验保持不变，只补具体失败路径；陌生写授权、不可信所有者和重解析点仍拒绝。

- 本机 PS5.1 精确 VM 描述符迁移、幂等和拒绝检查、打包 smoke、恢复定向测试通过。两个 Actions 已加入 `smoke-prepare-attempt-acl.ps1 -Live`，在提升权限的临时目录中创建旧 ACL，再通过独立 PS5.1 进程执行生产准备入口；不操作真实安装、服务或恢复任务。
- CI 检查现有配置内容及有效权限、无关业务目录有效权限和子目录授权保留；真实 C# `MaintenancePathSecurity.ValidateDirectoryTree(config)` 与 `ValidateFile(journal)` 通过，并保留不可信 Updates 等拒绝场景。启用 Live fixture 后修正了其旧权限初始化、等价 ACE 比较和 PS5.1 预期失败退出码捕获；生产安全判定未放宽。
- [Actions 53159383974](https://github.com/PikaNova/novora-windows/actions/runs/53159383974) **success**；Windows 源码 `5d9da9bed099bde112500d067fc552f801d2bac4`，实现提交 `3b638511b477b683c69d1c353e2c87029dbddfc4`。更新/恢复/卸载/客户端及旧 ACL 门禁、完整安装器编译、stage 校验和两附件上传全部通过。
- 固定公开应用源码 `PikaNova/Novora@d516bbb29d38a15e25733a91faa96a18ca109775`，版本 `2.8.5`，buildId `3adbd348a784`。EXE **635,028,928 bytes（605.61 MiB）**；[安装 artifact](https://github.com/PikaNova/novora-windows/actions/runs/53159383974/artifacts/18409617673) 仅含安装 EXE，635,029,086 bytes；[构建诊断 artifact](https://github.com/PikaNova/novora-windows/actions/runs/53159383974/artifacts/18410615510) 562,432 bytes。
- `onlineUpdateTrust=configured`、`fullInstallPayloadSignature=not-configured`、`setupAuthenticode=not-run`、`releaseUse=unsigned-candidate`。未创建 Release/tag。用户应退出旧失败安装窗口后，在同一 VM 使用本候选复测覆盖升级；不手改 ACL、不删除 attempt 或恢复记录，不跨 manifest 强行接管旧 checkpoint。VM 实际安装结果仍待反馈。
- 本地构建证据：`artifacts/config-acl-actions-success.log`、`artifacts/config-acl-actions-watch-delivery.log`、`artifacts/config-acl-diagnostics/`。下节保留前一瘦身候选的体积对比；旧候选存在本节 config 兼容缺陷，复测使用本节新包。

## 2027-01-01 完整包体积修复（前一候选对比）

- 移除 EXE 同时嵌入完整 ZIP 与散文件的重复表示。新装、覆盖升级、修复和静默路径在交接前收到相同完整 stage，保留所有离线依赖和原安装/恢复事务。
- 修复旧覆盖升级规则缺少 `launch-setup.ps1` 与 manifest 的入口库存问题。`smoke-inno-payload-layout.ps1` 按实际 [Files] 规则构造目录，六条路径执行真实 launch-setup pre-worker 代码；只将受保护文件写入换为隔离文件适配器，不执行安装 worker。
- 安装/构建诊断 artifacts 分开，新增 JSON/Markdown 分项体积报告。线上 client/server/component ZIP 不变，旧 ZIP attempt 消费逻辑保留。
- 本轮本地 `smoke-installer-packaging.ps1` 和 `smoke-inno-full-upgrade.ps1` 通过，后者包含六路径库存/交接检查及原安装/恢复 fixture。体积报告的六分类 fixture、排序、求和及 stage 内容不变检查通过；未在本地完整打包。
- [Actions 53144596938](https://github.com/PikaNova/novora-windows/actions/runs/53144596938) **success**，源码 `cc207220954a46f92f9db5510056726fef0857fa`，固定同一公开应用源码 `d516bbb29d38a15e25733a91faa96a18ca109775`。CI 的更新/恢复/卸载/客户端门禁、两项打包 smoke、完整安装器编译、完整 stage 校验和两附件上传全部通过。
- 新 EXE **635,031,814 bytes（605.61 MiB）**；旧 EXE **1,410,784,971 bytes**，减少 **775,753,157 bytes／54.99%**，超过至少缩小 40% 的目标。[安装 artifact](https://github.com/PikaNova/novora-windows/actions/runs/53144596938/artifacts/18404131134) 仅含 EXE，635,031,972 bytes；[构建诊断 artifact](https://github.com/PikaNova/novora-windows/actions/runs/53144596938/artifacts/18403043970) 562,430 bytes。旧合并下载 2,193,364,519 bytes，安装附件下载减少 71.05%。
- 实际 stage 1,461,856,309 bytes／11,369 files；未压缩分项：应用 267,654,123，PG 125,898,162，WebView2 295,200,992，桌面依赖 291,615,621，维护工具 478,645,377，其他 2,842,034 bytes。分项不等于压缩 EXE 占比。
- 新 buildId `fcec90f9d483`；`onlineUpdateTrust=configured`、`fullInstallPayloadSignature=not-configured`、`setupAuthenticode=not-run`、`releaseUse=unsigned-candidate`。此次仍为 VM 验收候选，未创建 Release/tag；覆盖升级等下方 17 项 VM 矩阵仍待实机验证。
- 本地证据：`artifacts/single-payload-actions.log`、`artifacts/single-payload-diagnostics/`。以下历史通过证据保留原时间背景，不代替本轮新包与 VM 验收。

## 2027-01-01 补齐后的本地证据

- 补登记恢复在退休中断 journal 后，只要 `metadataPending` 未明确为 false，就保留开机任务与 `ResumeAfterSuccess` 标记；后续登记计划在锁内重读同一构建，成功登记后才清理。恢复定向 **38 项通过**（`artifacts/maintenance-recovery-final-tests.log`）。
- §10 桌面客户端整体目录化：完整包的 `desktop/` 参与 buildId，真实控制中心、托盘和 WPF/.NET/WebView2 依赖部署到构建目录；根 `NovoraLauncher.exe` 为 self-contained 单文件稳定入口，兼容旧固定快捷方式。
- 独立客户端包、control-center/launcher 组件包准备新客户端目录，再原子切换可选 `clientDirectory`；失败恢复完整旧指针，应用单独更新不丢客户端选择。新定向 **11 项通过**（`artifacts/client-layout-tests.log`），含真实签名包、UI 回执成功及错误事务回执补偿；不执行真实 UI。
- 现有更新测试 **353 项通过**（`artifacts/update-final-tests.log`）；控制中心检查 **31 项通过**；卸载契约 **21 项通过**。根入口调整未改变这些引擎数据流；实际入口交接另有下项证据。
- ControlCenter、Tray、Updater、ClientEntry Release 编译通过。ClientEntry self-contained/single-file publish 只有一个 EXE；隔离真实进程探针验证根入口分别启动所选控制中心／托盘，保留带空格及中文参数，不启动本机已安装实例。
- `smoke-installer-packaging.ps1`、`smoke-staged-deploy.ps1`、`smoke-full-install.ps1`、`smoke-inno-full-upgrade.ps1` 通过；部署 smoke 实际检查显式 `clientDirectory` 及托盘路径，打包 smoke 检查根入口不混入应用 buildId、真实桌面依赖进入清单和 archive。SCM、健康、数据库等仍为隔离适配器。
- 两个 Actions 加入恢复、卸载、客户端布局和控制中心检查。完整包仍只在 Actions 构建；构建运行与产物在执行后登记，不把本地单项目 publish 记为完整安装包。

以下表格保留前一轮阶段3交付时的检查记录。

## Actions 候选构建

- Windows 源码：`1e30b69dafb90439cb0ffcb94c55841deae908da`（main）。
- 正式应用公开源码：`PikaNova/Novora@d516bbb29d38a15e25733a91faa96a18ca109775`，版本 `2.8.5`，未使用本地较新的应用源码。
- [正式候选构建 53138257089](https://github.com/PikaNova/novora-windows/actions/runs/53138257089)：**success**。完整安装器编译、全部更新/恢复/卸载/客户端门禁、载荷校验及上传通过；只上传 artifact，未创建 Release/tag。
- [下载候选 artifact](https://github.com/PikaNova/novora-windows/actions/runs/53138257089/artifacts/18400534197)：`novora-windows-release-2.8.5-d516bbb29d38-unsigned-candidate`，压缩 artifact 2,193,364,519 bytes。内含 `installer/Novora-Setup-2.8.5.exe`（1,410,784,971 bytes）、升级 archive、build-info、清单和 release-status。
- 完整应用 buildId：`1d4af206172a`。`release-status.json`：`onlineUpdateTrust=configured`、`fullInstallPayloadSignature=not-configured`、`setupAuthenticode=not-run`、`releaseUse=unsigned-candidate`。在线更新公钥已配置，完整载荷签名与 Authenticode 未执行；未因申请中的签名阻塞候选构建。
- Actions 保留既有 CS8604、CA2022 及 actions Node 20 弃用提示，均未阻断构建；未为此扩大修改范围。

## 已取得的证据

| 检查 | 结果 | 证明范围 |
| --- | --- | --- |
| MaintenanceCore Release 编译 | 通过，0 错误、0 警告 | 新恢复/锁/单向事务接口可编译 |
| Updater、Uninstaller Release 编译 | 通过，0 错误、0 警告；最后补登记计划小修随定向 Tests 重新编译通过 | 正式配置无 fixture 绕过；小修不重跑既有 353 项 |
| Recovery Release 编译 | 通过，0 错误、0 警告 | 标记绑定、权限/宿主证据校验、后台交接入口可编译 |
| `dotnet run --project Novora.Update.Tests -c Release --no-restore -- --maintenance-recovery` | 19 项通过 | 首阶段前标记与锁绑定、PID 启动时间、跨 journal pending 卸载阻断、成功清理、卸载失败续跑、完成阶段不重放、原确认/manifest 身份、自动补登记未完成时停止重试与共享 ACL 校验 |
| `dotnet run --project Novora.Update.Tests -c Release --no-restore -- --uninstall` | 21 项通过 | 默认保留／显式完整删除、同一 plan 与恢复宿主、pending 阻断、安装归属、清单删除、外部回执与 SYSTEM 补登记保留原用户目录 |
| `dotnet run --project Novora.Update.Tests -c Release --no-build --no-restore` | 353 项通过，exit 0 | 受共享 Core 影响的现有更新测试；日志 `artifacts/phase3-update-tests.log` |
| 统一卸载外部链路 fixture | 已验证保留数据、purge 失败续跑、真实文件占用、ARP 末阶段失败、任务前置失败及历史入口交接；半写 request 最后单独修复并定向通过 | 真实 shim → Updater → PowerShell → 文件删除 → journal／续跑；OS 系统接口为隔离适配器 |
| `smoke-maintenance-guards-residue.ps1`（PS5.1） | 通过 | 原锁门禁、占用／拒绝残留、失败进度及系统入口阶段边界 |
| `smoke-inno-full-upgrade.ps1` | 通过 | 安装交接、提交后失败、客户端终态与归档选择；未执行 ISCC／真实安装 |
| `smoke-installer-packaging.ps1` | 通过 | workflow shell AST、8 组具名参数/可选签名、无密钥 candidate 分支、清单/归档/展开、生成端与消费端 buildId 一致 |

Tests 构建存在原有 `OperationProgressFixtures.cs:45` 的 CS8604 警告；上述定向检查未修改该既有代码。

## 事务契约

- named mutex 继续负责排他；`current.lock` 只记录当前真实事务 ID、PID 和启动时间，不成为第二把锁。
- 有自动恢复入口的事务在首个阶段之前完成恢复标记和按事务命名的 ONSTART 任务注册。登记失败不继续执行维护阶段。
- `recovery.flag` 与 journal 同目录，绑定事务与 checkpoint；Recovery 先验证标记、权限、宿主和原安装交接，再启动已记录的 Host。
- 交互确认与后台执行分开：恢复保留原 silent/confirmation 身份；后台 Host 只生成客户端交接请求，不在 SYSTEM 会话中启动用户桌面客户端。
- `rollback-failed` 或一次自动恢复失败后保留材料、停止自动尝试；手工恢复入口负责后续处理。
- 卸载采用单向、可续跑阶段；不可逆删除发生后不声称回滚成功。默认保留业务数据，完整删除必须显式选择。
- 新安装包不生成 Inno 卸载器；ARP 入口为稳定卸载器。恢复标记仍存在时，Setup 不删除 attempt/bundle。
- 本期继续在文件替换前拒绝降级；v1.0 的允许降级条目已明确修订，未以测试口径偷偷替换。

## 补登记、历史入口与保留材料

- SYSTEM 补登记只接受绑定相同安装根、数据根的 HKLM 原卸载命令中的 Desktop/Startup 路径，兼容旧 Updater 和新 shim 格式。无法核验时保持 `metadataPending`，由原用户会话运行安装器收口，不写入 systemprofile、不猜用户目录。
- 补登记计划复用原恢复事务 ID，限定可承接的安装／补登记 plan，保持开机任务与 marker 身份一致，避免生成孤儿任务。
- 自动 Host 即使退出 0，只要同一事务的 `ResumeAfterSuccess` 标记仍在，也停止后续自动重试；退出 10 等待用户初始化／客户端交接时不作失败处理。
- 历史 Inno 的同步卸载协议无法透明保留。兼容入口返回 10／`ok=false`／`uninstall-handed-off`，只表示交接，最终成功以外部 `updater/result.json` 为准。
- 完整删除针对明确绑定的 Novora 数据根；外部 attempt、结果、恢复副本继续保留。程序根未知文件不按安装清单误删。
- 最后一次完整外部 smoke 在半写 request 场景暴露了失败；修复后只重跑该受影响场景并通过，没有把失败那轮记成全脚本通过。

本机保留的验证日志：

- `C:/Users/Administrator/AppData/Local/Temp/novora-uninstaller-unpublished-final.log`：半写 request 最终定向通过。
- `C:/Users/Administrator/AppData/Local/Temp/novora-residue-current.log`：PS5.1 锁／残留 smoke。
- `C:/Users/Administrator/AppData/Local/Temp/novora-inno-final.log`：Inno full-upgrade 隔离 smoke。
- `artifacts/phase3-update-tests.log`：现有更新测试 353 项通过。

## 历史 VM 矩阵（反馈前记录；既有候选现已获用户确认通过）

下表保留反馈前的记录状态。2027-01-02 用户已确认 VM 验收通过并正常进入新版，当前结论以上方最新状态为准；不据旧表重新要求整套验收。新增观察窗口与总等待行为单列增量检查。

| 原计划场景 | 验收重点 | 反馈前状态（历史） |
| --- | --- | --- |
| 全新安装 | 无旧版备份、版本目录、SCM 路径、初始化后提交 | 未实测 |
| 正常覆盖更新 | 备份→部署→激活→健康→登记，数据保留 | 未实测 |
| 旧控制中心/托盘运行中 | 客户端退出、无僵尸进程、进度可见 | 未实测 |
| 服务无法停止 | 中止后不删程序/数据、失败阶段可见 | 未实测 |
| 数据库备份失败 | 不部署新版、恢复旧服务、数据完好 | 未实测 |
| 新服务启动失败 | 指针、ImagePath、旧服务恢复 | 未实测 |
| 健康检查失败 | 对应回滚及失败材料完整 | 未实测 |
| 安装中重启/断电 | 首次安装也有恢复任务；对应 Host 继续或回滚 | 未实测 |
| 降级安装 | 在修改文件前拒绝，旧程序/数据不变 | 未实测 |
| 更新 UI 退出并重连 | Host 不受影响，重新显示同一事务 | 未实测 |
| 两个安装包并发 | 只有一个状态机、第二个明确提示 | 未实测 |
| Inno 被关闭 | Host 继续，登记不依赖 Inno，恢复材料不丢失 | 未实测 |
| 同 semver 不同 buildId | 两个版本目录并存，激活身份正确 | 未实测 |
| 保留数据卸载 | 程序与受管系统入口清理；DB/配置/备份保留 | 未实测 |
| 完整删除及中断重试 | 外部执行/结果可用，续跑原完整删除选择 | 未实测 |
| 自定义根目录与带空格路径 | 恢复、卸载、日志定位一致，不误删其他内容 | 未实测 |
| 卸载后再安装/更新 | 未完成卸载阻断新事务；完成后可正常安装 | 未实测 |

## 当前运行边界

执行通道不是提升管理员，未进行真实 Task Scheduler 注册、SCM/ARP/UAC 操作，也未操作本机 PostgreSQL 或真实安装。2027-01-01 的完整包证据来自 Actions；2027-01-02 已按用户授权执行本地完整 `build.ps1` 与 ISCC，包身份和校验见对应候选小节。未在本机安装完整包。既有候选的 VM 实测以用户最新确认通过为准；本轮新增交互仅做增量确认。
