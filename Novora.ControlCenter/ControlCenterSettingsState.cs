namespace Novora.ControlCenter;

public sealed class ControlCenterSettingsState
{
    public string InspectionSummary { get; set; } = "开始检查 Windows 环境";
    public string InspectionCount { get; set; } = "0 / 4";
    public string ApplyResult { get; set; } = "";
    public int? Port { get; set; }
    public int? Retention { get; set; }
    public bool? ServiceAutoStart { get; set; }
    public bool? DatabaseAutoStart { get; set; }
    public bool? ServiceAutoRestart { get; set; }
    public bool? LanAccess { get; set; }
    public bool? TrayStartup { get; set; }
    public bool? DesktopShortcut { get; set; }
    public bool? StartMenuShortcut { get; set; }
    public bool? DailyBackup { get; set; }

    public bool HasCompleteOptions =>
        ServiceAutoStart.HasValue && DatabaseAutoStart.HasValue && ServiceAutoRestart.HasValue &&
        LanAccess.HasValue && TrayStartup.HasValue && DesktopShortcut.HasValue &&
        StartMenuShortcut.HasValue && DailyBackup.HasValue;

    public void Reset()
    {
        Port = null;
        Retention = null;
        ServiceAutoStart = DatabaseAutoStart = ServiceAutoRestart = LanAccess = null;
        TrayStartup = DesktopShortcut = StartMenuShortcut = DailyBackup = null;
    }
}
