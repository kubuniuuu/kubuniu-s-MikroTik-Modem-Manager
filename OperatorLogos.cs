using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MikroTikPanel;

public sealed record OperatorBrand(string Key, string Name, string[] Aliases);

// Polish mobile operators / MVNO brands (MCC 260) and their logo files.
// Logo = PNG/JPG named after Key, e.g. "orange.png":
//   • built into the .exe from the project folder Assets/Operators/, or
//   • dropped next to the .exe in the folder "Operatorzy" (overrides the built-in one, no rebuild needed).
public static class OperatorLogos
{
    public static readonly OperatorBrand[] Brands =
    [
        new("plus", "Plus", ["plus", "plusgsm", "plus pl", "polkomtel"]),
        new("t-mobile", "T-Mobile", ["t-mobile", "tmobile", "t-mobile.pl", "t-mobile pl", "era", "era gsm"]),
        new("orange", "Orange", ["orange", "orange pl", "orange polska", "idea"]),
        new("play", "Play", ["play", "p4", "play pl"]),
        new("aero2", "Aero2", ["aero2", "aero 2", "centernet", "mobyland"]),
        new("virgin", "Virgin Mobile", ["virgin", "virgin mobile"]),
        new("heyah", "Heyah", ["heyah"]),
        new("nju", "nju mobile", ["nju", "nju mobile", "njumobile"]),
        new("plush", "Plush", ["plush"]),
        new("lycamobile", "Lycamobile", ["lycamobile", "lyca", "lyca mobile"]),
        new("netia", "Netia", ["netia"]),
        new("polsat", "Cyfrowy Polsat", ["polsat", "cyfrowy polsat", "polsat box", "plus polsat"]),
        new("premium", "Premium Mobile", ["premium mobile", "premium"]),
        new("vectra", "Vectra", ["vectra", "vectra mobile"]),
        new("fakt", "Fakt Mobile", ["fakt mobile", "fakt"]),
        new("lajt", "Lajt mobile", ["lajt", "lajt mobile"]),
        new("mobilevikings", "Mobile Vikings", ["mobile vikings", "mobilevikings"]),
        new("otvarta", "Otvarta", ["otvarta"]),
        new("klucz", "Klucz Mobile", ["klucz", "klucz mobile"]),
        new("a2mobile", "a2mobile", ["a2mobile", "a2 mobile"]),
        new("upc", "UPC / Play", ["upc", "upc mobile"]),
        new("truphone", "Truphone", ["truphone"]),
        new("move", "Move Telecom", ["move", "move telecom"]),
        new("exatel", "Exatel", ["exatel"]),
        new("networks", "NetWorkS!", ["networks", "networks!"]),
        new("pkp", "PKP PLK (GSM-R)", ["pkp", "pkp plk", "gsm-r"]),
        new("twilio", "Twilio", ["twilio"]),
        new("voxbone", "Voxbone", ["voxbone"]),
    ];

    // MCC 260 MNC → brand key (ITU E.212 / public MNC registry).
    private static readonly Dictionary<string, string> Plmn = new()
    {
        ["26001"] = "plus", ["26004"] = "plus", ["26011"] = "plus", ["26015"] = "plus", ["26016"] = "plus", ["26017"] = "aero2",
        ["26002"] = "t-mobile", ["26010"] = "t-mobile", ["26031"] = "t-mobile", ["26034"] = "networks",
        ["26003"] = "orange", ["26005"] = "orange",
        ["26006"] = "play", ["26098"] = "play", ["26045"] = "virgin",
        ["26007"] = "netia", ["26008"] = "exatel", ["26009"] = "lycamobile", ["26012"] = "polsat", ["26013"] = "move",
        ["26022"] = "twilio", ["26033"] = "truphone", ["26035"] = "pkp", ["26039"] = "voxbone",
    };

    private static string Normalize(string text) => Regex.Replace(text.ToLowerInvariant(), @"[^a-z0-9!]+", " ").Trim();

    // Operator name shown by the modem wins (e.g. Aero2 SIM on the Plus network); PLMN is the fallback.
    public static OperatorBrand? Find(string name, string plmn)
    {
        string normalized = Normalize(name ?? "");
        if (normalized.Length > 0)
        {
            foreach (var brand in Brands)
                if (brand.Aliases.Any(alias => Normalize(alias) == normalized)) return brand;
            foreach (var brand in Brands) // "Orange PL 4G", "Play Online" …
                if (brand.Aliases.Any(alias => Regex.IsMatch(normalized, $@"(?:^| ){Regex.Escape(Normalize(alias))}(?: |$)"))) return brand;
        }
        string code = Regex.Replace(plmn ?? "", @"\D", "");
        if (code.Length == 6 && code.StartsWith("260") && code[3] == '0') code = code[..3] + code[4..];
        return Plmn.TryGetValue(code, out var key) ? Brands.First(brand => brand.Key == key) : null;
    }

    public static string Folder => Path.Combine(AppContext.BaseDirectory, "Operatorzy");

    private static readonly Dictionary<string, ImageSource?> Cache = [];

    public static ImageSource? Logo(string key)
    {
        if (Cache.TryGetValue(key, out var cached)) return cached;
        ImageSource? image = null;
        foreach (string extension in new[] { ".png", ".jpg", ".jpeg", ".bmp", ".ico" })
        {
            string file = Path.Combine(Folder, key + extension);
            if (File.Exists(file)) { image = Load(new Uri(file)); if (image is not null) break; }
        }
        if (image is null)
            foreach (string extension in new[] { ".png", ".jpg" })
            {
                var uri = new Uri($"pack://application:,,,/Assets/Operators/{key}{extension}");
                try { if (Application.GetResourceStream(uri) is null) continue; } catch (IOException) { continue; }
                image = Load(uri);
                if (image is not null) break;
            }
        Cache[key] = image;
        return image;
    }

    private static ImageSource? Load(Uri uri)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 96;
            bitmap.UriSource = uri;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception) { return null; }
    }

    public static string Initials(string name)
    {
        var words = Regex.Matches(name ?? "", @"[\p{L}\d]+").Select(match => match.Value).ToList();
        if (words.Count == 0) return "?";
        return words.Count == 1 ? words[0][..Math.Min(2, words[0].Length)].ToUpperInvariant()
            : string.Concat(words.Take(2).Select(word => char.ToUpperInvariant(word[0])));
    }
}
