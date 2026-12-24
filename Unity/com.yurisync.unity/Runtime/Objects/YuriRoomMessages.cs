using System;
using System.Collections.Generic;
using System.IO;
using Guest = YuriSync.Objects.ObjectSession.Guest;

namespace YuriSync.Objects
{
    /// <summary>消息号由工程确定。来宾只能调用明确注册的请求，且发送人由 Steam 连接注入。</summary>
    public static partial class YuriRoomRuntime
    {
        public enum Direction { Request, OwnerRequest, Broadcast, Target }
        private sealed class Endpoint
        {
            internal Direction Route;
            internal bool Realtime;
            internal Delegate Handler;
            internal Type Message;
            internal Type Component;
            internal Action<YuriBehaviour, PacketReader, RoomPeer> Run;
        }

        private static readonly Dictionary<uint, Endpoint> routes = new();

        public static void RegisterCall<T, TData>(uint code, Direction route, bool realtime,
            Action<T, TData, RoomPeer> invoke) where T : YuriBehaviour where TData : struct, IRoomMessage
        {
            if (invoke == null) throw new ArgumentNullException(nameof(invoke));
            // 允许关闭域重载后的重复登记，禁止后加载的玩法改写已有消息的权限或接收方法。
            if (routes.TryGetValue(code, out var registered))
            {
                if (registered.Route == route && registered.Realtime == realtime && registered.Handler.Equals(invoke)) return;
                throw new InvalidOperationException($"房间消息 0x{code:X8} 已由 {registered.Message.FullName} 登记，无法用于 {typeof(TData).FullName}。");
            }
            routes.Add(code, new Endpoint
            {
                Handler = invoke,
                Component = typeof(T),
                Message = typeof(TData),
                Route = route,
                Realtime = realtime,
                Run = (component, reader, sender) =>
                {
                    if (component is not T target) throw new InvalidDataException("无效的房间组件。");
                    var data = reader.Read<TData>();
                    if (reader.Remaining != 0) throw new InvalidDataException("房间指令长度不符。");
                    invoke(target, data, sender);
                }
            });
        }

        private static void WriteCall<TData>(PacketWriter writer, uint id, byte index, uint code, TData data)
        {
            writer.WriteUInt(id);
            writer.WriteByte(index);
            writer.WriteUInt(code);
            writer.Write(data);
        }

#if UNITY_EDITOR
        public static void WriteTestCall<TData>(PacketWriter writer, TData data)
        {
            writer.WriteByte((byte)Op.Call);
            WriteCall(writer, 1, 0, 1, data);
        }
#endif
        public static void SendCall<TData>(YuriBehaviour component, uint code, TData data,
            RoomPeer target = null) where TData : struct, IRoomMessage
        {
#if UNITY_EDITOR
            if (!Active) CaptureOffline(component, code, data, target);
#endif
            if (!Active || stopping || component == null || component.netId == 0) return;
            if (!routes.TryGetValue(code, out var endpoint) || endpoint.Message != typeof(TData)
                || !endpoint.Component.IsInstanceOfType(component))
                throw new InvalidOperationException($"房间消息 0x{code:X8} 与登记的组件或数据类型不符。");
            void Write(PacketWriter writer) => WriteCall(writer, component.netId, component.ComponentIndex, code, data);
            if (endpoint.Route == Direction.Request || endpoint.Route == Direction.OwnerRequest)
            {
                if (endpoint.Route == Direction.OwnerRequest && !component.isOwned) return;
                if (!IsHost) SendTo(null, Op.Call, Write, endpoint.Realtime);
                else RunLocal(component, endpoint, data, Host);
                return;
            }
            if (!IsHost) return;
            if (endpoint.Route == Direction.Target)
            {
                var recipient = target ?? component.connectionToClient;
                if (recipient == Host) RunLocal(component, endpoint, data, null);
                else if (recipient is Guest guest) SendTo(guest, Op.Call, Write, endpoint.Realtime);
                return;
            }
            foreach (var guest in RemoteObservers(component.netIdentity))
                SendTo(guest, Op.Call, Write, endpoint.Realtime);
            RunLocal(component, endpoint, data, null);
        }

        private static void RunLocal<TData>(YuriBehaviour component, Endpoint endpoint, TData data,
            RoomPeer sender) where TData : struct, IRoomMessage
        {
            using var writer = PacketWriterPool.Get();
            writer.Write(data);
            using var reader = PacketReaderPool.Get(writer.ToArraySegment());
            endpoint.Run(component, reader, sender);
        }

        private static void Invoke(Guest guest, PacketReader reader, bool realtime)
        {
            uint id = reader.ReadUInt();
            byte index = reader.ReadByte();
            uint code = reader.ReadUInt();
            if (!objects.TryGetValue(id, out var entity) || entity == null ||
                index >= entity.Views.Length || entity.Views[index] is not YuriBehaviour component ||
                !routes.TryGetValue(code, out var endpoint) || endpoint.Realtime != realtime) return;
            bool request = endpoint.Route == Direction.Request || endpoint.Route == Direction.OwnerRequest;
            if (IsHost != request) return;
            if (request && (!entity.observers.ContainsKey(guest.connectionId) ||
                (endpoint.Route == Direction.OwnerRequest && entity.connectionToClient != guest))) return;
            endpoint.Run(component, reader, guest);
        }

        private static void SendTo(Guest guest, Op kind, Action<PacketWriter> write, bool realtime = false)
        {
            if (!Active || stopping) return;
            using var writer = PacketWriterPool.Get();
            writer.WriteByte((byte)kind);
            write?.Invoke(writer);
            try { session.SendScene(guest, writer.ToArraySegment(), realtime); }
            catch (IOException)
            {
                if (guest != null) guest.Disconnect();
                else Lost();
            }
        }

        private static void Receive(Guest guest, ArraySegment<byte> data, bool realtime)
        {
            using var reader = PacketReaderPool.Get(data);
            Op kind = (Op)reader.ReadByte();
            if (kind == Op.Call) { Invoke(guest, reader, realtime); return; }
            if (kind == Op.Pose && realtime) { ReadPose(guest, reader, data); return; }
            if (realtime) return;
            if (IsHost)
            {
                if (kind == Op.ControlRequest) config?.Request?.Invoke(guest, reader);
                return;
            }
            switch (kind)
            {
                case Op.Spawn: ReceiveSpawn(reader); break;
                case Op.PositionReset: ReadPositionReset(reader); break;
                case Op.Remove:
                    if (objects.Remove(reader.ReadUInt(), out var entity) && entity != null)
                    {
                        Release(entity);
                        UnityEngine.Object.Destroy(entity.gameObject);
                    }
                    break;
                case Op.State:
                    if (objects.TryGetValue(reader.ReadUInt(), out var target) && target != null)
                        ReadFields(target, reader, false);
                    break;
                case Op.Ready: Local.isReady = true; break;
                case Op.ControlResponse:
                    config?.Response?.Invoke(reader);
                    break;
            }
        }

        public static void SendRequest(Action<PacketWriter> write) => SendTo(null, Op.ControlRequest, write);

        public static void SendResponse(RoomPeer recipient, Action<PacketWriter> write)
        {
            if (recipient is Guest guest) SendTo(guest, Op.ControlResponse, write);
        }
    }
}
