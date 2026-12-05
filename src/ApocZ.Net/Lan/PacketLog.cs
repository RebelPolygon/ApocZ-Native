namespace ApocZ.Net.Lan;

/// <summary>APOCZ_NET_LOG=1: every 5 seconds, how many game messages of each kind (their first byte, the game's packet
/// id) were sent and received.</summary>
sealed class PacketLog
{
    readonly int[] _sent = new int[256], _received = new int[256];
    long _next = Environment.TickCount64 + 5000;

    public static PacketLog? FromEnvironment() => Environment.GetEnvironmentVariable("APOCZ_NET_LOG") == "1" ? new PacketLog() : null;

    public void Sent(byte[] data) { if (data.Length > 0) Interlocked.Increment(ref _sent[data[0]]); }
    public void Received(byte[] data) { if (data.Length > 0) Interlocked.Increment(ref _received[data[0]]); }

    public void Tick()
    {
        if (Environment.TickCount64 < _next) return;
        _next = Environment.TickCount64 + 5000;
        NetNode.Log($"5 s: sent {Summary(_sent)} | received {Summary(_received)}");
        long uo = Interlocked.Exchange(ref Wire.UdpBytesOut, 0), up = Interlocked.Exchange(ref Wire.UdpPacketsOut, 0),
             ui = Interlocked.Exchange(ref Wire.UdpBytesIn, 0), uq = Interlocked.Exchange(ref Wire.UdpPacketsIn, 0),
             to = Interlocked.Exchange(ref Wire.TcpBytesOut, 0), tw = Interlocked.Exchange(ref Wire.TcpWritesOut, 0),
             ti = Interlocked.Exchange(ref Wire.TcpBytesIn, 0);
        if (Packing.Rounded > 0)
            NetNode.Log($"rounded {Packing.Rounded} zombie positions so far: average shift {Packing.RoundedShiftSum / Packing.Rounded:0.000} units, largest {Packing.RoundedMaxShift:0.000}");
        NetNode.Log($"5 s wire{(Wire.Plain ? " (plain)" : "")}: out UDP {uo / 1024.0:0.0} KB in {up} datagrams, TCP {to / 1024.0:0.0} KB in {tw} writes | in UDP {ui / 1024.0:0.0} KB in {uq}, TCP {ti / 1024.0:0.0} KB");
    }

    static string Summary(int[] counts)
    {
        var parts = new List<string>();
        for (int id = 0; id < 256; id++)
            if (Interlocked.Exchange(ref counts[id], 0) is int n and > 0) parts.Add($"{id}x{n}");
        return parts.Count == 0 ? "nothing" : string.Join(" ", parts);
    }
}
