#nullable enable
using System;
using System.Diagnostics;
namespace YuriSync.Core
{
    /// <summary>重开或晋级会创建新的房间标识，旧连接和操作号均不继承。</summary>
    public readonly struct RoomKey : IEquatable<RoomKey>
    {
        public string Match { get; }
        public int Round { get; }
        public int Attempt { get; }

        public RoomKey(string match, int round = 1, int attempt = 1)
        {
            if (string.IsNullOrWhiteSpace(match) || match.Length > 128 || round < 1 || attempt < 1)
                throw new ArgumentException("比赛标识、局次或重开编号无效。");
            Match = match;
            Round = round;
            Attempt = attempt;
        }

        public bool Equals(RoomKey other) => Match == other.Match && Round == other.Round && Attempt == other.Attempt;
        public override bool Equals(object? obj) => obj is RoomKey key && Equals(key);
        public override int GetHashCode() => HashCode.Combine(Match, Round, Attempt);
    }

    /// <summary>由房间创建者提供。凭证仅用于接入，永不放入响应。</summary>
    public sealed class SeatGrant
    {
        public string Player { get; }
        public string Ticket { get; }

        public SeatGrant(string player, string ticket)
        {
            if (string.IsNullOrWhiteSpace(player) || string.IsNullOrWhiteSpace(ticket))
                throw new ArgumentException("席位需要有效的玩家标识及凭证。");
            Player = player;
            Ticket = ticket;
        }
    }

    public interface IClock
    {
        double Seconds { get; }
    }

    public sealed class MonotonicClock : IClock
    {
        private readonly Stopwatch timer = Stopwatch.StartNew();
        public double Seconds => timer.Elapsed.TotalSeconds;
    }

    /// <summary>
    /// 每个房间独占一个规则实例。Action 必须是不可变值，具有按内容比较的相等语义。
    /// Version 在需要刷新公开局面时改变。隐蔽决策可保持版本不变，仅给操作者回执。
    /// View 只返回指定席位可见的数据。所有调用均按房间串行执行。
    /// </summary>
    public interface IWorld<in TAction, out TView>
    {
        long Version { get; }
        bool Finished { get; }
        void Advance(double now);
        void Connected(int seat, double now);
        void Disconnected(int seat, double now);
        bool Apply(int seat, TAction action, double now);
        TView View(int seat);
    }

    public enum Status
    {
        Joined, Update, Applied, Rejected, Conflict, OutOfOrder, Finished
    }

    /// <summary>回执中的请求序号为 0 表示主动推送。Next 是该席位下一个可用的请求序号。</summary>
    public sealed class Frame<TView>
    {
        public int Seat { get; set; }
        public long Sequence { get; set; }
        public long Next { get; set; }
        public double Time { get; set; }
        public long Version { get; set; }
        public Status Status { get; set; }
        public bool Duplicate { get; set; }
        public bool Finished { get; set; }
        public TView View { get; set; } = default!;
    }

    /// <summary>在返回前冻结快照或序列化。禁止阻塞、回调房间或发起网络等待。积压时关闭该连接。</summary>
    public interface IPeer<TView>
    {
        void Post(Frame<TView> frame);
        void Close();
    }

    /// <summary>房间内的统一操作。正序号用于可靠指令，连续输入使用独立编号。路由和身份由连接提供。</summary>
    public class RoomCommand<T>
    {
        public long Sequence { get; set; } = -1;
        public T Action { get; set; } = default!;
        public MotionInput? Input { get; set; }
    }

    /// <summary>统计应用层负载，不含通道自身的加密与重传开销。</summary>
    public sealed class NetworkStats
    {
        public long SentBytes { get; private set; }
        public long ReceivedBytes { get; private set; }
        public long ReliableSent { get; private set; }
        public long ReliableReceived { get; private set; }
        public long RealtimeSent { get; private set; }
        public long RealtimeReceived { get; private set; }
        public long StaleFrames { get; set; }
        public int Reconnects { get; set; }
        public double RttMs { get; set; } = -1;
        public void Count(bool sending, bool realtime, int size)
        {
            if (sending)
            {
                SentBytes += size;
                if (realtime) RealtimeSent++; else ReliableSent++;
            }
            else
            {
                ReceivedBytes += size;
                if (realtime) RealtimeReceived++; else ReliableReceived++;
            }
        }
    }
}
