using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using YuriSync.Core;

namespace YuriSync.Tcp;

/// <summary>仅绑定 IPv4 回环地址。每条连接只有一个写入者，慢客户端无法阻塞同桌其他人。</summary>
public sealed class LocalServer<TAction, TView> : IAsyncDisposable where TAction : notnull
{
    private readonly ConcurrentDictionary<RoomKey, Room<TAction, TView>> rooms = new();
    private readonly ConcurrentDictionary<Task, byte> sessions = new();
    private readonly CancellationTokenSource stop = new();
    private readonly TcpListener listener;
    private readonly Task acceptor;
    private readonly Task ticker;
    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public int RoomCount => rooms.Count;
    public event Action<Exception>? Faulted;

    public LocalServer(int port = 0)
    {
        listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        acceptor = Accept(stop.Token);
        ticker = Tick(stop.Token);
    }

    public bool Add(Room<TAction, TView> room) => rooms.TryAdd(room.Key, room);

    public bool Remove(RoomKey key)
    {
        if (!rooms.TryRemove(key, out var room)) return false;
        room.Close();
        return true;
    }

    private async Task Tick(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
                foreach (var pair in rooms)
                {
                    try { pair.Value.Tick(); }
                    catch (Exception ex)
                    {
                        if (rooms.TryRemove(pair)) pair.Value.Close();
                        Faulted?.Invoke(ex);
                    }
                }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task Accept(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var socket = await listener.AcceptTcpClientAsync(token);
                if (sessions.Count >= 1024)
                {
                    socket.Dispose();
                    continue;
                }
                var task = Run(socket, token);
                sessions.TryAdd(task, 0);
                _ = task.ContinueWith(t => sessions.TryRemove(t, out _), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (Exception ex) when (token.IsCancellationRequested &&
            ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private sealed class Peer(CancellationTokenSource lifetime, Action<Exception> report) : IPeer<TView>, IMotionPeer
    {
        private readonly Channel<byte[]> queue = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(32) { SingleReader = true });

        public void Post(Frame<TView> frame) => Enqueue(frame);
        // Wire 忽略只读属性。使用带 init 的封包，避免匿名类型序列化成空对象。
        private sealed record Movement(MotionFrame Motion);
        public void PostMotion(MotionFrame frame) => Enqueue(new Movement(frame));

        private void Enqueue<T>(T frame)
        {
            try
            {
                if (!queue.Writer.TryWrite(Wire.Encode(frame, Wire.FrameLimit))) Close();
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or NotSupportedException)
            {
                // 让 Join 正常返回席位号，确保断开时仍会释放已挂接的席位。
                Close();
                report(ex);
            }
        }

        public void Close() => lifetime.Cancel();

        public async Task Write(Stream stream)
        {
            try
            {
                await foreach (var frame in queue.Reader.ReadAllAsync(lifetime.Token))
                    await stream.WriteAsync(frame, lifetime.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                Close();
            }
        }
    }

    private async Task Run(TcpClient socket, CancellationToken token)
    {
        using var owned = socket;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var peer = new Peer(lifetime, ex => Faulted?.Invoke(ex));
        Room<TAction, TView>? room = null;
        int seat = -1;
        Task writing = Task.CompletedTask;
        try
        {
            socket.NoDelay = true;
            var stream = socket.GetStream();
            lifetime.CancelAfter(TimeSpan.FromSeconds(5));
            var hello = Wire.Decode<Hello>(await Wire.Read(stream, Wire.CommandLimit, lifetime.Token));
            if (hello.Protocol != Wire.Version || string.IsNullOrWhiteSpace(hello.Match) ||
                hello.Match.Length > 128 || hello.Round < 1 || hello.Attempt < 1) return;
            var key = new RoomKey(hello.Match, hello.Round, hello.Attempt);
            if (!rooms.TryGetValue(key, out room)) return;
            seat = room.Join(hello.Player, hello.Ticket, peer);
            if (seat < 0) return;
            lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
            writing = peer.Write(stream);
            while (!lifetime.IsCancellationRequested)
            {
                var request = Wire.Decode<Request<TAction>>(
                    await Wire.Read(stream, Wire.CommandLimit, lifetime.Token));
                if (request.Input is { } input)
                {
                    if (request.Sequence != 0 || !room.SubmitMotion(seat, peer, input)) break;
                }
                else if (!room.Submit(seat, peer, request.Sequence, request.Action)) break;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or SocketException
            or JsonException or OperationCanceledException or ObjectDisposedException) { }
        catch (Exception ex) { Faulted?.Invoke(ex); }
        finally
        {
            lifetime.Cancel();
            try
            {
                if (seat >= 0) room!.Leave(seat, peer);
            }
            catch (Exception ex) { Faulted?.Invoke(ex); }
            await writing;
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        listener.Stop();
        await Task.WhenAll(acceptor, ticker);
        foreach (var key in rooms.Keys) Remove(key);
        await Task.WhenAll(sessions.Keys);
        stop.Dispose();
    }
}
