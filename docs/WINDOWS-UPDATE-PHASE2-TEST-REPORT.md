# Windows 更新阶段2：测试报告

首次本机验证日期：2026-12-30；最新修复验证：2026-12-31
工作树：`codex/windows-version-directory-foundation` / `novora-windows-phase1`
结论：**用户 VM 实测发现交接字段、事务库存、暂停回执和客户端启动路径问题；均已本地复现修复并重打完整包，旧 VM 暂停事务尚需读取回执确认，真实验收未完成。**

## 验证结果

| 检查 | 结果 | 说明 |
| --- | --- | --- |
| `dotnet build Novora.Updater/Novora.Updater.csproj -c Release --no-restore` | PASS | 0 warnings，0 errors。 |
| `dotnet run --project Novora.Update.Tests/Novora.Update.Tests.csproj -c Release --no-restore` | PASS | 覆盖 payload 签名/篡改、版本目录、服务恢复、PostgreSQL 保护、迁移、回滚、ARP retry、fresh initialization、attempt binding、package verification 和客户端更新。 |
| `smoke-full-install.ps1` | PASS | 完整安装隔离事务。 |
| `smoke-inno-full-upgrade.ps1` | PASS | Inno/Updater 隔离交接、稳定 ARP 命令、阶段窗口、恢复/回滚，以及客户端启动成功/失败都调用最终确认的脚本契约。 |
| `smoke-install-handoff.ps1` | PASS | 安装交接、初始化、客户端分流、控制中心/托盘版本与活动 build 绑定。 |
| `smoke-local-install-handoff.ps1` | PASS | attempt、confirmation source、ACL、repair、fresh pending 和同 attempt 绑定。 |
| 独立审核修复契约 | PASS | 失败客户端回执必须完整匹配 attempt、安装根、数据根、attempt 根、build ID 和 manifest；匹配失败证据可收口，篡改 manifest 被拒绝。 |
| `git diff --check` | PASS | 无 whitespace error；存在 Git 的 LF/CRLF 提示，不影响结果。 |

以上为 2026-12-30 的局部构建或隔离 smoke 记录，当时未生成完整 Windows 安装包，也未触发 GitHub Actions。

## 2026-12-31：安装启动失败修复与复测

用户提供的真实安装截图显示，在“启动安装”阶段因交接记录与实际参数不匹配而失败，不能继续把 VM 状态记为“尚未执行”。完整新装、覆盖和恢复流程仍待修正版复测。

根因：实际 `Write-LocalInstallHandoff` 遗漏 `confirmationSource`，而原测试手工构造的记录包含该字段，未覆盖生成端与读取端的契约差异。现补齐交互式 `setup-install-action` / 静默 `silent-policy`，不放宽校验。

| 本次定向检查 | 结果 | 说明 |
| --- | --- | --- |
| `smoke-local-install-handoff.ps1`（Windows PowerShell 5.1） | PASS | 从生产脚本提取真实生成函数，生成交互新装、交互覆盖、静默新装、静默修复记录并交给实际 C# 校验器；原有拒绝错误绑定和 ACL 检查保留。 |
| `smoke-install-handoff.ps1`（Windows PowerShell 5.1） | PASS | 安装交接、初始化、pending fresh retry、客户端请求/回执及活动 build 绑定。 |
| Inno Setup 完整包重编译 | PASS | 退出码 0；产品版本 2.8.5，553,590,261 字节（527.94 MiB），未签名。 |

修正版完整包位置：`artifacts/windows/windows-2ec2e87-handoff-fix-20261231/installer/Novora-Setup-2.8.5.exe`。沿用原完整载荷，更新启动脚本、对应 manifest 条目及安装器内嵌完整性校验值；应用基线仍为 `267ef991b55b-dirty`，不包含新一次主应用编译。该包为未签名的本地 VM 测试包，原包保留。

## 2026-12-31：确认记录导致包校验失败（第二次 VM 反馈）

用户在一次重启后提供 `result.json`：`完整安装 attempt 包含未清单声明的文件：updater\confirmation.json`，退出码 1。该记录由 `confirm` 阶段自己写入，下一阶段 `verify-package` 调用完整清单校验时拒绝了它；已有证据指向运行时文件与静态载荷边界冲突，不是重启或 51 秒超时。

本次修复：

- 仅在清单外文件库存检查中允许 `updater/confirmation.json`、`package-verification.json`、`client-launch-request.json`、`client-launch-failed.json`、`client-launch-verified.json` 这五个精确路径。已有进度/结果路径保持兼容；不允许整个目录或 JSON 通配，保留重解析点检查及证据消费端的 attempt/build/manifest 绑定。
- `Write-NovoraProgress` 在有 `NOVORA_ATTEMPT_ID` 时补入 `attemptId`；无绑定的原有调用不新增要求。UI 读取器将 `total:null` 视作未知总量，不再因 JSON 类型异常中止读取。
- 安装窗口详情区域增加垂直滚动，避免失败原因、回滚状态、日志路径被固定窗口高度截掉。

| 本次检查 | 结果 | 证据 |
| --- | --- | --- |
| 原实现复现 | 失败符合预期 | 新增回归逐步写入事务记录，第一项即抛出与 VM 相同的 `updater\confirmation.json` 异常。 |
| `Novora.Update.Tests` Release | PASS | 逐次添加五种运行时记录，仍得到相同载荷身份；未知 updater 文件及载荷篡改继续拒绝，原有测试通过。 |
| `smoke-local-install-handoff.ps1`（Windows PowerShell 5.1） | PASS | 实际脚本生成进度 → 实际 UI 读取器，覆盖 `total:null`、同 attempt 可见、其它 attempt 忽略、无 attempt 老调用，以及上一轮交接/ACL 回归。 |
| WPF 失败界面离屏渲染 | PASS | 使用实际窗口代码、主题和长错误详情，滚动后原因/回滚/日志均可见；未 Show 窗口，未运行 Loaded 安装 worker。 |
| 实际完整载荷含事务记录校验 | PASS | 11,373 个载荷文件，build ID `fb87dde64219`；探针记录在打包前移除。 |
| Updater 发布 / Inno 完整包编译 | PASS | 两者退出码 0；最终安装器 553,571,678 字节（527.93 MiB），2.8.5，未签名。 |

上轮完整包：`artifacts/windows/windows-2ec2e87-runtime-records-fix-20261231/installer/Novora-Setup-2.8.5.exe`。Windows 来源为 `2ec2e87` 加两轮本地修复；重新发布 Updater 和更新共享进度脚本，应用基线仍为 `267ef991b55b-dirty`、build ID `fb87dde64219`，未重新编译主应用。来源、构建和完整载荷检查结果记录在新产物目录 `BUILD-NOTES.md`。原包和首次修正版均保留。

VM 仍需使用最新完整安装器验证真实新装、覆盖、初始化和后续恢复；本次没有连接或清理用户 VM 的数据库、journal 或 attempt。

## 2026-12-31：结束交接与控制中心启动（第三次 VM 反馈）

用户报告主流程跑完，随后出现“暂停回执与实际退出状态不一致”和“控制中心未能启动：活动版本缺少启动程序”。本机通过真实生产函数复现两处错误：

- `WriteOfflineResult` 只把等待初始化视为暂停，遗漏等待客户端启动，导致进程退出10而回执写 `ok=true / exitCode=0`。现共用 `OfflineInstallResult` 生成结果，两种暂停均写 false/10；UI 均不把暂停当成功或失败。
- `deploy-staged-payload.ps1` 仅将应用与 ServiceHost 放入版本目录，控制中心/托盘及其依赖仍在安装根目录。现控制中心自身入口、托盘入口和 Setup 交接按该实际布局启动；活动 build 验证保留，不新增缺失文件回退。
- Setup 统一读取初次和最终确认结果，拒绝另一 attempt、错误退出码与伪成功暂停回执；`client-launch-failed` 是应用提交后的有效警告终态，不误写成等待初始化。

验证：`Novora.Update.Tests`、`Novora.ControlCenter.Tests` Release 通过；Windows PowerShell 5.1 实际 C# 回执生成器 → Setup 读取器通过，两种暂停和三种提交终态均覆盖；实际桌面路径选择隔离检查通过。已有控制中心测试保留的 CA2022 警告与本次改动无关。完整 stage 的11,373个载荷文件通过生产清单校验，事务探针文件打包前已移除。控制中心/Updater 发布成功，Inno Successful compile（282.594秒），完整包553,569,739字节，2.8.5，NotSigned。

新完整包：`artifacts/windows/windows-2ec2e87-client-start-fix-20261231/installer/Novora-Setup-2.8.5.exe`。Windows 基线仍为 `2ec2e87` 加本地修复；主应用沿用 `267ef991b55b-dirty`、build ID `fb87dde64219`，未重新编译主应用/Web UI或运行库。构建说明及日志在同目录。

当前已失败的 VM 可能仍是旧 manifest 绑定的暂停事务。需要读取 `config/maintenance-transaction.json`、`config/windows-install-state.json` 和安装根活动指针，确认提交点和原 checkpoint 后决定如何收口；不能直接用不同载荷接管，也不删除恢复材料。新包可用于独立快照验收。客户端整体版本目录化仍未实现，见[实现记录](PHASE2-IMPLEMENTATION-RECORD.md)。

## 本次实现覆盖

- `Novora.Updater/app.manifest` 要求管理员权限。
- ARP 由 Host 写入 HKLM，卸载命令指向 `updater\NovoraUpdater.exe`，显式携带安装根、数据根、桌面路径和启动路径；`unins000.exe` 不再是 ARP 正确性的依赖。
- 完整安装阶段固定为 `init`、`precheck`、`confirm`、`verify-package`、`write-freeze`、`db-backup`、`snapshot-program`、`deploy-version`、`staged-self-test`、`migrate`、`activate-version`、`update-service-path`、`start-services`、`health-check`、`commit-application`、`finalize-metadata`、`launch-clients`、`done`。
- Setup/Updater 使用确认文件、包验证文件、客户端请求、客户端回执和成功/失败 marker 完成跨进程交接。
- 客户端启动失败在应用提交后不触发应用回滚；最终确认器收口 journal 并写 `client-launch-failed` 结果，用户可从开始菜单重试启动客户端。

## VM 验收清单

使用修正版完整测试包，在干净 Windows VM 至少执行：

1. 交互式新装、静默新装、运行库要求重启、重启后继续；核对 attempt ACL、Updater 提权、安装根、数据根和版本指针。
2. 新装初始化；核对真实服务 `ImagePath`、服务账户、PostgreSQL 服务、独立数据库、目标版本 HTTP 健康和监听 PID 归属。
3. 旧平铺覆盖、已有版本目录覆盖；核对旧版本保留、活动指针、服务重启、快捷方式和普通桌面客户端权限。
4. 注入部署、健康、备份、服务启动、ARP 登记和客户端启动失败；核对未提交时回滚、已提交时 marker、同包重试和 journal 终态。
5. 真实保留数据卸载、修复、中断后重跑；核对配置、数据库、日志和版本目录的保留/删除边界。

## 未执行项和限制

- 已转为本地完整安装包交付；修正版真实安装验收仍待用户在 VM 执行。
- 未触发 GitHub Actions。
- 本机检查未执行真实安装；用户实测提供了交接和包校验阶段的失败证据，真实 SCM 写入、PostgreSQL 服务安装、UAC/ACL、ARP 注册表、非提权客户端和断电恢复尚无通过证据。
- 测试包签名策略和发行 Authenticode 仍需发行环境单独验证。

阶段2交付的是可运行代码候选和本机证据；VM 验收完成前不把阶段2标记为真实环境最终通过。
