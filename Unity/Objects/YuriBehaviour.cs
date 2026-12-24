using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace YuriSync.Objects
{
    public enum YuriAudience { Observers, Owner }
    public enum YuriAuthority { ServerToClient, ClientToServer }

    /// <summary>在房间内登记的同步视图。静态字段布局由声明建立，生命周期、收发与权限由房间调度。</summary>
    public abstract class YuriBehaviour : MonoBehaviour
    {
        [HideInInspector] public YuriAudience syncMode;
        [HideInInspector] public YuriAuthority syncDirection;
        [HideInInspector] public float syncInterval;

        private YuriIdentity identity;
        public YuriIdentity netIdentity
        {
            get => identity != null ? identity : identity = GetComponentInParent<YuriIdentity>(true);
            internal set => identity = value;
        }

        public uint netId => netIdentity == null ? 0u : identity.netId;
        public bool isServer => netIdentity != null && identity.isServer;
        public bool isClient => netIdentity != null && identity.isClient;
        public bool isOwned => netIdentity != null && identity.isOwned;
        public bool isLocalPlayer => netIdentity != null && identity.isLocalPlayer;
        public RoomPeer connectionToClient => netIdentity == null ? null : identity.connectionToClient;
        public RoomConnection connectionToServer => netIdentity == null ? null : identity.connectionToServer;
        public byte ComponentIndex { get; internal set; }

        private ReplicatedFields layout;
        private object[] state;
        private YuriCollection[] lists;
        private bool force;
        private double nextPublish;
        public IReadOnlyList<YuriCollection> Collections { get { EnsureSchema(); return lists; } }

        internal void Attach(YuriIdentity entity, byte index)
        {
            netIdentity = entity;
            ComponentIndex = index;
            EnsureSchema();
        }

        private void EnsureSchema()
        {
            if (state != null) return;
            layout = ReplicatedFields.Of(GetType());
            lists = layout.Collections(this);
            state = layout.Begin(this);
        }

        internal void BeginSync()
        {
            EnsureSchema();
            state = layout.Begin(this);
            foreach (var list in lists)
            {
                list.ClearChanges();
                list.IsWritable = () => isServer;
                list.IsRecording = HasRecipients;
            }
            force = false;
            nextPublish = 0;
        }

        private bool HasRecipients()
        {
            if (!isServer) return false;
            var observers = identity.observers;
            if (syncMode == YuriAudience.Owner)
                return connectionToClient != null && connectionToClient.connectionId != 0 &&
                       observers.ContainsKey(connectionToClient.connectionId);
            return observers.Count > (observers.ContainsKey(0) ? 1 : 0);
        }

        internal void EndSync()
        {
            foreach (var list in lists)
            {
                list.ClearChanges();
                list.IsWritable = () => true;
                list.IsRecording = () => false;
            }
            state = null;
        }

        private ulong CollectionMask()
        {
            ulong mask = 0;
            for (int i = 0; i < lists.Length; i++) if (lists[i].HasChanges) mask |= 1UL << i;
            return mask;
        }

        public void SetDirty() => force = true;

        public bool IsDirty()
        {
            EnsureSchema();
            if (syncInterval > 0 && Time.unscaledTimeAsDouble < nextPublish) return false;
            return force || CollectionMask() != 0 || layout.Mask(this, state, false) != 0;
        }

        /// <summary>按顺序发布相互依赖的状态时，先交付房主本地回调，远端仍随正常增量发送。</summary>
        protected void DeliverHostChange(string field)
        {
            if (!isClient || !isServer) return;
            EnsureSchema();
            layout.Deliver(this, state, field);
        }

        public void DeliverHostChanges()
        {
            EnsureSchema();
            layout.Deliver(this, state);
        }

        public void ClearAllDirtyBits()
        {
            EnsureSchema();
            layout.Capture(this, state);
            foreach (var list in lists) list.ClearChanges();
            force = false;
            if (syncInterval > 0) nextPublish = Time.unscaledTimeAsDouble + syncInterval;
        }

        public virtual void OnSerialize(PacketWriter writer, bool initialState)
        {
            WriteCollections(writer, initialState);
            WriteFields(writer, initialState);
        }

        public void WriteCollections(PacketWriter writer, bool initial)
        {
            EnsureSchema();
            if (lists.Length == 0) return;
            if (initial)
            {
                foreach (var list in lists) list.OnSerializeAll(writer);
                return;
            }
            ulong mask = CollectionMask();
            writer.WriteULong(mask);
            for (int i = 0; i < lists.Length; i++)
                if ((mask & (1UL << i)) != 0) lists[i].OnSerializeDelta(writer);
        }

        protected void WriteFields(PacketWriter writer, bool initial)
        {
            EnsureSchema();
            layout.Write(this, writer, layout.Mask(this, state, initial || force), initial);
        }

        public virtual void OnDeserialize(PacketReader reader, bool initialState)
        {
            EnsureSchema();
            if (initialState)
            {
                foreach (var list in lists) list.OnDeserializeAll(reader);
            }
            else if (lists.Length != 0)
            {
                ulong mask = reader.ReadULong();
                if (lists.Length < 64 && (mask >> lists.Length) != 0)
                    throw new InvalidDataException("房间消息含未声明集合。");
                for (int i = 0; i < lists.Length; i++)
                    if ((mask & (1UL << i)) != 0) lists[i].OnDeserializeDelta(reader);
            }
            ReadFields(reader, initialState);
        }

        protected void ReadFields(PacketReader reader, bool initial)
        {
            EnsureSchema();
            layout.Read(this, reader, state, initial);
        }

        public virtual void OnStartServer() { }
        public virtual void OnStartClient() { }
        public virtual void OnStartLocalPlayer() { }
        public virtual void OnStartAuthority() { }
        public virtual void OnStopAuthority() { }
        public virtual void OnStopLocalPlayer() { }
        public virtual void OnStopClient() { }
        public virtual void OnStopServer() { }
    }
}
