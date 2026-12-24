#if !UNITY_5_3_OR_NEWER || UNITY_EDITOR_WIN || UNITY_STANDALONE || YURISYNC_GNS
using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.InteropServices;
using System.Threading;
using YuriSync.Client;

namespace YuriSync.Gns
{
    public enum GnsEvent { Empty, Connected, Disconnected, Reliable, Realtime }

    /// <summary>默认回环，只绑定显式指定的 IPv4 网卡。每个进程独占一个 GNS 实例，所有函数由同一调用方依次驱动。</summary>
    public sealed class GnsEndpoint : IDisposable
    {
        private const string Library = "YuriSyncGns";
        private const int MaxSize = 256 * 1024 + 128;
        private static int active;
        private bool disposed;
        private readonly byte[] receiveBuffer = new byte[MaxSize];
        public uint Remote { get; }

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ys_gns_open_v2(int server, uint address, int port, out uint peer);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ys_gns_poll(out uint peer, [Out] byte[] buffer, int capacity, out int size);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ys_gns_send(uint peer, [In] byte[] message, int size, int reliable);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ys_gns_close(uint peer);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int ys_gns_stop();

        private GnsEndpoint(int port, bool server, string address)
        {
            if (!IPAddress.TryParse(address, out var ip) || ip.GetAddressBytes().Length != 4 ||
                ip.ToString() != address) throw new ArgumentException("需要 IPv4 地址。", nameof(address));
            var a = ip.GetAddressBytes();
            if (a[0] == 0 || a[0] >= 224) throw new ArgumentException("需要单播地址。", nameof(address));
            uint value = (uint)(a[0] << 24 | a[1] << 16 | a[2] << 8 | a[3]);
            if (port < 1 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
            if (Interlocked.CompareExchange(ref active, 1, 0) != 0)
                throw new InvalidOperationException("进程已有 GNS 端点。");
            try
            {
                int code = ys_gns_open_v2(server ? 1 : 0, value, port, out var peer);
                if (code != 1) throw new IOException($"无法启动本机 GNS 端点，返回码 {code}。");
                Remote = peer;
            }
            catch { Volatile.Write(ref active, 0); throw; }
        }

        public static GnsEndpoint Listen(int port, string address = "127.0.0.1") => new GnsEndpoint(port, true, address);
        public static GnsEndpoint Connect(int port, string address = "127.0.0.1") => new GnsEndpoint(port, false, address);

        public GnsEvent Poll(out uint peer, out byte[] bytes)
        {
            if (disposed) throw new ObjectDisposedException(nameof(GnsEndpoint));
            int kind = ys_gns_poll(out peer, receiveBuffer, receiveBuffer.Length, out int size);
            if (kind < 0 || kind > (int)GnsEvent.Realtime || size < 0 || size > MaxSize)
                throw new IOException($"GNS 接收失败，返回码 {kind}。");
            bytes = size == 0 ? Array.Empty<byte>() : new byte[size];
            if (size != 0) Buffer.BlockCopy(receiveBuffer, 0, bytes, 0, size);
            return (GnsEvent)kind;
        }

        public bool Send(uint peer, byte[] bytes, Delivery delivery)
        {
            if (disposed) throw new ObjectDisposedException(nameof(GnsEndpoint));
            if (bytes == null || bytes.Length == 0 || bytes.Length > MaxSize)
                throw new ArgumentException("消息长度超出范围。");
            int result = ys_gns_send(peer, bytes, bytes.Length, delivery == Delivery.Reliable ? 1 : 0);
            // 实时队列拥塞允许丢包，可靠消息的失败仍交由会话恢复。
            return result == 1 || (delivery == Delivery.Realtime && result == 25);
        }

        public void Close(uint peer)
        {
            if (!disposed) ys_gns_close(peer);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { ys_gns_stop(); }
            finally { Volatile.Write(ref active, 0); }
        }
    }

    /// <summary>每席独立的随机凭证，由可信启动器发放。连接挑战、方向和通道均作为系统 AES-GCM 的附加认证数据。</summary>
    public sealed class GnsProtection
    {
        public const int Overhead = 36, HandleSize = 32;
        private readonly byte[] challenge, key;
        private readonly bool server;
        private readonly long[] sent = new long[2], received = new long[2];

        [DllImport("YuriSyncGns", CallingConvention = CallingConvention.Cdecl)]
        private static extern int ys_gns_protect(int encrypt, [In] byte[] secret, [In] byte[] nonce,
            [In] byte[] aad, int aadSize, [In] byte[] input, int size, [Out] byte[] output, [In, Out] byte[] tag);

        public static byte[] RandomBytes(int size)
        {
            var data = new byte[size];
            using var generator = RandomNumberGenerator.Create();
            generator.GetBytes(data);
            return data;
        }

        // 公开索引用于快速选择本场的席位密钥，不是入场证明。
        public static byte[] Handle(string ticket)
        {
            using var hash = SHA256.Create();
            return hash.ComputeHash(Encoding.UTF8.GetBytes("ys2-seat/" + ticket));
        }

        public GnsProtection(string ticket, byte[] challenge, bool server)
        {
            if (ticket == null || ticket.Length < 48 || ticket.Length > 256 || challenge?.Length != 32)
                throw new ArgumentException("需要独立随机的入场凭证及连接挑战。");
            this.server = server;
            this.challenge = (byte[])challenge.Clone();
            using var mac = new HMACSHA256(Encoding.UTF8.GetBytes(ticket));
            key = mac.ComputeHash(this.challenge);
        }

        private byte[] Aad(bool fromServer, Delivery mode, long sequence)
        {
            var bytes = new byte[41];
            Buffer.BlockCopy(challenge, 0, bytes, 0, 32);
            bytes[32] = (byte)((fromServer ? 2 : 0) | (int)mode);
            Buffer.BlockCopy(BitConverter.GetBytes(sequence), 0, bytes, 33, 8);
            return bytes;
        }

        public byte[] Seal(byte[] data, Delivery mode, byte[] handle = null)
        {
            if (data == null || data.Length < 1 || data.Length > 262144 ||
                (handle != null && handle.Length != HandleSize)) throw new InvalidDataException("发送长度错误。");
            long number = checked(++sent[(int)mode]);
            var aad = Aad(server, mode, number);
            var nonce = RandomBytes(12);
            var tag = new byte[16];
            var encrypted = new byte[data.Length];
            if (ys_gns_protect(1, key, nonce, aad, aad.Length, data, data.Length, encrypted, tag) != 1)
                throw new IOException("系统消息保护失败。");
            int offset = handle == null ? 0 : HandleSize;
            var result = new byte[offset + Overhead + data.Length];
            if (handle != null) Buffer.BlockCopy(handle, 0, result, 0, offset);
            Buffer.BlockCopy(aad, 33, result, offset, 8);
            Buffer.BlockCopy(nonce, 0, result, offset + 8, 12);
            Buffer.BlockCopy(tag, 0, result, offset + 20, 16);
            Buffer.BlockCopy(encrypted, 0, result, offset + Overhead, data.Length);
            return result;
        }

        // 可靠队列不能跳号。实时队列只保留最新进度，迟到的帧不会刷新活跃时间。
        public bool Open(byte[] packet, Delivery mode, out byte[] data, bool first = false)
        {
            int offset = first ? HandleSize : 0;
            int size = packet.Length - offset - Overhead;
            if (size < 1 || size > 262144) throw new InvalidDataException("受保护消息长度错误。");
            long number = BitConverter.ToInt64(packet, offset);
            ref long last = ref received[(int)mode];
            data = null;
            if (mode == Delivery.Realtime && number <= last) return false;
            if (number < 1 || (mode == Delivery.Reliable && number != last + 1))
                throw new InvalidDataException("消息序号不连续。");
            var aad = Aad(!server, mode, number);
            var nonce = new byte[12];
            var tag = new byte[16];
            var body = new byte[size];
            Buffer.BlockCopy(packet, offset + 8, nonce, 0, 12);
            Buffer.BlockCopy(packet, offset + 20, tag, 0, 16);
            Buffer.BlockCopy(packet, offset + Overhead, body, 0, size);
            data = new byte[size];
            if (ys_gns_protect(0, key, nonce, aad, aad.Length, body, size, data, tag) != 1)
                throw new InvalidDataException("消息认证失败。");
            last = number;
            return true;
        }
    }

    public sealed class GnsRoomLink : IRoomLink, IMeasuredLink
    {
        private readonly GnsEndpoint endpoint;
        private readonly Stopwatch clock;
        private readonly byte[] hello;
        private readonly string ticket;
        private GnsProtection protection;
        private double lastPong, nextPing;
        private long pingId;
        public bool Ended { get; private set; }
        public double RttMs { get; private set; } = -1;

        public GnsRoomLink(int port, byte[] first, Stopwatch timer, string ticket, string address = "127.0.0.1")
        {
            clock = timer ?? throw new ArgumentNullException(nameof(timer));
            hello = first ?? throw new ArgumentNullException(nameof(first));
            this.ticket = ticket;
            endpoint = GnsEndpoint.Connect(port, address);
        }

        public void Send(byte[] payload, Delivery delivery)
        {
            if (Ended || protection == null) return;
            if (!endpoint.Send(endpoint.Remote, protection.Seal(payload, delivery), delivery)) Ended = true;
        }

        public bool TryReceive(out byte[] payload, out double receivedAt, out Delivery delivery)
        {
            payload = null;
            receivedAt = 0;
            delivery = Delivery.Reliable;
            for (int i = 0; !Ended && i < 64; i++)
            {
                double now = clock.Elapsed.TotalSeconds;
                if (protection != null && now - lastPong > 10) { Ended = true; break; }
                if (protection != null && now >= nextPing)
                {
                    var ping = new byte[9];
                    pingId = clock.Elapsed.Ticks;
                    Buffer.BlockCopy(BitConverter.GetBytes(pingId), 0, ping, 1, 8);
                    Send(ping, Delivery.Reliable);
                    nextPing = now + 2;
                }
                var kind = endpoint.Poll(out uint peer, out var bytes);
                if (kind == GnsEvent.Empty) return false;
                if (peer != endpoint.Remote) throw new InvalidDataException("非当前连接的消息。");
                if (kind == GnsEvent.Disconnected) { Ended = true; break; }
                if (kind == GnsEvent.Connected) continue;
                delivery = kind == GnsEvent.Realtime ? Delivery.Realtime : Delivery.Reliable;
                if (protection == null)
                {
                    if (delivery != Delivery.Reliable || bytes.Length != 32) throw new InvalidDataException("入场挑战无效。");
                    protection = new GnsProtection(ticket, bytes, false);
                    var auth = protection.Seal(hello, Delivery.Reliable, GnsProtection.Handle(ticket));
                    if (!endpoint.Send(peer, auth, Delivery.Reliable)) Ended = true;
                    lastPong = now;
                    continue;
                }
                if (!protection.Open(bytes, delivery, out var body)) continue;
                if (body[0] == 0)
                {
                    if (delivery != Delivery.Reliable || body.Length != 9) throw new InvalidDataException("心跳格式错误。");
                    long stamp = BitConverter.ToInt64(body, 1);
                    if (stamp > 0 && stamp <= pingId)
                    {
                        RttMs = (clock.Elapsed.Ticks - stamp) / (double)TimeSpan.TicksPerMillisecond;
                        lastPong = now;
                    }
                    continue;
                }
                receivedAt = now;
                payload = body;
                return true;
            }
            return false;
        }

        public void Dispose()
        {
            Ended = true;
            endpoint.Dispose();
        }
    }
}
#endif
