using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using Signal = YuriSync.Objects.YuriRoomHost.Input;

namespace YuriSync.Objects
{
    /// <summary>消息链路由传输端核实发送者，可靠流按序到达，实时流允许丢包。</summary>
    public interface IObjectLink : IDisposable
    {
        event Action<ulong> Lost;
        void Poll();
        bool Contains(ulong id);
        void Send(ulong to, byte[] data, bool realtime);
        bool Read(out ulong from, out bool realtime, out byte[] data);
        void Drop(ulong id);
    }

    /// <summary>场景会话统一管理连接、成员、可靠序号、时钟和心跳。默认只允许链路确认的当前成员进入。</summary>
    public class ObjectSession : IDisposable
    {
        private enum Packet : byte { Hello, Welcome, Loaded, Scene, Ping, Pong, Leave }
        public sealed class Guest : RoomPeer
        {
            public readonly ulong PeerId;
            internal readonly Guid Attempt;
            internal YuriRoomHost.Member Member;
            internal double LastSeen;
            private readonly ObjectSession session;
            public override string address => PeerId.ToString();

            internal Guest(ObjectSession session, int id, ulong peerId, Guid attempt) : base(id)
            {
                this.session = session;
                PeerId = peerId;
                Attempt = attempt;
                LastSeen = Now;
            }
            public bool IsCurrentMember(bool localHost) => !session.disposed && session.IsHost &&
                (localHost ? PeerId == session.owner : PeerId != session.owner && session.link.Contains(PeerId));
            public override void Disconnect() => session.Remove(this);
        }

        private readonly Dictionary<ulong, Guest> guests = new();
        private readonly IObjectLink link;
        protected readonly ulong lobby;
        private readonly ulong owner;
        private readonly Guid attempt = Guid.NewGuid();
        private readonly YuriRoomHost room;
        private int nextId;
        private long nextSequence;
        private double lastPing, lastOwner;
        private bool disposed;
        protected bool Disposed => disposed;
        private static double Now => Time.realtimeSinceStartupAsDouble;
        public bool IsHost => room != null;
        public bool Connected { get; private set; }
        public double PingVariance { get; private set; }
        public double PingSeconds { get; private set; }
        public double ClockOffset { get; private set; }
        public event Action<Guest> Admitted;
        public event Action<Guest> Removed;
        public event Action<Guest> Loaded;
        public event Action Enter;
        public event Action Disconnected;
        public event Action<Guest, ArraySegment<byte>, bool> Message;

        public ObjectSession(ulong id, ulong host, bool localOwner, IObjectLink transport, int capacity)
        {
            lobby = id;
            owner = host;
            link = transport ?? throw new ArgumentNullException(nameof(transport));
            try
            {
                if (id == 0 || host == 0) throw new ArgumentOutOfRangeException(nameof(id));
                if (localOwner) room = new YuriRoomHost(lobby, owner, capacity);
                link.Lost += Lost;
            }
            catch
            {
                room?.Dispose();
                link.Dispose();
                throw;
            }
        }

        public virtual void Begin() => StartHandshake(null);

        protected void StartHandshake(Action<PacketWriter> writeRequest)
        {
            if (disposed) throw new ObjectDisposedException(nameof(ObjectSession));
            lastPing = lastOwner = Now;
            if (IsHost) Admit(owner, attempt, null);
            else Send(owner, Packet.Hello, attempt, writeRequest);
        }

        protected void Complete(bool accepted, Action notify = null)
        {
            if (disposed) return;
            Connected = accepted;
            notify?.Invoke();
            if (!disposed && Connected) Enter?.Invoke();
        }

        // 本机房主没有入站报文，答复回调的 writer 也为空。远端身份只能来自链路。
        protected virtual bool Authorize(Guest peer, PacketReader input, out Action<PacketWriter, bool> reply)
        {
            reply = (writer, accepted) =>
            {
                if (writer == null) Complete(accepted);
                else writer.WriteBool(accepted);
            };
            return peer.IsCurrentMember(input == null);
        }

        protected virtual void OnRemoved(Guest peer) { }
        protected virtual bool CanSendLeave => true;

        private void Admit(ulong source, Guid nonce, PacketReader input)
        {
            if (guests.ContainsKey(source)) return;
            bool local = source == owner;
            if (local != (input == null)) return;
            var guest = new Guest(this, local ? 0 : ++nextId, source, nonce);
            bool approved = Authorize(guest, input, out var reply);
            if (input != null && input.Remaining != 0) throw new InvalidDataException();
            if (approved)
            {
                guest.Member = local ? room.Owner : room.Attach(source);
                if (guest.Member == null) OnRemoved(guest);
                else
                {
                    guest.isAuthenticated = true;
                    guests.Add(source, guest);
                }
            }
            if (!local)
                Send(source, Packet.Welcome, nonce, w =>
                {
                    w.WriteLong(guest.Member?.Latest.Next ?? 0);
                    w.WriteDouble(Now);
                    reply(w, guest.isAuthenticated);
                });
            if (guest.isAuthenticated) Admitted?.Invoke(guest);
            if (local) reply(null, guest.isAuthenticated);
        }

        private void Welcome(PacketReader reader)
        {
            if (Connected) return;
            nextSequence = reader.ReadLong();
            ClockOffset = reader.ReadDouble() - Now;
            ReadReply(reader, nextSequence);
        }

        protected virtual void ReadReply(PacketReader reader, long firstSequence)
        {
            bool accepted = reader.ReadBool();
            if (reader.Remaining != 0 || (accepted && firstSequence < 1)) throw new InvalidDataException();
            Complete(accepted);
            if (!accepted) Disconnected?.Invoke();
        }

        private void Send(ulong to, Packet packet, Guid nonce, Action<PacketWriter> fill = null, bool realtime = false)
        {
            using var writer = PacketWriterPool.Get();
            writer.WriteULong(lobby);
            writer.WriteGuid(nonce);
            writer.WriteByte((byte)packet);
            fill?.Invoke(writer);
            link.Send(to, writer.ToArray(), realtime);
        }

        public void SceneLoaded()
        {
            if (IsHost)
            {
                Guest guest = guests[owner];
                if (room.Submit(guest.Member, guest.Member.Latest.Next, new YuriRoomHost.Command(Signal.Loaded)))
                    Loaded?.Invoke(guest);
            }
            else Send(owner, Packet.Loaded, attempt, w => w.WriteLong(nextSequence++));
        }

        public void SetPlaying(bool playing)
        {
            if (IsHost && playing != room.Playing &&
                !room.Submit(room.Owner, room.Owner.Latest.Next,
                    new YuriRoomHost.Command(playing ? Signal.Start : Signal.Return)))
                throw new InvalidOperationException("切换房间状态失败。");
        }

        /// <summary>已就绪的房主指定本会话的来宾。来宾传空目标，消息只会发到当前房主。</summary>
        public void SendScene(Guest target, ArraySegment<byte> data, bool realtime)
        {
            if (!Connected || disposed || data.Count == 0) return;
            if (IsHost && (target == null || !target.isAuthenticated || !target.isReady || target.PeerId == owner ||
                !guests.TryGetValue(target.PeerId, out var member) || member != target)) return;
            ulong peer = IsHost ? target.PeerId : owner;
            Send(peer, Packet.Scene, IsHost ? target.Attempt : attempt, writer =>
            {
                if (!IsHost && !realtime) writer.WriteLong(nextSequence++);
                writer.WriteBytes(data.Array, data.Offset, data.Count);
            }, realtime);
        }

        private void Receive(ulong source, bool realtime, byte[] data)
        {
            using var reader = PacketReaderPool.Get(data);
            if (reader.ReadULong() != lobby) return;
            Guid nonce = reader.ReadGuid();
            var kind = (Packet)reader.ReadByte();
            if (realtime && kind != Packet.Scene) return;
            Guest guest = null;
            if (IsHost)
            {
                if (!guests.TryGetValue(source, out guest))
                {
                    if (kind != Packet.Hello || nonce == Guid.Empty) return;
                    Admit(source, nonce, reader);
                    return;
                }
                if (nonce != guest.Attempt || !guest.isAuthenticated) return;
                guest.LastSeen = Now;
            }
            else
            {
                if (nonce != attempt || source != owner) return;
                lastOwner = Now;
                if (!Connected)
                {
                    if (kind == Packet.Welcome) Welcome(reader);
                    return;
                }
            }
            switch (kind)
            {
                case Packet.Loaded when IsHost:
                    if (room.Submit(guest.Member, reader.ReadLong(), new YuriRoomHost.Command(Signal.Loaded)))
                        Loaded?.Invoke(guest);
                    break;
                case Packet.Scene:
                    if (IsHost && !guest.isReady) return;
                    long sequence = IsHost && !realtime ? reader.ReadLong() : 0;
                    var body = reader.ReadBytesSegment(reader.Remaining);
                    if (IsHost && !realtime &&
                        !room.Submit(guest.Member, sequence, new YuriRoomHost.Command(Signal.Data, body))) return;
                    Message?.Invoke(guest, body, realtime);
                    break;
                case Packet.Ping when IsHost:
                    double sent = reader.ReadDouble();
                    Send(source, Packet.Pong, nonce, w => { w.WriteDouble(sent); w.WriteDouble(Now); });
                    break;
                case Packet.Pong when !IsHost:
                    double now = Now;
                    double elapsed = now - reader.ReadDouble();
                    double remote = reader.ReadDouble();
                    if (elapsed >= 0 && elapsed < 5 && remote >= 0 && !double.IsInfinity(remote))
                    {
                        double difference = elapsed - PingSeconds;
                        PingVariance = 0.8 * PingVariance + 0.2 * difference * difference;
                        PingSeconds = elapsed;
                        ClockOffset += 0.2 * (remote + elapsed / 2 - now - ClockOffset);
                    }
                    break;
                case Packet.Leave: Lost(source); break;
            }
        }

        public void Pump()
        {
            if (disposed) return;
            link.Poll();
            for (int i = 0; !disposed && i < 256 && link.Read(out var source, out bool realtime, out var data); i++)
            {
                if (data == null) continue;
                try { Receive(source, realtime, data); }
                catch (Exception exception)
                {
                    Debug.LogWarning("房间连接处理失败，断开对应成员。" + exception.GetType().Name);
                    Lost(source);
                }
            }
            if (disposed || Now - lastPing < 2) return;
            lastPing = Now;
            if (IsHost)
            {
                foreach (var guest in new List<Guest>(guests.Values))
                    if (guest.PeerId != owner && (Now - guest.LastSeen > 40 || !link.Contains(guest.PeerId)))
                        Remove(guest);
            }
            else if (Now - lastOwner > 40) Lost(owner);
            else if (Connected) Send(owner, Packet.Ping, attempt, w => w.WriteDouble(Now));
        }

        private void Lost(ulong id)
        {
            if (disposed) return;
            if (!IsHost && id == owner) { Disconnected?.Invoke(); return; }
            if (guests.TryGetValue(id, out Guest guest)) Remove(guest);
            else link.Drop(id);
        }

        private void Remove(Guest guest)
        {
            if (!guests.TryGetValue(guest.PeerId, out Guest current) || current != guest) return;
            guests.Remove(guest.PeerId);
            if (guest.PeerId != owner)
            {
                try { Send(guest.PeerId, Packet.Leave, guest.Attempt); }
                catch (IOException) { }
                room.Detach(guest.Member);
            }
            try { Removed?.Invoke(guest); }
            finally
            {
                OnRemoved(guest);
                guest.isAuthenticated = guest.isReady = false;
                link.Drop(guest.PeerId);
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Connected = false;
            try
            {
                if (IsHost)
                {
                    foreach (var guest in new List<Guest>(guests.Values)) Remove(guest);
                }
                else if (CanSendLeave)
                {
                    try { Send(owner, Packet.Leave, attempt); }
                    catch (IOException) { }
                }
            }
            finally
            {
                link.Dispose();
                room?.Dispose();
            }
        }
    }
}
