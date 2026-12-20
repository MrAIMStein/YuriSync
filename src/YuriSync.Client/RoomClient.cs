using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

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

    /// <summary>只允许本机或隧道。主线程负责 Poll、Submit 和 Dispose。网络线程只收发字节。</summary>
    public sealed class RoomClient<T> : IDisposable
    {
        private const int MaxInput = 256 * 1024, MaxOutput = 16 * 1024;
        private const double ConnectSeconds = 6, ReceiptSeconds = 6;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly IJsonCodec codec;
        private readonly byte[] hello;
        private readonly int port;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private Link link;
        private byte[] pending;
        private long sequence;
        private double nextConnect, expires, receivedAt;
        private bool disposed;
        public Snapshot<T> Current { get; private set; }
        public bool Connected { get; private set; }
        public bool Pending => pending != null;
        public int Joins { get; private set; }
        public double ServerTime => Current == null ? 0 : Current.Time + Math.Max(0, Now - receivedAt);
        private double Now => clock.Elapsed.TotalSeconds;

        public RoomClient(IJsonCodec codec, int port, string match, int round, int attempt,
            string player, string ticket)
        {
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
            var packet = new byte[size + 4];
            packet[2] = (byte)(size >> 8);
            packet[3] = (byte)size;
            Utf8.GetBytes(json, 0, json.Length, packet, 4);
            return packet;
        }

        public bool Submit<TAction>(TAction action)
        {
            if (action == null || !Connected || Pending || Current.Finished || disposed) return false;
            sequence = Current.Next;
            pending = Pack(new { Sequence = sequence, Action = action });
            expires = Now + ReceiptSeconds;
            link.Send(pending);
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
                link = new Link(port, hello, clock);
                expires = Now + ConnectSeconds;
            }
            if (!link.Queue.TryDequeue(out var item))
            {
                if (link.Ended || ((!Connected || Pending) && Now >= expires)) Reconnect();
                return false;
            }
            var incoming = codec.Decode<Snapshot<T>>(Utf8.GetString(item.Data));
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
                    link.Send(pending);
                    expires = Now + ReceiptSeconds;
                }
                Connected = true;
                Joins++;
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

            receivedAt = item.At;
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
        private sealed class Link : IDisposable
        {
            private readonly TcpClient socket = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            public readonly ConcurrentQueue<(byte[] Data, double At)> Queue = new ConcurrentQueue<(byte[], double)>();
            public volatile bool Ended;
            private NetworkStream stream;

            public Link(int port, byte[] hello, Stopwatch clock)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await socket.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
                        stream = socket.GetStream();
                        await stream.WriteAsync(hello, 0, hello.Length).ConfigureAwait(false);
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

            public void Send(byte[] data)
            {
                _ = Task.Run(async () =>
                {
                    try { await stream.WriteAsync(data, 0, data.Length).ConfigureAwait(false); }
                    catch (Exception e) when (IsClosed(e)) { Dispose(); }
                });
            }

            public void Dispose()
            {
                Ended = true;
                socket.Dispose();
            }
        }
    }
}
