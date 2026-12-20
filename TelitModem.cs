using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace MikroTikPanel;

public static class TelitModem
{
    public static string[] ParseFields(string output, bool supported = false)
    {
        var match = Regex.Match(output, @"(?im)^\s*#BND:\s*([^\r\n]+)");
        if (!match.Success) throw new InvalidOperationException("FN980m nie udostępnił ustawień #BND.");
        string[] fields = supported
            ? Regex.Matches(match.Groups[1].Value, @"\(([^()]*)\)").Select(m => m.Groups[1].Value.Trim()).ToArray()
            : match.Groups[1].Value.Split(',').Select(value => value.Trim()).ToArray();
        if (fields.Length != 10 || fields.Skip(2).Any(value => !Regex.IsMatch(value, @"\A(?:0x)?[0-9a-fA-F]+\z")))
            throw new InvalidOperationException("Nieobsługiwany format #BND FN980m. Nie zmieniono pasm.");
        return fields;
    }
    private static BigInteger Mask(string value) => BigInteger.Parse("0" + Regex.Replace(value, "^0x", "", RegexOptions.IgnoreCase), NumberStyles.HexNumber);
    private static HashSet<int> Bands(string low, string high)
    {
        BigInteger mask = Mask(low) | Mask(high) << 64;
        var result = new HashSet<int>();
        for (int band = 1; band <= 128; band++, mask >>= 1) if (!mask.IsEven) result.Add(band);
        return result;
    }
    public static List<BandSetting> ParseBands(string current, string supported)
    {
        var enabled = ParseFields(current); var available = ParseFields(supported, true);
        var result = new List<BandSetting>();
        foreach (var (key, title, index) in new[] { ("telit_lte", "LTE", 2), ("telit_nsa", "5G NSA", 4), ("telit_sa", "5G SA", 7) })
        {
            var all = Bands(available[index], available[index + 1]);
            if (all.Count > 0) result.Add(new(key, title, index == 2 ? "B" : "n", Bands(enabled[index], enabled[index + 1]), all, all));
        }
        return result;
    }
    public static string BuildBands(string current, Dictionary<string, HashSet<int>> desired)
    {
        var fields = ParseFields(current);
        foreach (var (key, bands) in desired)
        {
            int index = key switch { "telit_lte" => 2, "telit_nsa" => 4, "telit_sa" => 7, _ => throw new ArgumentException("Nieznana grupa pasm.") };
            if (bands.Count == 0 || bands.Any(band => band < 1 || band > 128)) throw new ArgumentException("Nieprawidłowe pasma.");
            BigInteger mask = bands.Aggregate(BigInteger.Zero, (value, band) => value | BigInteger.One << (band - 1));
            fields[index] = (mask & ((BigInteger.One << 64) - 1)).ToString("X");
            fields[index + 1] = (mask >> 64).ToString("X");
        }
        // Keep GSM/UMTS, the untouched groups and both mmWave masks unchanged.
        return "AT#BND=" + string.Join(",", fields);
    }
    public static async Task<List<BandSetting>> ReadBands(RouterApi api, string name, CancellationToken token) =>
        ParseBands(await api.At(name, "AT#BND?", token, true), await api.At(name, "AT#BND=?", token, true));

    private static void Ok(string response)
    {
        if (!Regex.IsMatch(response, @"(?m)^\s*OK\s*$") || Regex.IsMatch(response, @"(?m)^\s*(?:ERROR|\+CME ERROR)"))
            throw new InvalidOperationException("FN980m nie potwierdził komendy AT. " + response.Trim());
    }
    public static async Task WriteBands(RouterApi api, string name, Dictionary<string, HashSet<int>> desired, CancellationToken token)
    {
        string current = await api.At(name, "AT#BND?", token, true);
        string capabilities = await api.At(name, "AT#BND=?", token, true);
        var fresh = ParseBands(current, capabilities);
        foreach (var (key, bands) in desired)
            if (bands.Count == 0 || fresh.SingleOrDefault(group => group.Key == key) is not { } setting || !bands.IsSubsetOf(setting.Available))
                throw new InvalidOperationException("Wybrane pasma nie są dostępne w tym firmware FN980m.");
        Ok(await api.At(name, BuildBands(current, desired), token, true));
    }
    public static string ParseTemperature(string output)
    {
        var values = new List<double>();
        foreach (Match match in Regex.Matches(output, @"(?im)^\s*#TEMPSENS:\s*([^\r\n]+)"))
        {
            string last = match.Groups[1].Value.Split(',').Last().Trim().TrimEnd('C', '°', ' ');
            if (double.TryParse(last, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && value is >= -50 and <= 150)
                values.Add(value);
        }
        return values.Count > 0 ? values.Max().ToString("0.#", CultureInfo.InvariantCulture) + " °C" : "—";
    }
    public static string LockCommand(string action, int channel, int pci)
    {
        if (action == "read") return "AT#BCCHLOCK?";
        if (action == "clear") return "AT#BCCHLOCK=1024,0,65535,0,0";
        if (action != "set" || channel <= 0 || channel > 68935 || pci < 0 || pci > 503)
            throw new InvalidOperationException("FN980m: podaj EARFCN 1–68935 i PCI 0–503. EARFCN 0 oznacza zdjęcie blokady.");
        return $"AT#BCCHLOCK=1024,0,65535,{channel},{pci:X}";
    }
    public static string ParseLock(string output)
    {
        var match = Regex.Match(output, @"(?im)^\s*#BCCHLOCK:\s*(\d+),\s*(\d+),\s*(\d+),\s*(\d+),\s*([0-9a-f]+)\s*$");
        if (!match.Success) throw new InvalidOperationException("Firmware FN980m nie udostępnił odczytu blokady LTE.");
        return match.Groups[4].Value == "0" ? "0" : $"EARFCN {match.Groups[4].Value} · PCI {int.Parse(match.Groups[5].Value, NumberStyles.HexNumber)}";
    }
    public static async Task<string> CellLock(RouterApi api, string name, string action, int channel, int pci, CancellationToken token)
    {
        string command = LockCommand(action, channel, pci);
        if (action == "read") return ParseLock(await api.At(name, command, token, true));
        // Verify the firmware exposes this command before applying it.
        ParseLock(await api.At(name, "AT#BCCHLOCK?", token, true));
        Ok(await api.At(name, command, token, true));
        string actual = ParseLock(await api.At(name, "AT#BCCHLOCK?", token, true));
        string expected = action == "clear" ? "0" : $"EARFCN {channel} · PCI {pci}";
        if (actual != expected) throw new InvalidOperationException("Odczyt nie potwierdził ustawienia blokady. Sprawdź stan modemu.");
        return actual;
    }
}
