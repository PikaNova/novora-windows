# Maintenance 宿主迁移记录

WPF `NovoraMaintenance.exe` 已从源码、完整安装包和构建链移除。完整安装、在线更新、修复和卸载由 `NovoraUpdater.exe` 调度各自计划；共享互斥、journal 和失败补偿由 `Novora.MaintenanceCore` 提供。完整安装的进度窗口只负责显示状态和启动提权 worker；Inno 等待回执，成功后清理暂存。

完整安装分开记录服务路径、启动、健康、程序提交和 ARP 登记。匹配的中断事务先恢复旧状态再重做；提交后的登记失败只补登记。开机自动恢复、稳定卸载器和真机矩阵在 [阶段进度](docs/WINDOWS-UPDATE-PHASE-PROGRESS.md) 跟踪。
