using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace YuriSync.Tcp;

internal sealed class Hello
{
    public int Protocol { get; init; }
    public string Match { get; init; } = "";
    public int Round { get; init; }
    public int Attempt { get; init; }
    public string Player { get; init; } = "";
    public string Ticket { get; init; } = "";
}

internal sealed class Request<T> : YuriSync.Core.RoomCommand<T>
{
    public Request() { }
    public Request(long sequence, T action) { Sequence = sequence; Action = action; }
}

internal static class Wire
{
    public const int Version = 1;
    public const int CommandLimit = 16 * 1024;
    public const int FrameLimit = 256 * 1024;
    public static readonly JsonSerializerOptions Options = new()
    {
        IncludeFields = true, IgnoreReadOnlyProperties = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 32
    };

    // 网络字节序长度前缀，先检查上限再分配。只传输已按席位过滤的消息。
    public static byte[] Encode<T>(T message, int limit)
    {
        using var stream = new MemoryStream();
        stream.Position = sizeof(int);
        JsonSerializer.Serialize(stream, message, Options);
        int length = checked((int)stream.Length - sizeof(int));
        if (length > limit) throw new InvalidDataException("帧过大。");
        var data = stream.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(data, length);
        return data;
    }

    public static async ValueTask<byte[]> Read(Stream stream, int limit, CancellationToken token)
    {
        var prefix = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(prefix, token);
        int size = BinaryPrimitives.ReadInt32BigEndian(prefix);
        if (size < 1 || size > limit) throw new InvalidDataException("无效的帧长度。");
        var payload = new byte[size];
        await stream.ReadExactlyAsync(payload, token);
        return payload;
    }

    public static T Decode<T>(byte[] bytes) =>
        JsonSerializer.Deserialize<T>(bytes, Options) ?? throw new InvalidDataException("空消息。");
}
