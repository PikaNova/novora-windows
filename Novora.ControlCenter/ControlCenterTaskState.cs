namespace Novora.ControlCenter;

internal sealed class ControlCenterTaskState
{
    public bool Active { get; private set; }
    public string Item { get; private set; } = "";
    public string Detail { get; private set; } = "";
    public double? Progress { get; private set; }
    public int? TimeoutSeconds { get; private set; }

    public static double? Fraction(OperationProgress progress) => progress.Total is > 0
        ? Math.Clamp((double)progress.Current / progress.Total.Value, 0, 1) : null;

    public void Begin(string item, string detail, int? timeoutSeconds = null)
    {
        Active = true;
        Update(item, detail, timeoutSeconds);
    }

    public void Update(string item, string detail, int? timeoutSeconds = null, double? progress = null)
    {
        if (!Active) return;
        Item = item;
        Detail = detail;
        TimeoutSeconds = timeoutSeconds;
        Progress = progress is { } value ? Math.Clamp(value, 0, 1) : null;
    }

    public void End() => Active = false;
}
