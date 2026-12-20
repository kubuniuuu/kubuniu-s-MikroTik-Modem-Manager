using System.IO;
using System.IO.Ports;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace MikroTikPanel;

public sealed record UsbModemPort(string Port, string Name)
{
    public override string ToString() => $"{Name} — {Port}";
}

// Modems plugged into this PC by USB: one entry per physical modem = its AT command port.
public static class UsbModems
{
    private static readonly Regex ModemVendor = new(
        @"VID_(?:105B|2C7C|2CB7|1BC7|05C6|413C|0489|1199|12D1|19D2|1E0E|8087|0E8D|2DEE|2020|1E2D|03F0|0BDB|17EF|0AF0)\b", RegexOptions.IgnoreCase);
    private static readonly Regex ModemName = new(
        @"Quectel|Fibocom|Telit|Sierra|Huawei|ZTE|Foxconn|Snapdragon|SIMCom|Dell|Qualcomm|MeiG|Intel|MediaTek|\bAT\b|Modem|NMEA|Diagnostic|\bDM\b",
        RegexOptions.IgnoreCase);

    public static List<UsbModemPort> Detect()
    {
        // Ports that exist right now (unplugged devices stay in Enum\USB but not here).
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var map = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM"))
            foreach (string value in map?.GetValueNames() ?? [])
                if (map!.GetValue(value) is string port) active.Add(port);

        var ports = new List<(string Group, string Port, string Name, bool Known)>();
        using var usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
        foreach (string hardware in usb?.GetSubKeyNames() ?? [])
        {
            using var hardwareKey = usb!.OpenSubKey(hardware);
            foreach (string instance in hardwareKey?.GetSubKeyNames() ?? [])
            {
                using var device = hardwareKey!.OpenSubKey(instance);
                using var parameters = device?.OpenSubKey("Device Parameters");
                if (parameters?.GetValue("PortName") is not string port || !active.Contains(port)) continue;
                string friendly = device!.GetValue("FriendlyName") as string ?? device.GetValue("DeviceDesc") as string ?? port;
                friendly = Regex.Replace(friendly.Split(';').Last(), @"\s*\(COM\d+\)\s*$", "").Trim();
                // One physical modem = same ContainerID (fallback: VID/PID without the interface number).
                string group = device.GetValue("ContainerID") as string ?? Regex.Replace(hardware, @"&MI_\w+", "");
                ports.Add((group, port, friendly, ModemVendor.IsMatch(hardware) || ModemName.IsMatch(friendly)));
            }
        }
        var candidates = ports.Any(port => port.Known) ? ports.Where(port => port.Known).ToList() : ports;
        return candidates.GroupBy(port => port.Group).Select(group =>
        {
            var best = group.OrderByDescending(port => Score(port.Name)).ThenBy(port => PortNumber(port.Port)).First();
            return new UsbModemPort(best.Port, best.Name);
        }).OrderBy(port => PortNumber(port.Port)).ToList();
    }

    private static int Score(string name) =>
        Regex.IsMatch(name, @"\bAT\b.*(?:Port|Interface)|AT\s*Port", RegexOptions.IgnoreCase) ? 3
        : Regex.IsMatch(name, @"Modem", RegexOptions.IgnoreCase) ? 2
        : Regex.IsMatch(name, @"NMEA|GPS|Diagnostic|\bDM\b|DIAG", RegexOptions.IgnoreCase) ? 0 : 1;

    // Device instance ID of the COM port ("USB\VID_…&MI_02\…"), for the USB link speed query.
    public static string InstanceOf(string port)
    {
        using var usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
        foreach (string hardware in usb?.GetSubKeyNames() ?? [])
        {
            using var hardwareKey = usb!.OpenSubKey(hardware);
            foreach (string instance in hardwareKey?.GetSubKeyNames() ?? [])
            {
                using var parameters = hardwareKey!.OpenSubKey(instance + @"\Device Parameters");
                if (parameters?.GetValue("PortName") is string name && name.Equals(port, StringComparison.OrdinalIgnoreCase))
                    return $@"USB\{hardware}\{instance}";
            }
        }
        return "";
    }

    // Windows ContainerID of the physical modem owning this COM port (to find its network adapter).
    public static string ContainerOf(string port)
    {
        using var usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
        foreach (string hardware in usb?.GetSubKeyNames() ?? [])
        {
            using var hardwareKey = usb!.OpenSubKey(hardware);
            foreach (string instance in hardwareKey?.GetSubKeyNames() ?? [])
            {
                using var device = hardwareKey!.OpenSubKey(instance);
                using var parameters = device?.OpenSubKey("Device Parameters");
                if (parameters?.GetValue("PortName") is string name && name.Equals(port, StringComparison.OrdinalIgnoreCase))
                    return device!.GetValue("ContainerID") as string ?? "";
            }
        }
        return "";
    }

    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);

    // Manufacturer + model straight from the modem (AT+CGMI / AT+CGMM), e.g. "Fibocom FM350-GL"; null if the port does not answer.
    public static async Task<string?> Identify(string port, CancellationToken token)
    {
        lock (Names) if (Names.TryGetValue(port, out var known)) return known;
        try
        {
            var modem = await SerialModem.Acquire(port, token);
            try
            {
                string name = Modem.UsbDisplayName(await modem.Identity(token));
                if (name.Length == 0) return null;
                lock (Names) Names[port] = name;
                return name;
            }
            finally { modem.Release(); }
        }
        catch (Exception) { return null; }
    }

    private static int PortNumber(string port) => int.TryParse(Regex.Match(port, @"\d+").Value, out int number) ? number : int.MaxValue;
}

// One shared COM connection per port (several program loops use the modem at the same time).
public sealed class SerialModem
{
    private static readonly Dictionary<string, SerialModem> Open = new(StringComparer.OrdinalIgnoreCase);
    private readonly SerialPort port;
    private readonly SemaphoreSlim gate = new(1, 1);
    private int references;
    private Dictionary<string, string>? identity;
    private Dictionary<string, string> status = [];
    private long statusTime;

    public string Name { get; }

    private SerialModem(string name)
    {
        Name = name;
        port = new SerialPort(name, 115200) { DtrEnable = true, RtsEnable = true, Encoding = Encoding.Latin1, ReadTimeout = 500, WriteTimeout = 3000 };
    }

    public static async Task<SerialModem> Acquire(string name, CancellationToken token)
    {
        SerialModem? modem = null;
        bool fresh = false;
        Exception? last = null;
        // Windows frees a just-closed COM port with a delay (and the modem may be re-enumerating): retry for ~5 s.
        for (int attempt = 0; attempt < 16 && modem is null; attempt++)
        {
            lock (Open)
            {
                if (Open.TryGetValue(name, out var existing)) { modem = existing; modem.references++; break; }
                var candidate = new SerialModem(name);
                try
                {
                    candidate.port.Open();
                    Open[name] = candidate;
                    candidate.references++;
                    modem = candidate; fresh = true;
                }
                catch (Exception error) when (error is UnauthorizedAccessException or IOException) { last = error; candidate.port.Dispose(); }
            }
            if (modem is null) await Task.Delay(300, token);
        }
        if (modem is null)
            throw new InvalidOperationException(last is UnauthorizedAccessException
                ? $"Port {name} jest zajęty przez inny program (np. terminal AT, Fibocom Connect, program producenta). Zamknij go i połącz ponownie."
                : $"Nie można otworzyć {name}: {last?.Message}");
        if (fresh)
        {
            try { await modem.At("ATE0", token, 3000); } // no command echo
            catch (Exception) { modem.Release(); throw new InvalidOperationException($"Modem na {name} nie odpowiada na komendy AT."); }
        }
        return modem;
    }

    // Port is kept open 3 s after the last user, so list → connect does not hit Windows' delayed port release.
    public void Release()
    {
        lock (Open) if (--references > 0) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(3000);
            lock (Open)
            {
                if (references > 0 || !Open.TryGetValue(Name, out var current) || current != this) return;
                Open.Remove(Name);
            }
            try { port.Close(); } catch (Exception) { }
        });
    }

    public async Task<string> At(string command, CancellationToken token, int timeoutMs = 15000)
    {
        await gate.WaitAsync(token);
        try
        {
            port.DiscardInBuffer();
            port.Write(command.TrimEnd('\r', '\n') + "\r");
            var text = new StringBuilder();
            var started = Environment.TickCount64;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                string chunk = port.BytesToRead > 0 ? port.ReadExisting() : "";
                if (chunk.Length > 0) text.Append(chunk);
                string all = text.ToString().Replace("\r", "");
                if (Regex.IsMatch(all, @"(?m)^(?:OK|ERROR|\+CM[ES] ERROR:.*|NO CARRIER|COMMAND NOT SUPPORT)\s*$"))
                {
                    var lines = all.Split('\n').Where(line => line.Trim().Length > 0).ToList();
                    if (lines.Count > 0 && lines[0].Trim().Equals(command.Trim(), StringComparison.OrdinalIgnoreCase)) lines.RemoveAt(0); // echo
                    return string.Join("\n", lines);
                }
                if (Environment.TickCount64 - started > timeoutMs)
                    throw new IOException($"Modem na {Name} nie odpowiedział na {command}.");
                await Task.Delay(chunk.Length > 0 ? 5 : 20, token);
            }
        }
        catch (InvalidOperationException) when (!port.IsOpen) { throw new IOException($"Port {Name} został zamknięty (modem odłączony?)."); }
        finally { gate.Release(); }
    }

    private static string Line(string output, string prefix = "") =>
        output.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0 && line != "OK"
            && (prefix.Length == 0 || line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) ?? "";

    // First answer that is not an error; "+CMD: " prefix, quotes and extra fields removed.
    private async Task<string> Query(CancellationToken token, params string[] commands)
    {
        foreach (string command in commands)
        {
            string line;
            try { line = Line(await At(command, token, 3000)); } catch (IOException) { continue; }
            if (line.Length == 0 || Regex.IsMatch(line, @"^(?:ERROR|\+CM[ES] ERROR)", RegexOptions.IgnoreCase)) continue;
            line = Regex.Replace(line, @"^\+\w+:\s*", "");
            return line.Split(',')[0].Trim('"', ' ');
        }
        return "";
    }

    public async Task<string> Identity(CancellationToken token)
    {
        if (identity is null)
        {
            string vendor = await Query(token, "AT+CGMI", "AT+CGMI?");
            string model = await Query(token, "AT+CGMM", "AT+FMM?", "AT+CGMM?");   // FM350 answers AT+FMM?
            string revision = await Query(token, "AT+CGMR", "AT+GTPKGVER?");
            // Model often already starts with the vendor ("Fibocom FM350-GL"): avoid "Fibocom Fibocom …".
            string full = model.StartsWith(vendor.Split(' ')[0], StringComparison.OrdinalIgnoreCase) ? model : (vendor + " " + model).Trim();
            // Generic Qualcomm firmware / composition (e.g. "Qualcomm HS-USB Modem 90D5"): CGMI/CGMM empty or only "Qualcomm / SDX55".
            if (!Regex.IsMatch(full, @"T99W175|T77W968|DW59\d\d|DW58\d\d|MV31|Quectel|Fibocom|Telit|Sierra|Huawei|SIMCom|\b[RE][MGP]\d\d", RegexOptions.IgnoreCase))
            {
                // ATI: "Manufacturer: …", "Model: …" on most Qualcomm-based modems.
                string ati = "";
                try { ati = await At("ATI", token, 3000); } catch (IOException) { }
                string atiVendor = Regex.Match(ati, @"(?im)^\s*Manufacturer\s*:\s*(.+?)\s*$").Groups[1].Value;
                string atiModel = Regex.Match(ati, @"(?im)^\s*Model\s*:\s*(.+?)\s*$").Groups[1].Value;
                if (atiModel.Length > 0) full = (atiModel.StartsWith(atiVendor.Split(' ')[0], StringComparison.OrdinalIgnoreCase) || atiVendor.Length == 0 ? atiModel : atiVendor + " " + atiModel).Trim();
                if (revision.Length == 0) revision = Regex.Match(ati, @"(?im)^\s*Revision\s*:\s*(.+?)\s*$").Groups[1].Value;
                // Still unknown: Foxconn answers AT^DEBUG? in its own format (T99W175: "pcell: lte_band", "RAT:", T77W968: "eNB ID(PCI)").
                if (!Regex.IsMatch(full, @"T99W175|T77W968|DW59\d\d|DW58\d\d|MV31", RegexOptions.IgnoreCase))
                {
                    string debug = "";
                    try { debug = await At("AT^DEBUG?", token, 5000); } catch (IOException) { }
                    if (Regex.IsMatch(debug, @"(?im)^\s*(?:pcell\s*:|RAT\s*:|lte_rsrp\s*:|nr_rsrp\s*:)")) full = "Foxconn T99W175";
                    else if (Regex.IsMatch(debug, @"(?im)^\s*eNB\s*ID\s*\(PCI\)")) full = "Foxconn T77W968";
                }
            }
            identity = new() { ["model"] = full, ["revision"] = revision };
        }
        return identity["model"];
    }

    // Replacement for RouterOS "/interface/lte/monitor": model, firmware, operator, technology.
    public async Task<Dictionary<string, string>> Status(CancellationToken token)
    {
        if (Environment.TickCount64 - statusTime < 2000) return new(status);
        await Identity(token);
        var result = new Dictionary<string, string>(identity!);
        var cops = Regex.Match(await At("AT+COPS?", token), @"\+COPS:\s*\d+\s*,\s*\d+\s*,\s*""([^""]*)""\s*(?:,\s*(\d+))?");
        if (cops.Success)
        {
            result["current-operator"] = cops.Groups[1].Value;
            result["data-class"] = cops.Groups[2].Value switch
            {
                "7" => "LTE", "13" => "LTE + 5G NSA", "10" or "11" or "12" => "5G SA",
                "2" or "4" or "5" or "6" => "3G", "0" or "1" or "3" => "2G", _ => "—",
            };
        }
        status = result; statusTime = Environment.TickCount64;
        return new(result);
    }
}

// Actual USB link of a modem (Windows hub query, like USBView): "USB 2.0", "USB 3.0", "USB 3.1" …
public static class UsbLink
{
    private const uint IoctlConnectionInfoEx = 0x220448, IoctlConnectionInfoExV2 = 0x22045C, CmDrpAddress = 0x1D;
    private static readonly Guid HubInterface = new("f18a0e88-c30c-11d0-8815-00a0c906bed8");

    [System.Runtime.InteropServices.DllImport("cfgmgr32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);
    [System.Runtime.InteropServices.DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_Parent(out uint parent, uint devInst, uint flags);
    [System.Runtime.InteropServices.DllImport("cfgmgr32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int CM_Get_Device_IDW(uint devInst, char[] buffer, int length, uint flags);
    [System.Runtime.InteropServices.DllImport("cfgmgr32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_List_SizeW(out uint length, ref Guid interfaceGuid, string deviceId, uint flags);
    [System.Runtime.InteropServices.DllImport("cfgmgr32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_ListW(ref Guid interfaceGuid, string deviceId, char[] buffer, uint length, uint flags);
    [System.Runtime.InteropServices.DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_DevNode_Registry_PropertyW(uint devInst, uint property, out uint type, byte[] buffer, ref uint length, uint flags);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle device, uint code, byte[] input, int inputLength,
        byte[] output, int outputLength, out int returned, IntPtr overlapped);

    private static string DeviceId(uint node)
    {
        var buffer = new char[400];
        return CM_Get_Device_IDW(node, buffer, buffer.Length, 0) == 0 ? new string(buffer).TrimEnd('\0') : "";
    }

    private static string? HubPath(string hubId)
    {
        var guid = HubInterface;
        if (CM_Get_Device_Interface_List_SizeW(out uint length, ref guid, hubId, 0) != 0 || length <= 1) return null;
        var buffer = new char[length];
        if (CM_Get_Device_Interface_ListW(ref guid, hubId, buffer, length, 0) != 0) return null;
        string path = new string(buffer).Split('\0')[0];
        return path.Length > 0 ? path : null;
    }

    // deviceInstanceId = "USB\VID_…&PID_…&MI_02\…" of the COM port.
    public static string? Describe(string deviceInstanceId)
    {
        try
        {
            if (CM_Locate_DevNodeW(out uint node, deviceInstanceId, 0) != 0) return null;
            for (int level = 0; level < 6; level++)
            {
                if (CM_Get_Parent(out uint parent, node, 0) != 0) return null;
                if (HubPath(DeviceId(parent)) is string hub)
                {
                    var address = new byte[4]; uint size = 4;
                    if (CM_Get_DevNode_Registry_PropertyW(node, CmDrpAddress, out _, address, ref size, 0) != 0) return null;
                    return Query(hub, BitConverter.ToUInt32(address, 0));
                }
                node = parent;
            }
        }
        catch (Exception) { }
        return null;
    }

    private static string? Query(string hubPath, uint port)
    {
        using var hub = CreateFileW(hubPath, 0x40000000 /* GENERIC_WRITE */, 0x2 /* FILE_SHARE_WRITE */, IntPtr.Zero, 3 /* OPEN_EXISTING */, 0, IntPtr.Zero);
        if (hub.IsInvalid) return null;
        // USB_NODE_CONNECTION_INFORMATION_EX (packed): ConnectionIndex @0, DeviceDescriptor @4 (18 B), CurrentConfigurationValue @22, Speed @23.
        var info = new byte[512];
        BitConverter.GetBytes(port).CopyTo(info, 0);
        if (!DeviceIoControl(hub, IoctlConnectionInfoEx, info, info.Length, info, info.Length, out _, IntPtr.Zero)) return null;
        int speed = info[23];
        // USB_NODE_CONNECTION_INFORMATION_EX_V2: ConnectionIndex, Length, SupportedUsbProtocols, Flags (bit2 = SuperSpeedPlus in use).
        var v2 = new byte[16];
        BitConverter.GetBytes(port).CopyTo(v2, 0);
        BitConverter.GetBytes(16u).CopyTo(v2, 4);
        BitConverter.GetBytes(7u).CopyTo(v2, 8);
        bool superSpeedPlus = DeviceIoControl(hub, IoctlConnectionInfoExV2, v2, v2.Length, v2, v2.Length, out _, IntPtr.Zero)
            && (BitConverter.ToUInt32(v2, 12) & 0x4) != 0;
        return superSpeedPlus ? "USB 3.1" : speed switch { 0 => "USB 1.0", 1 => "USB 1.1", 2 => "USB 2.0", 3 => "USB 3.0", _ => null };
    }
}
