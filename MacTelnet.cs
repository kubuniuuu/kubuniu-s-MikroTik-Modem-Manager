using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace MikroTikPanel;

// RouterOS EC-SRP5 login (RouterOS 6.43+): Curve25519 in Weierstrass form.
// Generator = lift_x(9, even y). Client blinds with redp1(validator, parity 1).
public static class EcSrp5
{
    private static readonly BigInteger P = BigInteger.Pow(2, 255) - 19;
    private static readonly BigInteger R = BigInteger.Pow(2, 252) + BigInteger.Parse("27742317777372353535851937790883648493");
    private static readonly BigInteger MontA = 486662;

    private static BigInteger Mod(BigInteger x) { x %= P; return x.Sign < 0 ? x + P : x; }
    private static BigInteger Inv(BigInteger x) => BigInteger.ModPow(Mod(x), P - 2, P);

    private static readonly BigInteger FromMont = Mod(MontA * Inv(3));
    private static readonly BigInteger ToMont = Mod(P - FromMont);
    private static readonly BigInteger A = Mod((3 - MontA * MontA) * Inv(3));

    private readonly record struct Point(BigInteger X, BigInteger Y, bool Infinity);
    private static readonly Point Zero = new(0, 0, true);
    private static readonly Point G = LiftX(9, 0) ?? throw new InvalidOperationException("EC-SRP5: brak generatora.");

    private static BigInteger? Sqrt(BigInteger a)
    {
        a = Mod(a);
        if (a.IsZero) return 0;
        var c = BigInteger.ModPow(a, (P + 3) / 8, P);
        if (Mod(c * c) == a) return c;
        c = Mod(c * BigInteger.ModPow(2, (P - 1) / 4, P));
        return Mod(c * c) == a ? c : null;
    }

    private static Point? LiftX(BigInteger montX, int parity)
    {
        montX = Mod(montX);
        var y = Sqrt(montX * montX * montX + MontA * montX * montX + montX);
        if (y is not BigInteger root) return null;
        if ((root.IsEven ? 0 : 1) != parity) root = Mod(P - root);
        return new Point(Mod(montX + FromMont), root, false);
    }

    private static Point Add(Point p, Point q)
    {
        if (p.Infinity) return q;
        if (q.Infinity) return p;
        BigInteger slope;
        if (p.X == q.X)
        {
            if (Mod(p.Y + q.Y).IsZero) return Zero;
            slope = Mod((3 * p.X * p.X + A) * Inv(2 * p.Y));
        }
        else slope = Mod((q.Y - p.Y) * Inv(q.X - p.X));
        var x = Mod(slope * slope - p.X - q.X);
        return new Point(x, Mod(slope * (p.X - x) - p.Y), false);
    }

    private static Point Multiply(BigInteger k, Point point)
    {
        var result = Zero;
        while (k > 0)
        {
            if (!k.IsEven) result = Add(result, point);
            point = Add(point, point);
            k >>= 1;
        }
        return result;
    }

    private static BigInteger Int(byte[] bytes) => new(bytes, isUnsigned: true, isBigEndian: true);
    private static byte[] Bytes32(BigInteger value)
    {
        byte[] raw = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        byte[] result = new byte[32];
        Array.Copy(raw, Math.Max(0, raw.Length - 32), result, Math.Max(0, 32 - raw.Length), Math.Min(32, raw.Length));
        return result;
    }
    private static (byte[] X, byte Parity) ToMontgomery(Point point) => (Bytes32(Mod(point.X + ToMont)), (byte)(point.Y.IsEven ? 0 : 1));

    public static (byte[] X, byte Parity) PublicKey(byte[] privateKey) => ToMontgomery(Multiply(Int(privateKey), G));

    private static Point Redp1(byte[] x, int parity)
    {
        x = SHA256.HashData(x);
        while (true)
        {
            if (LiftX(Int(SHA256.HashData(x)), parity) is Point point) return point;
            x = Bytes32(Int(x) + 1);
        }
    }

    // Client confirmation code sent as PASSWORD.
    public static byte[] Confirmation(string user, string password, byte[] clientPrivate, byte[] clientX,
        byte[] serverX, byte serverParity, byte[] salt)
    {
        byte[] validator = SHA256.HashData([.. salt, .. SHA256.HashData(Encoding.UTF8.GetBytes(user + ":" + password))]);
        var (gammaX, _) = PublicKey(validator);
        var server = LiftX(Int(serverX), serverParity) ?? throw new InvalidOperationException("EC-SRP5: nieprawidłowy klucz routera.");
        var blinded = Add(server, Redp1(gammaX, 1));
        byte[] h = SHA256.HashData([.. clientX, .. serverX]);
        var scalar = (Int(validator) * Int(h) + Int(clientPrivate)) % R;
        var (z, _) = ToMontgomery(Multiply(scalar, blinded));
        return SHA256.HashData([.. h, .. z]);
    }
}

// MAC-Telnet client (UDP 20561, broadcast) — terminal access to RouterOS by MAC address, no IP needed.
public sealed class MacTelnet : IDisposable
{
    private const int Port = 20561;
    private const byte SessionStart = 0, Data = 1, Ack = 2, Ping = 4, Pong = 5, End = 255;
    private const byte BeginAuth = 0, PassSalt = 1, PasswordCp = 2, UsernameCp = 3, TermType = 4, TermWidth = 5, TermHeight = 6, EndAuth = 9;
    private static readonly byte[] Magic = [0x56, 0x34, 0x12, 0xFF];
    private static readonly IPEndPoint Broadcast = new(IPAddress.Broadcast, Port);

    private readonly byte[] theirMac;
    private readonly ushort session = (ushort)RandomNumberGenerator.GetInt32(1, 65535);
    private readonly List<(UdpClient Socket, byte[] Mac)> adapters = [];
    private readonly List<UdpClient> sockets = [];
    private (UdpClient Socket, byte[] Mac)? chosen;
    private readonly CancellationTokenSource life = new();
    private readonly SemaphoreSlim sendGate = new(1, 1), execGate = new(1, 1);
    private readonly Channel<(byte Type, byte[] Data)> control = Channel.CreateUnbounded<(byte, byte[])>();
    private readonly StringBuilder terminal = new();
    private readonly object sync = new();
    private uint outCounter, inCounter, lastAck;
    private bool inStarted, hasAck, closed;
    private string prompt = "";
    private int sequence;

    private MacTelnet(byte[] mac)
    {
        theirMac = mac;
        int port = RandomNumberGenerator.GetInt32(1024, 2048);
        var listener = new UdpClient(AddressFamily.InterNetwork) { ExclusiveAddressUse = false, EnableBroadcast = true };
        listener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        try { listener.Client.Bind(new IPEndPoint(IPAddress.Any, port)); sockets.Add(listener); } catch (SocketException) { listener.Dispose(); }
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces().Where(a =>
            a.OperationalStatus == OperationalStatus.Up && a.NetworkInterfaceType != NetworkInterfaceType.Loopback))
        {
            byte[] own = adapter.GetPhysicalAddress().GetAddressBytes();
            if (own.Length != 6) continue;
            foreach (var unicast in adapter.GetIPProperties().UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork))
            {
                try
                {
                    var socket = new UdpClient(AddressFamily.InterNetwork) { ExclusiveAddressUse = false, EnableBroadcast = true };
                    socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    socket.Client.Bind(new IPEndPoint(unicast.Address, port));
                    sockets.Add(socket);
                    adapters.Add((socket, own));
                }
                catch (SocketException) { }
            }
        }
        if (adapters.Count == 0) throw new InvalidOperationException("Brak aktywnej karty sieciowej do połączenia MAC-Telnet.");
        foreach (var socket in sockets) _ = ReceiveLoop(socket);
        _ = KeepAlive();
    }

    public static async Task<MacTelnet> Connect(string mac, string user, string password, CancellationToken token)
    {
        byte[] target = mac.Split(':', '-').Select(part => Convert.ToByte(part, 16)).ToArray();
        var telnet = new MacTelnet(target);
        try
        {
            await telnet.Start(token);
            await telnet.Login(user, password, token);
            return telnet;
        }
        catch { telnet.Dispose(); throw; }
    }

    private byte[] Header(byte type, uint counter, byte[] ourMac)
    {
        byte[] packet = new byte[22];
        packet[0] = 1; packet[1] = type;
        ourMac.CopyTo(packet, 2); theirMac.CopyTo(packet, 8);
        packet[14] = (byte)(session >> 8); packet[15] = (byte)session; // client → server: session key, then client type
        packet[16] = 0x00; packet[17] = 0x15;
        packet[18] = (byte)(counter >> 24); packet[19] = (byte)(counter >> 16); packet[20] = (byte)(counter >> 8); packet[21] = (byte)counter;
        return packet;
    }

    private async Task SendRaw(byte[] packet, UdpClient? socket = null)
    {
        try { await (socket ?? chosen!.Value.Socket).SendAsync(packet, Broadcast); } catch (SocketException) { } catch (ObjectDisposedException) { }
    }

    private async Task Start(CancellationToken token)
    {
        for (int attempt = 0; attempt < 12 && chosen is null; attempt++)
        {
            foreach (var (socket, mac) in adapters) await SendRaw(Header(SessionStart, 0, mac), socket);
            await Task.Delay(400, token);
        }
        if (chosen is null)
            throw new IOException("Urządzenie nie odpowiada po MAC-Telnet. Sprawdź, czy jest w tej samej sieci LAN i czy MAC Server (Tools → MAC Server) jest włączony.");
    }

    private static uint ReadUInt32(byte[] data, int offset) =>
        (uint)(data[offset] << 24 | data[offset + 1] << 16 | data[offset + 2] << 8 | data[offset + 3]);

    private async Task ReceiveLoop(UdpClient socket)
    {
        while (!life.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try { received = await socket.ReceiveAsync(life.Token); }
            catch (Exception) { if (life.IsCancellationRequested) return; continue; }
            Handle(received.Buffer);
        }
    }

    private void Handle(byte[] p)
    {
        if (p.Length < 22 || p[0] != 1 || !p.AsSpan(2, 6).SequenceEqual(theirMac)) return;
        if ((p[16] << 8 | p[17]) != session) return; // server → client: client type, then session key
        byte[] dst = p[8..14];
        lock (sync)
        {
            if (chosen is null)
            {
                foreach (var adapter in adapters)
                    if (adapter.Mac.AsSpan().SequenceEqual(dst)) { chosen = adapter; break; }
                if (chosen is null) return;
            }
            else if (!chosen.Value.Mac.AsSpan().SequenceEqual(dst)) return;
        }
        uint counter = ReadUInt32(p, 18);
        switch (p[1])
        {
            case Ack:
                lock (sync) if (!hasAck || (int)(counter - lastAck) > 0) { lastAck = counter; hasAck = true; }
                break;
            case Data:
                byte[] payload = p[22..];
                _ = SendRaw(Header(Ack, counter + (uint)payload.Length, chosen!.Value.Mac));
                bool fresh;
                lock (sync)
                {
                    fresh = !inStarted || (int)(counter - inCounter) >= 0;
                    if (fresh) { inStarted = true; inCounter = counter + (uint)payload.Length; }
                }
                if (fresh) Process(payload);
                break;
            case Ping:
                _ = SendRaw([.. Header(Pong, counter, chosen!.Value.Mac), .. p[22..]]);
                break;
            case End:
                lock (sync) closed = true;
                _ = SendRaw(Header(End, 0, chosen!.Value.Mac));
                control.Writer.TryComplete();
                break;
        }
    }

    private void Process(byte[] payload)
    {
        int position = 0;
        while (position < payload.Length)
        {
            if (position + 9 <= payload.Length && payload.AsSpan(position, 4).SequenceEqual(Magic))
            {
                int length = (int)ReadUInt32(payload, position + 5);
                if (length < 0 || position + 9 + length > payload.Length) return;
                control.Writer.TryWrite((payload[position + 4], payload[(position + 9)..(position + 9 + length)]));
                position += 9 + length;
                continue;
            }
            string text = Encoding.Latin1.GetString(payload, position, payload.Length - position);
            lock (sync) terminal.Append(text);
            // Terminal capability probe: answer cursor position (= terminal width) and identity.
            if (text.Contains("\x1b[6n") || text.Contains("\x9b" + "6n")) _ = Task.Run(() => Type("\x1b[100;400R", CancellationToken.None));
            if (text.Contains("\x1bZ")) _ = Task.Run(() => Type("\x1b[?6c", CancellationToken.None));
            return;
        }
    }

    private static byte[] Cp(byte type, byte[] data) =>
        [.. Magic, type, (byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length, .. data];

    private async Task SendData(byte[] payload, CancellationToken token)
    {
        await sendGate.WaitAsync(token);
        try
        {
            if (closed) throw new IOException("Sesja MAC-Telnet została zamknięta przez urządzenie.");
            uint counter = outCounter, expected = outCounter + (uint)payload.Length;
            outCounter = expected;
            byte[] packet = [.. Header(Data, counter, chosen!.Value.Mac), .. payload];
            foreach (int wait in new[] { 15, 20, 30, 50, 90, 170, 330, 660, 1000, 1000, 1000, 1000 })
            {
                await SendRaw(packet);
                var started = Environment.TickCount64;
                while (Environment.TickCount64 - started < wait)
                {
                    lock (sync) if (hasAck && (int)(lastAck - expected) >= 0) return;
                    await Task.Delay(5, token);
                }
            }
            throw new IOException("Brak potwierdzenia od urządzenia (MAC-Telnet).");
        }
        finally { sendGate.Release(); }
    }

    private Task Type(string text, CancellationToken token) => SendData(Encoding.UTF8.GetBytes(text), token);

    private async Task KeepAlive()
    {
        while (!life.IsCancellationRequested)
        {
            try { await Task.Delay(10000, life.Token); } catch (OperationCanceledException) { return; }
            if (chosen is not null && !closed) await SendRaw(Header(Ack, outCounter, chosen.Value.Mac));
        }
    }

    private async Task<byte[]> WaitControl(byte type, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, life.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            while (true)
            {
                var (kind, data) = await control.Reader.ReadAsync(timeout.Token);
                if (kind == type) return data;
            }
        }
        catch (ChannelClosedException) { throw new InvalidOperationException(LoginError() ?? "Urządzenie zamknęło sesję MAC-Telnet (złe hasło?)."); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new InvalidOperationException(LoginError() ?? "Brak odpowiedzi podczas logowania MAC-Telnet."); }
    }

    private string? LoginError()
    {
        string text = Clean(TerminalText());
        return Regex.IsMatch(text, @"Login failed|incorrect username or password", RegexOptions.IgnoreCase)
            ? "Nieprawidłowy użytkownik lub hasło (MAC-Telnet)." : null;
    }

    private async Task Login(string user, string password, CancellationToken token)
    {
        byte[] clientPrivate = RandomNumberGenerator.GetBytes(32);
        var (clientX, clientParity) = EcSrp5.PublicKey(clientPrivate);
        await SendData([.. Cp(BeginAuth, []), .. Cp(PassSalt, [.. Encoding.UTF8.GetBytes(user), 0, .. clientX, clientParity])], token);
        byte[] salt = await WaitControl(PassSalt, token);
        byte[] response = salt.Length switch
        {
            49 => EcSrp5.Confirmation(user, password, clientPrivate, clientX, salt[..32], salt[32], salt[33..49]),
            16 => [0, .. MD5.HashData([0, .. Encoding.UTF8.GetBytes(password), .. salt])],
            _ => throw new InvalidOperationException("Nieobsługiwany sposób logowania MAC-Telnet."),
        };
        await SendData([.. Cp(PasswordCp, response), .. Cp(UsernameCp, Encoding.UTF8.GetBytes(user)),
            .. Cp(TermType, Encoding.ASCII.GetBytes("vt102")), .. Cp(TermWidth, [0x90, 0x01]), .. Cp(TermHeight, [100, 0])], token);
        await WaitControl(EndAuth, token);
        await Type("\r", token); // the router stays silent until the client "knocks"
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, life.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        bool answeredLicense = false;
        while (true)
        {
            string text = Clean(TerminalText());
            if (LoginError() is string error) throw new InvalidOperationException(error);
            if (Regex.IsMatch(text, @"new password\s*>", RegexOptions.IgnoreCase))
                throw new InvalidOperationException("Router wymaga ustawienia nowego hasła. Zaloguj się raz w Winboxie.");
            if (!answeredLicense && Regex.IsMatch(text, @"software license\?\s*\[Y/n\]", RegexOptions.IgnoreCase))
            { answeredLicense = true; await Type("n", token); }
            string last = LastLine(text);
            if (Regex.IsMatch(last, @"^\[[^\]\r\n]+\]\s*>\s*$")) { prompt = last.Trim(); break; }
            try { await Task.Delay(30, timeout.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { throw new IOException("Nie pojawił się wiersz poleceń RouterOS po zalogowaniu MAC-Telnet."); }
        }
    }

    private string TerminalText() { lock (sync) return terminal.ToString(); }

    private static readonly Regex Escapes = new(@"\x1B\[[0-?]*[ -/]*[@-~]|\x9B[0-?]*[ -/]*[@-~]|\x1B[()][0-9A-Za-z]|\x1B[@-Z\\-_]|[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]");

    private static string Clean(string raw) =>
        string.Join("\n", Escapes.Replace(raw, "").Split('\n').Select(line =>
            line.Split('\r').LastOrDefault(part => part.Length > 0) ?? ""));

    private static string LastLine(string text) => text[(text.LastIndexOf('\n') + 1)..];

    // Runs one RouterOS CLI line and returns the lines it printed.
    public async Task<List<string>> Execute(string command, CancellationToken token)
    {
        await execGate.WaitAsync(token);
        try
        {
            int number = Interlocked.Increment(ref sequence);
            string start = $"MTS{number}X{session}", end = $"MTE{number}X{session}";
            lock (sync) terminal.Clear();
            await Type($":put \"{start}\"; {command}; :put \"{end}\"\r", token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, life.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            while (true)
            {
                string text = Clean(TerminalText());
                var lines = text.Split('\n').Select(line => line.TrimEnd()).ToList();
                int first = lines.FindIndex(line => line.Trim() == start);
                int last = first < 0 ? -1 : lines.FindIndex(first + 1, line => line.Trim() == end);
                if (first >= 0 && last > first) return lines.GetRange(first + 1, last - first - 1);
                // Command aborted (syntax or runtime error): prompt is back without the end marker.
                if (text.Contains('\n') && Regex.IsMatch(LastLine(text), @"^\[[^\]\r\n]+\]\s*>\s*$"))
                {
                    var errors = lines.Skip(1).Where(line => line.Trim().Length > 0 && line.Trim() != start
                        && !Regex.IsMatch(line, @"^\[[^\]\r\n]+\]\s*>")).ToList();
                    throw new InvalidOperationException(errors.Count > 0 ? string.Join(" ", errors).Trim() : "Polecenie RouterOS nie powiodło się.");
                }
                if (closed) throw new IOException("Sesja MAC-Telnet została zamknięta.");
                try { await Task.Delay(15, timeout.Token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                { throw new IOException("Brak odpowiedzi RouterOS po MAC-Telnet."); }
            }
        }
        finally { execGate.Release(); }
    }

    public void Dispose()
    {
        if (chosen is not null && !closed) try { chosen.Value.Socket.Send(Header(End, outCounter, chosen.Value.Mac), Broadcast); } catch { }
        life.Cancel();
        foreach (var socket in sockets) socket.Dispose();
    }
}
