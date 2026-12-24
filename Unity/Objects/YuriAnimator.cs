using System;
using System.IO;
using System.Linq;
using UnityEngine;

namespace YuriSync.Objects
{
    /// <summary>入房可靠首包恢复各层进度。实时帧只同步可写参数，复用相同的参数布局。</summary>
    public sealed class YuriAnimator : YuriBehaviour
    {
        public bool clientAuthority;
        public Animator animator;

        private RuntimeAnimatorController controller;
        private AnimatorControllerParameter[] parameters;
        private int[] integral, animationHash;
        private float[] floating, normalizedTime, weights;
        private byte[] pending;

        private void Reset() => animator = GetComponent<Animator>();
        private void Awake()
        {
            if (animator == null) animator = GetComponent<Animator>();
            Prepare();
        }

        private bool Prepare()
        {
            if (animator == null || animator.runtimeAnimatorController == null) return false;
            if (controller != animator.runtimeAnimatorController || parameters == null || animationHash.Length != animator.layerCount)
            {
                controller = animator.runtimeAnimatorController;
                parameters = animator.parameters.Where(p => p.type != AnimatorControllerParameterType.Trigger &&
                    !animator.IsParameterControlledByCurve(p.nameHash)).Take(128).ToArray();
                integral = new int[parameters.Length];
                floating = new float[parameters.Length];
                animationHash = new int[animator.layerCount];
                normalizedTime = new float[animationHash.Length];
                weights = new float[animationHash.Length];
            }
            return animator.isInitialized;
        }

        public override void OnSerialize(PacketWriter writer, bool initialState)
        {
            if (!initialState) return;
            bool ready = enabled && Prepare();
            writer.WriteBool(ready);
            if (!ready) return;
            writer.WriteUShort(checked((ushort)animationHash.Length));
            for (int i = 0; i < animationHash.Length; i++)
            {
                var state = animator.IsInTransition(i) ? animator.GetNextAnimatorStateInfo(i)
                    : animator.GetCurrentAnimatorStateInfo(i);
                writer.WriteInt(state.fullPathHash);
                writer.WriteFloat(state.normalizedTime);
                writer.WriteFloat(animator.GetLayerWeight(i));
            }
            WriteParameters(writer);
        }

        public override void OnDeserialize(PacketReader reader, bool initialState)
        {
            if (!initialState) return;
            pending = null;
            if (!reader.ReadBool()) return;
            // 人物模型在同一帧激活时，动画器可能还没绑定控制器。保留首包直到首次采样。
            if (!Prepare()) { pending = reader.ReadBytes(reader.Remaining); return; }
            ReadInitial(reader);
        }

        private void LateUpdate()
        {
            if (pending == null || !Prepare()) return;
            var bytes = pending;
            pending = null;
            ReadInitial(new PacketReader(bytes));
        }

        private void ReadInitial(PacketReader reader)
        {
            if (reader.ReadUShort() != animationHash.Length)
                throw new InvalidDataException("角色动画层数与房主不一致。");
            for (int i = 0; i < animationHash.Length; i++)
            {
                animationHash[i] = reader.ReadInt();
                normalizedTime[i] = reader.ReadFloat();
                weights[i] = reader.ReadFloat();
                if (!float.IsFinite(normalizedTime[i]) || !float.IsFinite(weights[i]))
                    throw new InvalidDataException("角色动画首包包含无效进度。");
            }
            if (!ReadParameters(reader)) throw new InvalidDataException("角色动画参数与房主不一致。");
            for (int i = 0; i < animationHash.Length; i++)
            {
                if (i > 0) animator.SetLayerWeight(i, weights[i]);
                if (animationHash[i] != 0 && animator.HasState(i, animationHash[i]))
                    animator.Play(animationHash[i], i, normalizedTime[i]);
            }
        }

        public bool TryWritePose(PacketWriter writer)
        {
            if (!Prepare()) return false;
            WriteParameters(writer);
            return true;
        }

        private void WriteParameters(PacketWriter writer)
        {
            writer.WriteByte((byte)parameters.Length);
            foreach (var p in parameters)
            {
                if (p.type == AnimatorControllerParameterType.Bool) writer.WriteBool(animator.GetBool(p.nameHash));
                else if (p.type == AnimatorControllerParameterType.Float) writer.WriteFloat(animator.GetFloat(p.nameHash));
                else writer.WriteInt(animator.GetInteger(p.nameHash));
            }
        }

        public bool TryReadPose(PacketReader reader)
        {
            if (!Prepare()) return false;
            // 可靠首包先于后续姿态生效，防止重绑时回滚到旧姿势。
            if (pending != null)
            {
                var bytes = pending;
                pending = null;
                ReadInitial(new PacketReader(bytes));
            }
            return ReadParameters(reader);
        }

        private bool ReadParameters(PacketReader reader)
        {
            if (reader.ReadByte() != parameters.Length) return false;
            // 校验完整帧后再写入，截断或非法帧不能只改写一半动画参数。
            for (int i = 0; i < parameters.Length; i++)
            {
                var type = parameters[i].type;
                if (type == AnimatorControllerParameterType.Bool) integral[i] = reader.ReadBool() ? 1 : 0;
                else if (type == AnimatorControllerParameterType.Float)
                {
                    float value = reader.ReadFloat();
                    if (!(Mathf.Abs(value) < 1e6f)) return false;
                    floating[i] = value;
                }
                else integral[i] = reader.ReadInt();
            }
            if (reader.Remaining != 0) return false;
            for (int i = 0; i < parameters.Length; i++)
            {
                var p = parameters[i];
                if (p.type == AnimatorControllerParameterType.Bool) animator.SetBool(p.nameHash, integral[i] != 0);
                else if (p.type == AnimatorControllerParameterType.Float) animator.SetFloat(p.nameHash, floating[i]);
                else animator.SetInteger(p.nameHash, integral[i]);
            }
            return true;
        }
    }
}
