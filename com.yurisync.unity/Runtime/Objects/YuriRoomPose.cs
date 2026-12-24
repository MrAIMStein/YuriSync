using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Guest = YuriSync.Objects.ObjectSession.Guest;

namespace YuriSync.Objects
{
    public static partial class YuriRoomRuntime
    {
        // 位置和 Animator 使用独立的非可靠通道。归属由房主分配，玩家不能指定任意对象写入。
        private sealed class Pose
        {
            internal YuriBehaviour View;
            internal YuriTransform Movement;
            internal YuriAnimator Animation;
            internal bool FromPlayer;
            internal uint Sequence, Received, Revision;
            internal double Last;
            internal Vector3 Position, Scale;
            internal Quaternion Rotation;
            internal bool Pending;
            internal void Apply()
            {
                if (!Pending || Movement == null || Movement.target == null) return;
                var t = Movement.target;
                float blend = 1 - Mathf.Exp(-26 * UnityEngine.Time.unscaledDeltaTime);
                bool local = Movement.coordinateSpace == PoseSpace.Local;
                var pos = local ? t.localPosition : t.position;
                var rot = local ? t.localRotation : t.rotation;
                if ((pos - Position).sqrMagnitude > 4) blend = 1;
                if (Movement.syncPosition)
                {
                    var value = Movement.interpolatePosition ? Vector3.Lerp(pos, Position, blend) : Position;
                    if (local) t.localPosition = value;
                    else t.position = value;
                }
                if (Movement.syncRotation)
                {
                    var value = Movement.interpolateRotation ? Quaternion.Slerp(rot, Rotation, blend) : Rotation;
                    if (local) t.localRotation = value;
                    else t.rotation = value;
                }
                if (Movement.syncScale) t.localScale = Movement.interpolateScale ? Vector3.Lerp(t.localScale, Scale, blend) : Scale;
            }
        }

        private static readonly Dictionary<YuriBehaviour, Pose> poses = new();

        private static void BindPose(YuriBehaviour view)
        {
            var move = view as YuriTransform;
            var anim = view as YuriAnimator;
            if (move == null && anim == null) return;
            // 姿态由房间循环驱动，登记和重新入房都不改动预制体组件的开关。
            poses[view] = new Pose
            {
                View = view, Movement = move, Animation = anim,
                FromPlayer = anim != null ? anim.clientAuthority : view.syncDirection == YuriAuthority.ClientToServer
            };
        }

        private static void ForgetPose(YuriIdentity entity)
        {
            foreach (var view in entity.Views)
                if (!ReferenceEquals(view, null)) poses.Remove(view);
        }

        public static void ClearInterpolation(GameObject item)
        {
            if (item == null) return;
            foreach (var view in item.GetComponents<YuriBehaviour>())
                if (poses.TryGetValue(view, out var pose)) pose.Pending = false;
        }

        public static void StopPose(YuriBehaviour view)
        {
            if (view is not (YuriTransform or YuriAnimator) || view == null) return;
            poses.Remove(view);
            view.enabled = false;
        }

        private static void WritePositionRevisions(YuriIdentity entity, PacketWriter writer)
        {
            foreach (var view in entity.Views)
                if (poses.TryGetValue(view, out var pose) && pose.Revision != 0)
                {
                    writer.WriteBool(true);
                    writer.WriteByte(view.ComponentIndex);
                    writer.WriteUInt(pose.Revision);
                }
            writer.WriteBool(false);
        }

        private static void ReadPositionRevisions(YuriIdentity entity, PacketReader reader)
        {
            while (reader.ReadBool())
            {
                byte index = reader.ReadByte();
                uint revision = reader.ReadUInt();
                if (index < entity.Views.Length && poses.TryGetValue(entity.Views[index], out var pose))
                    pose.Revision = revision;
            }
        }

        // 位移重置走有序消息。归属玩家收到重置前发出的移动帧，不能把离座后的角色拉回去。
        public static void ResetPosition(Transform model)
        {
            if (!IsHost || model == null) return;
            foreach (var pose in poses.Values.ToArray())
            {
                if (pose.Movement == null || pose.Movement.target != model) continue;
                pose.Pending = false;
                pose.Revision++;
                var view = pose.View;
                foreach (var guest in RemoteObservers(view.netIdentity))
                    SendTo(guest, Op.PositionReset, writer =>
                    {
                        writer.WriteUInt(view.netId);
                        writer.WriteByte(view.ComponentIndex);
                        writer.WriteUInt(pose.Revision);
                        writer.WriteVector3(model.position);
                        writer.WriteQuaternion(model.rotation);
                    });
            }
        }

        private static void ReadPositionReset(PacketReader reader)
        {
            if (!objects.TryGetValue(reader.ReadUInt(), out var entity) || entity == null) return;
            byte index = reader.ReadByte();
            if (index >= entity.Views.Length || !poses.TryGetValue(entity.Views[index], out var pose)
                || pose.Movement == null || pose.Movement.target == null) return;
            pose.Revision = reader.ReadUInt();
            pose.Pending = false;
            pose.Movement.target.SetPositionAndRotation(reader.ReadVector3(), reader.ReadQuaternion());
        }

        private static void FlushPoses()
        {
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            foreach (var pose in poses.Values.ToArray())
            {
                var view = pose.View;
                if (view == null || !view.isActiveAndEnabled) continue;
                bool local = pose.FromPlayer && (view.isOwned || (IsHost && view.connectionToClient != null))
                    ? view.isOwned : IsHost;
                if (!local) { pose.Apply(); continue; }
                if (IsHost && !HasRemoteObservers(view.netIdentity)) continue;
                if (now - pose.Last < 0.05) continue;
                pose.Last = now;
                using var payload = PacketWriterPool.Get();
                payload.WriteUInt(view.netId);
                payload.WriteByte(view.ComponentIndex);
                payload.WriteUInt(++pose.Sequence);
                payload.WriteUInt(pose.Revision);
                if (pose.Movement != null)
                {
                    Transform target = pose.Movement.target;
                    if (target == null) continue;
                    bool relative = pose.Movement.coordinateSpace == PoseSpace.Local;
                    payload.WriteVector3(relative ? target.localPosition : target.position);
                    payload.WriteQuaternion(relative ? target.localRotation : target.rotation);
                    if (pose.Movement.syncScale) payload.WriteVector3(target.localScale);
                }
                else if (!pose.Animation.TryWritePose(payload)) continue;
                PublishPose(view.netIdentity, payload.ToArraySegment(), null);
            }
        }

        private static void PublishPose(YuriIdentity entity, ArraySegment<byte> payload, Guest except)
        {
            void Copy(PacketWriter w) => w.WriteBytes(payload.Array, payload.Offset, payload.Count);
            if (!IsHost) SendTo(null, Op.Pose, Copy, true);
            else foreach (var guest in RemoteObservers(entity))
                if (guest != except) SendTo(guest, Op.Pose, Copy, true);
        }

        private static void ReadPose(Guest source, PacketReader reader, ArraySegment<byte> packet)
        {
            if (!objects.TryGetValue(reader.ReadUInt(), out var entity) || entity == null) return;
            byte index = reader.ReadByte();
            if (index >= entity.Views.Length || !poses.TryGetValue(entity.Views[index], out var pose)) return;
            if (pose.View == null || !pose.View.isActiveAndEnabled) return;
            if (IsHost && (!pose.FromPlayer || entity.connectionToClient != source)) return;
            if (!IsHost && entity.isOwned && pose.FromPlayer) return;
            uint sequence = reader.ReadUInt();
            if (sequence <= pose.Received || reader.ReadUInt() != pose.Revision) return;
            if (pose.Movement != null)
            {
                var position = reader.ReadVector3();
                var rotation = reader.ReadQuaternion();
                Vector3 scale = pose.Movement.syncScale ? reader.ReadVector3() : Vector3.one;
                float length = Quaternion.Dot(rotation, rotation);
                if (!(position.sqrMagnitude < 1e8f && length > 0.99f && length < 1.01f && scale.sqrMagnitude < 1e6f)) return;
                if (reader.Remaining != 0) return;
                pose.Position = position;
                pose.Rotation = rotation;
                pose.Scale = scale;
                pose.Pending = true;
            }
            else if (!pose.Animation.TryReadPose(reader)) return;
            pose.Received = sequence;
            if (IsHost) PublishPose(entity, new ArraySegment<byte>(packet.Array, packet.Offset + 1, packet.Count - 1), source);
        }
    }
}
