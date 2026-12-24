#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace YuriSync.Core
{
    /// <summary>
    /// 每桌一把锁，锁内读取单调时钟并生成快照。多个房间互不等待。
    /// 每个席位最多有一次待确认操作，断线保留最近一次回执和序号水位。
    /// </summary>
    public sealed class Room<TAction, TView> where TAction : notnull
    {
        private sealed class Slot
        {
            public readonly SeatGrant Grant;
            public IPeer<TView>? Peer;
            public bool Revoked;
            public long Next = 1;
            public TAction Last = default!;
            public Status LastStatus;
            public Slot(SeatGrant grant) => Grant = grant;
        }

        private readonly object gate = new();
        private readonly IClock clock;
        private readonly IWorld<TAction, TView> world;
        private readonly Slot[] slots;
        private double lastTime;
        private bool closed;
        public RoomKey Key { get; }

        public Room(RoomKey key, IEnumerable<SeatGrant> grants,
            IWorld<TAction, TView> world, IClock? clock = null)
        {
            if (string.IsNullOrEmpty(key.Match)) throw new ArgumentException("缺少房间标识。");
            this.world = world ?? throw new ArgumentNullException(nameof(world));
            this.clock = clock ?? new MonotonicClock();
            Key = key;
            slots = grants.Select(g => new Slot(g ?? throw new ArgumentException("缺少席位。"))).ToArray();
            if (slots.Length == 0 || slots.Select(s => s.Grant.Player).Distinct().Count() != slots.Length ||
                slots.Select(s => s.Grant.Ticket).Distinct().Count() != slots.Length)
                throw new ArgumentException("席位名册为空或身份重复。");
        }

        public int Join(string player, string ticket, IPeer<TView> peer)
        {
            if (peer == null) throw new ArgumentNullException(nameof(peer));
            lock (gate)
            {
                if (closed || slots.Any(s => ReferenceEquals(s.Peer, peer))) return -1;
                int seat = Array.FindIndex(slots, s => s.Grant.Player == player && s.Grant.Ticket == ticket);
                if (seat < 0 || slots[seat].Revoked) return -1;
                double now = Step();
                var slot = slots[seat];
                var old = slot.Peer;
                // 持有效凭证恢复连接。替换连接不触发离席，旧连接后到的消息和离席均失效。
                if (old == null && !world.Finished) world.Connected(seat, now);
                slot.Peer = peer;
                old?.Close();
                if (world is IMotionWorld moving) moving.ResetInput(seat);
                Send(seat, now, Status.Joined);
                SendMotion(seat);
                if (old == null && !world.Finished) Publish(now, seat);
                return seat;
            }
        }

        private bool Owns(int seat, IPeer<TView> peer) =>
            !closed && peer != null && (uint)seat < (uint)slots.Length && ReferenceEquals(slots[seat].Peer, peer);

        public void Leave(int seat, IPeer<TView> peer)
        {
            lock (gate)
            {
                if (!Owns(seat, peer)) return;
                double now = Step();
                slots[seat].Peer = null;
                if (world is IMotionWorld moving) moving.ResetInput(seat);
                if (world.Finished) return;
                world.Disconnected(seat, now);
                Publish(now);
            }
        }

        /// <summary>
        /// 永久撤销本房间内的一个席位。与连接、输入及结算按同一把锁排序。
        /// 首次撤销后可同步更新玩法状态，回调不可阻塞或重入房间。重复请求不再触发回调。
        /// </summary>
        public bool Revoke(int seat, Action<int, double>? onRevoked = null)
        {
            lock (gate)
            {
                if (closed || (uint)seat >= (uint)slots.Length) return false;
                var slot = slots[seat];
                if (slot.Revoked) return true;
                double now = Step();
                if (world.Finished) return false;
                slot.Revoked = true;
                var peer = slot.Peer;
                slot.Peer = null;
                peer?.Close();
                if (world is IMotionWorld moving) moving.ResetInput(seat);
                if (peer != null) world.Disconnected(seat, now);
                onRevoked?.Invoke(seat, now);
                Publish(now);
                return true;
            }
        }

        public bool Revoke(string player, Action<int, double>? onRevoked = null) =>
            Revoke(Array.FindIndex(slots, slot => slot.Grant.Player == player), onRevoked);

        public bool Submit(int seat, IPeer<TView> peer, long sequence, TAction action)
        {
            lock (gate)
            {
                if (!Owns(seat, peer) || action is null) return false;
                double now = Step();
                var slot = slots[seat];
                if (sequence > 0 && sequence == slot.Next - 1)
                {
                    bool same = EqualityComparer<TAction>.Default.Equals(slot.Last, action);
                    Send(seat, now, same ? slot.LastStatus : Status.Conflict, sequence, same);
                }
                else if (sequence != slot.Next || sequence == long.MaxValue)
                    Send(seat, now, Status.OutOfOrder, sequence);
                else
                {
                    long version = world.Version;
                    bool finished = world.Finished;
                    slot.LastStatus = finished ? Status.Finished :
                        world.Apply(seat, action, now) ? Status.Applied : Status.Rejected;
                    slot.Last = action;
                    slot.Next++;
                    Send(seat, now, slot.LastStatus, sequence);
                    if (world.Version != version || world.Finished != finished) Publish(now, seat);
                }
                return true;
            }
        }

        public bool SubmitMotion(int seat, IPeer<TView> peer, MotionInput input)
        {
            lock (gate)
            {
                if (!Owns(seat, peer) || !(world is IMotionWorld moving) || !input.Valid()) return false;
                Step();
                if (!world.Finished) moving.Input(seat, input);
                return true;
            }
        }

        private void SendMotion(int seat)
        {
            if (!world.Finished && world is IMotionWorld moving && slots[seat].Peer is IMotionPeer peer)
                peer.PostMotion(moving.Motion(seat));
        }

        public void Tick()
        {
            lock (gate)
            {
                if (!closed && !world.Finished) Step();
            }
        }

        private double Step()
        {
            double now = clock.Seconds;
            if (now < lastTime || double.IsNaN(now) || double.IsInfinity(now))
                throw new InvalidOperationException("房间时钟必须单调递增。");
            lastTime = now;
            if (!world.Finished)
            {
                long version = world.Version;
                var moving = world as IMotionWorld;
                long motionVersion = moving?.MotionVersion ?? 0;
                world.Advance(now);
                if (world.Version != version || world.Finished) Publish(now);
                if (moving != null && motionVersion != moving.MotionVersion)
                    for (int i = 0; i < slots.Length; i++) SendMotion(i);
            }
            return now;
        }

        private void Publish(double now, int except = -1)
        {
            for (int seat = 0; seat < slots.Length; seat++)
                if (seat != except && slots[seat].Peer != null) Send(seat, now, Status.Update);
        }

        private void Send(int seat, double now, Status status, long sequence = 0, bool duplicate = false)
        {
            var slot = slots[seat];
            slot.Peer!.Post(new Frame<TView>
            {
                Seat = seat, Time = now, Version = world.Version, Sequence = sequence, Next = slot.Next,
                Status = status, Duplicate = duplicate, Finished = world.Finished, View = world.View(seat)
            });
        }

        public void Close()
        {
            lock (gate)
            {
                if (closed) return;
                closed = true;
                foreach (var slot in slots)
                {
                    var peer = slot.Peer;
                    slot.Peer = null;
                    peer?.Close();
                }
            }
        }
    }
}
