using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace MikroTikPanel;

public sealed record ApnStatus(string Profile, bool? Passthrough, string TargetInterface, string Apn,
    string Id = "", string ConfiguredApn = "", bool NetworkApn = true);

public static class ApnStatusReader
{
    public static List<ApnStatus> Parse(Dictionary<string, string> lte, List<Dictionary<string, string>> profiles, string activeApn = "")
    {
        string references = lte.GetValueOrDefault("apn-profile", lte.GetValueOrDefault("apn-profiles", "default"));
        string[] selected = references.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (selected.Length == 0) selected = ["default"];
        var result = new List<ApnStatus>();
        foreach (string reference in selected.Distinct())
        {
            var profile = profiles.FirstOrDefault(row => row.GetValueOrDefault("name") == reference || row.GetValueOrDefault(".id") == reference);
            if (profile is null) { result.Add(new(reference, null, "—", "Nie znaleziono profilu APN")); continue; }
            string target = profile.GetValueOrDefault("passthrough-interface", "").Trim();
            bool enabled = target.Length > 0 && !target.Equals("none", StringComparison.OrdinalIgnoreCase);
            bool network = profile.GetValueOrDefault("use-network-apn", "yes") is "yes" or "true" or "1";
            string apn = profile.GetValueOrDefault("apn", "");
            if (network)
                apn = selected.Length == 1 && activeApn.Length > 0 ? activeApn : "Automatyczny (z sieci)";
            else if (apn.Length == 0) apn = "Nie ustawiono";
            result.Add(new(profile.GetValueOrDefault("name", reference), enabled, enabled ? target : "—", apn,
                profile.GetValueOrDefault(".id", ""), profile.GetValueOrDefault("apn", ""), network));
        }
        return result;
    }

    public static async Task<(List<ApnStatus> Profiles, string Roaming)> Read(RouterApi api, string name, string activeApn, CancellationToken token)
    {
        var interfaces = await api.Command("/interface/lte/print", new() { [".proplist"] = ".id,name,apn-profile,apn-profiles,allow-roaming" }, token);
        var lte = interfaces.SingleOrDefault(row => row.GetValueOrDefault("name") == name)
            ?? throw new InvalidOperationException("Nie znaleziono interfejsu LTE.");
        var profiles = await api.Command("/interface/lte/apn/print", new() { [".proplist"] = ".id,name,apn,use-network-apn,passthrough-interface" }, token);
        // RouterOS "Allow Roaming" on the LTE interface (Winbox: Interface → General).
        string roaming = lte.GetValueOrDefault("allow-roaming", "") switch
        {
            "true" or "yes" => "Dozwolony",
            "false" or "no" => "Zablokowany",
            _ => "Brak odczytu",
        };
        return (Parse(lte, profiles, activeApn), roaming);
    }
}

public partial class MainWindow
{
    private bool apnEditing;

    private void ShowApnStatus(List<ApnStatus> profiles, string roaming)
    {
        if (apnEditing) return; // do not wipe what the user is typing (refresh every 5 s)
        ApnDetails.Children.Clear();
        // Allow Roaming setting + whether the modem is roaming right now (monitor: registration-status).
        bool roamingNow = latest.GetValueOrDefault("registration-status", "").Contains("roaming", StringComparison.OrdinalIgnoreCase);
        ApnDetails.Children.Add(new TextBlock { Text = "Roaming", Style = (Style)FindResource("Caption"), Margin = new(0,0,0,4) });
        ApnDetails.Children.Add(new TextBlock { Text = roaming + (roamingNow ? " · teraz w roamingu" : ""), FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap, Margin = new(0,0,0,10) });
        foreach (var profile in profiles)
        {
            if (profiles.Count > 1)
                ApnDetails.Children.Add(new TextBlock { Text = profile.Profile, FontWeight = FontWeights.SemiBold, Margin = new(0,8,0,6), TextWrapping = TextWrapping.Wrap });
            var table = new Grid();
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = new(1, GridUnitType.Star) });
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = new(1, GridUnitType.Star) });
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            void Cell(string value, int row, int column, bool caption = false)
            {
                var text = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, Margin = new(0,0,8,5) };
                if (caption) text.Style = (Style)FindResource("Caption");
                else text.FontWeight = FontWeights.SemiBold;
                Grid.SetRow(text, row); Grid.SetColumn(text, column); table.Children.Add(text);
            }
            Cell("Passthrough", 0, 0, true); Cell("Interfejs", 0, 1, true);
            Cell(profile.Passthrough is null ? "Brak odczytu" : profile.Passthrough.Value ? "Włączony" : "Wyłączony", 1, 0);
            Cell(profile.TargetInterface, 1, 1);
            ApnDetails.Children.Add(table);
            ApnDetails.Children.Add(new TextBlock { Text = "APN", Style = (Style)FindResource("Caption"), Margin = new(0,8,0,4) });
            ApnDetails.Children.Add(ApnEditor(profile));
        }
    }

    private const string DefaultApn = "internet";

    // Current APN as text; click it to edit in place. Enter = save, Esc = cancel.
    // Leaving the field (Enter or a click elsewhere) with nothing typed sets the default APN "internet".
    private FrameworkElement ApnEditor(ApnStatus profile)
    {
        var host = new ContentControl();
        var label = new TextBlock { Text = profile.Apn, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold };
        host.Content = label;
        if (profile.Id.Length == 0) { label.ToolTip = "Profil: " + profile.Profile; return host; }
        label.Cursor = System.Windows.Input.Cursors.Hand;
        label.ToolTip = $"Profil: {profile.Profile} · kliknij, aby zmienić APN";
        string original = profile.NetworkApn ? "" : profile.ConfiguredApn;
        var box = new TextBox { Text = original, ToolTip = $"Enter – zapisz · Esc – anuluj · puste pole = „{DefaultApn}”" };
        bool saving = false, open = false;

        void Hide()
        {
            PreviewMouseDown -= OutsideClick;
            open = false; apnEditing = false;
            host.Content = label;
        }
        async Task Save(string apn)
        {
            if (apn.Length == 0) apn = DefaultApn;
            if (apn == original) { Hide(); return; }
            if (Regex.IsMatch(apn, @"[\s""\\?$;]")) { Status.Text = "APN nie może zawierać spacji ani znaków \" \\ ? $ ;"; return; }
            if (session is null) { Hide(); return; }
            saving = true; box.IsEnabled = false;
            try
            {
                using var api = await RouterApi.Connect(login, session.Token);
                await api.Command("/interface/lte/apn/set", new() { [".id"] = profile.Id, ["apn"] = apn, ["use-network-apn"] = "no" }, session.Token);
                label.Text = apn;
                original = apn;
                Status.Text = $"Profil {profile.Profile}: zapisano APN „{apn}”.";
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { Status.Text = "Zmiana APN: " + error.Message; }
            finally { saving = false; box.IsEnabled = true; Hide(); }
        }
        // Leaving the field: empty → default APN, otherwise discard the edit.
        async Task Leave()
        {
            if (!open || saving) return;
            if (box.Text.Trim().Length == 0) await Save(DefaultApn);
            else Hide();
        }
        async void OutsideClick(object sender, System.Windows.Input.MouseButtonEventArgs args)
        {
            if (box.IsMouseOver) return;
            await Leave();
        }

        label.MouseLeftButtonUp += (_, _) =>
        {
            PreviewMouseDown -= OutsideClick;
            PreviewMouseDown += OutsideClick;
            open = true; apnEditing = true;
            box.Text = original;
            host.Content = box;
            box.Focus(); box.SelectAll();
        };
        box.LostKeyboardFocus += async (_, _) => await Leave();
        box.KeyDown += async (_, args) =>
        {
            if (args.Key == System.Windows.Input.Key.Escape) { args.Handled = true; Hide(); return; }
            if (args.Key != System.Windows.Input.Key.Enter) return;
            args.Handled = true;
            await Save(box.Text.Trim());
        };
        return host;
    }

    private async Task ApnStatusLoop(RouterLogin candidate, string name, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var api = await RouterApi.Connect(candidate, token);
                string active = latest.GetValueOrDefault("active-apn", latest.GetValueOrDefault("apn", ""));
                var (profiles, roaming) = await ApnStatusReader.Read(api, name, active, token);
                if (token.IsCancellationRequested) return;
                ShowApnStatus(profiles, roaming);
                ApnDetails.ToolTip = null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                if (!token.IsCancellationRequested)
                {
                    ApnDetails.Children.Clear();
                    ApnDetails.Children.Add(new TextBlock { Text = "Brak odczytu konfiguracji APN.", TextWrapping = TextWrapping.Wrap, Style = (Style)FindResource("Caption") });
                    ApnDetails.ToolTip = error.Message;
                }
            }
            try { await Task.Delay(5000, token); } catch (OperationCanceledException) { return; }
        }
    }
}
