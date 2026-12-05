namespace ApocZ.Net;

/// <summary>Developer aids for testing the network layer.</summary>
public static class NetDebug
{
    /// <summary>Simulates this machine lagging out: while set, it sends nothing (no game messages, no heartbeats),
    /// so the others hear nothing from it and drop it after the 10 s timeout. The game itself keeps running.</summary>
    public static volatile bool Frozen;
}
