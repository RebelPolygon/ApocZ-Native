using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Xna.Framework.Net;

namespace ApocZ.Net.Lan;

/// <summary>A session seen on the LAN. Updated by the discovery thread while the game shows it.</summary>
sealed class FoundSession
{
    public required ulong SessionId;
    public required IPEndPoint EndPoint;
    public volatile string HostName = "";
    public volatile int GamerCount, OpenSlots;
    public volatile int?[] Properties = [];
    public TimeSpan RoundTrip;
    public long LastSeen;
}

/// <summary>
/// This process's network presence: a UDP socket and a TCP listener on the same port, 31416 or the next free one up to
/// 31431 (so up to 16 copies can run on one machine), or APOCZ_NET_PORT. It finds sessions by asking every game port
/// on this machine and the LAN's broadcast addresses, answers those questions while hosting, and hands incoming
/// connections and datagrams to the current session.
/// </summary>
sealed class NetNode
{
    public const int FirstPort = 31416, LastPort = 31431;
    const int FindIdleMs = 15_000, QueryEveryMs = 1_500, ExpireMs = 6_000;

    static NetNode? _default;
    static readonly object DefaultLock = new();

    /// <summary>The default node if it has been opened (without opening it).</summary>
    public static NetNode? Existing { get { lock (DefaultLock) return _default; } }

    /// <summary>The node the game's static calls use; opened on first use.</summary>
    public static NetNode Default
    {
        get
        {
            lock (DefaultLock)
                return _default ??= new NetNode(int.TryParse(Environment.GetEnvironmentVariable("APOCZ_NET_PORT"), out int p) ? p : 0);
        }
    }

    public readonly int Port;
    readonly Socket _udp, _listener;
    readonly ConcurrentDictionary<ulong, FoundSession> _found = new();
    readonly object _discoveryLock = new();
    long _lastFind = long.MinValue / 2;
    bool _discovering;

    /// <summary>The session this node hosts or belongs to.</summary>
    public volatile NetworkSession? Session;

    public NetNode(int port)
    {
        foreach (int p in port > 0 ? [port] : Enumerable.Range(FirstPort, LastPort - FirstPort + 1))
        {
            var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                udp.EnableBroadcast = true;
                if (OperatingSystem.IsWindows()) udp.IOControl(-1744830452 /* SIO_UDP_CONNRESET */, [0, 0, 0, 0], null);
                udp.Bind(new IPEndPoint(IPAddress.Any, p));
                tcp.Bind(new IPEndPoint(IPAddress.Any, p));
                tcp.Listen(16);
                (_udp, _listener, Port) = (udp, tcp, p);
                break;
            }
            catch (SocketException) { udp.Dispose(); tcp.Dispose(); }
        }
        if (_udp == null || _listener == null)
            throw new NetworkException(port > 0 ? $"Network port {port} is in use" : $"No free network port in {FirstPort}-{LastPort}");
        new Thread(UdpLoop) { IsBackground = true, Name = "ApocZ.Net UDP" }.Start();
        new Thread(AcceptLoop) { IsBackground = true, Name = "ApocZ.Net accept" }.Start();
        Log($"listening on port {Port} (TCP and UDP)");
    }

    internal static void Log(string message) => Console.Error.WriteLine("[net] " + message);

    static long Now => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

    // ---- Discovery -------------------------------------------------------------------------------------------

    /// <summary>The sessions found so far that match <paramref name="search"/> and have room. The first call after a
    /// while sends a query and waits a moment for answers; after that it's a cache read, refreshed in the background
    /// for as long as the game keeps asking.</summary>
    public List<FoundSession> Find(NetworkSessionProperties search)
    {
        bool cold;
        lock (_discoveryLock)
        {
            cold = Now - _lastFind > FindIdleMs;
            _lastFind = Now;
            if (!_discovering)
            {
                _discovering = true;
                new Thread(DiscoveryLoop) { IsBackground = true, Name = "ApocZ.Net discovery" }.Start();
            }
        }
        if (cold) { SendQueries(); Thread.Sleep(100); }
        ulong own = Session?.SessionId ?? 0;
        long now = Now;
        return _found.Values
            .Where(f => now - f.LastSeen < ExpireMs && f.SessionId != own && f.OpenSlots > 0 && search.Matches(f.Properties))
            .OrderBy(f => f.HostName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    void DiscoveryLoop()
    {
        while (true)
        {
            lock (_discoveryLock)
                if (Now - _lastFind > FindIdleMs) { _discovering = false; return; }
            SendQueries();
            foreach (var (id, f) in _found)
                if (Now - f.LastSeen > ExpireMs) _found.TryRemove(id, out _);
            Thread.Sleep(QueryEveryMs);
        }
    }

    /// <summary>A discovery query: the time (echoed back, for the ping) and the private codes this player knows.</summary>
    byte[] Query() => Wire.Build(w =>
    {
        w.Write(Wire.Magic);
        w.Write((byte)UdpKind.Query);
        w.Write(Now);
        Privacy.Write(w, Privacy.Codes);
    });

    /// <summary>Asks the known addresses (ApocZ.Net.Direct). Name lookups can block, so this runs off the calling thread.</summary>
    public void QueryDirect()
    {
        if (Direct.Addresses.Count == 0) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            var query = Query();
            foreach (var target in Direct.Targets()) SendUdp(query, target);
        });
    }

    void SendQueries()
    {
        QueryDirect();
        var query = Query();
        var targets = new List<IPAddress> { IPAddress.Loopback, IPAddress.Broadcast };
        targets.AddRange(BroadcastAddresses());
        foreach (var address in targets)
            for (int p = FirstPort; p <= LastPort; p++)
                if (p != Port || !IPAddress.IsLoopback(address))
                    SendUdp(query, new IPEndPoint(address, p));
    }

    /// <summary>The directed broadcast address of every IPv4 network this machine is on.</summary>
    static IEnumerable<IPAddress> BroadcastAddresses()
    {
        NetworkInterface[] interfaces;
        try { interfaces = NetworkInterface.GetAllNetworkInterfaces(); }
        catch (Exception) { yield break; }
        foreach (var nic in interfaces)
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var u in nic.GetIPProperties().UnicastAddresses)
            {
                if (u.Address.AddressFamily != AddressFamily.InterNetwork || u.IPv4Mask == null) continue;
                var ip = u.Address.GetAddressBytes();
                var mask = u.IPv4Mask.GetAddressBytes();
                for (int i = 0; i < 4; i++) ip[i] |= (byte)~mask[i];
                yield return new IPAddress(ip);
            }
        }
    }

    void OnAnswer(BinaryReader r, IPEndPoint from)
    {
        long sent = r.ReadInt64();
        ulong id = r.ReadUInt64();
        int gamers = r.ReadByte(), open = r.ReadByte(), port = r.ReadUInt16();
        var props = new int?[NetworkSessionProperties.Slots];
        for (int i = 0; i < props.Length; i++) { bool set = r.ReadBoolean(); int v = r.ReadInt32(); props[i] = set ? v : null; }
        string name = r.ReadString();

        var endPoint = new IPEndPoint(from.Address, port);
        var found = _found.GetOrAdd(id, _ => new FoundSession { SessionId = id, EndPoint = endPoint });
        // The same host can answer on loopback and on the LAN; on this machine, prefer loopback.
        if (IPAddress.IsLoopback(endPoint.Address) || !IPAddress.IsLoopback(found.EndPoint.Address)) found.EndPoint = endPoint;
        found.HostName = name;
        found.GamerCount = gamers;
        found.OpenSlots = open;
        found.Properties = props;
        found.RoundTrip = TimeSpan.FromMilliseconds(Math.Max(0, Now - sent));
        found.LastSeen = Now;
    }

    // ---- Sockets ---------------------------------------------------------------------------------------------

    public void SendUdp(byte[] datagram, IPEndPoint to)
    {
        Interlocked.Add(ref Wire.UdpBytesOut, datagram.Length);
        Interlocked.Increment(ref Wire.UdpPacketsOut);
        try { _udp.SendTo(datagram, to); }
        catch (Exception) { }   // an unreachable broadcast address or a full buffer: like any lost datagram
    }

    void UdpLoop()
    {
        var buffer = new byte[65536];
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        while (true)
        {
            int n;
            try { n = _udp.ReceiveFrom(buffer, ref from); }
            catch (SocketException) { continue; }
            catch (ObjectDisposedException) { return; }
            if (n < 5 || BitConverter.ToUInt32(buffer) != Wire.Magic) continue;
            Interlocked.Add(ref Wire.UdpBytesIn, n);
            Interlocked.Increment(ref Wire.UdpPacketsIn);
            var sender = (IPEndPoint)from;
            try
            {
                switch ((UdpKind)buffer[4])
                {
                    case UdpKind.Query:
                        using (var q = new BinaryReader(new MemoryStream(buffer, 13, n - 13, writable: false)))
                            if (Session?.Answer(BitConverter.ToInt64(buffer, 5), Privacy.Read(q)) is { } answer) SendUdp(answer, sender);
                        break;
                    case UdpKind.Answer:
                        using (var r = new BinaryReader(new MemoryStream(buffer, 5, n - 5, writable: false))) OnAnswer(r, sender);
                        break;
                    case UdpKind.Data:
                        Session?.OnDatagram(buffer.AsSpan(5, n - 5), sender);
                        break;
                    case UdpKind.Batch:
                        Session?.OnBatch(buffer.AsSpan(5, n - 5));
                        break;
                    case UdpKind.Voice:
                        Session?.OnVoice(buffer.AsSpan(5, n - 5));
                        break;
                }
            }
            catch (Exception) { }   // a malformed datagram
        }
    }

    void AcceptLoop()
    {
        while (true)
        {
            Socket socket;
            try { socket = _listener.Accept(); }
            catch (SocketException) { continue; }
            catch (ObjectDisposedException) { return; }
            var connection = new Connection(socket);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var first = connection.TakeNext(5000);
                if (first is { Kind: TcpKind.Hello or TcpKind.PeerHello } frame && Session is { IsDisposed: false } session)
                    session.OnIncoming(connection, frame);
                else
                {
                    connection.Send(TcpKind.Reject, Wire.Build(w => w.Write("No session here")));
                    connection.Close();
                }
            });
        }
    }
}
