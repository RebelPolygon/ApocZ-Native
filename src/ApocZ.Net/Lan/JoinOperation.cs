using System.Net;
using Microsoft.Xna.Framework.Net;

namespace ApocZ.Net.Lan;

/// <summary>
/// Joining a session, in the background (the game polls IsCompleted): connect to the host and introduce ourselves; the
/// host answers with our Id and the member list; then connect to every other member too (the game sends some
/// messages player to player). The join fails unless every link is up.
/// </summary>
sealed class JoinOperation : IAsyncResult
{
    internal sealed record Member(byte Id, string Name, uint JoinSequence, bool IsHost, Connection Link, IPEndPoint Udp);
    internal sealed record Result(byte YourId, uint YourJoinSequence, string YourName, List<Member> Members, string? PrivateCode);

    readonly NetNode _node;
    readonly FoundSession _found;
    readonly Task<Result> _task;

    public JoinOperation(NetNode node, string name, FoundSession found, AsyncCallback? callback, object? state)
    {
        _node = node;
        _found = found;
        AsyncState = state;
        _task = Task.Run(() => Run(node, name, found));
        if (callback != null) _task.ContinueWith(_ => callback(this));
    }

    public object? AsyncState { get; }
    public WaitHandle AsyncWaitHandle => ((IAsyncResult)_task).AsyncWaitHandle;
    public bool CompletedSynchronously => false;
    public bool IsCompleted => _task.IsCompleted;

    public NetworkSession Finish()
    {
        Result result;
        try { result = _task.GetAwaiter().GetResult(); }
        catch (NetworkSessionJoinException e) { NetNode.Log("join failed: " + e.Message); throw; }
        catch (Exception e) { NetNode.Log("join failed: " + e.Message); throw new NetworkSessionJoinException(e.Message); }
        return NetworkSession.FromJoin(_node, _found, result);
    }

    static Result Run(NetNode node, string name, FoundSession found)
    {
        var links = new List<Connection>();
        try
        {
            NetNode.Log($"joining {found.HostName} at {found.EndPoint}");
            var host = Connection.Open(found.EndPoint, 3000)
                ?? throw new NetworkSessionJoinException("Couldn't reach the host", NetworkSessionJoinError.SessionNotFound);
            links.Add(host);
            host.Send(TcpKind.Hello, Wire.Build(w => { w.Write(Wire.Magic); w.Write(found.SessionId); w.Write(name); w.Write((ushort)node.Port); Privacy.Write(w, Privacy.Codes); }));
            var reply = host.TakeNext(5000) ?? throw new NetworkSessionJoinException("The host didn't answer");
            if (reply.Kind == TcpKind.Reject) throw new NetworkSessionJoinException(Wire.Reader(reply.Body).ReadString());
            if (reply.Kind != TcpKind.Welcome) throw new NetworkSessionJoinException("Unexpected answer from the host");

            using var r = Wire.Reader(reply.Body);
            byte yourId = r.ReadByte();
            uint yourSequence = r.ReadUInt32();
            int count = r.ReadByte();
            var members = new List<Member>();
            for (int i = 0; i < count; i++)
            {
                byte id = r.ReadByte();
                string memberName = r.ReadString();
                string ip = r.ReadString();
                int port = r.ReadUInt16();
                uint sequence = r.ReadUInt32();
                bool isHost = r.ReadBoolean();
                if (ip.Length == 0)
                {
                    members.Add(new Member(id, memberName, sequence, isHost, host, new IPEndPoint(found.EndPoint.Address, port)));
                    continue;
                }
                // A member the host sees on its own machine is reached at the host's address.
                var address = IPAddress.Parse(ip);
                if (IPAddress.IsLoopback(address)) address = found.EndPoint.Address;
                var endPoint = new IPEndPoint(address, port);
                var link = Connection.Open(endPoint, 3000) ?? throw new NetworkSessionJoinException($"Couldn't reach {memberName}");
                links.Add(link);
                link.Send(TcpKind.PeerHello, Wire.Build(w =>
                {
                    w.Write(found.SessionId); w.Write(yourId); w.Write(name); w.Write((ushort)node.Port); w.Write(yourSequence);
                }));
                var ack = link.TakeNext(5000);
                if (ack is not { Kind: TcpKind.PeerAck })
                    throw new NetworkSessionJoinException(ack is { Kind: TcpKind.Reject } no ? Wire.Reader(no.Body).ReadString() : $"{memberName} didn't answer");
                members.Add(new Member(id, memberName, sequence, isHost, link, endPoint));
            }
            string? code = r.BaseStream.Position < r.BaseStream.Length && r.ReadString() is { Length: > 0 } c ? c : null;
            return new Result(yourId, yourSequence, name, members, code);
        }
        catch (Exception)
        {
            foreach (var link in links) link.Close();
            throw;
        }
    }
}
