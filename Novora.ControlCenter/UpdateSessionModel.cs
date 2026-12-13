namespace Novora.ControlCenter;

internal sealed class UpdateSessionModel
{
    public string CurrentVersion { get; set; } = "正在读取…";
    public string Channel { get; set; } = "正在读取";
    public string ChannelStatus { get; set; } = "";
    public string TrustHint { get; set; } = "需由发布方将可信公钥配置到客户端。请使用带信任配置的完整安装包升级，然后重新打开控制中心。";
    public bool TrustHintVisible { get; set; } = true;
    public string ResultTitle { get; set; } = "尚未检查更新";
    public string ResultHint { get; set; } = "点击“检查更新”获取稳定版推荐。检查和下载期间，业务服务继续运行。";
    public string ReleaseNotes { get; set; } = "";
    public bool ReleaseNotesVisible { get; set; }
    public string InstallReadinessHint { get; set; } = "";
    public bool ProgressVisible { get; set; }
    public bool ProgressIndeterminate { get; set; }
    public double ProgressValue { get; set; }
    public string ProgressText { get; set; } = "";
    public bool CanCheck { get; set; }
    public bool CanDownload { get; set; }
    public bool DownloadVisible { get; set; }
    public bool CanInstall { get; set; }
    public bool InstallVisible { get; set; }
    public bool CanLater { get; set; }
    public bool LaterVisible { get; set; }
    public bool CanSetup { get; set; }
    public bool SetupVisible { get; set; }
    public bool CanImport { get; set; }
    public bool HistoryVisible { get; set; }
    public UpdateSessionController.HistoryEntry[] History { get; set; } = [];
    public string HistoryNotice { get; set; } = "暂无更新记录。";
    public bool HistoryNoticeVisible { get; set; } = true;
    public bool TelemetryOptIn { get; set; }
    public string TelemetryStatus { get; set; } = "";
}
