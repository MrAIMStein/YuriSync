#if UNITY_EDITOR
using System;
using System.Reflection;
using UnityEngine;

namespace YuriSync.Objects
{
    public static partial class YuriRoomRuntime
    {
        // 仅供离线夹具检查生产消息。真实普通房建立后，不能捕获或注入报文。
        public sealed class OfflineCall
        {
            public Component Source { get; }
            public object Target { get; }
            public Type Message { get; }
            public byte[] Payload { get; }
            public Direction Route => routes[code].Route;
            public bool ToHost => Route == Direction.Request || Route == Direction.OwnerRequest;
            public uint Id => ((YuriBehaviour)Source).netId;
            private readonly uint code;

            internal OfflineCall(YuriBehaviour source, object target, uint code, Type message, byte[] payload)
            {
                Source = source;
                Target = target;
                this.code = code;
                Message = message;
                Payload = payload;
            }

            public void Deliver(object receiver, object sender = null)
            {
                if (!RoomEditFixtures.Isolated || ToHost != (sender != null))
                    throw new InvalidOperationException("离线报文方向不符。");
                var destination = receiver is YuriIdentity identity
                    ? identity.Views[((YuriBehaviour)Source).ComponentIndex]
                    : (YuriBehaviour)receiver;
                using var reader = PacketReaderPool.Get(Payload);
                routes[code].Run(destination, reader, (RoomPeer)sender);
            }
        }

        public static event Action<OfflineCall> OfflinePacket;

        /// <summary>按正式路由捕获离线收发，定向回执和广播分别记录，销毁夹具后立即停止捕获。</summary>
        public sealed class OfflineTrace : IDisposable
        {
            public readonly System.Collections.Generic.Queue<OfflineCall> Requests = new();
            public readonly System.Collections.Generic.Queue<OfflineCall> Replies = new();
            public OfflineTrace() => OfflinePacket += Record;
            private void Record(OfflineCall call) => (call.ToHost ? Requests : Replies).Enqueue(call);
            public OfflineCall[] Drain(RoomPeer peer)
            {
                var matches = new System.Collections.Generic.List<OfflineCall>();
                for (int i = Replies.Count; i > 0; i--)
                {
                    var packet = Replies.Dequeue();
                    if (packet.Target == peer) matches.Add(packet);
                    else
                    {
                        if (packet.Route == Direction.Broadcast &&
                            ((YuriBehaviour)packet.Source).netIdentity.observers.ContainsKey(peer.connectionId))
                            matches.Add(packet);
                        Replies.Enqueue(packet);
                    }
                }
                return matches.ToArray();
            }
            public void Dispose()
            {
                OfflinePacket -= Record;
                Requests.Clear();
                Replies.Clear();
            }
        }

        private static void CaptureOffline<TData>(YuriBehaviour component, uint code, TData data,
            RoomPeer target) where TData : struct, IRoomMessage
        {
            if (OfflinePacket == null || !RoomEditFixtures.Isolated) return;
            // EditMode 不会触发 BeforeSceneLoad，按需注册实际消息路由。
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            if (!routes.ContainsKey(code))
                foreach (var method in typeof(TData).DeclaringType.GetMethods(flags))
                    if (method.Name.StartsWith("RegisterRoomCalls", StringComparison.Ordinal) &&
                        method.IsDefined(typeof(RuntimeInitializeOnLoadMethodAttribute)))
                        method.Invoke(null, null);
            var route = routes[code].Route;
            if (route == Direction.Request || route == Direction.OwnerRequest)
            {
                if (!RoomClient.ready || (route == Direction.OwnerRequest && !component.isOwned)) return;
            }
            else if (!RoomServer.active) return;
            if (route == Direction.Target && target == null) target = component.connectionToClient;
            using var buffer = PacketWriterPool.Get();
            buffer.Write(data);
            OfflinePacket(new OfflineCall(component, target, code, typeof(TData), buffer.ToArray()));
        }
    }
}
#endif
