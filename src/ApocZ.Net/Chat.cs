namespace ApocZ.Net;

/// <summary>
/// Text chat between the players of a session: not part of XNA or the original game, so it travels on ApocZ.Net's own
/// channel (reliably, to every other player directly) and never reaches the game's packet handling.
/// </summary>
public static class Chat
{
    public const int MaxLength = 120;

    /// <summary>A line from a player (this machine's own lines too), raised during NetworkSession.Update on the game's
    /// update thread: (sender's name, text).</summary>
    public static event Action<string, string>? Received;

    /// <summary>True while this machine is in a session.</summary>
    public static bool Available => Lan.NetNode.Existing?.Session is { IsDisposed: false };

    /// <summary>Sends a line to every player in the session. Returns false when not in one.</summary>
    public static bool Send(string text) =>
        Lan.NetNode.Existing?.Session is { IsDisposed: false } session && Send(session, text);

    internal static bool Send(Microsoft.Xna.Framework.Net.NetworkSession session, string text)
    {
        text = text.Trim();
        if (text.Length == 0 || session.IsDisposed) return false;
        if (text.Length > MaxLength) text = text[..MaxLength];
        session.SendChat(text);
        return true;
    }

    internal static void Raise(string sender, string text)
    {
        if (text.Length > MaxLength) text = text[..MaxLength];
        Received?.Invoke(sender, text);
    }
}
