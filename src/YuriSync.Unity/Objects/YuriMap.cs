using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;

namespace YuriSync.Objects
{
    public sealed class YuriMap<TKey, TValue> : YuriCollection<YuriMap<TKey, TValue>.Change>,
        IDictionary<TKey, TValue>, IReadOnlyDictionary<TKey, TValue>
    {
        public enum Operation : byte { Add, Replace, Remove, Clear }
        public readonly struct Change
        {
            internal readonly Operation Op;
            internal readonly TKey Key;
            internal readonly TValue Value;
            internal Change(Operation op, TKey key, TValue value)
            { Op = op; Key = key; Value = value; }
        }

        private readonly Dictionary<TKey, TValue> items = new();
        public event Action<Operation, TKey, TValue> Callback;
        public int Count => items.Count;
        public ICollection<TKey> Keys => items.Keys;
        public ICollection<TValue> Values => items.Values;
        IEnumerable<TKey> IReadOnlyDictionary<TKey, TValue>.Keys => items.Keys;
        IEnumerable<TValue> IReadOnlyDictionary<TKey, TValue>.Values => items.Values;
        public TValue this[TKey key]
        {
            get => items[key];
            set
            {
                RequireWrite();
                bool present = items.ContainsKey(key);
                items[key] = value;
                Commit(new Change(present ? Operation.Replace : Operation.Add, key, value));
            }
        }

        public bool TryGetValue(TKey key, out TValue value) => items.TryGetValue(key, out value);
        public bool ContainsKey(TKey key) => items.ContainsKey(key);
        // 离开房间时丢弃本地副本，不构造一条会发给其他玩家的清空指令。
        public void DiscardReplica()
        {
            items.Clear();
            ResetRevision();
        }
        public bool Contains(KeyValuePair<TKey, TValue> pair) => ((ICollection<KeyValuePair<TKey, TValue>>)items).Contains(pair);
        public void CopyTo(KeyValuePair<TKey, TValue>[] array, int index) =>
            ((ICollection<KeyValuePair<TKey, TValue>>)items).CopyTo(array, index);
        public Dictionary<TKey, TValue>.Enumerator GetEnumerator() => items.GetEnumerator();
        IEnumerator<KeyValuePair<TKey, TValue>> IEnumerable<KeyValuePair<TKey, TValue>>.GetEnumerator() => GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public void Add(KeyValuePair<TKey, TValue> pair) => Add(pair.Key, pair.Value);
        public void Add(TKey key, TValue value)
        {
            RequireWrite();
            items.Add(key, value);
            Commit(new Change(Operation.Add, key, value));
        }

        public bool Remove(KeyValuePair<TKey, TValue> pair) => Contains(pair) && Remove(pair.Key);
        public bool Remove(TKey key)
        {
            RequireWrite();
            if (!items.TryGetValue(key, out var old)) return false;
            items.Remove(key);
            Commit(new Change(Operation.Remove, key, old));
            return true;
        }

        public void Clear()
        {
            RequireWrite();
            if (Count == 0) return;
            items.Clear();
            Commit(new Change(Operation.Clear, default, default));
        }

        protected override void WriteAll(PacketWriter writer)
        {
            writer.WriteUInt((uint)Count);
            foreach (var pair in items) { writer.Write(pair.Key); writer.Write(pair.Value); }
        }

        protected override void ReadAll(PacketReader reader)
        {
            int n = reader.Count(reader.ReadUInt());
            items.Clear();
            for (int i = 0; i < n; i++) items.Add(reader.Read<TKey>(), reader.Read<TValue>());
        }

        protected override void WriteChange(PacketWriter writer, Change c)
        {
            writer.WriteByte((byte)c.Op);
            if (c.Op != Operation.Clear) writer.Write(c.Key);
            if (c.Op == Operation.Add || c.Op == Operation.Replace) writer.Write(c.Value);
        }

        protected override Change ReadChange(PacketReader reader)
        {
            var op = (Operation)reader.ReadByte();
            if (op > Operation.Clear) throw new InvalidDataException("无效的映射操作。");
            TKey key = op == Operation.Clear ? default : reader.Read<TKey>();
            return new Change(op, key, op == Operation.Add || op == Operation.Replace ? reader.Read<TValue>() : default);
        }

        protected override void Apply(Change c)
        {
            switch (c.Op)
            {
                case Operation.Add: items.Add(c.Key, c.Value); break;
                case Operation.Replace when items.ContainsKey(c.Key): items[c.Key] = c.Value; break;
                case Operation.Clear: items.Clear(); break;
                case Operation.Remove when items.TryGetValue(c.Key, out var old):
                    items.Remove(c.Key);
                    c = new Change(c.Op, c.Key, old);
                    break;
                default: throw new InvalidDataException("同步映射的键与快照不一致。");
            }
            Notify(c);
        }

        protected override void Notify(Change c) => Callback?.Invoke(c.Op, c.Key, c.Value);
    }
}
