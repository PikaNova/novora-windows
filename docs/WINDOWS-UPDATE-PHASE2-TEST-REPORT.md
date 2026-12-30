# Novora Windows 阶段 2：验证报告

**候选：** `codex/windows-version-directory-foundation` 工作树；审计截至 2026-12-30。  
**结论：** 已修复独立审核发现的三个安装阻断或回退缺陷，候选可进入 GitHub 测试包与隔离 VM 验收。下列结果区分本机验证和真实安装；[阶段进度](WINDOWS-UPDATE-PHASE-PROGRESS.md)记录仍存在的架构差异。

## 已验证

| 检查 | 结果与范围 |
| --- | --- |
| Updater Release 局部编译 | 通过。编译 WPF、维护协调器和更新核心；不发布完整负载 |
| 强制验签构建 | `RequireFullInstallSignature=true` 局部编译，运行该 DLL 的清单入口，确认拒绝无签名 fixture；未使用发行私钥或生成正式安装包 |
| `Novora.Update.Tests` | 通过。含载荷验签、版本恢复、ARP 构建身份绑定，以及初始化提交两侧中断、匹配同一 attempt 和状态区分 |
| `smoke-staged-deploy.ps1` | 通过。验证版本发布/激活、复用、损坏载荷拒绝；分段部署保留 PostgreSQL 旧运行时和精确 SCM 路径，组合旧入口保持兼容 |
| `smoke-inno-full-upgrade.ps1` | 通过。内含完整安装和恢复 smoke；覆盖分段提交、目标健康、错监听者、停服状态恢复、回滚、失败回执及已提交不补偿。SCM、PG、进程和健康使用隔离替身 |
| `smoke-install-handoff.ps1`、`smoke-local-install-handoff.ps1` | 通过。覆盖静默完整安装、首次部署回执 10、根据历史事务判断新装重试、客户端分流，以及路径、绑定和 ACL 规则。子进程/桌面启动用替身；真实 WPF 末态关闭为上一候选证据 |
| `smoke-fresh-initialization.ps1` | 通过。用一次性目录和 SCM/HTTP/SQL 替身验证向导释放锁、原 attempt 提交、失败重试、保留新启动服务。finalizer 进程替身调用实际 PowerShell 提交；不宣称已写入真实 HKLM |
| `smoke-install-database-migration.ps1` | 通过。用隔离 PostgreSQL 16.10 跨实际部署、自检、migration runner 和激活验证 no-op 与兼容 SQL；事务失败回退 DDL 和 ledger，验证备份可恢复。测试实例已停止 |
| `smoke-repair-install.ps1` | 通过。覆盖静默调用参数、同构建修复活动 ServiceHost、保留旧平铺目标、未初始化时只修文件，以及失败恢复文件和 SCM 路径 |
| `smoke-prepare-attempt-acl.ps1` | 通过 ACL 策略与原生句柄测试，拒绝外部联接和已有目录复用。本机是中完整性进程，管理员所有权迁移及全链 ACL 以隔离 VM 的 `-Live` 为准 |
| `Novora.ServiceHost/verify-servicehost.ps1` | 通过。覆盖过渡健康授权存在及 worker 关闭后失效 |
| Inno Setup 6.7.3 | `Novora.iss` 用 0.0.0 占位载荷、`/O-` 编译通过，无包输出；不同管理员凭据下的 per-user 快捷方式仍需 VM 验证 |

## 独立审核及处置

- 同一故障链有两处集成断点：自检输出 `targetVersionRoot`，迁移却读旧字段；迁移后写 `database-migrated`，激活却只接受自检完成。已统一并用同一 attempt 跨实际脚本验证，缺迁移证据的激活会被拒绝。
- 新装在初始化前中断时，不能按安装目录有无启动器推断是覆盖；回滚后也不能把遗留状态当成未知目录。Setup 读取同根、同版本事务，Updater 再核对原构建和载荷，尝试续跑或先完成回滚。已有数据或不匹配的历史记录不由此清空。
- 移除分段部署中的旧 PostgreSQL 运行时迁移和 SCM 改写；失败不会留下指向新 PostgreSQL 二进制的服务路径。
- 新装预检先于落盘，阻断信息写 Setup 日志；干净数据根及仅遗留空暂存/已知诊断的重试通过 smoke，不放行不明暂存树。启动前摘要校验失败只清理本次 Setup 创建的暂存和解包目录；事务实际失败则保留恢复资料。
- 实测发现 WPF 的只读版本与进度绑定会令进程退出；已改成单向绑定并实测关闭。STA、参数一次解析以及窗口关闭结束进程一并修正。
- 防止 ARP 重试漏掉同版本的不同载荷；安装登记键使用与 Updater 一致的 GUID/注册表视图。已提交的应用不因登记或清理失败回滚。
- 移除不可靠的 RunOnce 长命令和二次提权。运行库要求重启时不开始事务；完整包的单文件 .NET 解包目录与载荷隔离，由管理员侧交接。在线组件格式和更新入口仍沿用原约定。
- 已迁移识别到的旧数据根 ACL 格式：移除普通令牌也能使用的根写权限，保留既有子目录授权；不复用来历不明的暂存目录。
- 复现了 PowerShell 7 构建器与 Windows PowerShell 5.1 部署脚本对 `package.json`、`package-lock.json` 的不同本地化排序。统一为序号排序后，对同一 fixture 运行构建身份逻辑及部署脚本，双方均生成 `e45850fb337c`。

## 阶段 2 未闭环的真实验收项

隔离替身 smoke 不替代以下 VM 证据：真实 Inno/UAC 新装；真实 SCM `ImagePath`；真实 `LocalService`/`NetworkService` 服务账户；真实 PostgreSQL 服务路径和独立数据库；真实客户端非提权启动；真实 .NET 单文件解包路径；真实 ARP 注册表写入、失败重试和卸载；分离令牌下的完整 ACL；旧平铺覆盖、版本目录覆盖、中断恢复和回滚。

当前候选还存在两个架构契约差异：`InstallRegistration` 写入的 ARP 卸载字符串仍依赖 Inno `unins000.exe`，以及完整安装 Host plan 没有逐字建立独立的 `CONFIRM`、`VERIFY_PACKAGE`、`LAUNCH_CLIENTS`、`DONE` 阶段。详见[阶段 2架构一致性审计](PHASE2-CONFORMANCE-AUDIT.md)。

## 下一轮验收

1. 在干净 VM 实测交互与静默新装、运行库返回需重启、同一开机周期重跑仍被阻断、重启后继续、初始化后 HTTP/DB/SCM 正常。用分离令牌同账户核对目录 ACL、实际 .NET 原生库加载路径和客户端非提权启动。
2. 从旧平铺和版本目录各覆盖一次，核对原始与新 ImagePath、监听 PID、活动版本、PostgreSQL 服务及关键数据；注入备份/健康/登记失败，实测回滚、同包补登记、同号新包部署。
3. 验证保留数据卸载、修复和中断前后的一致性。真实崩溃/断电恢复和架构 §12 的设备矩阵由阶段 3 承接；VM 拿到测试包前不能据此判通过。
4. 发行环境单独验证签名包拒绝无签或错误载荷，并确认 Setup Authenticode 发布者。测试工作流的无发行签名包只能验证安装行为。

`/api/health` 仍可能触发应用自身 DDL。兼容安装器 SQL 不覆盖该行为；破坏性迁移和降级例外当前拒绝。稳定卸载器、自动启动恢复、完整 VM 故障矩阵，以及 §9 发行签名与本机动态字段的分工差异，见[阶段进度](WINDOWS-UPDATE-PHASE-PROGRESS.md)。

## 复跑入口

在 Windows 候选工作树：

```powershell
dotnet build Novora.Updater/Novora.Updater.csproj -c Release --no-restore
dotnet build Novora.Updater/Novora.Updater.csproj -c Release --no-restore -p:RequireFullInstallSignature=true
dotnet run --project Novora.Update.Tests/Novora.Update.Tests.csproj -c Release
powershell -NoProfile -ExecutionPolicy Bypass -File .\smoke-staged-deploy.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\smoke-inno-full-upgrade.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\smoke-install-handoff.ps1 -InteractiveUpdater .\Novora.Updater\bin\Release\net10.0-windows\NovoraUpdater.exe
powershell -NoProfile -ExecutionPolicy Bypass -File .\smoke-repair-install.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\smoke-fresh-initialization.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\smoke-install-database-migration.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\smoke-local-install-handoff.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\smoke-prepare-attempt-acl.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\Novora.ServiceHost\verify-servicehost.ps1
```

本轮未运行完整打包、未触发 GitHub Actions，也未在宿主机执行真正的安装、SCM 写入或数据库安装验收。请从[打包说明](PACKAGING.md#github-测试包)进入 GitHub 测试包流程。


