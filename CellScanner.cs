using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace MikroTikPanel;

public sealed record RadioCell(string Technology, string Band, string Channel, string Pci,
    string CellId, string Rsrp, string Rsrq, string Rssi, string Sinr, string Source, bool Serving = false)
{
    public string Role => Serving ? "Aktywna" : "Sąsiednia";
    public double Strength => double.TryParse(Regex.Match(Rsrp, @"-?\d+(?:\.\d+)?").Value,
        NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : -999;
    public string Key => $"{Technology}|{Channel}|{Pci}";
}

public static class CellScanner
{
    private static string Value(string text, string unit = "")
    {
        text = text.Trim().Trim('"');
        if (text.Length == 0 || text is "-" or "255" or "65535" or "2147483647") return "—";
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? text + unit : text;
    }
    public static string LteBand(string channel)
    {
        if (!int.TryParse(channel, out int number)) return "—";
        (int Band, int Low, int High)[] ranges = [
            (1,0,599),(2,600,1199),(3,1200,1949),(4,1950,2399),(5,2400,2649),(7,2750,3449),
            (8,3450,3799),(12,5010,5179),(13,5180,5279),(14,5280,5379),(17,5730,5849),
            (18,5850,5999),(19,6000,6149),(20,6150,6449),(25,8040,8689),(26,8690,9039),
            (28,9210,9659),(31,9870,9919),(32,9920,10359),(38,37750,38249),(39,38250,38649),
            (40,38650,39649),(41,39650,41589),(42,41590,43589),(43,43590,45589),(66,66436,67335),(71,68586,68935)];
        foreach (var range in ranges) if (number >= range.Low && number <= range.High) return "B" + range.Band;
        return "—";
    }
    public static List<RadioCell> ParseQuectel(string output)
    {
        var result = new List<RadioCell>();
        foreach (string line in output.Split('\n'))
        {
            if (!line.TrimStart().StartsWith("+QENG:")) continue;
            string[] parts = line[(line.IndexOf(':') + 1)..].Split(',').Select(s => s.Trim().Trim('"')).ToArray();
            if (parts.Length < 8 || !parts[0].StartsWith("neighbourcell") || parts[1] != "LTE") continue;
            if (!int.TryParse(parts[2], out _) || !int.TryParse(parts[3], out _)) continue;
            result.Add(new("LTE", LteBand(parts[2]), parts[2], parts[3], "—",
                Value(parts[5], " dBm"), Value(parts[4], " dB"), Value(parts[6], " dBm"),
                Value(parts[7], " dB"), "AT · QENG"));
        }
        return result;
    }
    public static List<RadioCell> ParseFoxconn(string rsrp, string rsrq)
    {
        bool vzw = rsrp.Contains("VZWRSRP", StringComparison.OrdinalIgnoreCase);
        static IEnumerable<(string Pci, string Channel, string Value)> Triples(string output, string metric)
        {
            foreach (Match line in Regex.Matches(output, @"(?im)^\s*(?:\$QC|\+VZW)" + metric + @":\s*([^\r\n]+)"))
                foreach (Match entry in Regex.Matches(line.Groups[1].Value, @"(?:^|,)\s*""?(\d+)""?\s*,\s*""?(\d+)""?\s*,\s*""?(-?\d+(?:\.\d+)?)""?"))
                    if (int.TryParse(entry.Groups[1].Value, out int pci) && pci <= 503)
                        yield return (entry.Groups[1].Value, entry.Groups[2].Value, entry.Groups[3].Value);
        }
        var quality = new Dictionary<(string, string), string>();
        foreach (var entry in Triples(rsrq, "RSRQ")) quality[(entry.Pci, entry.Channel)] = Value(entry.Value, " dB");
        return Triples(rsrp, "RSRP").Select(entry => new RadioCell("LTE", LteBand(entry.Channel), entry.Channel, entry.Pci, "—",
            Value(entry.Value, " dBm"), quality.GetValueOrDefault((entry.Pci, entry.Channel), "—"), "—", "—",
            vzw ? "AT · VZWRSRP" : "AT · QCRSRP")).ToList();
    }

    // Fibocom L850-GL: AT+XMCI=4 → serving (type 4) and neighbour (type 5) LTE cells.
    public static List<RadioCell> ParseL850(string output)
    {
        string Show(double? value, string unit) => value is double v ? v.ToString("0.#", CultureInfo.InvariantCulture) + unit : "—";
        return FibocomL850.ParseXmci(output).Where(cell => cell.Earfcn is > 0 && cell.Pci is not null).Select(cell =>
            new RadioCell("LTE", LteBand(cell.Earfcn!.Value.ToString(CultureInfo.InvariantCulture)),
                cell.Earfcn!.Value.ToString(CultureInfo.InvariantCulture), cell.Pci!.Value.ToString(CultureInfo.InvariantCulture),
                cell.Serving && cell.CellId is > 0 ? cell.CellId.Value.ToString(CultureInfo.InvariantCulture) : "—",
                Show(cell.Rsrp, " dBm"), Show(cell.Rsrq, " dB"), "—", Show(cell.Sinr, " dB"),
                "AT · XMCI", cell.Serving)).ToList();
    }

    // Fibocom FM350-GL: serving + neighbour LTE/NR cells from AT+GTCCINFO?.
    public static List<RadioCell> ParseFm350(string output)
    {
        string Show(double? value, string unit) => value is double v ? v.ToString("0.#", CultureInfo.InvariantCulture) + unit : "—";
        return Fm350.ParseCells(output).Where(cell => cell.Arfcn is not null && cell.Pci is not null).Select(cell =>
            new RadioCell(cell.Rat == "NR" ? "5G NR" : "LTE", cell.Band.Length > 0 ? cell.Band : "—",
                cell.Arfcn!.Value.ToString(CultureInfo.InvariantCulture), cell.Pci!.Value.ToString(CultureInfo.InvariantCulture),
                cell.CellId is long ci ? ci.ToString(CultureInfo.InvariantCulture) : "—",
                Show(cell.Rsrp, " dBm"), Show(cell.Rsrq, " dB"), "—", Show(cell.Sinr, " dB"), "AT · GTCCINFO", cell.Serving)).ToList();
    }

    // Telit LM9x0: serving + aggregated cells from AT#CAINFO?.
    public static List<RadioCell> ParseTelitLm(string output)
    {
        string Show(double? value, string unit) => value is double v ? v.ToString("0.#", CultureInfo.InvariantCulture) + unit : "—";
        return TelitLm.ParseCaInfo(output).Select(cell => new RadioCell("LTE", "B" + cell.Band,
            cell.Earfcn.ToString(CultureInfo.InvariantCulture), cell.Pci.ToString(CultureInfo.InvariantCulture), "—",
            Show(cell.Rsrp, " dBm"), Show(cell.Rsrq, " dB"), Show(cell.Rssi, " dBm"), Show(cell.Sinr, " dB"),
            cell.Primary ? "AT · CAINFO" : "AT · CAINFO (CA)", true)).ToList();
    }

    // Fibocom L850-GL firmware without XMCI: serving cell + aggregated cells from AT+GTCAINFO?.
    public static List<RadioCell> ParseL850Ca(string output)
    {
        string Show(double? value, string unit) => value is double v ? v.ToString("0.#", CultureInfo.InvariantCulture) + unit : "—";
        return FibocomL850.ParseGtcaInfo(output).Where(cell => cell.Earfcn is not null && cell.Pci is not null).Select(cell =>
            new RadioCell("LTE", "B" + cell.Band, cell.Earfcn!.Value.ToString(CultureInfo.InvariantCulture),
                cell.Pci!.Value.ToString(CultureInfo.InvariantCulture),
                cell.CellId is long ci ? ci.ToString(CultureInfo.InvariantCulture) : "—",
                Show(cell.Rsrp, " dBm"), Show(cell.Rsrq, " dB"), "—", Show(cell.Sinr, " dB"),
                cell.Index == 1 ? "AT · GTCAINFO" : "AT · GTCAINFO (CA)", true)).ToList();
    }

    // T77W968 AT^DEBUG?: serving cell + aggregated SCells ("SCell1:" blocks).
    public static List<RadioCell> ParseFoxconnDebug(string output)
    {
        var result = new List<RadioCell>();
        string[] sections = Regex.Split(output ?? "", @"(?im)^\s*SCell\d*\s*:");
        string primary = sections[0];
        var signal = AtSignal.ParseFoxconn(primary);
        string channel = Regex.Match(primary, @"(?im)^\s*EARFCN\s*\(DL/UL\)\s*:\s*(\d+)").Groups[1].Value;
        string band = Regex.Match(primary, @"(?im)^\s*BAND\s*:\s*(\d+)").Groups[1].Value;
        string pci = signal.GetValueOrDefault("phy-cellid", "");
        if (channel.Length > 0 && pci.Length > 0)
            result.Add(new("LTE", band.Length > 0 ? "B" + band : LteBand(channel), channel, pci,
                signal.GetValueOrDefault("current-cellid", "—"),
                Value(signal.GetValueOrDefault("rsrp", ""), " dBm"), Value(signal.GetValueOrDefault("rsrq", ""), " dB"),
                Value(signal.GetValueOrDefault("rssi", ""), " dBm"), Value(signal.GetValueOrDefault("sinr", ""), " dB"),
                "AT · DEBUG", true));
        foreach (string section in sections.Skip(1))
        {
            string Find(string pattern) => Regex.Match(section, pattern).Groups[1].Value;
            string earfcn = Find(@"(?i)EARFCN\s*:\s*(\d+)"), cellPci = Find(@"(?i)PCI\s*:\s*(\d+)");
            if (earfcn.Length == 0 || cellPci.Length == 0) continue;
            string scellBand = Find(@"(?i)BAND\s*:\s*(\d+)");
            result.Add(new("LTE", scellBand.Length > 0 ? "B" + scellBand : LteBand(earfcn), earfcn, cellPci, "—",
                Value(Find(@"(?i)RSRP\s*:\s*(-?\d+(?:\.\d+)?)"), " dBm"), Value(Find(@"(?i)RSRQ\s*:\s*(-?\d+(?:\.\d+)?)"), " dB"),
                Value(Find(@"(?i)RSSI\s*:\s*(-?\d+(?:\.\d+)?)"), " dBm"), Value(Find(@"(?i)S(?:I)?NR\s*:\s*(-?\d+(?:\.\d+)?)"), " dB"),
                "AT · DEBUG (CA)", true));
        }
        return result;
    }

    public static RadioCell? ParseRouter(Dictionary<string, string> row)
    {
        string channel = row.GetValueOrDefault("earfcn", row.GetValueOrDefault("nrarfcn", ""));
        string pci = row.GetValueOrDefault("phy-cellid", "");
        if (channel.Length == 0 || pci.Length == 0) return null;
        string band = row.GetValueOrDefault("band", "");
        bool nr = band.StartsWith("n", StringComparison.OrdinalIgnoreCase) || row.ContainsKey("nrarfcn");
        if (band.Length == 0) band = nr ? "—" : LteBand(channel);
        return new(nr ? "NR" : "LTE", band, channel, pci, row.GetValueOrDefault("cell-id", "—"),
            Value(row.GetValueOrDefault("rsrp", ""), " dBm"), Value(row.GetValueOrDefault("rsrq", ""), " dB"),
            Value(row.GetValueOrDefault("rssi", ""), " dBm"), Value(row.GetValueOrDefault("sinr", ""), " dB"), "RouterOS");
    }
    public static RadioCell? Serving(Dictionary<string, string> data)
    {
        string primary = data.GetValueOrDefault("primary-band", "");
        string channel = Regex.Match(primary, @"(?:earfcn|nrarfcn):\s*(\d+)").Groups[1].Value;
        if (channel.Length == 0) channel = Regex.Match(data.GetValueOrDefault("earfcn", ""), @"^\d+").Value;
        string pci = data.GetValueOrDefault("phy-cellid", "");
        if (channel.Length == 0 || pci.Length == 0) return null;
        string band = Regex.Match(primary, @"[Bn]\d+", RegexOptions.IgnoreCase).Value;
        return new(band.StartsWith("n", StringComparison.OrdinalIgnoreCase) ? "NR" : "LTE",
            band.Length > 0 ? band : LteBand(channel), channel, pci, data.GetValueOrDefault("current-cellid", "—"),
            Value(data.GetValueOrDefault("rsrp", ""), " dBm"), Value(data.GetValueOrDefault("rsrq", ""), " dB"),
            Value(data.GetValueOrDefault("rssi", ""), " dBm"), Value(data.GetValueOrDefault("sinr", ""), " dB"), "Modem", true);
    }
}

public sealed class ScanWindow : Window
{
    private readonly Func<Action<RadioCell>, CancellationToken, Task<string>> scan;
    private readonly ObservableCollection<RadioCell> cells = [];
    private readonly TextBlock status;
    private readonly Button start, cancel;
    private readonly ProgressBar progress;
    private CancellationTokenSource? cancellation;
    private TaskCompletionSource? scanFinished;
    private bool openingLock;
    public event Action<RadioCell>? CellLockRequested;

    public ScanWindow(Func<Action<RadioCell>, CancellationToken, Task<string>> scan)
    {
        this.scan = scan;
        Title = "Skan komórek · LTE / 5G";
        Width = 1120; Height = 610; MinWidth = 950; MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "Page");
        SetResourceReference(ForegroundProperty, "Ink");
        var grid = new Grid { Margin = new(24) };
        foreach (var height in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
            grid.RowDefinitions.Add(new RowDefinition { Height = height });
        Content = grid;
        var header = new TextBlock { Text = "Komórki w pobliżu", FontSize = 25, FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 10) };
        grid.Children.Add(header);
        var description = new TextBlock { Text = "Pomiary widoczne dla modemu. PCI identyfikuje komórkę radiową. „—” oznacza brak odczytu. Dwuklik komórki otwiera Cell lock.",
            Style = (Style)FindResource("Caption"), TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 18) };
        Grid.SetRow(description, 1); grid.Children.Add(description);
        var list = new ListView { ItemsSource = cells, SelectionMode = SelectionMode.Single, ItemContainerStyle = (Style)FindResource("ScanRow") };
        var view = new GridView();
        foreach (var (name, field, width) in new[] { ("Typ", "Role", 82d), ("Sieć", "Technology", 55d), ("Pasmo", "Band", 65d),
            ("Kanał", "Channel", 90d), ("PCI", "Pci", 55d), ("Cell ID", "CellId", 115d), ("RSRP", "Rsrp", 100d),
            ("RSRQ", "Rsrq", 90d), ("RSSI", "Rssi", 95d), ("SINR", "Sinr", 85d), ("Źródło", "Source", 120d) })
            view.Columns.Add(new GridViewColumn { Header = name, DisplayMemberBinding = new Binding(field), Width = width });
        list.View = view;
        CollectionViewSource.GetDefaultView(cells).SortDescriptions.Add(new SortDescription("Strength", ListSortDirection.Descending));
        Grid.SetRow(list, 2); grid.Children.Add(list);
        var footer = new StackPanel { Margin = new(0, 16, 0, 0) };
        Grid.SetRow(footer, 3); grid.Children.Add(footer);
        progress = new ProgressBar { Height = 3, IsIndeterminate = false, Margin = new(0, 0, 0, 12) };
        progress.SetResourceReference(BackgroundProperty, "Raised"); footer.Children.Add(progress);
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        start = new Button { Content = "Skanuj ponownie", Style = (Style)FindResource("Primary") };
        cancel = new Button { Content = "Zatrzymaj", IsEnabled = false };
        var cellLock = new Button { Content = "Cell lock…", IsEnabled = false };
        actions.Children.Add(start); actions.Children.Add(cancel); actions.Children.Add(cellLock); footer.Children.Add(actions);
        list.SelectionChanged += (_, _) => cellLock.IsEnabled = list.SelectedItem is RadioCell;
        async Task OpenSelected(RadioCell selected)
        {
            if (openingLock) return;
            openingLock = true;
            try
            {
                var finished = scanFinished?.Task;
                cancellation?.Cancel();
                if (finished is not null) await finished;
                if (IsLoaded) CellLockRequested?.Invoke(selected);
            }
            finally { openingLock = false; }
        }
        cellLock.Click += async (_, _) => { if (list.SelectedItem is RadioCell selected) await OpenSelected(selected); };
        list.MouseDoubleClick += async (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source
                && ItemsControl.ContainerFromElement(list, source) is ListViewItem { Content: RadioCell selected })
            {
                e.Handled = true;
                await OpenSelected(selected);
            }
        };
        status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 12, 0, 0), Style = (Style)FindResource("Caption") };
        footer.Children.Add(status);
        start.Click += async (_, _) => await Start();
        cancel.Click += (_, _) => cancellation?.Cancel();
        Loaded += async (_, _) => await Start();
        Closed += (_, _) => cancellation?.Cancel();
    }

    private async Task Start()
    {
        if (cancellation is not null) return;
        using var source = new CancellationTokenSource();
        cancellation = source;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scanFinished = finished;
        cells.Clear(); start.IsEnabled = false; cancel.IsEnabled = true; progress.IsIndeterminate = true;
        status.Text = "Odczytywanie komórek i parametrów sygnału…";
        try
        {
            string note = await scan(cell =>
            {
                if (source.IsCancellationRequested) return;
                int index = cells.ToList().FindIndex(item => item.Key == cell.Key);
                if (index < 0) cells.Add(cell);
                else
                {
                    var old = cells[index];
                    string Field(string value, string prior) => value == "—" ? prior : value;
                    cells[index] = cell with { Serving = old.Serving || cell.Serving,
                        CellId = Field(cell.CellId, old.CellId), Rsrp = Field(cell.Rsrp, old.Rsrp),
                        Rsrq = Field(cell.Rsrq, old.Rsrq), Rssi = Field(cell.Rssi, old.Rssi), Sinr = Field(cell.Sinr, old.Sinr) };
                }
                status.Text = $"Znaleziono {cells.Count} komórek · skanowanie…";
            }, source.Token);
            status.Text = $"{cells.Count} komórek · {DateTime.Now:HH:mm:ss}\n{note}";
        }
        catch (OperationCanceledException) { status.Text = $"Skan zatrzymany · {cells.Count} komórek."; }
        catch (Exception error) { status.Text = $"Odczytano {cells.Count} komórek. {error.Message}"; }
        finally { cancellation = null; start.IsEnabled = true; cancel.IsEnabled = false; progress.IsIndeterminate = false; finished.TrySetResult(); }
    }
}
