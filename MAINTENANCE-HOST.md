# Maintenance 宿主迁移记录

截至 2026-12-19，WPF `NovoraMaintenance.exe` 已从源码、完整安装包和构建链移除。完整安装、在线更新、修复和卸载均由 `NovoraUpdater.exe` 调度各自计划；共享互斥、journal 和失败补偿由 `Novora.MaintenanceCore` 提供。完整安装成功后的暂存目录由 `launch-setup.ps1` 在 Updater 退出后清理。

原宿主曾提供 WPF 进度界面、runner 等待/重试/超时和进程树终止。迁移后的 Updater 计划按各自脚本返回值记录事务状态；暂存清理将目录隔离后由后台 runner 删除，后台进程自行取得共享维护锁。旧宿主专属 smoke 脚本已移除。

尚未完成候选 Inno 编译和目标 Windows VM 的新装、覆盖、修复、卸载及中断恢复验收；在这些验收完成前，不把新打包链标记为实机验证通过。
