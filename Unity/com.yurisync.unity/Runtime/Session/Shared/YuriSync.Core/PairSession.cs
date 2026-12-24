#nullable enable
using System;
using System.Collections.Generic;
using System.IO;

namespace YuriSync.Core
{
    /// <summary>只接受已确认的同一位对端。传输层负责身份、可靠有序投递、断开检测和资源回收。</summary>
    public interface IPairLink : IDisposable
    {
        bool IsHost { get; }
        bool Ready { get; }
        string RoomId { get; }
        void Pump();
        void Send(byte[] data);
        bool TryReceive(out byte[] data);
    }

    public interface IPairCodec
    {
        byte[] Write<T>(T message);
        T Read<T>(byte[] data);
    }

    /// <summary>
    /// 双人房主模式。只在房主创建规则，房主也通过同一房间的席位和操作序号验证。
    /// 只在主线程调用。房间锁内冻结视图，锁外投递。连接断开就结束，不转让裁决权。
    /// </summary>
    public sealed class PairSession<TAction, TView> : IDisposable where TAction : notnull
    {
        public sealed class Request
        {
            public string Room { get; set; } = "";
            public long Sequence { get; set; } = -1;
            public TAction Action { get; set; } = default!;
        }

        public sealed class Delivery
        {
            public string Room { get; set; } = "";
            public Frame<TView> Frame { get; set; } = default!;
        }

        private sealed class Sink : IPeer<TView>
        {
            private readonly PairSession<TAction, TView> owner;
            internal readonly Queue<byte[]> Frames = new();
            internal Sink(PairSession<TAction, TView> owner) => this.owner = owner;
            public void Post(Frame<TView> frame)
            {
                if (Frames.Count >= 64) throw new IOException("双人房发送积压。");
                Frames.Enqueue(owner.codec.Write(new Delivery { Room = owner.key, Frame = frame }));
            }
            public void Close() => Frames.Clear();
        }

        private readonly IPairLink link;
        private readonly IPairCodec codec;
        private readonly IClock clock;
        private readonly Func<IWorld<TAction, TView>> makeWorld;
        private readonly Sink[] seats;
        private Room<TAction, TView>? room;
        private string key = "";
        private bool disposed;
        private long pending;
        private double sentAt, receivedAt, openedAt;
        public Frame<TView>? Current { get; private set; }
        public bool Online => !disposed && Current != null;
        public bool Pending => pending != 0;
        public double Time => Current == null ? 0 : Current.Time + Math.Max(0, clock.Seconds - receivedAt);
        public event Action<Frame<TView>>? Received;

        public PairSession(IPairLink link, IPairCodec codec, Func<IWorld<TAction, TView>> makeWorld, IClock? clock = null)
        {
            this.link = link ?? throw new ArgumentNullException(nameof(link));
            this.codec = codec ?? throw new ArgumentNullException(nameof(codec));
            this.makeWorld = makeWorld ?? throw new ArgumentNullException(nameof(makeWorld));
            this.clock = clock ?? new MonotonicClock();
            seats = new[] { new Sink(this), new Sink(this) };
        }

        private void Start()
        {
            key = new RoomKey(link.RoomId).Match;
            openedAt = clock.Seconds;
            if (!link.IsHost) link.Send(codec.Write(new Request { Room = key, Sequence = 0 }));
        }

        private void ReceiveRequest(byte[] data)
        {
            if (data.Length > 16384) throw new InvalidDataException("双人房请求过大。");
            var request = codec.Read<Request>(data);
            if (request == null || request.Room != key || request.Sequence < 0)
                throw new InvalidDataException("双人房请求不属于本桌。");
            if (request.Sequence == 0 && room == null)
            {
                // 授权来自传输层。凭证只在本地用于 Room 的首次绑定，绝不经由大厅或网络传递。
                var grants = new[] { new SeatGrant("host", Guid.NewGuid().ToString("N")),
                    new SeatGrant("guest", Guid.NewGuid().ToString("N")) };
                room = new Room<TAction, TView>(new RoomKey(key), grants, makeWorld(), clock);
                for (int seat = 0; seat < 2; seat++)
                    if (room.Join(grants[seat].Player, grants[seat].Ticket, seats[seat]) != seat)
                        throw new InvalidOperationException("双人房绑定席位失败。");
                return;
            }
            if (room == null || request.Sequence == 0 || request.Action == null ||
                !room.Submit(1, seats[1], request.Sequence, request.Action))
                throw new InvalidDataException("双人房入场顺序错误。");
        }

        private void ReceiveFrame(byte[] bytes)
        {
            if (bytes.Length > 262144) throw new InvalidDataException("双人房快照过大。");
            var packet = codec.Read<Delivery>(bytes);
            var f = packet?.Frame;
            if (packet == null || packet.Room != key || f == null || f.View == null ||
                f.Seat != (link.IsHost ? 0 : 1) || f.Version < 0 || f.Next < 1 ||
                f.Time < 0 || double.IsInfinity(f.Time) || double.IsNaN(f.Time) ||
                (Current != null && (f.Time < Current.Time || f.Version < Current.Version || f.Next < Current.Next)))
                throw new InvalidDataException("双人房快照与本桌、席位或进度不符。");
            if (f.Sequence == 0)
            {
                if (f.Status != (Current == null ? Status.Joined : Status.Update) || f.Next != (Current?.Next ?? 1))
                    throw new InvalidDataException("双人房通知顺序错误。");
            }
            else
            {
                if (Current == null || f.Sequence < 1 || f.Next - 1 != f.Sequence ||
                    (f.Status != Status.Applied && f.Status != Status.Rejected && f.Status != Status.Finished))
                    throw new InvalidDataException("双人房回执不匹配。");
                // 房主对上一条相同请求补发的回执不能再次触发操作，也不能清除下一条待确认请求。
                if (f.Duplicate && Current.Next == f.Next) return;
                if (pending != f.Sequence) throw new InvalidDataException("双人房回执序号不匹配。");
                pending = 0;
            }
            Current = f;
            receivedAt = clock.Seconds;
            Received?.Invoke(f);
        }

        public bool Submit(TAction action)
        {
            if (!Online || Pending || Current!.Finished || action == null) return false;
            pending = Current.Next;
            sentAt = clock.Seconds;
            if (link.IsHost)
            {
                if (room!.Submit(0, seats[0], pending, action)) return true;
                pending = 0;
                return false;
            }
            link.Send(codec.Write(new Request { Room = key, Sequence = pending, Action = action }));
            return true;
        }

        public void Update()
        {
            if (disposed) return;
            link.Pump();
            if (key.Length == 0)
            {
                if (!link.Ready) return;
                Start();
            }
            if (!link.Ready || link.RoomId != key) throw new IOException("双人房连接已变更。");
            if ((Current == null && clock.Seconds - openedAt > 40) || (Pending && clock.Seconds - sentAt > 20))
                throw new IOException("双人房应答超时。");
            for (int i = 0; i < 12 && link.TryReceive(out var packet); i++)
            {
                if (link.IsHost) ReceiveRequest(packet);
                else ReceiveFrame(packet);
                if (disposed) return;
            }
            if (room == null) return;
            room.Tick();
            while (seats[1].Frames.Count > 0) link.Send(seats[1].Frames.Dequeue());
            while (seats[0].Frames.Count > 0) ReceiveFrame(seats[0].Frames.Dequeue());
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Received = null;
            room?.Close();
            link.Dispose();
        }
    }
}
