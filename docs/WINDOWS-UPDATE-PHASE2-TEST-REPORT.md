# Windows 更新阶段2：测试报告

日期：2026-12-30
工作树：`codex/windows-version-directory-foundation` / `novora-windows-phase1`
结论：**阶段2代码候选通过本机验证；VM 实测尚未执行。**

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

以上检查均为局部构建或隔离 smoke，没有生成完整 Windows 安装包，也没有触发 GitHub Actions。

## 本次实现覆盖

- `Novora.Updater/app.manifest` 要求管理员权限。
- ARP 由 Host 写入 HKLM，卸载命令指向 `updater\NovoraUpdater.exe`，显式携带安装根、数据根、桌面路径和启动路径；`unins000.exe` 不再是 ARP 正确性的依赖。
- 完整安装阶段固定为 `init`、`precheck`、`confirm`、`verify-package`、`write-freeze`、`db-backup`、`snapshot-program`、`deploy-version`、`staged-self-test`、`migrate`、`activate-version`、`update-service-path`、`start-services`、`health-check`、`commit-application`、`finalize-metadata`、`launch-clients`、`done`。
- Setup/Updater 使用确认文件、包验证文件、客户端请求、客户端回执和成功/失败 marker 完成跨进程交接。
- 客户端启动失败在应用提交后不触发应用回滚；最终确认器收口 journal 并写 `client-launch-failed` 结果，用户可从开始菜单重试启动客户端。

## VM 验收清单

用户生成测试包后，在干净 Windows VM 至少执行：

1. 交互式新装、静默新装、运行库要求重启、重启后继续；核对 attempt ACL、Updater 提权、安装根、数据根和版本指针。
2. 新装初始化；核对真实服务 `ImagePath`、服务账户、PostgreSQL 服务、独立数据库、目标版本 HTTP 健康和监听 PID 归属。
3. 旧平铺覆盖、已有版本目录覆盖；核对旧版本保留、活动指针、服务重启、快捷方式和普通桌面客户端权限。
4. 注入部署、健康、备份、服务启动、ARP 登记和客户端启动失败；核对未提交时回滚、已提交时 marker、同包重试和 journal 终态。
5. 真实保留数据卸载、修复、中断后重跑；核对配置、数据库、日志和版本目录的保留/删除边界。

## 未执行项和限制

- 未打完整 Windows 安装包；用户要求由自己在 GitHub 生成测试包。
- 未触发 GitHub Actions。
- 未在宿主机或 VM 执行真实安装、SCM 写入、PostgreSQL 服务安装、UAC/ACL、ARP 注册表、非提权客户端和断电恢复验收。
- 测试包签名策略和发行 Authenticode 仍需发行环境单独验证。

阶段2交付的是可运行代码候选和本机证据；VM 验收完成前不把阶段2标记为真实环境最终通过。
