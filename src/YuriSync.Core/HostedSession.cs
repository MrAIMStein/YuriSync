#nullable enable
using System;
using System.Collections.Generic;
using System.IO;

namespace YuriSync.Core
{
    /// <summary>传输层冻结已验证的席位表。0 为房主，客户端只与房主通信，发件人由连接确定。</summary>
    public interface IHostedLink : IDisposable
    {
        int Seat { get; }
        int Count { get; }
        bool Ready { get; }
        string RoomId { get; }
        void Pump();
        bool Present(int seat);
        void Drop(int seat);
        void Send(int to, byte[] data);
        bool TryReceive(out int from, out byte[] data);
    }

    /// <summary>支持不可靠通道的房主链路。可靠消息在各自连接上有序，实时消息可以丢失和乱序。</summary>
    public interface IRealtimeHostedLink : IHostedLink
    {
        void Send(int to, byte[] data, bool realtime);
        bool TryReceive(out int from, out byte[] data, out bool realtime);
        double RttMs { get; }
    }

    /// <summary>单线程多席普通桌。每席独立收件、回执和离线处理。已离开的席位不再分配给别人。</summary>
    public sealed class HostedSession<TAction, TView> : IDisposable where TAction : notnull
    {
        public sealed class Request : RoomCommand<TAction>
        {
            public string Room { get; set; } = "";
        }

        public sealed class Delivery
        {
            public string Room { get; set; } = "";
            public Frame<TView>? Frame { get; set; }
            public MotionFrame? Motion { get; set; }
        }

        private sealed class Sink : IPeer<TView>, IMotionPeer
        {
            private readonly HostedSession<TAction, TView> owner;
            public readonly Queue<byte[]> Outbox = new();
            public bool Closed { get; private set; }
            public Sink(HostedSession<TAction, TView> session) => owner = session;
            public void Post(Frame<TView> frame)
            {
                if (Closed || Outbox.Count >= 64) { Close(); return; }
                var data = owner.codec.Write(new Delivery { Room = owner.key, Frame = frame });
                if (data.Length > FrameLimit) throw new InvalidDataException("快照超过上限。");
                Outbox.Enqueue(data);
            }
            public byte[]? Position;
            public void PostMotion(MotionFrame frame)
            {
                if (Closed) return;
                var data = owner.codec.Write(new Delivery { Room = owner.key, Motion = frame });
                if (data.Length > FrameLimit) throw new InvalidDataException("移动帧超过上限。");
                Position = data;
            }
            public void Close() { Closed = true; Outbox.Clear(); Position = null; }
        }

        private const int FrameLimit = 256 * 1024, RequestLimit = 16 * 1024;
        private readonly IHostedLink link;
        private readonly IPairCodec codec;
        private readonly Func<IWorld<TAction, TView>> factory;
        private readonly IClock clock;
        private readonly Sink?[] peers;
        private readonly SeatGrant[] grants;
        private Room<TAction, TView>? room;
        private string key = "";
        private int seat = -1;
        private bool disposed, started;
        private long pending, lastTick = -1;
        public NetworkStats Stats { get; } = new NetworkStats();
        public event Action<MotionFrame>? Moved;
        private double opened, received, sent;
        public Frame<TView>? Current { get; private set; }
        public event Action<Frame<TView>>? Received;
        public bool Online => !disposed && Current != null;
        public bool Pending => pending != 0;
        public double Time => Current == null ? 0 : Current.Time + Math.Max(0, clock.Seconds - received);

        public HostedSession(IHostedLink link, IPairCodec codec, Func<IWorld<TAction, TView>> factory, IClock? clock = null)
        {
            this.link = link ?? throw new ArgumentNullException(nameof(link));
            this.codec = codec ?? throw new ArgumentNullException(nameof(codec));
            this.factory = factory ?? throw new ArgumentNullException(nameof(factory));
            this.clock = clock ?? new MonotonicClock();
            if (link.Count < 2 || link.Count > 256) throw new ArgumentOutOfRangeException(nameof(link));
            peers = new Sink[link.Count];
            grants = new SeatGrant[link.Count];
        }

        private void Start()
        {
            if ((uint)link.Seat >= peers.Length) throw new InvalidDataException("席位超出名单。");
            seat = link.Seat;
            key = new RoomKey(link.RoomId).Match;
            opened = clock.Seconds;
            if (seat != 0) { Send(0, default!); return; }
            for (int i = 0; i < peers.Length; i++)
                grants[i] = new SeatGrant(i.ToString(), Guid.NewGuid().ToString("N"));
            room = new Room<TAction, TView>(new RoomKey(key), grants, factory(), clock);
            Join(0);
        }

        private void Join(int index)
        {
            var grant = grants[index];
            var peer = new Sink(this);
            if (room!.Join(grant.Player, grant.Ticket, peer) != index)
                throw new InvalidOperationException("席位分配异常。");
            peers[index] = peer;
        }

        private void Leave(int index)
        {
            var peer = peers[index];
            if (peer == null) return;
            peers[index] = null;
            peer.Close();
            room!.Leave(index, peer);
        }

        private void Send(long sequence, TAction action)
        {
            var data = codec.Write(new Request { Room = key, Sequence = sequence, Action = action });
            if (data.Length > RequestLimit) throw new InvalidDataException("请求超过上限。");
            Transmit(0, data, false);
        }

        private void Transmit(int target, byte[] bytes, bool realtime)
        {
            if (link is IRealtimeHostedLink channels) channels.Send(target, bytes, realtime);
            else link.Send(target, bytes);
            Stats.Count(true, realtime, bytes.Length);
        }

        public bool Move(MotionInput input)
        {
            if (!Online || Current!.Finished || !input.Valid()) return false;
            if (seat == 0) return room!.SubmitMotion(0, peers[0]!, input);
            var bytes = codec.Write(new Request { Room = key, Sequence = 0, Input = input });
            if (bytes.Length > RequestLimit) throw new InvalidDataException("移动请求超过上限。");
            Transmit(0, bytes, !input.Jump);
            return true;
        }

        public bool Submit(TAction action)
        {
            if (!Online || Pending || Current!.Finished || action == null) return false;
            long id = Current.Next;
            if (seat == 0)
            {
                if (!room!.Submit(0, peers[0]!, id, action)) return false;
            }
            else Send(id, action);
            pending = id;
            sent = clock.Seconds;
            return true;
        }

        private void Accept(int from, byte[] data, bool realtime)
        {
            if (from <= 0 || from >= peers.Length || !link.Present(from)) return;
            Request? request;
            try { request = data.Length > RequestLimit ? null : codec.Read<Request>(data); }
            catch (Exception ex) when (ex is InvalidDataException or FormatException or ArgumentException)
            {
                request = null;
            }
            if (request != null && request.Room == key)
            {
                if (request.Input is MotionInput input)
                {
                    if (request.Sequence == 0 && !(realtime && input.Jump) && peers[from] is Sink target &&
                        room!.SubmitMotion(from, target, input)) return;
                }
                else if (realtime) { link.Drop(from); Leave(from); return; }
                else if (!started && request.Sequence == 0 && peers[from] == null) { Join(from); return; }
                else if (request.Sequence > 0 && request.Action != null && peers[from] is Sink peer &&
                    room!.Submit(from, peer, request.Sequence, request.Action)) return;
            }
            link.Drop(from);
            Leave(from);
        }

        private void Receive(byte[] data, bool realtime = false)
        {
            if (data.Length > FrameLimit) throw new InvalidDataException("快照超过上限。");
            var packet = codec.Read<Delivery>(data);
            if (packet?.Motion is MotionFrame motion)
            {
                if (packet.Room != key || packet.Frame != null || motion.Seat != seat || motion.Tick < 0)
                    throw new InvalidDataException("移动帧与当前房间不符。");
                if (Current == null || motion.Tick <= lastTick) { Stats.StaleFrames++; return; }
                lastTick = motion.Tick;
                Moved?.Invoke(motion);
                return;
            }
            if (realtime) throw new InvalidDataException("局面必须通过可靠通道传输。");
            var f = packet?.Frame;
            if (packet == null || packet.Room != key || f == null || f.Seat != seat || f.View == null ||
                f.Next < 1 || f.Version < 0 || !(f.Time >= 0) || double.IsInfinity(f.Time) ||
                (Current != null && (f.Time < Current.Time || f.Version < Current.Version || f.Next < Current.Next)))
                throw new InvalidDataException("快照与席位、房间或进度不符。");
            if (f.Sequence == 0)
            {
                if (f.Status != (Current == null ? Status.Joined : Status.Update) || f.Next != (Current?.Next ?? 1))
                    throw new InvalidDataException("快照顺序错误。");
            }
            else
            {
                if (Current == null || f.Sequence < 1 || f.Next - 1 != f.Sequence ||
                    (f.Status != Status.Applied && f.Status != Status.Rejected && f.Status != Status.Finished))
                    throw new InvalidDataException("回执无效。");
                if (f.Duplicate && f.Next == Current.Next) return;
                if (pending != f.Sequence) throw new InvalidDataException("回执序号错误。");
                pending = 0;
            }
            Current = f;
            received = clock.Seconds;
            Received?.Invoke(f);
        }

        public void Update()
        {
            if (disposed) return;
            link.Pump();
            if (seat < 0)
            {
                if (!link.Ready) return;
                Start();
            }
            if (!link.Ready || link.RoomId != key || link.Seat != seat || peers.Length != link.Count ||
                (seat != 0 && !link.Present(0))) throw new IOException("房间已变更或房主离开。");
            if ((Current == null && clock.Seconds - opened > 40) || (Pending && clock.Seconds - sent > 20))
                throw new IOException("房间应答超时。");
            var channels = link as IRealtimeHostedLink;
            if (channels != null) Stats.RttMs = channels.RttMs;
            for (int i = 0; i < 64; i++)
            {
                bool realtime = false;
                int from;
                byte[] data;
                if (!(channels != null ? channels.TryReceive(out from, out data, out realtime)
                    : link.TryReceive(out from, out data))) break;
                Stats.Count(false, realtime, data.Length);
                if (seat == 0) Accept(from, data, realtime);
                else if (from == 0) Receive(data, realtime);
                if (disposed) return;
            }
            if (room == null) return;
            if (!started)
            {
                if (clock.Seconds - opened > 40) throw new IOException("未能集齐所有入场确认。");
                started = Array.TrueForAll(peers, peer => peer != null);
            }
            for (int i = 1; i < peers.Length; i++)
            {
                if (!started && !link.Present(i)) throw new IOException("入场期间有成员离开，请重新建房。");
                if (peers[i] != null && (!link.Present(i) || peers[i]!.Closed)) Leave(i);
            }
            room.Tick();
            // 先把远端的已过滤消息送出，再执行房主本机的界面事件。锁内不触碰网络。
            for (int i = 1; i < peers.Length; i++)
            {
                if (peers[i] is not Sink peer) continue;
                try
                {
                    while (peer.Outbox.Count != 0) Transmit(i, peer.Outbox.Dequeue(), false);
                    if (peer.Position != null) { Transmit(i, peer.Position, true); peer.Position = null; }
                }
                catch (IOException) { link.Drop(i); Leave(i); }
            }
            var local = peers[0]!;
            if (local.Closed) throw new IOException("本地快照积压。");
            while (!disposed && local.Outbox.Count > 0) Receive(local.Outbox.Dequeue());
            if (!disposed && local.Position != null) { Receive(local.Position, true); local.Position = null; }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Received = null;
            Moved = null;
            room?.Close();
            link.Dispose();
        }
    }
}
