namespace Novora.ControlCenter;

internal sealed class ControlCenterBackupState
{
    public BackupFile[] Files { get; set; } = Array.Empty<BackupFile>();
    public string Selected { get; set; } = "";
    public string Result { get; set; } = "";
    public bool CanValidate { get; set; }
    public bool CanRestore { get; set; }
    public bool CanDelete { get; set; }
}
