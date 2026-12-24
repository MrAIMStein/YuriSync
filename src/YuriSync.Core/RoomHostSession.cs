#nullable enable
using System;
using System.Globalization;

namespace YuriSync.Core
{
    /// <summary>
    /// 普通房在房主进程中运行与比赛服相同的 YuriSync 房间。
    /// 房间层已经验证连接并冻结参赛名单，机器人也占一个席位，旁观者不分配席位。
    /// 这里只接收房主解析出的席位，不接收客户端自报的身份或时间。
    /// </summary>
    public sealed class RoomHostSession<TAction, TView> : IClock, IDisposable where TAction : notnull
    {
        // 回执在房间锁内产生。只缓存各席最新快照，退出锁后再由原房间通道分发。
        private sealed class Seat : IPeer<TView>
        {
            public Frame<TView>? Last { get; private set; }
            public void Post(Frame<TView> frame) => Last = frame;
            public void Close() => Last = null;
        }

        private readonly Room<TAction, TView> room;
        private readonly Seat[] seats;
        private readonly IWorld<TAction, TView> world;
        public double Seconds { get; private set; }
        public long Version => world.Version;

        public RoomHostSession(uint matchId, int count, IWorld<TAction, TView> world, double now)
        {
            if (count < 1 || count > 256) throw new ArgumentOutOfRangeException(nameof(count));
            this.world = world ?? throw new ArgumentNullException(nameof(world));
            Seconds = now;
            seats = new Seat[count];
            var grants = new SeatGrant[count];
            for (int i = 0; i < count; i++)
                grants[i] = new SeatGrant(i.ToString(CultureInfo.InvariantCulture), Guid.NewGuid().ToString("N"));
            room = new Room<TAction, TView>(new RoomKey(matchId == 0 ? Guid.NewGuid().ToString("N") : matchId.ToString(CultureInfo.InvariantCulture)), grants, world, this);
            for (int i = 0; i < count; i++)
            {
                seats[i] = new Seat();
                if (room.Join(grants[i].Player, grants[i].Ticket, seats[i]) != i)
                    throw new InvalidOperationException("普通房参赛席位与名单不符。");
            }
        }

        public TView? View(int seat) => (uint)seat < seats.Length && seats[seat].Last != null
            ? seats[seat].Last!.View : default;

        public bool Tick(double now)
        {
            Seconds = Math.Max(Seconds, now);
            long before = Version;
            room.Tick();
            return before != Version;
        }

        public bool Submit(int seat, TAction action, double now)
        {
            if ((uint)seat >= seats.Length || seats[seat].Last == null) return false;
            Seconds = Math.Max(Seconds, now);
            Seat peer = seats[seat];
            long sequence = peer.Last!.Next;
            return room.Submit(seat, peer, sequence, action) && peer.Last?.Sequence == sequence
                && peer.Last!.Status == Status.Applied;
        }

        public void Dispose() => room.Close();
    }
}
