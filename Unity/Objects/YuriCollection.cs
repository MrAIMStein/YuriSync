using System;
using System.Collections.Generic;
using System.IO;

namespace YuriSync.Objects
{
    /// <summary>房主唯一可写，完整快照和增量共用版本号。刚加入的玩家不会再回放快照中已有的操作。</summary>
    public abstract class YuriCollection
    {
        public Func<bool> IsWritable = () => true;
        public Func<bool> IsRecording = () => true;
        public bool IsReadOnly => !IsWritable();
        public abstract bool HasChanges { get; }
        public abstract void ClearChanges();
        public abstract void OnSerializeAll(PacketWriter writer);
        public abstract void OnDeserializeAll(PacketReader reader);
        public abstract void OnSerializeDelta(PacketWriter writer);
        public abstract void OnDeserializeDelta(PacketReader reader);

        protected void RequireWrite()
        {
            if (IsReadOnly) throw new InvalidOperationException("只有房主可修改已同步的集合。");
        }
    }

    public abstract class YuriCollection<TChange> : YuriCollection
    {
        private readonly List<TChange> pending = new();
        private ulong revision;
        protected void ResetRevision()
        {
            pending.Clear();
            revision = 0;
        }
        public override bool HasChanges => pending.Count != 0;
        public override void ClearChanges() => pending.Clear();

        protected void Commit(TChange change)
        {
            revision++;
            if (IsRecording()) pending.Add(change);
            else pending.Clear();
            Notify(change);
        }

        protected abstract void WriteAll(PacketWriter writer);
        protected abstract void ReadAll(PacketReader reader);
        protected abstract void WriteChange(PacketWriter writer, TChange change);
        protected abstract TChange ReadChange(PacketReader reader);
        protected abstract void Apply(TChange change);
        protected abstract void Notify(TChange change);

        public sealed override void OnSerializeAll(PacketWriter writer)
        {
            writer.WriteULong(revision);
            WriteAll(writer);
        }

        public sealed override void OnDeserializeAll(PacketReader reader)
        {
            ulong current = reader.ReadULong();
            ReadAll(reader);
            pending.Clear();
            revision = current;
        }

        public sealed override void OnSerializeDelta(PacketWriter writer)
        {
            writer.WriteULong(revision - (ulong)pending.Count);
            writer.WriteUInt((uint)pending.Count);
            foreach (var change in pending) WriteChange(writer, change);
        }

        public sealed override void OnDeserializeDelta(PacketReader reader)
        {
            ulong before = reader.ReadULong();
            int count = reader.Count(reader.ReadUInt());
            if (before > revision || ulong.MaxValue - before < (ulong)count)
                throw new InvalidDataException("收到不连续的集合版本，需要重新同步。");
            for (int i = 0; i < count; i++)
            {
                var change = ReadChange(reader);
                if (++before <= revision) continue;
                Apply(change);
                revision = before;
            }
        }
    }
}
