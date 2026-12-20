using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;

namespace MikroTikPanel;

// Polish / English UI. The program is written in Polish; in English mode every open window is swept a few times
// per second and Polish texts (labels, buttons, tooltips, menu items, status messages, errors) are replaced with
// their English version. Switching back to Polish restores the original texts, so no restart is needed.
public static class Localization
{
    private static readonly string Store = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Panel MikroTik", "language.txt");
    private static readonly ConditionalWeakTable<object, Dictionary<string, (string Original, string Translated)>> Done = new();
    private static readonly Dictionary<string, string> Cache = [];
    private static DispatcherTimer? timer;

    public static bool English { get; private set; }

    public static void Start()
    {
        try { English = File.Exists(Store) ? File.ReadAllText(Store).Trim() == "en" : CultureInfo.CurrentUICulture.TwoLetterISOLanguageName != "pl"; }
        catch (Exception) { English = false; }
        if (timer is not null) return;
        timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += (_, _) => Sweep();
        timer.Start();
        Sweep();
    }

    public static void Set(bool english)
    {
        English = english;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Store)!);
            File.WriteAllText(Store, english ? "en" : "pl");
        }
        catch (Exception) { }
        Sweep();
    }

    private static void Sweep()
    {
        if (Application.Current is null) return;
        foreach (Window window in Application.Current.Windows) Visit(window);
    }

    private static void Visit(DependencyObject node)
    {
        Apply(node);
        if (node is FrameworkElement { ContextMenu: { } menu }) VisitItems(menu);
        if (node is Visual or System.Windows.Media.Media3D.Visual3D)
        {
            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++) Visit(VisualTreeHelper.GetChild(node, i));
        }
    }

    // Menu items of closed context menus are not in the visual tree.
    private static void VisitItems(ItemsControl items)
    {
        Apply(items);
        foreach (object item in items.Items)
            if (item is ItemsControl child) VisitItems(child);
            else if (item is DependencyObject other) Apply(other);
    }

    private static void Apply(DependencyObject node)
    {
        switch (node)
        {
            case Window window:
                Handle(window, "title", window.Title, value => window.Title = value);
                break;
            case TextBlock text when !BindingOperations.IsDataBound(text, TextBlock.TextProperty) && text.Inlines.Count <= 1:
                Handle(text, "text", text.Text, value => text.Text = value);
                break;
            case HeaderedItemsControl headered when headered.Header is string header:
                Handle(headered, "header", header, value => headered.Header = value);
                break;
            case HeaderedContentControl headered when headered.Header is string header:
                Handle(headered, "header", header, value => headered.Header = value);
                break;
            case ListView { View: GridView grid }:
                foreach (var column in grid.Columns)
                    if (column.Header is string title) Handle(column, "header", title, value => column.Header = value);
                break;
            case DataGrid table:
                foreach (var column in table.Columns)
                    if (column.Header is string title) Handle(column, "header", title, value => column.Header = value);
                break;
        }
        if (node is ContentControl control and not Window && control.Content is string content
            && !BindingOperations.IsDataBound(control, ContentControl.ContentProperty) && control.Tag as string != "no-translate")
            Handle(control, "content", content, value => control.Content = value);
        if (node is FrameworkElement element && element.ToolTip is string tip)
            Handle(element, "tooltip", tip, value => element.ToolTip = value);
    }

    private static void Handle(object owner, string property, string current, Action<string> set)
    {
        var done = Done.GetOrCreateValue(owner);
        if (done.TryGetValue(property, out var record))
        {
            if (record.Translated == current)
            {
                if (!English) { set(record.Original); done.Remove(property); }
                return;
            }
            done.Remove(property); // text changed since: translate the new one
        }
        if (!English || current.Length == 0) return;
        string translated = Translate(current);
        if (translated == current) return;
        done[property] = (current, translated);
        set(translated);
    }

    public static string Translate(string text)
    {
        if (!English || text.Length == 0 || !text.Any(char.IsLetter)) return text;
        if (Cache.TryGetValue(text, out var hit)) return hit;
        string result;
        if (Exact.TryGetValue(text.Trim(), out var exact)) result = text.Replace(text.Trim(), exact);
        else
        {
            result = text;
            foreach (var (pattern, replacement) in Patterns) result = pattern.Replace(result, replacement);
            foreach (var (polish, english) in Phrases) if (result.Contains(polish, StringComparison.Ordinal)) result = result.Replace(polish, english);
        }
        if (Cache.Count > 5000) Cache.Clear();
        Cache[text] = result;
        return result;
    }

    // Whole texts (short labels, buttons, column headers).
    private static readonly Dictionary<string, string> Exact = new()
    {
        ["Restart modemu"] = "Restart modem",
        ["Restartowanie…"] = "Restarting…",
        ["Połączenie…"] = "Connection…",
        ["Sygnał i temperatura"] = "Signal and temperature",
        ["Temp. modemu"] = "Modem temp.",
        ["Pasmo podstawowe"] = "Primary band",
        ["Agregacja (CA)"] = "Carrier aggregation (CA)",
        ["Tryb sieci"] = "Network mode",
        ["Tylko LTE"] = "LTE only",
        ["Wybór pasm"] = "Band selection",
        ["Odśwież"] = "Refresh",
        ["Zapisz pasma"] = "Save bands",
        ["Połączenie mobilne"] = "Mobile connection",
        ["Operator / technologia"] = "Operator / technology",
        ["Komórka i interfejs"] = "Cell and interface",
        ["Lokalizacja BTS"] = "Cell tower location",
        ["Otwórz mapę ↗"] = "Open map ↗",
        ["Wczytaj NetMonster .ntm"] = "Load NetMonster .ntm",
        ["Lista supportowanych modemów"] = "Supported modems",
        ["Sterowanie modemem LTE / 5G"] = "LTE / 5G modem control",
        ["Dozwolony"] = "Allowed",
        ["Zablokowany"] = "Blocked",
        ["Brak odczytu"] = "Not read",
        ["Interfejs"] = "Interface",
        ["Włączony"] = "Enabled",
        ["Wyłączony"] = "Disabled",
        ["Automatyczny (z sieci)"] = "Automatic (from network)",
        ["Nie ustawiono"] = "Not set",
        ["Nie znaleziono profilu APN"] = "APN profile not found",
        ["Połączenie z MikroTikiem"] = "Connect to MikroTik",
        ["Połączenie z routerem"] = "Router connection",
        ["Adres routera (IP lub MAC)"] = "Router address (IP or MAC)",
        ["Użytkownik"] = "User",
        ["Hasło"] = "Password",
        ["Pokaż hasło"] = "Show password",
        ["Zapamiętaj hasło"] = "Remember password",
        ["Nazwa"] = "Name",
        ["Adres IP"] = "IP address",
        ["Adres MAC"] = "MAC address",
        ["Odśwież Neighbors"] = "Refresh neighbors",
        ["Połącz"] = "Connect",
        ["Połącz z modemem po USB"] = "Connect to USB modem",
        ["Wyślij"] = "Send",
        ["Wyczyść"] = "Clear",
        ["Komórki w pobliżu"] = "Nearby cells",
        ["Sieć"] = "Network",
        ["Kanał"] = "Channel",
        ["Źródło"] = "Source",
        ["Typ"] = "Type",
        ["Pasmo"] = "Band",
        ["Sąsiednia"] = "Neighbour",
        ["Aktywna"] = "Serving",
        ["Kotwica LTE (5G NSA)"] = "LTE anchor (5G NSA)",
        ["Skanuj ponownie"] = "Scan again",
        ["Zatrzymaj"] = "Stop",
        ["Blokada komórki"] = "Cell lock",
        ["Ustaw"] = "Set",
        ["Ustaw tylko EARFCN"] = "Set EARFCN only",
        ["Odczytaj"] = "Read",
        ["Zdejmij"] = "Remove",
        ["Zdejmij LTE + 5G"] = "Remove LTE + 5G",
        ["Numer pasma 5G"] = "5G band number",
        ["SCS dla 5G (kHz)"] = "5G SCS (kHz)",
        ["Odpowiedź modemu"] = "Modem response",
        ["Wczytaj bazę NetMonster"] = "Load NetMonster database",
        ["Skan komórek · LTE / 5G"] = "Cell scan · LTE / 5G",
    };

    // Texts with variable parts.
    private static readonly (Regex Pattern, string Replacement)[] Patterns =
    [
        (new Regex(@"^Wybierz co najmniej jedno pasmo (.+)\.$"), "Select at least one $1 band."),
        (new Regex(@"^Pasma (LTE · RouterOS|LTE|5G NSA / SA|5G NSA|5G SA)$"), "$1 bands"),
        (new Regex(@"^Komórka (LTE|5G NSA|5G SA|5G|NR)"), "$1 cell"),
        (new Regex(@"^Modem (.+) · interfejs (.+)\. Enter wysyła komendę, ↑ / ↓ przewija historię\.$"), "Modem $1 · interface $2. Enter sends the command, ↑ / ↓ browse history."),
        (new Regex(@"^Odczytywanie modelu… — "), "Reading model… — "),
        (new Regex(@"^Łączenie z modemem USB na (.+)…$"), "Connecting to the USB modem on $1…"),
        (new Regex(@"^Łączenie z API (.+)…$"), "Connecting to the API at $1…"),
        (new Regex(@"^Znaleziono (\d+) urządzeń\.$"), "Found $1 devices."),
        (new Regex(@"Znaleziono (\d+) komórek · skanowanie…"), "Found $1 cells · scanning…"),
        (new Regex(@"Skan zatrzymany · (\d+) komórek\."), "Scan stopped · $1 cells."),
        (new Regex(@"Odczytano (\d+) komórek\. "), "Read $1 cells. "),
        (new Regex(@"([\d  .,]+) komórek"), "$1 cells"),
        (new Regex(@"AT: (\d+) pomiarów\."), "AT: $1 measurements."),
        (new Regex(@"^Wybrano: (.+) · kanał (.+) · PCI (.+)$", RegexOptions.Multiline), "Selected: $1 · channel $2 · PCI $3"),
        (new Regex(@"^Profil: (.+) · kliknij, aby zmienić APN$"), "Profile: $1 · click to change the APN"),
        (new Regex(@"^Enter – zapisz · Esc – anuluj · puste pole = „(.*)”$"), "Enter – save · Esc – cancel · empty field = “$1”"),
        (new Regex(@"^Profil (.+): zapisano APN „(.*)”\.$"), "Profile $1: APN “$2” saved."),
        (new Regex(@"Modem wyłączył pasma (.+) \((.+)\)\. Przywrócono poprzednie ustawienie\."), "The modem switched off bands $1 ($2). The previous setting was restored."),
        (new Regex(@"Odczyt nie potwierdził wybranego trybu \((.+)\)\. Przywrócono poprzedni \((.+)\)\."), "The read-back did not confirm the selected mode ($1). The previous one ($2) was restored."),
        (new Regex(@"Port (\S+) jest zajęty przez inny program \(np\. terminal AT, Fibocom Connect, program producenta\)\. Zamknij go i połącz ponownie\."),
            "Port $1 is used by another program (e.g. an AT terminal, Fibocom Connect, the vendor's tool). Close it and connect again."),
        (new Regex(@"Nie można otworzyć (\S+): "), "Cannot open $1: "),
        (new Regex(@"Nie można otworzyć (\S+)\. "), "Cannot open $1. "),
        (new Regex(@"Modem na (\S+) nie odpowiada na komendy AT\."), "The modem on $1 does not answer AT commands."),
        (new Regex(@"Modem na (\S+) nie odpowiedział na (.+)\."), "The modem on $1 did not answer $2."),
        (new Regex(@"Port (\S+) został zamknięty \(modem odłączony\?\)\."), "Port $1 was closed (modem unplugged?)."),
        (new Regex(@"Brak połączenia z (\S+)\. Sprawdź usługę api w IP → Services\."), "Cannot connect to $1. Check the api service in IP → Services."),
        (new Regex(@"Konfiguracja karty sieciowej nie powiodła się \(kod (-?\d+)\)\."), "Network adapter configuration failed (code $1)."),
        (new Regex(@"^Cell ID —"), "Cell ID —"),
    ];

    // Sentences that can appear anywhere in a text (status line, errors joined with other text). Longest first.
    private static readonly (string Polish, string English)[] Phrases = new (string, string)[]
    {
        ("Otwórz Połączenie, aby wybrać router.", "Open Connection to choose a router."),
        ("Połącz z modemem, aby wybrać pasma.", "Connect to a modem to select bands."),
        ("Restartuje modem komendą AT+CFUN=1,1", "Restarts the modem with AT+CFUN=1,1"),
        ("Wysyłaj komendy AT do modemu", "Send AT commands to the modem"),
        ("Wybierz interwał odczytów sygnału", "Choose the signal refresh interval"),
        ("Skanuj komórki w pobliżu…", "Scan nearby cells…"),
        ("Odświeżanie sygnału · interwał", "Signal refresh · interval"),
        ("Odczyt z komend AT", "Read with AT commands"),
        ("Modem nie podał tej wartości w AT", "The modem did not report this value over AT"),
        ("Brak udokumentowanej komendy temperatury AT dla tego profilu.", "No documented AT temperature command for this modem."),
        ("Firmware nie udostępnił ustawień pasm AT.", "The firmware did not expose AT band settings."),
        ("Odczyt pasm AT niedostępny.", "AT band reading is unavailable."),
        ("Odczytywanie pasm AT…", "Reading AT bands…"),
        ("Ustawienia pasm są już aktualne.", "Band settings are already up to date."),
        ("Zapisywanie pasm AT…", "Saving AT bands…"),
        ("Zapisano i potwierdzono ustawienia pasm.", "Band settings saved and confirmed."),
        ("Modem potwierdził komendę. Odczyt nie potwierdził wszystkich pasm.", "The modem accepted the command, but the read-back did not confirm all bands."),
        ("Sprawdź stan modemu po zmianie. ", "Check the modem state after the change. "),
        ("Lista pasm zmieniła się. Odśwież odczyty i wybierz pasma ponownie.", "The band list changed. Refresh and select the bands again."),
        ("Modem odrzucił pasma: ", "The modem rejected bands: "),
        ("Modem nie potwierdził komendy AT. Odśwież aktualne ustawienia.", "The modem did not confirm the AT command. Refresh the current settings."),
        ("Modem nie potwierdził komendy AT. ", "The modem did not confirm the AT command. "),
        ("Pasma AT: ", "AT bands: "),
        ("Wybierz pasma ", "Select bands "),
        ("Wybierz co najmniej jedno pasmo LTE.", "Select at least one LTE band."),
        ("Wybierz co najmniej jedno pasmo.", "Select at least one band."),
        ("Wybrane pasma nie są obsługiwane przez ten modem.", "The selected bands are not supported by this modem."),
        ("Ten firmware nie obsługuje pasm powyżej B64.", "This firmware does not support bands above B64."),
        ("Zmiana trybu sieci…", "Changing network mode…"),
        ("Potwierdzono tryb ", "Confirmed mode "),
        (". Oczekiwanie na rejestrację w sieci…", ". Waiting for network registration…"),
        ("Oczekiwanie na rejestrację w sieci…", "Waiting for network registration…"),
        ("Tryb sieci nie został odczytany.", "The network mode was not read."),
        ("Tryb sieci: ", "Network mode: "),
        ("Ten modem obsługuje tylko LTE.", "This modem supports LTE only."),
        ("Modem nie potwierdził zmiany trybu.", "The modem did not confirm the mode change."),
        ("Modem nie udostępnił trybu sieci", "The modem did not report the network mode"),
        ("Odczyt nie potwierdził wybranego trybu. Aktualny: ", "The read-back did not confirm the selected mode. Current: "),
        ("RouterOS nie udostępnia zmiany trybu sieci dla tego modemu.", "RouterOS cannot change the network mode of this modem."),
        ("Brak obsługi zmiany trybu przez RouterOS.", "RouterOS does not support changing the mode."),
        ("Ustawiony tryb: ", "Mode set: "),
        ("Nieznany tryb ^SLMODE: ", "Unknown ^SLMODE mode: "),
        ("Wznowiono odczyty modemu.", "Modem readings resumed."),
        ("Odczyt przerwany. Ponawiam połączenie. ", "Reading interrupted. Reconnecting. "),
        ("Brak identyfikatora komórki.", "No cell identifier."),
        ("Ustalam lokalizację…", "Locating…"),
        ("Brak tej komórki w bazie. Możesz wczytać plik NetMonster.", "This cell is not in the database. You can load a NetMonster file."),
        ("Kilka dopasowań. Potrzebny jest jednoznaczny TAC.", "Several matches. An unambiguous TAC is needed."),
        ("API odmówiło dostępu. BTSearch lub plik NetMonster mogą uzupełnić lokalizację.", "The API refused access. BTSearch or a NetMonster file can provide the location."),
        ("Limit zapytań API mcc-mnc.org.", "mcc-mnc.org API rate limit."),
        ("Limit zapytań API. Spróbuj później.", "API rate limit. Try again later."),
        ("Modem nie podał kodu sieci MCC/MNC.", "The modem did not report the MCC/MNC network code."),
        ("Plik .ntm nie zawiera lokalizacji komórek LTE lub 5G.", "The .ntm file contains no LTE or 5G cell locations."),
        ("Ponownie wskaż plik NetMonster.", "Select the NetMonster file again."),
        ("Lokalizacja: ", "Location: "),
        ("Windows nie udostępnił zapisanego logowania.", "Windows did not provide the saved login."),
        ("Nie znaleziono interfejsu LTE.", "LTE interface not found."),
        ("Brak odczytu konfiguracji APN.", "The APN configuration could not be read."),
        ("APN nie może zawierać spacji ani znaków", "The APN cannot contain spaces or the characters"),
        ("Zmiana APN: ", "APN change: "),
        (" · teraz w roamingu", " · roaming now"),
        ("Profil: ", "Profile: "),
        ("Modem podłączony do tego komputera – komendy AT przez jego port COM", "Modem plugged into this PC – AT commands over its COM port"),
        ("Wyszukiwanie urządzeń MNDP…", "Searching for MNDP devices…"),
        ("Brak odpowiedzi. Sprawdź MNDP na porcie LAN routera.", "No response. Check MNDP on the router's LAN port."),
        ("Wykrywanie MNDP: ", "MNDP discovery: "),
        ("Odśwież Neighbors, aby dopasować MAC do adresu IP API.", "Refresh neighbors to match the MAC address to an API IP address."),
        ("To urządzenie nie ma adresu IP, a API RouterOS działa tylko po IP. Winbox łączy się po MAC własnym protokołem. ",
            "This device has no IP address and the RouterOS API works over IP only. Winbox connects by MAC with its own protocol. "),
        ("Nadaj urządzeniu adres IP (np. DHCP client lub /ip address na porcie LAN) i połącz się po IP.",
            "Give the device an IP address (e.g. DHCP client or /ip address on the LAN port) and connect by IP."),
        ("Router ma kilka interfejsów LTE – wybierz jeden.", "The router has several LTE interfaces – choose one."),
        ("Nie wybrano interfejsu.", "No interface selected."),
        ("Połączono. Windows nie zapisał hasła. ", "Connected. Windows did not save the password. "),
        ("Połączono. Odczytywanie modemu…", "Connected. Reading the modem…"),
        ("Brak interfejsów LTE/5G.", "No LTE/5G interfaces."),
        ("Router nie udostępnia interfejsów LTE/5G.", "The router has no LTE/5G interfaces."),
        ("Router nie odpowiedział w wymaganym czasie.", "The router did not respond in time."),
        ("Wykrywanie portów COM: ", "COM port detection: "),
        ("Nie wykryto modemu USB z portem COM. Sprawdź sterowniki modemu w Menedżerze urządzeń.",
            "No USB modem with a COM port was found. Check the modem drivers in Device Manager."),
        ("Modem USB · ", "USB modem · "),
        ("konfiguracja karty sieciowej Windows (potwierdź w oknie UAC)…", "configuring the Windows network adapter (confirm the UAC prompt)…"),
        ("inicjalizacja połączenia…", "initializing the connection…"),
        ("nawiązywanie połączenia…", "connecting…"),
        ("Sprawdź kartę SIM (brak +CPIN: READY lub wymagany PIN).", "Check the SIM card (no +CPIN: READY or a PIN is required)."),
        ("Nie udało się ustawić preferowanych pasm.", "Could not set the preferred bands."),
        ("Nie udało się zarejestrować w sieci.", "Could not register to the network."),
        ("Nie udało się podłączyć do transmisji danych (CGATT).", "Could not attach to packet data (CGATT)."),
        ("Nie udało się aktywować kontekstu PDP (CGACT).", "Could not activate the PDP context (CGACT)."),
        ("Modem nie połączył się z siecią w ciągu 60 s.", "The modem did not connect to the network within 60 s."),
        ("Modem nie otrzymał adresu IP.", "The modem did not get an IP address."),
        ("Nie znaleziono karty sieciowej modemu (brak ContainerID).", "The modem's network adapter was not found (no ContainerID)."),
        ("Nie uruchomiono PowerShell.", "PowerShell did not start."),
        ("Nie znaleziono karty sieciowej modemu w Windows (sprawdź sterownik).", "The modem's network adapter was not found in Windows (check the driver)."),
        ("FM350 nie potwierdził zmiany pasm.", "The FM350 did not confirm the band change."),
        ("FM350 nie udostępnił ustawień AT+GTACT?.", "The FM350 did not report its AT+GTACT? settings."),
        ("L850-GL nie udostępnił ustawień AT+XACT?.", "The L850-GL did not report its AT+XACT? settings."),
        ("Nieobsługiwany format AT+XACT?.", "Unsupported AT+XACT? format."),
        ("L850-GL nie potwierdził komendy AT. ", "The L850-GL did not confirm the AT command. "),
        ("Restart modemu… czekam, aż modem wróci.", "Restarting the modem… waiting for it to come back."),
        ("Modem nie wrócił po restarcie. Połącz się ponownie.", "The modem did not come back after the restart. Connect again."),
        ("Modem uruchomiony ponownie. Odczytywanie modemu…", "Modem restarted. Reading the modem…"),
        ("Restart modemu: ", "Modem restart: "),
        ("Pomiary widoczne dla modemu. PCI identyfikuje komórkę radiową. „—” oznacza brak odczytu. Dwuklik komórki otwiera Cell lock.",
            "Measurements visible to the modem. PCI identifies the radio cell. “—” means no reading. Double-click a cell to open Cell lock."),
        ("Odczytywanie komórek i parametrów sygnału…", "Reading cells and signal parameters…"),
        ("R11e nie ma komendy AT do skanu sąsiednich komórek.", "The R11e has no AT command for scanning neighbour cells."),
        ("AT nie zwróciło listy sąsiadów.", "AT returned no neighbour list."),
        ("Liczba komórek i dostępne metryki zależą od modemu, firmware oraz sieci.", "The number of cells and the available metrics depend on the modem, firmware and network."),
        ("Ten profil udostępnia cell lock LTE. Wybierz komórkę LTE, np. kotwicę połączenia 5G NSA.", "This modem offers an LTE cell lock. Choose an LTE cell, e.g. the 5G NSA anchor."),
        ("Blokada NR dotyczy 5G SA. Uzupełnij pasmo i SCS zgodnie z komórką.", "The NR lock applies to 5G SA. Fill in the band and SCS of the cell."),
        ("Kliknij Ustaw, aby zablokować tę komórkę.", "Click Set to lock this cell."),
        ("Podaj prawidłowe liczby.", "Enter valid numbers."),
        ("Podaj prawidłowy EARFCN.", "Enter a valid EARFCN."),
        ("Połączenie działa w 5G NSA. QNWLOCK dla 5G dotyczy SA. Wybierz komórkę LTE (kotwicę), aby zablokować połączenie NSA.",
            "The connection runs in 5G NSA. QNWLOCK for 5G applies to SA. Choose the LTE cell (anchor) to lock an NSA connection."),
        ("Oczekiwanie na dostęp do modemu…", "Waiting for access to the modem…"),
        ("Wysyłanie komendy AT i sprawdzanie odpowiedzi…", "Sending the AT command and checking the response…"),
        ("Brak zapisanej blokady.", "No saved lock."),
        ("Blokada wyłączona.", "Lock removed."),
        ("Zapis potwierdzony. Kliknij Restart modemu, aby zastosować zmianę.", "Saved and confirmed. Click Restart modem to apply the change."),
        ("Zmiana może wymagać restartu modemu.", "The change may require a modem restart."),
        ("Wysłano restart modemu. Poczekaj na ponowną rejestrację w sieci.", "Modem restart sent. Wait for it to register to the network again."),
        ("Sprawdź stan modemu po restarcie. ", "Check the modem state after the restart. "),
        ("Fibocom L850-GL (Intel XMM7360) nie ma udokumentowanej komendy cell lock.", "The Fibocom L850-GL (Intel XMM7360) has no documented cell lock command."),
        ("Profil FN980m udostępnia cell lock LTE.", "The FN980m offers an LTE cell lock."),
        ("T77W968 obsługuje LTE, bez 5G.", "The T77W968 supports LTE, no 5G."),
        ("Firmware nie udostępnił ustawień blokady w wybranym trybie.", "The firmware did not report the lock settings in the selected mode."),
        ("Nieprawidłowe parametry komórki.", "Invalid cell parameters."),
        ("Nieprawidłowe parametry blokady LTE.", "Invalid LTE lock parameters."),
        ("Ten firmware nie udostępnił odczytu cell locka AT.", "This firmware does not report the AT cell lock."),
        ("Włącz interfejs i poczekaj na pełną funkcjonalność modemu.", "Enable the interface and wait until the modem is fully up."),
        ("Polecenie zdjęcia blokady potwierdzone przez modem.", "The modem confirmed removing the lock."),
        ("modem potwierdził polecenie zdjęcia blokady.", "the modem confirmed removing the lock."),
        ("Poczekaj na ponowną rejestrację w sieci.", "Wait for it to register to the network again."),
        ("Poczekaj na rejestrację w sieci. Zapis blokady nie potwierdza dostępności tej komórki dla karty SIM.",
            "Wait for network registration. A saved lock does not prove the cell is available to this SIM card."),
        ("Modem przyjął komendę, ale odczyt NIE potwierdza wybranej blokady.", "The modem accepted the command, but the read-back does NOT confirm the selected lock."),
        ("Modem przyjął komendę, ale nie można potwierdzić ustawienia.", "The modem accepted the command, but the setting cannot be confirmed."),
        ("Modem nie potwierdził komendy:", "The modem did not confirm the command:"),
        ("Nie udało się odczytać blokady. Odpowiedź AT:", "Could not read the lock. AT response:"),
        ("Nieznany format blokady. Odpowiedź AT:", "Unknown lock format. AT response:"),
        ("Nieprawidłowe parametry komórki. W blokadzie 5G PCI 0 oznacza zdjęcie blokady; SCS wynosi 15 lub 30 kHz.",
            "Invalid cell parameters. In a 5G lock PCI 0 removes the lock; SCS is 15 or 30 kHz."),
        ("Odpowiedź AT:", "AT response:"),
        ("Firmware nie udostępnił odczytu zapisanej blokady ", "The firmware did not report the saved lock "),
        ("Modem nie potwierdził zapisu blokady. Odczytaj ustawienia przed ponowieniem.", "The modem did not confirm saving the lock. Read the settings before retrying."),
        ("Odczyt nie potwierdził wybranej komórki. Restart nie został wykonany.", "The read-back did not confirm the selected cell. The modem was not restarted."),
        ("Odczyt nie potwierdził blokady EARFCN. Restart nie został wykonany.", "The read-back did not confirm the EARFCN lock. The modem was not restarted."),
        ("Usunięto zapis blokady LTE. Wymagany restart modemu.", "The LTE lock was removed. A modem restart is required."),
        ("FN980m: podaj EARFCN 1–68935 i PCI 0–503. EARFCN 0 oznacza zdjęcie blokady.", "FN980m: enter EARFCN 1–68935 and PCI 0–503. EARFCN 0 removes the lock."),
        ("Firmware FN980m nie udostępnił odczytu blokady LTE.", "The FN980m firmware does not report the LTE lock."),
        ("Odczyt nie potwierdził ustawienia blokady. Sprawdź stan modemu.", "The read-back did not confirm the lock. Check the modem state."),
        ("Wybrane pasma nie są dostępne w tym firmware FN980m.", "The selected bands are not available in this FN980m firmware."),
        ("FN980m nie potwierdził komendy AT. ", "The FN980m did not confirm the AT command. "),
        ("FN980m nie udostępnił ustawień #BND.", "The FN980m did not report its #BND settings."),
        ("Nieobsługiwany format #BND FN980m. Nie zmieniono pasm.", "Unsupported FN980m #BND format. Bands were not changed."),
        ("Telit nie udostępnił ustawień AT#BND?.", "The Telit did not report its AT#BND? settings."),
        ("Nieobsługiwany format #BND tego Telita. Nie zmieniono pasm.", "Unsupported #BND format of this Telit. Bands were not changed."),
        ("Telit nie potwierdził zmiany pasm. ", "The Telit did not confirm the band change. "),
        ("Nieznana grupa pasm.", "Unknown band group."),
        ("Nieprawidłowe pasma.", "Invalid bands."),
        ("Port API musi być większy od zera.", "The API port must be greater than zero."),
        ("Nieprawidłowy protokół API. Sprawdź port.", "Invalid API protocol. Check the port."),
        ("Zbyt długa odpowiedź API.", "API response too long."),
        ("Router odrzucił polecenie.", "The router rejected the command."),
        ("Router zamknął sesję.", "The router closed the session."),
        ("Ta funkcja wymaga RouterOS – niedostępna dla modemu podłączonego po USB.", "This feature needs RouterOS – not available for a USB-connected modem."),
        ("Nie można otworzyć gniazda UDP dla MNDP.", "Cannot open the UDP socket for MNDP."),
        ("Dane logowania są zbyt długie.", "The login data is too long."),
        ("Zamknij inne programy używające tego portu (np. terminal AT).", "Close other programs using this port (e.g. an AT terminal)."),
    }.OrderByDescending(pair => pair.Item1.Length).ToArray();
}
