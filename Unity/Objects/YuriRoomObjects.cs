using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using Guest = YuriSync.Objects.ObjectSession.Guest;

namespace YuriSync.Objects
{
    // 房主和来宾使用同一个身份及字段布局，姿态走实时通道，其余数据走可靠通道。
    public static partial class YuriRoomRuntime
    {
        private static bool IsStateView(YuriBehaviour view) =>
            view != null && view is not YuriTransform && view is not YuriAnimator;
        private enum Op : byte { Spawn, Remove, State, Call, Ready, ControlRequest, ControlResponse, Pose, PositionReset }

        internal static void Spawn(GameObject obj, RoomPeer owner, bool player = false)
        {
            if (!IsHost || stopping || obj == null) return;
            var entity = obj.GetComponent<YuriIdentity>();
            if (entity == null || entity.netId != 0) throw new InvalidOperationException("无效或重复的房间对象。");
            if (owner != null && (!peers.TryGetValue(owner.connectionId, out var known) || known != owner))
                throw new InvalidOperationException("对象归属的玩家已离开。");
            bool mine = owner != null && owner == Host;
            Bind(entity, ++lastId, mine, player && mine, owner);
            if (player) owner.AttachPlayer(entity);
            foreach (var view in entity.Views.Where(IsStateView)) view.OnStartServer();
            Activate(entity);
            foreach (var peer in peers.Values.OfType<Guest>().ToArray())
                if (peer.isReady) Observe(entity, peer);
        }

        private static void Bind(YuriIdentity entity, uint id, bool owned, bool local, RoomPeer owner)
        {
            entity.gameObject.SetActive(true);
            entity.Bind(id, IsHost, owned, local, owner, Local);
            objects.Add(id, entity);
            if (local)
            {
                Player = entity;
                Local.isReady = true;
            }
            foreach (var view in entity.Views)
                if (!IsStateView(view) && view != null) BindPose(view);
        }

        private static void Activate(YuriIdentity entity)
        {
            foreach (var view in entity.Views.Where(IsStateView))
            {
                if (entity.isOwned) view.OnStartAuthority();
                view.OnStartClient();
                if (entity.isLocalPlayer) view.OnStartLocalPlayer();
            }
        }

        // 可见名单用于校验交互权限，包含房主。只有远端来宾需要通过传输层接收副本。
        private static void Observe(YuriIdentity entity, Guest member)
        {
            if (entity == null || !entity.observers.TryAdd(member.connectionId, member)) return;
            if (member == Host) return;
            bool own = entity.connectionToClient == member;
            SendTo(member, Op.Spawn, w =>
            {
                w.WriteUInt(entity.netId);
                w.WriteULong(entity.sceneId);
                w.WriteUInt(entity.assetId);
                w.WriteBool(own);
                w.WriteBool(member.identity == entity);
                w.WriteVector3(entity.transform.position);
                w.WriteQuaternion(entity.transform.rotation);
                WritePositionRevisions(entity, w);
                // 动画层和参数跟随可靠首包，后续高频帧仍走姿态通道。
                foreach (var view in entity.Views)
                {
                    if (!IsStateView(view) && view is not YuriAnimator) continue;
                    if (!own && view.syncMode == YuriAudience.Owner) continue;
                    w.WriteByte(view.ComponentIndex);
                    using var fields = PacketWriterPool.Get();
                    view.OnSerialize(fields, true);
                    w.WriteArraySegmentAndSize(fields.ToArraySegment());
                }
            });
        }

        private static bool HasRemoteObservers(YuriIdentity entity) =>
            entity.observers.Count > (entity.observers.ContainsKey(0) ? 1 : 0);

        // 发送失败可能同步移除来宾，遍历前保留快照。房主使用本地回调，不能再发一份。
        private static Guest[] RemoteObservers(YuriIdentity entity) =>
            HasRemoteObservers(entity)
                ? entity.observers.Values.OfType<Guest>().Where(member => member.connectionId != 0).ToArray()
                : Array.Empty<Guest>();

        private static void ReceiveSpawn(PacketReader reader)
        {
            uint id = reader.ReadUInt();
            ulong scene = reader.ReadULong();
            uint asset = reader.ReadUInt();
            bool own = reader.ReadBool();
            bool local = reader.ReadBool();
            if (id == 0 || objects.ContainsKey(id) || (local && (!own || Player != null)))
                throw new InvalidDataException("重复的普通房对象。");
            Vector3 position = reader.ReadVector3();
            Quaternion rotation = reader.ReadQuaternion();
            YuriIdentity entity;
            if (scene != 0)
            {
                if (!existing.TryGetValue(scene, out entity) || entity.netId != 0)
                    throw new InvalidDataException("普通房场景对象不一致。");
                entity.transform.SetPositionAndRotation(position, rotation);
            }
            else
            {
                if (!prefabs.TryGetValue(asset, out var prefab))
                    throw new InvalidDataException("普通房预制体未注册。" + asset);
                entity = UnityEngine.Object.Instantiate(prefab, position, rotation).GetComponent<YuriIdentity>();
            }
            Bind(entity, id, own, local, null);
            ReadPositionRevisions(entity, reader);
            while (reader.Remaining > 0) ReadFields(entity, reader, true);
            Activate(entity);
        }

        private static void ReadFields(YuriIdentity entity, PacketReader reader, bool initial)
        {
            byte index = reader.ReadByte();
            var payload = reader.ReadArraySegmentAndSize();
            if (index >= entity.Views.Length ||
                (!IsStateView(entity.Views[index]) && !(initial && entity.Views[index] is YuriAnimator)))
                throw new InvalidDataException();
            var view = entity.Views[index];
            using var fields = PacketReaderPool.Get(payload);
            view.OnDeserialize(fields, initial);
            if (fields.Remaining != 0) throw new InvalidDataException("同步字段长度与普通房组件不匹配。");
        }

        internal static void Destroy(GameObject obj)
        {
            if (!IsHost || obj == null || !obj.TryGetComponent(out YuriIdentity entity)) return;
            uint id = entity.netId;
            if (id == 0 || !objects.Remove(id)) return;
            if (!stopping)
                foreach (var observer in RemoteObservers(entity))
                    SendTo(observer, Op.Remove, w => w.WriteUInt(id));
            Release(entity);
            UnityEngine.Object.Destroy(obj);
        }

        private static void Release(YuriIdentity entity)
        {
            StopViews(entity);
            Unbind(entity);
        }

        private static void StopViews(YuriIdentity entity)
        {
            foreach (var view in entity.Views.Where(IsStateView))
            {
                if (view == null) continue;
                try
                {
                    if (entity.isLocalPlayer) view.OnStopLocalPlayer();
                    view.OnStopClient();
                    if (entity.isOwned) view.OnStopAuthority();
                    if (entity.isServer) view.OnStopServer();
                }
                catch (Exception ex) { Debug.LogError("释放房间对象失败。" + ex); }
            }
        }

        private static void Unbind(YuriIdentity entity)
        {
            ForgetPose(entity);
            entity.Unbind();
        }

        public static void Flush()
        {
            if (!Active || !sceneReady || stopping) return;
            FlushPoses();
            if (!IsHost) return;
            foreach (var entity in objects.Values.ToArray())
            {
                if (entity == null || entity.netId == 0) continue;
                foreach (var view in entity.Views)
                {
                    if (!IsStateView(view) || !view.IsDirty()) continue;
                    view.DeliverHostChanges();
                    if (view == null || view.netId == 0) continue;
                    using var data = PacketWriterPool.Get();
                    view.OnSerialize(data, false);
                    foreach (var observer in RemoteObservers(entity))
                    {
                        if (view.syncMode == YuriAudience.Owner && entity.connectionToClient != observer) continue;
                        SendTo(observer, Op.State, writer =>
                        {
                            writer.WriteUInt(entity.netId);
                            writer.WriteByte(view.ComponentIndex);
                            writer.WriteArraySegmentAndSize(data.ToArraySegment());
                        });
                    }
                    view.ClearAllDirtyBits();
                }
            }
        }
    }
}
