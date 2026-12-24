using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace YuriSync.Objects
{
    /// <summary>房间消息按小端顺序编码。长度不含数据类型，解码端只认本地登记的消息结构。</summary>
    public sealed class PacketWriter : IDisposable
    {
        internal static readonly UTF8Encoding Utf8 = new(false, true);
        public const int MaxStringLength = ushort.MaxValue - 1;
        internal const int MaxBytes = 16 * 1024 * 1024;
        private byte[] bytes = new byte[256];
        private int cursor;
        internal bool Pooled;
        internal int Depth;

        public int Position
        {
            get => cursor;
            set
            {
                if (value < 0 || value > bytes.Length) throw new ArgumentOutOfRangeException(nameof(value));
                cursor = value;
            }
        }

        private Span<byte> Reserve(int amount)
        {
            if ((uint)amount > MaxBytes - cursor) throw new InvalidDataException("房间消息超过长度限制。");
            var offset = cursor;
            var end = offset + amount;
            if (end > bytes.Length) Array.Resize(ref bytes, Math.Min(MaxBytes, Math.Max(end, bytes.Length * 2)));
            cursor = end;
            return bytes.AsSpan(offset, amount);
        }

        public void Reset() { cursor = 0; Depth = 0; }
        public ArraySegment<byte> ToArraySegment() => new(bytes, 0, cursor);
        public byte[] ToArray() => bytes.AsSpan(0, cursor).ToArray();
        public void WriteByte(byte value) => Reserve(1)[0] = value;
        public void WriteBool(bool value) => WriteByte(value ? (byte)1 : (byte)0);
        public void WriteShort(short value) => BinaryPrimitives.WriteInt16LittleEndian(Reserve(2), value);
        public void WriteUShort(ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(Reserve(2), value);
        public void WriteInt(int value) => BinaryPrimitives.WriteInt32LittleEndian(Reserve(4), value);
        public void WriteUInt(uint value) => BinaryPrimitives.WriteUInt32LittleEndian(Reserve(4), value);
        public void WriteLong(long value) => BinaryPrimitives.WriteInt64LittleEndian(Reserve(8), value);
        public void WriteULong(ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(Reserve(8), value);
        public void WriteFloat(float value) => WriteInt(BitConverter.SingleToInt32Bits(value));
        public void WriteDouble(double value) => WriteLong(BitConverter.DoubleToInt64Bits(value));
        public void WriteGuid(Guid value) => value.TryWriteBytes(Reserve(16));
        public void WriteVector3(Vector3 v) { WriteFloat(v.x); WriteFloat(v.y); WriteFloat(v.z); }
        public void WriteQuaternion(Quaternion q) { WriteFloat(q.x); WriteFloat(q.y); WriteFloat(q.z); WriteFloat(q.w); }
        public void WriteBytes(byte[] data, int offset, int size) => data.AsSpan(offset, size).CopyTo(Reserve(size));
        public void WriteArraySegmentAndSize(ArraySegment<byte> data)
        {
            WriteUInt(data.Array == null ? 0u : (uint)data.Count + 1);
            if (data.Count > 0) WriteBytes(data.Array, data.Offset, data.Count);
        }

        public void WriteString(string text)
        {
            if (text == null) { WriteUShort(0); return; }
            int size = Utf8.GetByteCount(text);
            if (size > MaxStringLength) throw new InvalidDataException("字符串超过房间协议长度限制。");
            WriteUShort((ushort)(size + 1));
            Utf8.GetBytes(text.AsSpan(), Reserve(size));
        }

        public void Write<T>(T value) => PacketCodec<T>.Write(this, value);
        public void Dispose()
        {
            if (!Pooled) return;
            Pooled = false;
            Reset();
            if (bytes.Length <= 262144) PacketWriterPool.Return(this);
        }
    }

    public sealed class PacketReader : IDisposable
    {
        private ArraySegment<byte> bytes;
        private int cursor;
        private int elements;
        internal bool Pooled;
        internal int Depth;
        public int Remaining => bytes.Count - cursor;
        public int Position
        {
            get => cursor;
            set
            {
                if ((uint)value > bytes.Count) throw new EndOfStreamException();
                cursor = value;
            }
        }

        public PacketReader(byte[] data) : this(new ArraySegment<byte>(data)) { }
        public PacketReader(ArraySegment<byte> data) => Reset(data);

        internal void Reset(ArraySegment<byte> data)
        {
            if (data.Count > PacketWriter.MaxBytes) throw new InvalidDataException("房间消息过大。");
            bytes = data;
            Depth = cursor = elements = 0;
        }

        private int Take(int amount)
        {
            if ((uint)amount > Remaining) throw new EndOfStreamException("房间消息不完整。");
            int offset = bytes.Offset + cursor;
            cursor += amount;
            return offset;
        }

        // 先限制总元素数，避免畸形长度在读包前触发大块分配。字节数组单独按实际余量校验。
        internal int Count(uint count)
        {
            if (count > 131072 - elements) throw new InvalidDataException("消息集合超出限制。");
            elements += (int)count;
            return (int)count;
        }

        private ReadOnlySpan<byte> ReadSpan(int size) => bytes.Array.AsSpan(Take(size), size);
        public byte ReadByte() => bytes.Array[Take(1)];
        public bool ReadBool() => ReadByte() switch
        {
            0 => false, 1 => true, _ => throw new InvalidDataException("无效的布尔标志。")
        };
        public short ReadShort() => BinaryPrimitives.ReadInt16LittleEndian(ReadSpan(2));
        public ushort ReadUShort() => BinaryPrimitives.ReadUInt16LittleEndian(ReadSpan(2));
        public int ReadInt() => BinaryPrimitives.ReadInt32LittleEndian(ReadSpan(4));
        public uint ReadUInt() => BinaryPrimitives.ReadUInt32LittleEndian(ReadSpan(4));
        public long ReadLong() => BinaryPrimitives.ReadInt64LittleEndian(ReadSpan(8));
        public ulong ReadULong() => BinaryPrimitives.ReadUInt64LittleEndian(ReadSpan(8));
        public float ReadFloat() => BitConverter.Int32BitsToSingle(ReadInt());
        public double ReadDouble() => BitConverter.Int64BitsToDouble(ReadLong());
        public Guid ReadGuid() => new(ReadSpan(16));
        public Vector3 ReadVector3() => new(ReadFloat(), ReadFloat(), ReadFloat());
        public Quaternion ReadQuaternion() => new(ReadFloat(), ReadFloat(), ReadFloat(), ReadFloat());
        public byte[] ReadBytes(int count) => ReadSpan(count).ToArray();
        public ArraySegment<byte> ReadBytesSegment(int count) => new(bytes.Array, Take(count), count);
        public ArraySegment<byte> ReadArraySegmentAndSize()
        {
            uint size = ReadUInt();
            if (size == 0) return default;
            if (size - 1 > Remaining) throw new EndOfStreamException("分段长度大于消息余量。");
            return ReadBytesSegment((int)size - 1);
        }

        public string ReadString()
        {
            ushort size = ReadUShort();
            return size == 0 ? null : PacketWriter.Utf8.GetString(ReadSpan(size - 1));
        }

        public T Read<T>() => PacketCodec<T>.Read(this);
        public void Dispose()
        {
            if (!Pooled) return;
            Pooled = false;
            Reset(default);
            PacketReaderPool.Return(this);
        }
    }

    public static class PacketWriterPool
    {
        [ThreadStatic] private static Stack<PacketWriter> pool;
        public static PacketWriter Get()
        {
            var result = pool?.Count > 0 ? pool.Pop() : new PacketWriter();
            result.Pooled = true;
            return result;
        }
        internal static void Return(PacketWriter writer)
        {
            pool ??= new Stack<PacketWriter>();
            if (pool.Count < 16) pool.Push(writer);
        }
    }

    public static class PacketReaderPool
    {
        [ThreadStatic] private static Stack<PacketReader> pool;
        public static PacketReader Get(ArraySegment<byte> data)
        {
            var result = pool?.Count > 0 ? pool.Pop() : new PacketReader(default(ArraySegment<byte>));
            result.Reset(data);
            result.Pooled = true;
            return result;
        }
        internal static void Return(PacketReader reader)
        {
            pool ??= new Stack<PacketReader>();
            if (pool.Count < 16) pool.Push(reader);
        }
    }
}
