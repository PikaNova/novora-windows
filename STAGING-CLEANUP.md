# 安装暂存目录清理

完整安装由 `launch-setup.ps1` 在 Setup 退出后启动暂存目录内的 `NovoraUpdater.exe`。Updater 完成完整安装并退出后，`launch-setup.ps1` 校验 `updater/result.json` 成功，再递归删除本次受控暂存目录；安装失败或结果回执无效时保留暂存和恢复材料，供诊断与重试。

启动前脚本校验暂存目录必须是 `{app}\.novora-staging` 的直接子目录，且目录存在。清理只针对这一个已校验的版本化暂存目录，不跟随到其他安装目录。旧版 Maintenance runner 里的 `.cleanup-*` 隔离清理参数属于历史路径，当前安装流程不调用它。

Updater/runner 正在暂存目录运行时，不得由其进程直接删除自身目录。目录清理由外层 `launch-setup.ps1` 在 Updater 进程退出并确认成功后执行。
