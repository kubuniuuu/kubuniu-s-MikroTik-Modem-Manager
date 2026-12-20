using System.Text.RegularExpressions;

namespace MikroTikPanel;

public static class R11eModem
{
    public static HashSet<int> SupportedBands(string model) => model.ToUpperInvariant() switch
    {
        var value when value.Contains("R11E-LTE6") => [1,2,3,5,7,8,12,17,20,25,26,38,39,40,41],
        var value when value.Contains("R11E-4G") => [3,7,20,31,41,42,43],
        _ => [1,2,3,7,8,20,38,40]
    };
    public static async Task<List<BandSetting>> ReadBands(RouterApi api, string name, string model, CancellationToken token)
    {
        var row = (await api.Command("/interface/lte/print", null, token)).SingleOrDefault(row => row.GetValueOrDefault("name") == name)
            ?? throw new InvalidOperationException("Nie znaleziono interfejsu LTE.");
        var supported = SupportedBands(model);
        string selection = row.GetValueOrDefault("band", "");
        var current = selection.Length == 0 ? new HashSet<int>(supported) : Modem.Numbers(selection);
        return [new("router_lte", "LTE · RouterOS", "B", current, supported, supported)];
    }

    public static string Command(string model, string action, int channel, int pci)
    {
        bool fourG = model.Contains("R11e-4G", StringComparison.OrdinalIgnoreCase);
        if (action == "read") return fourG ? "AT%CLCMD?" : "AT*Cell?";
        if (action == "clear") return fourG ? "AT%CLCMD=0" : "AT*Cell=0";
        if (action != "set" || channel < 0 || channel > 65535 || pci < 0 || pci > 503)
            throw new InvalidOperationException("Nieprawidłowe parametry blokady LTE.");
        return fourG ? $"AT%CLCMD=1,1,{channel},{pci},\"\"" : $"AT*Cell=2,3,,{channel},{pci}";
    }

    private static void Ok(string response)
    {
        if (!Regex.IsMatch(response, @"(?m)^\s*OK\s*$") || Regex.IsMatch(response, @"(?m)^\s*(?:ERROR|\+CME ERROR)"))
            throw new InvalidOperationException("Modem nie potwierdził komendy AT. " + response.Trim());
    }

    public static async Task<string> CellLock(RouterApi api, string name, string model, string action, int channel, int pci, CancellationToken token, RouterLogin? login = null)
    {
        string command = Command(model, action, channel, pci);
        if (action == "read")
        {
            string result = await api.At(name, command, token, true);
            if (!Regex.IsMatch(result, @"(?im)^\s*(?:\*Cell|%CLCMD):"))
                throw new InvalidOperationException("Ten firmware nie udostępnił odczytu cell locka AT.");
            return result;
        }
        bool offline = model.Contains("R11e-4G", StringComparison.OrdinalIgnoreCase);
        if (offline)
        {
            string state = await api.At(name, "AT+CFUN?", token, true);
            if (!Regex.IsMatch(state, @"(?m)^\+CFUN:\s*1\s*$"))
                throw new InvalidOperationException("Włącz interfejs i poczekaj na pełną funkcjonalność modemu.");
        }
        try
        {
            if (offline) Ok(await api.At(name, "AT+CFUN=4", token, true));
            Ok(await api.At(name, command, token, true));
        }
        finally
        {
            if (offline)
            {
                // Restore radio operation even if applying the lock failed.
                using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                try { Ok(await api.At(name, "AT+CFUN=1", recovery.Token, true)); }
                catch when (login is not null)
                {
                    using var reconnect = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    using var restore = await RouterApi.Connect(login, reconnect.Token);
                    Ok(await restore.At(name, "AT+CFUN=1", reconnect.Token, true));
                }
            }
        }
        return action == "clear" ? "Polecenie zdjęcia blokady potwierdzone przez modem." : $"Polecenie potwierdzone · EARFCN {channel} · PCI {pci}";
    }
}
