using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Runtime.CompilerServices;
using YuriSync.Unity;
using UnityEngine;

namespace YuriSync.Objects
{
    internal interface IMatchRoomRoute
    {
        void Publish();
        void Request(RoomPeer sender, MatchRoomWire.Input input);
        void Receive(MatchRoomWire.Output frame);
    }

    /// <summary>复用场景房间的可靠通道和可见对象，不再给每个玩法注册一组消息。</summary>
    public static class MatchRoomWire
    {
        public static void Publish(YuriBehaviour owner) => Find(owner)?.Publish();

        internal const uint Submit = 0x4D530001u, Snapshot = 0x4D530002u;
        internal const int MaxInput = 16 * 1024;
        internal struct Input : IRoomMessage
        {
            public uint Match;
            public long Sequence;
            public byte[] Data;
        }

        internal struct Output : IRoomMessage
        {
            public uint Match;
            public ulong Viewer;
            public long Version, Sequence, Next;
            public bool Accepted;
            public byte[] Data;
        }

        // 按组件实例绑定，投票签等场景物品和对局控制器共用一套收发。销毁对象不延长其生命周期。
        private static readonly ConditionalWeakTable<YuriBehaviour, IMatchRoomRoute> Routes = new();
        internal static void Bind(YuriBehaviour owner, IMatchRoomRoute route) => Routes.Add(owner, route);
        internal static void Unbind(YuriBehaviour owner) => Routes.Remove(owner);
        internal static IMatchRoomRoute Find(YuriBehaviour owner) =>
            Routes.TryGetValue(owner, out var route) ? route : null;

        private static readonly YuriTableCodec Codec = new();
        internal static byte[] Encode<T>(T value) => Codec.Write(value);
        internal static T Decode<T>(byte[] data) => Codec.Read<T>(data);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void RegisterRoomCallsMatchSync()
        {
            YuriRoomRuntime.RegisterCall<YuriBehaviour, Input>(Submit, YuriRoomRuntime.Direction.Request, false,
                (owner, value, sender) => Find(owner)?.Request(sender, value));
            YuriRoomRuntime.RegisterCall<YuriBehaviour, Output>(Snapshot, YuriRoomRuntime.Direction.Target, false,
                (owner, value, _) => Find(owner)?.Receive(value));
        }
    }

    internal sealed class ObjectMatchSync<TAction, TView, TCaller> : MatchSync<TAction, TView>, IMatchRoomRoute
        where TAction : notnull where TView : class
    {
        private readonly YuriBehaviour owner;
        private readonly uint match;
        private readonly IMatchIdentity<TCaller> identity;
        private readonly Func<TCaller, TAction, bool> apply;
        private readonly Func<TCaller, TView> view;
        private readonly Dictionary<ulong, (long sequence, bool accepted)> replies = new();
        private long version, seen = -1, next = 1;
        private MatchRoomWire.Input pending;
        private float retryAt;
        private bool applying, changed;
        private ulong viewer;
        private bool Bound => owner != null && MatchRoomWire.Find(owner) == this;

        internal ObjectMatchSync(YuriBehaviour owner, uint match, IMatchIdentity<TCaller> identity, Func<TCaller, TAction, bool> apply,
            Func<TCaller, TView> view)
        {
            if (owner == null || match == 0 || MatchRoomWire.Find(owner) != null)
                throw new InvalidOperationException("同步入口必须绑定到唯一的有效对局。");
            this.identity = identity ?? throw new ArgumentNullException(nameof(identity));
            this.owner = owner;
            this.match = match;
            this.apply = apply ?? throw new ArgumentNullException(nameof(apply));
            this.view = view ?? throw new ArgumentNullException(nameof(view));
            MatchRoomWire.Bind(owner, this);
        }

        private ulong Local => RoomClient.localPlayer != null ? identity.Identify(RoomClient.localPlayer) : 0;

        public override double Time => RoomClock.time;
        public override bool Online => Bound && RoomClient.active && seen >= 0 && viewer != 0 && viewer == Local;
        public override bool Pending => pending.Sequence > 0;

        public override bool Submit(TAction action)
        {
            if (!Online || Pending || action is null) return false;
            var data = MatchRoomWire.Encode(action);
            if (data.Length > MatchRoomWire.MaxInput) return false;
            pending = new MatchRoomWire.Input { Match = match, Sequence = next, Data = data };
            Send(pending);
            return true;
        }

        private void Send(MatchRoomWire.Input input)
        {
            retryAt = UnityEngine.Time.unscaledTime + .75f;
            if (RoomServer.active) Request(RoomServer.localConnection, input);
            else YuriRoomRuntime.SendCall(owner, MatchRoomWire.Submit, input);
        }

        public override void Refresh()
        {
            if (!Bound || Pending || !RoomClient.active || Local == 0) return;
            if (viewer != Local || seen < 0)
            {
                retryAt = 0;
                Update();
                return;
            }
            Send(new MatchRoomWire.Input { Match = match });
        }

        public override void Update()
        {
            if (!Bound || !RoomClient.active) return;
            var local = Local;
            if (viewer != local)
            {
                viewer = local;
                seen = -1;
                next = 1;
                pending = default;
                retryAt = 0;
            }
            // 来宾可能在首帧发出之后才装好地图。序号零只补当前本人快照，不执行操作。
            if (local == 0 || UnityEngine.Time.unscaledTime < retryAt) return;
            if (Pending) Send(pending);
            else if (seen < 0) Send(new MatchRoomWire.Input { Match = match });
        }

        private bool Resolve(RoomPeer sender, out ulong user)
        {
            user = 0;
            if (sender == null || !sender.isAuthenticated || sender.identity == null ||
                sender.identity.connectionToClient != sender) return false;
            user = identity.Identify(sender.identity);
            return user != 0;
        }

        public void Request(RoomPeer sender, MatchRoomWire.Input input)
        {
            if (!Bound || !RoomServer.active || match != input.Match || applying || input.Sequence < 0 ||
                !Resolve(sender, out var user)) return;
            replies.TryGetValue(user, out var last);
            if (input.Sequence == 0)
            {
                if (input.Data == null || input.Data.Length == 0) Reply(sender, user);
                return;
            }

            // 序号按认证身份保存到本局结束。超时补发只应补回执，不能重复扣款或再次亮牌。
            bool accepted = last.sequence == input.Sequence && last.accepted;
            if (input.Sequence == last.sequence + 1)
            {
                if (input.Data == null || input.Data.Length == 0 || input.Data.Length > MatchRoomWire.MaxInput) return;
                TAction action;
                try { action = MatchRoomWire.Decode<TAction>(input.Data); }
                catch (InvalidDataException) { return; }
                catch (System.Text.DecoderFallbackException) { return; }
                applying = true;
                try { accepted = action is not null && apply(identity.Caller(user, sender, false), action); }
                finally { applying = false; }
                replies[user] = (input.Sequence, accepted);
            }
            // 发送人只收一次带回执的完整状态。即使动作被拒绝，超时推进也可能改变其他席位。
            if (changed) Broadcast(sender);
            Reply(sender, user, input.Sequence, accepted);
        }

        public void Publish()
        {
            if (!Bound || !RoomServer.active) return;
            version++;
            changed = true;
            if (!applying) Broadcast(null);
        }

        private void Broadcast(RoomPeer except)
        {
            changed = false;
            var local = RoomServer.localConnection;
            foreach (var peer in RoomServer.connections.Values.ToArray())
                if (peer != local && peer != except && Resolve(peer, out var user)) Reply(peer, user);
            if (local != except && Resolve(local, out var self)) Reply(local, self);
        }

        private void Reply(RoomPeer peer, ulong user, long sequence = 0, bool accepted = false)
        {
            if (!Bound) return;
            var snapshot = view(identity.Caller(user, peer, sequence != 0));
            if (snapshot == null) return;
            replies.TryGetValue(user, out var last);
            var frame = new MatchRoomWire.Output
            {
                Match = match, Viewer = user, Version = version, Next = last.sequence + 1,
                Sequence = sequence, Accepted = accepted
            };
            if (peer == RoomServer.localConnection) Accept(frame, snapshot);
            else
            {
                frame.Data = MatchRoomWire.Encode(snapshot);
                YuriRoomRuntime.SendCall(owner, MatchRoomWire.Snapshot, frame, peer);
            }
        }

        public void Receive(MatchRoomWire.Output frame)
        {
            if (!Bound || RoomServer.active || frame.Match != match || frame.Viewer != Local || frame.Data == null) return;
            Accept(frame, MatchRoomWire.Decode<TView>(frame.Data));
        }

        private void Accept(MatchRoomWire.Output frame, TView snapshot)
        {
            if (snapshot == null || frame.Viewer == 0 || frame.Viewer != Local ||
                frame.Version < seen || frame.Next < next ||
                frame.Sequence != 0 && pending.Sequence != frame.Sequence) return;
            viewer = frame.Viewer;
            seen = frame.Version;
            next = frame.Next;
            if (frame.Sequence != 0) pending = default;
            Deliver(snapshot, frame.Sequence == 0 ? null : frame.Accepted);
        }

        public override void Dispose()
        {
            if (Bound) MatchRoomWire.Unbind(owner);
            replies.Clear();
            pending = default;
            base.Dispose();
        }
    }
}
