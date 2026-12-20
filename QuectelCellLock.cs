using System.Text.RegularExpressions;

namespace MikroTikPanel;

public sealed record QuectelLockState(bool Nr, int[] Values)
{
    public bool Disabled => Values[0] == 0;
    public string Describe() => Disabled ? "0" : Nr
        ? $"PCI {Values[0]} · NR-ARFCN {Values[1]} · SCS {Values[2]} kHz · n{Values[3]}"
        : string.Join("\n", Enumerable.Range(0, Values[0]).Select(index => $"EARFCN {Values[1 + index * 2]} · PCI {Values[2 + index * 2]}"));
}

public static class QuectelCellLock
{
    public static QuectelLockState Parse(string output, bool nr)
    {
        string technology = nr ? "5g" : "4g";
        var match = Regex.Match(output, "(?im)^\\s*\\+QNWLOCK:\\s*\"common/" + technology + "\"\\s*,\\s*([^\\r\\n]+)");
        if (!match.Success || Regex.IsMatch(output, @"(?im)^\s*(?:ERROR|\+CME ERROR)"))
            throw new InvalidOperationException("Nie udało się odczytać blokady. Odpowiedź AT:\n" + output.Trim());
        string[] fields = match.Groups[1].Value.Split(',').Select(value => value.Trim()).ToArray();
        var values = new int[fields.Length];
        for (int index = 0; index < fields.Length; index++)
            if (!int.TryParse(fields[index], out values[index]) || values[index] < 0)
                throw new InvalidOperationException("Nieznany format blokady. Odpowiedź AT:\n" + output.Trim());
        bool valid = values.Length >= 1 && (values[0] == 0 && values.Skip(1).All(value => value == 0) || (values[0] > 0 && (nr
            ? values.Length == 4 && values[0] <= 1007
            : values[0] <= 10 && values.Length == 1 + 2 * values[0])));
        if (!valid) throw new InvalidOperationException("Nieznany format blokady. Odpowiedź AT:\n" + output.Trim());
        return new(nr, values);
    }

    public static string Command(bool nr, string action, int channel, int pci, int scs, int band)
    {
        string command = $"AT+QNWLOCK=\"common/{(nr ? "5g" : "4g")}\"";
        if (action == "read") return command;
        if (action == "clear") return command + ",0";
        if (action != "set" || channel < 0 || channel > (nr ? 3279165 : 262143)
            || pci < (nr ? 1 : 0) || pci > (nr ? 1007 : 503)
            || nr && (!new[] { 15, 30 }.Contains(scs) || band < 1 || band > 999))
            throw new InvalidOperationException("Nieprawidłowe parametry komórki. W blokadzie 5G PCI 0 oznacza zdjęcie blokady; SCS wynosi 15 lub 30 kHz.");
        return command + (nr ? $",{pci},{channel},{scs},{band}" : $",1,{channel},{pci}");
    }

    private static void RequireOk(string command, string output)
    {
        if (!Regex.IsMatch(output, @"(?im)^\s*OK\s*$") || Regex.IsMatch(output, @"(?im)^\s*(?:ERROR|\+CME ERROR)"))
            throw new InvalidOperationException("Modem nie potwierdził komendy:\n" + command + "\nOdpowiedź AT:\n" + (output.Trim().Length == 0 ? "(brak odpowiedzi)" : output.Trim()));
    }

    public static async Task<string> Execute(RouterApi api, string name, bool nr, string action,
        int channel, int pci, int scs, int band, CancellationToken token)
    {
        string command = Command(nr, action, channel, pci, scs, band);
        string query = Command(nr, "read", 0, 0, 0, 0);
        if (action == "read")
        {
            string output = await api.At(name, query, token, true);
            var state = Parse(output, nr);
            return state.Disabled ? "0" : state.Describe() + "\n\nOdpowiedź AT:\n" + output.Trim();
        }
        // Unlock must remain possible even when the firmware rejects a state query.
        string written = await api.At(name, command, token, true);
        RequireOk(command, written);
        string actual = await api.At(name, query, token, true);
        QuectelLockState readback;
        try { readback = Parse(actual, nr); }
        catch (InvalidOperationException error)
        {
            throw new InvalidOperationException("Modem przyjął komendę, ale nie można potwierdzić ustawienia.\n" + command + "\n" + error.Message);
        }
        int[] expected = action == "clear" ? [0] : nr ? [pci, channel, scs, band] : [1, channel, pci];
        bool matches = action == "clear" ? readback.Disabled : readback.Values.SequenceEqual(expected);
        if (!matches)
            throw new InvalidOperationException("Modem przyjął komendę, ale odczyt NIE potwierdza wybranej blokady.\n" + command + "\nOdpowiedź AT:\n" + actual.Trim());
        return action == "clear" ? "0" : "Potwierdzono zapis blokady:\n" + readback.Describe()
            + "\nPoczekaj na rejestrację w sieci. Zapis blokady nie potwierdza dostępności tej komórki dla karty SIM.\n\nOdpowiedź AT:\n" + actual.Trim();
    }

    public static async Task<string> ClearAll(RouterApi api, string name, CancellationToken token)
    {
        var results = new List<string>();
        foreach (bool nr in new[] { false, true })
        {
            string command = Command(nr, "clear", 0, 0, 0, 0);
            try
            {
                string output = await api.At(name, command, token, true);
                RequireOk(command, output);
                results.Add($"{(nr ? "5G" : "LTE")}: modem potwierdził polecenie zdjęcia blokady.");
            }
            catch (InvalidOperationException error) { results.Add(error.Message); }
        }
        return string.Join("\n", results) + "\nPoczekaj na ponowną rejestrację w sieci.";
    }
}
