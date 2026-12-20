using System.Windows;
using System.Windows.Controls;

namespace MikroTikPanel;

public sealed record SupportedModem(string Name, string Functions, string Limits);

public static class SupportedModems
{
    private const string QuectelLte = "Pasma LTE: AT+QCFG · temperatura: AT+QTEMP · skan: QENG / RouterOS · cell lock LTE: QNWLOCK";
    private const string QuectelNr = "Pasma LTE / 5G NSA / SA: QNWPREFCFG · temperatura: QTEMP · skan: QENG / RouterOS · cell lock LTE / 5G SA: QNWLOCK";
    private const string Firmware = "Dostępność odczytów i komend zależy od firmware oraz wsparcia modemu w RouterOS.";
    public static IReadOnlyList<SupportedModem> All { get; } = [
        new("Foxconn T77W968 / Dell DW5821e", "Sygnał, Cell ID, PCI, TAC, anteny: DEBUG · pasma LTE: BAND_PREF_EXT / BAND_PREF / SLBAND · tryb sieci: SLMODE · temperatura: TEMP · CA: CA_INFO · skan: VZWRSRP / VZWRSRQ / RouterOS · cell lock LTE (EARFCN+PCI lub sam EARFCN): EFS", "Zapis cell locka wymaga restartu modemu; dostępny osobny przycisk. Bez 5G."),
        new("Foxconn T99W175 / Dell DW5930e / Lenovo MV31-W", "Rozpoznawanie: lista USB · sygnał LTE i 5G, Cell ID, PCI, TAC, PLMN, technologia: DEBUG · agregacja: CA_INFO · pasma LTE / 5G NSA / SA: BAND_PREF_EXT / BAND_PREF · temperatura: TEMP · skan: QCRSRP / QCRSRQ / RouterOS · cell lock LTE / 5G: LTE_LOCK / NR5G_LOCK · połączenie po USB (port COM)", "Tryb sieci: przez RouterOS, po USB przez AT^SLMODE (5G + LTE = 1,7, tylko LTE = 1,2). Zmiana cell locka może wymagać restartu modemu. " + Firmware),
        new("MikroTik R11mL-EG18-EA / Quectel EG18-EA", QuectelLte, "Modem LTE. Lista pasm według możliwości RouterOS i specyfikacji wariantu EA."),
        new("Quectel EP06 (EP06-E / EP06-A)", QuectelLte, "Modem LTE. Pasma zależą od wariantu E / A; program nie odblokowuje pasm sprzętowo nieobsługiwanych."),
        new("Quectel RM500Q-GL", QuectelNr, Firmware),
        new("Quectel RM500Q-AE", QuectelNr, Firmware),
        new("Quectel RM502Q-AE", QuectelNr, Firmware),
        new("Quectel RM510Q-GL", QuectelNr, Firmware),
        new("MikroTik R11e-4G", "Pasma LTE: RouterOS API · skan i sygnał: RouterOS · cell lock LTE: AT%CLCMD", "Cell lock chwilowo wyłącza radio. Blokada znika po restarcie. Brak potwierdzonej komendy temperatury AT."),
        new("MikroTik R11e-LTE6", "Pasma LTE: RouterOS API · skan i agregacja: RouterOS · cell lock LTE: AT*Cell", "Cell lock dotyczy pasma podstawowego. Brak potwierdzonej komendy temperatury AT."),
        new("MikroTik R11e-LTE", "Pasma LTE: RouterOS API · skan i sygnał: RouterOS · cell lock LTE: AT*Cell", "Bez agregacji i 5G. Blokada znika po restarcie. Brak potwierdzonej komendy temperatury AT."),
        new("Fibocom L850-GL", "Rozpoznawanie: RouterOS / lista USB · sygnał, Cell ID, PCI, TAC: XMCI · RSSI: CSQ · pasma LTE i tryb sieci (Auto LTE + 3G / tylko LTE): XACT · temperatura: MTSM · skan: XMCI", "Intel XMM7360, bez 5G. Brak udokumentowanego cell locka. Przeliczanie XMCI (indeksy 3GPP) do potwierdzenia na danym firmware."),
        new("Fibocom FM350-GL (USB)", "Połączenie z internetem jak Fibocom Connect: CFUN / CGDCONT / GTACT / COPS / CGACT + konfiguracja karty sieciowej Windows · sygnał LTE i 5G, Cell ID, PCI, TAC: GTCCINFO · pasma / agregacja: GTCAINFO · pasma LTE / 5G: GTACT · temperatura: GTSENRDTEMP · operator: COPS · skan: GTCCINFO", "Tylko po USB (port COM). APN \"internet\". Konfiguracja IP w Windows wymaga zgody administratora (UAC)."),
        new("Telit LM940 / LM960 / LM960A18", "Rozpoznawanie: lista USB · pasma LTE: AT#BND (jak luci-app-modemband) · sygnał: CESQ / CSQ · operator: COPS · temperatura: TEMPSENS · skan LTE: VZWRSRP / RouterOS", "Modem LTE. Tryb sieci nie jest zmieniany. Cell lock (BCCHLOCK) eksperymentalny."),
        new("Telit FN980m", "Pasma LTE / 5G NSA / SA: AT#BND · temperatura: TEMPSENS · skan LTE: VZWRSRP / RouterOS · cell lock LTE: BCCHLOCK", "Profil eksperymentalny. Wymaga 10-polowego formatu #BND. Cell lock 5G nie jest udostępniony. Zachowywane są ustawienia mmWave."),
        new("Quectel EG12 / EM12", QuectelLte, Firmware)
    ];
}

public partial class MainWindow
{
    private void OpenSupportedModems(object sender, RoutedEventArgs e) => CreateSupportedModemsWindow().ShowDialog();

    private Window CreateSupportedModemsWindow()
    {
        var window = new Window { Title = "Lista supportowanych modemów", Width = 820, Height = 700,
            MinWidth = 600, MinHeight = 450, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        StyleWindow(window);
        window.SourceInitialized += (_, _) => StyleWindow(window);
        var panel = new StackPanel { Margin = new(24) };
        panel.Children.Add(new TextBlock { Text = "Lista supportowanych modemów", FontSize = 24, FontWeight = FontWeights.SemiBold, Margin = new(0,0,0,10) });
        foreach (var modem in SupportedModems.All)
        {
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = modem.Name, FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            var card = new Border { Child = content, Padding = new(16), Margin = new(0,0,0,12), CornerRadius = new(12), BorderThickness = new(1) };
            card.SetResourceReference(Border.BackgroundProperty, "Surface");
            card.SetResourceReference(Border.BorderBrushProperty, "Line");
            panel.Children.Add(card);
        }
        window.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        return window;
    }
}
