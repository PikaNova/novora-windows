namespace Novora.ControlCenter;

internal sealed class ControlCenterOverviewState
{
    public string CheckedText { get; set; } = "";
    public string VersionText { get; set; } = "";
    public string PortText { get; set; } = "";
    public string LanText { get; set; } = "";
    public string OverallState { get; set; } = "正在检查运行状态…";
    public string Diagnosis { get; set; } = "";
    public string ProcessText { get; set; } = "";
    public string Message { get; set; } = "";
    public bool CanStart { get; set; }
    public bool CanRestart { get; set; }
    public bool CanStop { get; set; }
    public bool CanOpenWeb { get; set; }
}
