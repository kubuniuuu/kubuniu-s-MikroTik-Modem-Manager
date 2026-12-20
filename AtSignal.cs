using System.Globalization;
using System.Text.RegularExpressions;

namespace MikroTikPanel;

// Signal parameters read directly from the modem with AT commands.
// Keys match the RouterOS monitor fields: rsrp, rsrq, sinr, rssi, nr-rsrp, nr-rsrq, nr-sinr.
public static class AtSignal
{
    public static readonly string[] Keys = ["rsrp", "rsrq", "sinr", "rssi", "nr-rsrp", "nr-rsrq", "nr-sinr"];

    public static async Task<Dictionary<string, string>> Read(RouterApi api, string name, string model, bool foxconn, CancellationToken token)
    {
        var result = new Dictionary<string, string>();
        Task<string> Ask(string command) => AskAt(api, name, command, token);
        Task<string> Cached(string command, int maxAgeMs) => CachedAt(api, name, command, maxAgeMs, token);
        if (Modem.IsL850(model))
        {
            // +GTCAINFO? refreshes its per-cell RSRP / RSRQ / SINR much more often than +XCESQ? (which stays frozen for
            // long periods), so the primary cell values come from it; +XCESQ? only when GTCAINFO has no primary cell.
            // RSSI: +CSQ reports 0 (= unknown) on this modem in LTE → estimated from RSRP, RSRQ and the cell bandwidth.
            string gtca = await Ask("AT+GTCAINFO?");
            var primary = FibocomL850.ParseGtcaInfo(gtca).FirstOrDefault(cell => cell.Index == 1);
            var l850 = FibocomL850.ReadSignal(primary?.Rsrp is null ? await Ask("AT+XCESQ?") : "", await Cached("AT+COPS?", 5000), "");
            if (primary?.Rsrp is double pRsrp) l850["rsrp"] = Format(pRsrp);
            if (primary?.Rsrq is double pRsrq) l850["rsrq"] = Format(pRsrq);
            if (primary?.Sinr is double pSinr) l850["sinr"] = Format(pSinr);
            foreach (var (key, value) in FibocomL850.ReadCells(gtca)) l850[key] = value;
            if (EstimateRssi(l850, primary?.Bandwidth ?? "") is string rssi) l850["rssi"] = rssi;
            return l850;
        }
        return await ReadOther(api, name, model, foxconn, result, Ask, Cached, token);
    }

    // RSRQ = N·RSRP / RSSI (N = resource blocks of the cell) → RSSI = RSRP − RSRQ + 10·log10(N).
    private static string? EstimateRssi(Dictionary<string, string> values, string bandwidthMhz)
    {
        int blocks = bandwidthMhz switch { "1.4" => 6, "3" => 15, "5" => 25, "10" => 50, "15" => 75, "20" => 100, _ => 0 };
        if (blocks == 0 || !double.TryParse(values.GetValueOrDefault("rsrp"), NumberStyles.Float, CultureInfo.InvariantCulture, out double rsrp)
            || !double.TryParse(values.GetValueOrDefault("rsrq"), NumberStyles.Float, CultureInfo.InvariantCulture, out double rsrq)) return null;
        double rssi = Math.Round(rsrp - rsrq + 10 * Math.Log10(blocks), 1);
        return rssi is >= -130 and <= -10 ? Format(rssi) : null;
    }

    private static async Task<string> AskAt(RouterApi api, string name, string command, CancellationToken token)
    {
            // An unsupported command must not hide the values from the remaining ones.
            // wait=no: RouterOS returns as soon as the modem answered (wait=yes adds a long fixed wait).
            // If a modem answers too slowly for that (no final OK / ERROR), this command switches to wait=yes for good.
            string id = name + "|" + command;
            try
            {
                if (!NeedsWait.ContainsKey(id))
                {
                    string quick = await api.At(name, command, token, false);
                    if (api.IsUsb || Regex.IsMatch(quick, @"(?m)^\s*(?:OK|ERROR|\+CM[ES] ERROR.*)\s*$")) return quick;
                    NeedsWait[id] = true;
                }
                return await api.At(name, command, token, true);
            }
            catch (InvalidOperationException) { return ""; }
    }

    // Values that change rarely (operator / technology, carrier list) are re-read at most every few seconds.
    private static async Task<string> CachedAt(RouterApi api, string name, string command, int maxAgeMs, CancellationToken token)
    {
        string id = name + "|" + command;
        if (SlowCache.TryGetValue(id, out var hit) && Environment.TickCount64 - hit.Time < maxAgeMs) return hit.Output;
        string output = await AskAt(api, name, command, token);
        SlowCache[id] = (Environment.TickCount64, output);
        return output;
    }

    private static async Task<Dictionary<string, string>> ReadOther(RouterApi api, string name, string model, bool foxconn,
        Dictionary<string, string> result, Func<string, Task<string>> Ask, Func<string, int, Task<string>> Cached, CancellationToken token)
    {
        if (Modem.IsFm350(model))
            return Fm350.ReadSignal(await Ask("AT+GTCCINFO?"), await Cached("AT+GTCAINFO?", 2000), await Cached("AT+COPS?", 5000), await Ask("AT+CSQ"));
        if (Modem.IsTelit(model))
        {
            // Every Telit LTE module answers #RFSTS (TAC, Cell ID, operator); #CAINFO only on the LM9x0 family.
            var telit = TelitLm.ReadSignal(Modem.IsTelitLm(model) ? await Ask("AT#CAINFO?") : "", await Ask("AT#RFSTS"));
            if (!telit.ContainsKey("rsrp") || !telit.ContainsKey("rsrq")) Merge(telit, ParseCesq(await Ask("AT+CESQ")));
            if (!telit.ContainsKey("rssi")) Merge(telit, ParseCsq(await Ask("AT+CSQ")));
            return telit;
        }
        if (foxconn && Modem.IsT99W175(model))
        {
            // T99W175: one AT^DEBUG? gives LTE + 5G signal, Cell ID, PCI, TAC, PLMN and RAT.
            string debug = await Ask("AT^DEBUG?");
            Merge(result, ParseFoxconn(debug));
            var cell = Modem.ParseDebug(debug);
            foreach (string key in new[] { "current-cellid", "phy-cellid", "tac", "nr-cellid", "nr-phy-cellid", "plmn", "data-class" })
                if (cell.TryGetValue(key, out string? value) && value.Length > 0) result[key] = value;
            // Bands with width, EARFCN and PCI for the primary cell and every aggregated cell ("pcell:" / "scell:" blocks).
            var carriers = ParseFoxconnCarriers(debug);
            if (carriers.Count == 0) carriers = Modem.ParseCa(await Ask("AT^CA_INFO?"));
            foreach (var (key, value) in carriers) result[key] = value;
        }
        else if (foxconn)
        {
            string debug = await Ask("AT^DEBUG?");
            Merge(result, ParseFoxconn(debug));
            if (Modem.IsT77W968(model))
            {
                // EARFCN + PCI of every connected band from AT^DEBUG?, widths from AT^CA_INFO? (re-read every 10 s).
                string key = name + "|" + model;
                if (!CaInfoCache.TryGetValue(key, out var cached) || Environment.TickCount64 - cached.Time > 10000)
                    CaInfoCache[key] = cached = (Environment.TickCount64, await Ask("AT^CA_INFO?"));
                foreach (var (field, value) in ParseFoxconn968Carriers(debug, cached.Output)) result[field] = value;
            }
        }
        else if (!Modem.IsTelit(model) && !Modem.IsR11e(model))
        {
            Merge(result, ParseQeng(await Ask("AT+QENG=\"servingcell\"")));
            // USB (no RouterOS): bands / carrier aggregation from the modem itself.
            // Carrier aggregation (bands, EARFCN, PCI) from the modem itself.
            foreach (var (key, value) in ParseQcaInfo(await Cached("AT+QCAINFO", 2000))) result[key] = value;
        }

        // Vendor command (AT^DEBUG? / AT+QENG) answered: skip the slow 3GPP fallbacks.
        if (result.Count > 0) return result;
        // 3GPP fallback for anything the vendor command did not return.
        if (!result.ContainsKey("rsrp") || !result.ContainsKey("rsrq") || (!Modem.IsLteOnly(model) && !result.ContainsKey("nr-rsrp")))
            Merge(result, ParseCesq(await Ask("AT+CESQ")));
        if (!result.ContainsKey("rssi"))
            Merge(result, ParseCsq(await Ask("AT+CSQ")));
        // Cell identity from the 3GPP registration report (only present when the modem reports location: +CEREG n=2).
        foreach (var (key, value) in ParseCereg(await Cached("AT+CEREG?", 3000))) result.TryAdd(key, value);
        return result;
    }

    // +CEREG: <n>,<stat>[,"<tac>","<ci>"[,<AcT>]] — TAC / CI in hex.
    public static Dictionary<string, string> ParseCereg(string output)
    {
        var result = new Dictionary<string, string>();
        var match = Regex.Match(output ?? "", @"(?im)^\s*\+CEREG:\s*\d+\s*,\s*\d+\s*,\s*""?([0-9A-F]{1,8})""?\s*,\s*""?([0-9A-F]{1,8})""?", RegexOptions.IgnoreCase);
        if (!match.Success) return result;
        long tac = Convert.ToInt64(match.Groups[1].Value, 16), ci = Convert.ToInt64(match.Groups[2].Value, 16);
        if (tac is > 0 and < 0xFFFF) result["tac"] = tac.ToString(CultureInfo.InvariantCulture);
        if (ci is > 0 and < 0xFFFFFFF) result["current-cellid"] = ci.ToString(CultureInfo.InvariantCulture);
        return result;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Time, string Output)> SlowCache = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> NeedsWait = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Dictionary<string, string>> Identities = new();

    private static readonly Dictionary<string, string> PolishOperators = new()
    {
        ["26001"] = "Plus", ["26002"] = "T-Mobile", ["26003"] = "Orange", ["26006"] = "Play", ["26017"] = "Aero2",
        ["26034"] = "NetWorkS!", ["26045"] = "Virgin Mobile", ["26015"] = "Aero2", ["26016"] = "Aero2",
    };

    // Replacement for RouterOS "/interface/lte/monitor": model, firmware, operator, technology, registration – only AT commands.
    // scope = router address (identity is cached per router + interface).
    public static async Task<Dictionary<string, string>> ReadStatus(RouterApi api, string name, string scope, CancellationToken token)
    {
        if (api.IsUsb) return await api.Monitor(name, token); // COM port: SerialModem.Status, already AT-only
        string key = scope + "|" + name;
        if (!Identities.TryGetValue(key, out var identity))
        {
            static string Clean(string output) => output.Split('\n').Select(line => line.Trim())
                .Where(line => line.Length > 0 && !Regex.IsMatch(line, @"^(?:OK|ERROR|AT\S*|\+CM[ES] ERROR.*)$", RegexOptions.IgnoreCase))
                .Select(line => Regex.Replace(line, @"^\+\w+:\s*", "").Trim('"', ' ')).FirstOrDefault() ?? "";
            string vendor = Clean(await AskAt(api, name, "AT+CGMI", token));
            string product = Clean(await AskAt(api, name, "AT+CGMM", token));
            string revision = Clean(await AskAt(api, name, "AT+CGMR", token));
            string full = product.StartsWith(vendor.Split(' ')[0], StringComparison.OrdinalIgnoreCase) || vendor.Length == 0 ? product : vendor + " " + product;
            identity = new() { ["model"] = full.Trim(), ["revision"] = revision };
            if (full.Trim().Length > 0) Identities[key] = identity;
        }
        var result = new Dictionary<string, string>(identity);
        var cops = Regex.Match(await CachedAt(api, name, "AT+COPS?", 3000, token),
            @"\+COPS:\s*\d+\s*,\s*(\d+)\s*,\s*""([^""]*)""\s*(?:,\s*(\d+))?");
        if (cops.Success)
        {
            string op = cops.Groups[2].Value.Trim();
            if (cops.Groups[1].Value == "2" || Regex.IsMatch(op, @"^\d{5,6}$"))
            {
                result["plmn"] = op;
                op = PolishOperators.GetValueOrDefault(op, op);
            }
            result["current-operator"] = op;
            result["data-class"] = cops.Groups[3].Value switch
            {
                "7" => "LTE", "13" => "LTE + 5G NSA", "10" or "11" or "12" => "5G SA",
                "2" or "4" or "5" or "6" => "3G", "0" or "1" or "3" => "2G", _ => "—",
            };
        }
        var creg = Regex.Match(await CachedAt(api, name, "AT+CEREG?", 3000, token), @"\+CEREG:\s*\d+\s*,\s*(\d+)");
        if (creg.Success)
            result["registration-status"] = creg.Groups[1].Value switch
            {
                "1" => "registered", "5" => "roaming", "2" => "searching", "3" => "denied", "0" => "not registered", _ => "unknown",
            };
        return result;
    }

    private static void Merge(Dictionary<string, string> target, Dictionary<string, string> source)
    {
        foreach (var (key, value) in source) target.TryAdd(key, value);
    }

    private static string Format(double value) => value.ToString(value % 1 == 0 ? "0" : "0.#", CultureInfo.InvariantCulture);

    private static bool TryNumber(string text, out double value)
    {
        value = 0;
        var match = Regex.Match(text ?? "", @"[+-]?\d+(?:\.\d+)?");
        return match.Success && double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private static void Put(Dictionary<string, string> target, string key, double value, double min, double max)
    {
        if (value >= min && value <= max) target[key] = Format(value);
    }

    // Foxconn T99W175 / T77W968: AT^DEBUG? (primary cell section only).
    // Tolerant parser: accepts "lte_rsrp:-95dBm", "RSRP: -95 dBm", "PCC RSRP(dBm) = -95", "SNR:12.5dB" etc.
    public static Dictionary<string, string> ParseFoxconn(string output)
    {
        var result = new Dictionary<string, string>();
        string primary = Regex.Split(output ?? "", @"(?im)^\s*(?:scell|scc)\d*\s*:")[0];
        // T99W175 prints the 5G NSA leg ("nr_rsrp:", "nr_rsrq:", "nr_snr:") after the LTE scell blocks: keep those lines too.
        string scanned = primary + "\n" + NrLines(output);
        foreach (Match match in Regex.Matches(scanned,
            @"(?i)([a-z][a-z0-9_ ]*?(?:\([^)]*\))?)\s*[:=]\s*([+-]?\d+(?:\.\d+)?)"))
        {
            string label = Regex.Replace(match.Groups[1].Value.ToLowerInvariant(), @"\([^)]*\)", "").Trim();
            label = Regex.Replace(label, @"[\s_]+", "_");
            if (!double.TryParse(match.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)) continue;
            bool nr = Regex.IsMatch(label, @"(?:^|_)(?:nr|nr5g|5g|ss)(?:_|$)");
            string? metric = Regex.IsMatch(label, @"(?:^|_)rsrp\d*$") ? "rsrp"
                : Regex.IsMatch(label, @"(?:^|_)rsrq\d*$") ? "rsrq"
                : Regex.IsMatch(label, @"(?:^|_)(?:sinr|snr|rs_?snr)\d*$") ? "sinr"
                : Regex.IsMatch(label, @"(?:^|_)rssi\d*$") ? "rssi" : null;
            if (metric is null) continue;
            string key = nr && metric != "rssi" ? "nr-" + metric : metric;
            if (result.ContainsKey(key)) continue; // first value = primary cell / first antenna
            var (min, max) = metric switch { "rsrp" => (-160.0, -30.0), "rsrq" => (-45.0, 5.0), "sinr" => (-25.0, 50.0), _ => (-130.0, -10.0) };
            // Value right after the label, e.g. "RSRP: -96.2dBm rx_diversity: ..." -> -96.2 (per-chain list ignored).
            Put(result, key, value, min, max);
        }
        foreach (var (key, value) in ParseFoxconnCell(primary)) result[key] = value;
        return result;
    }

    // T99W175 AT^DEBUG?:
    //   pcell: lte_band:20 lte_band_width:10.0MHz
    //   channel:6200 pci:360
    //   scell: lte_band:3 lte_band_width:15.0MHz
    //   channel:1725 pci:494
    // → primary-band "B20@10MHz earfcn: 6200 phy-cellid: 360", ca-band one line per SCell (same format as RouterOS / Quectel).
    public static Dictionary<string, string> ParseFoxconnCarriers(string output)
    {
        var result = new Dictionary<string, string>();
        var secondary = new List<string>();
        foreach (Match cell in Regex.Matches((output ?? "").Replace("\r", ""),
            @"(?im)^[ \t]*(pcell|scell\d*)[ \t]*:[ \t]*(lte|nr5?g?)_band[ \t]*:[ \t]*n?(\d+)(?:[ \t]+\w*band_?width[ \t]*:[ \t]*([\d.]+)[ \t]*MHz)?[^\n]*\n[ \t]*(?:\w+_)?(?:channel|earfcn|arfcn)[ \t]*:[ \t]*(\d+)[ \t]+(?:\w+_)?pci[ \t]*:[ \t]*(\d+)"))
        {
            string prefix = cell.Groups[2].Value.StartsWith("nr", StringComparison.OrdinalIgnoreCase) ? "n" : "B";
            string width = double.TryParse(cell.Groups[4].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double mhz)
                ? "@" + Format(mhz) + "MHz" : "";
            string channel = prefix == "n" ? "nr-arfcn" : "earfcn";
            string entry = $"{prefix}{cell.Groups[3].Value}{width} {channel}: {cell.Groups[5].Value} phy-cellid: {cell.Groups[6].Value}";
            if (cell.Groups[1].Value.Equals("pcell", StringComparison.OrdinalIgnoreCase) && !result.ContainsKey("primary-band"))
            {
                result["primary-band"] = entry;
                result["phy-cellid"] = cell.Groups[6].Value;
                result["earfcn"] = cell.Groups[5].Value;
            }
            else secondary.Add(entry);
        }
        // T99W175 5G NSA leg, one value per line after the LTE cells:
        //   nr_band:n78 / nr_band_width:100.0MHz / nr_channel:640704 / nr_pci:639
        string nrText = NrLines(output);
        var nrBand = Regex.Match(nrText, @"(?im)^\s*nr_band\s*:\s*n?(\d+)\s*$");
        if (nrBand.Success)
        {
            string nrWidth = Regex.Match(nrText, @"(?im)^\s*nr_band_?width\s*:\s*([\d.]+)\s*MHz").Groups[1].Value;
            string nrChannel = Regex.Match(nrText, @"(?im)^\s*nr_(?:channel|ch|arfcn)\s*:\s*(\d+)").Groups[1].Value;
            string nrPci = Regex.Match(nrText, @"(?im)^\s*nr_pci\s*:\s*(\d+)").Groups[1].Value;
            string entry = "n" + nrBand.Groups[1].Value
                + (double.TryParse(nrWidth, NumberStyles.Float, CultureInfo.InvariantCulture, out double nrMhz) ? "@" + Format(nrMhz) + "MHz" : "")
                + (nrChannel.Length > 0 ? " nr-arfcn: " + nrChannel : "")
                + (nrPci.Length > 0 ? " phy-cellid: " + nrPci : "");
            secondary.Add(entry);
        }
        if (result.ContainsKey("primary-band")) result["ca-band"] = string.Join("\n", secondary);
        return result;
    }

    // Lines of the 5G leg in a Foxconn AT^DEBUG? answer ("nr_…:" at line start), wherever they appear.
    public static string NrLines(string? output) =>
        string.Join("\n", (output ?? "").Replace("\r", "").Split('\n').Where(line => Regex.IsMatch(line, @"^\s*nr_\w*\s*:", RegexOptions.IgnoreCase)));

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Time, string Output)> CaInfoCache = new();

    // T77W968: primary cell "BAND: 8", "EARFCN(DL/UL): 3750/21750", "eNB ID(PCI): 12089-3(40)";
    // aggregated cells in "SCell1:" … blocks with BAND / EARFCN / PCI. Bandwidths: AT^CA_INFO? ("PCC info: Band is LTE_B8, Band_width is 5.0 MHz").
    // → primary-band "B8@5MHz earfcn: 3750 phy-cellid: 40", ca-band one line per SCell.
    public static Dictionary<string, string> ParseFoxconn968Carriers(string debug, string caInfo)
    {
        var result = new Dictionary<string, string>();
        string[] sections = Regex.Split(debug ?? "", @"(?im)^\s*SCell\d*\s*:");
        string primary = sections[0];
        string earfcn = Regex.Match(primary, @"(?im)^\s*EARFCN\s*(?:\([^)]*\))?\s*:\s*(\d+)").Groups[1].Value;
        string pci = ParseFoxconnCell(primary).GetValueOrDefault("phy-cellid", "");
        if (pci.Length == 0) pci = Regex.Match(primary, @"(?im)^\s*PCI\s*:\s*(\d+)").Groups[1].Value;
        if (earfcn.Length == 0 || pci.Length == 0) return result;

        var widths = new List<(bool Primary, int Band, string Width)>();
        foreach (Match match in Regex.Matches(caInfo ?? "",
            @"(?i)\b(PCC|SCC\d*)\s+info:\s*Band is\s+LTE_B(\d+)\s*,\s*Band_width is\s*([\d.]+)\s*MHz"))
            if (double.TryParse(match.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double mhz))
                widths.Add((match.Groups[1].Value.Equals("PCC", StringComparison.OrdinalIgnoreCase), int.Parse(match.Groups[2].Value), Format(mhz)));
        string Describe(string band, string channel, string cellPci, bool isPrimary)
        {
            if (band.Length == 0) band = CellScanner.LteBand(channel).TrimStart('B');
            int number = int.TryParse(band, out int n) ? n : -1;
            int index = widths.FindIndex(w => w.Primary == isPrimary && w.Band == number);
            if (index < 0 && isPrimary) index = widths.FindIndex(w => w.Primary);
            string width = "";
            if (index >= 0) { width = "@" + widths[index].Width + "MHz"; widths.RemoveAt(index); }
            return $"B{band}{width} earfcn: {channel} phy-cellid: {cellPci}";
        }
        result["primary-band"] = Describe(Regex.Match(primary, @"(?im)^\s*BAND\s*:\s*(\d+)").Groups[1].Value, earfcn, pci, true);
        result["earfcn"] = earfcn;
        var secondary = new List<string>();
        foreach (string section in sections.Skip(1))
        {
            string channel = Regex.Match(section, @"(?i)EARFCN\s*(?:\([^)]*\))?\s*:\s*(\d+)").Groups[1].Value;
            string cellPci = Regex.Match(section, @"(?i)\bPCI\s*\)?\s*:\s*(?:\d+\s*-\s*\d+\s*\(\s*)?(\d+)").Groups[1].Value;
            if (channel.Length == 0 || cellPci.Length == 0) continue;
            secondary.Add(Describe(Regex.Match(section, @"(?i)BAND\s*:\s*(\d+)").Groups[1].Value, channel, cellPci, false));
        }
        // SCells AT^DEBUG? did not describe: keep what AT^CA_INFO? knows (band + width).
        secondary.AddRange(widths.Where(w => !w.Primary).Select(w => $"B{w.Band}@{w.Width}MHz"));
        result["ca-band"] = string.Join("\n", secondary);
        return result;
    }

    // T77W968 serving cell identity from AT^DEBUG?:
    //   "eNB ID(PCI): 12089-3(250)", "TAC: 11027", "PLMN: 260 01".
    public static Dictionary<string, string> ParseFoxconnCell(string primary)
    {
        var result = new Dictionary<string, string>();
        var enb = Regex.Match(primary, @"(?im)^\s*eNB\s*ID\s*\(PCI\)\s*:\s*(\d+)\s*-\s*(\d+)\s*\(\s*(\d+)\s*\)");
        if (enb.Success)
        {
            // E-UTRAN Cell ID = eNB ID * 256 + local cell (sector) ID.
            long cell = long.Parse(enb.Groups[1].Value) * 256 + long.Parse(enb.Groups[2].Value);
            result["current-cellid"] = cell.ToString(CultureInfo.InvariantCulture);
            result["phy-cellid"] = enb.Groups[3].Value;
        }
        var tac = Regex.Match(primary, @"(?im)^\s*TAC\s*:\s*(\d+)\s*$");
        if (tac.Success) result["tac"] = tac.Groups[1].Value;
        var plmn = Regex.Match(primary, @"(?im)^\s*PLMN\s*:\s*(\d{3})\s*[- ]?\s*(\d{2,3})\s*$");
        if (plmn.Success) result["plmn"] = plmn.Groups[1].Value + plmn.Groups[2].Value;
        return result;
    }

    // Quectel (EP06/EG18/RM5xx…): AT+QENG="servingcell" — LTE, EN-DC (LTE + NR5G-NSA) and NR5G-SA.
    public static Dictionary<string, string> ParseQeng(string output)
    {
        var result = new Dictionary<string, string>();
        foreach (Match line in Regex.Matches(output, @"(?im)^\s*\+QENG:\s*([^\r\n]+)"))
        {
            string[] fields = line.Groups[1].Value.Split(',').Select(f => f.Trim().Trim('"')).ToArray();
            string Field(int index) => index < fields.Length ? fields[index] : "";
            bool Value(int index, out double value) =>
                TryNumber(Field(index), out value) && value > -32768 && Field(index) != "-";

            int lte = Array.FindIndex(fields, f => f.Equals("LTE", StringComparison.OrdinalIgnoreCase));
            int nsa = Array.FindIndex(fields, f => f.Equals("NR5G-NSA", StringComparison.OrdinalIgnoreCase));
            int sa = Array.FindIndex(fields, f => f.Equals("NR5G-SA", StringComparison.OrdinalIgnoreCase));
            if (lte >= 0)
            {
                // …,"LTE",<FDD|TDD>,<MCC>,<MNC>,<cellID hex>,<PCI>,<EARFCN>,<band>,<UL BW>,<DL BW>,<TAC hex>,<RSRP>,…
                string mcc = Field(lte + 2), mnc = Field(lte + 3);
                if (Regex.IsMatch(mcc, @"^\d{3}$") && Regex.IsMatch(mnc, @"^\d{1,3}$")) result["plmn"] = mcc + mnc.PadLeft(2, '0');
                if (long.TryParse(Field(lte + 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long cell) && cell is > 0 and < 0xFFFFFFF)
                    result["current-cellid"] = cell.ToString(CultureInfo.InvariantCulture);
                if (int.TryParse(Field(lte + 5), out int pci) && pci is >= 0 and <= 503) result["phy-cellid"] = pci.ToString(CultureInfo.InvariantCulture);
                if (long.TryParse(Field(lte + 10), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long tac) && tac is > 0 and < 0xFFFF)
                    result["tac"] = tac.ToString(CultureInfo.InvariantCulture);
                if (int.TryParse(Field(lte + 7), out int band) && band > 0)
                {
                    string bw = Field(lte + 9) switch { "0" => "1.4", "1" => "3", "2" => "5", "3" => "10", "4" => "15", "5" => "20", _ => "" };
                    result["primary-band"] = $"B{band}" + (bw.Length > 0 ? $"@{bw}MHz" : "") + $" earfcn: {Field(lte + 6)} phy-cellid: {Field(lte + 5)}";
                }
                if (Value(lte + 11, out double rsrp)) Put(result, "rsrp", rsrp, -160, -30);
                if (Value(lte + 12, out double rsrq)) Put(result, "rsrq", rsrq, -45, 5);
                if (Value(lte + 13, out double rssi)) Put(result, "rssi", rssi, -130, -10);
                if (Value(lte + 14, out double sinr))
                {
                    // Some firmwares report LTE SINR in 1/5 dB steps (0–250 → −20…+30 dB), others (EP06/EG18) directly in dB:
                    // values above 30 can only be the 1/5 dB scale.
                    if (sinr > 30) sinr = sinr / 5 - 20;
                    Put(result, "sinr", sinr, -25, 50);
                }
            }
            else if (nsa >= 0)
            {
                if (Value(nsa + 4, out double rsrp)) Put(result, "nr-rsrp", rsrp, -160, -30);
                if (Value(nsa + 5, out double sinr)) Put(result, "nr-sinr", sinr, -25, 50);
                if (Value(nsa + 6, out double rsrq)) Put(result, "nr-rsrq", rsrq, -45, 5);
            }
            else if (sa >= 0)
            {
                if (Value(sa + 10, out double rsrp)) Put(result, "nr-rsrp", rsrp, -160, -30);
                if (Value(sa + 11, out double rsrq)) Put(result, "nr-rsrq", rsrq, -45, 5);
                if (Value(sa + 12, out double sinr)) Put(result, "nr-sinr", sinr, -25, 50);
            }
        }
        return result;
    }

    // Quectel AT+QCAINFO: +QCAINFO: "pcc",<EARFCN>,<BW RB>,"LTE BAND 3",<state>,<PCI>,… / "scc",… (NR: "NR5G BAND 78").
    public static Dictionary<string, string> ParseQcaInfo(string output)
    {
        var result = new Dictionary<string, string>();
        var secondary = new List<string>();
        foreach (Match line in Regex.Matches(output ?? "", @"(?im)^\s*\+QCAINFO:\s*""(pcc|scc)""\s*,\s*([^\r\n]+)"))
        {
            string[] f = line.Groups[2].Value.Split(',').Select(x => x.Trim().Trim('"')).ToArray();
            var band = Regex.Match(f.ElementAtOrDefault(2) ?? "", @"(LTE|NR5G)\s*BAND\s*(\d+)", RegexOptions.IgnoreCase);
            if (!band.Success) continue;
            bool nr = band.Groups[1].Value.StartsWith("NR", StringComparison.OrdinalIgnoreCase);
            // LTE: "PCC"/"SCC",<EARFCN>,<RB>,"LTE BAND n",<state>,<PCI>,<RSRP>,…
            // NR (RM50x): "SCC",<NR-ARFCN>,<bandwidth code>,"NR5G BAND n",<PCI>,<RSRP>,<RSRQ>,<SNR>
            string bw = nr ? NrBandwidth(f.ElementAtOrDefault(1)) : Fm350.Bandwidth(int.TryParse(f.ElementAtOrDefault(1), out int rb) ? rb : null);
            int pciIndex = nr ? 3 : 4;
            string entry = (nr ? "n" : "B") + band.Groups[2].Value + (bw.Length > 0 ? $"@{bw}MHz" : "")
                + (nr ? " nr-arfcn: " : " earfcn: ") + f.ElementAtOrDefault(0)
                + (f.Length > pciIndex && int.TryParse(f[pciIndex], out int pci) && pci is >= 0 and <= 1007 ? $" phy-cellid: {pci}" : "");
            if (line.Groups[1].Value.Equals("pcc", StringComparison.OrdinalIgnoreCase) && !result.ContainsKey("primary-band")) result["primary-band"] = entry;
            else secondary.Add(entry);
        }
        if (result.ContainsKey("primary-band")) result["ca-band"] = string.Join("\n", secondary);
        return result;
    }

    // Quectel NR downlink bandwidth code → MHz (0 = 5 … 12 = 100, 13 = 200, 14 = 400).
    private static string NrBandwidth(string? code) => int.TryParse(code, out int value) ? value switch
    {
        0 => "5", 1 => "10", 2 => "15", 3 => "20", 4 => "25", 5 => "30", 6 => "40", 7 => "50", 8 => "60",
        9 => "70", 10 => "80", 11 => "90", 12 => "100", 13 => "200", 14 => "400", _ => "",
    } : "";

    // 3GPP TS 27.007: +CESQ: rxlev,ber,rscp,ecno,rsrq,rsrp[,ss_rsrq,ss_rsrp,ss_sinr]
    public static Dictionary<string, string> ParseCesq(string output)
    {
        var result = new Dictionary<string, string>();
        var match = Regex.Match(output, @"(?im)^\s*\+CESQ:\s*([^\r\n]+)");
        if (!match.Success) return result;
        int[] values = match.Groups[1].Value.Split(',')
            .Select(v => int.TryParse(v.Trim(), out int n) ? n : 255).ToArray();
        int At(int index) => index < values.Length ? values[index] : 255;
        if (At(4) is >= 0 and <= 34) Put(result, "rsrq", -20 + At(4) * 0.5, -45, 5);
        if (At(5) is >= 0 and <= 97) Put(result, "rsrp", -141 + At(5), -160, -30);
        if (At(6) is >= 0 and <= 127) Put(result, "nr-rsrq", -43 + At(6) * 0.5, -45, 25);
        if (At(7) is >= 0 and <= 127) Put(result, "nr-rsrp", -157 + At(7), -160, -30);
        if (At(8) is >= 0 and <= 127) Put(result, "nr-sinr", -23 + At(8) * 0.5, -25, 50);
        return result;
    }

    // +CSQ: rssi,ber — rssi 0–31 → −113…−51 dBm, 99 = unknown.
    public static Dictionary<string, string> ParseCsq(string output)
    {
        var result = new Dictionary<string, string>();
        var match = Regex.Match(output, @"(?im)^\s*\+CSQ:\s*(\d+)");
        if (match.Success && int.Parse(match.Groups[1].Value) is var rssi and >= 0 and <= 31)
            result["rssi"] = Format(-113 + 2 * rssi);
        return result;
    }
}
