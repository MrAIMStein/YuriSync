using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;

namespace YuriSync.Objects
{
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class ReplicatedAttribute : Attribute
    {
        public string hook;
    }

    /// <summary>
    /// 每个组件类型只解析一次同步声明。每个实例保存自己的上次发布值，逐帧比较不装箱。
    /// 房主的本地视图和来宾读包使用同一份回调定义。
    /// </summary>
    internal sealed class ReplicatedFields
    {
        private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic |
                                             BindingFlags.Public | BindingFlags.DeclaredOnly;

        private abstract class Slot
        {
            internal readonly string Name;
            protected Slot(string name) => Name = name;
            internal abstract bool Changed(YuriBehaviour target, object state);
            internal abstract void Capture(YuriBehaviour target, object state);
            internal abstract void Write(YuriBehaviour target, PacketWriter writer);
            internal abstract void Read(YuriBehaviour target, PacketReader reader, object state);
            internal abstract void Deliver(YuriBehaviour target, object state);
            internal abstract object Begin(YuriBehaviour target);
        }

        private sealed class Field<T> : Slot
        {
            private sealed class Value { public T Published, Notified; }
            private readonly Func<YuriBehaviour, T> get;
            private readonly Action<YuriBehaviour, T> set;
            private readonly Action<YuriBehaviour, T, T> notify;

            public Field(FieldInfo field, string callback) : base(field.Name)
            {
                var target = Expression.Parameter(typeof(YuriBehaviour));
                var instance = Expression.Convert(target, field.DeclaringType);
                var access = Expression.Field(instance, field);
                var value = Expression.Parameter(typeof(T));
                get = Expression.Lambda<Func<YuriBehaviour, T>>(access, target).Compile();
                set = Expression.Lambda<Action<YuriBehaviour, T>>(Expression.Assign(access, value), target, value).Compile();
                if (string.IsNullOrEmpty(callback)) return;
                MethodInfo method = field.DeclaringType.GetMethod(callback, Members | BindingFlags.Static, null,
                    new[] { typeof(T), typeof(T) }, null);
                if (method == null) throw new MissingMethodException(field.DeclaringType.FullName, callback);
                var old = Expression.Parameter(typeof(T));
                var invoke = Expression.Call(method.IsStatic ? null : instance, method, old, value);
                notify = Expression.Lambda<Action<YuriBehaviour, T, T>>(invoke, target, old, value).Compile();
            }

            internal override object Begin(YuriBehaviour target)
            {
                T current = get(target);
                return new Value { Published = current, Notified = current };
            }

            internal override bool Changed(YuriBehaviour target, object state) =>
                !EqualityComparer<T>.Default.Equals(((Value)state).Published, get(target));
            internal override void Capture(YuriBehaviour target, object state) => ((Value)state).Published = get(target);
            internal override void Write(YuriBehaviour target, PacketWriter writer) => writer.Write(get(target));

            internal override void Read(YuriBehaviour target, PacketReader reader, object state)
            {
                T old = get(target);
                T value = reader.Read<T>();
                set(target, value);
                var last = (Value)state;
                last.Published = last.Notified = value;
                if (notify != null && !EqualityComparer<T>.Default.Equals(old, value)) notify(target, old, value);
            }

            internal override void Deliver(YuriBehaviour target, object state)
            {
                if (notify == null) return;
                var last = (Value)state;
                T current = get(target);
                T old = last.Notified;
                if (EqualityComparer<T>.Default.Equals(old, current)) return;
                last.Notified = current;
                notify(target, old, current);
            }
        }

        private static readonly Dictionary<Type, ReplicatedFields> Cache = new();
        private readonly List<Slot> fields = new();
        private readonly List<FieldInfo> collections = new();

        internal static ReplicatedFields Of(Type type)
        {
            if (!Cache.TryGetValue(type, out var layout)) Cache.Add(type, layout = new ReplicatedFields(type));
            return layout;
        }

        private ReplicatedFields(Type type)
        {
            var hierarchy = new Stack<Type>();
            for (var t = type; t != typeof(YuriBehaviour); t = t.BaseType) hierarchy.Push(t);
            foreach (Type current in hierarchy)
            foreach (var field in current.GetFields(Members).OrderBy(f => f.MetadataToken))
            {
                if (typeof(YuriCollection).IsAssignableFrom(field.FieldType))
                {
                    collections.Add(field);
                    continue;
                }
                var declaration = field.GetCustomAttribute<ReplicatedAttribute>();
                if (declaration == null) continue;
                fields.Add((Slot)Activator.CreateInstance(typeof(Field<>).MakeGenericType(field.FieldType),
                    field, declaration.hook));
            }
            if (fields.Count > 64 || collections.Count > 64)
                throw new InvalidOperationException(type.FullName + " 的同步字段或集合超过 64 个，应拆分组件。");
        }

        internal object[] Begin(YuriBehaviour target) => fields.Select(f => f.Begin(target)).ToArray();
        internal YuriCollection[] Collections(YuriBehaviour target) => collections.Select(f =>
            (YuriCollection)f.GetValue(target) ?? throw new InvalidOperationException("未初始化同步集合 " + f.Name)).ToArray();

        internal ulong Mask(YuriBehaviour target, object[] state, bool all)
        {
            ulong result = 0;
            for (int i = 0; i < fields.Count; i++)
                if (all || fields[i].Changed(target, state[i])) result |= 1UL << i;
            return result;
        }

        internal void Capture(YuriBehaviour target, object[] state)
        {
            for (int i = 0; i < fields.Count; i++) fields[i].Capture(target, state[i]);
        }

        internal void Deliver(YuriBehaviour target, object[] state, string name)
        {
            for (int i = fields.Count - 1; i >= 0; --i)
                if (fields[i].Name == name)
                {
                    fields[i].Deliver(target, state[i]);
                    return;
                }
            throw new ArgumentException("未声明的同步字段 " + name, nameof(name));
        }

        internal void Deliver(YuriBehaviour target, object[] state)
        {
            for (int i = 0; i < fields.Count; i++)
            {
                fields[i].Deliver(target, state[i]);
                if (target == null || target.netId == 0) break;
            }
        }

        internal void Write(YuriBehaviour target, PacketWriter writer, ulong mask, bool initial)
        {
            if (!initial && fields.Count > 0) writer.WriteULong(mask);
            for (int i = 0; i < fields.Count; i++)
                if ((mask & (1UL << i)) != 0) fields[i].Write(target, writer);
        }

        internal void Read(YuriBehaviour target, PacketReader reader, object[] state, bool initial)
        {
            if (fields.Count == 0) return;
            ulong mask = initial ? ulong.MaxValue : reader.ReadULong();
            if (!initial && fields.Count < 64 && (mask >> fields.Count) != 0)
                throw new InvalidDataException("房间消息含未声明字段。");
            for (int i = 0; i < fields.Count; i++)
                if ((mask & (1UL << i)) != 0) fields[i].Read(target, reader, state[i]);
        }
    }
}
