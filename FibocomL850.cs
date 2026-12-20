using System.Globalization;
using System.Text.RegularExpressions;

namespace MikroTikPanel;

// Fibocom L850-GL (Intel XMM7360), LTE Cat 9 + WCDMA, no 5G.
//   bands / RAT : AT+XACT? / AT+XACT=<mode>,<pref1>,<pref2>,<band>…  (UMTS band n = n, LTE band n = 100 + n)
//                 mode 2 = LTE only; factory default "4,2,1" (multi-RAT, LTE preferred)
//                 band list "0" = all bands. Logic follows the luci-app-modemband profile for USB ID 8087:095a.
//   signal/cell : AT+XMCI=4  → +XMCI: <type>,<MCC>,<MNC>,<TAC>,<CI>,<PCI>,<DL EARFCN>,<UL EARFCN>,<pathloss>,<RSRP>,<RSRQ>,<RSSNR>,<TA>,<CQI>
//                 type 4 = LTE serving cell, 5 = LTE neighbour
//   signal (firmware 18500.5001): AT+XCESQ? → +XCESQ: <n>,<rxlev>,<ber>,<rscp>,<ecno>,<rsrq>,<rsrp>,<rssnr>
//                 RSRQ 0–34 → −20 + n/2 dB, RSRP 0–97 → −141 + n dBm, RSSNR n/2 dB, 255 = unknown
//                 (AT+XMCI returns "operation not supported" on this firmware)
//   cells / CA  : AT+GTCAINFO? →
//                 +GTCAINFO: 1,<band>,<MCC>,<MNC>,<TAC>,<CI>,<PCI>,<RSRP>,<RSRQ>,<SINR>,<DL EARFCN>,<UL EARFCN>,<DL BW>,<UL BW>  (PCC)
//                 +GTCAINFO: 2..n,<band>,<PCI>,<RSRP>,<RSRQ>,<SINR>,<DL EARFCN>,<UL EARFCN>,<DL BW>,<UL BW>       (SCC; 255/65535 = inactive)
//                 BW code 0–5 = 1.4 / 3 / 5 / 10 / 15 / 20 MHz
//   operator    : AT+COPS? → +COPS: 0,0,"Orange",7
//   temperature : AT+MTSM=1 / AT+MTSM? (not available on every firmware)
public static class FibocomL850
{
    public const string LteKey = "l850_lte";

    // Hardware LTE bands per variant (luci-app-modemband, 8087095a).
    public static HashSet<int> DefaultLte(string model) =>
        Regex.IsMatch(model, @"L860-GL-16", RegexOptions.IgnoreCase) ? [1, 2, 3, 4, 5, 7, 8, 12, 13, 14, 17, 18, 19, 20, 25, 26, 28, 29, 30, 32, 34, 38, 39, 40, 41, 42, 43, 46, 48, 66, 71]
        : Regex.IsMatch(model, @"L860", RegexOptions.IgnoreCase) ? [1, 2, 3, 4, 5, 7, 8, 12, 13, 14, 17, 18, 19, 20, 25, 26, 28, 29, 30, 32, 38, 39, 40, 41, 42, 46, 66]
        : [1, 2, 3, 4, 5, 7, 8, 11, 12, 13, 17, 18, 19, 20, 21, 26, 28, 29, 30, 38, 39, 40, 41, 66];

    private sealed record Xact(string Mode, string Pref1, string Pref2, List<int> Umts, List<int> Lte);

    private static Xact ParseXact(string output)
    {
        var match = Regex.Match(output, @"(?im)^\s*\+XACT:\s*([^\r\n]+)");
        if (!match.Success) throw new InvalidOperationException("L850-GL nie udostępnił ustawień AT+XACT?.\n" + output.Trim());
        string[] fields = match.Groups[1].Value.Split(',').Select(field => field.Trim()).ToArray();
        if (fields.Length < 1) throw new InvalidOperationException("Nieobsługiwany format AT+XACT?.");
        var bands = fields.Skip(3).Select(field => int.TryParse(field, out int band) ? band : -1).Where(band => band > 0).ToList();
        return new(fields[0], fields.ElementAtOrDefault(1) ?? "", fields.ElementAtOrDefault(2) ?? "",
            bands.Where(band => band < 100).ToList(), bands.Where(band => band is > 100 and < 200).Select(band => band - 100).ToList());
    }

    public static async Task<List<BandSetting>> ReadBands(RouterApi api, string name, string model, CancellationToken token)
    {
        var current = ParseXact(await api.At(name, "AT+XACT?", token, true));
        var available = DefaultLte(model);
        // Modem lists only LTE codes 101–199; no LTE code (e.g. "0") = all bands enabled.
        var enabled = current.Lte.Where(available.Contains).ToHashSet();
        if (enabled.Count == 0) enabled = [.. available];
        return [new(LteKey, "LTE", "B", enabled, available, available)];
    }

    // Same as modemband: AT+XACT=<current mode>,,,<100+band>,…  ("0" = all bands).
    public static async Task WriteBands(RouterApi api, string name, string model, HashSet<int> lte, CancellationToken token)
    {
        if (lte.Count == 0) throw new InvalidOperationException("Wybierz co najmniej jedno pasmo LTE.");
        var available = DefaultLte(model);
        if (!lte.IsSubsetOf(available)) throw new InvalidOperationException("Wybrane pasma nie są obsługiwane przez ten modem.");
        var current = ParseXact(await api.At(name, "AT+XACT?", token, true));
        string list = lte.SetEquals(available) ? "0" : string.Join(",", lte.Order().Select(band => band + 100));
        Ok(await api.At(name, $"AT+XACT={current.Mode},,,{list}", token, true));
    }

    // Network mode: "LTE" (XACT mode 2) or "AUTO" (factory default 4,2,1 – multi-RAT, LTE preferred).
    public static async Task<string> ReadMode(RouterApi api, string name, CancellationToken token)
    {
        var current = ParseXact(await api.At(name, "AT+XACT?", token, true));
        return current.Mode == "2" ? "LTE" : NetworkMode.Auto968;
    }

    public static async Task WriteMode(RouterApi api, string name, bool auto, CancellationToken token)
    {
        var current = ParseXact(await api.At(name, "AT+XACT?", token, true));
        string list = current.Lte.Count > 0 ? string.Join(",", current.Lte.Order().Select(band => band + 100)) : "0";
        Ok(await api.At(name, auto ? $"AT+XACT=4,2,1,{list}" : $"AT+XACT=2,,,{list}", token, true));
    }

    private static void Ok(string response)
    {
        if (!Regex.IsMatch(response, @"(?m)^\s*OK\s*$") || Regex.IsMatch(response, @"(?m)^\s*(?:ERROR|\+CME ERROR)"))
            throw new InvalidOperationException("L850-GL nie potwierdził komendy AT. " + response.Trim());
    }

    private static long? Number(string field)
    {
        string value = field.Trim().Trim('"');
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long hex) ? hex : null;
        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long number) ? number : null;
    }

    public sealed record XmciCell(bool Serving, string Mcc, string Mnc, long? Tac, long? CellId, long? Pci, long? Earfcn,
        double? Rsrp, double? Rsrq, double? Sinr);

    public static List<XmciCell> ParseXmci(string output)
    {
        var result = new List<XmciCell>();
        foreach (Match line in Regex.Matches(output ?? "", @"(?im)^\s*\+XMCI:\s*([^\r\n]+)"))
        {
            string[] f = line.Groups[1].Value.Split(',');
            if (f.Length < 12 || Number(f[0]) is not long type || type is not (4 or 5)) continue;
            // 3GPP-style indexes: RSRP 0–97 → −141 + n dBm, RSRQ 0–34 → −20 + n/2 dB, RSSNR n/2 dB. Already-negative values are dBm/dB.
            double? rsrp = Number(f[9]) switch { long n and >= 0 and <= 97 => n - 141, long n and < 0 => n, _ => null };
            double? rsrq = Number(f[10]) switch { long n and >= 0 and <= 34 => -20 + n / 2.0, long n and < 0 => n, _ => null };
            double? sinr = Number(f[11]) switch { long n and >= -50 and <= 100 => n / 2.0, _ => null };
            long? pci = Number(f[5]);
            result.Add(new(type == 4, f[1].Trim().Trim('"'), f[2].Trim().Trim('"'), Number(f[3]), Number(f[4]),
                pci is >= 0 and <= 503 ? pci : null, Number(f[6]), rsrp, rsrq, sinr));
        }
        return result;
    }

    private static string Format(double value) => value.ToString(value % 1 == 0 ? "0" : "0.#", CultureInfo.InvariantCulture);

    public static Dictionary<string, string> ReadSignal(string xcesq, string cops, string csq)
    {
        var result = new Dictionary<string, string>();
        var match = Regex.Match(xcesq ?? "", @"(?im)^\s*\+XCESQ:\s*([^\r\n]+)");
        if (match.Success)
        {
            long?[] f = match.Groups[1].Value.Split(',').Select(Number).ToArray();
            long? At(int index) => index < f.Length ? f[index] : null;
            if (At(5) is long rsrq and >= 0 and <= 34) result["rsrq"] = Format(-20 + rsrq / 2.0);
            if (At(6) is long rsrp and >= 0 and <= 97) result["rsrp"] = Format(rsrp - 141);
            if (At(7) is long snr and >= 0 and < 255 && snr / 2.0 is var sinr and <= 50) result["sinr"] = Format(sinr);
        }
        var op = Regex.Match(cops ?? "", @"(?im)^\s*\+COPS:\s*\d+\s*,\s*\d+\s*,\s*""([^""]+)""");
        if (op.Success) result["current-operator"] = op.Groups[1].Value.Trim();
        // +CSQ 0 / 99 = unknown on this modem in LTE: show RSSI only for a real value.
        var rssi = Regex.Match(csq ?? "", @"(?im)^\s*\+CSQ:\s*(\d+)");
        if (rssi.Success && int.Parse(rssi.Groups[1].Value) is var value and >= 1 and <= 31) result["rssi"] = Format(-113 + 2 * value);
        return result;
    }

    public sealed record CaCell(int Index, int Band, int? Pci, long? Earfcn, string Bandwidth, long? CellId, string Plmn, long? Tac,
        double? Rsrp, double? Rsrq, double? Sinr);

    private static string Bandwidth(long? code) => code switch { 0 => "1.4", 1 => "3", 2 => "5", 3 => "10", 4 => "15", 5 => "20", _ => "" };

    public static List<CaCell> ParseGtcaInfo(string output)
    {
        var result = new List<CaCell>();
        foreach (Match line in Regex.Matches(output ?? "", @"(?im)^\s*\+GTCAINFO:\s*([^\r\n]+)"))
        {
            string[] raw = line.Groups[1].Value.Split(',').Select(field => field.Trim().Trim('"')).ToArray();
            long?[] f = raw.Select(Number).ToArray();
            long? At(int index) => index < f.Length ? f[index] : null;
            if (f.Length < 10 || At(0) is not long index || At(1) is not long band || band is <= 0 or >= 255) continue;
            static double? Rsrp(long? n) => n is >= 0 and <= 97 ? n - 141 : null;
            static double? Rsrq(long? n) => n is >= 0 and <= 34 ? -20 + n / 2.0 : null;
            static double? Sinr(long? n) => n is >= 0 and < 127 ? n / 2.0 : null;
            if (index == 1 && f.Length >= 14)
                result.Add(new(1, (int)band, At(6) is long pci and < 65535 ? (int)pci : null, At(10) is long dl and < 65535 ? dl : null,
                    Bandwidth(At(12)), At(5) is long ci and > 0 and < 0xFFFFFFF ? ci : null,
                    raw[2] + raw[3].PadLeft(2, '0'), At(4) is long tac and > 0 and < 65535 ? tac : null, Rsrp(At(7)), Rsrq(At(8)), Sinr(At(9))));
            else if (index > 1)
                result.Add(new((int)index, (int)band, At(2) is long pci and < 65535 ? (int)pci : null, At(6) is long dl and < 65535 ? dl : null,
                    Bandwidth(At(8)), null, "", null, Rsrp(At(3)), Rsrq(At(4)), Sinr(At(5))));
        }
        return result;
    }

    private static string Describe(CaCell cell) =>
        $"B{cell.Band}" + (cell.Bandwidth.Length > 0 ? $"@{cell.Bandwidth}MHz" : "")
        + (cell.Earfcn is long earfcn ? $" earfcn: {earfcn}" : "") + (cell.Pci is int pci ? $" phy-cellid: {pci}" : "");

    public static Dictionary<string, string> ReadCells(string gtcainfo)
    {
        var result = new Dictionary<string, string>();
        var cells = ParseGtcaInfo(gtcainfo);
        var primary = cells.FirstOrDefault(cell => cell.Index == 1);
        if (primary is null) return result;
        result["primary-band"] = Describe(primary);
        result["ca-band"] = string.Join("\n", cells.Where(cell => cell.Index > 1).Select(Describe));
        if (primary.CellId is long ci) result["current-cellid"] = ci.ToString(CultureInfo.InvariantCulture);
        if (primary.Pci is int pci) result["phy-cellid"] = pci.ToString(CultureInfo.InvariantCulture);
        if (primary.Tac is long tac) result["tac"] = tac.ToString(CultureInfo.InvariantCulture);
        if (Regex.IsMatch(primary.Plmn, @"^\d{5,6}$")) result["plmn"] = primary.Plmn;
        return result;
    }

    // "+MTSM: 38" (°C)
    public static string ParseTemperature(string output)
    {
        var match = Regex.Match(output ?? "", @"(?im)^\s*\+MTSM:\s*(?:\d+\s*,\s*)?(-?\d+(?:\.\d+)?)");
        return match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            && value is > -50 and < 150 ? value.ToString("0.#", CultureInfo.InvariantCulture) + " °C" : "—";
    }
}
