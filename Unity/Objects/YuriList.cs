using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;

namespace YuriSync.Objects
{
    /// <summary>有序的房间数据。没有其他观察者时不保留变更历史。</summary>
    public sealed class YuriList<T> : YuriCollection<YuriList<T>.Change>, IList<T>, IReadOnlyList<T>
    {
        public enum Operation : byte { Add, Insert, Replace, Remove, Clear }
        public readonly struct Change
        {
            internal readonly Operation Op;
            internal readonly int Index;
            internal readonly T Old;
            internal readonly T Value;
            internal Change(Operation op, int index, T old, T value)
            { Op = op; Index = index; Old = old; Value = value; }
        }

        private readonly List<T> items = new();
        public event Action<Operation, int, T, T> Callback;
        public int Count => items.Count;
        public T this[int index]
        {
            get => items[index];
            set
            {
                RequireWrite();
                T previous = items[index];
                if (EqualityComparer<T>.Default.Equals(previous, value)) return;
                items[index] = value;
                Commit(new Change(Operation.Replace, index, previous, value));
            }
        }

        public bool Contains(T value) => items.Contains(value);
        public int IndexOf(T value) => items.IndexOf(value);
        public void CopyTo(T[] array, int index) => items.CopyTo(array, index);
        public List<T>.Enumerator GetEnumerator() => items.GetEnumerator();
        IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public void Add(T value)
        {
            RequireWrite();
            items.Add(value);
            Commit(new Change(Operation.Add, Count - 1, default, value));
        }

        public void AddRange(IEnumerable<T> values)
        {
            foreach (var value in values) Add(value);
        }

        public void Insert(int index, T value)
        {
            RequireWrite();
            items.Insert(index, value);
            Commit(new Change(Operation.Insert, index, default, value));
        }

        public bool Remove(T value)
        {
            int index = IndexOf(value);
            if (index < 0) return false;
            RemoveAt(index);
            return true;
        }

        public void RemoveAt(int index)
        {
            RequireWrite();
            T old = items[index];
            items.RemoveAt(index);
            Commit(new Change(Operation.Remove, index, old, default));
        }

        public void Clear()
        {
            RequireWrite();
            if (Count == 0) return;
            items.Clear();
            Commit(new Change(Operation.Clear, 0, default, default));
        }

        protected override void WriteAll(PacketWriter writer)
        {
            writer.WriteUInt((uint)Count);
            foreach (var value in items) writer.Write(value);
        }

        protected override void ReadAll(PacketReader reader)
        {
            int n = reader.Count(reader.ReadUInt());
            items.Clear();
            for (int i = 0; i < n; i++) items.Add(reader.Read<T>());
        }

        protected override void WriteChange(PacketWriter writer, Change c)
        {
            writer.WriteByte((byte)c.Op);
            if (c.Op == Operation.Clear) return;
            writer.WriteInt(c.Index);
            if (c.Op != Operation.Remove) writer.Write(c.Value);
        }

        protected override Change ReadChange(PacketReader reader)
        {
            var op = (Operation)reader.ReadByte();
            if (op > Operation.Clear) throw new InvalidDataException("无效的列表操作。");
            if (op == Operation.Clear) return new Change(op, 0, default, default);
            return new Change(op, reader.ReadInt(), default, op == Operation.Remove ? default : reader.Read<T>());
        }

        protected override void Apply(Change c)
        {
            int i = c.Index;
            T old = default;
            switch (c.Op)
            {
                case Operation.Insert when (uint)i <= Count: items.Insert(i, c.Value); break;
                case Operation.Add when i == Count: items.Add(c.Value); break;
                case Operation.Clear: items.Clear(); break;
                case Operation.Replace when (uint)i < Count: old = items[i]; items[i] = c.Value; break;
                case Operation.Remove when (uint)i < Count: old = items[i]; items.RemoveAt(i); break;
                default: throw new InvalidDataException("同步列表位置与快照不一致。");
            }
            Notify(new Change(c.Op, i, old, c.Value));
        }

        protected override void Notify(Change c) => Callback?.Invoke(c.Op, c.Index, c.Old, c.Value);
    }
}
