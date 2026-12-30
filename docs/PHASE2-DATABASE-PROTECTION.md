# 阶段 2：完整包数据库迁移与保护验证

完整安装包总是声明数据库动作。普通包是 `databaseMigration: { "mode": "none", "scripts": [] }`：不执行 Windows 安装器 SQL，不跳过现有数据库的保护备份。含 SQL 的完整包只用于**已有 Novora 独立数据库的覆盖安装**；首次安装和未初始化安装需用无迁移包。发行签名覆盖原始清单字节，其中包括迁移模式、顺序和 SQL 文件 SHA-256。

## 如何准备兼容迁移包

在准备发行包时，通过 `build.ps1 -DatabaseMigrationDirectory <已评审 SQL 目录>` 显式纳入迁移。不从主应用的 `migrations/` 批量导入。文件名为 `NNNN_小写标识.sql`（标识必须使用 ASCII 字母、数字、下划线），一个包可含 1–16 个文件，以文件名序号排序。单个文件至多 8 KiB、1–16 条 SQL，使用无 BOM UTF-8，可有整行注释。仅支持给 `public` 下的业务表添加**可空、无默认值**的列；不接受事务指令、psql 元命令、数据改写、列重命名、类型变更或破坏性 DDL。

Novora 2.8.5 的公告自动关闭字段是可评审的兼容例子。原仓库 `0015_exam_announcement_auto_close.sql` 自带 `BEGIN/COMMIT`，用于 Windows 包时应改成以下单句，因为事务由安装器持有：

```sql
ALTER TABLE public.exam_announcements ADD COLUMN IF NOT EXISTS auto_close_seconds integer;
```

支持 `IF NOT EXISTS` 不是忽略异常：已存在列仍必须与声明类型、可空性以及无默认值属性一致。迁移 ID 已存在却换了 SQL 字节时，安装失败；需要新建 ID 重新发布。

## 安装阶段与证据

1. **VERIFY_PACKAGE**：Updater 验证既有签名策略、文件集合和摘要，再验证迁移声明及窄 SQL 语法。缺失声明或不兼容包在接管安装根前拒绝；无库场景由父级预检传入 `allowDatabaseMigration: false` 提前拒绝，迁移脚本也会再检查一次。签名不依赖任何额外密钥。
2. **DB_BACKUP**：冻结 Novora 业务写入，保留原 PostgreSQL。备份使用唯一的 `novora-before-install-<attemptId>-*.dump`，先写临时文件，再校验 TOC 并将完整归档渲染至 `NUL`，最后保存 `.dump` 与 `.dump.db-meta.json`。证据包括 PG 版本、大小、SHA-256、attemptId、校验等级，以及 `exam_data`、`exam_records`、`exam_announcements`、`app_users`、`app_roles`、`device_instances` 的精确行数；缺表记为 `null`。备份前后行数不一致时中止。完整归档读取能校验压缩数据块，不等于在部署现场实际恢复。
3. **MIGRATE**：静态自检后，父级在维护锁下调用 `migrate-install-database.ps1 -InstallRoot … -DataRoot … -StagingRoot … -TargetVersion … -LockAlreadyHeld`，传 `NOVORA_ATTEMPT_ID`、`NOVORA_FULL_INSTALL_BUILD_ID` 和 `NOVORA_FULL_INSTALL_MANIFEST_SHA256`。脚本绑定目标、保护备份和暂存 SQL；兼容迁移还检查实际数据库身份、其他会话及保护备份行数。使用单个 `psql --single-transaction` 同时落 DDL 和 `novora_installer.schema_migrations`，检查迁移前后的关键行数。SQL 失败时不允许激活。客户端中断导致提交结果未知时，以数据库 ledger 为准：同 ID、同摘要且列定义匹配，可复跑而不重复改表。
4. **ACTIVATE_VERSION**：迁移报告写入 `config\windows-install-database-migration.json` 后，父级才标记 `database-migrated`。报告包括尝试 ID、构建、清单摘要、SQL ID 与摘要、保护证据、迁移后关键表行数及最终状态。普通程序回滚既不恢复备份，也不移除兼容变更；不兼容模式当前禁止执行。

需要独立验证一个归档的身份时，可调用 `validate-backup.ps1 -BackupFile … -InstallRoot … -DataRoot … -ProtectionEvidence`。该模式核对证据格式和对应归档的大小、摘要，不连接数据库。

## 主应用 schema 的边界

审核基线为 `novora-main-latest` 的 `release/2.8.5-publish`。应用的 `api/_schemaMigration.ts` 管理 `auth: 4`、`exams: 14` 的 `app_schema_versions` 和日志。Windows ledger 记录安装包 SQL 的 ID 与实际提交，不代写应用版本。主应用的 `api/system.ts` 在 `/api/health` 先执行 `ensureTableOnce()` 和 `ensureAuthTables()`；历史 SQL 包含显式事务、回滚脚本，应用初始化还会扩展 `exam_data.updated_at` 类型、写初始记录及运行投影。**因此 Windows 清单的 `none` 不等于应用启动时没有写入，健康探针也不是纯只读。** 有破坏性 schema、需初始化绑定的 SQL，或要证明整个应用升级不会在健康期做不兼容变更时，需另行发布受支持的应用 schema 契约，并在隔离机器验证旧应用恢复前的数据库语义；不要用这个 SQL 子集绕过它。

## 实测

在 Windows PowerShell 5.1 下，以打包缓存里的 PostgreSQL 16.10 二进制创建随机端口、一次性数据目录，SCM 用替身。复跑：

```powershell
$pg = (Resolve-Path 'artifacts/windows/postgres-extract/pgsql/bin').Path
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\smoke-install-database-migration.ps1 -PostgresBin $pg
```

通过：声明 no-op、无库与不兼容拒绝、SQL 摘要及事务逃逸语句拒绝、业务服务运行时拒绝、双脚本失败时 DDL 与 ledger 同时回退、成功重放、同 ID 换 SQL 拒绝、应用回滚不回灌、关键表行数变化拒绝。迁移前真实归档恢复到同一临时集群的独立数据库后，公告表和考试主数据行数与证据一致；等长度归档字节改动导致证据校验失败。既有 smoke-backups.ps1 回归也通过：普通备份、保留策略、受控恢复、损坏归档回退、拒绝 5432 和 .partial 清理。局部 C# 清单验证覆盖缺失声明、无库拒绝、未声明 SQL、摘要、窄语法和签名绑定（一次性测试密钥）。没有使用宿主数据库或真实 SCM。

**留待发行/VM**：真正签名的 Setup 接管前拒绝试验、提权覆盖安装真实 SCM 路径、SQL 失败后的旧服务健康、真实学校库容量下的备份时限，以及未实现的不兼容迁移恢复专项验收。没有构建完整包或触发 GitHub。
