using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

namespace Novora.Updater;

public partial class ComponentUpdateWindow : Window
{
    private bool isReady;
    private bool closeRaised;

    public ComponentUpdateWindow(ComponentUpdateWindowModel model)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        InitializeComponent();
        DataContext = Model;
        Loaded += (_, _) => isReady = true;
    }

    public ComponentUpdateWindowModel Model { get; }

    public event EventHandler<UpdateChannelChangedEventArgs>? ChannelChanged;
    public event EventHandler<ComponentUpdateMethodChangedEventArgs>? MethodChanged;
    public event EventHandler? InstallRequested;
    public event EventHandler? LaterRequested;
    public event EventHandler? CloseRequested;

    public void SetState(ComponentUpdateWindowState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (Dispatcher.CheckAccess())
        {
            Model.SetState(state);
            return;
        }

        Dispatcher.InvokeAsync(() => Model.SetState(state));
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!closeRaised)
        {
            closeRaised = true;
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }
        base.OnClosing(e);
    }

    private void Channel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!isReady || ChannelSelector.SelectedValue is not UpdateChannel channel) return;
        Model.Channel = channel;
        ChannelChanged?.Invoke(this, new UpdateChannelChangedEventArgs(channel));
    }

    private void Method_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!isReady || sender is not ComboBox { DataContext: ComponentUpdateRowModel component, SelectedValue: ComponentUpdateMethod method }) return;
        component.Method = method;
        Model.SelectedComponent = component;
        MethodChanged?.Invoke(this, new ComponentUpdateMethodChangedEventArgs(component.Id, method));
    }

    private void Component_Select_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ComponentUpdateRowModel component })
            Model.SelectedComponent = component;
    }

    private void Install_Click(object sender, RoutedEventArgs e) => InstallRequested?.Invoke(this, EventArgs.Empty);

    private void Later_Click(object sender, RoutedEventArgs e)
    {
        LaterRequested?.Invoke(this, EventArgs.Empty);
        Close();
    }
}
