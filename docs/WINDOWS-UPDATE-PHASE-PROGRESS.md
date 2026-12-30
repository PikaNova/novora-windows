# Novora Windows 更新：阶段进度

基线：`codex/windows-version-directory-foundation`，工作树 `Novora-windows-develop/novora-windows-phase1`；对照 [Windows 更新架构](G:/Documents/Codex/Novora-windows-update-architecture.md) §13。可运行入口和验收证据见[测试报告](WINDOWS-UPDATE-PHASE2-TEST-REPORT.md)。

## 阶段 1｜版本目录地基

源码和隔离测试已落地：活动指针包含版本与 build ID，目标发布到 `versions/<version>-<buildId>`；旧平铺安装可恢复，ServiceHost 读取活动目录。PostgreSQL 运行时与版本目录分开，现有安装升级保留其受管 PG 注册与数据，不借程序切换迁移数据库。目标 Windows VM 上用两个真实版本目录切换指针、重启服务并回切的验收待执行。

## 阶段 2｜完整安装候选

| §13 要求 | 当前结果 | 待验收或差异 |
| --- | --- | --- |
| Inno 暂存到 ProgramData | 预检和运行库阻断在释放前；受保护 attempt 中释放程序载荷，Inno 校验交接文件并同步等待结果 | 暂保留由 Inno 写入的卸载入口和兼容快捷方式；真实提权 ACL、同开机周期重启阻断、离线新装均待 VM |
| Updater 显式接管 | `--attempt-dir`、`--install-root`、`--data-root`；维护锁、结果关联、管理员专用 .NET 解包目录 | 正式发行仍需验证可信 Setup、强制验签和实际运行时路径；发布签名绑定产品与载荷，机器路径和 attempt 由本地交接绑定 |
| §3 阶段化 | 预检、写冻结、保护备份、快照、版本部署、自检、`MIGRATE`、激活、原地改 SCM、启动、健康、提交、登记分阶段；原 attempt 可按持久证据续跑 | 无法证明阶段安全时先回滚，不盲目重放进行中的程序副作用。只开放无迁移和受限的兼容迁移；不支持破坏性迁移或降级例外 |
| 激活后健康 | 新装在初始化向导证明目标 HTTP 版本、独立数据库与监听归属前，不提交、不写 ARP。覆盖中的禁用或不可启动服务阻断；原停且可启动场景验证后恢复停止 | GitHub 测试包上的首次配置、SCM 和真实端口归属留待 VM |
| ARP 在程序提交后执行 | 登记失败不回滚应用；重跑同一个在用构建/载荷仅补登记。同版本换构建或载荷不能吞部署 | VM 实测注册表失败重试和卸载；稳定卸载入口属于阶段 3 |

## 阶段 3｜尚未开始

阶段 3 按原计划保留开机恢复入口、PID 复用防护、稳定卸载器和 §12 全矩阵。先验证测试包上的阶段 2，再进入阶段 3。

## 交接

- 仓库代码、阶段记录和可重跑的隔离 smoke 已保存。旧 `Novora-Setup-2.8.5.exe` 对应较早源码，不用于本轮验收。
- 用户将包含本轮改动的 Windows 分支同步到 GitHub 后，自行运行 [Build Windows test installer](https://github.com/PikaNova/novora-windows/actions/workflows/build-test-installer.yml)。测试包未签发行密钥，仅用于隔离 VM；运行方式见[打包说明](PACKAGING.md#github-测试包)。
- 真实安装和发行验收见[测试报告](WINDOWS-UPDATE-PHASE2-TEST-REPORT.md)；同一 attempt 的受控重试见[实现记录](PHASE2-IMPLEMENTATION-RECORD.md)。
