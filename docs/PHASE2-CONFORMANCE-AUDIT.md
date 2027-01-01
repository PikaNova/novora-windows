# Windows 更新阶段 2：架构一致性审计

审计日期：2026-12-30
对照基线：[Windows 更新架构](G:/Documents/Codex/Novora-windows-update-architecture.md) §3、§11、§13
工作树：`codex/windows-version-directory-foundation` / `novora-windows-phase1`

## 结论

2026-12-30 的阶段2候选通过本机局部检查后，2026-12-31 的用户 VM 实测继续发现了交接记录、载荷库存、暂停回执和客户端路径不一致的问题。修复和完整本地包见最新[测试报告](WINDOWS-UPDATE-PHASE2-TEST-REPORT.md)；真实环境验收仍未完成。

2026-12-31 确认的架构 §10 客户端版本目录化缺口，已在 2027-01-01 后续实现中补齐：完整桌面依赖进入构建目录，稳定根入口解析 clientDirectory，传统客户端包和独立组件包均用新目录与指针切换；服务端单独更新保留所选客户端。该补齐已通过本地集成检查，候选包与 VM 验收见[阶段3记录](WINDOWS-UPDATE-PHASE3-ACCEPTANCE-REPORT.md)。以下保留阶段2当时的证据背景。

本轮完成的阶段2缺口包括：

- 完整安装 plan 形成统一的 `init → precheck → confirm → verify-package → write-freeze → db-backup → snapshot-program → deploy-version → staged-self-test → migrate → activate-version → update-service-path → start-services → health-check → commit-application → finalize-metadata → launch-clients → done` 序列。
- Updater 显式绑定 `attempt-dir`、`install-root`、`data-root`、版本、attempt、build ID 和 manifest SHA256。
- `CONFIRM` 与 `VERIFY_PACKAGE` 产生持久证据；`LAUNCH_CLIENTS` 与 `DONE` 使用 Setup/Updater 双向文件交接。
- Updater 使用管理员 manifest；ARP 由 Host 写入，卸载命令指向稳定的 `updater\NovoraUpdater.exe`，而不是依赖 `unins000.exe`。
- 客户端启动失败在应用已提交后写入 `client-launch-failed.json` 并完成事务，不触发普通应用回滚；Setup 无论客户端启动成功或失败都会提交最终确认。

## §13逐项核对

| 架构要求 | 结论 | 当前证据 |
| --- | --- | --- |
| Inno 只把完整载荷释放到 `%ProgramData%\Novora\Updates\attempt-*` | PASS（代码候选） | `Novora.iss` 释放完整载荷到 attempt；Setup 校验本地交接、清单和哈希后才启动 Updater。真实 Inno/UAC/ACL 仍待 VM。 |
| Updater 显式接收 `--attempt-dir`、`--install-root`、`--data-root`，从 attempt 运行 | PASS（代码候选） | `UpdateInvocation`、`LocalInstallHandoff`、attempt ACL、payload 清单和构建身份都做绑定校验；Updater manifest 要求管理员权限。 |
| 完整安装 plan 拆成 §3 细粒度阶段 | PASS（代码候选） | `CreateOfflineFullInstallPlan` 已建立上述统一阶段；每个阶段进入 journal，已完成阶段通过持久证据复核后续跑。 |
| `HEALTH_CHECK` 在激活目标版本并启动服务后执行 | PASS（代码候选） | `activate-version → update-service-path → start-services → health-check → commit-application`；新装在初始化验证目标版本、数据库与监听归属后才提交。真实 SCM、服务账户、端口和 PostgreSQL 仍待 VM。 |
| `FINALIZE_METADATA` 由 Host 写 ARP，Inno 只等待结果 | PASS（代码候选） | `InstallRegistration` 写 HKLM ARP，失败保留 marker；同构建、同 manifest 且活动指针仍匹配时可重跑补登记。ARP 命令指向稳定 Updater；Inno 的 `unins000.exe` 仍可作为兼容性卸载入口，但不是 ARP 的正确性依赖。 |

## 其它计划约束

- **幂等与恢复：代码候选完成。** 已完成阶段不靠日志猜测；Updater 重新验证 attempt、包、目标目录、活动指针、数据库保护和客户端交接证据。证据不足时先进入恢复路径，避免重复补偿未知副作用。
- **数据库迁移：按阶段2边界完成。** 支持 no-op 与受限兼容迁移，并保留备份、ledger、行数和恢复证据；破坏性迁移、降级例外和自动 `pg_restore` 回灌继续拒绝。
- **签名：策略门槛已实现。** `RequireFullInstallSignature=true` 时无签名、错误签名和篡改载荷会被拒绝。GitHub 测试包不替代发行私钥和 Authenticode 验收。
- **真实环境验收：待 VM。** 本机隔离 smoke 不能证明真实 UAC、SCM ImagePath、服务账户、PostgreSQL 服务、ACL、.NET 单文件解包、非提权客户端和 ARP 注册表行为。

## 本轮验证

2026-12-30 已通过以下检查，均未生成完整 Windows 安装包：

- `dotnet build Novora.Updater/Novora.Updater.csproj -c Release --no-restore`（0 warnings，0 errors）
- `dotnet run --project Novora.Update.Tests/Novora.Update.Tests.csproj -c Release --no-restore`
- `powershell -NoProfile -ExecutionPolicy Bypass -File .\smoke-full-install.ps1`
- `powershell -NoProfile -ExecutionPolicy Bypass -File .\smoke-inno-full-upgrade.ps1`
- `powershell -NoProfile -ExecutionPolicy Bypass -File .\smoke-install-handoff.ps1`
- `powershell -NoProfile -ExecutionPolicy Bypass -File .\smoke-local-install-handoff.ps1`
- `git diff --check`

## 阶段2交付边界

阶段2的代码和本机验证已保存为可运行候选。交付已改为本地完整包，未触发 Actions；用户继续在 VM 验收。2026-12-30 未打包的记录保留其时间背景。阶段3的 RecoveryLauncher、PID 复用防护、稳定专用卸载器和完整故障矩阵仍按原计划保留。
