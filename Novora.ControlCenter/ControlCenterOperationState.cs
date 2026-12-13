namespace Novora.ControlCenter;

internal sealed class ControlCenterOperationState
{
    public bool Busy { get; set; }
    public string Item { get; set; } = "";
    public string Detail { get; set; } = "";
    public double Progress { get; set; }
    public bool Indeterminate { get; set; }
    public bool Failed { get; set; }
    public string Message { get; set; } = "";
}
