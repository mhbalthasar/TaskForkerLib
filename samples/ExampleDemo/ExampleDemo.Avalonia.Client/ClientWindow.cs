using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace ExampleDemo.Avalonia.Client;

public sealed class ClientWindow : Window
{
    private readonly DemoClientSession _session = new();
    private readonly TextBox _endpoint = new() { Text = DemoClientSession.DefaultEndpoint };
    private readonly TextBlock _status = new();
    private readonly TextBlock _targetHandle = new();
    private readonly TextBlock _keptHandle = new();
    private readonly TextBlock _callbackResult = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _eventResult = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _verification = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 210
    };
    private readonly TextBox _metadata = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.NoWrap,
        MinHeight = 330
    };
    private readonly TextBox _log = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 115,
        MaxHeight = 150
    };
    private readonly List<string> _logLines = new();

    public ClientWindow()
    {
        Title = "TaskForkerLib - RPC Client";
        Width = 1120;
        Height = 820;
        MinWidth = 880;
        MinHeight = 650;
        Background = new SolidColorBrush(Color.Parse("#111315"));

        _session.LogEmitted += message => Dispatcher.UIThread.Post(() => AppendLog(message));
        _session.CallbackReceived += message => Dispatcher.UIThread.Post(() =>
            _callbackResult.Text = $"Callback received: {message}");
        _session.ReflectionEventReceived += value => Dispatcher.UIThread.Post(() =>
            _eventResult.Text = $"Changed event received: {value}");
        _session.StateChanged += () => Dispatcher.UIThread.Post(RefreshState);

        Content = BuildContent();
        RefreshState();
        Closed += async (_, _) => await _session.DisposeAsync();
    }

    private Control BuildContent()
    {
        var connect = CommandButton("Connect", async () => await _session.ConnectAsync(_endpoint.Text ?? ""));
        var disconnect = CommandButton("Disconnect", _session.DisconnectAsync);

        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            Children = { Label("Endpoint", VerticalAlignment.Center), _endpoint, connect, disconnect }
        };
        _endpoint.Margin = new Thickness(10, 0);
        connect.Margin = new Thickness(0, 0, 10, 0);
        Grid.SetColumn(_endpoint, 1);
        Grid.SetColumn(connect, 2);
        Grid.SetColumn(disconnect, 3);

        var tabs = new TabControl
        {
            ItemsSource = new[]
            {
                new TabItem { Header = "Bidirectional RPC", Content = BuildRpcTab() },
                new TabItem { Header = "Remote reflection", Content = BuildReflectionTab() },
                new TabItem { Header = "Advanced reflection", Content = BuildAdvancedReflectionTab() },
                new TabItem { Header = "Type and members", Content = BuildMetadataTab() }
            }
        };

        var root = new Grid
        {
            Margin = new Thickness(28, 22),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto"),
            Children =
            {
                new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = "TaskForkerLib Client", FontSize = 24, FontWeight = FontWeight.SemiBold },
                        new TextBlock { Text = "Bidirectional RPC, remote handles, events and reflection", Foreground = Brushes.LightGray }
                    }
                },
                StatusBand(),
                toolbar,
                tabs,
                new StackPanel
                {
                    Spacing = 6,
                    Children = { SectionTitle("Activity log"), _log }
                }
            }
        };
        for (var index = 0; index < root.Children.Count; index++)
        {
            Grid.SetRow(root.Children[index], index);
            if (index < root.Children.Count - 1)
                root.Children[index].Margin = new Thickness(0, 0, 0, 14);
        }
        return root;
    }

    private Control BuildRpcTab()
    {
        var echoInput = new TextBox { Text = "hello over RPC" };
        var echoResult = ResultText();
        var left = new NumericUpDown { Value = 19, Minimum = -100000, Maximum = 100000 };
        var right = new NumericUpDown { Value = 23, Minimum = -100000, Maximum = 100000 };
        var addResult = ResultText();
        var clientName = new TextBox { Text = "desktop-client" };
        var roundTripInput = new TextBox { Text = "callback payload" };
        var roundTripResult = ResultText();
        var callbackMessage = new TextBox { Text = "server callback requested by client" };

        return Scroll(new StackPanel
        {
            Margin = new Thickness(14),
            Spacing = 10,
            Children =
            {
                SectionTitle("Ordinary client-to-server calls"),
                Label("Echo payload"),
                echoInput,
                CommandButton("Call Echo", async () =>
                    echoResult.Text = await _session.EchoAsync(echoInput.Text ?? "")),
                echoResult,
                new Separator { Margin = new Thickness(0, 6) },
                Label("Add operands"),
                TwoColumn(left, right),
                CommandButton("Call Add", async () =>
                    addResult.Text = (await _session.AddAsync(Int(left), Int(right))).ToString()),
                addResult,
                new Separator { Margin = new Thickness(0, 6) },
                SectionTitle("Server-to-client calls on a registered object"),
                Label("Client object name"),
                clientName,
                CommandButton("Register callback object", async () =>
                    _callbackResult.Text = $"Registered: {await _session.RegisterCallbackAsync(clientName.Text ?? "client")}"),
                Label("Nested round-trip payload"),
                roundTripInput,
                CommandButton("Server calls client Transform", async () =>
                    roundTripResult.Text = await _session.RoundTripAsync(roundTripInput.Text ?? "")),
                roundTripResult,
                Label("Callback notification payload"),
                callbackMessage,
                CommandButton("Request server callback", async () =>
                    await _session.SendCallbackAsync(callbackMessage.Text ?? "")),
                _callbackResult
            }
        });
    }

    private Control BuildReflectionTab()
    {
        var constructorName = new TextBox { Text = "constructed-on-server" };
        var recipient = new TextBox { Text = "Avalonia" };
        var methodResult = ResultText();
        var propertyValue = new TextBox { Text = "renamed-remotely" };
        var propertyResult = ResultText();
        var fieldValue = new NumericUpDown { Value = 8, Minimum = -100000, Maximum = 100000 };
        var fieldResult = ResultText();
        var eventValue = new NumericUpDown { Value = 21, Minimum = -100000, Maximum = 100000 };

        return Scroll(new StackPanel
        {
            Margin = new Thickness(14),
            Spacing = 10,
            Children =
            {
                SectionTitle("Remote handle target"),
                _targetHandle,
                TwoColumn(
                    CommandButton("Use registered server object", _session.SelectServiceTargetAsync),
                    constructorName),
                CommandButton("Construct object on server", async () =>
                    await _session.ConstructTargetAsync(constructorName.Text ?? "remote-object")),
                new Separator { Margin = new Thickness(0, 6) },
                SectionTitle("Method invocation"),
                Label("Greet recipient"),
                recipient,
                CommandButton("Invoke Greet", async () =>
                    methodResult.Text = await _session.InvokeGreetAsync(recipient.Text ?? "")),
                methodResult,
                new Separator { Margin = new Thickness(0, 6) },
                SectionTitle("Property access"),
                propertyValue,
                TwoColumn(
                    CommandButton("Set Name", async () => await _session.SetPropertyAsync(propertyValue.Text ?? "")),
                    CommandButton("Get Name", async () => propertyResult.Text = await _session.GetPropertyAsync())),
                propertyResult,
                SectionTitle("Field access"),
                fieldValue,
                TwoColumn(
                    CommandButton("Set CounterField", async () => await _session.SetFieldAsync(Int(fieldValue))),
                    CommandButton("Get CounterField", async () => fieldResult.Text = (await _session.GetFieldAsync()).ToString())),
                fieldResult,
                new Separator { Margin = new Thickness(0, 6) },
                SectionTitle("Events and lifetime"),
                TwoColumn(
                    CommandButton("Subscribe Changed", _session.SubscribeReflectionEventAsync),
                    CommandButton("Unsubscribe Changed", _session.UnsubscribeReflectionEventAsync)),
                eventValue,
                CommandButton("Invoke SetCounter", async () => await _session.SetCounterAsync(Int(eventValue))),
                _eventResult,
                TwoColumn(
                    CommandButton("Keep handle", _session.KeepTargetAsync),
                    CommandButton("Release kept handle", _session.ReleaseKeptTargetAsync)),
                _keptHandle
            }
        });
    }

    private Control BuildMetadataTab()
    {
        return new Grid
        {
            Margin = new Thickness(14),
            RowDefinitions = new RowDefinitions("Auto,Auto,*"),
            Children =
            {
                new TextBlock
                {
                    Text = "Descriptors below are queried from the remote process.",
                    Foreground = Brushes.LightGray
                },
                CommandButton("Query remote type and members", async () =>
                    _metadata.Text = await _session.InspectRemoteAsync()),
                _metadata
            }
        }.SetSequentialRows();
    }

    private Control BuildAdvancedReflectionTab()
    {
        var index = new NumericUpDown { Value = 7, Minimum = -100000, Maximum = 100000 };
        var indexValue = new TextBox { Text = "value at index 7" };
        var indexResult = ResultText();
        var overloadText = new TextBox { Text = "overload" };
        var overloadNumber = new NumericUpDown { Value = 12, Minimum = -100000, Maximum = 100000 };
        var overloadResult = ResultText();
        var advancedValue = new NumericUpDown { Value = 5, Minimum = -100000, Maximum = 100000 };
        var advancedResult = ResultText();

        return Scroll(new StackPanel
        {
            Margin = new Thickness(14),
            Spacing = 10,
            Children =
            {
                SectionTitle("Indexer"),
                TwoColumn(index, indexValue),
                TwoColumn(
                    CommandButton("Set Item[index]", async () =>
                        await _session.SetIndexerAsync(Int(index), indexValue.Text ?? "")),
                    CommandButton("Get Item[index]", async () =>
                        indexResult.Text = await _session.GetIndexerAsync(Int(index)))),
                indexResult,
                new Separator { Margin = new Thickness(0, 6) },
                SectionTitle("Exact overloads and generic method"),
                TwoColumn(overloadText, overloadNumber),
                TwoColumn(
                    CommandButton("Describe(string)", async () =>
                        overloadResult.Text = await _session.InvokeStringOverloadAsync(overloadText.Text ?? "")),
                    CommandButton("Describe(int)", async () =>
                        overloadResult.Text = await _session.InvokeIntOverloadAsync(Int(overloadNumber)))),
                CommandButton("Echo<int>", async () =>
                    overloadResult.Text = (await _session.InvokeGenericEchoAsync(Int(overloadNumber))).ToString()),
                overloadResult,
                new Separator { Margin = new Thickness(0, 6) },
                SectionTitle("ref/out, delegate and callback"),
                advancedValue,
                TwoColumn(
                    CommandButton("Transform(ref, out)", async () =>
                    {
                        var result = await _session.InvokeRefOutAsync(Int(advancedValue));
                        advancedResult.Text =
                            $"return={result.ReturnValue}, ref={result.RefValue}, out={result.OutDescription}";
                    }),
                    CommandButton("Remote delegate", async () =>
                        advancedResult.Text = (await _session.InvokeRemoteDelegateAsync(Int(advancedValue))).ToString())),
                CommandButton("Reverse callback x3", async () =>
                    advancedResult.Text = (await _session.InvokeCallbackAsync(Int(advancedValue))).ToString()),
                advancedResult,
                new Separator { Margin = new Thickness(0, 6) },
                SectionTitle("Verified lifetime and metadata workflow"),
                CommandButton("Run complete reflection verification", async () =>
                    _verification.Text = await _session.RunFullReflectionVerificationAsync()),
                _verification
            }
        });
    }

    private Border StatusBand()
    {
        return new Border
        {
            Background = new SolidColorBrush(Color.Parse("#1B2228")),
            BorderBrush = new SolidColorBrush(Color.Parse("#385A70")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 8),
            Child = _status
        };
    }

    private Button CommandButton(string text, Func<Task> command)
    {
        var button = new Button
        {
            Content = text,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            MinHeight = 36,
            MinWidth = 120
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
        _status.Text = _session.IsConnected
            ? $"CONNECTED  |  {_session.Endpoint}"
            : "DISCONNECTED";
        _targetHandle.Text = $"Active: {_session.TargetHandle}";
        _keptHandle.Text = $"Keep state: {_session.KeptHandle}";
    }

    private void AppendLog(string message)
    {
        _logLines.Add(message);
        if (_logLines.Count > 200)
            _logLines.RemoveRange(0, _logLines.Count - 200);
        _log.Text = string.Join(Environment.NewLine, _logLines);
        _log.CaretIndex = _log.Text.Length;
    }

    private static Grid TwoColumn(Control left, Control right)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            Children = { left, right }
        };
        right.Margin = new Thickness(10, 0, 0, 0);
        Grid.SetColumn(right, 1);
        return grid;
    }

    private static ScrollViewer Scroll(Control content) => new()
    {
        Content = content,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };

    private static int Int(NumericUpDown input) => Decimal.ToInt32(input.Value ?? 0);

    private static TextBlock ResultText() => new()
    {
        Foreground = new SolidColorBrush(Color.Parse("#8FD3B2")),
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 22
    };

    private static TextBlock Label(string text, VerticalAlignment alignment = VerticalAlignment.Stretch) =>
        new() { Text = text, Foreground = Brushes.LightGray, VerticalAlignment = alignment };

    private static TextBlock SectionTitle(string text) =>
        new() { Text = text, FontSize = 16, FontWeight = FontWeight.SemiBold };
}

internal static class ClientGridExtensions
{
    public static Grid SetSequentialRows(this Grid grid)
    {
        for (var index = 0; index < grid.Children.Count; index++)
        {
            Grid.SetRow(grid.Children[index], index);
            if (index < grid.Children.Count - 1)
                grid.Children[index].Margin = new Thickness(0, 0, 0, 10);
        }
        return grid;
    }
}
