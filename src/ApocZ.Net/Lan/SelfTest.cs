using ApocZ.Net.Lan;
using Microsoft.Xna.Framework.Net;

namespace ApocZ.Net;

/// <summary>
/// `ApocZ-Native dev-net-selftest`: three sessions in one process, each on its own port, talking over loopback exactly
/// as three copies of the game would. Checks discovery, joining, the mesh, Ids, event order, message delivery and
/// leaving, including the host leaving. Returns the number of failed checks.
/// </summary>
public static class SelfTest
{
    sealed class Probe
    {
        public required NetworkSession Session;
        public readonly List<string> Events = [];
        public readonly List<(byte[] Data, string Sender)> Received = [];

        public void Hook()
        {
            Session.GamerJoined += (_, e) => Events.Add("joined " + e.Gamer.Gamertag);
            Session.GamerLeft += (_, e) => Events.Add("left " + e.Gamer.Gamertag);
            Session.HostChanged += (_, e) => Events.Add($"host {e.OldHost.Gamertag}->{e.NewHost.Gamertag}");
            Session.SessionEnded += (_, e) => Events.Add("ended " + e.EndReason);
        }

        public void Pump()
        {
            Session.Update();
            var local = Session.LocalGamers.Count > 0 ? Session.LocalGamers[0] : null;
            var reader = new PacketReader();
            while (local is { IsDataAvailable: true })
            {
                local.ReceiveData(reader, out var sender);
                Received.Add((reader.ReadBytes(reader.Length), sender?.Gamertag ?? "?"));
            }
        }
    }

    public static int Run(Action<string> log)
    {
        int failures = 0;
        void Check(bool ok, string what)
        {
            log((ok ? "  ok    " : "  FAIL  ") + what);
            if (!ok) failures++;
        }

        void PumpFor(int ms, params Probe[] probes)
        {
            long end = Environment.TickCount64 + ms;
            while (Environment.TickCount64 < end)
            {
                foreach (var p in probes) if (!p.Session.IsDisposed) p.Pump();
                Thread.Sleep(5);
            }
        }

        // Only this test's own sessions: a copy of the game may be hosting on this machine too.
        List<FoundSession> Find(Lan.NetNode node, NetworkSessionProperties search) =>
            node.Find(search).Where(f => f.HostName is "Alice" or "Bob" or "Carol" or "Dora" or "Erin" or "Frank").ToList();

        List<FoundSession> FindUntil(Lan.NetNode node, NetworkSessionProperties search, Func<List<FoundSession>, bool> done, params Probe[] pump)
        {
            var found = Find(node, search);
            for (int i = 0; i < 40 && !done(found); i++) { PumpFor(50, pump); found = Find(node, search); }
            return found;
        }

        Probe Join(Lan.NetNode node, string name, FoundSession found, params Probe[] pump)
        {
            var op = new Lan.JoinOperation(node, name, found, null, null);
            long end = Environment.TickCount64 + 8000;
            while (!op.IsCompleted && Environment.TickCount64 < end) PumpFor(10, pump);
            var probe = new Probe { Session = op.Finish() };
            probe.Hook();
            return probe;
        }

        var search = new NetworkSessionProperties { [0] = 2672, [1] = 1, [2] = 1 };
        var nodeA = new Lan.NetNode(0);
        var nodeB = new Lan.NetNode(0);
        var nodeC = new Lan.NetNode(0);
        log($"nodes on ports {nodeA.Port}, {nodeB.Port}, {nodeC.Port}");

        log("Alice hosts");
        var alice = new Probe { Session = NetworkSession.StartHosting(nodeA, "Alice", 15, search) };
        alice.Hook();
        alice.Session.AllowHostMigration = true;
        alice.Session.AllowJoinInProgress = true;
        alice.Session.StartGame();
        PumpFor(50, alice);
        Check(alice.Events.SequenceEqual(["joined Alice"]), "host gets its own GamerJoined on the first Update");
        Check(alice.Session.IsHost && alice.Session.LocalGamers[0].Id == 1, "host is Id 1");

        log("Bob looks for sessions");
        var found = FindUntil(nodeB, search, f => f.Count > 0, alice);
        Check(found.Count == 1 && found[0].HostName == "Alice" && found[0].GamerCount == 1 && found[0].OpenSlots == 14,
            $"Bob finds Alice's session (1/15): {string.Join(", ", found.Select(f => $"{f.HostName} {f.GamerCount}+{f.OpenSlots} {f.RoundTrip.TotalMilliseconds:0}ms"))}");
        Check(Find(nodeB, new NetworkSessionProperties { [0] = 1234 }).Count == 0, "a different build number finds nothing");
        Check(Find(nodeA, search).Count == 0, "a host doesn't list its own session");

        log("Bob joins");
        var bob = Join(nodeB, "Bob", found[0], alice);
        Check(bob.Session.AllGamers.Count == 1 && bob.Session.LocalGamers[0].Id == 2,
            "before the first Update, the joiner's AllGamers holds only itself (with its Id)");
        PumpFor(200, alice, bob);
        Check(alice.Events.SequenceEqual(["joined Alice", "joined Bob"]), "host: GamerJoined Bob");
        Check(bob.Events.SequenceEqual(["joined Alice", "joined Bob"]), "joiner: GamerJoined for the host, then itself: " + string.Join(", ", bob.Events));
        Check(bob.Session.LocalGamers[0].Id == 2 && bob.Session.Host.Gamertag == "Alice" && !bob.Session.IsHost, "joiner is Id 2, host is Alice");
        Check(bob.Session.AllGamers.Select(g => g.Gamertag).SequenceEqual(["Alice", "Bob"]), "AllGamers: host first, then join order");
        Check(bob.Session.FindGamerById(1)?.Gamertag == "Alice" && bob.Session.FindGamerById(0) == null, "FindGamerById (0 is nobody)");

        log("Messages");
        var writer = new PacketWriter();
        writer.Write((byte)135); writer.Write(1); writer.Write(new Microsoft.Xna.Framework.Vector3(1, 2, 3));
        int length = writer.Length;
        bob.Session.LocalGamers[0].SendData(writer, SendDataOptions.ReliableInOrder);
        Check(writer.Length == 0, "SendData empties the writer");
        PumpFor(150, alice, bob);
        Check(alice.Received.Count == 1 && alice.Received[0].Sender == "Bob" && alice.Received[0].Data.Length == length && alice.Received[0].Data[0] == 135,
            "reliable broadcast arrives once, intact, from Bob");
        Check(bob.Received.Count == 1 && bob.Received[0].Sender == "Bob", "the sender gets its own broadcast back (loopback)");

        alice.Received.Clear(); bob.Received.Clear();
        for (int i = 0; i < 5; i++) { writer.Write((byte)100); writer.Write(i); alice.Session.LocalGamers[0].SendData(writer, SendDataOptions.InOrder, bob.Session.FindGamerById(2)!); }
        writer.Write((byte)101); writer.Write(new byte[70_000]);
        alice.Session.LocalGamers[0].SendData(writer, SendDataOptions.None, bob.Session.FindGamerById(2)!);
        PumpFor(150, alice, bob);
        Check(bob.Received.Count(m => m.Data[0] == 100) == 5 && bob.Received.All(m => m.Sender == "Alice"), "unreliable in-order sends arrive one per send, from Alice");
        Check(bob.Received.Any(m => m.Data[0] == 101 && m.Data.Length == 70_001), "an oversized unreliable send still arrives whole");
        Check(alice.Received.Count == 0, "a send to one gamer doesn't loop back");

        // Large messages travel compressed and must arrive byte for byte: a zombie-download-like run (18-byte records,
        // unreliable) and a varied reliable message.
        bob.Received.Clear();
        var rng = new Random(4);
        var zombies = new byte[33 * 18];
        for (int r = 0; r < 33; r++)
        {
            zombies[r * 18] = 119; zombies[r * 18 + 1] = 2; zombies[r * 18 + 2] = 1; zombies[r * 18 + 3] = 0;
            BitConverter.TryWriteBytes(zombies.AsSpan(r * 18 + 4), (ushort)(100 + r));
            for (int c = 0; c < 3; c++) BitConverter.TryWriteBytes(zombies.AsSpan(r * 18 + 6 + c * 4), 30000f + rng.NextSingle() * 20000f);
        }
        var text = System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("compressible text ", 200)));
        writer.Write(zombies); alice.Session.LocalGamers[0].SendData(writer, SendDataOptions.InOrder, bob.Session.FindGamerById(2)!);
        writer.Write(text); alice.Session.LocalGamers[0].SendData(writer, SendDataOptions.ReliableInOrder, bob.Session.FindGamerById(2)!);
        PumpFor(150, alice, bob);
        Check(bob.Received.Count == 2 && bob.Received[0].Data.SequenceEqual(zombies) && bob.Received[1].Data.SequenceEqual(text),
            "compressed messages arrive byte for byte");
        Check(Lan.Packing.TryPack(zombies) is { } pz && pz.Length < zombies.Length * 0.85 && Lan.Packing.TryPack(text) is { } pt && pt.Length < text.Length / 4,
            $"compression pays: zombies {zombies.Length} -> {Lan.Packing.TryPack(zombies)?.Length}, text {text.Length} -> {Lan.Packing.TryPack(text)?.Length}");

        log("Carol joins; the mesh links her to Bob too");
        found = FindUntil(nodeC, search, f => f.Count == 1 && f[0].GamerCount == 2, alice, bob);
        Check(found.Count == 1 && found[0].GamerCount == 2, "Carol sees Alice's session with 2 players");
        var carol = Join(nodeC, "Carol", found[0], alice, bob);
        PumpFor(200, alice, bob, carol);
        Check(bob.Events.Contains("joined Carol") && alice.Events.Contains("joined Carol"), "both existing players get GamerJoined Carol");
        Check(carol.Session.AllGamers.Select(g => $"{g.Gamertag}{g.Id}").SequenceEqual(["Alice1", "Bob2", "Carol3"]), "Carol sees Alice1 Bob2 Carol3");
        carol.Received.Clear(); bob.Received.Clear();
        writer.Write((byte)151);
        carol.Session.LocalGamers[0].SendData(writer, SendDataOptions.ReliableInOrder, carol.Session.FindGamerById(2)!);
        writer.Write((byte)100);
        carol.Session.LocalGamers[0].SendData(writer, SendDataOptions.InOrder, carol.Session.FindGamerById(2)!);
        PumpFor(150, alice, bob, carol);
        Check(bob.Received.Count == 2 && bob.Received.All(m => m.Sender == "Carol"), "Carol reaches Bob directly, reliably and not");

        log("Chat");
        var lines = new List<string>();
        void OnChat(string who, string text) => lines.Add($"{who}: {text}");
        Chat.Received += OnChat;
        Check(Chat.Send(bob.Session, "  hello there  "), "Chat.Send in a session");
        PumpFor(150, alice, bob, carol);
        Chat.Received -= OnChat;
        // The three sessions share this process, so one line is raised three times: Alice's, Carol's and Bob's own echo.
        Check(lines.Count == 3 && lines.All(l => l == "Bob: hello there"), "everyone (and the sender) gets the trimmed line: " + string.Join(" | ", lines));

        log("Bob leaves");
        bob.Session.Dispose();
        PumpFor(200, alice, carol);
        Check(alice.Events.Last() == "left Bob" && carol.Events.Last() == "left Bob", "the others get GamerLeft Bob");
        Check(alice.Session.AllGamers.Count == 2 && carol.Session.FindGamerById(2) == null, "Bob is gone from both sessions");

        log("Alice (the host) leaves; Carol takes over");
        alice.Session.Dispose();
        PumpFor(200, carol);
        Check(carol.Events.TakeLast(2).SequenceEqual(["left Alice", "host Alice->Carol"]), "Carol: GamerLeft Alice, then HostChanged: " + string.Join(", ", carol.Events.TakeLast(2)));
        Check(carol.Session.IsHost && carol.Session.Host == carol.Session.LocalGamers[0], "Carol is the host, as her LocalNetworkGamer");
        found = FindUntil(nodeB, search, f => f.Any(s => s.HostName == "Carol"), carol);
        Check(found.Any(s => s.HostName == "Carol" && s.GamerCount == 1), "Carol's session is listed with Carol as host");
        carol.Session.Dispose();

        log("A session outside the LAN scan, found by its address");
        var nodeD = new Lan.NetNode(31440);   // not one of the ports the LAN scan asks
        var dora = new Probe { Session = NetworkSession.StartHosting(nodeD, "Dora", 15, search) };
        dora.Hook();
        dora.Session.AllowJoinInProgress = true;
        PumpFor(50, dora);
        Check(Find(nodeB, search).All(f => f.HostName != "Dora"), "not found without its address");
        Check(!Direct.Add("not an address!") && !Direct.Add("10.0.0.1:99999") && Direct.TryParse("example.org:31416", out _, out _), "addresses are checked");
        Direct.Set(["127.0.0.1:31440"]);
        found = FindUntil(nodeB, search, f => f.Any(s => s.HostName == "Dora"), dora);
        Check(found.Any(s => s.HostName == "Dora" && s.EndPoint.Port == 31440), "found once its address is known");
        Direct.Set([]);
        dora.Session.Dispose();

        log("A private session: hidden without its code, joined with it, still private after the host leaves");
        Privacy.Clear();
        Privacy.CreateNextPrivate = true;
        var erin = new Probe { Session = NetworkSession.StartHosting(nodeA, "Erin", 15, search) };
        erin.Hook();
        erin.Session.AllowHostMigration = true;
        erin.Session.AllowJoinInProgress = true;
        PumpFor(50, erin);
        string? code = erin.Session.PrivateCode;
        Check(code != null && Privacy.Normalize(Privacy.Format(code)) == code && !Privacy.CreateNextPrivate, "a private session gets a code");
        PumpFor(1600, erin);   // a discovery round or two
        Check(Find(nodeB, search).All(f => f.HostName != "Erin"), "not listed without its code");
        var guess = new FoundSession { SessionId = erin.Session.SessionId, EndPoint = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, nodeA.Port), HostName = "Erin" };
        string refused = "";
        try { Join(nodeB, "Frank", guess, erin); } catch (NetworkSessionJoinException e) { refused = e.Message; }
        Check(refused == "That session is private", "a join without the code is turned away");
        Check(Privacy.Add(Privacy.Format(code!).ToLowerInvariant()) && !Privacy.Add("not a code"), "codes are checked, in any case");
        found = FindUntil(nodeB, search, f => f.Any(s => s.HostName == "Erin"), erin);
        Check(found.Any(s => s.HostName == "Erin"), "listed with its code");
        var frank = Join(nodeB, "Frank", found.First(s => s.HostName == "Erin"), erin);
        var gina = Join(nodeC, "Gina", found.First(s => s.HostName == "Erin"), erin, frank);
        PumpFor(300, erin, frank, gina);
        Check(frank.Session.PrivateCode == code && gina.Session.PrivateCode == code, "members learn the code");
        erin.Session.Dispose();
        PumpFor(800, frank, gina);
        Check(frank.Session.IsHost && frank.Session.PrivateCode == code, "the new host keeps it private");
        Privacy.Clear();
        PumpFor(1600, frank, gina);
        var nodeE = new Lan.NetNode(0);
        Check(FindUntil(nodeE, search, f => f.Any(s => s.HostName == "Frank"), frank, gina).All(f => f.HostName != "Frank"), "after the host change: still hidden without the code");
        Privacy.Add(code!);
        Check(FindUntil(nodeE, search, f => f.Any(s => s.HostName == "Frank"), frank, gina).Any(f => f.HostName == "Frank"), "and listed with it");
        Privacy.Clear();
        frank.Session.Dispose();
        gina.Session.Dispose();

        log(failures == 0 ? "all checks passed" : $"{failures} check(s) failed");
        return failures;
    }
}
