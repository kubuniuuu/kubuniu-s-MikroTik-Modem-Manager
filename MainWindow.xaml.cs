using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using System.Windows.Interop;
using System.Runtime.InteropServices;

namespace MikroTikPanel;

public partial class MainWindow : Window
{
    private RouterLogin login = new("192.168.88.1", "admin", "");
    private bool remember;
    private RouterLogin? connectionDraft;
    private int refreshIntervalMs = 500;
    private CancellationTokenSource? refreshDelay;
    private CancellationTokenSource? signalDelay; // pause between signal reads – cut short when the interval changes
    private CancellationTokenSource? session;
    private readonly SemaphoreSlim atGate = new(1, 1);
    private readonly SemaphoreSlim locationGate = new(1, 1);
    private readonly LocationService locations = new();
    private readonly Dictionary<string, TextBlock> metrics = [];
    private readonly Dictionary<string, (BandSetting Setting, Dictionary<int, CheckBox> Checks, CheckBox? Auto)> bandControls = [];
    private readonly HashSet<string> editedGroups = [];
    private readonly DispatcherTimer themeTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private List<Dictionary<string, string>> interfaces = [];
    private Dictionary<string, string> latest = [];
    private Dictionary<string, string> supplemental = [];
    private Dictionary<string, string> atSignal = [];
    private string interfaceName = "", model = "", plmn = "";
    private string usbLink = ""; // "USB 2.0" / "USB 3.0" … for a modem on this PC
    private bool foxconn, connected, operationBusy, locationRunning, dark = false;
    private CellIdentity? currentCell;
    private DateTimeOffset locationDue;
    private BtsLocation? currentLocation;
    private readonly string preference = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Panel MikroTik", "netmonster.txt");

    // Start size follows the screen: ~92 % of the work area (keeps the 1140 × 1060 proportions), content scales with the window.
    private void FitToScreen()
    {
        // Default start size 1197 × 928; smaller only when the screen's work area cannot fit it.
        var area = SystemParameters.WorkArea;
        Width = Math.Min(1197, area.Width);
        Height = Math.Min(928, area.Height);
    }

    public MainWindow()
    {
        InitializeComponent();
        FitToScreen();
        Localization.Start(); // Polish / English (chosen in the connection dialog)
        foreach (var (key, label) in new[] { ("rsrp", "RSRP"), ("rsrq", "RSRQ"), ("sinr", "SINR"), ("rssi", "RSSI"),
            ("nr-rsrp", "5G NR RSRP"), ("nr-rsrq", "5G NR RSRQ"), ("nr-sinr", "5G NR SINR"), ("temperature", "Temp. modemu") })
        {
            var box = new StackPanel { Margin = new(0, 0, 10, 14) };
            box.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("Caption") });
            var value = new TextBlock { Text = "—", FontSize = 25, FontWeight = FontWeights.SemiBold, Margin = new(0, 5, 0, 0) };
            value.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
            box.Children.Add(value);
            Metrics.Children.Add(box);
            metrics[key] = value;
        }
        try
        {
            if (Credentials.Load(Credentials.RouterTarget) is { } saved) { login = saved; remember = true; }
        }
        catch (Win32Exception) { Status.Text = "Windows nie udostępnił zapisanego logowania."; }
        try { locations.ApiKey = Credentials.Load(Credentials.BtsTarget)?.Password ?? ""; }
        catch (Win32Exception) { }
        ApplyTheme(force: true);
        SourceInitialized += (_, _) => StyleWindow(this);
        themeTimer.Tick += (_, _) => ApplyTheme();
        themeTimer.Start();
        UpdateControls();
        ContentRendered += ShowStartupConnection;
        Loaded += async (_, _) =>
        {
            try
            {
                if (File.Exists(preference))
                {
                    string path = (await File.ReadAllTextAsync(preference)).Trim();
                    if (path.Length > 0)
                    {
                        int count = await Task.Run(() => locations.Import(path));
                        NtmStatus.Text = $"{Path.GetFileName(path)} · {count:N0} komórek";
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            { NtmStatus.Text = "Ponownie wskaż plik NetMonster."; }
        };
        Closed += (_, _) => { connected = false; session?.Cancel(); themeTimer.Stop(); };
    }

    private void ShowStartupConnection(object? sender, EventArgs e)
    {
        ContentRendered -= ShowStartupConnection;
        OpenConnection(this, new RoutedEventArgs());
    }

    private void ApplyTheme(bool force = false)
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        bool nextDark = Convert.ToInt32(key?.GetValue("AppsUseLightTheme", 1)) == 0;
        if (!force && dark == nextDark) return;
        dark = nextDark;
        string[] names = ["Page", "Surface", "Raised", "Line", "Ink", "Muted", "Accent"];
        string[] colors = dark
            ? ["#000000", "#101113", "#1A1C20", "#2A2D33", "#F1F4F9", "#969FAD", "#8BB0FF"]
            : ["#F0F3F9", "#FFFFFF", "#EDF1F7", "#D8DFEB", "#16243B", "#647188", "#275BC4"];
        for (int index = 0; index < names.Length; index++)
            Application.Current.Resources[names[index]] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colors[index]));
        foreach (Window window in Application.Current.Windows) StyleWindow(window);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    private void StyleWindow(Window window)
    {
        if (window != this) window.Icon = Icon;
        window.SetResourceReference(BackgroundProperty, "Page");
        window.SetResourceReference(ForegroundProperty, "Ink");
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        int enabled = dark ? 1 : 0;
        DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int));
    }

    private static TextBlock Caption(string text) => new() { Text = text, Margin = new(0, 8, 0, 2), Style = (Style)Application.Current.FindResource("Caption") };
    private string shownOperator = "\0";
    private void ShowOperatorLogo(string name, string code)
    {
        string signature = name + "|" + code;
        if (signature == shownOperator) return;
        shownOperator = signature;
        var brand = OperatorLogos.Find(name, code);
        if (brand is null && name.Trim().Length == 0) { OperatorBadge.Visibility = Visibility.Collapsed; return; }
        var logo = brand is null ? null : OperatorLogos.Logo(brand.Key);
        // Square tile logos (like Orange) fill the whole rounded badge.
        if (logo is null) OperatorBadge.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "Raised");
        else OperatorBadge.Background = new ImageBrush(logo) { Stretch = Stretch.UniformToFill };
        OperatorBadge.BorderThickness = new Thickness(logo is null ? 1 : 0);
        OperatorLogo.Source = null;
        OperatorInitials.Text = logo is null ? OperatorLogos.Initials(brand?.Name ?? name) : "";
        OperatorBadge.ToolTip = brand is null ? name : $"{brand.Name} · logo: {brand.Key}.png";
        OperatorBadge.Visibility = Visibility.Visible;
    }

    private void UpdateControls()
    {
        RefreshButton.IsEnabled = connected && !operationBusy;
        AtChatButton.IsEnabled = connected;
        RestartModemButton.IsEnabled = connected && !modemRestarting;
        SaveButton.IsEnabled = connected && !operationBusy && bandControls.Count > 0;
        CellLockButton.IsEnabled = connected && !operationBusy && model.Length > 0;
        ScanButton.IsEnabled = connected && !operationBusy && model.Length > 0;
        BandGroups.IsEnabled = connected && !operationBusy;
        bool editableMode = connected && !operationBusy && networkModeAvailable && (!Modem.IsLteOnly(model) || Modem.HasLte3gMode(model));
        MixedModeButton.IsEnabled = editableMode;
        LteModeButton.IsEnabled = editableMode;
    }

    private void OpenRefreshInterval(object sender, RoutedEventArgs e)
    {
        RefreshIntervalButton.ContextMenu.PlacementTarget = RefreshIntervalButton;
        RefreshIntervalButton.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        RefreshIntervalButton.ContextMenu.IsOpen = true;
    }

    private void SelectRefreshInterval(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem selected || !int.TryParse(selected.Tag?.ToString(), out int interval)
            || !new[] { 100, 250, 500, 1000, 2000, 5000 }.Contains(interval)) return;
        refreshIntervalMs = interval;
        RefreshIntervalButton.Content = (interval >= 1000 ? $"{interval / 1000} s" : $"{interval} ms") + " ▾";
        foreach (MenuItem item in RefreshIntervalButton.ContextMenu.Items)
            item.IsChecked = item.Tag?.ToString() == interval.ToString();
        refreshDelay?.Cancel();
        signalDelay?.Cancel(); // new signal interval takes effect immediately
    }

    private async void OpenConnection(object sender, RoutedEventArgs e)
    {
        var dialog = new Window { Title = "Połączenie z MikroTikiem", Width = 690, Height = 760, MinWidth = 600, MinHeight = 700,
            Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.CanResize };
        StyleWindow(dialog);
        dialog.SourceInitialized += (_, _) => StyleWindow(dialog);
        var panel = new StackPanel { Margin = new(24) };
        // Language switch in the bottom-right corner of the dialog; applies at once to every open window.
        var root = new Grid();
        root.Children.Add(panel);
        var language = new Button { Content = Localization.English ? "Polski" : "English", Tag = "no-translate", ToolTip = "Język / Language",
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new(0, 0, 24, 24) };
        language.Click += (_, _) =>
        {
            Localization.Set(!Localization.English);
            language.Content = Localization.English ? "Polski" : "English";
        };
        root.Children.Add(language);
        dialog.Content = root;
        panel.Children.Add(new TextBlock { Text = "Połączenie z routerem", FontSize = 23, FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 12) });
        var draft = connectionDraft ?? login;
        // Port 8728 is the default API port: never show it, only a non-default port.
        var address = new TextBox { Text = Regex.Replace(draft.Address, @":8728$", "") };
        var user = new TextBox { Text = draft.User };
        var password = new PasswordBox { Password = draft.Password };
        var plainPassword = new TextBox { Text = draft.Password, Visibility = Visibility.Collapsed };
        panel.Children.Add(Caption("Adres routera (IP lub MAC)"));
        panel.Children.Add(address);
        panel.Children.Add(Caption("Użytkownik"));
        panel.Children.Add(user);
        panel.Children.Add(Caption("Hasło"));
        panel.Children.Add(password);
        panel.Children.Add(plainPassword);
        var options = new WrapPanel();
        var showPassword = new CheckBox { Content = "Pokaż hasło" };
        var savePassword = new CheckBox { Content = "Zapamiętaj hasło", IsChecked = remember };
        options.Children.Add(showPassword); options.Children.Add(savePassword); panel.Children.Add(options);
        showPassword.Checked += (_, _) => { plainPassword.Text = password.Password; password.Visibility = Visibility.Collapsed; plainPassword.Visibility = Visibility.Visible; };
        showPassword.Unchecked += (_, _) => { password.Password = plainPassword.Text; plainPassword.Visibility = Visibility.Collapsed; password.Visibility = Visibility.Visible; };
        // No interface picker here: chosen after "Połącz" only when RouterOS has more than one LTE interface.
        panel.Children.Add(Caption("Neighbors"));
        var list = new ListView { Height = 135, ItemContainerStyle = (Style)FindResource("ScanRow") };
        var view = new GridView();
        foreach (var (label, field, width) in new[] { ("Nazwa", "Name", 120d), ("Adres IP", "Address", 120d), ("Adres MAC", "Mac", 150d),
            ("Model", "Model", 100d), ("RouterOS", "Version", 70d) })
            view.Columns.Add(new GridViewColumn { Header = label, DisplayMemberBinding = new System.Windows.Data.Binding(field), Width = width });
        list.View = view; panel.Children.Add(list);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, 14, 0, 8) };
        var scan = new Button { Content = "Odśwież Neighbors" };
        var connect = new Button { Content = "Połącz", Style = (Style)FindResource("Primary"), IsDefault = true }; // Enter = Połącz
        var usbButton = new Button { Content = "Połącz z modemem po USB", Margin = new(14, 0, 0, 0),
            ToolTip = "Modem podłączony do tego komputera – komendy AT przez jego port COM" };
        row.Children.Add(scan); row.Children.Add(connect); row.Children.Add(usbButton); panel.Children.Add(row);
        // Status line sits right under the buttons and stays visible (the dialog used to cut it off).
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap, Style = (Style)FindResource("Caption"), FontSize = 13, Margin = new(0, 2, 0, 0) };
        panel.Children.Add(message);
        using var lifetime = new CancellationTokenSource();
        List<Neighbor> neighbors = [];
        list.PreviewMouseLeftButtonUp += (_, args) =>
        {
            if (list.SelectedItem is not Neighbor neighbor) return;
            var point = args.GetPosition(list);
            double start = view.Columns[0].ActualWidth + view.Columns[1].ActualWidth;
            address.Text = point.X >= start && point.X < start + view.Columns[2].ActualWidth
                ? neighbor.Mac : neighbor.Address;
        };
        bool scanning = false;
        async Task Scan()
        {
            if (scanning) return;
            scanning = true; scan.IsEnabled = false; message.Text = "Wyszukiwanie urządzeń MNDP…";
            try
            {
                var live = new System.Collections.ObjectModel.ObservableCollection<Neighbor>();
                list.ItemsSource = live;
                // Devices appear as they answer; the scan listens ~8 s like Winbox.
                neighbors = await RouterApi.Discover(lifetime.Token, neighbor => Dispatcher.Invoke(() => live.Add(neighbor)));
                list.ItemsSource = neighbors;
                message.Text = neighbors.Count > 0 ? $"Znaleziono {neighbors.Count} urządzeń." : "Brak odpowiedzi. Sprawdź MNDP na porcie LAN routera.";
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { message.Text = "Wykrywanie MNDP: " + error.Message; }
            finally { scanning = false; scan.IsEnabled = true; }
        }
        scan.Click += async (_, _) => await Scan();
        dialog.Loaded += async (_, _) => await Scan();
        savePassword.Unchecked += (_, _) =>
        {
            try { Credentials.Forget(Credentials.RouterTarget); remember = false; }
            catch (Win32Exception error) { message.Text = error.Message; savePassword.IsChecked = remember; }
        };
        async Task Connect()
        {
            if (!connect.IsEnabled || lifetime.IsCancellationRequested) return;
            connect.IsEnabled = false;
            string endpoint = address.Text.Trim();
            string displayEndpoint = ConnectionDisplayAddress(endpoint);
            if (Regex.IsMatch(endpoint, @"^(?:[\da-fA-F]{2}[:-]){5}[\da-fA-F]{2}$"))
            {
                var matches = neighbors.Where(n => n.Mac == endpoint.Replace("-", ":").ToUpperInvariant()).Select(n => n.Address).Distinct().ToList();
                if (matches.Count != 1) { message.Text = "Odśwież Neighbors, aby dopasować MAC do adresu IP API."; connect.IsEnabled = true; return; }
                endpoint = matches[0];
            }
            if (endpoint.StartsWith("0.0.0.0"))
            {
                message.Text = "To urządzenie nie ma adresu IP, a API RouterOS działa tylko po IP. Winbox łączy się po MAC własnym protokołem. "
                    + "Nadaj urządzeniu adres IP (np. DHCP client lub /ip address na porcie LAN) i połącz się po IP.";
                message.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
                connect.IsEnabled = true; return;
            }
            message.Text = RouterApi.IsComPort(endpoint) ? $"Łączenie z modemem USB na {endpoint.ToUpperInvariant()}…" : $"Łączenie z API {endpoint}…";
            var candidate = new RouterLogin(endpoint, user.Text.Trim(), showPassword.IsChecked == true ? plainPassword.Text : password.Password);
            try
            {
                using var api = await RouterApi.Connect(candidate, lifetime.Token);
                var found = await api.Command("/interface/lte/print", new() { [".proplist"] = ".id,name,disabled,running" }, lifetime.Token);
                string selected = "";
                var names = found.Select(item => item.GetValueOrDefault("name", "")).Where(n => n.Length > 0).ToList();
                if (names.Count > 1)
                {
                    message.Text = "Router ma kilka interfejsów LTE – wybierz jeden.";
                    selected = await PickInterface(names, connect, names.Contains(interfaceName) ? interfaceName : "") ?? "";
                    if (selected.Length == 0) { message.Text = "Nie wybrano interfejsu."; return; }
                }
                session?.Cancel();
                session = new();
                connected = false;
                interfaces = found;
                login = candidate;
                remember = savePassword.IsChecked == true;
                interfaceName = found.Any(item => item.GetValueOrDefault("name") == selected) ? selected : found.FirstOrDefault()?.GetValueOrDefault("name", "") ?? "";
                latest = []; supplemental = []; currentCell = null; currentLocation = null; plmn = ""; model = ""; foxconn = false;
                ShowNetworkMode(null);
                ClearReadings();
                Title = "kubuniu's MikroTik Modem Manager";
                if (remember)
                {
                    try { Credentials.Save(Credentials.RouterTarget, login); }
                    catch (Win32Exception error) { Status.Text = "Połączono. Windows nie zapisał hasła. " + error.Message; }
                }
                dialog.Close();
                connected = interfaceName.Length > 0;
                BandGroups.Children.Clear();
                bandControls.Clear();
                BandGroups.Children.Add(Caption(connected ? "Odczytywanie pasm AT…" : "Brak interfejsów LTE/5G."));
                Status.Text = connected ? "Połączono. Odczytywanie modemu…" : "Router nie udostępnia interfejsów LTE/5G.";
                UpdateControls();
                RouterSummary.Text = displayEndpoint;
                _ = ReadRouterDetails(candidate, displayEndpoint, session.Token);
                usbLink = "";
                if (RouterApi.IsComPort(candidate.Address))
                {
                    string comPort = candidate.Address.Trim().ToUpperInvariant();
                    _ = Task.Run(() => UsbLink.Describe(UsbModems.InstanceOf(comPort)) ?? "USB")
                        .ContinueWith(task => usbLink = task.Result, TaskScheduler.FromCurrentSynchronizationContext());
                }
                if (connected)
                {
                    _ = MonitorLoop(candidate, interfaceName, session.Token);
                    _ = ApnStatusLoop(candidate, interfaceName, session.Token);
                }
            }
            catch (OperationCanceledException) { if (!lifetime.IsCancellationRequested) message.Text = "Router nie odpowiedział w wymaganym czasie."; }
            catch (Exception error) { message.Text = error.Message; }
            finally { connect.IsEnabled = true; }
        }
        connect.Click += async (_, _) => await Connect();
        // USB: list one entry per modem (its AT port) found on this PC, then connect to the chosen COM port.
        usbButton.Click += (_, _) =>
        {
            List<UsbModemPort> modems;
            try { modems = UsbModems.Detect(); }
            catch (Exception error) { message.Text = "Wykrywanie portów COM: " + error.Message; return; }
            if (modems.Count == 0) { message.Text = "Nie wykryto modemu USB z portem COM. Sprawdź sterowniki modemu w Menedżerze urządzeń."; return; }
            // Same dark style as the refresh-interval menu (default WPF menu was white).
            var menu = new ContextMenu { PlacementTarget = usbButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
                Style = (Style)FindResource("RefreshIntervalMenu") };
            foreach (var modem in modems)
            {
                // Show manufacturer + model read from the modem (AT+CGMI / AT+CGMM) instead of the Windows port name.
                var item = new MenuItem { Header = $"Odczytywanie modelu… — {modem.Port}", Style = (Style)FindResource("RefreshIntervalItem") };
                _ = Task.Run(async () =>
                {
                    string? name = await UsbModems.Identify(modem.Port, lifetime.Token);
                    await Dispatcher.InvokeAsync(() => item.Header = $"{name ?? modem.Name} — {modem.Port}");
                });
                item.Click += async (_, _) =>
                {
                    address.Text = modem.Port;
                    await Connect();
                };
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        };
        list.MouseDoubleClick += async (_, args) =>
        {
            if (args.ChangedButton != MouseButton.Left || !connect.IsEnabled) return;
            if (args.OriginalSource is not DependencyObject source
                || ItemsControl.ContainerFromElement(list, source) is not ListViewItem { Content: Neighbor neighbor }) return;
            var point = args.GetPosition(list);
            double macStart = view.Columns[0].ActualWidth + view.Columns[1].ActualWidth;
            address.Text = point.X >= macStart && point.X < macStart + view.Columns[2].ActualWidth
                ? neighbor.Mac : neighbor.Address;
            args.Handled = true;
            await Connect();
        };
        dialog.Closed += (_, _) =>
        {
            connectionDraft = new(address.Text.Trim(), user.Text.Trim(), showPassword.IsChecked == true ? plainPassword.Text : password.Password);
            remember = savePassword.IsChecked == true;
            lifetime.Cancel();
        };
        dialog.ShowDialog();
        await Task.CompletedTask;
    }

    // Dark drop-down list under the given button; null when closed without a choice.
    private Task<string?> PickInterface(List<string> names, FrameworkElement anchor, string current)
    {
        var result = new TaskCompletionSource<string?>();
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            Style = (Style)FindResource("RefreshIntervalMenu") };
        foreach (string name in names)
        {
            var item = new MenuItem { Header = name, IsChecked = name == current, Style = (Style)FindResource("RefreshIntervalItem") };
            item.Click += (_, _) => result.TrySetResult(name);
            menu.Items.Add(item);
        }
        menu.Closed += (_, _) => Dispatcher.BeginInvoke(() => result.TrySetResult(null));
        menu.IsOpen = true;
        return result.Task;
    }

    private void ClearReadings()
    {
        foreach (var metric in metrics.Values) metric.Text = "—";
        PrimaryBand.Text = CarrierBands.Text = OperatorText.Text = ModelText.Text = CellText.Text = LocationText.Text = "—";
        ShowOperatorLogo("", "");
        MapButton.IsEnabled = false;
        ApnDetails.Children.Clear();
        ApnDetails.Children.Add(new TextBlock { Text = "—", Style = (Style)FindResource("Caption") });
    }

    private static string ConnectionDisplayAddress(string address)
    {
        if (RouterApi.IsComPort(address)) return address.Trim().ToUpperInvariant();
        if (Regex.IsMatch(address, @"^(?:[\da-fA-F]{2}[:-]){5}[\da-fA-F]{2}$"))
            return address.Replace("-", ":").ToUpperInvariant();
        return Uri.TryCreate("tcp://" + address, UriKind.Absolute, out var uri) ? uri.Host : address;
    }

    private async Task ReadRouterDetails(RouterLogin candidate, string displayEndpoint, CancellationToken token)
    {
        try
        {
            if (RouterApi.IsComPort(candidate.Address))
            {
                Title = "kubuniu's MikroTik Modem Manager @USB";
                RouterSummary.Text = $"Modem USB · {displayEndpoint}";
                return;
            }
            using var api = await RouterApi.Connect(candidate, token);
            var identity = (await api.Command("/system/identity/print", new() { [".proplist"] = "name" }, token)).FirstOrDefault();
            var resource = (await api.Command("/system/resource/print", new() { [".proplist"] = "version" }, token)).FirstOrDefault();
            if (token.IsCancellationRequested) return;
            string name = identity?.GetValueOrDefault("name", "") ?? "";
            Title = "kubuniu's MikroTik Modem Manager" + (name.Length > 0 ? " @" + name : "");
            RouterSummary.Text = $"{name} · RouterOS {resource?.GetValueOrDefault("version", "—")} · {displayEndpoint}";
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (!token.IsCancellationRequested) RouterSummary.Text = displayEndpoint; }
    }

    private const string Fm350Apn = "internet";

    private async Task Fm350Connect(string port, CancellationToken token)
    {
        void Show(string text) => Dispatcher.Invoke(() => { if (!token.IsCancellationRequested) Status.Text = "FM350: " + text; });
        try
        {
            var modem = await SerialModem.Acquire(port, token);
            try
            {
                // Every pick of the modem in the USB list restarts the whole connection (like a fresh Fibocom Connect run).
                var ip = await Fm350.Initialize(modem, Fm350Apn, Show, token);
                Show("konfiguracja karty sieciowej Windows (potwierdź w oknie UAC)…");
                await Fm350.ConfigureWindows(UsbModems.ContainerOf(port), ip, token);
                Dispatcher.Invoke(() => { if (!token.IsCancellationRequested && Status.Text.StartsWith("FM350:")) Status.Text = ""; });
            }
            finally { modem.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Show(error.Message); }
    }

    private async Task MonitorLoop(RouterLogin candidate, string name, CancellationToken token)
    {
        bool initialized = false, fm350Started = false;
        string usbModem = "";
        var usbChecked = Stopwatch.StartNew();
        bool usbTried = false;
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var api = await RouterApi.Connect(candidate, token);
                // Modem name from the USB device list (System → Resources → Hardware), e.g. "Fibocom Wireless Inc. L850-GL".
                while (!token.IsCancellationRequested)
                {
                    // Read (and until found, re-read every 15 s) the modem name from the USB device list.
                    if (usbModem.Length == 0 && (!usbTried || usbChecked.Elapsed.TotalSeconds > 15))
                    {
                        usbTried = true; usbChecked.Restart();
                        try { usbModem = await Modem.ReadUsbModem(api, token); }
                        catch (Exception error) when (error is not OperationCanceledException and not IOException) { }
                    }
                    var started = Stopwatch.StartNew();
                    // Modem state only from AT commands (no RouterOS /interface/lte/monitor).
                    Dictionary<string, string> data;
                    await atGate.WaitAsync(token);
                    try { data = await AtSignal.ReadStatus(api, name, candidate.Address, token); }
                    finally { atGate.Release(); }
                    if (token.IsCancellationRequested) return;
                    model = Modem.IdentifyModel(data, model, usbModem); foxconn = Modem.IsFoxconn(new(data) { ["model"] = model + " " + usbModem + " " + data.GetValueOrDefault("model", "") });
                    // Fibocom FM350-GL on USB: bring up the data connection like Fibocom Connect (once per session).
                    if (!fm350Started && RouterApi.IsComPort(candidate.Address) && Modem.IsFm350(model))
                    { fm350Started = true; _ = Fm350Connect(candidate.Address.Trim().ToUpperInvariant(), token); }
                    if (foxconn && new[] { "current-cellid", "nr-cellid" }.All(key =>
                        !data.ContainsKey(key) || !supplemental.ContainsKey(key) || data[key] == supplemental[key]))
                        foreach (var (key, value) in supplemental) if (!data.ContainsKey(key) || data[key].Length == 0) data[key] = value;
                    // Signal parameters from the AT signal loop.
                    foreach (var (key, value) in atSignal) data[key] = value;
                    latest = data;
                    Render(data);
                    if (!initialized)
                    {
                        initialized = true;
                        // Bands first: they take the AT gate before the signal / temperature loops start polling.
                        _ = LoadBands(candidate, name, token);
                        _ = SignalLoop(candidate, name, token);
                        _ = TemperatureLoop(candidate, name, token);
                    }
                    // Operator / registration change rarely (cached 3 s): the signal itself comes from SignalLoop.
                    int monitorInterval = Math.Max(refreshIntervalMs, 1000);
                    double remaining = monitorInterval - started.Elapsed.TotalMilliseconds;
                    if (remaining > 0)
                    {
                        using var delay = CancellationTokenSource.CreateLinkedTokenSource(token);
                        refreshDelay = delay;
                        try { await Task.Delay(TimeSpan.FromMilliseconds(remaining), delay.Token); }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                        finally { if (ReferenceEquals(refreshDelay, delay)) refreshDelay = null; }
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                if (token.IsCancellationRequested) return;
                supplemental = []; atSignal = [];
                currentCell = null; currentLocation = null;
                ClearReadings();
                Status.Text = "Odczyt przerwany. Ponawiam połączenie. " + error.Message;
                try { await Task.Delay(1000, token); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private void Render(Dictionary<string, string> data)
    {
        foreach (var (key, view) in metrics)
        {
            if (key == "temperature") continue;
            string value = data.GetValueOrDefault(key, "—");
            if (view.Text != value)
            {
                view.Text = value;
                view.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1, TimeSpan.FromMilliseconds(120)));
            }
        }
        PrimaryBand.Text = data.GetValueOrDefault("primary-band", "—");
        CarrierBands.Text = Modem.FormatCa(data.GetValueOrDefault("ca-band", "—"));
        ShowOperatorLogo(data.GetValueOrDefault("current-operator", ""), data.GetValueOrDefault("plmn", plmn));
        OperatorText.Text = Regex.Replace(data.GetValueOrDefault("current-operator", "—"), @"^(.+?)\s+\1$", "$1") /* "Orange Orange" → "Orange" */ + "\n"
            + data.GetValueOrDefault("data-class", data.GetValueOrDefault("access-technology", "—"));
        ModelText.Text = model.Length > 0 ? model : "—";
        CellText.Text = $"Cell ID {data.GetValueOrDefault("current-cellid", "—")}\nPCI {data.GetValueOrDefault("phy-cellid", "—")} · {(RouterApi.IsComPort(login.Address) && usbLink.Length > 0 ? usbLink : interfaceName)}";
        UpdateControls();
        var identity = LocationService.Identify(data, plmn);
        if (identity != currentCell)
        {
            currentCell = identity;
            currentLocation = null;
            MapButton.IsEnabled = false;
            LocationText.Text = identity is null ? "Brak identyfikatora komórki." : "Ustalam lokalizację…";
            locationDue = DateTimeOffset.UtcNow.AddSeconds(1);
        }
        if (identity is not null && !locationRunning && DateTimeOffset.UtcNow >= locationDue && session is not null)
            _ = Locate(identity, login, interfaceName, session.Token);
        if (Status.Text.StartsWith("Odczyt przerwany")) Status.Text = "Wznowiono odczyty modemu.";
    }

    private async Task SignalLoop(RouterLogin candidate, string name, CancellationToken token)
    {
        RouterApi? api = null;
        int failures = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var started = Stopwatch.StartNew();
                int pause = refreshIntervalMs; // as fast as the chosen interval (no 1 s floor)
                try
                {
                    await atGate.WaitAsync(token);
                    try
                    {
                        api ??= await RouterApi.Connect(candidate, token);
                        var values = await AtSignal.Read(api, name, model, foxconn, token);
                        if (token.IsCancellationRequested) return;
                        failures = 0;
                        atSignal = values;
                        ShowSignalSource();
                        if (values.Count == 0) pause = Math.Max(refreshIntervalMs, 2000);
                        else
                        {
                            var merged = new Dictionary<string, string>(latest);
                            foreach (var (key, value) in values) merged[key] = value;
                            latest = merged; Render(merged);
                        }
                    }
                    finally { atGate.Release(); }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception)
                {
                    api?.Dispose(); api = null;
                    if (++failures >= 3) { atSignal = []; ShowSignalSource(); }
                }
                double remaining = pause - started.Elapsed.TotalMilliseconds;
                if (remaining > 0)
                {
                    using var delay = CancellationTokenSource.CreateLinkedTokenSource(token);
                    signalDelay = delay;
                    try { await Task.Delay(TimeSpan.FromMilliseconds(remaining), delay.Token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { } // interval changed
                    catch (OperationCanceledException) { return; }
                    finally { if (ReferenceEquals(signalDelay, delay)) signalDelay = null; }
                }
            }
        }
        finally { api?.Dispose(); }
    }

    private void ShowSignalSource()
    {
        foreach (string key in AtSignal.Keys)
            if (metrics.TryGetValue(key, out var view))
                view.ToolTip = atSignal.ContainsKey(key) ? "Odczyt z komend AT" : "Modem nie podał tej wartości w AT";
    }

    private async Task TemperatureLoop(RouterLogin candidate, string name, CancellationToken token)
    {
        metrics["temperature"].ToolTip = null;
        if (Modem.IsR11e(model))
        {
            metrics["temperature"].ToolTip = "Brak udokumentowanej komendy temperatury AT dla tego profilu.";
            return;
        }
        RouterApi? api = null;
        try
        {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await atGate.WaitAsync(token);
                try
                {
                    api ??= await RouterApi.Connect(candidate, token);
                    string output = await api.At(name, foxconn ? "AT^TEMP?" : Modem.IsTelit(model) ? "AT#TEMPSENS=2" : Modem.IsL850(model) ? "AT+MTSM=1" : Modem.IsFm350(model) ? "AT+GTSENRDTEMP=1" : "AT+QTEMP", token, true);
                    if (token.IsCancellationRequested) return;
                    metrics["temperature"].Text = Modem.IsTelit(model) ? TelitModem.ParseTemperature(output)
                        : Modem.IsL850(model) ? FibocomL850.ParseTemperature(output)
                        : Modem.IsFm350(model) ? Fm350.ParseTemperature(output) : Modem.ParseTemperature(output, foxconn);
                    if (foxconn)
                    {
                        // T77W968: AT^DEBUG? is already polled by SignalLoop every second.
                        Dictionary<string, string> additional = Modem.IsT77W968(model) ? new() : Modem.ParseDebug(await api.At(name, "AT^DEBUG?", token, true));
                        foreach (var (key, value) in Modem.ParseCa(await api.At(name, "AT^CA_INFO?", token, true))) additional[key] = value;
                        if (!token.IsCancellationRequested && new[] { "current-cellid", "nr-cellid" }.All(key =>
                            !latest.ContainsKey(key) || !additional.ContainsKey(key) || latest[key] == additional[key]))
                        {
                            supplemental = additional;
                            var merged = new Dictionary<string, string>(additional);
                            foreach (var pair in latest) if (pair.Value.Length > 0) merged[pair.Key] = pair.Value;
                            latest = merged; Render(merged);
                        }
                    }
                }
                finally { atGate.Release(); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception) { api?.Dispose(); api = null; if (!token.IsCancellationRequested) metrics["temperature"].Text = "—"; }
            try { await Task.Delay(10000, token); } catch (OperationCanceledException) { return; }
        }
        }
        finally { api?.Dispose(); }
    }

    private async void RefreshBands(object sender, RoutedEventArgs e)
    {
        if (session is not null) await LoadBands(login, interfaceName, session.Token);
    }
    private async Task LoadBands(RouterLogin candidate, string name, CancellationToken token)
    {
        if (operationBusy) return;
        operationBusy = true; UpdateControls();
        try
        {
            await atGate.WaitAsync(token);
            try
            {
                using var api = await RouterApi.Connect(candidate, token);
                var settings = await Modem.ReadBands(api, name, foxconn, model, token);
                if (token.IsCancellationRequested) return;
                ShowBands(settings);
                try { ShowNetworkMode(await NetworkMode.Read(api, name, model, token)); }
                catch (InvalidOperationException) { ShowNetworkMode(null); }
                Status.Text = settings.Count > 0 ? "Odświeżanie sygnału · interwał" : "Firmware nie udostępnił ustawień pasm AT.";
            }
            finally { atGate.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { if (!token.IsCancellationRequested) Status.Text = "Pasma AT: " + error.Message; }
        finally { operationBusy = false; UpdateControls(); }
    }

    private void ShowBands(List<BandSetting> settings)
    {
        settings = settings.Where(setting => setting.Title != "5G SA").ToList();
        if (Modem.IsLteOnly(model)) settings = settings.Where(setting => setting.Prefix == "B").ToList();
        BandGroups.Children.Clear(); bandControls.Clear(); editedGroups.Clear();
        if (settings.Count == 0) BandGroups.Children.Add(Caption("Odczyt pasm AT niedostępny."));
        foreach (var setting in settings)
        {
            BandGroups.Children.Add(new TextBlock { Text = "Pasma " + setting.Title, FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 9) });
            var wrap = new WrapPanel();
            var checks = new Dictionary<int, CheckBox>();
            // No "Auto" option: the bands the modem has enabled right now are ticked.
            CheckBox? auto = null;
            var filter = setting.Prefix == "B" ? Modem.PolishLte : Modem.PolishNr;
            foreach (int band in setting.Current.Union(setting.Available).Where(filter.Contains).Order())
            {
                var check = new CheckBox { Content = setting.Prefix + band, IsChecked = setting.Current.Contains(band) };
                check.Click += (_, _) => editedGroups.Add(setting.Key);
                checks[band] = check; wrap.Children.Add(check);
            }
            BandGroups.Children.Add(wrap);
            bandControls[setting.Key] = (setting, checks, auto);
        }
    }

    private async void SaveBands(object sender, RoutedEventArgs e)
    {
        if (session is null || operationBusy) return;
        var changes = new Dictionary<string, HashSet<int>>();
        foreach (string key in editedGroups)
        {
            var group = bandControls[key];
            var desired = group.Auto?.IsChecked == true ? group.Setting.Defaults :
                group.Checks.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key).ToHashSet();
            if (desired.Count == 0) { Status.Text = "Wybierz co najmniej jedno pasmo " + group.Setting.Title + "."; return; }
            if (!desired.SetEquals(group.Setting.Current)) changes[key] = desired;
        }
        if (changes.Count == 0) { Status.Text = "Ustawienia pasm są już aktualne."; return; }
        var token = session.Token; var candidate = login; string name = interfaceName;
        operationBusy = true; UpdateControls(); Status.Text = "Zapisywanie pasm AT…";
        try
        {
            await atGate.WaitAsync(token);
            try
            {
                using var api = await RouterApi.Connect(candidate, token);
                await Modem.WriteBands(api, name, foxconn, model, changes, token);
                var verified = await Modem.ReadBands(api, name, foxconn, model, token);
                if (token.IsCancellationRequested) return;
                ShowBands(verified);
                bool match = changes.All(pair => verified.Any(b => b.Key == pair.Key && (b.Current.SetEquals(pair.Value)
                    || b.Defaults.Count > 0 && b.Current.SetEquals(b.Defaults) && pair.Value.IsSupersetOf(b.Defaults)))); // Auto: refused bands skipped
                Status.Text = match ? "Zapisano i potwierdzono ustawienia pasm." : "Modem potwierdził komendę. Odczyt nie potwierdził wszystkich pasm.";
            }
            finally { atGate.Release(); }
        }
        catch (Exception error) { if (!token.IsCancellationRequested) Status.Text = "Sprawdź stan modemu po zmianie. " + error.Message; }
        finally { operationBusy = false; UpdateControls(); }
    }

    private async Task Locate(CellIdentity cell, RouterLogin candidate, string name, CancellationToken token)
    {
        locationRunning = true;
        try
        {
            var resolved = cell;
            if (resolved.Plmn.Length == 0)
            {
                await atGate.WaitAsync(token);
                try
                {
                    using var api = await RouterApi.Connect(candidate, token);
                    string code = await LocationService.ReadPlmn(api, name, foxconn, token);
                    resolved = cell with { Plmn = code };
                    if (!token.IsCancellationRequested && currentCell == cell) plmn = code;
                }
                finally { atGate.Release(); }
            }
            await locationGate.WaitAsync(token);
            BtsLocation result;
            try { result = await locations.Lookup(resolved, token); }
            finally { locationGate.Release(); }
            if (token.IsCancellationRequested || currentCell is null || currentCell.Cell != cell.Cell || currentCell.Radio != cell.Radio
                || currentCell.Tac != cell.Tac || currentCell.Plmn.Length > 0 && currentCell.Plmn != resolved.Plmn) return;
            currentLocation = result;
            string coordinates = result.Latitude.HasValue
                ? FormattableString.Invariant($"\n{result.Latitude:0.00000}, {result.Longitude:0.00000}") : "";
            LocationText.Text = (cell.Nsa ? "Kotwica LTE (5G NSA)" : "Komórka " + cell.Radio) + "\n" + result.Description + coordinates;
            MapButton.IsEnabled = result.Latitude.HasValue;
            locationDue = resolved.Plmn.Length == 0 ? DateTimeOffset.UtcNow.AddSeconds(30) : DateTimeOffset.MaxValue;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested) { LocationText.Text = "Lokalizacja: " + error.Message; locationDue = DateTimeOffset.UtcNow.AddMinutes(1); }
        }
        finally { locationRunning = false; }
    }
    private void OpenMap(object sender, RoutedEventArgs e)
    {
        if (currentLocation is not { Latitude: { } lat, Longitude: { } lon }) return;
        Process.Start(new ProcessStartInfo(FormattableString.Invariant($"https://btsearch.pl/#map=16.00/{lat:0.000000}/{lon:0.000000}")) { UseShellExecute = true });
    }

    private void OpenScanner(object sender, RoutedEventArgs e)
    {
        if (session is null || !connected) return;
        var candidate = login;
        string name = interfaceName;
        bool isFoxconn = foxconn;
        var sessionToken = session.Token;
        var window = new ScanWindow(async (report, scanToken) =>
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(scanToken, sessionToken);
            var token = lifetime.Token;
            if (CellScanner.Serving(latest) is { } serving) report(serving);
            var notes = new List<string>();
            operationBusy = true; UpdateControls();
            try
            {
                await atGate.WaitAsync(token);
                try
                {
                    using var api = await RouterApi.Connect(candidate, token);
                    List<RadioCell> rows;
                    if (Modem.IsR11e(model)) rows = [];
                    else if (Modem.IsFm350(model)) rows = CellScanner.ParseFm350(await api.At(name, "AT+GTCCINFO?", token, true));
                    else if (Modem.IsL850(model))
                    {
                        rows = CellScanner.ParseL850Ca(await api.At(name, "AT+GTCAINFO?", token, true));
                        var neighbours = CellScanner.ParseL850(await api.At(name, "AT+XMCI=4", token, true)); // only on firmware with XMCI
                        rows = [.. rows, .. neighbours.Where(cell => !cell.Serving)];
                    }
                    else if (Modem.IsT77W968(model))
                    {
                        rows = CellScanner.ParseFoxconnDebug(await api.At(name, "AT^DEBUG?", token, true));
                        foreach (var cell in rows) report(cell);
                        string rsrp = await api.At(name, "AT+VZWRSRP?", token, true);
                        string rsrq = await api.At(name, "AT+VZWRSRQ?", token, true);
                        rows = [.. rows, .. CellScanner.ParseFoxconn(rsrp, rsrq)];
                    }
                    else if (Modem.IsTelitLm(model))
                    {
                        rows = CellScanner.ParseTelitLm(await api.At(name, "AT#CAINFO?", token, true));
                        foreach (var cell in rows) report(cell);
                        rows = [.. rows, .. CellScanner.ParseFoxconn(await api.At(name, "AT+VZWRSRP?", token, true),
                            await api.At(name, "AT+VZWRSRQ?", token, true))];
                    }
                    else if (isFoxconn || Modem.IsTelit(model))
                    {
                        string rsrp = await api.At(name, (Modem.IsT77W968(model) || Modem.IsTelit(model)) ? "AT+VZWRSRP?" : "AT$QCRSRP?", token, true);
                        string rsrq = await api.At(name, (Modem.IsT77W968(model) || Modem.IsTelit(model)) ? "AT+VZWRSRQ?" : "AT$QCRSRQ?", token, true);
                        rows = CellScanner.ParseFoxconn(rsrp, rsrq);
                    }
                    else
                    {
                        string output = await api.At(name, """AT+QENG="neighbourcell" """.Trim(), token, true);
                        rows = CellScanner.ParseQuectel(output);
                    }
                    foreach (var cell in rows) report(cell);
                    notes.Add(Modem.IsR11e(model) ? "R11e nie ma komendy AT do skanu sąsiednich komórek."
                        : rows.Count > 0 ? $"AT: {rows.Count} pomiarów." : "AT nie zwróciło listy sąsiadów.");
                }
                catch (InvalidOperationException error) { notes.Add("AT: " + error.Message); }
                finally { atGate.Release(); }

                notes.Add("Liczba komórek i dostępne metryki zależą od modemu, firmware oraz sieci.");
                return string.Join(" ", notes);
            }
            finally { operationBusy = false; UpdateControls(); }
        }) { Owner = this };
        window.CellLockRequested += cell => ShowCellLock(window, cell);
        StyleWindow(window);
        window.SourceInitialized += (_, _) => StyleWindow(window);
        window.ShowDialog();
    }
    private async void EditBtsKey(object sender, RoutedEventArgs e)
    {
        var panel = new StackPanel { Margin = new Thickness(22) };
        var dialog = new Window { Owner = this, Title = "Klucz API BTSearch.pl", Width = 430,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Background,
            Foreground = Foreground, Content = panel };
        panel.Children.Add(new TextBlock { Text = locations.ApiKey.Length == 0
            ? "Wpisz klucz API z BTSearch.pl" : "Klucz zapisany. Wpisz nowy, aby go zastąpić." });
        var input = new PasswordBox { Padding = new Thickness(8), Margin = new Thickness(0,12,0,8),
            Background = Brushes.White, Foreground = Brushes.Black, MaxLength = 2048 };
        panel.Children.Add(input);
        panel.Children.Add(new TextBlock { Text = "Klucz zostanie zapisany w Menedżerze poświadczeń Windows.",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.8 });
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0,18,0,0) };
        panel.Children.Add(row);
        var remove = new Button { Content = "Usuń klucz", IsEnabled = locations.ApiKey.Length > 0 };
        var cancel = new Button { Content = "Anuluj", IsCancel = true, Margin = new Thickness(8,0,8,0) };
        var save = new Button { Content = "Zapisz", IsDefault = true, IsEnabled = false };
        row.Children.Add(remove);
        row.Children.Add(cancel);
        row.Children.Add(save);
        input.PasswordChanged += (_, _) => save.IsEnabled = Regex.IsMatch(input.Password.Trim(), @"^[!-~]+$");
        dialog.Loaded += (_, _) => input.Focus();
        string key = "";
        save.Click += (_, _) => { key = input.Password.Trim(); dialog.DialogResult = true; };
        remove.Click += (_, _) =>
        {
            if (MessageBox.Show(dialog, "Usunąć zapisany klucz BTSearch?", dialog.Title,
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                dialog.DialogResult = true;
        };
        if (dialog.ShowDialog() != true) return;
        input.Clear();
        await locationGate.WaitAsync();
        try
        {
            if (key.Length == 0) Credentials.Forget(Credentials.BtsTarget);
            else Credentials.Save(Credentials.BtsTarget, new("btsearch.pl", "BTSearch", key));
            locations.ApiKey = key;
            currentCell = null;
            Status.Text = key.Length == 0 ? "Usunięto klucz BTSearch." : "Zapisano klucz BTSearch.";
            if (connected) Render(latest);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        { MessageBox.Show(this, ex.Message, dialog.Title); }
        finally { locationGate.Release(); }
    }

    private async void ImportNtm(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Filter = "Baza NetMonster (*.ntm)|*.ntm", Title = "Wczytaj bazę NetMonster" };
        if (picker.ShowDialog(this) != true) return;
        await locationGate.WaitAsync();
        try
        {
            int count = await Task.Run(() => locations.Import(picker.FileName));
            Directory.CreateDirectory(Path.GetDirectoryName(preference)!);
            await File.WriteAllTextAsync(preference, picker.FileName);
            NtmStatus.Text = $"{Path.GetFileName(picker.FileName)} · {count:N0} komórek";
            currentCell = null;
            if (connected) Render(latest);
        }
        catch (Exception error) { NtmStatus.Text = error.Message; }
        finally { locationGate.Release(); }
    }

    private void OpenCellLock(object sender, RoutedEventArgs e) => ShowCellLock(this);

    private void ShowCellLock(Window owner, RadioCell? selected = null)
    {
        if (session is null) return;
        var token = session.Token; var candidate = login; string name = interfaceName; bool isFoxconn = foxconn;
        string selectedModel = model;
        bool lteOnly = !Modem.SupportsNrLock(selectedModel), is968 = Modem.IsT77W968(selectedModel);
        if (selected?.Technology == "NR" && lteOnly)
        {
            MessageBox.Show(owner, "Ten profil udostępnia cell lock LTE. Wybierz komórkę LTE, np. kotwicę połączenia 5G NSA.", "Cell lock");
            return;
        }
        var window = new Window { Title = "Cell lock", Width = 540, Height = 780, Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        StyleWindow(window);
        window.SourceInitialized += (_, _) => StyleWindow(window);
        var panel = new StackPanel { Margin = new(24) }; window.Content = panel;
        panel.Children.Add(new TextBlock { Text = "Blokada komórki", FontSize = 23, FontWeight = FontWeights.SemiBold });
        var mode = new ComboBox { ItemsSource = lteOnly ? new[] { "LTE" } : new[] { "LTE", "5G SA" }, SelectedIndex = 0, Padding = new(8), Margin = new(0, 15, 0, 8) };
        panel.Children.Add(mode);
        TextBox Field(string label, string initial = "")
        {
            panel.Children.Add(Caption(label)); var field = new TextBox { Text = initial }; panel.Children.Add(field); return field;
        }
        var channel = Field("EARFCN / NR-ARFCN"); var pci = Field("PCI");
        var scs = Field("SCS dla 5G (kHz)", "30"); var band = Field("Numer pasma 5G", "78");
        scs.IsEnabled = band.IsEnabled = false;
        mode.SelectionChanged += (_, _) => scs.IsEnabled = band.IsEnabled = mode.SelectedIndex == 1;
        if (selected is not null)
        {
            channel.Text = selected.Channel;
            pci.Text = selected.Pci;
            mode.SelectedIndex = !lteOnly && selected.Technology == "NR" ? 1 : 0;
            if (mode.SelectedIndex == 1)
            {
                var bands = Regex.Matches(selected.Band, @"n(\d+)", RegexOptions.IgnoreCase)
                    .Select(match => match.Groups[1].Value).Distinct().ToArray();
                band.Text = bands.Length == 1 ? bands[0] : "";
                scs.Text = "";
            }
            panel.Children.Add(new TextBlock { Text = $"Wybrano: {selected.Technology} {selected.Band} · kanał {selected.Channel} · PCI {selected.Pci}\n"
                + (mode.SelectedIndex == 1 ? "Blokada NR dotyczy 5G SA. Uzupełnij pasmo i SCS zgodnie z komórką." : "Kliknij Ustaw, aby zablokować tę komórkę."),
                TextWrapping = TextWrapping.Wrap, Style = (Style)FindResource("Caption"), Margin = new(0, 10, 0, 0) });
        }
        var actions = new WrapPanel { Margin = new(0, 12, 0, 12) }; panel.Children.Add(actions);
        var output = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Height = 150,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(output);
        var operations = new List<(string, string)> { ("Odczytaj", "read"), ("Ustaw", "set"), ("Zdejmij", "clear") };
        if (!isFoxconn && !lteOnly) operations.Add(("Zdejmij LTE + 5G", "clear_all"));
        if (is968) operations.Insert(2, ("Ustaw tylko EARFCN", "set_earfcn"));
        foreach (var (label, action) in operations)
        {
            var button = new Button { Content = label };
            actions.Children.Add(button);
            button.Click += async (_, _) =>
            {
                bool nr = mode.SelectedIndex == 1;
                int frequency = 0, cell = 0, spacing = 30, number = 78;
                if (action == "set" && (!int.TryParse(channel.Text, out frequency) || !int.TryParse(pci.Text, out cell)
                    || nr && (!int.TryParse(scs.Text, out spacing) || !int.TryParse(band.Text, out number))))
                { output.Text = "Podaj prawidłowe liczby."; return; }
                if (action == "set_earfcn" && !int.TryParse(channel.Text, out frequency))
                { output.Text = "Podaj prawidłowy EARFCN."; return; }
                if (action == "set" && nr && latest.GetValueOrDefault("data-class", latest.GetValueOrDefault("access-technology", "")).Contains("NSA", StringComparison.OrdinalIgnoreCase))
                {
                    output.Text = "Połączenie działa w 5G NSA. QNWLOCK dla 5G dotyczy SA. Wybierz komórkę LTE (kotwicę), aby zablokować połączenie NSA.";
                    return;
                }
                output.Text = "Oczekiwanie na dostęp do modemu…";
                actions.IsEnabled = false; mode.IsEnabled = false; operationBusy = true; UpdateControls();
                try
                {
                    await atGate.WaitAsync(token);
                    try
                    {
                        using var api = await RouterApi.Connect(candidate, token);
                        output.Text = "Wysyłanie komendy AT i sprawdzanie odpowiedzi…";
                        string value = action == "clear_all" ? await QuectelCellLock.ClearAll(api, name, token)
                            : await Modem.CellLock(api, name, isFoxconn, nr, action, frequency, cell, spacing, number, token, selectedModel, candidate);
                        output.Text = value == "0" ? (is968 ? "Brak zapisanej blokady." : "Blokada wyłączona.") : "Odpowiedź modemu\n" + value;
                        if (isFoxconn && action != "read") output.Text += is968 ? "\nZapis potwierdzony. Kliknij Restart modemu, aby zastosować zmianę." : "\nZmiana może wymagać restartu modemu.";
                    }
                    finally { atGate.Release(); }
                }
                catch (Exception error) { output.Text = error.Message; }
                finally { actions.IsEnabled = true; mode.IsEnabled = true; operationBusy = false; UpdateControls(); }
            };
        }
        if (is968)
        {
            var restart = new Button { Content = "Restart modemu" }; actions.Children.Add(restart);
            restart.Click += async (_, _) =>
            {
                actions.IsEnabled = false; operationBusy = true; UpdateControls();
                try
                {
                    await atGate.WaitAsync(token);
                    try
                    {
                        using var api = await RouterApi.Connect(candidate, token);
                        await api.At(name, "AT+RESET", token, true);
                        output.Text = "Wysłano restart modemu. Poczekaj na ponowną rejestrację w sieci.";
                    }
                    finally { atGate.Release(); }
                }
                catch (Exception error) { output.Text = "Sprawdź stan modemu po restarcie. " + error.Message; }
                finally { actions.IsEnabled = true; operationBusy = false; UpdateControls(); }
            };
        }
        window.ShowDialog();
    }
}
