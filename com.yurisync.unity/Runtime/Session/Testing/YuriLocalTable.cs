#if UNITY_EDITOR || YURISYNC_TESTING
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace YuriSync.Unity.Testing
{
    /// <summary>供编辑器和自动化联测使用的回环通道。只有房主监听，由它为每个新连接分配一个不可复用的席位。</summary>
    internal sealed class YuriLocalTable : IUnityTableLink
    {
        private sealed class Peer : IDisposable
        {
            private readonly TcpClient socket;
            private readonly byte[] prefix = new byte[4];
            private byte[] body;
            private int offset;

            internal Peer(TcpClient socket)
            {
                this.socket = socket;
                socket.NoDelay = true;
                socket.SendTimeout = 1500;
            }

            internal void Send(byte[] data)
            {
                var stream = socket.GetStream();
                stream.Write(BitConverter.GetBytes(IPAddress.HostToNetworkOrder(data.Length)), 0, 4);
                stream.Write(data, 0, data.Length);
            }

            internal bool Read(out byte[] data, int limit)
            {
                data = null;
                while (socket.Available > 0)
                {
                    var bytes = body ?? prefix;
                    int read = socket.GetStream().Read(bytes, offset, Math.Min(bytes.Length - offset, socket.Available));
                    if (read == 0) throw new EndOfStreamException();
                    offset += read;
                    if (offset != bytes.Length) return false;
                    offset = 0;
                    if (body != null) { data = body; body = null; return true; }
                    int size = IPAddress.NetworkToHostOrder(BitConverter.ToInt32(prefix, 0));
                    if (size < 1 || size > limit) throw new InvalidDataException("回环消息过大。");
                    body = new byte[size];
                }
                if (socket.Client.Poll(0, SelectMode.SelectRead) && socket.Available == 0) throw new EndOfStreamException();
                return false;
            }

            public void Dispose() => socket.Dispose();
        }

        private readonly TcpListener listener;
        private readonly Peer[] links;
        private int next = 1, cursor;
        public int Seat { get; private set; }
        public bool IsHost => Seat == 0;
        public int Count => links.Length;
        public bool Ready => Seat == 0 ? next == Count : Seat > 0;
        public string RoomId { get; }
        public string LobbyId => "";
        public string Hint => "本机普通房 · 等候就座";
        public void Invite() { }

        internal YuriLocalTable(bool host, string file, int count)
        {
            if (count < 2 || count > 256) throw new ArgumentOutOfRangeException(nameof(count));
            links = new Peer[count];
            int port;
            if (host)
            {
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start(count - 1);
                port = ((IPEndPoint)listener.LocalEndpoint).Port;
                try
                {
                    using var writer = new StreamWriter(new FileStream(file, FileMode.CreateNew, FileAccess.Write));
                    writer.Write(port);
                }
                catch { listener.Stop(); throw; }
            }
            else
            {
                Seat = -1;
                port = int.Parse(File.ReadAllText(file));
                var socket = new TcpClient(AddressFamily.InterNetwork);
                try
                {
                    socket.Connect(IPAddress.Loopback, port);
                    links[0] = new Peer(socket);
                }
                catch { socket.Dispose(); throw; }
            }
            RoomId = "loop-" + port;
        }

        public void Pump()
        {
            if (Ready) return;
            if (Seat == 0)
            {
                while (next < Count && listener.Pending())
                {
                    links[next] = new Peer(listener.AcceptTcpClient());
                    links[next].Send(new[] { (byte)next });
                    next++;
                }
                if (Ready) listener.Stop();
            }
            else if (links[0].Read(out var init, 1))
            {
                Seat = init[0];
                if (Seat < 1 || Seat >= Count) throw new InvalidDataException("本机席位错误。");
            }
        }

        public bool Present(int index) => index == Seat || links[index] != null;
        public void Drop(int index) { links[index]?.Dispose(); links[index] = null; }

        public void Send(int index, byte[] data)
        {
            try { links[index].Send(data); }
            catch (SocketException e) { throw new IOException("本机连接断开。", e); }
        }

        public bool TryReceive(out int from, out byte[] data)
        {
            for (int n = 0; n < Count; n++)
            {
                int index = cursor++ % Count;
                if (links[index] == null) continue;
                try
                {
                    if (links[index].Read(out data, Seat == 0 ? 16384 : 262144)) { from = index; return true; }
                }
                catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException)
                {
                    Drop(index);
                    if (index == 0) throw new IOException("房主已退出。", ex);
                }
            }
            from = -1;
            data = null;
            return false;
        }

        public void Dispose()
        {
            listener?.Stop();
            foreach (var p in links) p?.Dispose();
        }
    }
}
#endif
