# Windows 应用更新

设置页优先读取作者端的 Windows 稳定版推荐，作者端不可达时使用可信 GitHub Releases 中的签名应用包兜底。首次安装、修复及安装/维护链路升级使用完整安装包；受支持的独立组件从组件更新窗口检查和安装。更新包不覆盖学校配置、数据库、日志或备份。

## 完整安装包部署

Inno 先运行只读预检，将完整载荷释放到受保护的 %ProgramData%\Novora\Updates\attempt-*，再同步等待完整安装或修复回执。前置运行库要求重启时，在释放前退出并提示重启后手动重跑。Updater 由已提权的 Inno 交接，使用本次管理员专用 .NET 解包目录；交互进度窗口不再二次提权。安装后控制中心和托盘仍由桌面 Shell 启动。

覆盖安装冻结业务写入、验证 PostgreSQL 保护备份，发布版本目录并静态自检。兼容迁移在激活前完成，随后原地更新 SCM ImagePath 并验证目标服务。禁用或无法启动的服务不会被提交；可临时启动的原停服务验证后恢复停止。新装退出 10 表示程序已部署，须由初始化向导通过健康检查后才能提交和登记。Windows 服务已注册到版本目录时，ServiceHost 用完整包升级或修复，不用组件包原地改写。

ARP 在程序提交后写入。登记失败保留待办，只有本次包、提交记录和活动指针匹配时才直接重试登记；同版本、不同构建照常部署。旧的 Inno 卸载入口暂时保留。发布签名、实测命令及尚未达到的计划要求见 [打包说明](docs/PACKAGING.md) 和 [阶段进度](docs/WINDOWS-UPDATE-PHASE-PROGRESS.md)。

应用包和完整安装包下载地址分别读取作者端签名清单中的 `packageUrl` 与 `setup.url`，支持 Gitee、自有下载站等 HTTPS 地址（允许查询参数，拒绝用户凭据和 URL 片段）。作者端通过 `downloads.packageUrl` / `downloads.setupUrl` 提供的网盘直链始终保留为首选来源；只有签名清单中的可信 GitHub Release 地址才会追加 `updater/trust.json` 中的公共镜像候选。下载前并发测速可用来源，失败时按测速顺序切换，最终仍验证发行签名、实际文件大小和 SHA256。GitHub 仅保留为作者端不可达时的清单查询兜底。更换下载地址后必须重新签名并在作者端导入、发布推荐，不能直接修改已签名清单。

构建时通过 `build-update.ps1 -PackageUrl <应用包HTTPS地址> -SetupFile <安装包文件> -SetupUrl <安装包HTTPS地址>` 写入地址。直接运行打包器时在参数末尾追加 `--package-url <应用包HTTPS地址>`；省略应用包地址时保留原有 GitHub 发布路径默认值。

- 普通 Windows 设置页提供检查、下载、取消下载/检查、离线导入、安装、未完成更新恢复、最近 50 条结果、下载缓存清理及默认关闭的匿名统计开关。只有用户主动开启后才会发送统计。初始化向导不嵌入更新入口。
- 下载/检查/导入均不停止业务服务。下载按字节显示真实进度、实际来源和速度，支持经 Content-Range 验证的续传；安装和未知耗时阶段显示项目与等待时间。
- 独立提权 `updater/NovoraUpdater.exe` 为普通兼容服务端更新提供 application-fast：更新包在服务运行时完成签名、大小、SHA256 和 payload 校验及暂存；预检安装路径、服务归属、空间和文件占用后，仅短停 Novora，确认本安装目录 Node/ServiceHost 已退出，PostgreSQL 保持运行。它快照并逐文件替换受管应用文件（不含 updater、配置、运行时或 PostgreSQL），只执行清单声明的向后兼容迁移，再启动服务验证 `/api/health` 的实际版本。失败恢复旧文件和原服务状态；恢复失败保留 repair-required 快照；成功后的暂存清理失败只记录后台清理，不改变成功结果。
- 现有 `--install` 完整 Maintenance 事务继续保留给 runtime/full setup、repair、recovery、破坏性迁移和需要人工修复的情况，继续执行数据库保护备份和完整恢复流程。带 `updater/components.json` 的独立 Web/API 版本安装会阻断传统 application-fast，应使用组件入口的 Web/API 更新或完整安装包，不能把 legacy server 包直接覆盖到独立组件上。
- 签名清单采用 RSA（至少 2048 位）/SHA256/PKCS#1，公钥来自安装目录内管理员维护的 `updater/trust.json`。信任配置缺失、仓库/作者端地址或公钥无效时禁用检查、下载和离线导入/安装；离线包同样必须验证签名。
- 签名清单可包含 `setup:{url,size,sha256}`。设置页只下载并校验完整安装包，然后在资源管理器中定位，不执行安装程序。应用包不满足 Node、最低应用/更新器版本或数据库兼容要求时禁止安装，可展示完整包入口。
- 生产签名密钥已生成并保存在发行环境的秘密存储（不提交仓库、不进入安装包）；公钥尚未配置到作者端，首个生产签名 Release 也尚未上传。在线通道在完成这两步前保持关闭。

## 更新协议冻结（路线图阶段 2/3）

Windows 更新器、维护宿主、服务宿主和恢复脚本属于独立的 Windows 支持/维护系统；它们负责验证、授权边界、事务编排、服务生命周期与恢复。Novora 主系统只提供 Web/API 业务 payload。阶段 8 的 `web`/`api` 是主系统内部的业务组件，不是维护系统组件；普通业务 payload 不得包含或替换 updater、maintenance、servicehost、PostgreSQL、机器配置或用户数据。

签名 `release-manifest.json` 的 `payloadType` 区分更新对象；旧清单缺少该字段时按 `server` 解释，保持已有发布兼容。桌面维护链的 `client` 与 `full-setup` 边界不变；应用服务端从阶段 8 起明确拆成 `web` 与 `api` 两个可组合组件：

| 类型 | 内容与操作 | 服务影响 |
| --- | --- | --- |
| `client` 客户端 payload | 只含受管的 `NovoraLauncher.exe`、其运行时伴随文件、`tray/` 及客户端调用所需的共享协议库；不含 `updater/`、`NovoraUpdater.exe`、`NovoraMaintenance.exe`、`NovoraServiceHost.exe`、`dist/`、服务端代码、数据库、配置、日志或备份。客户端版号读取 Launcher 文件元数据，与服务端 `active-version.json` 无关。独立更新器替换客户端文件并等待同一用户会话中的新版 Launcher 回报目标版号后才提交成功。 | 控制中心和托盘正常退出；若占用超时则停止更新、不强杀。客户端更新不停止 Novora 服务或 PostgreSQL。 |
| `server` 服务端 payload | 只含 `dist/`、`server-build/`、`node_modules/`、`package.json`、lockfile 与签名清单列出的新增迁移。版本化目录和活动版本指针只影响应用。 | 如 Novora 服务原本运行则为替换/迁移短暂停服并恢复运行；原本停止则成功、失败和重试后仍停止。绝不停止 PostgreSQL。 |
| `web` Web UI payload | 只含 `dist/` 静态前端文件。清单必须声明一个 `requires` 项，限制目标 `api` 的最低/最高兼容版本；不含 Node、API、数据库、配置或维护工具。 | 只替换 Web UI；组合更新前必须先验证目标 API 兼容。 |
| `api` API/服务端 payload | 只含 `server-build/`、生产 `node_modules/`、`package.json`、lockfile 与签名清单列出的新增迁移。清单必须声明一个 `requires` 项，限制目标 `web` 的最低/最高兼容版本。 | 按服务端更新边界停/启 Novora 应用服务；不停止 PostgreSQL。 |
| `full-setup` 完整安装 payload | 完整签名清单中的 `setup:{url,size,sha256}` 指向完整安装器；仅下载并核验供管理员审阅，更新页不静默执行。首次安装、修复安装或运行时/原生依赖变更使用它。 | 由管理员显式运行安装程序；它不属于 client/server 在线应用包。其服务及数据库行为遵循安装器自己的恢复协议。 |

所有 manifest 必须使用稳定三段版号、`win-x64` 和有效 RSA/SHA256 签名，payload 下载后同时核对清单签名、精确字节数和 SHA256。`web`/`api` 的 `requires` 只能互相引用，且每个组件恰好一项；组合计划把两个目标版本代入双方范围后才允许进入维护事务。`minimumUpdater` 是运行更新器必须达到的最低版本；不满足时拒绝安装并要求完整安装包。当前更新器运行协议版本为 `1.1.0`（组件 EXE 的产品版本单独读取）。`databaseMode` 首期只接受 `backward-compatible` 服务端更新；客户端/Web UI 不执行数据库迁移，未知或破坏性模式不得走普通 API updater。`minimumVersion` 仍约束允许的最低源应用版本。

当前独立组件入口已接入控制中心：由 Updater 窗口查询签名组件推荐、下载并验证 artifact，分别进入业务组件或 Windows 组件事务及恢复流程。普通软件更新页仍处理 legacy `server` / `client` 和完整 Setup 下载；Web/API 组件从独立组件窗口操作。发布时还需上传对应容器和原始组件推荐签名，只有打包产物并不会自动启用作者端推荐。

应用更新状态保存在 `updater/state.json`，以原子写入作为本次操作 journal；`updater/progress.json` 同样携带 attemptId，供独立更新窗口显示本次进度。application-fast 阶段为 `preparing -> verified -> stopping (仅原运行服务) -> switching -> migrating (仅清单声明时) -> verifying (仅原运行服务) -> succeeded`；失败进入 `rolling-back`，验证恢复成功后为 `rolled-back`，无法恢复为 `repair-required`；切换前失败为 `failed`。fast journal 保留受管文件快照路径及目标/旧文件清单，恢复流程据此还原旧版并保持原服务运行状态。完整 Maintenance 路径仍使用既有 `backing-up` 和完整程序快照事务。状态保存 attempt、目标与前一版本、服务原始状态、当前阶段、脱敏结果和时间。终态允许重试；`stopping`、`migrating`、`switching`、`verifying`、`rolling-back`、`repair-required` 未恢复前禁止新操作。客户端替换使用同目录临时文件及旧文件备份，只有全文件替换和启动验证成功才提交，journal 恢复时先还原旧客户端。

`NovoraUpdater.exe` 退出码：`0` 成功（完整包的登记可待补）；`1` 操作失败且旧版本/原服务状态已保留或恢复；`2` 恢复未完成，需人工修复；`3` 更新/维护互斥锁繁忙；`10` 新装等待初始化；`64` 参数、信任或 payload 契约无效。Windows UAC 对话框被用户拒绝时系统不会启动更新器（Shell 错误 `1223`），视为取消，不写入服务状态、不替换文件。单独客户端更新启动失败按失败处理；完整安装已提交后仅客户端启动失败时不回滚。

迁移 SQL 在任何数据库连接/服务操作之前逐文件校验：拒绝 psql 元命令、显式事务控制语句，以及 `VACUUM`、并发索引操作、数据库/角色/表空间操作、`ALTER SYSTEM` 等不能在单事务中执行的操作。通过后由 `psql -X --single-transaction -v ON_ERROR_STOP=1` 执行纯 SQL；迁移 ledger 与版本记录处于同一事务。

## 稳定目录

```text
<InstallRoot>/NovoraLauncher.exe          控制中心，完整包升级
<InstallRoot>/NovoraServiceHost.exe       服务宿主，完整包升级
<InstallRoot>/tray/NovoraTray.exe         托盘，完整包升级
<InstallRoot>/runtime/node.exe           Node 24，完整包升级
<InstallRoot>/updater/NovoraUpdater.exe   独立更新程序
<InstallRoot>/updater/trust.json          发行方公钥与仓库（无私钥）
<InstallRoot>/updater/state.json          最新更新状态
<InstallRoot>/updater/history.json        最近 50 条终态
<InstallRoot>/updater/progress.json       当前项目/实际进度
<InstallRoot>/updater/result.json         最近一次失败的脱敏错误
<InstallRoot>/updater/telemetry/<UUID>/   提权更新器的匿名事件重试队列
<InstallRoot>/active-version.json         原子切换的活动版本
<InstallRoot>/versions/2.8.2/             版本应用文件
```

未生成 `active-version.json` 时，服务继续运行根目录中的原应用。切换后从 `versions/<稳定版号>` 启动，托盘与启动器仍使用原固定路径。配置、数据库和备份继续位于 `%ProgramData%/Novora`；下载缓存位于当前用户 `%LocalAppData%/Novora/updates`，匿名统计偏好与普通事件队列位于 `%LocalAppData%/Novora/update-telemetry`。

活动文件示例：`{"version":"2.8.2","directory":"versions/2.8.2"}`。路径必须为 `.` 或对应的 `versions/<version>`，不接受任意路径。

## 发行信任与构建

可信配置格式（公钥示意，不可直接使用）：

```json
{
  "repository": "PikaNova/Novora",
  "authorBaseUrl": "https://update.novorahub.top",
  "publicKeyPem": "-----BEGIN PUBLIC KEY-----\n...\n-----END PUBLIC KEY-----"
}
```

公钥须在首次带更新能力的完整安装包中随附。私钥保存在发行环境的秘密存储，不提交仓库、不放进安装包，也不在命令行传入私钥内容。密钥轮换需先通过完整包部署新信任配置。已有旧版安装器不具备此机制，必须先安装一次带更新程序与新服务宿主的完整包。

完整安装包构建可传入 `build.ps1 -UpdateTrustFile <可信配置路径>`，将该配置随安装器发布；未传入时通道保持关闭。仓库精确限定 `PikaNova/Novora`；作者端只允许 `update.novorahub.top`（兼容 `telemetry.novorahub.top`）、默认 443 端口和根路径，无用户信息、查询或片段。构建保留原始配置的全部字段。

从已完成生产构建的 Windows stage 创建旧版合并 `server` 更新包：

```powershell
powershell -NoProfile -File build-update.ps1 `
  -Stage artifacts/windows/stage -Output artifacts/windows-update/2.8.2 `
  -Repository PikaNova/Novora -MinimumVersion 2.8.1 `
  -NotesFile release-notes.txt -SigningKeyFile C:/release-secrets/windows-update-private.pem
```

stage 的 `package.json` 必须已经是目标版本；目标必须高于最低源版本。输入必须包含 `dist/`、`server-build/`、Windows x64 的生产 `node_modules/`、`package.json` 和 lockfile。不在用户电脑运行 npm 或源码构建。大体积 Node/.NET/PostgreSQL 运行时不进入应用包。

需要完整包入口时，额外成对传入 `-SetupFile <已构建安装包>` 和 `-SetupUrl https://github.com/PikaNova/Novora/releases/download/v<version>/Novora-Setup-<version>.exe`。打包器从实际文件计算大小及 SHA256，并将其与 URL 一起写入签名清单；不提供时保留旧清单兼容性。完整包必须与目标版本一致，发布方负责构建与验收这一对应关系。

输出文件：

- `Novora-App-<version>-win-x64.zip`：应用 payload。
- `release-manifest.json` 与二进制 `release-manifest.sig`：签名元数据。
- `Novora-App-<version>-win-x64.nvu`：离线容器，恰好包含上述清单、签名与名为 `payload.zip` 的应用包。

将前三项作为同一个 GitHub 稳定 Release 的资产，标签固定为 `v<version>`；有 `setup` 时一并发布对应完整包。构建命令不会上传或发布。客户端不接受跨仓库、HTTP、非默认端口或带用户信息/查询/片段的资产地址。GitHub 网络不可用时使用 `.nvu` 导入。

`.github/workflows/windows-app-update.yml` 提供手动构建流水线，指定已有版本标签和最低源版本，经过独立 PostgreSQL 集成和源码全量验证后，复用正式安装包工作流生成同源的完整分发套件，不再只上传 server 包。完整资产和发布步骤见 [PACKAGING.md](docs/PACKAGING.md#完整分发产物)。它不创建或修改 GitHub Release。需配置仓库级或 `windows-release` 环境级 Actions Secret `NOVORA_UPDATE_SIGNING_KEY_PEM`；发行方按自己的审批要求设置环境保护规则。生产公钥从该私钥派生并注入同次完整安装包，打包阶段再次检查匹配。没有 Authenticode 证书不阻断更新包签名。

## 作者端推荐与 GitHub 兜底

首选请求为 `GET https://update.novorahub.top/api/release-manifest?platform=win-x64&channel=stable`，每个来源的检查有 30 秒总时限。成功响应要求 `ok:true`、`source:"author"`、布尔 `available`；有推荐时还要求 `version`、`repository`、`manifestBase64`、`signatureBase64`。清单按 Base64 解码后的原始字节验签，不能重新序列化后验证；外层版本、仓库与签名清单及本机信任配置必须一致。

| 作者端结果                                | 客户端行为                                |
| ----------------------------------------- | ----------------------------------------- |
| `available:false` 或已是当前/更旧版本     | 正常无更新，不访问 GitHub                 |
| DNS/连接失败、请求超时、HTTP 408/429/5xx  | 查询固定仓库的 GitHub latest 正式稳定发布 |
| HTTP 400/401/403/404/409 等其它错误       | 显示失败，不兜底                          |
| 清单/签名/仓库/平台/版本/响应大小校验失败 | 显示失败，不兜底                          |
| 用户取消                                  | 立即结束，不再发起兜底                    |

作者端复验失败使用 `409 RELEASE_VERIFICATION_FAILED`；数据库或服务不可用使用 503。GitHub 兜底仍要求唯一的 `release-manifest.json` 和 `release-manifest.sig`，验证本机公钥签名、`v<version>` 标签及包摘要；失败不会再切换到其它源。设置页展示实际来源。

当作者端不可达时，客户端无法获知作者端刚刚撤回的推荐，GitHub 上仍保留的稳定资产可能被选中。因此紧急撤回需同时处理 GitHub 稳定发布，或恢复作者端让其明确返回无推荐。

## 自愿匿名事件

默认不开启、不开标识、不发送；只有用户在设置页开启后才生成当前 Windows 用户的随机 UUID。跨 UAC 账号时把该 UUID、尝试 UUID 与来源传给提权更新器，更新器不继承管理员账号自身的偏好。此标识不代表学校/设备业务身份；不同 Windows 用户各自独立。

事件仅发送到 `POST https://update.novorahub.top/api/release-manifest?platform=win-x64&resource=events`，字段为 `eventId/installationId/attemptId/stage/currentVersion/targetVersion/errorCode/source`。前三项为 UUID，阶段限于 `check/available/verified/installing/succeeded/failed/rolled-back`；版本为稳定三段版号；错误只用枚举式大写码，不包含异常正文、路径、账号或连接串。`source` 为 `author/github/offline`，旧事件未提供或 null 由作者端按 `unknown` 处理；至少 available/verified 记录实际来源。

先持久化本地事件，每个队列最多 100 条、单文件最多 4 KB；整批上报限时 5 秒，失败保留原 eventId 重试，不影响检查/下载/安装的结果。作者端按 eventId 去重，每安装标识每小时限制 100 条。提权队列按发起用户 UUID 隔离，并在操作结束（包括失败）时尝试发送；下次同一用户明确启用统计并发起维护时重试。关闭统计清除普通用户的标识与待发队列，此后不发送；重新启用会生成新标识，不再继续旧提权队列。卸载是否清除安装目录仍由卸载流程决定。

## 数据库与回退

首期应用更新只接受 `databaseMode=backward-compatible`，运行时要求 Node 24、Windows x64、更新程序版本满足 minimumUpdater。破坏性迁移或运行时不兼容必须使用专门升级流程/完整安装包。

完整安装包与应用更新都发布到不可变的 `versions/<version>-<buildId>` 目录，并通过 `active-version.json` 选择活动版本。预检查比较安装包版本与活动版本，拒绝降级或无效指针；覆盖安装在停止 Novora 前创建并验证数据库保护备份，校验 PostgreSQL 主版本，保存旧活动指针、受管稳定文件和服务原运行状态。新版本完整发布后才原子切换指针；失败时切回旧指针并恢复稳定文件和服务状态。配置、PostgreSQL 数据、日志和备份继续保存在 `%ProgramData%/Novora`，不会因应用版本回退而被数据库备份覆盖。不要手工删除活动指针或使用低版本安装包降级。

完整安装另原子更新 `%ProgramData%/Novora/config/windows-install-state.json`，记录 attempt、阶段、服务原状态、数据库保护与程序快照。Inno 将完整 payload 放到 ProgramData Updates 的 attempt 目录；Updater 校验路径清单的路径安全与文件存在，再部署不可变版本目录、静态自检并激活指针。当前路径清单不含可信签名或逐文件 SHA256，不能作为来源真实性证明。匹配的中断事务先整段回滚再以新计划重做，尚未达到架构要求的逐阶段原地续跑。

### 整目录切换边界

当前实现已完成应用版本目录发布和活动指针切换，但不宣称整个安装根可原子替换。Windows 的文件原子替换不等于非空目录原子替换；SCM 服务宿主、稳定 Node/PostgreSQL 运行时、快捷方式、Inno ARP 元数据和 `DataRoot` 持久数据仍是独立资源，不能与活动指针合并为一次文件系统提交。`DataRoot` 中的 PostgreSQL 数据、配置、凭据、日志和备份必须保持独立并由恢复流程保护。

ServiceHost、Launcher 和托盘可解析活动指针。版本切换与运行健康的实际契约见本文「完整安装包部署」；分阶段验收状态见 [阶段进度](docs/WINDOWS-UPDATE-PHASE-PROGRESS.md)。

发布方仅将**本次需要执行、与所有允许源版本兼容的新增迁移**放入 stage 的 `update-migrations/*.sql`，不要复制历史迁移全集。文件名为数字前缀加下划线字母数字，例如 `0011_add_index.sql`。它们被打入 payload 的 `migrations/`，顺序登记在签名清单。

更新程序通过 `psql -X --single-transaction -v ON_ERROR_STOP=1` 执行清单指定 SQL，使用 `public.novora_windows_updates` 记录成功版本，避免中断重试重复执行。迁移文件须是事务内 SQL，不能包含 `BEGIN/COMMIT/ROLLBACK`、psql 元命令或需要事务外执行的 DDL。跨版本兼容性仍须由发布测试验证，签名不能证明 SQL 与旧业务代码兼容。

完整安装的 staged deploy smoke：`pwsh -NoProfile -File smoke-staged-deploy.ps1`。验证整份 manifest 预检、已有文件替换、缺失文件拒绝与路径穿越拒绝，不访问真实安装目录或服务。

备份名为 `novora-before-update-*.dump`，先写 `.partial`，pg_dump 成功且 pg_restore --list 通过才提交。保护备份与恢复前保护备份一样不参与普通保留数量清理。需要足够备份空间；首期固定最低检查为应用盘 5 GB、备份盘 1 GB，不能保证所有大型数据库空间足够，实际写入失败将中止更新。

Updater 内的在线应用更新、完整安装和应用恢复通过 Novora.MaintenanceCore 协调器共用 `Global\Novora.DatabaseMaintenance` 排他锁及 `ProgramData\Novora\config\maintenance-transaction.json` 原子 journal；完整安装、application-fast、完整应用更新和恢复仍使用各自操作步骤。备份和旧 Maintenance 路径仍使用原有互斥锁入口。应用/客户端恢复入口在恢复前校验未完成 journal 的 PlanId，协调器拿到共享锁后会再次核对，拒绝接管完整安装、卸载、修复或另一类更新留下的事务。完整在线更新提交后的暂存清理改为尽力处理；清理失败记录在 `updater/cleanup-pending.json`，不再把已提交更新误报为回滚。两种应用更新都会用限时 `psql` 查询实际角色、端口和 `DataRoot\postgres-data`，避免误连到本机另一套 PostgreSQL；application-fast 不创建数据库保护备份、不停止 PostgreSQL。只有完整 Maintenance 事务创建 `novora-before-update-*.dump` 保护备份。

新版启动或健康失败时恢复上一应用指向，再启动验证；数据库保持兼容迁移后的状态，不自动用备份覆盖可能已产生的新数据。旧版也无法恢复时显示 `repair-required`，保留应用、状态与保护备份。

## 中断状态

`state.json` 字段为 `phase/targetVersion/previous:{version,directory}/detail/time`，新记录可附 `attemptId/source`，旧记录仍可恢复。

| phase                                    | 处理                                                            |
| ---------------------------------------- | --------------------------------------------------------------- |
| preparing、backing-up                    | 尚未切换；中断后旧版继续运行，可重试                            |
| stopping、migrating、switching           | 服务宿主拒绝自行启动；在设置中恢复                              |
| verifying、rolling-back、repair-required | 更新结果未确认，需要恢复；运行中的 updater 持有锁时不能重复执行 |
| succeeded、failed、rolled-back           | 终态，记录结果后允许下一次操作                                  |

服务端恢复入口切回上次更新前的应用版本并验证健康，不恢复数据库。客户端 journal 独立保存在 `updater/client-state.json`；控制中心不可用时，可由管理员从提升终端直接运行 `updater/NovoraUpdater.exe --recover-client` 恢复旧客户端文件。客户端恢复只读 `updater/client-backup-*` 并替换客户端文件，不连接数据库或操作 Windows 服务。 客户端引擎已持久化成功、失败或已回滚终态时，恢复入口幂等结束，协调器可安全提交自己的 journal。 若当前尝试的底层更新已成功提交而维护 journal 尚未落终态，补偿会保留可恢复状态；对应恢复入口确认同一事务后对齐 journal，不会把已提交程序误判为回滚。控制中心关闭不会杀掉更新程序；再次进入设置可观察仍在运行的更新程序。

## 验证与剩余验收

```powershell
dotnet run --project Novora.Update.Tests -c Release
pwsh -NoProfile -File smoke-updates.ps1 -InstallRoot artifacts/windows-2.8.1/stage
```

核心测试覆盖作者端原始清单字节验签、无推荐不兜底、网络/超时/408/429/5xx 兜底、409及坏清单不兜底、取消、GitHub 错签名/标签不匹配、完整包下载与篡改、匿名开关/JSON/队列上限/失败重试/时限、UAC身份传递，以及签名篡改、错误密钥、降级、跨仓库、不兼容安装、ZIP 越界、配置覆盖、损坏包、备份失败、健康失败回退/重试、迁移失败、回退失败、掉电恢复和活动目录边界。真实签名打包（含 setup 元数据）→离线导入→隔离安装链同样覆盖。密钥仅为测试临时生成，打包检查后删除测试私钥。

数据库 smoke 使用临时数据目录与随机空闲端口，运行真实 initdb/pg_dump/pg_restore/psql，验证保护备份、迁移幂等、失败事务回滚与 ledger；不接触已安装数据库或 Windows 服务。

仍需在可回滚的目标 Windows 虚拟机验收：真实 SCM 版本切换、提权取消、更新中断/断电、跨账号观察、低磁盘空间、下载续传/GitHub 限流、完整安装包从活动版本升级及回退，以及首个生产公钥签名 Release 的在线下载。隔离安装 smoke 仅模拟 SCM 和 HTTP，不替代目标机器验收。未完成这些验收前不能标记生产更新通道已上线。
