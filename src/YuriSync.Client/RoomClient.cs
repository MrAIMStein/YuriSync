using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using YuriSync.Core;

namespace YuriSync.Client
{
    public interface IJsonCodec
    {
        string Encode(object data);
        T Decode<T>(string json);
    }

    public enum Receipt { Joined, Update, Applied, Rejected, Conflict, OutOfOrder, Finished }

    public sealed class Snapshot<T>
    {
        public MotionFrame Motion { get; set; }
        public int Seat { get; set; } = -1;
        public long Sequence { get; set; }
        public long Next { get; set; }
        public double Time { get; set; }
        public long Version { get; set; }
        public Receipt Status { get; set; }
        public bool Duplicate { get; set; }
        public bool Finished { get; set; }
        public T View { get; set; }
    }

    /// <summary>按完整消息收发。实时消息可过期，流式传输也可以提供更强的有序保证。</summary>
    public enum Delivery { Reliable, Realtime }

    public interface IRoomLink : IDisposable
    {
        bool Ended { get; }
        void Send(byte[] payload, Delivery delivery);
        bool TryReceive(out byte[] payload, out double receivedAt, out Delivery delivery);
    }

    public interface IMeasuredLink
    {
        double RttMs { get; }
    }

    public delegate IRoomLink RoomLinkFactory(int port, byte[] hello, Stopwatch clock);

    /// <summary>主线程负责 Poll、Submit 和 Dispose。每次重连独立创建链路，保留尚未确认的可靠操作。</summary>
    public sealed class RoomClient<T> : IDisposable
    {
        private const int MaxInput = 256 * 1024, MaxOutput = 16 * 1024;
        private const double ConnectSeconds = 6, ReceiptSeconds = 6;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly IJsonCodec codec;
        private readonly byte[] hello;
        private readonly int port;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly RoomLinkFactory connect;
        private IRoomLink link;
        private byte[] pending;
        private long sequence, lastTick = -1;
        public NetworkStats Stats { get; } = new NetworkStats();
        private void Send(byte[] payload, Delivery mode)
        {
            link.Send(payload, mode);
            Stats.Count(true, mode == Delivery.Realtime, payload.Length);
        }
        private double nextConnect, expires, receivedAt;
        private bool disposed;
        public Snapshot<T> Current { get; private set; }
        public bool Connected { get; private set; }
        public bool Pending => pending != null;
        public int Joins { get; private set; }
        public event Action<MotionFrame> Moved;

        public bool Move(MotionInput input)
        {
            if (disposed || !Connected || Current.Finished || !input.Valid()) return false;
            Send(Pack(new { Sequence = 0, Input = input }), input.Jump ? Delivery.Reliable : Delivery.Realtime);
            return true;
        }
        public double ServerTime => Current == null ? 0 : Current.Time + Math.Max(0, Now - receivedAt);
        private double Now => clock.Elapsed.TotalSeconds;

        public RoomClient(IJsonCodec codec, int port, string match, int round, int attempt,
            string player, string ticket)
            : this(codec, port, match, round, attempt, player, ticket, null) { }

        public RoomClient(IJsonCodec codec, int port, string match, int round, int attempt,
            string player, string ticket, RoomLinkFactory factory)
        {
            connect = factory ?? ((p, first, timer) => new TcpLink(p, first, timer));
            this.codec = codec ?? throw new ArgumentNullException(nameof(codec));
            if (port < 1 || port > 65535 || string.IsNullOrWhiteSpace(match) || match.Length > 128 ||
                round < 1 || attempt < 1 || string.IsNullOrWhiteSpace(player) || string.IsNullOrWhiteSpace(ticket))
                throw new ArgumentException("房间或入场信息无效。");
            this.port = port;
            hello = Pack(new { Protocol = 1, Match = match, Round = round, Attempt = attempt,
                Player = player, Ticket = ticket });
        }

        private byte[] Pack(object message)
        {
            string json = codec.Encode(message);
            int size = Utf8.GetByteCount(json);
            if (size <= 0 || size > MaxOutput) throw new InvalidDataException("请求大小超出范围。");
            return Utf8.GetBytes(json);
        }

        public bool Submit<TAction>(TAction action)
        {
            if (action == null || !Connected || Pending || Current.Finished || disposed) return false;
            sequence = Current.Next;
            pending = Pack(new RoomCommand<TAction> { Sequence = sequence, Action = action });
            expires = Now + ReceiptSeconds;
            Send(pending, Delivery.Reliable);
            return true;
        }

        // 未完成的操作保留原始字节。接管后服务端的 Next 决定补发或取回上次回执。
        public void Reconnect()
        {
            link?.Dispose();
            link = null;
            Connected = false;
            nextConnect = Now + .45;
        }

        public bool Poll(out Snapshot<T> frame)
        {
            frame = null;
            if (disposed) return false;
            if (link == null)
            {
                if (Now < nextConnect || (Current?.Finished == true && !Pending)) return false;
                link = connect(port, hello, clock);
                expires = Now + ConnectSeconds;
            }
            Snapshot<T> incoming;
            double arrival;
            for (int i = 0; ; i++)
            {
                if (i == 16 || !link.TryReceive(out var data, out arrival, out var delivery))
                {
                    if (link is IMeasuredLink timed) Stats.RttMs = timed.RttMs;
                    if (link.Ended || ((!Connected || Pending) && Now >= expires)) Reconnect();
                    return false;
                }
                if (data == null || data.Length == 0 || data.Length > MaxInput || disposed)
                    throw new InvalidDataException("服务端消息大小异常。");
                Stats.Count(false, delivery == Delivery.Realtime, data.Length);
                if (link is IMeasuredLink measured) Stats.RttMs = measured.RttMs;
                incoming = codec.Decode<Snapshot<T>>(Utf8.GetString(data));
                if (incoming?.Motion == null)
                {
                    if (delivery != Delivery.Reliable) throw new InvalidDataException("局面或回执需要可靠通道。");
                    break;
                }
                // 不同通道没有先后保证，尚未取得本席的权威快照时不能消费位置。
                if (!Connected && delivery == Delivery.Realtime) continue;
                if (!Connected || incoming.Motion.Seat != Current.Seat || incoming.Motion.Tick < 0)
                    throw new InvalidDataException("移动帧与当前席位不符。");
                if (incoming.Motion.Tick <= lastTick) { Stats.StaleFrames++; continue; }
                lastTick = incoming.Motion.Tick;
                Moved?.Invoke(incoming.Motion);
                if (!Connected) return false;
            }
            if (incoming == null || incoming.View == null || incoming.Seat < 0 || incoming.Next < 1 ||
                incoming.Time < 0 || !double.IsFinite(incoming.Time) || incoming.Version < 0 ||
                (Current != null && (incoming.Seat != Current.Seat || incoming.Version < Current.Version ||
                    incoming.Time < Current.Time || incoming.Next < Current.Next)))
                throw new InvalidDataException("服务端快照与当前席位或进度不符。");

            if (!Connected)
            {
                if (incoming.Status != Receipt.Joined || incoming.Sequence != 0)
                    throw new InvalidDataException("缺少入场快照。");
                if (Pending)
                {
                    if (incoming.Next != sequence && incoming.Next != sequence + 1)
                        throw new InvalidDataException("无法确认上一次操作。");
                    Send(pending, Delivery.Reliable);
                    expires = Now + ReceiptSeconds;
                }
                Connected = true;
                if (Joins++ > 0) Stats.Reconnects++;
                lastTick = -1;
            }
            else if (incoming.Sequence != 0)
            {
                if (!Pending || incoming.Sequence != sequence || incoming.Next != sequence + 1 ||
                    (incoming.Status != Receipt.Applied && incoming.Status != Receipt.Rejected &&
                     incoming.Status != Receipt.Finished))
                    throw new InvalidDataException("操作与服务端回执不一致。");
                pending = null;
            }
            else if (incoming.Status != Receipt.Update) throw new InvalidDataException("无效的房间通知。");

            receivedAt = arrival;
            Current = frame = incoming;
            return true;
        }

        public void Dispose()
        {
            disposed = true;
            Reconnect();
            pending = null;
        }

        // 每个物理连接独享一条有限收件队列。旧任务不能把迟到的消息写到新连接。
        private sealed class TcpLink : IRoomLink
        {
            private readonly TcpClient socket = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            public readonly ConcurrentQueue<(byte[] Data, double At)> Queue = new ConcurrentQueue<(byte[], double)>();
            private volatile bool ended;
            public bool Ended => ended;
            private NetworkStream stream;
            private Task writing = Task.CompletedTask;
            private int backlog;

            public TcpLink(int port, byte[] hello, Stopwatch clock)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await socket.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
                        stream = socket.GetStream();
                        var packet = Frame(hello);
                        await stream.WriteAsync(packet, 0, packet.Length).ConfigureAwait(false);
                        var prefix = new byte[4];
                        while (!Ended)
                        {
                            await Read(prefix).ConfigureAwait(false);
                            int size = IPAddress.NetworkToHostOrder(BitConverter.ToInt32(prefix, 0));
                            if (size < 1 || size > MaxInput || Queue.Count >= 64) break;
                            var data = new byte[size];
                            await Read(data).ConfigureAwait(false);
                            Queue.Enqueue((data, clock.Elapsed.TotalSeconds));
                        }
                    }
                    catch (Exception e) when (IsClosed(e)) { }
                    finally { Dispose(); }
                });
            }

            private static bool IsClosed(Exception e) => e is IOException || e is SocketException ||
                e is ObjectDisposedException || e is InvalidOperationException;

            private async Task Read(byte[] data)
            {
                for (int offset = 0; offset < data.Length;)
                {
                    int n = await stream.ReadAsync(data, offset, data.Length - offset).ConfigureAwait(false);
                    if (n == 0) throw new EndOfStreamException();
                    offset += n;
                }
            }

            private static byte[] Frame(byte[] data)
            {
                var bytes = new byte[data.Length + 4];
                bytes[2] = (byte)(data.Length >> 8);
                bytes[3] = (byte)data.Length;
                Buffer.BlockCopy(data, 0, bytes, 4, data.Length);
                return bytes;
            }

            public bool TryReceive(out byte[] payload, out double receivedAt, out Delivery delivery)
            {
                delivery = Delivery.Reliable;
                bool found = Queue.TryDequeue(out var item);
                payload = item.Data;
                receivedAt = item.At;
                return found;
            }

            public void Send(byte[] data, Delivery delivery)
            {
                // 只有主线程排队。可靠操作和高频输入必须按序写入同一个字节流。
                if (Interlocked.Increment(ref backlog) > 32)
                {
                    Dispose();
                    return;
                }
                writing = WriteAfter(writing, Frame(data));
            }

            private async Task WriteAfter(Task previous, byte[] data)
            {
                try
                {
                    await previous.ConfigureAwait(false);
                    if (!Ended) await stream.WriteAsync(data, 0, data.Length).ConfigureAwait(false);
                }
                catch (Exception e) when (IsClosed(e)) { Dispose(); }
                finally { Interlocked.Decrement(ref backlog); }
            }

            public void Dispose()
            {
                ended = true;
                socket.Dispose();
            }
        }
    }
}
