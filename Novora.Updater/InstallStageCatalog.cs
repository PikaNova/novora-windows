namespace Novora.Updater;

public sealed record InstallStepView(string Id, string Label, string StateText);
public static class InstallStageCatalog
{
    public static FullInstallStage Group(string id) => id switch
    {
        "write-freeze" => FullInstallStage.StopWrites,
        "db-backup" or "snapshot-program" => FullInstallStage.ProtectData,
        "deploy-version" or "staged-self-test" => FullInstallStage.ReplaceProgram,
        "migrate" or "activate-version" or "base-install" or "create-shortcuts" or "update-service-path" => FullInstallStage.RestoreDataAndServices,
        "start-services" or "health-check" or "await-initialization" => FullInstallStage.VerifyAndStart,
        "commit-application" or "finalize-metadata" or "launch-clients" or "done" => FullInstallStage.CommitAndLaunch,
        _ => FullInstallStage.PrepareAndClose
    };
    public static string Label(string id) => id switch
    {
        "init" => "检查安装目录", "precheck" => "安装前检查", "confirm" => "确认安装权限",
        "verify-package" => "验证安装包完整性", "write-freeze" => "停止写入与旧版进程",
        "db-backup" => "保护数据库", "snapshot-program" => "创建程序快照",
        "deploy-version" => "部署新版文件", "staged-self-test" => "新版离线自检",
        "migrate" => "执行数据库迁移", "activate-version" => "激活新版程序",
        "base-install" => "登记运行环境", "create-shortcuts" => "创建快捷方式",
        "update-service-path" => "更新服务路径", "start-services" => "恢复服务",
        "health-check" => "验证应用与数据库", "await-initialization" => "等待首次初始化",
        "commit-application" => "提交应用", "finalize-metadata" => "登记安装信息",
        "launch-clients" => "交接控制中心与托盘启动", "done" => "确认安装结果", _ => id
    };
}
