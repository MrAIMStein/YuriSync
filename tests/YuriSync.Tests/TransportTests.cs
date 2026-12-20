using System.Text.Json;
using NUnit.Framework;
using YuriSync.Client;
using YuriSync.Core;

namespace YuriSync.Tests;

public class TransportTests
{
    private sealed class Json : IJsonCodec
    {
        public string Encode(object data) => JsonSerializer.Serialize(data);
        public T Decode<T>(string json) => JsonSerializer.Deserialize<T>(json)!;
    }

    private sealed class Link : IRoomLink
    {
        public readonly Queue<(Delivery Kind, byte[] Bytes)> Queue = new();
        public readonly List<(Delivery Kind, byte[] Bytes)> Sent = new();
        public bool Ended { get; private set; }
        public void Dispose() => Ended = true;
        public void Add(Delivery kind, object value) => Queue.Enqueue((kind, JsonSerializer.SerializeToUtf8Bytes(value)));
        public void Send(byte[] payload, Delivery delivery) => Sent.Add((delivery, payload));
        public bool TryReceive(out byte[] payload, out double receivedAt, out Delivery delivery)
        {
            receivedAt = 0;
            bool result = Queue.TryDequeue(out var entry);
            payload = entry.Bytes;
            delivery = entry.Kind;
            return result;
        }
    }

    private static readonly object Joined = new { Seat = 3, Next = 1, Status = Receipt.Joined, View = 20 };
    private static RoomClient<int> Create(Link link) =>
        new(new Json(), 1, "test", 1, 1, "a", "b", (port, hello, clock) =>
        {
            using var data = JsonDocument.Parse(hello);
            Assert.That(data.RootElement.GetProperty("Match").GetString(), Is.EqualTo("test"));
            return link;
        });

    [Test]
    public void 允许移动早于入场到达且跳跃和投票走可靠通道()
    {
        var link = new Link();
        using var client = Create(link);
        var ticks = new List<long>();
        client.Moved += frame => ticks.Add(frame.Tick);
        link.Add(Delivery.Realtime, new { Motion = new MotionFrame { Seat = 3, Tick = 100 } });
        link.Add(Delivery.Reliable, Joined);
        link.Add(Delivery.Realtime, new { Motion = new MotionFrame { Seat = 3, Tick = 102 } });
        Assert.That(client.Poll(out var frame) && frame.View == 20);
        Assert.That(client.Move(new MotionInput { Number = 1, X = 1 }));
        Assert.That(client.Move(new MotionInput { Number = 2, Jump = true }));
        Assert.That(client.Submit(7));
        Assert.That(client.Poll(out _), Is.False);
        Assert.That(ticks, Is.EqualTo(new[] { 102L }));
        Assert.That(link.Sent.Select(x => x.Kind),
            Is.EqualTo(new[] { Delivery.Realtime, Delivery.Reliable, Delivery.Reliable }));
        Assert.That(JsonDocument.Parse(link.Sent[^1].Bytes).RootElement.GetProperty("Sequence").GetInt64(), Is.EqualTo(1));
    }

    [Test]
    public void 实时通道不能完成入场或替代操作回执()
    {
        var link = new Link();
        using var client = Create(link);
        link.Add(Delivery.Realtime, Joined);
        Assert.Throws<InvalidDataException>(() => client.Poll(out _));
        Assert.That(client.Connected, Is.False);
        link.Add(Delivery.Reliable, Joined);
        Assert.That(client.Poll(out _));
        Assert.That(client.Submit(4));
        link.Add(Delivery.Realtime, new { Seat = 3, Next = 2, Sequence = 1, Status = Receipt.Applied, View = 24 });
        Assert.Throws<InvalidDataException>(() => client.Poll(out _));
        Assert.That(client.Pending);
    }
}
