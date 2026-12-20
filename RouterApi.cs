using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace MikroTikPanel;

public sealed record RouterLogin(string Address, string User, string Password);
public sealed record Neighbor(string Address, string Mac, string Name, string Model, string Version);

public sealed class RouterApi : IDisposable
{
    private readonly TcpClient? client;
    private readonly NetworkStream? stream;
    private readonly SerialModem? serial;
    private readonly SemaphoreSlim gate = new(1, 1);

    private RouterApi(TcpClient client)
    {
        this.client = client;
        stream = client.GetStream();
    }

    private RouterApi(SerialModem serial) => this.serial = serial;

    // Modem plugged into this PC (COM port) — no RouterOS behind it.
    public bool IsUsb => serial is not null;

    public static bool IsComPort(string address) => Regex.IsMatch(address.Trim(), @"^COM\d+$", RegexOptions.IgnoreCase);
    public const string UsbInterface = "usb";

    public static async Task<RouterApi> Connect(RouterLogin login, CancellationToken cancellation)
    {
        // Modem plugged into this PC by USB: AT commands straight to its COM port, no RouterOS.
        if (IsComPort(login.Address))
            return new RouterApi(await SerialModem.Acquire(login.Address.Trim().ToUpperInvariant(), cancellation));
        if (!Uri.TryCreate("tcp://" + login.Address, UriKind.Absolute, out var uri)
            || string.IsNullOrWhiteSpace(uri.Host) || uri.UserInfo.Length > 0
            || uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new InvalidOperationException("Podaj adres routera, np. 192.168.88.1.");
        int port = uri.Port < 0 ? 8728 : uri.Port;
        if (port == 0) throw new InvalidOperationException("Port API musi być większy od zera.");
        var client = new TcpClient { NoDelay = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await client.ConnectAsync(uri.Host, port, timeout.Token);
            var api = new RouterApi(client);
            await api.Command("/login", new() { ["name"] = login.User, ["password"] = login.Password }, timeout.Token);
            return api;
        }
        catch (SocketException error)
        {
            client.Dispose();
            throw new IOException($"Brak połączenia z {uri.Host}:{port}. Sprawdź usługę api w IP → Services. {error.Message}");
        }
        catch { client.Dispose(); throw; }
    }

    public static byte[] EncodeLength(int length)
    {
        if (length < 0x80) return [(byte)length];
        if (length < 0x4000) return [(byte)((length >> 8) | 0x80), (byte)length];
        if (length < 0x200000) return [(byte)((length >> 16) | 0xC0), (byte)(length >> 8), (byte)length];
        if (length < 0x10000000) return [(byte)((length >> 24) | 0xE0), (byte)(length >> 16), (byte)(length >> 8), (byte)length];
        return [0xF0, (byte)(length >> 24), (byte)(length >> 16), (byte)(length >> 8), (byte)length];
    }

    private async Task<string> ReadWord(CancellationToken token)
    {
        byte[] header = new byte[1];
        await stream!.ReadExactlyAsync(header, token);
        int first = header[0];
        int extra = first < 0x80 ? 0 : first < 0xC0 ? 1 : first < 0xE0 ? 2 : first < 0xF0 ? 3 : first == 0xF0 ? 4 : -1;
        if (extra < 0) throw new IOException("Nieprawidłowy protokół API. Sprawdź port.");
        long length = first & (0x7F >> extra);
        if (extra == 4) length = 0;
        byte[] suffix = new byte[extra];
        await stream!.ReadExactlyAsync(suffix, token);
        foreach (byte value in suffix) length = (length << 8) | value;
        if (length > 16 * 1024 * 1024) throw new IOException("Zbyt długa odpowiedź API.");
        byte[] content = new byte[(int)length];
        await stream!.ReadExactlyAsync(content, token);
        return Encoding.UTF8.GetString(content);
    }

    public async Task<List<Dictionary<string, string>>> Command(
        string command, Dictionary<string, string>? arguments = null, CancellationToken cancellation = default,
        Action<Dictionary<string, string>>? rowReceived = null)
    {
        if (serial is not null) return await SerialCommand(command, arguments, cancellation);
        await gate.WaitAsync(cancellation);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            using var packet = new MemoryStream();
            foreach (string word in new[] { command }.Concat(
                (arguments ?? []).Select(pair => $"={pair.Key}={pair.Value}")))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(word);
                packet.Write(EncodeLength(bytes.Length));
                packet.Write(bytes);
            }
            packet.WriteByte(0);
            await stream!.WriteAsync(packet.ToArray(), timeout.Token);
            var rows = new List<Dictionary<string, string>>();
            string? error = null;
            while (true)
            {
                string reply = await ReadWord(timeout.Token);
                if (reply.Length == 0) continue;
                var row = new Dictionary<string, string>();
                string word;
                while ((word = await ReadWord(timeout.Token)).Length > 0)
                {
                    int separator = word.IndexOf('=', 1);
                    if (word.StartsWith('=') && separator > 0)
                        row[word[1..separator]] = word[(separator + 1)..];
                }
                switch (reply)
                {
                    case "!re":
                        rows.Add(row);
                        rowReceived?.Invoke(row);
                        break;
                    case "!trap": error = row.GetValueOrDefault("message", "Router odrzucił polecenie."); break;
                    case "!fatal": throw new IOException(row.GetValueOrDefault("message", "Router zamknął sesję."));
                    case "!done":
                        if (error is not null) throw new InvalidOperationException(error);
                        if (rows.Count == 0 && row.Count > 0) rows.Add(row);
                        return rows;
                }
            }
        }
        catch (OperationCanceledException) { Dispose(); throw; }
        catch (IOException) { Dispose(); throw; }
        finally { gate.Release(); }
    }

    public async Task<Dictionary<string, string>> Monitor(string name, CancellationToken token) =>
        (await Command("/interface/lte/monitor", new() { ["numbers"] = name, ["once"] = "" }, token))
        .FirstOrDefault() ?? [];

    // wait=yes makes RouterOS hold every answer for a long fixed time. So even when the caller asks to wait, the quick
    // wait=no call is tried first and kept when it already holds the final OK / ERROR; only a cut-off answer is re-asked with wait=yes.
    public async Task<string> At(string name, string command, CancellationToken token, bool wait = false)
    {
        if (wait && !IsUsb)
        {
            string quick = await AtChat(name, command, false, token);
            if (FinalResult.IsMatch(quick)) return quick;
        }
        return await AtChat(name, command, wait, token);
    }

    private static readonly Regex FinalResult = new(@"(?m)^\s*(?:OK|ERROR|\+CM[ES] ERROR.*|NO CARRIER|COMMAND NOT SUPPORT)\s*$");

    private async Task<string> AtChat(string name, string command, bool wait, CancellationToken token) =>
        string.Join("\n", (await Command("/interface/lte/at-chat",
            new() { ["number"] = name, ["input"] = command, ["wait"] = wait ? "yes" : "no" }, token))
            .Select(row => row.GetValueOrDefault("output", "")));

    public void Dispose() { client?.Dispose(); serial?.Release(); }

    // RouterOS API calls answered for a USB modem (COM port): AT chat and a minimal "monitor"; RouterOS-only features are unavailable.
    private async Task<List<Dictionary<string, string>>> SerialCommand(string command, Dictionary<string, string>? arguments, CancellationToken token)
    {
        switch (command)
        {
            case "/login":
            case "/interface/lte/show-capabilities":
            case "/interface/lte/apn/print":
            case "/system/resource/hardware/print":
            case "/system/resource/usb/print":
                return [];
            case "/interface/lte/print":
                return [new() { [".id"] = "*1", ["name"] = UsbInterface, ["disabled"] = "false", ["running"] = "true" }];
            case "/interface/lte/monitor":
                return [await serial!.Status(token)];
            case "/interface/lte/at-chat":
                return [new() { ["output"] = await serial!.At(arguments?.GetValueOrDefault("input", "") ?? "", token) }];
            case "/system/identity/print":
                return [new() { ["name"] = serial!.Name }];
            case "/system/resource/print":
                return [new() { ["version"] = "—" }];
            default:
                throw new InvalidOperationException("Ta funkcja wymaga RouterOS – niedostępna dla modemu podłączonego po USB.");
        }
    }

    public static Neighbor? ParseNeighbor(byte[] packet, IPAddress source)
    {
        var fields = new Dictionary<int, byte[]>();
        int offset = 4;
        while (offset + 4 <= packet.Length)
        {
            int type = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(offset));
            int length = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(offset + 2));
            offset += 4;
            if (offset + length > packet.Length) return null;
            fields[type] = packet.AsSpan(offset, length).ToArray();
            offset += length;
        }
        if (offset != packet.Length || !fields.TryGetValue(1, out var mac) || mac.Length != 6) return null;
        if (source.Equals(IPAddress.Any) && fields.TryGetValue(17, out var ip) && ip.Length == 4) source = new(ip);
        // Devices without an IPv4 address (Winbox shows 0.0.0.0) are listed too; they are reachable only by MAC in Winbox.
        string Text(int key) => fields.TryGetValue(key, out var value)
            ? new string(Encoding.UTF8.GetString(value).Where(c => !char.IsControl(c)).Take(100).ToArray()).Trim() : "";
        return new(source.ToString(), string.Join(":", mac.Select(b => b.ToString("X2"))), Text(5), Text(12), Text(7));
    }

    // MNDP (UDP 5678) like Winbox: request sent from every IPv4 adapter (a global broadcast leaves only one NIC),
    // repeated a few times, and listening long enough to also catch the periodic announcements.
    public static async Task<List<Neighbor>> Discover(CancellationToken token, Action<Neighbor>? found = null)
    {
        var sockets = new List<UdpClient>();
        var targets = new List<(UdpClient Socket, IPEndPoint[] Destinations)>();
        try
        {
            var listener = new UdpClient(AddressFamily.InterNetwork) { ExclusiveAddressUse = false, EnableBroadcast = true };
            listener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            try { listener.Client.Bind(new IPEndPoint(IPAddress.Any, 5678)); sockets.Add(listener); }
            catch (SocketException) { listener.Dispose(); } // port held exclusively by another app: rely on per-adapter sockets
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces().Where(a =>
                a.OperationalStatus == OperationalStatus.Up && a.NetworkInterfaceType != NetworkInterfaceType.Loopback))
            {
                foreach (var unicast in adapter.GetIPProperties().UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork))
                {
                    byte[] ip = unicast.Address.GetAddressBytes(), mask = unicast.IPv4Mask.GetAddressBytes();
                    var subnet = new IPAddress(ip.Select((value, index) => (byte)(value | ~mask[index])).ToArray());
                    try
                    {
                        var sender = new UdpClient(new IPEndPoint(unicast.Address, 0)) { EnableBroadcast = true };
                        sockets.Add(sender);
                        targets.Add((sender, new IPEndPoint[] { new(IPAddress.Broadcast, 5678), new(subnet, 5678) }));
                    }
                    catch (SocketException) { }
                }
            }
            if (sockets.Count == 0) throw new InvalidOperationException("Nie można otworzyć gniazda UDP dla MNDP.");

            var result = new Dictionary<string, Neighbor>();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            async Task Receive(UdpClient socket)
            {
                try
                {
                    while (true)
                    {
                        var packet = await socket.ReceiveAsync(timeout.Token);
                        if (packet.RemoteEndPoint.Port != 5678 || ParseNeighbor(packet.Buffer, packet.RemoteEndPoint.Address) is not { } neighbor) continue;
                        string key = neighbor.Mac + "|" + neighbor.Address;
                        // A real IP beats an earlier 0.0.0.0 entry for the same device.
                        if (neighbor.Address != "0.0.0.0") result.Remove(neighbor.Mac + "|0.0.0.0");
                        else if (result.Keys.Any(existing => existing.StartsWith(neighbor.Mac + "|"))) continue;
                        if (result.TryAdd(key, neighbor)) found?.Invoke(neighbor);
                    }
                }
                catch (OperationCanceledException) { }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
            }
            async Task Send()
            {
                foreach (var delay in new[] { 0, 1000, 3000 })
                {
                    if (delay > 0) try { await Task.Delay(delay == 3000 ? 2000 : delay, timeout.Token); } catch (OperationCanceledException) { return; }
                    foreach (var (socket, destinations) in targets)
                        foreach (var destination in destinations)
                            try { await socket.SendAsync(new byte[4], destination, timeout.Token); } catch (SocketException) { } catch (OperationCanceledException) { return; }
                }
            }
            await Task.WhenAll(sockets.Select(Receive).Append(Send()));
            token.ThrowIfCancellationRequested();
            return result.Values.OrderBy(n => n.Name).ThenBy(n => n.Address).ToList();
        }
        finally { foreach (var socket in sockets) socket.Dispose(); }
    }
}
