using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace MikroTikPanel;

public sealed record BandSetting(string Key, string Title, string Prefix, HashSet<int> Current,
    HashSet<int> Available, HashSet<int> Defaults);

public static class Modem
{
    public static readonly HashSet<int> PolishLte = [1, 3, 7, 8, 20, 28, 31, 38];
    public static readonly HashSet<int> PolishNr = [1, 3, 8, 28, 38, 41, 78];
    public static HashSet<int> Numbers(string value) =>
        Regex.Matches(value, @"\d+").Select(m => int.Parse(m.Value)).Where(n => n > 0).ToHashSet();
    public static bool IsFoxconn(Dictionary<string, string> data) =>
        Regex.IsMatch(data.GetValueOrDefault("model", "") + " " + data.GetValueOrDefault("revision", ""),
            @"T99W175|DW5930e?\b|MV31[- ]?W\b|T77W968|DW5821e\b", RegexOptions.IgnoreCase);

    public static bool IsT77W968(string model) => Regex.IsMatch(model, @"T77W968|DW5821e\b", RegexOptions.IgnoreCase);
    // Foxconn T99W175 (Snapdragon X55, LTE + 5G NSA/SA) = Dell DW5930e = Lenovo MV31-W.
    public static bool IsT99W175(string model) => Regex.IsMatch(model, @"T99W175|DW5930e?\b|MV31[- ]?W\b", RegexOptions.IgnoreCase);
    public static bool IsQcfgLte(string model) => Regex.IsMatch(model, @"(?:^|[^A-Z0-9])(EP06|EG06|EM06|EG12|EG18|EM12)", RegexOptions.IgnoreCase);
    public static bool IsL850(string model) => Regex.IsMatch(model, @"\bL8[56]0[-_ ]?GL\b|\bL850\b", RegexOptions.IgnoreCase);
    // Modems with an "Auto (LTE + 3G)" / "LTE only" switch instead of 5G.
    public static bool HasLte3gMode(string model) => IsT77W968(model) || IsL850(model);
    public static bool IsLteOnly(string model) => IsT77W968(model) || IsQcfgLte(model) || IsR11e(model) || IsL850(model) || IsTelitLm(model);
    public static bool IsR11e(string model) => Regex.IsMatch(model, @"R11e-(LTE6|LTE|4G)(?:$|[_ /])", RegexOptions.IgnoreCase);
    public static bool IsFm350(string model) => Regex.IsMatch(model, @"FM350", RegexOptions.IgnoreCase);
    public static bool IsTelitLm(string model) => Regex.IsMatch(model, @"LM9[46]0", RegexOptions.IgnoreCase);
    public static bool IsTelit(string model) => Regex.IsMatch(model, @"FN980m?", RegexOptions.IgnoreCase) || IsTelitLm(model);
    public static bool SupportsNrLock(string model) => !IsLteOnly(model) && !IsTelit(model);
    // usb = modem name from /system/resource/usb (Winbox: System → Resources → Hardware), e.g. "Fibocom Wireless Inc. L850-GL".
    public static string IdentifyModel(Dictionary<string, string> data, string previous, string usb = "")
    {
        string routerModel = data.GetValueOrDefault("model", "").Trim();
        // MikroTik's own R11e cards: keep RouterOS name (their rules depend on it).
        if (IsR11e(routerModel)) return routerModel;
        // Source of truth = USB device list (System → Resources → Hardware). RouterOS model/revision only when no USB modem was found.
        string text = usb.Trim().Length > 0 ? usb : routerModel + " " + data.GetValueOrDefault("revision", "");
        if (IsT77W968(text)) return "Foxconn T77W968 / Dell DW5821e";
        if (IsT99W175(text)) return "Foxconn T99W175 / Dell DW5930e";
        var fibocom = Regex.Match(text, @"L8[56]0-GL(?:-16)?", RegexOptions.IgnoreCase);
        if (fibocom.Success) return "Fibocom " + fibocom.Value.ToUpperInvariant();
        if (IsL850(text)) return "Fibocom L850-GL";
        var quectel = Regex.Match(text, @"(?:EP06|EG18|EG12|EM12)[-_ ]?(?:EA|NA|E|A)(?=PAR|LAR|R|[_ /]|$)", RegexOptions.IgnoreCase);
        if (quectel.Success) return quectel.Value;
        // Quectel RM5xx: canonical "RM502Q-AE" so model-specific rules keep working whatever the source.
        var rm = Regex.Match(text, @"RM5\d\dQ[-_ ]?(AE|GL|EA)", RegexOptions.IgnoreCase);
        if (rm.Success) return rm.Value[..6].ToUpperInvariant() + "-" + rm.Groups[1].Value.ToUpperInvariant();
        // Name from the USB device list (vendor + product) is preferred over RouterOS "model".
        string fromUsb = UsbDisplayName(usb);
        if (fromUsb.Length > 0) return fromUsb;
        return routerModel.Length > 0 ? routerModel : previous;
    }

    // "Fibocom Wireless Inc. L850-GL" → "Fibocom L850-GL"
    public static string UsbDisplayName(string usb)
    {
        string text = Regex.Replace(usb ?? "", @"\b(?:Wireless|Inc\.?|Co\.?,?|Ltd\.?|Corp(?:oration)?\.?|Technolog(?:y|ies)|Communications?|Solutions|Limited)(?=\s|$)", " ",
            RegexOptions.IgnoreCase);
        return Regex.Replace(text, @"\s{2,}|\s*,\s*(?=\s|$)", " ").Trim(' ', ',');
    }

    private static readonly Regex UsbModem = new(
        @"Fibocom|Quectel|Foxconn|Dell|Telit|LM9[46]0|Sierra|Huawei|ZTE|SIMCom|Sequans|MikroTik R11e|L8[56]0|RM5\d\d|EP06|EG1[28]|EM12|T77W968|T99W175|DW58\d\d|DW59\d\d|FN980",
        RegexOptions.IgnoreCase);

    // RouterOS 7.2x: /system/resource/hardware (Winbox: Resources → Hardware, column Type = USB);
    // older versions: /system/resource/usb.
    public static async Task<string> ReadUsbModem(RouterApi api, CancellationToken token)
    {
        foreach (string path in new[] { "/system/resource/hardware/print", "/system/resource/usb/print" })
        {
            List<Dictionary<string, string>> rows;
            try { rows = await api.Command(path, null, token); }
            catch (InvalidOperationException) { continue; } // command not present in this RouterOS version
            foreach (var row in rows)
            {
                if (row.TryGetValue("type", out string? type) && !type.Contains("usb", StringComparison.OrdinalIgnoreCase)) continue;
                string vendor = row.GetValueOrDefault("vendor", "").Trim(), name = row.GetValueOrDefault("name", "").Trim();
                string text = (vendor + " " + name).Trim();
                if (text.Length == 0) text = string.Join(" ", row.Where(pair => pair.Key != ".id").Select(pair => pair.Value));
                if (UsbModem.IsMatch(text) && !Regex.IsMatch(text, @"Host Controller|\bhub\b", RegexOptions.IgnoreCase)) return text;
            }
        }
        return "";
    }

    public static HashSet<int> ParseQcfgBands(string output)
    {
        var match = Regex.Match(output, """\+QCFG:\s*"band",\s*(?:0x)?[\da-f]+,\s*(?:0x)?([\da-f]+),""", RegexOptions.IgnoreCase);
        var bands = new HashSet<int>();
        if (!match.Success) return bands;
        BigInteger mask = BigInteger.Parse("0" + match.Groups[1].Value, NumberStyles.HexNumber);
        for (int band = 1; mask > 0; band++, mask >>= 1) if (!mask.IsEven) bands.Add(band);
        return bands;
    }

    public static Dictionary<string, HashSet<int>> ParsePreferred(string output) =>
        Regex.Matches(output, """(?m)^\+QNWPREFCFG:\s*"([a-z0-9_]+)",\s*"?([0-9:]+)"?\s*$""")
            .ToDictionary(m => m.Groups[1].Value, m => Numbers(m.Groups[2].Value));

    // Foxconn ^BAND_PREF? / ^BAND_PREF_EXT? (T77W968, T99W175 over RouterOS or USB):
    //   "^BAND_PREF_EXT: LTE,Enable Bands :1,3,7,20,28," / "NR5G_NSA,Disable Bands :" …
    // Tolerant: optional "^BAND_PREF…:" prefix on any line, missing "Disable" line, trailing commas, ":" or "," separators.
    public static List<BandSetting> ParseFoxconnBands(string output, bool basic)
    {
        var groups = new Dictionary<string, Dictionary<string, HashSet<int>>>();
        var order = new List<string>();
        foreach (Match match in Regex.Matches(output ?? "",
            @"(?im)^[ \t]*(?:\^BAND_PREF(?:_EXT)?[ \t]*:[ \t]*)?(LTE|NR5G(?:_NSA|_SA)?|NR(?:_NSA|_SA)?)[ \t]*,[ \t]*(Enable|Disable)d?[ \t]*Bands?[ \t]*:?[ \t]*([\d,: \t]*)"))
        {
            string technology = match.Groups[1].Value.ToUpperInvariant();
            if (!groups.ContainsKey(technology)) { groups[technology] = []; order.Add(technology); }
            groups[technology][match.Groups[2].Value.ToLowerInvariant()] = Numbers(match.Groups[3].Value);
        }
        var result = new List<BandSetting>();
        foreach (string tech in order)
        {
            var states = groups[tech];
            var enabled = states.GetValueOrDefault("enable", []);
            var all = enabled.Union(states.GetValueOrDefault("disable", [])).ToHashSet();
            if (all.Count == 0) continue;
            string key = "fox_" + (basic && tech == "LTE" ? "basic_LTE" : tech);
            string title = tech switch { "LTE" => "LTE", "NR5G_NSA" or "NR_NSA" => "5G NSA", "NR5G_SA" or "NR_SA" => "5G SA", _ => "5G NSA / SA" };
            result.Add(new(key, title, tech == "LTE" ? "B" : "n", enabled, all, all));
        }
        return result;
    }

    private static readonly Dictionary<string, (Dictionary<string, HashSet<int>> Supported, Dictionary<string, HashSet<int>> Policy)> QuectelCapabilities = [];

    public static async Task<List<BandSetting>> ReadBands(RouterApi api, string name, bool foxconn, string model, CancellationToken token)
    {
        if (IsR11e(model)) return await R11eModem.ReadBands(api, name, model, token);
        if (IsTelitLm(model)) return await TelitLm.ReadBands(api, name, token);
        if (IsTelit(model)) return await TelitModem.ReadBands(api, name, token);
        if (IsL850(model)) return await FibocomL850.ReadBands(api, name, model, token);
        if (IsFm350(model)) return await Fm350.ReadBands(api, name, token);
        if (foxconn)
        {
            var extended = ParseFoxconnBands(await api.At(name, "AT^BAND_PREF_EXT?", token, true), false);
            if (extended.Count > 0 && (IsT77W968(model) || extended.Any(b => b.Title.StartsWith("5G")))) return FoxconnAuto.Apply(model, extended);
            var basic = ParseFoxconnBands(await api.At(name, "AT^BAND_PREF?", token, true), true);
            if (basic.Count > 0 || !IsT77W968(model)) return FoxconnAuto.Apply(model, basic);
            return Foxconn968.ParseSlband(await api.At(name, "AT^SLBAND?", token, true));
        }
        if (IsQcfgLte(model))
        {
            string output = await api.At(name, """AT+QCFG="band" """.Trim(), token, true);
            var current = ParseQcfgBands(output);
            // Supported bands: AT only (RouterOS show-capabilities is not used) – known module lists, else the bands enabled now.
            var supported = new HashSet<int>();
            // MikroTik R11mL-EG18-EA hardware specification, including non-Polish bands for Auto.
            if (Regex.IsMatch(model, @"EG18[-_ ]?EA", RegexOptions.IgnoreCase))
            {
                HashSet<int> known = [1, 3, 5, 7, 8, 20, 28, 38, 40, 41];
                supported = supported.Count == 0 ? known : supported.Intersect(known).ToHashSet();
            }
            if (supported.Count == 0 && Regex.IsMatch(model, @"EP06[-_ ]?E(?:$|[_ /])", RegexOptions.IgnoreCase))
                supported = [1, 3, 5, 7, 8, 20, 28, 32, 38, 40, 41];
            if (supported.Count == 0 && Regex.IsMatch(model, @"EP06[-_ ]?A(?:$|[_ /])", RegexOptions.IgnoreCase))
                supported = [2, 4, 5, 7, 12, 13, 25, 26, 29, 30, 66];
            if (supported.Count == 0) supported = [.. current];
            current.IntersectWith(supported);
            return current.Count > 0 && supported.Count > 0
                ? [new("qcfg_lte", "LTE", "B", current, supported, supported)] : [];
        }

        // Capabilities and policy do not change while the app runs: read them once per modem.
        string cacheKey = name + "|" + model;
        if (!QuectelCapabilities.TryGetValue(cacheKey, out var capabilities))
        {
            var supportedRead = ParsePreferred(await api.At(name, """AT+QNWPREFCFG="ue_capability_band" """.Trim(), token, true));
            if (Regex.IsMatch(model, @"^RM500Q-?AE(?:_[A-Z0-9]+)?$", RegexOptions.IgnoreCase))
            {
                var knownLte = Numbers("1,2,3,4,5,7,8,12,13,14,17,18,19,20,25,26,28,29,30,32,34,38,39,40,41,42,43,48,66,71");
                var knownNr = Numbers("1,2,3,5,7,8,12,20,25,28,38,40,41,48,66,71,77,78,79");
                foreach (var (key, value) in new Dictionary<string, HashSet<int>> {
                    ["lte_band"] = knownLte, ["nsa_nr5g_band"] = knownNr, ["nr5g_band"] = knownNr })
                    supportedRead[key] = supportedRead.GetValueOrDefault(key, []).Union(value).ToHashSet();
            }
            var policyRead = ParsePreferred(await api.At(name, """AT+QNWPREFCFG="policy_band" """.Trim(), token, true));
            foreach (var (key, bands) in policyRead)
                if (!supportedRead.TryGetValue(key, out var existing) || existing.Count == 0)
                    supportedRead[key] = bands;
            capabilities = (supportedRead, policyRead);
            if (supportedRead.Values.Any(bands => bands.Count > 0)) QuectelCapabilities[cacheKey] = capabilities;
        }
        var (supportedBands, policy) = capabilities;
        var groups = new[] { ("lte_band", "LTE"), ("nsa_nr5g_band", "5G NSA"), ("nr5g_band", "5G SA") }
            .Where(group => supportedBands.TryGetValue(group.Item1, out var bands) && bands.Count > 0).ToArray();
        // One round-trip: AT+QNWPREFCFG="lte_band";+QNWPREFCFG="nsa_nr5g_band";+QNWPREFCFG="nr5g_band"
        var currentAll = groups.Length == 0 ? new Dictionary<string, HashSet<int>>() : ParsePreferred(await api.At(name,
            "AT" + string.Join(";", groups.Select(group => $"+QNWPREFCFG=\"{group.Item1}\"")), token, true));
        var settings = new List<BandSetting>();
        foreach (var (key, title) in groups)
        {
            var available = supportedBands[key];
            if (!currentAll.ContainsKey(key)) // firmware without command chaining: ask separately
                foreach (var (k, v) in ParsePreferred(await api.At(name, $"AT+QNWPREFCFG=\"{key}\"", token, true))) currentAll[k] = v;
            if (currentAll.TryGetValue(key, out var enabled))
                settings.Add(new(key, title, key == "lte_band" ? "B" : "n", enabled, available,
                    policy.GetValueOrDefault(key, []).Intersect(available).ToHashSet()));
        }
        return settings;
    }

    private static bool IsOk(string output) =>
        Regex.IsMatch(output, @"(?m)^\s*OK\s*$") && !Regex.IsMatch(output, @"(?m)^\s*(?:ERROR|\+CME ERROR)");

    private static void RequireOk(string output)
    {
        if (!Regex.IsMatch(output, @"(?m)^\s*OK\s*$") || Regex.IsMatch(output, @"(?m)^\s*(?:ERROR|\+CME ERROR)"))
            throw new InvalidOperationException("Modem nie potwierdził komendy AT. Odśwież aktualne ustawienia.");
    }

    public static async Task WriteBands(RouterApi api, string name, bool foxconn, string model,
        Dictionary<string, HashSet<int>> desired, CancellationToken token)
    {
        if (IsFm350(model)) { await Fm350.WriteBands(api, name, desired, token); return; }
        if (IsTelitLm(model)) { await TelitLm.WriteBands(api, name, desired.GetValueOrDefault(TelitLm.LteKey, []), token); return; }
        if (IsTelit(model)) { await TelitModem.WriteBands(api, name, desired, token); return; }
        if (IsL850(model)) { await FibocomL850.WriteBands(api, name, model, desired.GetValueOrDefault(FibocomL850.LteKey, []), token); return; }
        var fresh = await ReadBands(api, name, foxconn, model, token);
        foreach (var (key, bands) in desired)
        {
            var setting = fresh.FirstOrDefault(b => b.Key == key);
            if (setting is null || bands.Count == 0 || !bands.IsSubsetOf(setting.Available))
                throw new InvalidOperationException("Lista pasm zmieniła się. Odśwież odczyty i wybierz pasma ponownie.");
        }
        foreach (var (key, bands) in desired)
        {
            if (key == "router_lte")
            {
                var setting = fresh.Single(b => b.Key == key);
                var row = (await api.Command("/interface/lte/print", null, token)).Single(item => item.GetValueOrDefault("name") == name);
                await api.Command("/interface/lte/set", new() { [".id"] = row[".id"],
                    ["band"] = bands.SetEquals(setting.Defaults) ? "" : string.Join(",", bands.Order()) }, token);
            }
            else if (key == "fox_slband_LTE")
            {
                var setting = fresh.Single(b => b.Key == key);
                foreach (var (action, delta) in new[] { (2, bands.Except(setting.Current)), (1, setting.Current.Except(bands)) })
                    foreach (int[] chunk in delta.Order().Chunk(15))
                        RequireOk(await api.At(name, $"AT^SLBAND=LTE,{action},{string.Join(",", chunk)}", token, true));
            }
            else if (key.StartsWith("fox_"))
            {
                var setting = fresh.Single(b => b.Key == key);
                string technology = key.Replace("fox_", "").Replace("basic_", "");
                bool basic = key is "fox_basic_LTE" or "fox_NR5G";
                string command = basic ? "AT^BAND_PREF" : "AT^BAND_PREF_EXT";
                // Auto = every band the modem accepts. Firmware lists bands it refuses to enable (e.g. in NSA), so on Auto
                // refused bands are skipped and the resulting set is remembered as this modem's "Auto".
                bool automatic = bands.SetEquals(setting.Defaults) || bands.SetEquals(setting.Available);
                // T99W175: enabling LTE B71 (above B64, second band mask) on Auto wiped bands 1..64 — leave such bands as they are.
                // Auto always targets every listed band (never a remembered set: a set saved after a firmware glitch could
                // switch off all real bands and leave the modem without network).
                var target = automatic
                    ? setting.Available.Where(b => technology != "LTE" || b <= 64 || setting.Current.Contains(b)).ToHashSet()
                    : bands;
                var refused = new List<int>();
                foreach (var (action, delta) in new[] { (2, target.Except(setting.Current)), (1, setting.Current.Except(target)) })
                {
                    foreach (int[] chunk in delta.Order().Chunk(basic ? 15 : 999))
                    {
                        string parameters = string.Join(basic ? "," : ":", chunk);
                        if (IsOk(await api.At(name, $"{command}={technology},{action},{parameters}", token, true))) continue;
                        // One band refused → the whole command fails; retry band by band.
                        foreach (int band in chunk)
                            if (!IsOk(await api.At(name, $"{command}={technology},{action},{band}", token, true))) refused.Add(band);
                    }
                }
                string query = basic ? "AT^BAND_PREF?" : "AT^BAND_PREF_EXT?";
                var after = ParseFoxconnBands(await api.At(name, query, token, true), basic).FirstOrDefault(b => b.Key == key);
                // Firmware may drop bands that were not part of the command: never leave the modem with fewer bands than asked for.
                List<int> lost = after is null ? [] : target.Except(refused).Except(after.Current).Order().ToList();
                if (after is not null && lost.Count > 0)
                {
                    foreach (int[] chunk in setting.Current.Order().Chunk(basic ? 15 : 999))
                        await api.At(name, $"{command}={technology},2,{string.Join(basic ? "," : ":", chunk)}", token, true);
                    foreach (int band in after.Current.Except(setting.Current))
                        await api.At(name, $"{command}={technology},1,{band}", token, true);
                    throw new InvalidOperationException($"Modem wyłączył pasma {string.Join(", ", lost.Select(b => setting.Prefix + b))} ({setting.Title}). Przywrócono poprzednie ustawienie.");
                }
                if (automatic)
                {
                    if (after is not null && after.Current.Count * 2 >= setting.Available.Count) FoxconnAuto.Remember(model, key, after.Current);
                }
                else if (refused.Count > 0)
                    throw new InvalidOperationException("Modem odrzucił pasma: " + string.Join(", ", refused.Order().Select(b => setting.Prefix + b)));
            }
            else
            {
                string command;
                if (key == "qcfg_lte")
                {
                    BigInteger mask = bands.Aggregate(BigInteger.Zero, (mask, band) => mask | BigInteger.One << (band - 1));
                    command = $"AT+QCFG=\"band\",0,0x{mask:X},0,1";
                }
                else command = $"AT+QNWPREFCFG=\"{key}\",{string.Join(":", bands.Order())}";
                RequireOk(await api.At(name, command, token, true));
            }
        }
    }

    public static string ParseTemperature(string output, bool foxconn)
    {
        var values = new List<double>();
        if (foxconn)
        {
            foreach (Match match in Regex.Matches(output, @"(?im)^(?:TSENS|PA|Skin Sensor):\s*([+-]?\d+(?:\.\d+)?)\s*°?C"))
                values.Add(double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
        }
        else
        {
            foreach (string line in output.Split('\n').Select(line => line.Trim()))
            {
                string[] parts;
                if (line.StartsWith("+QTEMP:"))
                {
                    parts = line[(line.IndexOf(':') + 1)..].Split(',');
                    if (parts.Length == 2) parts = parts[1..];
                }
                else
                {
                    parts = line.Split(',');
                    if (parts.Length != 3) continue;
                }
                foreach (string part in parts)
                    if (double.TryParse(part.Trim().Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out double temp))
                        values.Add(temp);
            }
        }
        return values.Count > 0 ? values.Max().ToString("0.#", CultureInfo.InvariantCulture) + " °C" : "—";
    }

    public static Dictionary<string, string> ParseDebug(string output)
    {
        var fields = new Dictionary<string, string>();
        var names = new Dictionary<string, string> { ["lte_cell_id"] = "current-cellid", ["lte_tac"] = "tac",
            ["nr_cell_id"] = "nr-cellid", ["nr_tac"] = "nr-tac", ["lte_rsrp"] = "rsrp", ["lte_rssi"] = "rssi",
            ["rsrq"] = "rsrq", ["lte_snr"] = "sinr", ["nr_rsrp"] = "nr-rsrp", ["nr_rsrq"] = "nr-rsrq", ["nr_snr"] = "nr-sinr",
            ["lte_pci"] = "phy-cellid", ["nr_pci"] = "nr-phy-cellid", ["lte_ch"] = "earfcn", ["nr_ch"] = "nr-arfcn",
            ["nr_channel"] = "nr-arfcn", ["lte_band"] = "lte-band", ["nr_band"] = "nr-band" };
        // NR lines (T99W175: after the LTE scell blocks) are part of the serving cell description too.
        string primary = Regex.Split(output, @"(?im)^\s*scell\s*:")[0] + "\n" + AtSignal.NrLines(output);
        foreach (Match match in Regex.Matches(primary, @"(\w+):\s*([^\s,]+)"))
            if (names.TryGetValue(match.Groups[1].Value.ToLowerInvariant(), out string? key)) fields.TryAdd(key, match.Groups[2].Value);
        // Cell ID / TAC may be printed in hex ("0x1A2B3C" or "1A2B3C") – RouterOS shows them in decimal.
        foreach (string key in new[] { "current-cellid", "nr-cellid", "tac", "nr-tac" })
            if (fields.TryGetValue(key, out string? raw))
            {
                string hex = Regex.Replace(raw, "^0x", "", RegexOptions.IgnoreCase);
                if ((raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(hex, "[a-fA-F]")) && Regex.IsMatch(hex, "^[0-9a-fA-F]{1,15}$"))
                    fields[key] = Convert.ToInt64(hex, 16).ToString(CultureInfo.InvariantCulture);
                else if (!Regex.IsMatch(raw, @"^\d+$")) fields.Remove(key);
            }
        var network = Regex.Match(output, @"(?i)mcc:\s*(\d{3}),\s*mnc:\s*(\d{2,3})");
        if (network.Success) fields["plmn"] = network.Groups[1].Value + network.Groups[2].Value;
        var rat = Regex.Match(output, @"(?m)^RAT:\s*(\S+)");
        if (rat.Success)
        {
            string ratValue = rat.Groups[1].Value;
            fields["data-class"] = Regex.IsMatch(ratValue, @"^LTE\s*\+\s*NR", RegexOptions.IgnoreCase) ? "LTE + 5G NSA"
                : Regex.IsMatch(ratValue, @"^NR", RegexOptions.IgnoreCase) ? "5G SA" : ratValue.Replace("_", " ");
        }
        return fields;
    }

    public static Dictionary<string, string> ParseCa(string output)
    {
        string primary = "";
        var secondary = new List<string>();
        foreach (Match match in Regex.Matches(output,
            @"(?i)\b(PCC|SCC\d*)\s+info:\s*Band is\s+(LTE_B|NR5G_N)(\d+)\s*,\s*Band_width is\s*([\d.]+)\s*MHz"))
        {
            string prefix = match.Groups[2].Value.Equals("LTE_B", StringComparison.OrdinalIgnoreCase) ? "B" : "n";
            string entry = $"{prefix}{match.Groups[3].Value}@{match.Groups[4].Value}MHz";
            if (primary.Length == 0 && match.Groups[1].Value.Equals("PCC", StringComparison.OrdinalIgnoreCase)) primary = entry;
            else secondary.Add(entry);
        }
        return primary.Length > 0 ? new() { ["primary-band"] = primary, ["ca-band"] = string.Join("\n", secondary) } : [];
    }

    public static string FormatCa(string value) => string.Join("\n",
        Regex.Split(value, @"[;\r\n]+|[,]\s*(?=[Bn]\d+\b)|\s+(?=[Bn]\d+@)", RegexOptions.IgnoreCase)
            .Select(b => b.Trim()).Where(b => b.Length > 0));

    public static async Task<string> CellLock(RouterApi api, string name, bool foxconn,
        bool nr, string action, int channel, int pci, int scs, int band, CancellationToken token, string model = "", RouterLogin? login = null)
    {
        if (IsR11e(model))
        {
            if (nr) throw new InvalidOperationException("Ten modem obsługuje tylko LTE.");
            return await R11eModem.CellLock(api, name, model, action, channel, pci, token, login);
        }
        if (IsL850(model))
            throw new InvalidOperationException("Fibocom L850-GL (Intel XMM7360) nie ma udokumentowanej komendy cell lock.");
        if (IsTelit(model))
        {
            if (nr) throw new InvalidOperationException("Profil FN980m udostępnia cell lock LTE.");
            return await TelitModem.CellLock(api, name, action, channel, pci, token);
        }
        if (IsT77W968(model))
        {
            if (nr) throw new InvalidOperationException("T77W968 obsługuje LTE, bez 5G.");
            return await Foxconn968.CellLock(api, name, action, channel, pci, token);
        }
        if (nr && IsLteOnly(model)) throw new InvalidOperationException("Ten modem obsługuje tylko LTE.");
        if (!foxconn) return await QuectelCellLock.Execute(api, name, nr, action, channel, pci, scs, band, token);
        string command = foxconn ? nr ? "AT^NR5G_LOCK" : "AT^LTE_LOCK" : $"AT+QNWLOCK=\"common/{(nr ? "5g" : "4g")}\"";
        string query = foxconn ? command + "?" : command;
        string Read(string output)
        {
            var match = Regex.Match(output, foxconn
                ? @"(?m)^\^(?:NR5G|LTE)_LOCK:\s*([^\r\n]+)"
                : @"(?m)^\+QNWLOCK:\s*""common/(?:4g|5g)"",\s*([^\r\n]+)");
            if (!match.Success) throw new InvalidOperationException("Firmware nie udostępnił ustawień blokady w wybranym trybie.");
            return match.Groups[1].Value.Contains("not set", StringComparison.OrdinalIgnoreCase) ? "0" : match.Groups[1].Value.Trim();
        }
        string current = Read(await api.At(name, query, token, true));
        if (action == "read") return current;
        if (action == "set")
        {
            if (channel < 0 || channel > (nr ? 3279165 : 262143) || pci < 0 || pci > (nr ? 1007 : 503)
                || nr && (!new[] { 15, 30, 60, 120 }.Contains(scs) || band < 1 || band > 999))
                throw new InvalidOperationException("Nieprawidłowe parametry komórki.");
            string parameters = nr
                ? foxconn ? $"{band},{Array.IndexOf(new[] { 15, 30, 60, 120 }, scs)},{channel},{pci}" : $"{pci},{channel},{scs},{band}"
                : foxconn ? $"{pci},{channel}" : $"1,{channel},{pci}";
            command += (foxconn ? "=" : ",") + parameters;
        }
        else if (!foxconn) command += ",0";
        RequireOk(await api.At(name, command, token, true));
        return Read(await api.At(name, query, token, true));
    }
}

// Remembered "Auto" band sets of Foxconn modems (bands the modem actually enabled when all were requested).
public static class FoxconnAuto
{
    private static readonly string Store = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Panel MikroTik", "foxconn-auto-v2.txt"); // v2: old file could hold broken sets
    private static Dictionary<string, HashSet<int>>? cache;

    private static string Id(string model, string key) => Regex.Replace(model, @"\s+", "_") + "|" + key;

    private static Dictionary<string, HashSet<int>> Load()
    {
        if (cache is not null) return cache;
        cache = [];
        try
        {
            foreach (string line in System.IO.File.ReadAllLines(Store))
            {
                int split = line.LastIndexOf('=');
                if (split > 0) cache[line[..split]] = Modem.Numbers(line[(split + 1)..]);
            }
        }
        catch (Exception) { }
        return cache;
    }

    public static void Remember(string model, string key, HashSet<int> bands)
    {
        var all = Load();
        all[Id(model, key)] = [.. bands];
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Store)!);
            System.IO.File.WriteAllLines(Store, all.Select(pair => pair.Key + "=" + string.Join(",", pair.Value.Order())));
        }
        catch (Exception) { }
    }

    public static List<BandSetting> Apply(string model, List<BandSetting> settings) =>
        // A remembered Auto set is trusted only if it still covers most of the listed bands.
        settings.Select(setting => Load().TryGetValue(Id(model, setting.Key), out var auto)
                && auto.Intersect(setting.Available).Count() * 2 >= setting.Available.Count
            ? setting with { Defaults = auto.Intersect(setting.Available).ToHashSet() } : setting).ToList();
}
