using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using UnityEngine;

namespace YuriSync.Objects
{
    public interface IRoomMessage { }

    /// <summary>
    /// 按本地声明构造一次双向读写器，不接收远端给出的类型名。
    /// 有长度或兼容约束的协议可以显式登记专用读写器，嵌套字段同样经过登记入口。
    /// </summary>
    public static class PacketCodec<T>
    {
        public static Action<PacketWriter, T> Write = (writer, value) => Default.Codec.Encode(writer, value);
        public static Func<PacketReader, T> Read = reader => Default.Codec.Decode(reader);

        private static class Default
        {
            internal static readonly WireType<T> Codec = WireTypes.Create<T>();
        }
    }

    internal interface IWireType
    {
        void Put(PacketWriter writer, object value);
        object Get(PacketReader reader);
    }

    internal sealed class WireType<T> : IWireType
    {
        internal readonly Action<PacketWriter, T> Encode;
        internal readonly Func<PacketReader, T> Decode;

        internal WireType(Action<PacketWriter, T> write, Func<PacketReader, T> read)
        {
            Encode = write;
            Decode = read;
        }

        // 字段可以在显式登记之后才开始同步，不能缓存旧的委托。
        public void Put(PacketWriter writer, object value) => writer.Write((T)value);
        public object Get(PacketReader reader) => reader.Read<T>();
    }

    internal static class WireTypes
    {
        private const int MaxDepth = 48;
        private static readonly Dictionary<Type, IWireType> Basic = new()
        {
            [typeof(byte)] = new WireType<byte>((w, x) => w.WriteByte(x), r => r.ReadByte()),
            [typeof(sbyte)] = new WireType<sbyte>((w, x) => w.WriteByte(unchecked((byte)x)), r => unchecked((sbyte)r.ReadByte())),
            [typeof(bool)] = new WireType<bool>((w, x) => w.WriteBool(x), r => r.ReadBool()),
            [typeof(char)] = new WireType<char>((w, x) => w.WriteUShort(x), r => (char)r.ReadUShort()),
            [typeof(short)] = new WireType<short>((w, x) => w.WriteShort(x), r => r.ReadShort()),
            [typeof(ushort)] = new WireType<ushort>((w, x) => w.WriteUShort(x), r => r.ReadUShort()),
            [typeof(int)] = new WireType<int>((w, x) => w.WriteInt(x), r => r.ReadInt()),
            [typeof(uint)] = new WireType<uint>((w, x) => w.WriteUInt(x), r => r.ReadUInt()),
            [typeof(long)] = new WireType<long>((w, x) => w.WriteLong(x), r => r.ReadLong()),
            [typeof(ulong)] = new WireType<ulong>((w, x) => w.WriteULong(x), r => r.ReadULong()),
            [typeof(double)] = new WireType<double>((w, x) => w.WriteDouble(x), r => r.ReadDouble()),
            [typeof(float)] = new WireType<float>((w, x) => w.WriteFloat(x), r => r.ReadFloat()),
            [typeof(string)] = new WireType<string>((w, x) => w.WriteString(x), r => r.ReadString()),
            [typeof(Guid)] = new WireType<Guid>((w, x) => w.WriteGuid(x), r => r.ReadGuid()),
            [typeof(Vector2)] = new WireType<Vector2>((w, x) => { w.WriteFloat(x.x); w.WriteFloat(x.y); },
                r => new Vector2(r.ReadFloat(), r.ReadFloat())),
            [typeof(Vector3)] = new WireType<Vector3>((w, x) => w.WriteVector3(x), r => r.ReadVector3()),
            [typeof(Quaternion)] = new WireType<Quaternion>((w, x) => w.WriteQuaternion(x), r => r.ReadQuaternion()),
            [typeof(byte[])] = new WireType<byte[]>((w, x) => w.WriteArraySegmentAndSize(x == null ? default : new ArraySegment<byte>(x)),
                r => { var b = r.ReadArraySegmentAndSize(); return b.Array == null ? null : b.ToArray(); }),
            [typeof(ArraySegment<byte>)] = new WireType<ArraySegment<byte>>((w, x) => w.WriteArraySegmentAndSize(x),
                r => r.ReadArraySegmentAndSize())
        };

        internal static IWireType For(Type type) => (IWireType)typeof(WireTypes)
            .GetMethod(nameof(ForField), BindingFlags.Static | BindingFlags.NonPublic)
            .MakeGenericMethod(type).Invoke(null, null);
        private static IWireType ForField<T>() => new WireType<T>(PacketCodec<T>.Write, PacketCodec<T>.Read);

        internal static WireType<T> Create<T>()
        {
            Type type = typeof(T);
            if (Basic.TryGetValue(type, out var basic)) return (WireType<T>)basic;
            if (type.IsEnum)
            {
                var number = For(Enum.GetUnderlyingType(type));
                return new WireType<T>((w, x) => number.Put(w, Convert.ChangeType(x, Enum.GetUnderlyingType(type))),
                    r => (T)Enum.ToObject(type, number.Get(r)));
            }

            if (type.IsArray && type.GetArrayRank() == 1) return Sequence<T>(nameof(ArrayOf), type.GetElementType());
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
                return Sequence<T>(nameof(ListOf), type.GenericTypeArguments[0]);
            if (type.IsArray || type.IsInterface || type.IsAbstract || type.IsGenericType ||
                typeof(UnityEngine.Object).IsAssignableFrom(type) || typeof(Delegate).IsAssignableFrom(type) ||
                type == typeof(object) || type.IsPointer || type.IsPrimitive)
                throw new NotSupportedException("不支持的同步类型 " + type);
            return Record<T>();
        }

        private static WireType<T> Sequence<T>(string name, Type element) => (WireType<T>)typeof(WireTypes)
            .GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(element).Invoke(null, null);

        private static int Size(PacketReader reader)
        {
            int count = reader.ReadInt();
            return count == -1 ? -1 : reader.Count((uint)count);
        }

        private static WireType<T[]> ArrayOf<T>() => new((w, values) =>
        {
            w.WriteInt(values?.Length ?? -1);
            if (values != null) foreach (var value in values) w.Write(value);
        }, r =>
        {
            int count = Size(r);
            if (count < 0) return null;
            var result = new T[count];
            for (int i = 0; i < count; i++) result[i] = r.Read<T>();
            return result;
        });

        private static WireType<List<T>> ListOf<T>() => new((w, values) =>
        {
            w.WriteInt(values?.Count ?? -1);
            if (values != null) foreach (var value in values) w.Write(value);
        }, r =>
        {
            int count = Size(r);
            if (count < 0) return null;
            var result = new List<T>(count);
            for (int i = 0; i < count; i++) result.Add(r.Read<T>());
            return result;
        });

        // 字段顺序由继承层次和程序集元数据顺序决定，避免依赖反射枚举的隐含顺序。
        private static WireType<T> Record<T>()
        {
            Type type = typeof(T);
            var fields = type.GetFields(BindingFlags.Public | BindingFlags.Instance)
                .Where(f => !f.IsNotSerialized).OrderBy(f => f.DeclaringType.FullName, StringComparer.Ordinal)
                .ThenBy(f => f.MetadataToken).ToArray();
            if (fields.Any(f => f.IsInitOnly))
                throw new NotSupportedException("消息字段应可写，或登记专用读写器 " + type);
            var value = Expression.Parameter(type, "value");
            var writer = Expression.Parameter(typeof(PacketWriter), "writer");
            var reader = Expression.Parameter(typeof(PacketReader), "reader");
            var writes = new List<Expression>();
            var reads = new List<MemberBinding>();
            foreach (var field in fields)
            {
                var args = new[] { field.FieldType };
                writes.Add(Expression.Call(writer, nameof(PacketWriter.Write), args, Expression.Field(value, field)));
                reads.Add(Expression.Bind(field, Expression.Call(reader, nameof(PacketReader.Read), args)));
            }
            writes.Add(Expression.Empty());
            var encode = Expression.Lambda<Action<PacketWriter, T>>(Expression.Block(writes), writer, value).Compile();
            var decode = Expression.Lambda<Func<PacketReader, T>>(Expression.MemberInit(Expression.New(type), reads), reader).Compile();
            if (type.IsValueType) return new WireType<T>(encode, decode);
            return new WireType<T>((w, x) =>
            {
                w.WriteBool(x != null);
                if (x == null) return;
                if (w.Depth >= MaxDepth) throw new InvalidDataException("房间消息嵌套过深。");
                w.Depth++;
                try { encode(w, x); }
                finally { w.Depth--; }
            }, r =>
            {
                if (!r.ReadBool()) return default;
                if (r.Depth >= MaxDepth) throw new InvalidDataException("房间消息嵌套过深。");
                r.Depth++;
                try { return decode(r); }
                finally { r.Depth--; }
            });
        }
    }
}
