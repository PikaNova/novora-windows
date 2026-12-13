namespace Novora.ControlCenter;

public sealed class ControlCenterLogState
{
    public string Source { get; set; } = "service";
    public string Level { get; set; } = "all";
    public string Search { get; set; } = "";
    public bool Paused { get; set; }
    public bool AutoScroll { get; set; } = true;
    public string Hits { get; set; } = "";
    public string Notice { get; set; } = "";
}
