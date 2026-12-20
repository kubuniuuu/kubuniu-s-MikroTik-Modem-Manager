using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MikroTikPanel;

public sealed record CellIdentity(string Radio, long Cell, long? Tac, string Plmn, bool Nsa);
public sealed record BtsLocation(string Description, double? Latitude = null, double? Longitude = null);

public sealed class LocationService
{
    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
    private readonly Dictionary<CellIdentity, BtsLocation> cache = [];
    private Dictionary<(string Radio, int Mcc, int Mnc, long Cell), List<(long? Tac, BtsLocation Location)>> local = [];
    private DateTimeOffset blockedUntil;
    private string apiKey = "";
    public string ApiKey
    {
        get => apiKey;
        set { apiKey = value; cache.Clear(); }
    }

    public LocationService()
    {
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Panel-MikroTik/2.0");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }
    private static long? Number(string value)
    {
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long hex) ? hex : null;
        return long.TryParse(value, out long number) ? number : null;
    }
    public static CellIdentity? Identify(Dictionary<string, string> data, string fallbackPlmn = "")
    {
        string technology = data.GetValueOrDefault("data-class", data.GetValueOrDefault("access-technology", "")).ToUpperInvariant();
        bool nsa = technology.Contains("NSA");
        string radio = nsa || technology.Contains("LTE") ? "LTE" : technology.Contains("NR") || technology.Contains("5G") ? "NR" : "";
        string cell = radio == "NR" ? data.GetValueOrDefault("nr-cellid", data.GetValueOrDefault("current-cellid", "")) : data.GetValueOrDefault("current-cellid", "");
        if (radio.Length == 0 || Number(cell) is not { } id) return null;
        string plmn = fallbackPlmn;
        foreach (string key in new[] { "plmn", "mcc-mnc", "current-operator" })
        {
            var match = Regex.Match(data.GetValueOrDefault(key, ""), @"^(\d{3})[- ]?(\d{2,3})$");
            if (match.Success) { plmn = match.Groups[1].Value + match.Groups[2].Value; break; }
        }
        if (data.TryGetValue("mcc", out string? mcc) && data.TryGetValue("mnc", out string? mnc)
            && Regex.IsMatch(mcc + mnc, @"^\d{5,6}$")) plmn = mcc + mnc;
        long? tac = Number(data.GetValueOrDefault(radio == "NR" ? "nr-tac" : "tac", ""));
        return new(radio, id, tac, plmn, nsa);
    }

    public static async Task<string> ReadPlmn(RouterApi api, string name, bool foxconn, CancellationToken token)
    {
        if (foxconn)
        {
            var fields = Modem.ParseDebug(await api.At(name, "AT^DEBUG?", token, true));
            return fields.GetValueOrDefault("plmn", "");
        }
        string output = await api.At(name, "AT+QNWINFO", token);
        var match = Regex.Match(output, """(?m)^\+QNWINFO:\s*"[^"]+",\s*"(\d{5,6})"\s*,""");
        if (match.Success) return match.Groups[1].Value;
        output = await api.At(name, "AT+COPS?", token);
        return Regex.Match(output, """(?m)^\+COPS:\s*\d+,\s*2,\s*"(\d{5,6})" """.Trim()).Groups[1].Value;
    }

    public int Import(string path)
    {
        var database = new Dictionary<(string, int, int, long), List<(long?, BtsLocation)>>();
        foreach (string line in File.ReadLines(path))
        {
            string[] row = line.TrimStart('\uFEFF').Split(';').Select(s => s.Trim()).ToArray();
            if (row.Length < 10 || row[0] is not ("4G" or "5G")
                || !int.TryParse(row[1], out int mcc) || !int.TryParse(row[2], out int mnc)
                || !long.TryParse(row[3], out long cell)) continue;
            if (row[0] == "4G" && cell is >= 0 and <= 255 && long.TryParse(row[5], out long enb) && enb is > 0 and < 1048576)
                cell += enb * 256;
            if (cell <= 0 || cell == int.MaxValue || cell >= (row[0] == "4G" ? 1L << 28 : 1L << 36)) continue;
            long? tac = long.TryParse(row[4], out long area) && area is >= 0 and < 16777216 ? area : null;
            var coordinates = Coordinates(row[7], row[8]);
            string description = Regex.Replace(row[9], @"#\[([^\[\]]{1,16})\]", "$1");
            if (description.Length == 0 && coordinates is null) continue;
            var key = (row[0] == "4G" ? "LTE" : "NR", mcc, mnc, cell);
            if (!database.ContainsKey(key)) database[key] = [];
            database[key].Add((tac, new(description + " · NetMonster", coordinates?.Lat, coordinates?.Lon)));
        }
        if (database.Count == 0) throw new InvalidOperationException("Plik .ntm nie zawiera lokalizacji komórek LTE lub 5G.");
        local = database;
        cache.Clear();
        return database.Count;
    }
    private static (double Lat, double Lon)? Coordinates(string? latitude, string? longitude)
    {
        return double.TryParse(latitude, NumberStyles.Float, CultureInfo.InvariantCulture, out double lat)
            && double.TryParse(longitude, NumberStyles.Float, CultureInfo.InvariantCulture, out double lon)
            && lat is >= -90 and <= 90 && lon is >= -180 and <= 180 ? (lat, lon) : null;
    }
    private static string Get(JsonElement element, string field) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(field, out var value) ? value.ToString() : "";
    private static JsonElement Object(JsonElement element, string field) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(field, out var value) ? value : default;

    public async Task<BtsLocation> Lookup(CellIdentity cell, CancellationToken token)
    {
        if (!Regex.IsMatch(cell.Plmn, @"^\d{5,6}$")) return new("Modem nie podał kodu sieci MCC/MNC.");
        int mcc = int.Parse(cell.Plmn[..3]), mnc = int.Parse(cell.Plmn[3..]);
        if (local.TryGetValue((cell.Radio, mcc, mnc, cell.Cell), out var entries))
        {
            var matching = entries.Where(e => !cell.Tac.HasValue || e.Tac == cell.Tac).ToList();
            if (matching.Count == 0) matching = entries.Where(e => e.Tac is null).ToList();
            var candidates = matching.Select(e => e.Location).Distinct().ToList();
            if (candidates.Count == 1) return candidates[0];
        }
        if (cache.TryGetValue(cell, out var cached)) return cached;
        if (DateTimeOffset.UtcNow < blockedUntil) return new("Limit zapytań API. Spróbuj później.");
        if (ApiKey.Length > 0 && mcc == 260)
        {
            try
            {
                string query = $"{(cell.Radio == "LTE" ? "ecid" : "nci")}:{cell.Cell} mnc:{cell.Plmn}";
                using var request = new HttpRequestMessage(HttpMethod.Post, "https://btsearch.pl/api/v1/search")
                { Content = JsonContent.Create(new { query }) };
                request.Headers.Add("X-Api-Key", ApiKey);
                using var response = await http.SendAsync(request, token);
                response.EnsureSuccessStatusCode();
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                var found = new HashSet<BtsLocation>();
                foreach (var station in document.RootElement.GetProperty("data").EnumerateArray())
                {
                    if (Get(Object(station, "operator"), "mnc") != cell.Plmn) continue;
                    bool exact = station.GetProperty("cells").EnumerateArray().Any(item =>
                    {
                        var details = Object(item, "details");
                        string tac = Get(details, cell.Radio == "LTE" ? "tac" : "nrtac");
                        return Get(details, cell.Radio == "LTE" ? "ecid" : "nci") == cell.Cell.ToString()
                            && (!cell.Tac.HasValue || tac.Length == 0 || tac == cell.Tac.ToString());
                    });
                    if (!exact) continue;
                    var location = Object(station, "location");
                    var point = Coordinates(Get(location, "latitude"), Get(location, "longitude"));
                    string address = string.Join(", ", new[] { Get(location, "city"), Get(location, "address") }.Where(s => s.Length > 0));
                    if (point is not null || address.Length > 0) found.Add(new(address + " · BTSearch", point?.Lat, point?.Lon));
                }
                if (found.Count == 1) return cache[cell] = found.Single();
            }
            catch (HttpRequestException) { }
        }
        string url = $"https://mcc-mnc.org/api/v1/cells?mcc={mcc}&mnc={mnc}&cell={cell.Cell}&radio={cell.Radio}"
            + (cell.Tac.HasValue ? $"&area={cell.Tac}" : "");
        using var fallback = await http.GetAsync(url, token);
        if (fallback.StatusCode == HttpStatusCode.TooManyRequests)
        {
            blockedUntil = DateTimeOffset.UtcNow + (fallback.Headers.RetryAfter?.Delta ?? TimeSpan.FromHours(1));
            return new("Limit zapytań API mcc-mnc.org.");
        }
        if (fallback.StatusCode == HttpStatusCode.Forbidden)
            return new("API odmówiło dostępu. BTSearch lub plik NetMonster mogą uzupełnić lokalizację.");
        fallback.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await fallback.Content.ReadAsStringAsync(token));
        var matches = new HashSet<(double Lat, double Lon)>();
        foreach (var item in json.RootElement.GetProperty("data").EnumerateArray())
        {
            if (Get(item, "radio") != cell.Radio || Number(Get(item, "cell")) != cell.Cell
                || Number(Get(item, "mcc")) != mcc || Number(Get(item, "mnc")) != mnc
                || cell.Tac.HasValue && Number(Get(item, "area")) != cell.Tac) continue;
            if (Coordinates(Get(item, "lat"), Get(item, "lon")) is { } point) matches.Add(point);
        }
        bool truncated = Object(json.RootElement, "meta").ValueKind == JsonValueKind.Object
            && Get(Object(json.RootElement, "meta"), "truncated") == "True";
        return cache[cell] = matches.Count == 1 && !truncated
            ? new("Szacunek OpenCelliD · CC BY-SA 4.0", matches.Single().Lat, matches.Single().Lon)
            : new(matches.Count == 0 ? "Brak tej komórki w bazie. Możesz wczytać plik NetMonster." : "Kilka dopasowań. Potrzebny jest jednoznaczny TAC.");
    }
}
