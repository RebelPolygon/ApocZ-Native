using System.Collections.Concurrent;

namespace ApocZ.Net;

/// <summary>
/// Voice for vicinity chat (ApocZ.Compat.VoiceChat): encoded frames sent unreliably (UDP) to every other player in the
/// session, outside the game's own messages. Callable from any thread; received frames queue here until the audio code
/// takes them.
/// </summary>
public static class Voice
{
    public readonly record struct Frame(byte Sender, ushort Sequence, byte[] Data);
    static readonly ConcurrentQueue<Frame> Incoming = new();

    /// <summary>Sends one frame to every other player (no-op outside a session).</summary>
    public static void Send(byte[] frame)
    {
        if (NetDebug.Frozen) return;
        Lan.NetNode.Existing?.Session?.SendVoice(frame);
    }

    public static bool TryReceive(out Frame frame) => Incoming.TryDequeue(out frame);

    /// <summary>The name of the player with this Id in the current session, or null.</summary>
    public static string? NameOf(byte id) => Lan.NetNode.Existing?.Session?.PeerName(id);

    /// <summary>This machine's Id in the current session (0 outside one).</summary>
    public static byte LocalId => Lan.NetNode.Existing?.Session?.LocalId ?? 0;

    internal static void Received(byte sender, ushort sequence, byte[] data)
    {
        if (NetDebug.Frozen) return;
        if (Incoming.Count < 1024) Incoming.Enqueue(new Frame(sender, sequence, data));
    }
}
