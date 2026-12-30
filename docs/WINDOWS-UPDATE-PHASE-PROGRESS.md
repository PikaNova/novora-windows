# Novora Windows 更新：阶段进度

基线：`codex/windows-version-directory-foundation`，工作树 `Novora-windows-develop/novora-windows-phase1`；对照 [Windows 更新架构](G:/Documents/Codex/Novora-windows-update-architecture.md) §13。可运行入口和验收证据见[测试报告](WINDOWS-UPDATE-PHASE2-TEST-REPORT.md)。

## 阶段1｜版本目录地基

阶段1代码已保存并可运行：活动指针包含版本与 build ID，目标发布到 `versions/<version>-<buildId>`；旧平铺安装可恢复，ServiceHost 读取活动目录；PostgreSQL 运行时与版本目录分开。两个真实版本目录切换指针、重启服务并回切仍属于 VM 验收证据。

## 阶段2｜完整安装事务

| 计划项 | 当前结果 | 当前待办 |
| --- | --- | --- |
| Inno 暂存到 ProgramData | 完整载荷释放到受保护的 `%ProgramData%\Novora\Updates\attempt-*`，Updater 从显式 attempt 运行 | VM 验证真实 UAC、ACL、重启阻断和离线新装 |
| Updater 显式接管 | `--attempt-dir`、`--install-root`、`--data-root` 与 attempt、版本、build ID、manifest 绑定；Updater manifest 要求管理员权限 | VM 验证 .NET 单文件解包目录和分离令牌访问 |
| 状态机阶段化 | 已保存统一 `init → precheck → confirm → verify-package → write-freeze → db-backup → snapshot-program → deploy-version → staged-self-test → migrate → activate-version → update-service-path → start-services → health-check → commit-application → finalize-metadata → launch-clients → done` plan | VM 注入中断、回滚、恢复和同包重跑 |
| 激活后健康 | 目标版本激活、SCM 路径切换、服务启动和健康检查按顺序执行；新装初始化验证后才提交 | VM 核对真实 SCM ImagePath、服务账户、HTTP/DB/监听归属 |
| 提交后登记 | Host 写 HKLM ARP；失败保存 marker；同构建同载荷且活动指针匹配时只补登记；ARP 命令指向稳定 Updater | VM 验证真实注册表、失败重试和保留数据卸载 |
| 客户端交接 | `launch-clients` 写请求；Setup 启动控制中心和托盘后写回执；`done` 验证成功回执，失败写 marker 并完成已提交事务 | VM 验证普通桌面会话、非提权客户端、窗口和托盘进程 |

## 阶段2状态

**代码候选已完成，本机局部验证已通过；真实 Windows VM 验收待用户执行。** 当前成果是可运行的阶段2候选，不把隔离替身测试写成真实安装通过。

## 已保存的可运行成果

- `Novora.Updater/app.manifest`：管理员执行级别。
- `Novora.Updater/Program.cs`、`UpdateInvocation.cs`、`LocalInstallHandoff.cs`、`InstallRegistration.cs`：阶段化事务、交接绑定、ARP 和客户端终态。
- `launch-setup.ps1`：Setup/Updater 交接以及客户端启动成功/失败后的最终确认。
- `smoke-full-install.ps1`、`smoke-inno-full-upgrade.ps1`、`smoke-install-handoff.ps1`、`smoke-local-install-handoff.ps1`：局部可重跑验证入口。
- 本页、[实现记录](PHASE2-IMPLEMENTATION-RECORD.md)、[一致性审计](PHASE2-CONFORMANCE-AUDIT.md) 和[测试报告](WINDOWS-UPDATE-PHASE2-TEST-REPORT.md)：当前进度、证据和 VM 待办。

## 阶段3｜尚未开始

阶段3保留 RecoveryLauncher、并发锁 PID 复用防护、稳定专用卸载器和架构 §12 全矩阵。先完成阶段2 VM 验收，再进入阶段3。

## 交接

用户生成测试包后，在 VM 依次验证交互/静默新装、旧平铺覆盖、版本目录覆盖、初始化、重启后续跑、回滚、ARP 重试、保留数据卸载和普通桌面客户端启动。测试包不带发行签名，发行验收另行执行。
