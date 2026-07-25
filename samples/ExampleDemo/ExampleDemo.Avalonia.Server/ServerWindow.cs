using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace ExampleDemo.Avalonia.Server;

public sealed class ServerWindow : Window
{
    private readonly DemoServerHost _host = new();
    private readonly TextBox _endpoint = new() { Text = DemoServerHost.DefaultEndpoint };
    private readonly TextBlock _status = new();
    private readonly TextBlock _clientCount = new();
    private readonly ListBox _clients = new() { MinHeight = 110 };
    private readonly TextBox _log = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 180
    };
    private readonly TextBox _targetName = new() { Text = "server-object" };
    private readonly NumericUpDown _targetCounter = new() { Value = 1, Minimum = -100000, Maximum = 100000 };
    private readonly TextBlock _targetState = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _pushMessage = new() { Text = "Message initiated by the server" };
    private readonly List<string> _logLines = new();

    public ServerWindow()
    {
        Title = "TaskForkerLib - RPC Server";
        Width = 1040;
        Height = 720;
        MinWidth = 820;
        MinHeight = 600;
        Background = new SolidColorBrush(Color.Parse("#111315"));

        _host.LogEmitted += message => Dispatcher.UIThread.Post(() => AppendLog(message));
        _host.StateChanged += () => Dispatcher.UIThread.Post(RefreshState);
        Content = BuildContent();
        RefreshState();
        Closed += async (_, _) => await _host.DisposeAsync();
    }

    private Control BuildContent()
    {
        var start = CommandButton("Start", async () => await _host.StartAsync(_endpoint.Text ?? ""));
        var stop = CommandButton("Stop", _host.StopAsync);
        var push = CommandButton("Push callback", () =>
        {
            _host.PushToClient(_pushMessage.Text ?? "");
            return Task.CompletedTask;
        });
        var applyTarget = CommandButton("Apply server value", () =>
        {
            _host.UpdateTarget(_targetName.Text ?? "", Decimal.ToInt32(_targetCounter.Value ?? 0));
            return Task.CompletedTask;
        });

        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            Children =
            {
                Label("Endpoint", VerticalAlignment.Center),
                _endpoint,
                start,
                stop
            }
        };
        _endpoint.Margin = new Thickness(10, 0);
        start.Margin = new Thickness(0, 0, 10, 0);
        Grid.SetColumn(_endpoint, 1);
        Grid.SetColumn(start, 2);
        Grid.SetColumn(stop, 3);

        var targetPanel = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                SectionTitle("Exposed reflection object"),
                _targetState,
                Label("Name"),
                _targetName,
                Label("CounterField"),
                _targetCounter,
                applyTarget,
                new Separator { Margin = new Thickness(0, 8) },
                SectionTitle("Server-initiated RPC callback"),
                _pushMessage,
                push
            }
        };

        var activityPanel = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                SectionTitle("Connected clients"),
                _clientCount,
                _clients,
                SectionTitle("Activity log"),
                _log
            }
        };

        var main = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("2*,3*"),
            Children = { targetPanel, activityPanel }
        };
        activityPanel.Margin = new Thickness(28, 0, 0, 0);
        Grid.SetColumn(activityPanel, 1);

        return new Grid
        {
            Margin = new Thickness(28, 22),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*"),
            Children =
            {
                new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = "TaskForkerLib Server", FontSize = 24, FontWeight = FontWeight.SemiBold },
                        new TextBlock { Text = "TCP loopback transport and bidirectional object channel", Foreground = Brushes.LightGray }
                    }
                },
                StatusBand(),
                toolbar,
                main
            }
        }.WithRows();
    }

    private Border StatusBand()
    {
        var band = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#1D2421")),
            BorderBrush = new SolidColorBrush(Color.Parse("#365B4A")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 8),
            Child = _status
        };
        Grid.SetRow(band, 1);
        return band;
    }

    private Button CommandButton(string text, Func<Task> command)
    {
        var button = new Button
        {
            Content = text,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            MinWidth = 108,
            MinHeight = 36
        };
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            try { await command(); }
            catch (Exception exception) { AppendLog($"ERROR: {exception.Message}"); }
            finally { button.IsEnabled = true; RefreshState(); }
        };
        return button;
    }

    private void RefreshState()
    {
        _status.Text = _host.IsRunning
            ? $"RUNNING  |  {_host.Endpoint}"
            : "STOPPED";
        var clients = _host.ConnectedClients.ToArray();
        _clientCount.Text = $"{clients.Length} active connection(s)";
        _clients.ItemsSource = clients;
        _targetName.Text = _host.Target.Name;
        _targetCounter.Value = _host.Target.CounterField;
        _targetState.Text =
            $"Name={_host.Target.Name}  |  CounterField={_host.Target.CounterField}" +
            $"  |  Id={_host.Target.InstanceId}  |  {_host.TargetLifecycle}";
    }

    private void AppendLog(string message)
    {
        _logLines.Add(message);
        if (_logLines.Count > 250)
            _logLines.RemoveRange(0, _logLines.Count - 250);
        _log.Text = string.Join(Environment.NewLine, _logLines);
        _log.CaretIndex = _log.Text.Length;
    }

    private static TextBlock Label(string text, VerticalAlignment alignment = VerticalAlignment.Stretch) =>
        new() { Text = text, Foreground = Brushes.LightGray, VerticalAlignment = alignment };

    private static TextBlock SectionTitle(string text) =>
        new() { Text = text, FontSize = 16, FontWeight = FontWeight.SemiBold };
}

internal static class GridRowExtensions
{
    public static Grid WithRows(this Grid grid)
    {
        for (var index = 0; index < grid.Children.Count; index++)
        {
            Grid.SetRow(grid.Children[index], index);
            if (index < grid.Children.Count - 1)
                grid.Children[index].Margin = new Thickness(0, 0, 0, 18);
        }
        return grid;
    }
}
