# Windows 更新阶段2：实现记录

基线：`codex/windows-version-directory-foundation`。当前状态以[阶段进度](WINDOWS-UPDATE-PHASE-PROGRESS.md)为准；复现实测见[测试报告](WINDOWS-UPDATE-PHASE2-TEST-REPORT.md)。

## 正常路径

1. Setup 先做新装只读预检和运行库检查，再把完整载荷释放到受保护的 `%ProgramData%\Novora\Updates\attempt-*`。运行库要求重启时不释放程序；重启后管理员重新运行同一个包。
2. Setup 校验 `install-handoff.json`、Updater、哈希清单和 attempt ACL，Updater 再以显式 `attempt-dir`、`install-root`、`data-root` 启动。`Novora.Updater` 使用 `requireAdministrator` manifest；交互窗口只观察状态，普通桌面客户端由 Setup 在桌面会话启动。
3. Updater 以同一 journal 按顺序推进：`init`、`precheck`、`confirm`、`verify-package`、`write-freeze`、`db-backup`、`snapshot-program`、`deploy-version`、`staged-self-test`、`migrate`、`activate-version`、`update-service-path`、`start-services`、`health-check`、`commit-application`、`finalize-metadata`、`launch-clients`、`done`。
4. `confirm` 和 `verify-package` 分别写入 `confirmation.json`、`package-verification.json`；这些证据与 attempt、版本、build ID、manifest SHA256 绑定。已完成阶段只有在证据重新验证通过时才续跑。
5. `HEALTH_CHECK` 位于目标版本激活、服务路径更新和服务启动之后。覆盖安装健康失败进入原有恢复；新装由初始化向导验证目标 HTTP 版本、独立数据库和监听归属，写入 `initialization-verified` 后才允许提交。
6. `finalize-metadata` 由 Host 写 HKLM ARP。`InstallRegistration` 写入的 `UninstallString` 和 `QuietUninstallString` 都显式指向稳定的 `updater\NovoraUpdater.exe --offline-uninstall`，并绑定安装根、数据根、桌面路径和启动路径。登记失败只保留持久 marker，不回滚已提交应用；同构建、同载荷、活动指针仍匹配时重跑只补登记。
7. `launch-clients` 在交互模式写 `client-launch-request.json`，Setup 启动控制中心和托盘并写 `last-client-launch.json`。无论客户端启动成功或失败，Setup 都调用 `--finalize-client-launch`；Updater 成功写 `client-launch-verified.json`，失败写 `client-launch-failed.json`，已提交应用保持成功状态。
8. 新装的初始化交接使用 `awaiting-initialization` 和退出码10；客户端交接使用 `awaiting-client-launch`。两者回执都为 `ok=false`、`exitCode=10`，都保留 attempt 与 journal，禁止把中断或缺少证据的历史事务当成新的安装。

## 当前客户端布局

完整安装目前仅把服务端应用和 ServiceHost 发布到 `versions/<version>-<buildId>`；控制中心、依赖、Web UI 和托盘仍部署到稳定安装根目录，独立客户端更新也使用该路径。Setup 启动与控制中心自身启动均读取根目录客户端，Setup 仍在启动前核对活动版本和 build ID。根目录客户端缺失时报错，不回退到其它版本。

架构 §10 的客户端整体版本目录化尚未实现；本次启动修复与现有部署保持一致，不把这一缺口记为已完成。后续迁移需要同时处理客户端依赖、完整安装、独立更新和 build 身份。

## 失败与恢复

- 阶段失败会保留 attempt、journal、日志和恢复材料；事务未提交前按阶段补偿，无法安全补偿时进入 `RecoveryRequired`。
- 提交应用后的登记、清理或客户端启动确认失败不执行普通应用回滚；通过持久 marker 或结果状态提示下一步。
- 同一 attempt 重跑必须匹配原 handoff、版本、build ID、manifest、安装根和数据根；不同载荷即使版本号相同也不能吞掉新的部署。
- ARP 重试不会替换已提交的活动版本；它重新读取提交状态、活动指针和载荷身份后才写登记。

## 阶段2待VM事项

隔离 smoke 不能替代真实证据。VM 需要验证：

- 真实 Inno/UAC 新装、静默新装、重启前后的运行库阻断和同包续跑。
- 真实 SCM `ImagePath`、服务账户、服务启停、PostgreSQL 服务路径、独立数据库、HTTP 健康和监听 PID 归属。
- 真实普通桌面会话中的控制中心和托盘启动，确保客户端没有继承管理员权限。
- 真实 attempt/安装目录 ACL、ARP 注册表写入、登记失败重试、保留数据卸载和修复。
- 旧平铺覆盖、已有版本目录覆盖、中断恢复、回滚，以及安装后状态文件和快捷方式。

阶段3的 RecoveryLauncher、PID 复用防护、稳定专用卸载器和完整故障矩阵不在本阶段交付范围内。
