using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Novora.Updater;

public enum UpdateChannel
{
    Stable,
    Beta
}

public sealed record UpdateChannelOption(UpdateChannel Value, string Label);

public enum ComponentUpdateMethod
{
    Smart,
    Full,
    Incremental
}

public sealed record ComponentUpdateMethodOption(ComponentUpdateMethod Value, string Label);

public sealed class ComponentVersionSummary
{
    public ComponentVersionSummary(string id, string label, string? currentVersion)
    {
        Id = id;
        Label = label;
        CurrentVersion = currentVersion;
    }

    public string Id { get; }
    public string Label { get; }
    public string? CurrentVersion { get; }
}

public sealed class ComponentUpdateRowModel : INotifyPropertyChanged
{
    private string? currentVersion;
    private string status;
    private string? targetVersion;
    private string notes;
    private ComponentUpdateMethod method;

    public ComponentUpdateRowModel(
        string id,
        string label,
        string? currentVersion,
        string? targetVersion,
        string status,
        string notes,
        ComponentUpdateMethod method = ComponentUpdateMethod.Smart,
        IEnumerable<ComponentUpdateMethod>? availableMethods = null)
    {
        Id = id;
        Label = label;
        this.currentVersion = currentVersion;
        this.targetVersion = targetVersion;
        this.status = status;
        this.notes = notes;
        var methods = (availableMethods ?? [ComponentUpdateMethod.Smart, ComponentUpdateMethod.Full]).Distinct();
        AvailableMethods = new ObservableCollection<ComponentUpdateMethodOption>(methods.Select(ToOption));
        this.method = AvailableMethods.Any(option => option.Value == method)
            ? method
            : AvailableMethods.FirstOrDefault()?.Value ?? ComponentUpdateMethod.Smart;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; }
    public string Label { get; }
    public string? CurrentVersion
    {
        get => currentVersion;
        set => SetField(ref currentVersion, value);
    }
    public string? TargetVersion
    {
        get => targetVersion;
        set => SetField(ref targetVersion, value);
    }
    public string Notes
    {
        get => notes;
        set => SetField(ref notes, value);
    }
    public ObservableCollection<ComponentUpdateMethodOption> AvailableMethods { get; }

    public string Status
    {
        get => status;
        set => SetField(ref status, value);
    }

    public ComponentUpdateMethod Method
    {
        get => method;
        set => SetField(ref method, value);
    }

    private static ComponentUpdateMethodOption ToOption(ComponentUpdateMethod method) => method switch
    {
        ComponentUpdateMethod.Smart => new(method, "智能选择"),
        ComponentUpdateMethod.Full => new(method, "全量部署"),
        ComponentUpdateMethod.Incremental => new(method, "增量部署"),
        _ => throw new ArgumentOutOfRangeException(nameof(method))
    };

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

public sealed class ComponentUpdateWindowState
{
    public string Stage { get; init; } = "等待开始";
    public string StageDetail { get; init; } = "等待更新事务提供部署阶段。";
    public double ProgressPercent { get; init; }
    public bool IsIndeterminate { get; init; } = true;
    public string? RecoveryResult { get; init; }
}

public sealed class ComponentUpdateWindowModel : INotifyPropertyChanged
{
    public OperationProgressDetails Details { get; } = new();
    private UpdateChannel channel;
    private ComponentUpdateRowModel? selectedComponent;
    private ComponentUpdateWindowState state = new();

    public ComponentUpdateWindowModel(
        string? controlCenterVersion,
        string? webVersion,
        string? apiVersion,
        string? nodeRuntimeVersion,
        IEnumerable<ComponentUpdateRowModel> components,
        UpdateChannel channel = UpdateChannel.Stable,
        IReadOnlyDictionary<string, string?>? managementVersions = null)
    {
        this.channel = channel;
        Versions = new ObservableCollection<ComponentVersionSummary>
        {
            new("control-center", "Windows 控制中心", controlCenterVersion),
            new("web", "Web", webVersion),
            new("api", "API / Novora 服务端", apiVersion),
            new("launcher", "Launcher", managementVersions?.GetValueOrDefault("launcher")),
            new("service-host", "ServiceHost", managementVersions?.GetValueOrDefault("service-host")),
            new("updater", "Updater", managementVersions?.GetValueOrDefault("updater")),
            new("node-runtime", "Node.js runtime", nodeRuntimeVersion)
        };
        Channels = new ObservableCollection<UpdateChannelOption>
        {
            new(UpdateChannel.Stable, "正式版"),
            new(UpdateChannel.Beta, "测试版")
        };
        Components = new ObservableCollection<ComponentUpdateRowModel>(components);
        SelectedComponent = Components.FirstOrDefault();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<ComponentVersionSummary> Versions { get; }
    public ObservableCollection<UpdateChannelOption> Channels { get; }
    public ObservableCollection<ComponentUpdateRowModel> Components { get; }

    public UpdateChannel Channel
    {
        get => channel;
        set => SetField(ref channel, value);
    }

    public ComponentUpdateRowModel? SelectedComponent
    {
        get => selectedComponent;
        set => SetField(ref selectedComponent, value);
    }

    public ComponentUpdateWindowState State
    {
        get => state;
        private set => SetField(ref state, value);
    }

    public void SetState(ComponentUpdateWindowState value) => State = value ?? throw new ArgumentNullException(nameof(value));

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

public sealed class UpdateChannelChangedEventArgs(UpdateChannel channel) : EventArgs
{
    public UpdateChannel Channel { get; } = channel;
}

public sealed class ComponentUpdateMethodChangedEventArgs(string componentId, ComponentUpdateMethod method) : EventArgs
{
    public string ComponentId { get; } = componentId;
    public ComponentUpdateMethod Method { get; } = method;
}
