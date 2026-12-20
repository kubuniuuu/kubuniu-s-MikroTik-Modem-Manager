using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MikroTikPanel;

// "AT CHAT": free-form AT commands sent to the modem through RouterOS /interface/lte/at-chat.
public partial class MainWindow
{
    private void OpenAtTerminal(object sender, RoutedEventArgs e)
    {
        if (session is null || !connected) return;
        var sessionToken = session.Token; var candidate = login; string name = interfaceName;
        var window = new Window { Title = "AT CHAT · " + name, Width = 780, Height = 580, MinWidth = 480, MinHeight = 320,
            Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        StyleWindow(window);
        window.SourceInitialized += (_, _) => StyleWindow(window);

        var grid = new Grid { Margin = new(22) };
        foreach (var height in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
            grid.RowDefinitions.Add(new RowDefinition { Height = height });
        window.Content = grid;

        var header = new StackPanel { Margin = new(0, 0, 0, 12) };
        header.Children.Add(new TextBlock { Text = "AT CHAT", FontSize = 23, FontWeight = FontWeights.SemiBold });
        var caption = Caption($"Modem {(model.Length > 0 ? model : name)} · interfejs {name}. Enter wysyła komendę, ↑ / ↓ przewija historię.");
        caption.TextWrapping = TextWrapping.Wrap;
        header.Children.Add(caption);
        grid.Children.Add(header);

        var output = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new FontFamily("Consolas"), FontSize = 13, Padding = new(10) };
        Grid.SetRow(output, 1); grid.Children.Add(output);

        var row = new DockPanel { Margin = new(0, 12, 0, 0) };
        var send = new Button { Content = "Wyślij", Style = (Style)FindResource("Primary"), Margin = new(8, 0, 0, 0) };
        var clear = new Button { Content = "Wyczyść", Margin = new(8, 0, 0, 0) };
        DockPanel.SetDock(clear, Dock.Right); DockPanel.SetDock(send, Dock.Right);
        row.Children.Add(clear); row.Children.Add(send);
        var input = new TextBox { FontFamily = new FontFamily("Consolas"), FontSize = 14, VerticalContentAlignment = VerticalAlignment.Center };
        row.Children.Add(input);
        Grid.SetRow(row, 2); grid.Children.Add(row);


        var lifetime = new CancellationTokenSource();
        RouterApi? api = null;
        var history = new List<string>();
        int position = 0;
        bool busy = false;

        async Task Send()
        {
            string command = input.Text.Trim();
            if (busy || command.Length == 0) return;
            if (!command.StartsWith("AT", StringComparison.OrdinalIgnoreCase)) command = "AT" + command;
            if (history.Count == 0 || history[^1] != command) history.Add(command);
            position = history.Count;
            input.Clear();
            output.AppendText("> " + command + "\n");
            output.ScrollToEnd();
            busy = true; send.IsEnabled = false;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, sessionToken);
            try
            {
                await atGate.WaitAsync(linked.Token);
                try
                {
                    api ??= await RouterApi.Connect(candidate, linked.Token);
                    // wait=no: RouterOS returns as soon as it has the modem's answer (wait=yes hangs ~10 s).
                    string response = (await api.At(name, command, linked.Token, false)).Replace("\r", "").TrimEnd();
                    output.AppendText((response.Length > 0 ? response : "(brak odpowiedzi)") + "\n\n");
                }
                finally { atGate.Release(); }
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                if (!lifetime.IsCancellationRequested) output.AppendText("Sesja z routerem została zamknięta.\n\n");
            }
            catch (OperationCanceledException)
            {
                api?.Dispose(); api = null;
                output.AppendText("Brak odpowiedzi w wymaganym czasie (12 s).\n\n");
            }
            catch (InvalidOperationException error) { output.AppendText("Błąd: " + error.Message + "\n\n"); }
            catch (Exception error) { api?.Dispose(); api = null; output.AppendText("Błąd połączenia: " + error.Message + "\n\n"); }
            finally
            {
                busy = false;
                if (!lifetime.IsCancellationRequested) { send.IsEnabled = true; output.ScrollToEnd(); input.Focus(); }
            }
        }

        send.Click += async (_, _) => await Send();
        clear.Click += (_, _) => { output.Clear(); input.Focus(); };
        input.PreviewKeyDown += async (_, args) =>
        {
            if (args.Key == Key.Enter) { args.Handled = true; await Send(); }
            else if (args.Key == Key.Up && history.Count > 0)
            {
                args.Handled = true;
                position = Math.Max(0, position - 1);
                input.Text = history[position]; input.CaretIndex = input.Text.Length;
            }
            else if (args.Key == Key.Down && history.Count > 0)
            {
                args.Handled = true;
                position = Math.Min(history.Count, position + 1);
                input.Text = position < history.Count ? history[position] : "";
                input.CaretIndex = input.Text.Length;
            }
        };
        window.Loaded += (_, _) => { input.Text = "AT"; input.CaretIndex = 2; input.Focus(); };
        window.Closed += (_, _) => { lifetime.Cancel(); if (!busy) api?.Dispose(); };
        window.Show();
    }
}
