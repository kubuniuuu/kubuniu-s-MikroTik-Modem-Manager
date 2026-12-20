using System.Globalization;
using System.Text.RegularExpressions;

namespace MikroTikPanel;

// T77W968 uses a little-endian EARFCN/PCI pair in EFS, unlike T99W175's LTE_LOCK.
public static class Foxconn968
{
    private const string Root = "/nv/item_files/modem/lte/rrc/csp/";
    public static string LockBytes(int channel, int pci)
    {
        if (channel < 0 || channel > ushort.MaxValue || pci < 0 || pci > 503)
            throw new InvalidOperationException("Cell lock T77W968 wymaga EARFCN 0–65535 i PCI 0–503.");
        return $"{channel & 255:X2},{channel >> 8:X2},{pci & 255:X2},{pci >> 8:X2}";
    }

    public static string EarfcnBytes(int channel)
    {
        if (channel <= 0 || channel > ushort.MaxValue)
            throw new InvalidOperationException("Blokada EARFCN T77W968 wymaga EARFCN 1–65535.");
        return $"{channel & 255:X2},{channel >> 8:X2}";
    }

    public static string ParseLock(string output, string file)
    {
        var match = Regex.Match(output, @"(?im)^\s*\^EFS:\s*""?" + Regex.Escape(Root + file) + @"""?\s*,\s*([^\r\n]*)");
        if (!match.Success || Regex.IsMatch(output, @"(?m)^\s*(?:ERROR|\+CME ERROR)"))
            throw new InvalidOperationException("Firmware nie udostępnił odczytu zapisanej blokady " + file + ".");
        string bytes = match.Groups[1].Value.Trim().Trim('"');
        if (bytes.Length == 0) return "0";
        string[] parts = bytes.Split(',').Select(value => value.Trim()).ToArray();
        if (parts.Length != (file == "pci_lock" ? 4 : 2) || parts.Any(value => !Regex.IsMatch(value, @"\A[0-9a-fA-F]{2}\z")))
            throw new InvalidOperationException("Nieznany format zapisanej blokady " + file + ".");
        int Number(int index) => int.Parse(parts[index], NumberStyles.HexNumber) | int.Parse(parts[index + 1], NumberStyles.HexNumber) << 8;
        int channel = Number(0);
        return file == "pci_lock" ? $"EARFCN {channel} · PCI {Number(2)}" : $"EARFCN {channel}";
    }

    public static List<BandSetting> ParseSlband(string output)
    {
        var enabled = Regex.Match(output, @"(?im)^\^SLBAND:\s*LTE,\s*Enabled,([^\r\n]+)");
        if (!enabled.Success) return [];
        HashSet<int> supported = [1,2,3,4,5,7,8,12,13,14,17,18,19,20,25,26,28,29,30,32,38,39,40,41,42,43,46,48,66];
        var current = Modem.Numbers(enabled.Groups[1].Value);
        current.IntersectWith(supported);
        return [new("fox_slband_LTE", "LTE", "B", current, supported, supported)];
    }

    private static void Ok(string output)
    {
        if (!Regex.IsMatch(output, @"(?m)^\s*OK\s*$") || Regex.IsMatch(output, @"(?m)^\s*(?:ERROR|\+CME ERROR)"))
            throw new InvalidOperationException("Modem nie potwierdził zapisu blokady. Odczytaj ustawienia przed ponowieniem.");
    }

    public static async Task<string> CellLock(RouterApi api, string name, string action, int channel, int pci, CancellationToken token)
    {
        string Query(string file) => $"AT^EFS=\"{Root}{file}\"";
        if (action == "set")
        {
            string bytes = LockBytes(channel, pci);
            Ok(await api.At(name, Query("pci_lock") + $",4,\"{bytes}\"", token, true));
            string actual = ParseLock(await api.At(name, Query("pci_lock"), token, true), "pci_lock");
            if (actual != $"EARFCN {channel} · PCI {pci}")
                throw new InvalidOperationException("Odczyt nie potwierdził wybranej komórki. Restart nie został wykonany.");
            return actual;
        }
        if (action == "set_earfcn")
        {
            string bytes = EarfcnBytes(channel);
            Ok(await api.At(name, Query("earfcn_lock") + $",2,\"{bytes}\"", token, true));
            string actual = ParseLock(await api.At(name, Query("earfcn_lock"), token, true), "earfcn_lock");
            if (actual != $"EARFCN {channel}")
                throw new InvalidOperationException("Odczyt nie potwierdził blokady EARFCN. Restart nie został wykonany.");
            return actual;
        }
        if (action == "clear")
        {
            foreach (string file in new[] { "pci_lock", "earfcn_lock" })
                Ok(await api.At(name, Query(file) + ",0", token, true));
            // Some firmware reports an absent EFS file as ERROR after deletion.
            return "Usunięto zapis blokady LTE. Wymagany restart modemu.";
        }
        if (action != "read") throw new ArgumentException("Nieznana operacja blokady.");
        var states = new List<string>();
        var errors = new List<string>();
        foreach (string file in new[] { "pci_lock", "earfcn_lock" })
        {
            try { states.Add(ParseLock(await api.At(name, Query(file), token, true), file)); }
            catch (InvalidOperationException error) { errors.Add(error.Message); }
        }
        if (states.Count == 0) throw new InvalidOperationException(string.Join("\n", errors));
        if (errors.Count == 0 && states.All(state => state == "0")) return "0";
        return string.Join("\n", states.Where(state => state != "0").Concat(errors));
    }
}
