# 安装暂存目录清理

完整安装在 Inno 的 `ssPostInstall` 启动交接脚本和暂存 Updater。Inno 等待交接脚本核对进程退出码、版本与 attempt ID；成功后仅删除本次暂存目录。若启动前的摘要校验失败，也只清理本次 Setup 建立的目录。事务失败或回执无效时保留暂存和恢复材料。

启动前脚本校验 attempt 必须是 `%ProgramData%\Novora\Updates` 的直接子目录、名称以 `attempt-` 开头、目录存在，并拒绝 `Updates` 或 attempt 本身为重解析点。清理只针对这一个已校验目录，不跟随到安装目录或其它数据路径。需要隔离清理时仅允许在同一 `Updates` 父目录内改名为受控 `.cleanup-attempt-*`。

Updater/runner 正在暂存目录运行时不自行删除；Inno 只在交接脚本退出后清理。独立的管理员专用 `<attempt>-bundle` 解包缓存也在交接结束后清理，它不是恢复材料。清理失败写 Setup 日志，不回滚已提交应用。
