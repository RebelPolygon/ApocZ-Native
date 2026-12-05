namespace ApocZ.Net;

/// <summary>
/// Private sessions (the v1.3 promise: "other survivors join only by the host's invitation; if the host leaves, the
/// session stays private"). A private session has a short code, like ZK4-91P, that the host shares. It answers only
/// discovery queries that carry its code, so it is missing from everyone else's Multiplayer list, and it turns away
/// joins without it. Every member learns the code when joining, so whoever becomes host next keeps it private.
///
/// Players enter a code where they add an address; the codes they know go out with every query and join request.
/// </summary>
public static class Privacy
{
    const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";   // no 0/O, 1/I/L
    static readonly object Lock = new();
    static List<string> _codes = [];

    /// <summary>Set before the game creates a session (Multiplayer → Create Private Session); used once.</summary>
    public static volatile bool CreateNextPrivate;

    /// <summary>The current session's code, formatted ("ZK4-91P"), or null when it isn't private.</summary>
    public static string? CurrentCode => Lan.NetNode.Existing?.Session is { IsDisposed: false, PrivateCode: { } code } ? Format(code) : null;

    /// <summary>True when this machine hosts the current session.</summary>
    public static bool IsHost => Lan.NetNode.Existing?.Session is { IsDisposed: false, IsHost: true };

    /// <summary>The codes this player has entered (normalized), sent with queries and join requests.</summary>
    public static IReadOnlyList<string> Codes { get { lock (Lock) return [.. _codes]; } }

    /// <summary>Developer aid (APOCZ_PRIVATE): the code the next private session gets, instead of a random one.</summary>
    public static string? TestCode;

    internal static string NewCode() => Normalize(TestCode ?? "") is { } test ? test : string.Create(6, 0, (span, _) => { for (int i = 0; i < span.Length; i++) span[i] = Alphabet[Random.Shared.Next(Alphabet.Length)]; });

    public static string Format(string code) => code.Length == 6 ? $"{code[..3]}-{code[3..]}" : code;

    /// <summary>"zk4-91p", "ZK491P" or " ZK4 91P " → "ZK491P"; null if it isn't a code.</summary>
    public static string? Normalize(string text)
    {
        var code = new string(text.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray()).ToUpperInvariant();
        return code.Length == 6 && code.All(c => Alphabet.Contains(c)) ? code : null;
    }

    /// <summary>Adds a code (if it is one) and looks for its session at once; false if it isn't a code.</summary>
    public static bool Add(string text)
    {
        if (Normalize(text) is not { } code) return false;
        lock (Lock) if (!_codes.Contains(code)) _codes = [.. _codes, code];
        Direct.QueryNow();
        return true;
    }

    /// <summary>Forgets the entered codes (the self-test).</summary>
    internal static void Clear() { lock (Lock) _codes = []; }

    internal static void Write(BinaryWriter w, IReadOnlyList<string> codes)
    {
        w.Write((byte)Math.Min(codes.Count, 16));
        foreach (var c in codes.Take(16)) w.Write(c);
    }

    /// <summary>Codes at the end of a message; none if the message ends first (an older copy of the game).</summary>
    internal static List<string> Read(BinaryReader r)
    {
        var codes = new List<string>();
        if (r.BaseStream.Position >= r.BaseStream.Length) return codes;
        int n = r.ReadByte();
        for (int i = 0; i < n; i++) codes.Add(r.ReadString());
        return codes;
    }
}
