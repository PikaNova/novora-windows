# Windows 诊断包

## 从控制中心收集

打开 Novora 控制中心的“服务日志”页，选择“收集诊断包”，确认提示后保存 `novora-diagnostics-<时间>.zip`。复现安装、更新、服务启动或崩溃问题后尽快收集，让包内日志和 Windows 事件时间窗口覆盖问题发生时间。

诊断包由当前 Windows 用户在本机生成，不会自动上传。ZIP 根目录的 `collection.json` 列出已收集和跳过的文件；如果某项因权限或文件占用而无法读取，会记录跳过原因。

## 收集内容

- `system.json`：Novora 版本、Windows 版本/Build、架构、时区和安装路径。
- `processes.json`、`services.txt`：Novora Launcher、托盘、服务、Updater、Node 进程摘要，以及 `Novora` / `NovoraPostgreSQL` 服务状态。
- `windows-events/`：近 14 天 Novora 相关服务控制管理器事件、应用崩溃和 .NET Runtime 事件。
- `logs/`：ProgramData Novora 日志、控制中心用户日志、安装状态 JSON、Updater 状态、最近暂存目录中的构建/Updater 回执，以及桌面和临时目录中最近 14 天的 Inno 安装日志。

日志单文件最多取最近 5 MiB，日志正文总量最多 48 MiB，ZIP 最多收录 48 个条目；Windows 事件各最多取 2 MiB。超限或无法读取的项目会在 `collection.json` 中说明。安装状态和日志不存在时也会照常生成诊断包，缺失文件会表现为未收录。

## 隐私

生成前会对常见密码、令牌、Bearer 授权值、连接字符串和 PostgreSQL URI 模式做脱敏。日志正文仍可能含请求或业务错误内容；系统摘要、进程路径及日志也可能包含 Windows 用户名和本机路径。分享前请打开 ZIP 检查内容，并只通过你认可的渠道发送。工具不收集 `.env`、数据库文件或备份。

## 控制中心无法启动时

先把以下目录整体复制出来；不要只挑选单个日志，因为安装接力记录与 updater 状态需要按时间对照：

```text
C:\ProgramData\Novora\logs\
C:\ProgramData\Novora\config\
C:\Program Files\Novora\.novora-staging\
C:\Program Files\Novora\updater\
```

至少保留 `installer-handoff.log`、`inno-setup-*.log`、安装器/初始化/维护日志，以及存在时的 `windows-install-state.json`、`windows-install-recovery.json`、暂存目录 `updater\result.json` 和 `updater\progress.json`。如果整个 `.novora-staging` 或 `updater` 路径都不存在，也请在反馈中写明“目录不存在”；这本身能定位安装器是否进入暂存/Updater 阶段。

将这些材料打包前先检查并遮盖密码、令牌、业务数据和个人信息。默认安装目录变更时，请用实际 `{app}` 路径替换 `C:\Program Files\Novora`。
