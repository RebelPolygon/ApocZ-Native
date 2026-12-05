using System.Collections.ObjectModel;
using ApocZ.Net.Lan;

// The plain data types of XNA's networking API that the game uses (docs/networking.md).
namespace Microsoft.Xna.Framework.Net;

public enum NetworkSessionType { Local, SystemLink, PlayerMatch, Ranked }

public enum NetworkSessionState { Lobby, Playing, Ended }

public enum NetworkSessionEndReason { ClientSignedOut, HostEndedSession, RemovedByHost, Disconnected }

[Flags]
public enum SendDataOptions { None = 0, Reliable = 1, InOrder = 2, ReliableInOrder = 3, Chat = 4 }

/// <summary>Eight optional integers describing a session; a search matches sessions whose slots equal every slot the
/// search sets. ApocZ puts its build number and two flags here, so only identical builds see each other.</summary>
public sealed class NetworkSessionProperties
{
    internal const int Slots = 8;
    readonly int?[] _values = new int?[Slots];

    public int? this[int index]
    {
        get => _values[index];
        set => _values[index] = value;
    }

    public int Count => Slots;

    internal int?[] ToArray() => (int?[])_values.Clone();

    internal static NetworkSessionProperties From(int?[] values)
    {
        var p = new NetworkSessionProperties();
        for (int i = 0; i < Slots && i < values.Length; i++) p._values[i] = values[i];
        return p;
    }

    /// <summary>True if every slot set in this search equals the session's slot.</summary>
    internal bool Matches(int?[] session)
    {
        for (int i = 0; i < Slots; i++)
            if (_values[i] is int v && (i >= session.Length || session[i] != v)) return false;
        return true;
    }
}

/// <summary>Builds one message. Sending copies the bytes and empties the writer (the game checks Length == 0).</summary>
public class PacketWriter : BinaryWriter
{
    public PacketWriter() : this(0) { }
    public PacketWriter(int capacity) : base(new MemoryStream(capacity)) { }

    MemoryStream Stream => (MemoryStream)OutStream;
    public int Length => (int)Stream.Length;
    public int Position { get => (int)Stream.Position; set => Stream.Position = value; }

    public void Write(Vector2 v) { Write(v.X); Write(v.Y); }
    public void Write(Vector3 v) { Write(v.X); Write(v.Y); Write(v.Z); }
    public void Write(Vector4 v) { Write(v.X); Write(v.Y); Write(v.Z); Write(v.W); }
    public void Write(Quaternion q) { Write(q.X); Write(q.Y); Write(q.Z); Write(q.W); }
    public void Write(Color c) => Write(c.PackedValue);
    public void Write(Matrix m)
    {
        Write(m.M11); Write(m.M12); Write(m.M13); Write(m.M14);
        Write(m.M21); Write(m.M22); Write(m.M23); Write(m.M24);
        Write(m.M31); Write(m.M32); Write(m.M33); Write(m.M34);
        Write(m.M41); Write(m.M42); Write(m.M43); Write(m.M44);
    }

    /// <summary>The message's bytes; the writer is empty afterwards.</summary>
    internal byte[] Take()
    {
        Flush();
        var bytes = Stream.ToArray();
        Stream.SetLength(0);
        return bytes;
    }
}

/// <summary>Reads one received message: each ReceiveData replaces its contents with exactly that message.</summary>
public class PacketReader : BinaryReader
{
    public PacketReader() : this(0) { }
    public PacketReader(int capacity) : base(new MemoryStream(capacity)) { }

    MemoryStream Stream => (MemoryStream)BaseStream;
    public int Length => (int)Stream.Length;
    public int Position { get => (int)Stream.Position; set => Stream.Position = value; }

    public Vector2 ReadVector2() => new(ReadSingle(), ReadSingle());
    public Vector3 ReadVector3() => new(ReadSingle(), ReadSingle(), ReadSingle());
    public Vector4 ReadVector4() => new(ReadSingle(), ReadSingle(), ReadSingle(), ReadSingle());
    public Quaternion ReadQuaternion() => new(ReadSingle(), ReadSingle(), ReadSingle(), ReadSingle());
    public Color ReadColor() => new() { PackedValue = ReadUInt32() };
    public Matrix ReadMatrix() => new(
        ReadSingle(), ReadSingle(), ReadSingle(), ReadSingle(), ReadSingle(), ReadSingle(), ReadSingle(), ReadSingle(),
        ReadSingle(), ReadSingle(), ReadSingle(), ReadSingle(), ReadSingle(), ReadSingle(), ReadSingle(), ReadSingle());

    internal void Load(byte[] data)
    {
        Stream.SetLength(0);
        Stream.Write(data, 0, data.Length);
        Stream.Position = 0;
    }
}

public sealed class QualityOfService
{
    readonly FoundSession _found;
    internal QualityOfService(FoundSession found) => _found = found;

    public bool IsAvailable => true;
    public TimeSpan AverageRoundtripTime => _found.RoundTrip;
    public TimeSpan MinimumRoundtripTime => _found.RoundTrip;
    public int BytesPerSecondUpstream => 0;
    public int BytesPerSecondDownstream => 0;
}

/// <summary>A session found on the LAN. Its counts and ping keep updating while the game shows the list.</summary>
public sealed class AvailableNetworkSession
{
    internal readonly FoundSession Found;
    internal AvailableNetworkSession(FoundSession found) { Found = found; QualityOfService = new QualityOfService(found); }

    public string HostGamertag => Found.HostName;
    public int CurrentGamerCount => Found.GamerCount;
    public int OpenPublicGamerSlots => Found.OpenSlots;
    public int OpenPrivateGamerSlots => 0;
    public NetworkSessionProperties SessionProperties => NetworkSessionProperties.From(Found.Properties);
    public QualityOfService QualityOfService { get; }
}

public sealed class AvailableNetworkSessionCollection : ReadOnlyCollection<AvailableNetworkSession>, IDisposable
{
    internal AvailableNetworkSessionCollection(IList<AvailableNetworkSession> list) : base(list) { }
    public bool IsDisposed { get; private set; }
    public void Dispose() => IsDisposed = true;
}

public sealed class GamerJoinedEventArgs(NetworkGamer gamer) : EventArgs
{
    public NetworkGamer Gamer { get; } = gamer;
}

public sealed class GamerLeftEventArgs(NetworkGamer gamer) : EventArgs
{
    public NetworkGamer Gamer { get; } = gamer;
}

public sealed class HostChangedEventArgs(NetworkGamer oldHost, NetworkGamer newHost) : EventArgs
{
    public NetworkGamer OldHost { get; } = oldHost;
    public NetworkGamer NewHost { get; } = newHost;
}

public sealed class NetworkSessionEndedEventArgs(NetworkSessionEndReason reason) : EventArgs
{
    public NetworkSessionEndReason EndReason { get; } = reason;
}

public sealed class GameStartedEventArgs : EventArgs { }
public sealed class GameEndedEventArgs : EventArgs { }

public class NetworkException : Exception
{
    public NetworkException() { }
    public NetworkException(string message) : base(message) { }
    public NetworkException(string message, Exception inner) : base(message, inner) { }
}

public enum NetworkSessionJoinError { SessionNotFound, SessionNotJoinable, SessionFull }

public sealed class NetworkSessionJoinException : NetworkException
{
    public NetworkSessionJoinException(string message, NetworkSessionJoinError error = NetworkSessionJoinError.SessionNotJoinable) : base(message) => JoinError = error;
    public NetworkSessionJoinError JoinError { get; }
}
