using System.Net;
using System.Net.Sockets;
using YuriSync.Core;

namespace YuriSync.Tcp;

/// <summary>只用于本机联调。每个连接支持一个接收循环和一个发送循环。取消半帧读写后须重连。</summary>
public sealed class LocalClient<TAction, TView> : IDisposable where TAction : notnull
{
    private readonly TcpClient socket;
    private readonly NetworkStream stream;
    private long next;
    public Frame<TView> Current { get; private set; } = null!;
    public ReadOnlyMemory<byte> ReceivedPayload { get; private set; }

    private LocalClient(TcpClient socket)
    {
        this.socket = socket;
        stream = socket.GetStream();
    }

    public static async Task<LocalClient<TAction, TView>> Connect(int port, RoomKey room,
        SeatGrant grant, CancellationToken token)
    {
        var socket = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, port, token);
            var client = new LocalClient<TAction, TView>(socket);
            var hello = new Hello
            {
                Protocol = Wire.Version, Match = room.Match, Round = room.Round,
                Attempt = room.Attempt, Player = grant.Player, Ticket = grant.Ticket
            };
            await client.stream.WriteAsync(Wire.Encode(hello, Wire.CommandLimit), token);
            var frame = await client.Receive(token);
            if (frame.Status != Status.Joined) throw new InvalidDataException("入场未确认。");
            client.next = frame.Next;
            return client;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async ValueTask<Frame<TView>> Receive(CancellationToken token)
    {
        var data = await Wire.Read(stream, Wire.FrameLimit, token);
        ReceivedPayload = data;
        Current = Wire.Decode<Frame<TView>>(data);
        return Current;
    }

    public async ValueTask<long> Send(TAction action, CancellationToken token)
    {
        long sequence = next++;
        await Retry(sequence, action, token);
        return sequence;
    }

    public ValueTask Retry(long sequence, TAction action, CancellationToken token) =>
        stream.WriteAsync(Wire.Encode(new Request<TAction>(sequence, action), Wire.CommandLimit), token);

    public void Dispose() => socket.Dispose();
}
