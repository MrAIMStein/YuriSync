using System.Text.Json;
using NUnit.Framework;
using YuriSync.Client;
using YuriSync.Core;
using YuriSync.Tcp;

namespace YuriSync.Tests;

public class ClientTests
{
    private sealed class Json : IJsonCodec
    {
        public string Encode(object data) => JsonSerializer.Serialize(data);
        public T Decode<T>(string json) => JsonSerializer.Deserialize<T>(json)!;
    }

    private class Sum : IWorld<int, int>
    {
        public long Version { get; private set; }
        public bool Finished => false;
        public int Total;
        public virtual void Advance(double now) { }
        public void Connected(int seat, double now) { }
        public void Disconnected(int seat, double now) { }
        public bool Apply(int seat, int action, double now)
        {
            if (action < 0) return false;
            Total += action;
            Version++;
            return true;
        }
        public int View(int seat) => Total;
    }

    private sealed class MovingSum : Sum, IMotionWorld
    {
        private readonly MotionInbox inbox = new();
        private long tick;
        public long MotionVersion => tick;
        public void Input(int seat, MotionInput input) => inbox.Accept(input);
        public void ResetInput(int seat) => inbox.Reset();
        public override void Advance(double now)
        {
            tick++;
            inbox.Consume();
        }
        public MotionFrame Motion(int seat) => new() { Tick = tick, Seat = seat, Ack = inbox.Ack };
    }

    [Test]
    public async Task 移动确认与可靠操作互不占用序号且支持重连()
    {
        await using var server = new LocalServer<int, int>();
        server.Add(new Room<int, int>(new RoomKey("moving"), new[] { new SeatGrant("a", "b") }, new MovingSum()));
        using var client = new RoomClient<int>(new Json(), server.Port, "moving", 1, 1, "a", "b");
        long ack = -1;
        client.Moved += m => ack = m.Ack;
        await Until(client, f => f.Status == Receipt.Joined);
        Assert.That(client.Submit(3));
        Assert.That(client.Move(new MotionInput { Number = 1, X = 1 }));
        Assert.That(client.Pending);
        Assert.That(client.Move(new MotionInput { Number = 2, Z = 1 }));
        Assert.That((await Until(client, f => f.Sequence == 1)).View, Is.EqualTo(3));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        async Task ReceiveAck()
        {
            while (ack != 2)
            {
                client.Poll(out _);
                await Task.Delay(5, timeout.Token);
            }
        }
        await ReceiveAck();
        client.Reconnect();
        ack = -1;
        Assert.That(!client.Move(new MotionInput { Number = 3 }));
        Assert.That((await Until(client, f => f.Status == Receipt.Joined)).Next, Is.EqualTo(2));
        await ReceiveAck();
        Assert.That(client.Submit(5));
        Assert.That((await Until(client, f => f.Sequence == 2)).View, Is.EqualTo(8));
    }

    private static async Task<Snapshot<int>> Until(RoomClient<int> c, Func<Snapshot<int>, bool> test)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        while (true)
        {
            while (c.Poll(out var f)) if (test(f)) return f;
            await Task.Delay(5, timeout.Token);
        }
    }

    [Test]
    public async Task 丢弃回执后从原席位补取且不重复执行()
    {
        await using var server = new LocalServer<int, int>();
        var sum = new Sum();
        server.Add(new Room<int, int>(new RoomKey("room"), new[] {
            new SeatGrant("alice", "a"), new SeatGrant("bob", "b") }, sum));
        using var a = new RoomClient<int>(new Json(), server.Port, "room", 1, 1, "alice", "a");
        using var b = new RoomClient<int>(new Json(), server.Port, "room", 1, 1, "bob", "b");
        await Until(a, f => f.Seat == 0);
        await Until(b, f => f.Seat == 1);
        Assert.That(a.Submit(4), Is.True);
        Assert.That(a.Submit(9), Is.False);
        await Until(b, f => f.View == 4);
        a.Reconnect();
        Assert.That(a.Submit(2), Is.False);
        var retry = await Until(a, f => f.Sequence == 1);
        Assert.That(retry.Duplicate && retry.View == 4 && a.Joins == 2 && !a.Pending);
        Assert.That(a.Submit(-1));
        Assert.That((await Until(a, f => f.Sequence == 2)).Status, Is.EqualTo(Receipt.Rejected));
        Assert.That(a.Submit(5));
        Assert.That((await Until(a, f => f.Sequence == 3)).View, Is.EqualTo(9));
        await Until(b, f => f.View == 9);
    }

    [Test]
    public void 非法地址参数和过大入场帧不能发出()
    {
        Assert.Throws<ArgumentException>(() => new RoomClient<int>(new Json(), 0, "a", 1, 1, "u", "p"));
        Assert.Throws<InvalidDataException>(() => new RoomClient<int>(new Json(), 1025, "a", 1, 1, "u", new string('x', 16384)));
    }
}
