# Novora Windows 打包流程

本文是 Windows 安装包、应用更新包和签名资产的完整操作手册。安装器、服务、托盘、控制中心、更新器与维护宿主都在本仓库；Web/API 业务源码不复制进来，构建时从独立的 Novora 源码 checkout 读取。

## 1. 准备环境

| 依赖 | 版本/说明 |
| --- | --- |
| Windows | x64，Windows 10 及以上 |
| PowerShell | 5.1 或 PowerShell 7 |
| Node.js | 24（构建机需要；安装后的学校电脑不需要） |
| .NET SDK | 10 |
| Inno Setup | 6（提供 `ISCC.exe`） |
| 网络 | 首次构建下载 Node.js、PostgreSQL 与 VC++ 运行库压缩包 |

还需要一份 Novora 主项目源码 checkout：

- 本地：`G:/Documents/Codex/Novora-Develop/Novora-development/novora-main-latest`
- 或任意 `PikaNova/Novora`、`PikaNova/Novora-future` 的 release/tag checkout

该 checkout 必须包含 `package.json` 与 `package-lock.json`；`dist/`、`server-build/` 由构建过程生成。

## 2. 一次完整打包

在 Windows 仓库根目录执行：

```powershell
./build.ps1 -SourceRoot <Novora 源码目录>
```

也可以设置环境变量代替参数：

```powershell
$env:NOVORA_SOURCE_ROOT = 'G:/Documents/Codex/Novora-Develop/Novora-development/novora-main-latest'
./build.ps1
```

常用可选参数：

| 参数 | 作用 |
| --- | --- |
| `-OutputRoot <目录>` | 构建输出根目录，默认 `artifacts/windows` |
| `-NodeVersion` | 打包的 Node.js 版本，默认 `24.18.0` |
| `-PostgresVersion` | 打包的 PostgreSQL 版本，默认 `16.10` |
| `-UpdateTrustFile <trust.json>` | 注入更新公钥信任配置；不传则更新通道保持关闭 |

`build.ps1` 依次完成：

1. 从 `-SourceRoot` 读取 `package.json` 版本，校验 `major.minor.patch`。
2. 在该源码目录执行 `npm ci`、`npm run build`、`npm run serve:build`。
3. 创建 `artifacts/windows/stage`，复制 `dist/`、`server-build/`、`package.json`、`package-lock.json`，并安装生产依赖。
4. 发布 `Novora.ServiceHost`、`Novora.Tray`、`Novora.ControlCenter`（输出名 `NovoraLauncher.exe`）、`Novora.Updater`、`Novora.Maintenance`。
5. 下载并解压固定版本的 Node.js、PostgreSQL 运行库与 VC++ Redistributable。
6. 复制安装/初始化/备份/恢复/维修脚本与图标。
7. 把版本号写入暂存 `operation-progress.ps1` 的两个标记（产品版本、PostgreSQL 版本），并保持 UTF-8 BOM；标记数量不为 1 会直接失败。
8. 生成 `build-info.json` 与 `payload-files.json`。
9. 调用 Inno Setup：`Novora.iss /DPayloadDir=<stage> /DInstallerOutputDir=<out>/installer /DAppVersion=<version>`。

## 3. 产物位置

```text
artifacts/windows/
  stage/                          # 完整安装器 payload
    build-info.json               # 版本、commit、构建时间、Node/PG 版本
    payload-files.json            # 受管文件清单
    active-version.json           # 有则参与版本指针校验
    dist/ server-build/ node_modules/
    NovoraServiceHost.exe  NovoraLauncher.exe  tray/  updater/
    runtime/node.exe  postgres/  vc_redist.x64.exe
  installer/
    Novora-Setup-<version>.exe    # 学校电脑上的完整安装包
  node-v*-win-x64.zip             # 下载缓存，可复用
  postgresql-*-windows-x64-binaries.zip
  vc_redist.x64.exe
```

`artifacts/` 已被 Git 忽略，不得提交安装包或运行库。

## 4. 更新公钥与信任配置

更新通道的公钥位于安装目录 `updater/trust.json`，格式：

```json
{
  "repository": "PikaNova/Novora",
  "authorBaseUrl": "https://update.pikachu2026.space",
  "publicKeyPem": "-----BEGIN PUBLIC KEY-----\n...\n-----END PUBLIC KEY-----"
}
```

- 构建时通过 `-UpdateTrustFile <路径>` 传入；`build.ps1` 校验 `repository` 必须为 `PikaNova/Novora`，`authorBaseUrl` 只允许 `https://update.pikachu2026.space/`（兼容 `telemetry.pikachu2026.space`）。
- 未传入时安装包不带信任配置，检查/下载/离线导入保持关闭。
- 私钥只保存在 GitHub `windows-release` 环境的 `NOVORA_UPDATE_SIGNING_KEY_PEM` secret；不要写入仓库或安装包。
- 公钥轮换必须先通过完整安装包部署新的 `trust.json`，旧安装器不认识新密钥。

本机历史暂存副本（2.8.2）可用于核对字段，但 2.8.5 的权威公钥以该版本安装包内的 `updater/trust.json` 为准。

## 5. 构建签名应用更新包

先用上一步生成 `stage`，再执行：

```powershell
powershell -NoProfile -File build-update.ps1 `
  -Stage artifacts/windows/stage `
  -Output artifacts/windows-update/<version> `
  -Repository PikaNova/Novora `
  -MinimumVersion <最低兼容源版本> `
  -NotesFile <发行说明.md> `
  -SigningKeyFile <私钥.pem>
```

可选参数：

- `-PackageUrl <HTTPS 应用包地址>`
- `-SetupFile <安装包文件> -SetupUrl <HTTPS 安装包地址>`

输出：

- `Novora-App-<version>-win-x64.zip`
- `release-manifest.json`、`release-manifest.sig`
- `Novora-App-<version>-win-x64.nvu`（离线导入容器）

打包器会计算实际大小与 SHA-256 并写入签名清单；构建命令不上传、不创建 Release。

## 6. GitHub 工作流

| 工作流 | 用途 | 所需配置 |
| --- | --- | --- |
| `.github/workflows/build-test-installer.yml` | 手动构建测试安装包，产物保留 14 天 | `NOVORA_SOURCE_TOKEN`（对 `PikaNova/Novora-future` 有 Contents: Read 的 PAT） |
| `.github/workflows/windows-app-update.yml` | 手动构建签名应用更新资产 | `windows-release` 环境中的 `NOVORA_UPDATE_SIGNING_KEY_PEM` |

两个工作流都会单独 checkout Novora 源码，再调用本仓库的脚本；不会把主项目源码提交进 Windows 仓库。

## 7. 验证

```powershell
dotnet run --project Novora.ControlCenter.Tests -c Release
dotnet run --project Novora.Update.Tests -c Release
pwsh -NoProfile -File smoke-full-install.ps1
pwsh -NoProfile -File smoke-staged-deploy.ps1
pwsh -NoProfile -File smoke-install-progress.ps1 -InstallRoot artifacts/windows/stage
pwsh -NoProfile -File smoke-backups.ps1 -InstallRoot artifacts/windows/stage
pwsh -NoProfile -File smoke-updates.ps1 -InstallRoot artifacts/windows/stage
```

隔离 smoke 会模拟 SCM/HTTP，并使用临时 PostgreSQL 集群；它们不能替代干净 Windows 虚拟机上的真实安装、UAC、服务与卸载验收。

## 8. 常见失败

| 现象 | 原因与处理 |
| --- | --- |
| `Pass -SourceRoot or set NOVORA_SOURCE_ROOT` | 未指定 Novora 源码目录 |
| `SourceRoot is not a Novora source checkout` | 目录缺少 `package.json` |
| `package.json version must be major.minor.patch` | 源码版本号不符合稳定三段式 |
| `Inno Setup 6 compiler ISCC.exe was not found` | 只暂存了 payload；安装 Inno Setup 6 后重跑 |
| 标签与版本不一致（更新工作流） | `release_tag` 必须是 `v<package.json version>` |
| PowerShell 中文乱码/解析失败 | 脚本必须保留 UTF-8 BOM；不要用无 BOM 工具重写 |
| 长路径导致删除/移动失败 | 使用 PowerShell 7 或启用 Windows 长路径支持 |

## 9. 清理与回滚

- 构建缓存与暂存目录可整体删除；源码与 Git 历史不受影响。
- 旧暂存规则见 [STAGING-CLEANUP.md](../STAGING-CLEANUP.md)。
- 发布失败时保留 `updater/state.json`、`updater/result.json` 与保护备份，按 [UPDATES.md](../UPDATES.md) 的中断状态表恢复。