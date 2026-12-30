# Windows 更新阶段 2：架构一致性审计

审计日期：2026-12-30  
对照基线：[Windows 更新架构](G:/Documents/Codex/Novora-windows-update-architecture.md) §3、§11、§13  
工作树：`codex/windows-version-directory-foundation` / `novora-windows-phase1`

## 结论

阶段 2的核心事务行为已经落地，并通过本机隔离测试；按架构原文逐项检查，当前结论是 **PARTIAL：阶段 2开发候选完成，尚不能宣称“全部按计划完成”或通过最终验收**。

未闭合项分为三类：

1. 架构阶段名和实际 plan id 不完全一致，语义覆盖完整但没有逐字形成 `INIT → PRECHECK → CONFIRM → VERIFY_PACKAGE → … → LAUNCH_CLIENTS → DONE` 的统一阶段序列。
2. ARP 已由 Host 写入，但登记仍依赖 Inno 生成的 `unins000.exe`；稳定卸载器在原计划中属于阶段 3，因此这里存在阶段边界和架构文字的冲突，需要在进入最终验收前明确取舍。
3. 真实 Windows VM、真实 SCM、真实 PostgreSQL 服务、真实 UAC/ACL、真实客户端非提权启动和真实 ARP 注册表写入仍未验证。

## §13 逐项核对

| 架构要求 | 结论 | 当前证据与差异 |
| --- | --- | --- |
| Inno 只把完整载荷释放到 `%ProgramData%\\Novora\\Updates\\attempt-*` | PASS（行为） | `Novora.iss` 的完整载荷目标是 `GetAttemptRoot`；Updater 接收并验证 attempt。Inno 仍生成卸载程序，且快捷方式由 Setup 创建引用，属于下方卸载契约差异。 |
| Updater 显式接收 `--attempt-dir`、`--install-root`、`--data-root`，从 attempt 运行 | PASS | `UpdateInvocation`、本机交接记录、attempt ACL、payload 清单和构建身份均已绑定；局部测试覆盖路径越界、身份不匹配和错误清单。 |
| 现有完整安装 plan 拆成 §3 细粒度阶段 | PARTIAL | 已有 `validate-attempt`、`preflight`、`write-freeze`、`db-backup`、`snapshot-program`、`deploy-version`、`staged-self-test`、`migrate`、`activate-version`、`update-service-path`、`start-services`、`health-check`、`commit-application`、`finalize-metadata`。`CONFIRM`、独立 `VERIFY_PACKAGE`、统一 `LAUNCH_CLIENTS`、`DONE` 没有按架构名称形成完整公共序列；新装还包含 `base-install`、`create-shortcuts`、`await-initialization`。 |
| `HEALTH_CHECK` 在激活目标版本并启动服务后执行 | PASS（核心行为） | 覆盖安装按激活 → 改 SCM → 启动 → 健康 → 提交执行；新装由初始化向导验证目标版本、独立数据库和监听归属，写入 `initialization-verified` 后才由原 attempt finalizer 提交。真实服务和端口证据仍需 VM。 |
| `FINALIZE_METADATA` 由 Host 写 ARP，Inno 只等待结果 | PARTIAL | Host 已写 HKLM ARP，失败写持久 marker，并支持同构建、同清单重试；但 `InstallRegistration` 仍要求安装目录存在 `unins000.exe`，ARP `UninstallString` 仍指向该文件。稳定卸载器在架构 §13 阶段 3。 |

## 其它计划约束

- **幂等与恢复：PARTIAL（有意的安全实现）**。已完成阶段会重新核验证据；无法证明副作用安全完成时先回滚再重做，而不是无条件直接跳过。这样保护了安装一致性，但与 §3 逐阶段“完成后直接跳过”的字面描述不同。
- **数据库迁移：PARTIAL**。当前支持无迁移和受限兼容迁移，SQL 与 ledger 在同一事务中执行，备份、行数和恢复证据已覆盖；破坏性迁移、降级例外和自动 `pg_restore` 回灌仍拒绝执行。
- **签名：实现具备发行策略门槛，测试包不等同发行验收**。`RequireFullInstallSignature=true` 时无签名、错误签名和载荷篡改会被拒绝；用户要求的 GitHub 测试包不带发行私钥，不能据此证明正式发行签名已验收。
- **阶段进度：开发完成候选，真实验收未完成**。本机 smoke 不能替代真实 VM 的 UAC、SCM ImagePath、服务账户、数据库服务、ACL、.NET 单文件解包目录、客户端权限和 ARP 注册表验证。

## 本轮实测

以下检查于 2026-12-30 通过，均为局部构建或隔离 smoke，没有生成完整 Windows 安装包：

- `dotnet run --project Novora.Update.Tests/Novora.Update.Tests.csproj -c Release --no-restore`
- `smoke-inno-full-upgrade.ps1`
- `smoke-install-handoff.ps1`

此前已通过并保留在[阶段 2测试报告](WINDOWS-UPDATE-PHASE2-TEST-REPORT.md)中的 staged deploy、fresh initialization、database migration、local handoff、repair 和 attempt ACL 检查继续有效。

## 阶段 2完成条件

在用户准备 VM 实测前，仍需先做出一个明确的计划决策：

1. 若严格执行架构 §13第 5项，需要把 ARP 卸载入口改成稳定的 Host/卸载入口，并同步覆盖卸载回归；这会提前实现原计划阶段 3的稳定卸载器。
2. 若保持阶段边界，则应把“Host 写 ARP、过渡期仍依赖 Inno `unins000.exe`”写成阶段 2的明确过渡契约，并把逐字阶段名差异记录为实现选择。
3. 无论采用哪种契约，VM 实测仍是阶段 2最终验收条件；在 VM 前，禁止将阶段进度标记为“全部完成”。

当前建议：保持现有代码候选和用户“不代打完整包”的约束，先由项目决策确定卸载契约，再生成测试包进入 VM；不要用一次通过的隔离 smoke 替代上述决策和真实验收。
