# Novora Windows 更新：阶段进度

基线：`codex/windows-version-directory-foundation`，工作树 `Novora-windows-develop/novora-windows-phase1`；对照 [Windows 更新架构](G:/Documents/Codex/Novora-windows-update-architecture.md) §13。可运行入口和验收证据见[测试报告](WINDOWS-UPDATE-PHASE2-TEST-REPORT.md)。

## 2027-01-02 当前状态

既有候选的 VM 验收已由用户确认通过，正常进入新版。下文按日期保留的“待验”不代表当前结论。本轮已补齐完整安装窗口退出／同事务重连，以及 Inno 两小时总等待与独立后台收尾；新增路径和定向检查见[最新验收记录](WINDOWS-UPDATE-PHASE3-ACCEPTANCE-REPORT.md#当前结论)。最新本地包为 `2.8.5-local-shortcut-fix-20270102/Novora-Setup-2.8.5.exe`，634,044,665 bytes（604.67 MiB），buildId `885294ceb231`；更新公钥沿用原配置。Windows 修复提交 `8284ddd` 改用系统语言无关的 `install-progress-<attemptId>.lnk`，对应 Actions run `53271534488` 已完整成功（检查、构建、载荷校验及产物上传）；本地完整包另行构建并校验通过。不重跑旧 VM 矩阵，仅增量确认关闭／重连及最终回执。历史版本与保护备份的自动清理策略仍单列，不在本轮引入数据删除。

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

## 阶段2历史状态（2026-12-31，非当前验收结论）

**2026-12-31 用户反馈的两处安装阻断均已本地复现并修复；修正版完整包仍待 VM 复测。** 阶段2尚未取得真实完整安装通过证据。

### 2026-12-31：完整安装器的两处阻断

- 首次实测在“启动安装”阶段报交接记录与实际参数不匹配：`launch-setup.ps1` 漏写 `confirmationSource`。已补齐交互式 `setup-install-action` / 静默 `silent-policy`，实际脚本生成记录 → C# 校验器回归通过，严格校验保持原样。
- 第二次 VM 实测在预检后失败：`confirm` 生成 `updater/confirmation.json`，紧接着 `verify-package` 重新校验完整载荷，把该事务输出误判为清单外文件。现精确允许确认、包验证、客户端请求/失败/验证这五种固定运行时记录；任意其它清单外文件、载荷摘要不匹配和重解析点仍被拒绝。
- 回归先在原实现复现了与 VM 相同的 `confirmation.json` 错误；修复后 `Novora.Update.Tests` 通过，覆盖逐次添加五种记录后的再校验，以及未知 updater 文件和载荷篡改拒绝。
- 实际脚本进度缺少 `attemptId`，窗口因而忽略该进度；现仅在完整安装已提供环境绑定时补入标识，原有无 attempt 调用仍可用。生产脚本 → UI 读取器回归还发现并修复了未知总量 `total:null` 的读取异常；Windows PowerShell 5.1 smoke 通过。
- 安装窗口详情改为可滚动；实际 WPF 离屏渲染已检查，失败原因、回滚说明和日志路径可通过滚动完整查看，未启动真实安装进程。
- 上轮产物目录：`artifacts/windows/windows-2ec2e87-runtime-records-fix-20261231`。保留前次交接字段修复，重新发布 Updater、更新进度脚本和对应载荷校验值；沿用应用 `267ef991b55b-dirty` 和已有运行库，原有两份安装包保留。

- 用户继续报告“暂停回执与实际退出状态不一致”和“活动版本缺少启动程序”。本地回归分别复现：`awaiting-client-launch` 的进程退出10、结果却写成功0；控制中心/Setup 启动端查找版本目录，但客户端实际部署在根目录。
- 本轮统一两种暂停状态的 `ok=false / exitCode=10`；Setup 校验结果与进程退出码并读取最终确认回执；控制中心与 Setup 使用稳定根目录客户端，仍核对活动 build。架构 §10 的客户端整体版本目录化仍是缺口，未以兼容修复替代该验收。
- 最新完整包：`artifacts/windows/windows-2ec2e87-client-start-fix-20261231/installer/Novora-Setup-2.8.5.exe`；Updater、控制中心和启动脚本更新，保留前三轮修复和既有 Web/应用/运行库。两项错误先复现后通过定向回归，完整载荷验证与 Inno 编译通过。
- 当前 VM 可能仍保留旧载荷绑定的暂停事务。先读取 `maintenance-transaction.json`、`windows-install-state.json` 和活动指针，确认是否已提交，再选择旧事务收口或新包安装；不同 manifest 不能直接接管旧 checkpoint，不删除 journal/attempt 绕过。
- 控制中心长任务反馈已补强：进入 Windows 初始化页时，系统检查脚本通过 stderr 流式报告当前阶段（服务、防火墙、初始化记录、备份计划、活动版本、运行文件），界面显示当前步骤、已等待时间和 45 秒上限；服务启停、设置应用、备份/恢复、诊断导出和版本信息读取复用同一长任务提示层，避免长时间无反馈像卡死。

## 已保存的可运行成果

- `Novora.Updater/app.manifest`：管理员执行级别。
- `Novora.Updater/Program.cs`、`UpdateInvocation.cs`、`LocalInstallHandoff.cs`、`InstallRegistration.cs`：阶段化事务、交接绑定、ARP 和客户端终态。
- `launch-setup.ps1`：Setup/Updater 交接以及客户端启动成功/失败后的最终确认。
- `smoke-full-install.ps1`、`smoke-inno-full-upgrade.ps1`、`smoke-install-handoff.ps1`、`smoke-local-install-handoff.ps1`：局部可重跑验证入口。
- 本页、[实现记录](PHASE2-IMPLEMENTATION-RECORD.md)、[一致性审计](PHASE2-CONFORMANCE-AUDIT.md) 和[测试报告](WINDOWS-UPDATE-PHASE2-TEST-REPORT.md)：当前进度、证据和 VM 待办。

## 阶段3｜实现、本地检查与 Actions 候选包完成，VM 验收待执行

2027-01-01 重新核对原始计划后，阶段 3 调整为：可信崩溃恢复、并发身份完善、**统一卸载事务，完成保留数据／完整删除及失败恢复**、Actions 候选包与 VM 验收。

- Core 在执行首个阶段前写入真实事务绑定的锁与恢复标记；具备恢复入口的计划先注册按事务命名的开机任务。任务登记失败不继续执行阶段。
- Recovery 验证受保护路径和事务证据，再启动原宿主；保留原确认方式，不强制改为 silent。等待用户初始化和客户端交接时不在 SYSTEM 会话启动桌面程序；自动恢复失败后停止自动重试。
- 卸载以外部执行副本和 journal 承载，由同一个 Coordinator 持锁完成所有阶段；失败按原选择续跑，不在启动器中追加无事务的递归删除。
- 新 Inno 包不生成卸载器；ARP 交给稳定卸载入口。仍有恢复/登记待办时保留 attempt 与 bundle。
- 稳定 Recovery/Uninstall 工具进入完整 payload（新包不再另附升级 archive），但不混入版本化应用 buildId 集合；生成端与部署消费端分类已通过 fixture 对照。
- test Action 保留公开／future 选择；正式 candidate 固定公开源码。两个 Action 使用具名参数，签名密钥缺失不阻塞 unsigned candidate。
- 本期继续拒绝降级，原始计划已明确同步此决策。

本轮恢复定向 19 项、卸载契约 21 项、现有更新测试 353 项通过；统一卸载链路覆盖真实文件占用及原事务续跑，SCM／任务／ARP 等仍使用隔离适配器。SYSTEM 补登记保留原用户路径，无法核验时留待原用户会话；后台补登记仍未完成时停止自动重试。最后半写 request 修复仅重跑了受影响场景。

当前证据与完整待验矩阵见[阶段3验收报告](WINDOWS-UPDATE-PHASE3-ACCEPTANCE-REPORT.md)。编译与隔离 fixture 不能代替真实安装、重启、SCM/ARP/UAC 或完整卸载验收。用户此前反馈的主流程通过仍保留为既有证据。

### 2027-01-01 方案核对后的补齐

补登记中断恢复空窗已修复：登记未完成时不撤销恢复入口，最终成功后才清理。架构 §10 的完整桌面目录化已实现，并连通完整安装、传统 client 包、Windows 组件包、应用单独更新及恢复；保留根 `NovoraLauncher.exe` 稳定入口，兼容旧快捷方式。恢复 38 项、客户端布局 11 项、现有更新 353 项、控制中心 31 项、卸载 21 项及四个相关 PowerShell smoke 通过。Actions 增加这些定向门禁；真实 Windows VM 的 17 项矩阵仍待验。

## 交接与发布依赖

上一候选源码 `1e30b69` 已推送 main；[正式候选 Actions](https://github.com/PikaNova/novora-windows/actions/runs/53138257089) 使用公开 `PikaNova/Novora@d516bbb`（2.8.5），构建成功，buildId `1d4af206172a`。[unsigned candidate](https://github.com/PikaNova/novora-windows/actions/runs/53138257089/artifacts/18400534197) 已上传；在线更新信任材料已配置，完整载荷签名与 Authenticode 未执行。VM 发布验收独立记录。完整包须由 GitHub Actions 构建，然后在目标 Windows VM 验证 §12 及两种卸载、中断恢复、自定义路径。当前执行通道非提升管理员，未操作本机真实服务、数据库或安装实例。

## 2027-01-01 完整包体积修复

新包统一由 Inno 释放一份完整 stage，新装、覆盖升级、修复及静默路径不再分别使用 ZIP 与散文件；旧 ZIP attempt 消费保留兼容。修复了旧升级 [Files] 未独立释放交接脚本/清单却提前执行交接的缺口。新增按真实 [Files] 规则准备目录并执行真实 pre-worker 交接代码的六路径 fixture；系统权限写入使用隔离适配器，不启动真实 worker。

两个 Actions 分别上传仅含 EXE 的安装 artifact 与构建诊断 artifact；报告统计 EXE/stage 字节数、六类载荷和最大文件。[新 Actions 53144596938](https://github.com/PikaNova/novora-windows/actions/runs/53144596938) 已成功，源码 `cc20722`。同一公开应用源码下，新 EXE 635,031,814 bytes，对比旧包 1,410,784,971 bytes 减少 **54.99%**，达到至少减少 40% 的目标。安装 artifact 635,031,972 bytes（仅 EXE），diagnostics 562,430 bytes；新 buildId `fcec90f9d483`。签名状态仍为 unsigned candidate，覆盖升级等 VM 待验状态见阶段 3 验收记录。
