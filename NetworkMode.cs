using System.Text.RegularExpressions;
using System.Windows;

namespace MikroTikPanel;

public static class NetworkMode
{
    // T77W968: AT^SLMODE=<persist>,<mode>; 4 = auto (LTE + WCDMA), 30 = LTE only, 14 = WCDMA only, 35 = WCDMA + LTE.
    public const string Auto968 = "AUTO";
    public static string MixedMode(string model) => Modem.HasLte3gMode(model) ? Auto968 : "LTE:NR5G";
    public static string ParseSlmode(string response)
    {
        var match = Regex.Match(response, @"(?im)^\s*\^SLMODE:\s*([^\r\n]+)");
        if (!match.Success) throw new InvalidOperationException("Modem nie udostępnił trybu sieci (AT^SLMODE?).\n" + response.Trim());
        int[] known = [4, 14, 30, 35];
        int mode = Regex.Matches(match.Groups[1].Value, @"\d+").Select(m => int.Parse(m.Value)).LastOrDefault(known.Contains, -1);
        return mode switch { 4 => Auto968, 30 => "LTE", 14 => "WCDMA", 35 => "LTE:WCDMA",
            _ => throw new InvalidOperationException("Nieznany tryb ^SLMODE: " + match.Groups[1].Value.Trim()) };
    }
    // T99W175 (SDX55) over USB: AT^SLMODE? -> "^SLMODE: 1,<mask>", mask bits: 1 = WCDMA, 2 = LTE, 4 = NR5G (7 = 3G + 4G + 5G).
    // Only masks 1..7 are accepted; anything else is left untouched.
    public const int T99Lte = 2, T99Mixed = 7;
    public static bool UsesT99Slmode(RouterApi api, string model) => api.IsUsb && Modem.IsT99W175(model);
    public static int ReadT99Mask(string response)
    {
        var match = Regex.Match(response, @"(?im)^\s*\^SLMODE:\s*\d+\s*,\s*(\d+)");
        if (!match.Success) throw new InvalidOperationException("Modem nie udostępnił trybu sieci (AT^SLMODE?).\n" + response.Trim());
        int mask = int.Parse(match.Groups[1].Value);
        if (mask < 1 || mask > 7) throw new InvalidOperationException("Nieznany tryb ^SLMODE: " + mask);
        return mask;
    }
    public static string DescribeT99(int mask) => (mask & 6) == 6 ? "LTE:NR5G" : mask == T99Lte ? "LTE"
        : string.Join(":", new[] { (1, "WCDMA"), (2, "LTE"), (4, "NR5G") }.Where(b => (mask & b.Item1) != 0).Select(b => b.Item2));
    private static async Task WriteT99Mask(RouterApi api, string name, int mask, CancellationToken token)
    {
        string response = await api.At(name, $"AT^SLMODE=1,{mask}", token, true);
        if (!Regex.IsMatch(response, @"(?im)^\s*OK\s*$") || Regex.IsMatch(response, @"(?im)^\s*(?:ERROR|\+CME ERROR)"))
            throw new InvalidOperationException("Modem nie potwierdził zmiany trybu.\n" + response.Trim());
    }
    public static bool UsesQuectelAt(string model) => Regex.IsMatch(model, @"RM(?:500|502|510)Q", RegexOptions.IgnoreCase);
    public static string Parse(string response)
    {
        var match = Regex.Match(response, "(?im)^\\s*\\+QNWPREFCFG:\\s*\"mode_pref\",\\s*\"?([A-Z0-9:]+)\"?\\s*$");
        if (!match.Success) throw new InvalidOperationException("Modem nie udostępnił trybu sieci.\n" + response.Trim());
        return Normalize(match.Groups[1].Value);
    }
    public static string Normalize(string mode) => string.Join(":", mode.ToUpperInvariant().Split([',', ':'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(value => value == "5G" ? "NR5G" : value).Order(StringComparer.Ordinal));
    public static async Task<string> Read(RouterApi api, string name, string model, CancellationToken token)
    {
        if (Modem.IsT77W968(model)) return ParseSlmode(await api.At(name, "AT^SLMODE?", token, true));
        if (Modem.IsL850(model)) return await FibocomL850.ReadMode(api, name, token);
        if (UsesT99Slmode(api, model)) return DescribeT99(ReadT99Mask(await api.At(name, "AT^SLMODE?", token, true)));
        if (Modem.IsLteOnly(model)) return "LTE";
        if (UsesQuectelAt(model)) return Parse(await api.At(name, "AT+QNWPREFCFG=\"mode_pref\"", token, true));
        var row = (await api.Command("/interface/lte/print", null, token)).Single(item => item.GetValueOrDefault("name") == name);
        if (!row.TryGetValue("network-mode", out string? mode)) throw new InvalidOperationException("RouterOS nie udostępnia zmiany trybu sieci dla tego modemu.");
        return Normalize(mode);
    }
    public static async Task<string> Set(RouterApi api, string name, string model, bool mixed, CancellationToken token)
    {
        string expected = mixed ? MixedMode(model) : "LTE";
        if (UsesT99Slmode(api, model))
        {
            // Remember the current mask; if the read-back does not confirm the new mode, put the old one back.
            int previous = ReadT99Mask(await api.At(name, "AT^SLMODE?", token, true));
            await WriteT99Mask(api, name, mixed ? T99Mixed : T99Lte, token);
            string written = DescribeT99(ReadT99Mask(await api.At(name, "AT^SLMODE?", token, true)));
            if (written != expected)
            {
                try { await WriteT99Mask(api, name, previous, token); } catch (InvalidOperationException) { }
                throw new InvalidOperationException($"Odczyt nie potwierdził wybranego trybu ({written}). Przywrócono poprzedni (^SLMODE 1,{previous}).");
            }
            return written;
        }
        if (Modem.IsL850(model)) await FibocomL850.WriteMode(api, name, mixed, token);
        else if (Modem.IsT77W968(model))
        {
            string response = await api.At(name, mixed ? "AT^SLMODE=1,4" : "AT^SLMODE=1,30", token, true);
            if (!Regex.IsMatch(response, @"(?im)^\s*OK\s*$") || Regex.IsMatch(response, @"(?im)^\s*(?:ERROR|\+CME ERROR)"))
                throw new InvalidOperationException("Modem nie potwierdził zmiany trybu.\n" + response.Trim());
        }
        else if (Modem.IsLteOnly(model)) throw new InvalidOperationException("Ten modem obsługuje tylko LTE.");
        else if (UsesQuectelAt(model))
        {
            string response = await api.At(name, $"AT+QNWPREFCFG=\"mode_pref\",{expected}", token, true);
            if (!Regex.IsMatch(response, @"(?im)^\s*OK\s*$") || Regex.IsMatch(response, @"(?im)^\s*(?:ERROR|\+CME ERROR)"))
                throw new InvalidOperationException("Modem nie potwierdził zmiany trybu.\n" + response.Trim());
        }
        else
        {
            var row = (await api.Command("/interface/lte/print", null, token)).Single(item => item.GetValueOrDefault("name") == name);
            if (!row.ContainsKey("network-mode")) throw new InvalidOperationException("Brak obsługi zmiany trybu przez RouterOS.");
            await api.Command("/interface/lte/set", new() { [".id"] = row[".id"], ["network-mode"] = mixed ? "lte,5g" : "lte" }, token);
        }
        string actual = await Read(api, name, model, token);
        if (actual != expected) throw new InvalidOperationException("Odczyt nie potwierdził wybranego trybu. Aktualny: " + actual);
        return actual;
    }
}

public partial class MainWindow
{
    private string? selectedNetworkMode;
    private bool networkModeAvailable;
    private void ShowNetworkMode(string? mode)
    {
        selectedNetworkMode = mode;
        networkModeAvailable = mode is not null || NetworkMode.UsesQuectelAt(model) || Modem.HasLte3gMode(model);
        MixedModeButton.Content = MixedModeLabel;
        MixedModeButton.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, mode == NetworkMode.MixedMode(model) ? "Accent" : "Line");
        LteModeButton.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, mode == "LTE" ? "Accent" : "Line");
        NetworkModeCard.ToolTip = mode is null ? "Tryb sieci nie został odczytany." : "Ustawiony tryb: " + mode;
    }
    private string MixedModeLabel => Modem.HasLte3gMode(model) ? "Auto (LTE + 3G)" : "5G + LTE";
    private void SetMixedMode(object sender, RoutedEventArgs e) => ChangeNetworkMode(true);
    private void SetLteMode(object sender, RoutedEventArgs e) => ChangeNetworkMode(false);
    private async void ChangeNetworkMode(bool mixed)
    {
        if (session is null || !connected || operationBusy) return;
        if (selectedNetworkMode == (mixed ? NetworkMode.MixedMode(model) : "LTE")) return;
        string label = mixed ? MixedModeLabel : "tylko LTE";
        var token = session.Token; var candidate = login; string name = interfaceName, modem = model;
        operationBusy = true; UpdateControls(); Status.Text = "Zmiana trybu sieci…";
        try
        {
            await atGate.WaitAsync(token);
            try
            {
                using var api = await RouterApi.Connect(candidate, token);
                string mode = await NetworkMode.Set(api, name, modem, mixed, token);
                if (token.IsCancellationRequested) return;
                ShowNetworkMode(mode);
                Status.Text = "Potwierdzono tryb " + label + ". Oczekiwanie na rejestrację w sieci…";
            }
            finally { atGate.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { if (!token.IsCancellationRequested) { ShowNetworkMode(null); Status.Text = "Tryb sieci: " + error.Message; } }
        finally { operationBusy = false; UpdateControls(); }
    }
}
