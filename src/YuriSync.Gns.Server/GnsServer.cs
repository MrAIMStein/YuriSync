using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using YuriSync.Client;
using YuriSync.Core;
using YuriSync.Tcp;

namespace YuriSync.Gns;

/// <summary>默认监听本机，显式配置后可绑定独立网卡。由一个循环驱动全部连接，按已验证的连接和席位进入房间。</summary>
public sealed class GnsServer<TAction, TView> : IAsyncDisposable where TAction : notnull
{
    private readonly Lock gate = new();
    private readonly Dictionary<RoomKey, Room<TAction, TView>> rooms = new();
    private readonly Dictionary<uint, Peer> peers = new();
    private sealed record Access(RoomKey Room, SeatGrant Grant);
    private readonly Dictionary<string, Access> issued = new();
    private long heartbeats, timeouts, bytesIn, bytesOut, stale;
    private readonly TimeSpan idleTimeout;
    private readonly CancellationTokenSource stop = new();
    private readonly GnsEndpoint endpoint;
    private readonly Task loop;
    private long reliableIn, reliableOut, realtimeIn, realtimeOut, joins, refused;
    public event Action<Exception>? Faulted;
    public int Port { get; }
    public int RoomCount { get { lock (gate) return rooms.Count; } }

    public object Statistics()
    {
        lock (gate) return new { reliableIn, reliableOut, realtimeIn, realtimeOut, joins, refused, heartbeats, timeouts, bytesIn, bytesOut, stale, connected = peers.Count };
    }

    public GnsServer(string address = "127.0.0.1", int port = 0, int idleSeconds = 12)
    {
        if (idleSeconds < 3 || port < 0 || port > 65535) throw new ArgumentOutOfRangeException();
        idleTimeout = TimeSpan.FromSeconds(idleSeconds);
        var local = IPAddress.Parse(address);
        if (local.Equals(IPAddress.Any)) throw new ArgumentException("需要具体监听网卡。");
        // GNS 要求指定非零的监听端口。用系统分配的临时端口，若已被复用则重新申请。
        for (int attempt = 0; ; attempt++)
        {
            Port = port;
            if (Port == 0)
            {
                using var socket = new UdpClient(new IPEndPoint(local, 0));
                Port = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
            }
            try { endpoint = GnsEndpoint.Listen(Port, address); break; }
            catch (IOException) when (port == 0 && attempt < 2) { }
        }
        loop = Run(stop.Token);
    }

    public bool Add(Room<TAction, TView> room, IEnumerable<SeatGrant> grants)
    {
        lock (gate)
        {
            if (rooms.ContainsKey(room.Key)) return false;
            var entries = new Dictionary<string, Access>();
            foreach (var grant in grants)
            {
                if (grant.Ticket.Length is < 48 or > 256) throw new ArgumentException("请使用至少 24 字节的随机十六进制凭证。");
                var handle = Convert.ToHexString(GnsProtection.Handle(grant.Ticket));
                if (issued.ContainsKey(handle) || !entries.TryAdd(handle, new Access(room.Key, grant))) return false;
            }
            if (entries.Count == 0) return false;
            rooms.Add(room.Key, room);
            foreach (var (id, access) in entries) issued.Add(id, access);
            return true;
        }
    }

    // 与收包和断开清理使用同一把锁。房间检查席位，传输层同步撤回已签发的入场凭证。
    public bool Revoke(RoomKey key, string player, Action<int, double>? onRevoked = null)
    {
        lock (gate)
        {
            if (!rooms.TryGetValue(key, out var room) || !room.Revoke(player, onRevoked)) return false;
            foreach (var handle in issued.Where(pair => pair.Value.Room.Equals(key) && pair.Value.Grant.Player == player)
                .Select(pair => pair.Key).ToArray())
                issued.Remove(handle);
            Sweep();
            return true;
        }
    }

    public bool Remove(RoomKey key)
    {
        lock (gate)
        {
            if (!rooms.Remove(key, out var room)) return false;
            foreach (var handle in issued.Where(entry => entry.Value.Room.Equals(key)).Select(entry => entry.Key).ToArray())
                issued.Remove(handle);
            room.Close();
            Sweep();
            return true;
        }
    }

    private sealed record Position(MotionFrame Motion);

    private sealed class Peer(GnsServer<TAction, TView> server, uint id) : IPeer<TView>, IMotionPeer
    {
        internal long Last = Stopwatch.GetTimestamp();
        internal readonly byte[] Challenge = GnsProtection.RandomBytes(32);
        internal GnsProtection? Protection;
        public bool Echo(byte[] data) => Write(data, Delivery.Reliable);
        private bool Write(byte[] data, Delivery delivery)
        {
            var packet = Protection!.Seal(data, delivery);
            if (!server.endpoint.Send(id, packet, delivery)) return false;
            server.bytesOut += packet.Length;
            return true;
        }
        internal Room<TAction, TView>? Room;
        internal int Seat = -1;
        internal bool Closed;

        public void Close() => Closed = true;
        public void Post(Frame<TView> frame) => Send(frame, Delivery.Reliable);
        public void PostMotion(MotionFrame frame) => Send(new Position(frame), Delivery.Realtime);

        private void Send<T>(T value, Delivery delivery)
        {
            if (Closed) return;
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(value, Wire.Options);
            if (data.Length > Wire.FrameLimit || !Write(data, delivery)) { Close(); return; }
            if (delivery == Delivery.Reliable) server.reliableOut++;
            else server.realtimeOut++;
        }
    }

    private bool Receive(Peer peer, GnsEvent kind, byte[] payload)
    {
        bool first = peer.Room == null;
        bool reliable = kind == GnsEvent.Reliable;
        var delivery = reliable ? Delivery.Reliable : Delivery.Realtime;
        if (peer.Closed || payload.Length > Wire.CommandLimit + GnsProtection.Overhead +
            (first ? GnsProtection.HandleSize : 0)) return false;
        bytesIn += payload.Length;
        Access? access = null;
        if (first)
        {
            if (!reliable || payload.Length <= GnsProtection.HandleSize ||
                !issued.TryGetValue(Convert.ToHexString(payload.AsSpan(0, GnsProtection.HandleSize)), out access)) return false;
            peer.Protection = new GnsProtection(access.Grant.Ticket, peer.Challenge, true);
        }
        if (!peer.Protection!.Open(payload, delivery, out var data, first)) { stale++; return true; }
        peer.Last = Stopwatch.GetTimestamp();
        if (!first && data[0] == 0)
        {
            if (!reliable || data.Length != 9) return false;
            heartbeats++;
            return peer.Echo(data);
        }
        if (reliable) reliableIn++; else realtimeIn++;
        if (first)
        {
            var hello = Wire.Decode<Hello>(data);
            if (hello.Protocol != Wire.Version || string.IsNullOrWhiteSpace(hello.Match) ||
                hello.Match.Length > 128 || hello.Round < 1 || hello.Attempt < 1 ||
                !rooms.TryGetValue(new RoomKey(hello.Match, hello.Round, hello.Attempt), out var room)) return false;
            if (!room.Key.Equals(access!.Room) || hello.Player != access.Grant.Player ||
                hello.Ticket != access.Grant.Ticket) return false;
            int seat = room.Join(hello.Player, hello.Ticket, peer);
            if (seat < 0) return false;
            peer.Room = room;
            peer.Seat = seat;
            joins++;
            return true;
        }
        var request = Wire.Decode<Request<TAction>>(data);
        if (request.Input is { } input)
            return request.Sequence == 0 && (!input.Jump || reliable) && peer.Room!.SubmitMotion(peer.Seat, peer, input);
        return reliable && request.Sequence > 0 && peer.Room!.Submit(peer.Seat, peer, request.Sequence, request.Action);
    }

    private void Pump()
    {
        for (int i = 0; i < 512; i++)
        {
            var kind = endpoint.Poll(out uint id, out var payload);
            if (kind == GnsEvent.Empty) break;
            if (kind == GnsEvent.Connected)
            {
                var pending = new Peer(this, id);
                if (!peers.TryAdd(id, pending) || !endpoint.Send(id, pending.Challenge, Delivery.Reliable))
                    pending.Close();
                continue;
            }
            if (!peers.TryGetValue(id, out var peer)) { endpoint.Close(id); continue; }
            if (kind == GnsEvent.Disconnected) { peer.Close(); continue; }
            if (peer.Closed) continue;
            try { if (Receive(peer, kind, payload)) continue; }
            catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException) { }
            refused++;
            peer.Close();
        }
        foreach (var room in rooms.Values) room.Tick();
        Sweep();
    }

    // 只在房间回调返回后释放连接，避免重入和新连接被旧连接的离席通知踢出。
    private void Sweep()
    {
        foreach (var (id, peer) in peers)
        {
            if (!peer.Closed)
            {
                if (Stopwatch.GetElapsedTime(peer.Last) < (peer.Room == null ? TimeSpan.FromSeconds(5) : idleTimeout)) continue;
                timeouts++;
            }
            peers.Remove(id);
            endpoint.Close(id);
            peer.Room?.Leave(peer.Seat, peer);
        }
    }

    private async Task Run(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
                lock (gate) Pump();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) { Faulted?.Invoke(e); }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        await loop;
        foreach (var room in rooms.Values) room.Close();
        endpoint.Dispose();
        stop.Dispose();
    }
}
