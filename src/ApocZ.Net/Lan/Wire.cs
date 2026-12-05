using System.Net;
using System.Net.Sockets;

namespace ApocZ.Net.Lan;

/// <summary>
/// The LAN protocol. Every machine in a session keeps one TCP connection to every other (a full mesh, as XNA had) and
/// one UDP socket on the same port number.
///
/// TCP carries the join handshake, heartbeats and the game's reliable messages, framed as [u32 length][u8 kind][body].
/// UDP carries discovery and the game's unreliable messages, as [u32 magic][u8 kind][body].
/// </summary>
static class Wire
{
    /// <summary>"APZ1": the protocol version. Machines with a different one don't see or join each other.</summary>
    public const uint Magic = 0x315A5041;

    /// <summary>Game messages larger than this go over TCP even when sent unreliably.</summary>
    public const int MaxUdpPayload = 60_000;

    /// <summary>A batch datagram is kept under this, so it never needs IP fragmentation on an ordinary network.</summary>
    public const int BatchLimit = 1200;

    /// <summary>APOCZ_NET_PLAIN=1: no batching and no download routing (each send goes out as it's made, to everyone it
    /// was addressed to), for comparing.</summary>
    public static readonly bool Plain = Environment.GetEnvironmentVariable("APOCZ_NET_PLAIN") == "1";

    /// <summary>Bytes and packets on the wire (payloads plus our headers; not IP/UDP/TCP headers).</summary>
    public static long UdpBytesOut, UdpPacketsOut, UdpBytesIn, UdpPacketsIn, TcpBytesOut, TcpWritesOut, TcpBytesIn;

    public static byte[] Build(Action<BinaryWriter> write)
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms)) write(w);
        return ms.ToArray();
    }

    public static BinaryReader Reader(byte[] body, int offset = 0) => new(new MemoryStream(body, offset, body.Length - offset, writable: false));
}

enum TcpKind : byte
{
    Hello = 1,      // joiner -> host: [u32 magic][u64 session][string name][u16 port][u8 n][n x string private code]
    Welcome = 2,    // host -> joiner: [u8 your id][u32 your join seq][u8 n] n x [u8 id][string name][string ip][u16 port][u32 join seq][bool host][string private code or ""]
    Reject = 3,     // [string reason]
    PeerHello = 4,  // joiner -> other member: [u64 session][u8 id][string name][u16 port][u32 join seq]
    PeerAck = 5,
    Data = 6,       // [u8 sender id][u8 SendDataOptions][payload]
    Ping = 7,
    Leave = 8,
    Chat = 9,       // [string text], from the sending machine's player
}

enum UdpKind : byte
{
    Query = 1,      // [i64 timestamp][u8 n][n x string private code]
    Answer = 2,     // [i64 echoed timestamp][u64 session][u8 gamers][u8 open][u16 port][8 x (bool set, i32 value)][string host name]
    Data = 3,       // [u64 session][u8 sender id][u8 SendDataOptions][u16 sequence][payload]
    Batch = 4,      // [u64 session][u8 sender id] then n x ([u8 SendDataOptions][u16 sequence][u16 length][payload])
    Voice = 5,      // [u64 session][u8 sender id][u16 sequence][encoded voice frame] (ApocZ.Net.Voice)
}

readonly record struct Frame(TcpKind Kind, byte[] Body);

/// <summary>One TCP link to another machine. A background thread reads frames; until a handler is attached they wait
/// in a queue (and can be taken one at a time during the handshake). Sends may come from any thread.</summary>
sealed class Connection
{
    readonly Socket _socket;
    readonly object _gate = new(), _sendLock = new();
    readonly List<Frame> _pending = [];
    Action<Frame>? _onFrame;
    Action? _onClosed;
    bool _closed;

    public IPEndPoint Remote { get; }
    public long LastHeard = Environment.TickCount64;

    public Connection(Socket socket)
    {
        _socket = socket;
        _socket.NoDelay = true;
        Remote = (IPEndPoint)socket.RemoteEndPoint!;
        new Thread(ReadLoop) { IsBackground = true, Name = "ApocZ.Net TCP " + Remote }.Start();
    }

    public static Connection? Open(IPEndPoint to, int timeoutMs)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            socket.ConnectAsync(to, cts.Token).AsTask().GetAwaiter().GetResult();
            return new Connection(socket);
        }
        catch (Exception) { socket.Dispose(); return null; }
    }

    public bool IsClosed { get { lock (_gate) return _closed; } }

    void ReadLoop()
    {
        var header = new byte[4];
        try
        {
            while (true)
            {
                if (!ReadExactly(header)) break;
                int length = BitConverter.ToInt32(header);
                if (length < 1 || length > 16 << 20) break;
                var buffer = new byte[length];
                if (!ReadExactly(buffer)) break;
                LastHeard = Environment.TickCount64;
                Interlocked.Add(ref Wire.TcpBytesIn, 4 + length);
                var frame = new Frame((TcpKind)buffer[0], buffer[1..]);
                if (frame.Kind == TcpKind.Ping) continue;
                Action<Frame>? handler;
                lock (_gate)
                {
                    handler = _onFrame;
                    if (handler == null) { _pending.Add(frame); Monitor.PulseAll(_gate); continue; }
                }
                handler(frame);
            }
        }
        catch (Exception) { }
        Close();
    }

    bool ReadExactly(byte[] buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = _socket.Receive(buffer, read, buffer.Length - read, SocketFlags.None);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }

    /// <summary>Waits for the next frame (handshake only, before a handler is attached). Null on timeout or close.</summary>
    public Frame? TakeNext(int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        lock (_gate)
        {
            while (_pending.Count == 0 && !_closed)
            {
                long left = deadline - Environment.TickCount64;
                if (left <= 0 || !Monitor.Wait(_gate, (int)left)) break;
            }
            if (_pending.Count == 0) return null;
            var frame = _pending[0];
            _pending.RemoveAt(0);
            return frame;
        }
    }

    /// <summary>From now on frames go to <paramref name="onFrame"/> (queued ones first, in order) and a close calls
    /// <paramref name="onClosed"/> (at once if already closed).</summary>
    public void Attach(Action<Frame> onFrame, Action onClosed)
    {
        bool closed;
        lock (_gate)
        {
            foreach (var f in _pending) onFrame(f);
            _pending.Clear();
            _onFrame = onFrame;
            _onClosed = onClosed;
            closed = _closed;
        }
        if (closed) onClosed();
    }

    public bool Send(TcpKind kind, ReadOnlySpan<byte> body = default) => Send(kind, body, ReadOnlySpan<byte>.Empty);

    /// <summary>Sends one frame made of <paramref name="head"/> then <paramref name="tail"/>.</summary>
    public bool Send(TcpKind kind, ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail) => Write(Frame(kind, head, tail));

    /// <summary>One frame's bytes, for sending now or later with others in one write.</summary>
    public static byte[] Frame(TcpKind kind, ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail)
    {
        var frame = new byte[5 + head.Length + tail.Length];
        BitConverter.TryWriteBytes(frame, 1 + head.Length + tail.Length);
        frame[4] = (byte)kind;
        head.CopyTo(frame.AsSpan(5));
        tail.CopyTo(frame.AsSpan(5 + head.Length));
        return frame;
    }

    /// <summary>Sends already-built frames in one write (one TCP segment when they fit).</summary>
    public bool SendFrames(List<byte[]> frames)
    {
        if (frames.Count == 1) return Write(frames[0]);
        var all = new byte[frames.Sum(f => f.Length)];
        int at = 0;
        foreach (var f in frames) { f.CopyTo(all, at); at += f.Length; }
        return Write(all);
    }

    bool Write(byte[] frame)
    {
        Interlocked.Add(ref Wire.TcpBytesOut, frame.Length);
        Interlocked.Increment(ref Wire.TcpWritesOut);
        lock (_sendLock)
        {
            try
            {
                int sent = 0;
                while (sent < frame.Length) sent += _socket.Send(frame, sent, frame.Length - sent, SocketFlags.None);
                return true;
            }
            catch (Exception) { }
        }
        Close();
        return false;
    }

    public void Close()
    {
        Action? onClosed;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            onClosed = _onClosed;
            Monitor.PulseAll(_gate);
        }
        try { _socket.Shutdown(SocketShutdown.Both); } catch (Exception) { }
        _socket.Dispose();
        onClosed?.Invoke();
    }
}
