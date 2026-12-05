using System.Collections.Concurrent;
using System.Net;
using ApocZ.Net.Lan;
using Microsoft.Xna.Framework.GamerServices;

namespace Microsoft.Xna.Framework.Net;

public class NetworkGamer : Gamer
{
    internal NetworkGamer(NetworkSession session, byte id, string gamertag, uint joinSequence)
    {
        Session = session;
        Id = id;
        Gamertag = gamertag;
        JoinSequence = joinSequence;
    }

    /// <summary>1–254, assigned by the host and never reused within a session (the game treats 0 as "nobody").</summary>
    public byte Id { get; }
    public NetworkSession Session { get; }
    public bool IsHost => Session.Host == this;
    public virtual bool IsLocal => false;
    public bool IsReady { get; set; }
    public bool IsTalking => false;
    public bool HasVoice => false;
    public bool IsMutedByLocalUser => false;
    public bool IsPrivateSlot => false;
    public bool HasLeftSession { get; internal set; }
    public TimeSpan RoundtripTime => TimeSpan.Zero;

    /// <summary>Join order; the host is 0. Decides the order of AllGamers and the next host.</summary>
    internal readonly uint JoinSequence;
}

public sealed class LocalNetworkGamer : NetworkGamer
{
    internal LocalNetworkGamer(NetworkSession session, byte id, SignedInGamer? signedIn, string gamertag, uint joinSequence)
        : base(session, id, gamertag, joinSequence) => SignedInGamer = signedIn;

    public override bool IsLocal => true;
    public SignedInGamer? SignedInGamer { get; }

    internal readonly Queue<(byte[] Data, NetworkGamer Sender)> Inbox = new();

    public bool IsDataAvailable => Inbox.Count > 0;

    /// <summary>Sends to every gamer, including this machine's own (the game expects its broadcasts back).</summary>
    public void SendData(PacketWriter data, SendDataOptions options) => Session.Send(this, data.Take(), options, null);

    public void SendData(PacketWriter data, SendDataOptions options, NetworkGamer recipient) => Session.Send(this, data.Take(), options, recipient);

    public void SendData(byte[] data, SendDataOptions options) => Session.Send(this, (byte[])data.Clone(), options, null);

    public void SendData(byte[] data, SendDataOptions options, NetworkGamer recipient) => Session.Send(this, (byte[])data.Clone(), options, recipient);

    /// <summary>Puts the next received message (exactly as sent) into <paramref name="data"/> and returns its length.</summary>
    public int ReceiveData(PacketReader data, out NetworkGamer? sender)
    {
        if (!Inbox.TryDequeue(out var message)) { sender = null; return 0; }
        data.Load(message.Data);
        sender = message.Sender;
        return message.Data.Length;
    }
}

/// <summary>
/// A multiplayer session over the LAN. The game calls everything from its update thread; network threads only queue
/// work, and Update() applies it there: membership changes and events first come, first served, then messages, so no
/// message from a gamer arrives before that gamer's GamerJoined.
/// </summary>
public sealed class NetworkSession : IDisposable
{
    sealed class Peer
    {
        public required NetworkGamer Gamer;
        public required Connection Link;
        public required IPEndPoint Udp;
        public ushort SendSequence, ReceiveSequence;
        public bool HasReceived;
        // Sends waiting for the end of this Update: TCP frames, and unreliable units for one batch datagram.
        public readonly List<byte[]> TcpOut = [];
        public readonly List<(byte Options, ushort Sequence, byte[] Data)> UdpOut = [];
    }

    internal readonly NetNode Node;
    internal readonly ulong SessionId;
    readonly int?[] _properties;
    readonly List<NetworkGamer> _all = [], _remote = [];
    readonly List<LocalNetworkGamer> _local = [];
    readonly Dictionary<byte, Peer> _peers = [];
    readonly ConcurrentQueue<Action> _work = new();
    readonly Timer _heartbeat;
    volatile Peer[] _peerList = [];
    volatile byte[]? _answer;
    NetworkGamer _host = null!;
    int _nextId;
    uint _nextJoinSequence;
    bool _ended;
    readonly PacketLog? _log = PacketLog.FromEnvironment();

    NetworkSession(NetNode node, ulong sessionId, int?[] properties, int maxGamers)
    {
        Node = node;
        SessionId = sessionId;
        _properties = properties;
        MaxGamers = maxGamers;
        AllGamers = new GamerCollection<NetworkGamer>(_all);
        RemoteGamers = new GamerCollection<NetworkGamer>(_remote);
        LocalGamers = new GamerCollection<LocalNetworkGamer>(_local);
        _heartbeat = new Timer(_ => Heartbeat(), null, 1000, 1000);
    }

    // ---- The XNA surface -------------------------------------------------------------------------------------

    public GamerCollection<NetworkGamer> AllGamers { get; }
    public GamerCollection<LocalNetworkGamer> LocalGamers { get; }
    public GamerCollection<NetworkGamer> RemoteGamers { get; }
    public NetworkGamer Host => _host;
    public bool IsHost => _host.IsLocal;
    public bool IsDisposed { get; private set; }
    public bool IsEveryoneReady => _all.All(g => g.IsReady);
    public bool AllowHostMigration { get; set; }
    public bool AllowJoinInProgress { get => _allowJoinInProgress; set { _allowJoinInProgress = value; BuildAnswer(); } }
    bool _allowJoinInProgress;
    public int MaxGamers { get; set; }
    public int PrivateGamerSlots { get; set; }
    public NetworkSessionState SessionState { get; private set; } = NetworkSessionState.Lobby;
    public NetworkSessionType SessionType => NetworkSessionType.PlayerMatch;
    public NetworkSessionProperties SessionProperties => NetworkSessionProperties.From(_properties);
    public int BytesPerSecondReceived => 0;
    public int BytesPerSecondSent => 0;
    public TimeSpan SimulatedLatency { get; set; }
    public float SimulatedPacketLoss { get; set; }

    /// <summary>When hosting, the host's own GamerJoined is raised as soon as the game subscribes (it does so right
    /// after Create): the game's handler attaches the player (NetGamerRef), and the player can spawn before the first
    /// Update. Otherwise GamerJoined is raised by Update.</summary>
    public event EventHandler<GamerJoinedEventArgs>? GamerJoined
    {
        add
        {
            _gamerJoined += value;
            if (_hostJoinPending is { } local && value != null)
            {
                _hostJoinPending = null;
                value(this, new GamerJoinedEventArgs(local));
            }
        }
        remove => _gamerJoined -= value;
    }
    EventHandler<GamerJoinedEventArgs>? _gamerJoined;
    LocalNetworkGamer? _hostJoinPending;
    public event EventHandler<GamerLeftEventArgs>? GamerLeft;
    public event EventHandler<HostChangedEventArgs>? HostChanged;
    public event EventHandler<NetworkSessionEndedEventArgs>? SessionEnded;
    public event EventHandler<GameStartedEventArgs>? GameStarted;
    public event EventHandler<GameEndedEventArgs>? GameEnded;

    /// <summary>Never raised yet: joining by invitation (an address) comes with direct-IP play.</summary>
#pragma warning disable CS0067
    public static event EventHandler<InviteAcceptedEventArgs>? InviteAccepted;
#pragma warning restore CS0067

    public NetworkGamer? FindGamerById(byte gamerId) => _all.FirstOrDefault(g => g.Id == gamerId);

    public void StartGame() { SessionState = NetworkSessionState.Playing; GameStarted?.Invoke(this, new GameStartedEventArgs()); BuildAnswer(); }
    public void EndGame() { SessionState = NetworkSessionState.Lobby; GameEnded?.Invoke(this, new GameEndedEventArgs()); BuildAnswer(); }
    public void ResetReady() { foreach (var g in _all) g.IsReady = false; }

    /// <summary>Starts hosting on this machine. Instant: the local gamer is the host (Id 1) and its GamerJoined is
    /// raised by the first Update.</summary>
    public static NetworkSession Create(NetworkSessionType sessionType, int maxLocalGamers, int maxGamers) =>
        Create(sessionType, maxLocalGamers, maxGamers, 0, null);

    public static NetworkSession Create(NetworkSessionType sessionType, int maxLocalGamers, int maxGamers, int privateGamerSlots,
        NetworkSessionProperties? sessionProperties) =>
        StartHosting(NetNode.Default, LocalName(), maxGamers, sessionProperties);

    /// <summary>The joinable sessions on the LAN that match <paramref name="searchProperties"/>.</summary>
    public static AvailableNetworkSessionCollection Find(NetworkSessionType sessionType, int maxLocalGamers,
        NetworkSessionProperties? searchProperties) =>
        new(NetNode.Default.Find(searchProperties ?? new NetworkSessionProperties()).Select(f => new AvailableNetworkSession(f)).ToList());

    /// <summary>Connects in the background; poll IsCompleted, then call EndJoin.</summary>
    public static IAsyncResult BeginJoin(AvailableNetworkSession availableSession, AsyncCallback? callback, object? asyncState) =>
        new JoinOperation(NetNode.Default, LocalName(), availableSession.Found, callback, asyncState);

    /// <summary>The joined session, or NetworkSessionJoinException.</summary>
    public static NetworkSession EndJoin(IAsyncResult result) => ((JoinOperation)result).Finish();

    public static NetworkSession Join(AvailableNetworkSession availableSession) => EndJoin(BeginJoin(availableSession, null, null));

    public static NetworkSession JoinInvited(int maxLocalGamers) =>
        throw new NetworkSessionJoinException("There is no invitation to accept", NetworkSessionJoinError.SessionNotFound);

    /// <summary>Applies everything the network threads received since the last call and raises the events.</summary>
    public void Update()
    {
        if (IsDisposed) return;
        for (int n = _work.Count; n > 0 && _work.TryDequeue(out var work); n--) work();
        Flush();
        _log?.Tick();
    }

    /// <summary>Leaves: tells everyone and closes every link. Raises no events here.</summary>
    public void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        _heartbeat.Dispose();
        if (Node.Session == this) Node.Session = null;
        Flush();
        foreach (var peer in _peerList) { peer.Link.Send(TcpKind.Leave); peer.Link.Close(); }
        foreach (var g in _all) g.IsDisposed = true;
        foreach (var g in _local) g.Inbox.Clear();
        _answer = null;
        NetNode.Log("left the session");
    }

    // ---- Creating and joining -------------------------------------------------------------------------------

    static string LocalName() => Gamer.SignedInGamers[PlayerIndex.One]?.Gamertag is { Length: > 0 } name ? name : "Player";

    /// <summary>The private session's code (normalized), or null for a public session (see ApocZ.Net.Privacy).</summary>
    internal string? PrivateCode { get; private set; }

    internal static NetworkSession StartHosting(NetNode node, string name, int maxGamers, NetworkSessionProperties? properties)
    {
        if (node.Session is { IsDisposed: false } old) old.Dispose();
        var session = new NetworkSession(node, (ulong)Random.Shared.NextInt64(1, long.MaxValue), properties?.ToArray() ?? new int?[NetworkSessionProperties.Slots],
            Math.Clamp(maxGamers, 1, 254));
        if (ApocZ.Net.Privacy.CreateNextPrivate) { ApocZ.Net.Privacy.CreateNextPrivate = false; session.PrivateCode = ApocZ.Net.Privacy.NewCode(); NetNode.Log($"private session, code {ApocZ.Net.Privacy.Format(session.PrivateCode)}"); }
        var local = new LocalNetworkGamer(session, 1, Gamer.SignedInGamers[PlayerIndex.One], name, 0);
        session._local.Add(local);
        session._all.Add(local);
        session._host = local;
        session._nextId = 2;
        session._nextJoinSequence = 1;
        session._hostJoinPending = local;
        session._work.Enqueue(() =>
        {
            if (session._hostJoinPending == null) return;   // already raised on subscription
            session._hostJoinPending = null;
            session._gamerJoined?.Invoke(session, new GamerJoinedEventArgs(local));
        });
        session.BuildAnswer();
        node.Session = session;
        NetNode.Log($"hosting as {name} on port {node.Port}");
        return session;
    }

    /// <summary>Builds the session from a completed join. This machine's gamer is in LocalGamers and AllGamers at once
    /// (the game reads its Id straight away); the other members enter AllGamers only as their GamerJoined is raised by
    /// the first Update, host first, then in join order, then this machine's gamer. The game updates every gamer in
    /// AllGamers before it calls Update, and relies on GamerJoined having attached its player (Gamer.Tag) by then.</summary>
    internal static NetworkSession FromJoin(NetNode node, FoundSession found, JoinOperation.Result join)
    {
        if (node.Session is { IsDisposed: false } old) old.Dispose();
        var session = new NetworkSession(node, found.SessionId, found.Properties, 15) { AllowHostMigration = true, AllowJoinInProgress = true, PrivateCode = join.PrivateCode };
        var local = new LocalNetworkGamer(session, join.YourId, Gamer.SignedInGamers[PlayerIndex.One], join.YourName, join.YourJoinSequence);
        session._local.Add(local);
        session._all.Add(local);
        foreach (var m in join.Members.OrderBy(m => m.JoinSequence))
        {
            var gamer = new NetworkGamer(session, m.Id, m.Name, m.JoinSequence);
            session.AddPeer(gamer, m.Link, m.Udp, listed: false);
            if (m.IsHost) session._host = gamer;
            session._work.Enqueue(() =>
            {
                if (!session._peers.ContainsKey(gamer.Id)) return;   // left before we got to it
                session.List(gamer);
                session._gamerJoined?.Invoke(session, new GamerJoinedEventArgs(gamer));
            });
        }
        session._work.Enqueue(() => session._gamerJoined?.Invoke(session, new GamerJoinedEventArgs(local)));
        session._nextId = join.Members.Select(m => (int)m.Id).Append(local.Id).Max() + 1;
        session._nextJoinSequence = join.Members.Select(m => m.JoinSequence).Append(local.JoinSequence).Max() + 1;
        node.Session = session;
        // Only now do the links deliver: their frames queue up behind the GamerJoined events above.
        foreach (var peer in session._peerList) session.Listen(peer);
        NetNode.Log($"joined {session._host.Gamertag}'s session as {local.Gamertag} (id {local.Id})");
        return session;
    }

    void InsertInJoinOrder(NetworkGamer gamer)
    {
        int i = _all.FindIndex(g => g.JoinSequence > gamer.JoinSequence);
        _all.Insert(i < 0 ? _all.Count : i, gamer);
    }

    Peer AddPeer(NetworkGamer gamer, Connection link, IPEndPoint udp, bool listed = true)
    {
        var peer = new Peer { Gamer = gamer, Link = link, Udp = udp };
        _peers[gamer.Id] = peer;
        _peerList = [.. _peers.Values];
        if (listed) List(gamer);
        return peer;
    }

    /// <summary>Puts a remote gamer into AllGamers and RemoteGamers (in join order).</summary>
    void List(NetworkGamer gamer)
    {
        _remote.Add(gamer);
        _remote.Sort((a, b) => a.JoinSequence.CompareTo(b.JoinSequence));
        InsertInJoinOrder(gamer);
        BuildAnswer();
    }

    void Listen(Peer peer) => peer.Link.Attach(frame => _work.Enqueue(() => OnFrame(peer, frame)), () => _work.Enqueue(() => Lost(peer.Gamer)));

    /// <summary>A new connection to this machine (network thread): a join request (when hosting) or a new member
    /// linking up with the existing ones.</summary>
    internal void OnIncoming(Connection link, Frame first) => _work.Enqueue(() =>
    {
        if (IsDisposed) { link.Close(); return; }
        using var r = Wire.Reader(first.Body);
        if (first.Kind == TcpKind.Hello) AcceptJoin(link, r);
        else AcceptPeer(link, r);
    });

    void Reject(Connection link, string reason)
    {
        NetNode.Log($"refused a connection from {link.Remote}: {reason}");
        link.Send(TcpKind.Reject, Wire.Build(w => w.Write(reason)));
        link.Close();
    }

    void AcceptJoin(Connection link, BinaryReader r)
    {
        uint magic = r.ReadUInt32();
        ulong sessionId = r.ReadUInt64();
        string name = r.ReadString();
        int port = r.ReadUInt16();
        var codes = ApocZ.Net.Privacy.Read(r);
        if (magic != Wire.Magic) { Reject(link, "Different game version"); return; }
        if (PrivateCode != null && !codes.Contains(PrivateCode)) { Reject(link, "That session is private"); return; }
        if (!IsHost || _ended) { Reject(link, "That session has ended"); return; }
        if (sessionId != SessionId) { Reject(link, "That session has ended"); return; }
        if (_all.Count >= MaxGamers) { Reject(link, "The session is full"); return; }
        if (SessionState == NetworkSessionState.Playing && !AllowJoinInProgress) { Reject(link, "The game has started"); return; }
        if (_all.Any(g => string.Equals(g.Gamertag, name, StringComparison.OrdinalIgnoreCase))) { Reject(link, $"Someone called {name} is already playing"); return; }
        if (_nextId > 254) { Reject(link, "The session is full"); return; }

        byte id = (byte)_nextId++;
        uint sequence = _nextJoinSequence++;
        var welcome = Wire.Build(w =>
        {
            w.Write(id);
            w.Write(sequence);
            w.Write((byte)_all.Count);
            foreach (var g in _all)
            {
                w.Write(g.Id);
                w.Write(g.Gamertag);
                // "" means "the address you reached the host at"; other members as the host sees them.
                w.Write(g.IsLocal ? "" : _peers[g.Id].Udp.Address.ToString());
                w.Write((ushort)(g.IsLocal ? Node.Port : _peers[g.Id].Udp.Port));
                w.Write(g.JoinSequence);
                w.Write(g == _host);
            }
            w.Write(PrivateCode ?? "");   // every member knows it, so a new host keeps the session private
        });
        if (!link.Send(TcpKind.Welcome, welcome)) return;
        var gamer = new NetworkGamer(this, id, name, sequence);
        var peer = AddPeer(gamer, link, new IPEndPoint(link.Remote.Address, port));
        NetNode.Log($"{name} joined (id {id}) from {link.Remote.Address}");
        _gamerJoined?.Invoke(this, new GamerJoinedEventArgs(gamer));
        Listen(peer);
    }

    void AcceptPeer(Connection link, BinaryReader r)
    {
        ulong sessionId = r.ReadUInt64();
        byte id = r.ReadByte();
        string name = r.ReadString();
        int port = r.ReadUInt16();
        uint sequence = r.ReadUInt32();
        if (sessionId != SessionId || _ended) { Reject(link, "That session has ended"); return; }
        if (id == 0 || id == 255 || _peers.ContainsKey(id) || _local.Any(g => g.Id == id)) { Reject(link, "Already connected"); return; }
        if (!link.Send(TcpKind.PeerAck)) return;
        var gamer = new NetworkGamer(this, id, name, sequence);
        var peer = AddPeer(gamer, link, new IPEndPoint(link.Remote.Address, port));
        _nextId = Math.Max(_nextId, id + 1);
        _nextJoinSequence = Math.Max(_nextJoinSequence, sequence + 1);
        NetNode.Log($"{name} joined (id {id}), linked directly from {link.Remote.Address}");
        _gamerJoined?.Invoke(this, new GamerJoinedEventArgs(gamer));
        Listen(peer);
    }

    // ---- Leaving, host migration ---------------------------------------------------------------------------

    void Lost(NetworkGamer gamer)
    {
        if (IsDisposed || !_peers.Remove(gamer.Id, out var peer)) return;
        peer.Link.Close();
        _peerList = [.. _peers.Values];
        bool listed = _all.Remove(gamer);
        _remote.Remove(gamer);
        gamer.HasLeftSession = true;
        bool wasHost = gamer == _host;
        if (wasHost && AllowHostMigration)
        {
            // Everyone has the same member list, so everyone picks the same next host: the earliest to join.
            _host = _peers.Values.Select(p => p.Gamer).Concat(_local).OrderBy(g => g.JoinSequence).First();
            NetNode.Log($"{gamer.Gamertag} (host) left; {_host.Gamertag} is the new host");
        }
        else NetNode.Log($"{gamer.Gamertag} left");
        BuildAnswer();
        if (listed) GamerLeft?.Invoke(this, new GamerLeftEventArgs(gamer));
        if (!wasHost) return;
        if (_host != gamer) HostChanged?.Invoke(this, new HostChangedEventArgs(gamer, _host));
        else End(NetworkSessionEndReason.HostEndedSession);
    }

    void End(NetworkSessionEndReason reason)
    {
        if (_ended) return;
        _ended = true;
        SessionState = NetworkSessionState.Ended;
        _answer = null;
        SessionEnded?.Invoke(this, new NetworkSessionEndedEventArgs(reason));
    }

    void Heartbeat()
    {
        if (ApocZ.Net.NetDebug.Frozen) return;
        long now = Environment.TickCount64;
        foreach (var peer in _peerList)
        {
            if (now - peer.Link.LastHeard > 10_000) { NetNode.Log($"{peer.Gamer.Gamertag} timed out"); peer.Link.Close(); }
            else peer.Link.Send(TcpKind.Ping);
        }
    }

    // ---- Messages ----------------------------------------------------------------------------------------------

    /// <summary>Reliable messages go over the TCP link; unreliable ones over UDP (numbered, so InOrder can drop late
    /// ones). One send arrives as exactly one ReceiveData, never merged or split: the game's host reads only the
    /// first message of each.</summary>
    internal void Send(LocalNetworkGamer from, byte[] data, SendDataOptions options, NetworkGamer? to)
    {
        if (IsDisposed || ApocZ.Net.NetDebug.Frozen) return;
        _log?.Sent(data);
        // The host broadcasts a joiner's world download to everyone (the others skip it); send it to the joiner only.
        if (to == null && !Wire.Plain && IsHost && DownloadRecipient(data) is { } only) to = only;
        // Large messages are compressed once, losslessly, for every remote recipient.
        byte[]? packed = Wire.Plain || (to ?? (_remote.Count > 0 ? _remote[0] : null)) is null or LocalNetworkGamer ? null : Packing.TryPack(data);
        if (to != null) SendTo(from, data, options, to, packed);
        else foreach (var g in _all) SendTo(from, data, options, g, packed);
    }

    /// <summary>The joiner a unit is for, if the whole unit is a run of world-download messages that all name the
    /// same remote player: world items (105, 20 bytes each) or zombies (119, 18 bytes each), each starting with its
    /// type and the recipient's Id. Anything else (or a mix) returns null and goes to everyone, as the game sent it.</summary>
    NetworkGamer? DownloadRecipient(byte[] data)
    {
        if (data.Length < 2) return null;
        int size = data[0] switch { 105 => 20, 119 => 18, _ => 0 };
        if (size == 0 || data.Length % size != 0) return null;
        byte id = data[1];
        for (int at = 0; at < data.Length; at += size)
            if (data[at] != data[0] || data[at + 1] != id) return null;
        return _peers.TryGetValue(id, out var peer) ? peer.Gamer : null;
    }

    void SendTo(LocalNetworkGamer from, byte[] raw, SendDataOptions options, NetworkGamer to, byte[]? packed = null)
    {
        if (to is LocalNetworkGamer local) { _work.Enqueue(() => Deliver(local, raw, from)); return; }
        if (!_peers.TryGetValue(to.Id, out var peer)) return;
        var data = packed ?? raw;
        byte flags = (byte)((byte)options | (packed != null ? Packing.Flag : 0));
        if ((options & SendDataOptions.Reliable) != 0 || data.Length > Wire.MaxUdpPayload)
        {
            if (Wire.Plain) peer.Link.Send(TcpKind.Data, [from.Id, flags], data);
            else peer.TcpOut.Add(Connection.Frame(TcpKind.Data, [from.Id, flags], data));
            return;
        }
        if (!Wire.Plain && data.Length + 5 <= Wire.BatchLimit - 14)
        {
            peer.UdpOut.Add((flags, ++peer.SendSequence, data));
            return;
        }
        var datagram = new byte[17 + data.Length];
        BitConverter.TryWriteBytes(datagram, Wire.Magic);
        datagram[4] = (byte)UdpKind.Data;
        BitConverter.TryWriteBytes(datagram.AsSpan(5), SessionId);
        datagram[13] = from.Id;
        datagram[14] = flags;
        BitConverter.TryWriteBytes(datagram.AsSpan(15), ++peer.SendSequence);
        data.CopyTo(datagram, 17);
        Node.SendUdp(datagram, peer.Udp);
    }

    /// <summary>Sends what this Update queued: per machine, the TCP frames in one write and the unreliable units in as
    /// few datagrams as fit (each unit still arrives as its own ReceiveData).</summary>
    void Flush()
    {
        foreach (var peer in _peerList)
        {
            if (peer.TcpOut.Count > 0) { peer.Link.SendFrames(peer.TcpOut); peer.TcpOut.Clear(); }
            if (peer.UdpOut.Count == 0) continue;
            var batch = new MemoryStream(Wire.BatchLimit);
            void Start()
            {
                batch.SetLength(0);
                batch.Write(BitConverter.GetBytes(Wire.Magic));
                batch.WriteByte((byte)UdpKind.Batch);
                batch.Write(BitConverter.GetBytes(SessionId));
                batch.WriteByte(_local[0].Id);
            }
            void Send() { if (batch.Length > 14) Node.SendUdp(batch.ToArray(), peer.Udp); }
            Start();
            foreach (var (options, sequence, data) in peer.UdpOut)
            {
                if (batch.Length + 5 + data.Length > Wire.BatchLimit) { Send(); Start(); }
                batch.WriteByte(options);
                batch.Write(BitConverter.GetBytes(sequence));
                batch.Write(BitConverter.GetBytes((ushort)data.Length));
                batch.Write(data);
            }
            Send();
            peer.UdpOut.Clear();
        }
    }

    /// <summary>A batch datagram (UDP thread): each unit is queued as if it had come alone.</summary>
    internal void OnBatch(ReadOnlySpan<byte> body)
    {
        if (body.Length < 9 || BitConverter.ToUInt64(body) != SessionId) return;
        byte sender = body[8];
        int at = 9;
        while (at + 5 <= body.Length)
        {
            var options = (SendDataOptions)body[at];
            ushort sequence = BitConverter.ToUInt16(body[(at + 1)..]);
            int length = BitConverter.ToUInt16(body[(at + 3)..]);
            at += 5;
            if (at + length > body.Length) return;
            var data = body.Slice(at, length).ToArray();
            at += length;
            _work.Enqueue(() => DeliverDatagram(sender, options, sequence, data));
        }
    }

    void OnFrame(Peer peer, Frame frame)
    {
        if (!_peers.ContainsKey(peer.Gamer.Id)) return;
        switch (frame.Kind)
        {
            case TcpKind.Data when frame.Body.Length >= 2:
                if (Unpacked(frame.Body[1], frame.Body[2..]) is { } message) DeliverToLocal(message, peer.Gamer);
                break;
            case TcpKind.Leave:
                Lost(peer.Gamer);
                break;
            case TcpKind.Chat:
                ApocZ.Net.Chat.Raise(peer.Gamer.Gamertag, Wire.Reader(frame.Body).ReadString());
                break;
        }
    }

    /// <summary>A game datagram (UDP thread).</summary>
    // ---- Voice (ApocZ.Net.Voice): straight to and from the network threads, outside the game's messages ----

    ushort _voiceSequence;

    internal byte LocalId => _local.Count > 0 ? _local[0].Id : (byte)0;

    internal string? PeerName(byte id) => _peerList.FirstOrDefault(p => p.Gamer.Id == id)?.Gamer.Gamertag;

    internal void SendVoice(byte[] frame)
    {
        var peers = _peerList;
        if (IsDisposed || _ended || peers.Length == 0 || _local.Count == 0) return;
        byte me = LocalId;
        ushort sequence = _voiceSequence++;
        var datagram = Wire.Build(w =>
        {
            w.Write(Wire.Magic);
            w.Write((byte)UdpKind.Voice);
            w.Write(SessionId);
            w.Write(me);
            w.Write(sequence);
            w.Write(frame);
        });
        foreach (var peer in peers) Node.SendUdp(datagram, peer.Udp);
    }

    internal void OnVoice(ReadOnlySpan<byte> body)
    {
        if (body.Length < 12 || BitConverter.ToUInt64(body) != SessionId) return;
        byte sender = body[8];
        if (!_peerList.Any(p => p.Gamer.Id == sender)) return;
        ApocZ.Net.Voice.Received(sender, BitConverter.ToUInt16(body[9..]), body[11..].ToArray());
    }

    internal void OnDatagram(ReadOnlySpan<byte> body, IPEndPoint from)
    {
        if (body.Length < 12 || BitConverter.ToUInt64(body) != SessionId) return;
        byte sender = body[8];
        var options = (SendDataOptions)body[9];
        ushort sequence = BitConverter.ToUInt16(body[10..]);
        var data = body[12..].ToArray();
        _work.Enqueue(() => DeliverDatagram(sender, options, sequence, data));
    }

    void DeliverDatagram(byte sender, SendDataOptions options, ushort sequence, byte[] data)
    {
        if (!_peers.TryGetValue(sender, out var peer)) return;
        if ((options & SendDataOptions.InOrder) != 0)
        {
            if (peer.HasReceived && (short)(sequence - peer.ReceiveSequence) <= 0) return;   // late: drop
            peer.ReceiveSequence = sequence;
            peer.HasReceived = true;
        }
        if (Unpacked((byte)options, data) is { } message) DeliverToLocal(message, peer.Gamer);
    }

    /// <summary>The message as it was sent: decompressed if it was packed (null if it can't be).</summary>
    static byte[]? Unpacked(byte flags, byte[] data)
    {
        if ((flags & Packing.Flag) == 0) return data;
        try { return Packing.Unpack(data); }
        catch (Exception e) { NetNode.Log("dropped a damaged compressed message: " + e.Message); return null; }
    }

    void DeliverToLocal(byte[] data, NetworkGamer sender)
    {
        foreach (var local in _local) Deliver(local, data, sender);
    }

    void Deliver(LocalNetworkGamer to, byte[] data, NetworkGamer sender)
    {
        if (IsDisposed) return;
        _log?.Received(data);
        to.Inbox.Enqueue((data, sender));
    }

    /// <summary>A chat line to everyone (any thread). It's shown here too, on the next Update.</summary>
    internal void SendChat(string text)
    {
        if (IsDisposed || _local.Count == 0) return;
        var body = Wire.Build(w => w.Write(text));
        foreach (var peer in _peerList) peer.Link.Send(TcpKind.Chat, body);
        string name = _local[0].Gamertag;
        _work.Enqueue(() => ApocZ.Net.Chat.Raise(name, text));
    }

    // ---- Discovery answers -----------------------------------------------------------------------------------

    /// <summary>Prepares the answer to discovery queries (update thread) so the UDP thread only stamps the time.</summary>
    void BuildAnswer()
    {
        if (_host is null || !IsHost || _ended || IsDisposed || (SessionState == NetworkSessionState.Playing && !AllowJoinInProgress)) { _answer = null; return; }
        _answer = Wire.Build(w =>
        {
            w.Write(Wire.Magic);
            w.Write((byte)UdpKind.Answer);
            w.Write(0L);   // echoed query time, filled in per answer
            w.Write(SessionId);
            w.Write((byte)_all.Count);
            w.Write((byte)Math.Max(0, MaxGamers - _all.Count));
            w.Write((ushort)Node.Port);
            foreach (var v in _properties) { w.Write(v.HasValue); w.Write(v ?? 0); }
            w.Write(_host.Gamertag);
        });
    }

    /// <summary>The answer to a discovery query (UDP thread), or null when not accepting players.</summary>
    internal byte[]? Answer(long queryTime, IReadOnlyList<string> codes)
    {
        if (_answer is not { } template) return null;
        if (PrivateCode != null && !codes.Contains(PrivateCode)) return null;   // private: only for those with the code
        var answer = (byte[])template.Clone();
        BitConverter.TryWriteBytes(answer.AsSpan(5), queryTime);
        return answer;
    }
}
