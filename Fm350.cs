using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.RegularExpressions;

namespace MikroTikPanel;

// Fibocom FM350-GL (MediaTek T700, 5G) over USB — logic ported from "Fibocom Connect FM350" (scripts/main.ps1, modules/*.psm1).
//   cells : AT+GTCCINFO?  → lines  <service 1|2>,<rat 2=UMTS 4=LTE 9=NR>,<MCC>,<MNC>,<TAC hex>,<CI hex>,<ARFCN>,<PCI>,…
//           LTE service: [8] band code, [9] BW, [10] SINR (n/2), [12] RSRP (n−141), [13] RSRQ (n/2−20)
//           NR  service: [8] band code, [9] BW, [10] SINR ((n−45)/2−1), [12] RSRP (n−157), [13] RSRQ ((n−87)/2)
//           LTE neighbour: [8] BW, [10] RSRP, [11] RSRQ · NR neighbour: [8] SINR, [10] RSRP, [11] RSRQ
//   CA    : AT+GTCAINFO?  → "PCC:<band code>,<PCI>,<ARFCN>,<DL BW>,<UL BW>,…" / "SCC n:<…>,<UL>,<band code>,<PCI>,<ARFCN>,<DL BW>,…"
//           band code 100+n = LTE Bn, 5000+n = NR nN; BW in resource blocks (25 = 5 MHz, 50 = 10, 75 = 15, 100 = 20, 500 = 100 …)
//   temp  : AT+GTSENRDTEMP=1 → +GTSENRDTEMP: 1,<m°C>
//   operator / RAT: AT+COPS? (act 7 = LTE, 13 = 5G NSA, 11 = 5G SA)
public static class Fm350
{
    private static string F(double value) => value.ToString(value % 1 == 0 ? "0" : "0.#", CultureInfo.InvariantCulture);

    private static int? Int(string[] fields, int index) =>
        index < fields.Length && int.TryParse(fields[index].Trim(), out int value) ? value : null;

    private static long? Hex(string[] fields, int index) =>
        index < fields.Length && long.TryParse(fields[index].Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long value) ? value : null;

    public static string Band(int code) => code >= 5000 ? "n" + (code - 5000) : code > 100 ? "B" + (code - 100) : "";

    public static string Bandwidth(int? blocks) => blocks switch
    {
        6 => "1.4", 15 => "3", 25 => "5", 50 => "10", 75 => "15", 100 => "20", 125 => "25", 150 => "30", 200 => "40",
        250 => "50", 300 => "60", 400 => "80", 450 => "90", 500 => "100", 1000 => "200", 2000 => "400", _ => "",
    };

    public sealed record Cell(bool Serving, string Rat, int? Mcc, int? Mnc, long? Tac, long? CellId, int? Arfcn, int? Pci,
        string Band, string Bandwidth, double? Rsrp, double? Rsrq, double? Sinr);

    public static List<Cell> ParseCells(string output)
    {
        var result = new List<Cell>();
        foreach (string raw in (output ?? "").Split('\n'))
        {
            string line = raw.Trim();
            if (!Regex.IsMatch(line, @"^[12],\d+,")) continue;
            string[] f = line.Split(',');
            bool serving = f[0] == "1";
            string rat = Int(f, 1) switch { 2 => "UMTS", 4 => "LTE", 9 => "NR", _ => "" };
            if (rat is not ("LTE" or "NR")) continue;
            long? tac = Hex(f, 4) is long t && t is not (0xFFFF or 0xFFFFFFF) ? t : null;
            long? ci = Hex(f, 5) is long c && c != 0xFFFFFFF ? c : null;
            int? arfcn = Int(f, 6), pci = Int(f, 7);
            double? rsrp, rsrq, sinr;
            string bandwidth, band = "";
            if (serving)
            {
                if (Int(f, 8) is int code) band = Band(code);
                bandwidth = Bandwidth(Int(f, 9));
                (sinr, rsrp, rsrq) = rat == "LTE"
                    ? (Lte(Int(f, 10), n => n / 2.0), Lte(Int(f, 12), n => n - 141), Lte(Int(f, 13), n => n / 2.0 - 20))
                    : (Lte(Int(f, 10), n => (n - 45) / 2.0 - 1), Lte(Int(f, 12), n => n - 157), Lte(Int(f, 13), n => (n - 87) / 2.0));
            }
            else
            {
                bandwidth = rat == "LTE" ? Bandwidth(Int(f, 8)) : "";
                sinr = rat == "NR" ? Lte(Int(f, 8), n => (n - 45) / 2.0 - 1) : null;
                rsrp = Lte(Int(f, 10), n => rat == "LTE" ? n - 141 : n - 157);
                rsrq = Lte(Int(f, 11), n => rat == "LTE" ? n / 2.0 - 20 : (n - 87) / 2.0);
            }
            if (band.Length == 0 && arfcn is int channel && rat == "LTE") band = CellScanner.LteBand(channel.ToString(CultureInfo.InvariantCulture));
            result.Add(new(serving, rat, Int(f, 2), Int(f, 3), tac, ci, arfcn, pci, band, bandwidth, rsrp, rsrq, sinr));
        }
        return result;
    }

    private static double? Lte(int? raw, Func<int, double> convert) => raw is int value && value != 255 ? convert(value) : null;

    public sealed record CaCell(bool Primary, string Band, int? Pci, int? Arfcn, string Bandwidth, int? Rssi);

    public static List<CaCell> ParseCa(string output)
    {
        var result = new List<CaCell>();
        foreach (Match match in Regex.Matches(output ?? "", @"(?im)^\s*(PCC|SCC\s*\d+)\s*:\s*([^\r\n]+)"))
        {
            string[] f = match.Groups[2].Value.Split(',');
            bool primary = match.Groups[1].Value.StartsWith("PCC", StringComparison.OrdinalIgnoreCase);
            // PCC:<band>,<pci>,<arfcn>,<dl bw>,…   SCC n:<?>,<ul>,<band>,<pci>,<arfcn>,<dl bw>,…
            int offset = primary ? 0 : 2;
            if (Int(f, offset) is not int code || Band(code) is not { Length: > 0 } band) continue;
            // Last field = RSSI in dBm (e.g. "PCC:103,223,1721,50,50,2,1,3,3,-68").
            int? rssi = Int(f, f.Length - 1) is int last && last is < -20 and > -130 ? last : null;
            result.Add(new(primary, band, Int(f, offset + 1), Int(f, offset + 2), Bandwidth(Int(f, offset + 3)), rssi));
        }
        return result;
    }

    private static string Describe(string band, string bandwidth, int? arfcn, int? pci) =>
        band + (bandwidth.Length > 0 ? $"@{bandwidth}MHz" : "") + (arfcn is int a ? $" earfcn: {a}" : "") + (pci is int p ? $" phy-cellid: {p}" : "");

    public static Dictionary<string, string> ReadSignal(string gtccinfo, string gtcainfo, string cops, string csq = "")
    {
        var result = new Dictionary<string, string>();
        var cells = ParseCells(gtccinfo);
        var lte = cells.FirstOrDefault(cell => cell.Serving && cell.Rat == "LTE");
        var nr = cells.FirstOrDefault(cell => cell.Serving && cell.Rat == "NR");
        if (lte is not null)
        {
            if (lte.Rsrp is double rsrp) result["rsrp"] = F(rsrp);
            if (lte.Rsrq is double rsrq) result["rsrq"] = F(rsrq);
            if (lte.Sinr is double sinr) result["sinr"] = F(sinr);
        }
        if (nr is not null)
        {
            if (nr.Rsrp is double rsrp) result["nr-rsrp"] = F(rsrp);
            if (nr.Rsrq is double rsrq) result["nr-rsrq"] = F(rsrq);
            if (nr.Sinr is double sinr) result["nr-sinr"] = F(sinr);
        }
        var anchor = lte ?? nr;
        if (anchor is not null)
        {
            if (anchor.CellId is long ci) result["current-cellid"] = ci.ToString(CultureInfo.InvariantCulture);
            if (anchor.Pci is int pci) result["phy-cellid"] = pci.ToString(CultureInfo.InvariantCulture);
            if (anchor.Tac is long tac) result["tac"] = tac.ToString(CultureInfo.InvariantCulture);
            if (anchor.Mcc is int mcc && anchor.Mnc is int mnc) result["plmn"] = $"{mcc:000}{mnc:00}";
        }
        var ca = ParseCa(gtcainfo);
        // GTCAINFO may list two PCC lines (LTE anchor + NR leg in NSA): first = primary, the rest are shown with the SCCs.
        var primary = ca.FirstOrDefault(cell => cell.Primary);
        if (primary is not null)
        {
            result["primary-band"] = Describe(primary.Band, primary.Bandwidth, primary.Arfcn, primary.Pci);
            if (primary.Rssi is int rssi) result["rssi"] = rssi.ToString(CultureInfo.InvariantCulture);
            result["ca-band"] = string.Join("\n", ca.Where(cell => cell != primary).Select(cell => Describe(cell.Band, cell.Bandwidth, cell.Arfcn, cell.Pci)));
        }
        else if (anchor is not null && anchor.Band.Length > 0)
            result["primary-band"] = Describe(anchor.Band, anchor.Bandwidth, anchor.Arfcn, anchor.Pci);
        // Fallback RSSI from +CSQ (0–31 → −113 + 2n dBm).
        var quality = Regex.Match(csq ?? "", @"\+CSQ:\s*(\d+)");
        if (!result.ContainsKey("rssi") && quality.Success && int.Parse(quality.Groups[1].Value) is var n and >= 0 and <= 31)
            result["rssi"] = (-113 + 2 * n).ToString(CultureInfo.InvariantCulture);
        var op = Regex.Match(cops ?? "", @"\+COPS:\s*\d+\s*,\s*\d+\s*,\s*""([^""]*)""\s*(?:,\s*(\d+))?");
        if (op.Success)
        {
            result["current-operator"] = op.Groups[1].Value;
            result["data-class"] = op.Groups[2].Value switch { "7" => "LTE", "13" => "5G NSA", "11" => "5G SA", "2" or "6" => "UMTS", "4" => "HSDPA", "5" => "HSUPA", _ => "—" };
        }
        return result;
    }

    // "+GTSENRDTEMP: 1,45000" → 45 °C
    public static string ParseTemperature(string output)
    {
        var match = Regex.Match(output ?? "", @"\+GTSENRDTEMP:\s*\d+\s*,\s*(-?\d+)");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out int value)) return "—";
        double celsius = Math.Abs(value) > 1000 ? value / 1000.0 : value;
        return celsius.ToString("0.#", CultureInfo.InvariantCulture) + " °C";
    }

    // ---- Band selection: AT+GTACT=<RAT>,<pref1>,<pref2>,<band>…  (LTE Bn = 100+n, NR nN = 5000+n, "0" = all bands)
    public const string LteKey = "fm350_lte", NrKey = "fm350_nr";

    // FM350-GL hardware bands (used when the firmware does not list them in AT+GTACT=?).
    private static readonly int[] DefaultLte = [1, 2, 3, 4, 5, 7, 8, 12, 13, 14, 17, 18, 19, 20, 25, 26, 28, 29, 30, 32, 34, 38, 39, 40, 41, 42, 43, 46, 48, 66, 71];
    private static readonly int[] DefaultNr = [1, 2, 3, 5, 7, 8, 12, 13, 14, 18, 20, 25, 26, 28, 29, 30, 38, 40, 41, 48, 66, 70, 71, 77, 78, 79];

    private sealed record Gtact(string Rat, string Pref1, string Pref2, List<int> Other, HashSet<int> Lte, HashSet<int> Nr, bool All);

    private static Gtact ParseGtact(string output)
    {
        var match = Regex.Match(output ?? "", @"\+GTACT:\s*([^\r\n]+)");
        if (!match.Success) throw new InvalidOperationException("FM350 nie udostępnił ustawień AT+GTACT?.\n" + (output ?? "").Trim());
        string[] f = match.Groups[1].Value.Split(',').Select(x => x.Trim()).ToArray();
        var codes = f.Skip(3).Select(x => int.TryParse(x, out int v) ? v : -1).Where(v => v >= 0).ToList();
        return new(f[0], f.ElementAtOrDefault(1) ?? "", f.ElementAtOrDefault(2) ?? "",
            codes.Where(c => c is > 0 and < 100).ToList(),
            codes.Where(c => c is > 100 and < 1000).Select(c => c - 100).ToHashSet(),
            codes.Where(c => c > 5000).Select(c => c - 5000).ToHashSet(),
            codes.Count == 0 || codes.Contains(0));
    }

    private static (HashSet<int> Lte, HashSet<int> Nr) ParseSupported(string output)
    {
        var match = Regex.Match(output ?? "", @"\+GTACT:\s*([^\r\n]+)");
        if (!match.Success) return (new(), new());
        var codes = Regex.Matches(Regex.Replace(match.Groups[1].Value, @"\([^)]*\)", ""), @"\d+").Select(m => int.Parse(m.Value)).ToList();
        return (codes.Where(c => c is > 100 and < 1000).Select(c => c - 100).ToHashSet(), codes.Where(c => c > 5000).Select(c => c - 5000).ToHashSet());
    }

    public static async Task<List<BandSetting>> ReadBands(RouterApi api, string name, CancellationToken token)
    {
        var current = ParseGtact(await api.At(name, "AT+GTACT?", token, true));
        (HashSet<int> lte, HashSet<int> nr) supported;
        try { supported = ParseSupported(await api.At(name, "AT+GTACT=?", token, true)); }
        catch (InvalidOperationException) { supported = (new(), new()); }
        HashSet<int> lteAll = supported.lte.Count > 0 ? supported.lte : [.. DefaultLte];
        HashSet<int> nrAll = supported.nr.Count > 0 ? supported.nr : [.. DefaultNr];
        lteAll.UnionWith(current.Lte); nrAll.UnionWith(current.Nr);
        var result = new List<BandSetting>
        {
            new(LteKey, "LTE", "B", current.All || current.Lte.Count == 0 ? [.. lteAll] : current.Lte, lteAll, lteAll),
        };
        // RAT without NR (e.g. LTE only) keeps the NR list hidden.
        if (current.All || current.Nr.Count > 0 || current.Rat is "14" or "16" or "17" or "20")
            result.Add(new(NrKey, "5G", "n", current.All || current.Nr.Count == 0 ? [.. nrAll] : current.Nr, nrAll, nrAll));
        return result;
    }

    public static async Task WriteBands(RouterApi api, string name, Dictionary<string, HashSet<int>> desired, CancellationToken token)
    {
        var current = ParseGtact(await api.At(name, "AT+GTACT?", token, true));
        var bands = await ReadBands(api, name, token);
        HashSet<int> Pick(string key) => desired.TryGetValue(key, out var chosen) ? chosen
            : bands.FirstOrDefault(b => b.Key == key)?.Current ?? [];
        var lte = Pick(LteKey); var nr = Pick(NrKey);
        if (lte.Count == 0 && nr.Count == 0) throw new InvalidOperationException("Wybierz co najmniej jedno pasmo.");
        bool allLte = bands.FirstOrDefault(b => b.Key == LteKey) is not { } l || lte.SetEquals(l.Available);
        bool allNr = bands.FirstOrDefault(b => b.Key == NrKey) is not { } n || nr.SetEquals(n.Available);
        // Both groups complete → "0" (all bands), like Fibocom Connect. Otherwise list every enabled band explicitly.
        string list = allLte && allNr ? "0" : string.Join(",", current.Other
            .Concat(lte.Order().Select(b => b + 100)).Concat(nr.Order().Select(b => b + 5000)));
        string response = await api.At(name, $"AT+GTACT={current.Rat},{current.Pref1},{current.Pref2},{list}", token, true);
        if (Error(response) || !Regex.IsMatch(response, @"(?m)^\s*OK\s*$"))
            throw new InvalidOperationException("FM350 nie potwierdził zmiany pasm.\n" + response.Trim());
    }

    public sealed record IpConfig(string Address, string Gateway, string[] Dns);

    private static bool Error(string response) => Regex.IsMatch(response, @"(?m)^\s*(?:ERROR|\+CM[ES] ERROR)");

    // Already attached to the packet network (e.g. connection managed by Windows / earlier session): do not touch it.
    public static async Task<bool> Attached(SerialModem modem, CancellationToken token) =>
        Regex.IsMatch(await modem.At("AT+CGATT?", token), @"\+CGATT:\s*1");

    // IP of PDP context 1 (null = not connected).
    public static async Task<IpConfig?> CurrentIp(SerialModem modem, CancellationToken token)
    {
        string response = await modem.At("AT+CGPADDR=1;+GTDNS=1", token);
        var ip = Regex.Match(response, @"\+CGPADDR:\s*1\s*,\s*""?(\d+\.\d+\.\d+\.\d+)");
        if (!ip.Success || ip.Groups[1].Value == "0.0.0.0") return null;
        string address = ip.Groups[1].Value;
        var dns = Regex.Match(response, @"\+GTDNS:\s*1\s*,\s*""?([\d.]+)""?\s*(?:,\s*""?([\d.]+)""?)?");
        string[] servers = dns.Success ? new[] { dns.Groups[1].Value, dns.Groups[2].Value }.Where(s => Regex.IsMatch(s, @"^\d+\.\d+\.\d+\.\d+$") && s != "0.0.0.0").ToArray() : [];
        // Same as Fibocom Connect: gateway = x.y.z.1, mask /24.
        return new(address, string.Join(".", address.Split('.').Take(3)) + ".1", servers.Length > 0 ? servers : ["8.8.8.8", "1.1.1.1"]);
    }

    // Connection sequence of Fibocom Connect FM350 (main.ps1, "Initialize connection").
    public static async Task<IpConfig> Initialize(SerialModem modem, string apn, Action<string> progress, CancellationToken token)
    {
        async Task<string> Run(string command, int timeoutMs = 15000) => await modem.At(command, token, timeoutMs);
        async Task Must(string command, string failure, int timeoutMs = 15000)
        {
            string response = await Run(command, timeoutMs);
            if (Error(response)) throw new InvalidOperationException(failure + "\n" + response.Trim());
        }
        progress("sprawdzanie karty SIM…");
        await Run("AT+CMEE=2");
        if (!Regex.IsMatch(await Run("AT+CPIN?"), @"\+CPIN:\s*READY", RegexOptions.IgnoreCase))
            throw new InvalidOperationException("Sprawdź kartę SIM (brak +CPIN: READY lub wymagany PIN).");
        string version = await Run("AT+GTPKGVER?");
        bool gl16 = Regex.IsMatch(version, @"\+GTPKGVER:\s*""?11600");

        progress("inicjalizacja połączenia…");
        foreach (string command in new[] { "AT+CFUN=1", "AT+CGPIAF=1,0,0,0", "AT+CREG=0", "AT+CGREG=0", "AT+CEREG=0", "AT+CGATT=0", "AT+COPS=2", "AT+COPS=3,0",
            "AT+CGDCONT=0,\"IPV4V6\"", $"AT+CGDCONT=1,\"IPV4V6\",\"{apn}\"" })
            await Run(command);
        // NR + LTE + UMTS, all bands (FM350-GL-16: "4,3,2,0").
        await Must(gl16 ? "AT+GTACT=4,3,2,0" : "AT+GTACT=20,6,3,0", "Nie udało się ustawić preferowanych pasm.");
        await Task.Delay(3000, token); // AT+GTACT also registers; avoid "SIM busy"

        progress("rejestracja w sieci…");
        await Must("AT+COPS=0", "Nie udało się zarejestrować w sieci.", 60000);
        await Must("AT+CGATT=1", "Nie udało się podłączyć do transmisji danych (CGATT).");
        await Must("AT+CGACT=1,1", "Nie udało się aktywować kontekstu PDP (CGACT).", 30000);

        progress("nawiązywanie połączenia…");
        var started = Environment.TickCount64;
        while (true)
        {
            string response = await Run("AT+CGATT?;+CSQ?");
            if (Regex.IsMatch(response, @"\+CGATT:\s*1") && !Regex.IsMatch(response, @"\+CSQ:\s*99")) break;
            if (Environment.TickCount64 - started > 60000) throw new InvalidOperationException("Modem nie połączył się z siecią w ciągu 60 s.");
            await Task.Delay(2000, token);
        }
        return await CurrentIp(modem, token) ?? throw new InvalidOperationException("Modem nie otrzymał adresu IP.");
    }

    public static bool WindowsHasAddress(string address) =>
        NetworkInterface.GetAllNetworkInterfaces().Any(adapter => adapter.GetIPProperties().UnicastAddresses.Any(a => a.Address.ToString() == address));

    // Static IPv4 on the modem's network adapter (same steps as Initialize-Network in network.psm1). Needs administrator rights (UAC).
    public static async Task ConfigureWindows(string containerId, IpConfig ip, CancellationToken token)
    {
        if (containerId.Length == 0) throw new InvalidOperationException("Nie znaleziono karty sieciowej modemu (brak ContainerID).");
        string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        string script = $$"""
            $ErrorActionPreference = 'Stop'
            $c = {{Quote(containerId.Trim('{', '}').ToLowerInvariant())}}
            $ip = {{Quote(ip.Address)}}; $gw = {{Quote(ip.Gateway)}}; $dns = @({{string.Join(",", ip.Dns.Select(Quote))}})
            $a = Get-NetAdapter | Where-Object { $_.PnPDeviceID -and ("$((Get-PnpDeviceProperty -InstanceId $_.PnPDeviceID -KeyName DEVPKEY_Device_ContainerId -ErrorAction SilentlyContinue).Data)".Trim('{','}').ToLower() -eq $c) } | Select-Object -First 1
            if (-not $a) { exit 2 }
            $i = $a.ifIndex; $mac = $a.MacAddress
            $a | Enable-NetAdapter -Confirm:$false | Out-Null
            Disable-NetAdapterBinding -Name $a.Name | Out-Null
            Enable-NetAdapterBinding -Name $a.Name -ComponentID ms_tcpip | Out-Null
            Start-Sleep -Milliseconds 100
            Get-NetIPAddress -ifIndex $i -AddressFamily IPv4 -ErrorAction SilentlyContinue | Remove-NetIPAddress -Confirm:$false | Out-Null
            Get-NetNeighbor -ifIndex $i -LinkLayerAddress $mac -ErrorAction SilentlyContinue | Remove-NetNeighbor -Confirm:$false | Out-Null
            Get-NetRoute -ifIndex $i -AddressFamily IPv4 -ErrorAction SilentlyContinue | Remove-NetRoute -Confirm:$false | Out-Null
            Set-DnsClientServerAddress -InterfaceIndex $i -ResetServerAddresses -Confirm:$false | Out-Null
            Start-Sleep -Milliseconds 100
            Set-NetIPInterface -ifIndex $i -Dhcp Disabled
            New-NetIPAddress -ifIndex $i -AddressFamily IPv4 -IPAddress $ip -PrefixLength 24 -PolicyStore ActiveStore | Out-Null
            New-NetNeighbor -ifIndex $i -AddressFamily IPv4 -IPAddress $ip -LinkLayerAddress $mac -ErrorAction SilentlyContinue | Out-Null
            New-NetNeighbor -ifIndex $i -AddressFamily IPv4 -IPAddress $gw -LinkLayerAddress $mac -ErrorAction SilentlyContinue | Out-Null
            Start-Sleep -Milliseconds 100
            New-NetRoute -ifIndex $i -NextHop $gw -DestinationPrefix '0.0.0.0/0' -RouteMetric 0 -PolicyStore ActiveStore | Out-Null
            Start-Sleep -Milliseconds 100
            Set-DnsClient -InterfaceIndex $i -RegisterThisConnectionsAddress $false | Out-Null
            Set-DnsClientServerAddress -InterfaceIndex $i -ServerAddresses $dns | Out-Null
            exit 0
            """;
        var start = new ProcessStartInfo("powershell.exe",
            "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)))
        { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
        Process process;
        try { process = Process.Start(start) ?? throw new InvalidOperationException("Nie uruchomiono PowerShell."); }
        catch (System.ComponentModel.Win32Exception) { throw new InvalidOperationException("Konfiguracja karty sieciowej wymaga zgody administratora (UAC)."); }
        using (process)
        {
            await process.WaitForExitAsync(token);
            if (process.ExitCode == 2) throw new InvalidOperationException("Nie znaleziono karty sieciowej modemu w Windows (sprawdź sterownik).");
            if (process.ExitCode != 0) throw new InvalidOperationException($"Konfiguracja karty sieciowej nie powiodła się (kod {process.ExitCode}).");
        }
    }
}
