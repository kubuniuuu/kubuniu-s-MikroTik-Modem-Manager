using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace MikroTikPanel;

// Telit LM940 / LM960 (incl. LM960A18), Qualcomm, LTE only.
//   bands : AT#BND? → #BND: <GSM>,<UMTS>,<LTE mask hex>[,<LTE mask bands 65+ hex>]
//           AT#BND=<GSM>,<UMTS>,<LTE mask>[,<ext mask>] — GSM / UMTS kept as read (luci-app-modemband profile 1bc71040)
//   signal/CA : AT#CAINFO? → #CAINFO: <band>,<EARFCN>,<BW>,<PCI>,<RSRP>,<RSSI>,<RSRQ>,<SINR ×10>,<TAC hex>,… then SCell blocks
//               band code 120 + (n − 1) = LTE Bn (122 = B3), BW code 0–5 = 1.4 / 3 / 5 / 10 / 15 / 20 MHz
//   cell       : AT#RFSTS → #RFSTS: "260 03",<EARFCN>,<RSRP>,<RSSI>,<RSRQ>,<TAC hex>,<RAC>,[<TXPWR>],<DRX>,<MM>,<RRC>,<CID hex>,<IMSI>,"<operator>",…
//   temperature: AT#TEMPSENS=2 (shared with FN980m)
public static class TelitLm
{
    public const string LteKey = "telit_lm_lte";

    // modemband 1bc71040 (LM940) + B66 for LM960.
    private static readonly HashSet<int> Defaults = [1, 2, 3, 4, 5, 7, 8, 12, 13, 17, 20, 25, 26, 28, 29, 30, 38, 40, 41, 66];

    private static string[] Fields(string output)
    {
        var match = Regex.Match(output, @"(?im)^\s*#BND:\s*([^\r\n]+)");
        if (!match.Success) throw new InvalidOperationException("Telit nie udostępnił ustawień AT#BND?.\n" + output.Trim());
        string[] fields = match.Groups[1].Value.Split(',').Select(field => field.Trim()).ToArray();
        if (fields.Length is < 3 or > 4 || fields.Skip(2).Any(value => !Regex.IsMatch(value, @"\A(?:0x)?[0-9a-fA-F]+\z")))
            throw new InvalidOperationException("Nieobsługiwany format #BND tego Telita. Nie zmieniono pasm.\n" + output.Trim());
        return fields;
    }

    private static BigInteger Mask(string hex) =>
        BigInteger.Parse("0" + Regex.Replace(hex, "^0x", "", RegexOptions.IgnoreCase), NumberStyles.HexNumber);

    private static HashSet<int> Bands(BigInteger mask, int offset)
    {
        var result = new HashSet<int>();
        for (int band = 1; mask > 0 && band <= 64; band++, mask >>= 1) if (!mask.IsEven) result.Add(band + offset);
        return result;
    }

    private static HashSet<int> Enabled(string[] fields)
    {
        var bands = Bands(Mask(fields[2]), 0);
        if (fields.Length == 4) bands.UnionWith(Bands(Mask(fields[3]), 64));
        return bands;
    }

    // "#BND: (0-5),(0-22),(1-1A03B0918DF)[,(…)]" → highest mask per LTE group (if the firmware lists it this way).
    private static HashSet<int> Supported(string output)
    {
        var match = Regex.Match(output, @"(?im)^\s*#BND:\s*([^\r\n]+)");
        if (!match.Success) return [];
        string[] groups = Regex.Matches(match.Groups[1].Value, @"\(([^()]*)\)").Select(m => m.Groups[1].Value).ToArray();
        var result = new HashSet<int>();
        for (int index = 2; index < groups.Length && index < 4; index++)
        {
            var hex = Regex.Matches(groups[index], @"[0-9a-fA-F]+").LastOrDefault();
            if (hex is not null && hex.Value.Length > 1) result.UnionWith(Bands(Mask(hex.Value), index == 3 ? 64 : 0));
        }
        return result;
    }

    public sealed record CaCell(bool Primary, int Band, long Earfcn, string Bandwidth, int Pci, double? Rsrp, double? Rssi, double? Rsrq, double? Sinr);

    private static string Bandwidth(long code) => code switch { 0 => "1.4", 1 => "3", 2 => "5", 3 => "10", 4 => "15", 5 => "20", _ => "" };
    private static int? Band(long code) => code is >= 120 and <= 190 ? (int)(code - 119) : null;
    private static double? Sinr(long raw) => Math.Abs(raw) > 50 ? raw / 10.0 : raw;

    public static List<CaCell> ParseCaInfo(string output)
    {
        var result = new List<CaCell>();
        var match = Regex.Match(output ?? "", @"#CAINFO:\s*([\s\S]*?)(?:\r?\n\s*(?:OK|ERROR)\b|$)");
        if (!match.Success) return result;
        string[] raw = Regex.Replace(match.Groups[1].Value, @"\s+", "").Split(',');
        long? N(int index) => index < raw.Length && long.TryParse(raw[index], out long value) ? value : null;
        // PCell: band, EARFCN, BW, PCI, RSRP, RSSI, RSRQ, SINR×10, TAC
        if (N(0) is long pb && Band(pb) is int band && N(1) is long earfcn && N(3) is long pci)
            result.Add(new(true, band, earfcn, Bandwidth(N(2) ?? -1), (int)pci, N(4), N(5), N(6), N(7) is long s ? Sinr(s) : null));
        // SCells: look for the same block (band code, EARFCN, BW, PCI, RSRP, RSSI, RSRQ, SINR) further in the line.
        for (int i = 9; i + 7 < raw.Length; i++)
        {
            if (N(i) is not long code || Band(code) is not int scBand || N(i + 1) is not long dl || dl <= 0
                || N(i + 2) is not long bw || bw is < 0 or > 5 || N(i + 3) is not long scPci || scPci is < 0 or > 503
                || N(i + 4) is not long rsrp || rsrp is > -30 or < -160) continue;
            result.Add(new(false, scBand, dl, Bandwidth(bw), (int)scPci, rsrp, N(i + 5), N(i + 6), N(i + 7) is long s2 ? Sinr(s2) : null));
            i += 7;
        }
        return result;
    }

    private static string Describe(CaCell cell) =>
        $"B{cell.Band}" + (cell.Bandwidth.Length > 0 ? $"@{cell.Bandwidth}MHz" : "") + $" earfcn: {cell.Earfcn} phy-cellid: {cell.Pci}";

    private static string Format(double value) => value.ToString(value % 1 == 0 ? "0" : "0.#", CultureInfo.InvariantCulture);

    public static Dictionary<string, string> ReadSignal(string cainfo, string rfsts)
    {
        var result = new Dictionary<string, string>();
        var cells = ParseCaInfo(cainfo);
        if (cells.FirstOrDefault(cell => cell.Primary) is { } primary)
        {
            if (primary.Rsrp is double rsrp and < 0) result["rsrp"] = Format(rsrp);
            if (primary.Rsrq is double rsrq and < 0) result["rsrq"] = Format(rsrq);
            if (primary.Rssi is double rssi and < 0) result["rssi"] = Format(rssi);
            if (primary.Sinr is double sinr and >= -25 and <= 50) result["sinr"] = Format(sinr);
            result["phy-cellid"] = primary.Pci.ToString(CultureInfo.InvariantCulture);
            result["primary-band"] = Describe(primary);
            result["ca-band"] = string.Join("\n", cells.Where(cell => !cell.Primary).Select(Describe));
        }
        var status = Regex.Match(rfsts ?? "", @"(?im)^\s*#RFSTS:\s*([^\r\n]+)");
        if (status.Success)
        {
            string[] f = status.Groups[1].Value.Split(',').Select(field => field.Trim()).ToArray();
            string plmn = Regex.Replace(f[0].Trim('"'), @"\D", "");
            if (plmn.Length is 5 or 6) result["plmn"] = plmn;
            if (f.Length > 5 && long.TryParse(f[5], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long tac) && tac is > 0 and < 65535)
                result["tac"] = tac.ToString(CultureInfo.InvariantCulture);
            if (f.Length > 11 && long.TryParse(f[11], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long cid) && cid is > 0 and < 0xFFFFFFF)
                result["current-cellid"] = cid.ToString(CultureInfo.InvariantCulture);
            // f[12] = IMSI: deliberately not used.
            if (f.Length > 13 && f[13].Trim('"').Trim() is { Length: > 0 } op) result["current-operator"] = op;
            if (!result.ContainsKey("rsrp") && f.Length > 4)
            {
                if (double.TryParse(f[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double rsrp) && rsrp < 0) result["rsrp"] = Format(rsrp);
                if (double.TryParse(f[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double rssi) && rssi < 0) result["rssi"] = Format(rssi);
                if (double.TryParse(f[4], NumberStyles.Float, CultureInfo.InvariantCulture, out double rsrq) && rsrq < 0) result["rsrq"] = Format(rsrq);
            }
        }
        return result;
    }

    public static async Task<List<BandSetting>> ReadBands(RouterApi api, string name, CancellationToken token)
    {
        var enabled = Enabled(Fields(await api.At(name, "AT#BND?", token, true)));
        HashSet<int> available;
        try { available = Supported(await api.At(name, "AT#BND=?", token, true)); }
        catch (InvalidOperationException) { available = []; }
        if (available.Count == 0) available = [.. Defaults];
        available.UnionWith(enabled);
        return [new(LteKey, "LTE", "B", enabled, available, available)];
    }

    public static async Task WriteBands(RouterApi api, string name, HashSet<int> lte, CancellationToken token)
    {
        if (lte.Count == 0 || lte.Any(band => band is < 1 or > 128)) throw new InvalidOperationException("Wybierz co najmniej jedno pasmo LTE.");
        string[] fields = Fields(await api.At(name, "AT#BND?", token, true));
        BigInteger low = lte.Where(band => band <= 64).Aggregate(BigInteger.Zero, (mask, band) => mask | BigInteger.One << (band - 1));
        BigInteger high = lte.Where(band => band > 64).Aggregate(BigInteger.Zero, (mask, band) => mask | BigInteger.One << (band - 65));
        if (fields.Length == 3 && high > 0) throw new InvalidOperationException("Ten firmware nie obsługuje pasm powyżej B64.");
        string command = $"AT#BND={fields[0]},{fields[1]},{low:X}" + (fields.Length == 4 ? $",{high:X}" : "");
        string response = await api.At(name, command, token, true);
        if (!Regex.IsMatch(response, @"(?m)^\s*OK\s*$") || Regex.IsMatch(response, @"(?m)^\s*(?:ERROR|\+CME ERROR)"))
            throw new InvalidOperationException("Telit nie potwierdził zmiany pasm. " + response.Trim());
    }
}
