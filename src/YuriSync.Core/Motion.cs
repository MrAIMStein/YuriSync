#nullable enable
using System;
using System.Collections.Generic;

namespace YuriSync.Core
{
    /// <summary>客户端只报告移动意图。序号独立于可靠玩法操作，不接受位置、速度或经过的时间。</summary>
    public struct MotionInput
    {
        public long Number { get; set; }
        public float X { get; set; }
        public float Z { get; set; }
        public float Yaw { get; set; }
        public bool Jump { get; set; }
        // 实时附带数据只投递一次。方向保持和本地预测都不得重复消费。
        public const int MaxPayload = 2048;
        public byte[]? Payload { get; set; }
        public bool Valid() => Number > 0 && Number < long.MaxValue && Math.Abs(X) <= 1 &&
            Math.Abs(Z) <= 1 && Math.Abs(Yaw) <= 360 && (Payload == null || Payload.Length <= MaxPayload);
    }

    public struct MotionPose
    {
        public int Seat { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public float Yaw { get; set; }
        public float Vertical { get; set; }
        public bool Grounded { get; set; }

        public static MotionPose Between(MotionPose a, MotionPose b, float t)
        {
            t = Math.Max(0, Math.Min(1, t));
            float angle = (b.Yaw - a.Yaw) % 360;
            if (angle > 180) angle -= 360;
            if (angle < -180) angle += 360;
            b.X = a.X + (b.X - a.X) * t;
            b.Y = a.Y + (b.Y - a.Y) * t;
            b.Z = a.Z + (b.Z - a.Z) * t;
            b.Yaw = a.Yaw + angle * t;
            b.Vertical = a.Vertical + (b.Vertical - a.Vertical) * t;
            if (t < 1) b.Grounded = a.Grounded;
            return b;
        }
    }

    /// <summary>由服务端按席位过滤。Ack 只确认已经用于模拟或已过期的输入。</summary>
    public sealed class MotionFrame
    {
        public long Tick { get; set; }
        public long Ack { get; set; }
        public int Seat { get; set; }
        public string Map { get; set; } = "";
        public MotionPose[] Poses { get; set; } = Array.Empty<MotionPose>();
        public int[] Open { get; set; } = Array.Empty<int>();
        public int Interactions { get; set; }
        public int Nearby { get; set; } = -1;
        public const int MaxPayload = 16 * 1024;
        private byte[]? payload;
        public byte[]? Payload
        {
            get => payload;
            set => payload = value != null && value.Length > MaxPayload
                ? throw new ArgumentOutOfRangeException(nameof(value)) : value;
        }
    }

    /// <summary>选择性接入连续输入。与 IWorld 的回调共用同一个房间锁。</summary>
    public interface IMotionWorld
    {
        long MotionVersion { get; }
        void Input(int seat, MotionInput input);
        void ResetInput(int seat);
        MotionFrame Motion(int seat);
    }

    public interface IMotionPeer
    {
        void PostMotion(MotionFrame frame);
    }

    /// <summary>每步只消费最新方向，合并单次跳跃。客户端大量发包不会增加模拟次数。</summary>
    public sealed class MotionInbox
    {
        private readonly int holdTicks;
        private MotionInput latest;
        private int idle;
        private long lastJump;
        public long Ack { get; private set; }

        public MotionInbox(int holdTicks = 8)
        {
            if (holdTicks < 1) throw new ArgumentOutOfRangeException(nameof(holdTicks));
            this.holdTicks = holdTicks;
        }

        public bool Accept(MotionInput input)
        {
            if (!input.Valid() || input.Number - Ack > 256) return false;
            // 可靠跳跃可能被较新的方向包抢先送达。只补一次跳跃，不回滚朝向或确认号。
            if (input.Number <= latest.Number)
            {
                if (!input.Jump || input.Number <= lastJump || latest.Number - input.Number >= holdTicks) return false;
                lastJump = input.Number;
                latest.Jump = true;
                return true;
            }
            if (input.Jump) lastJump = input.Number;
            input.Jump |= latest.Jump;
            latest = input;
            idle = 0;
            return true;
        }

        public MotionInput Consume()
        {
            Ack = latest.Number;
            var result = latest;
            latest.Jump = false;
            latest.Payload = null;
            if (++idle >= holdTicks) Reset();
            return result;
        }

        public void Reset()
        {
            Ack = latest.Number;
            lastJump = Ack;
            latest = new MotionInput { Number = Ack, Yaw = latest.Yaw };
            idle = 0;
        }
    }

    /// <summary>每次收到权威位置后，从该位置重放尚未确认的本地输入。断线后丢弃旧连接历史。</summary>
    public sealed class MotionPredictor
    {
        private readonly Queue<MotionInput> pending = new Queue<MotionInput>();
        private long lastAck;
        public long Sent { get; private set; }
        public int Pending => pending.Count;

        public void Reset(long acknowledged)
        {
            if (acknowledged < 0 || acknowledged == long.MaxValue) throw new ArgumentOutOfRangeException(nameof(acknowledged));
            pending.Clear();
            Sent = lastAck = acknowledged;
        }

        public MotionInput Record(float x, float z, float yaw, bool jump)
        {
            var input = new MotionInput { Number = Sent + 1, X = x, Z = z, Yaw = yaw, Jump = jump };
            if (!input.Valid()) throw new ArgumentException("无效移动输入。");
            if (pending.Count == 90) throw new InvalidOperationException("移动确认超时，需重新接入。");
            Sent = input.Number;
            pending.Enqueue(input);
            return input;
        }

        public void Reconcile(long acknowledged, Action<MotionInput> simulate)
        {
            if (acknowledged < lastAck || acknowledged > Sent) throw new InvalidOperationException("移动确认超出已发送范围。");
            lastAck = acknowledged;
            while (pending.Count != 0 && pending.Peek().Number <= acknowledged) pending.Dequeue();
            foreach (var item in pending) simulate(item);
        }
    }

    /// <summary>同一房间的远端角色共用播放时钟。接收时间和渲染时间均取本机单调时钟，单位为秒。</summary>
    public sealed class MotionPlayback
    {
        private readonly int rate, interval;
        private long latest;
        private double arrival, sampled, cursor, jitter;
        private bool started;
        public double DelayTicks => interval * 1.5 + Math.Min(2.0 * interval, jitter * 1.6);

        public MotionPlayback(int tickRate, int snapshotTicks)
        {
            if (tickRate < 1) throw new ArgumentOutOfRangeException(nameof(tickRate));
            if (snapshotTicks < 1) throw new ArgumentOutOfRangeException(nameof(snapshotTicks));
            rate = tickRate;
            interval = snapshotTicks;
        }

        public void Reset()
        {
            started = false;
            jitter = 0;
        }

        public void Observe(long tick, double seconds)
        {
            if (started && tick <= latest) return;
            if (!started)
            {
                sampled = seconds;
                cursor = tick - DelayTicks;
                started = true;
            }
            else
            {
                // 限制单次卡顿对缓冲长度的影响，同时计入整帧丢失和同帧集中送达。
                seconds = Math.Max(arrival, seconds);
                double gap = Math.Abs((seconds - arrival) * rate - interval);
                jitter += (Math.Min(3.0 * interval, gap) - jitter) * .125;
            }
            latest = tick;
            arrival = seconds;
        }

        public double Sample(double seconds)
        {
            if (!started) throw new InvalidOperationException("尚未收到位置帧。");
            double elapsed = Math.Max(0, seconds - sampled) * rate;
            sampled = Math.Max(seconds, sampled);
            double target = latest + Math.Max(0, seconds - arrival) * rate - DelayTicks;
            double error = target - (cursor + elapsed);
            // 小幅变速消化抖动，不因晚到的包回拨。长时间停顿后丢弃旧积压。
            double step = elapsed * (1 + Math.Max(-.12, Math.Min(.12, .08 * error)));
            cursor = Math.Min(latest, error > 4.0 * interval ? target : cursor + step);
            return cursor;
        }
    }

    /// <summary>远端插值按服务端时间步采样。缺帧时停在最新已知位置，不穿越未知障碍。</summary>
    public sealed class MotionTrack
    {
        private readonly List<(long Tick, MotionPose Pose)> samples = new List<(long, MotionPose)>();
        public int Count => samples.Count;
        public void Clear() => samples.Clear();
        public void Push(long tick, MotionPose pose)
        {
            if (samples.Count != 0 && tick <= samples[samples.Count - 1].Tick) return;
            if (samples.Count == 16) samples.RemoveAt(0);
            samples.Add((tick, pose));
        }

        public MotionPose Sample(double tick)
        {
            if (samples.Count == 0) throw new InvalidOperationException("还没有远端位置。");
            for (int i = 1; i < samples.Count; i++)
            {
                var a = samples[i - 1];
                var b = samples[i];
                if (tick <= b.Tick)
                    return MotionPose.Between(a.Pose, b.Pose, (float)((tick - a.Tick) / (b.Tick - a.Tick)));
            }
            return samples[samples.Count - 1].Pose;
        }
    }
}
