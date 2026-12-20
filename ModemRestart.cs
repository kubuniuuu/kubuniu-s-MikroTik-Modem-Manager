using System.Windows;

namespace MikroTikPanel;

// "Restart modemu": full modem reboot with AT+CFUN=1,1 (no confirmation), then the connection is reloaded.
public partial class MainWindow
{
    private bool modemRestarting;

    private async void RestartModem(object sender, RoutedEventArgs e)
    {
        if (session is null || !connected || modemRestarting) return;
        var candidate = login; string name = interfaceName;
        var restart = session;
        modemRestarting = true;
        RestartModemButton.Content = "Restartowanie…";
        UpdateControls();
        try
        {
            using (var api = await RouterApi.Connect(candidate, restart.Token))
            {
                // The modem drops off the bus right after OK, so a missing answer is expected.
                try { await api.At(name, "AT+CFUN=1,1", restart.Token); }
                catch (Exception error) when (error is not OperationCanceledException) { }
            }
            // Stop all loops of the old connection (they release the COM port / API sessions).
            restart.Cancel();
            ClearReadings();
            Status.Text = "Restart modemu… czekam, aż modem wróci.";
            if (!await WaitForModem(candidate, name)) { Status.Text = "Modem nie wrócił po restarcie. Połącz się ponownie."; connected = false; return; }
            ReloadConnection(candidate, name);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Status.Text = "Restart modemu: " + error.Message; }
        finally
        {
            modemRestarting = false;
            RestartModemButton.Content = "Restart modemu";
            UpdateControls();
        }
    }

    // Polls until the modem answers AT again (max ~2 min). Unrelated to the session, which is already cancelled.
    private static async Task<bool> WaitForModem(RouterLogin candidate, string name)
    {
        await Task.Delay(TimeSpan.FromSeconds(10)); // modem still shutting down / USB re-enumeration
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var attempt = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var api = await RouterApi.Connect(candidate, attempt.Token);
                if ((await api.At(name, "AT", attempt.Token, true)).Contains("OK", StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch (Exception) { }
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
        return false;
    }

    // Same start-up as "Połącz" in the connection dialog, without the dialog.
    private void ReloadConnection(RouterLogin candidate, string name)
    {
        session?.Cancel();
        session = new();
        login = candidate;
        interfaceName = name;
        latest = []; supplemental = []; currentCell = null; currentLocation = null; plmn = ""; model = ""; foxconn = false;
        ShowNetworkMode(null);
        ClearReadings();
        connected = true;
        BandGroups.Children.Clear();
        bandControls.Clear();
        BandGroups.Children.Add(Caption("Odczytywanie pasm AT…"));
        Status.Text = "Modem uruchomiony ponownie. Odczytywanie modemu…";
        UpdateControls();
        string displayEndpoint = ConnectionDisplayAddress(candidate.Address);
        RouterSummary.Text = displayEndpoint;
        _ = ReadRouterDetails(candidate, displayEndpoint, session.Token);
        usbLink = "";
        if (RouterApi.IsComPort(candidate.Address))
        {
            string comPort = candidate.Address.Trim().ToUpperInvariant();
            _ = Task.Run(() => UsbLink.Describe(UsbModems.InstanceOf(comPort)) ?? "USB")
                .ContinueWith(task => usbLink = task.Result, TaskScheduler.FromCurrentSynchronizationContext());
        }
        _ = MonitorLoop(candidate, name, session.Token);
        _ = ApnStatusLoop(candidate, name, session.Token);
    }
}
