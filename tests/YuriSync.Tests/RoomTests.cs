using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using NUnit.Framework;
using YuriSync.Core;
using YuriSync.Tcp;

namespace YuriSync.Tests;

public sealed class RoomTests
{
    private sealed class Clock : IClock
    {
        public double Seconds { get; set; }
    }

    private sealed class Counter : IWorld<int, int>
    {
        public long Version { get; private set; }
        public bool Finished { get; private set; }
        private readonly int[] totals = new int[2];

        public void Advance(double now) => Finished = now >= 60;
        public void Connected(int seat, double now) { }
        public void Disconnected(int seat, double now) { }

        public bool Apply(int seat, int amount, double now)
        {
            if (amount < 0) return false;
            totals[seat] += amount;
            if (amount != 42) Version++; // 模拟不通知其他人的秘密操作。
            return true;
        }

        public int View(int seat) => totals[seat];
    }

    private sealed class Inbox : IPeer<int>
    {
        public readonly ConcurrentQueue<Frame<int>> Frames = new();
        public Frame<int> Last => Frames.Last();
        public bool Closed { get; private set; }
        public void Post(Frame<int> frame) => Frames.Enqueue(frame);
        public void Close() => Closed = true;
    }

    private static readonly RoomKey Key = new("counter");
    private static readonly SeatGrant[] Seats = { new("a", "a-key"), new("b", "b-key") };

    [TestCase(true)]
    [TestCase(false)]
    public void 撤销后凭证与旧连接同时失效且不干扰同桌(bool connected)
    {
        var clock = new Clock();
        var room = new Room<int, int>(Key, Seats, new Counter(), clock);
        var a = new Inbox();
        var b = new Inbox();
        room.Join("a", "a-key", a);
        room.Join("b", "b-key", b);
        if (!connected) room.Leave(0, a);
        int calls = 0;
        Assert.That(room.Revoke("unknown"), Is.False);
        Assert.That(room.Revoke("a", (s, t) => calls++), Is.True);
        Assert.That(room.Revoke(0, (s, t) => calls++), Is.True);
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(a.Closed, Is.EqualTo(connected));
        Assert.That(room.Join("a", "a-key", new Inbox()), Is.EqualTo(-1));
        Assert.That(room.Submit(0, a, 1, 2), Is.False);
        Assert.That(room.Submit(1, b, 1, 3), Is.True);
        Assert.That(b.Last.View, Is.EqualTo(3));
        Assert.That(b.Closed, Is.False);
        clock.Seconds = 60;
        Assert.That(room.Revoke(1), Is.False);
        Assert.That(b.Last.Finished, Is.True);
        Assert.That(room.Revoke(2), Is.False);
    }

    [Test]
    public void 身份与重连绑定席位且旧连接无法继续提交()
    {
        var room = new Room<int, int>(Key, Seats, new Counter());
        var a = new Inbox();
        var b = new Inbox();
        Assert.That(room.Join("a", "b-key", a), Is.EqualTo(-1));
        Assert.That(room.Join("a", "a-key", a), Is.Zero);
        Assert.That(room.Join("b", "b-key", a), Is.EqualTo(-1));
        Assert.That(room.Submit(1, a, 1, 99), Is.False);
        Assert.That(room.Submit(0, a, 1, 4), Is.True);
        Assert.That(room.Join("a", "a-key", b), Is.Zero);
        Assert.That(a.Closed, Is.True);
        room.Leave(0, a);
        Assert.That(room.Submit(0, a, 2, 9), Is.False);
        Assert.That(room.Submit(0, b, 2, 2), Is.True);
        Assert.That(b.Last.View, Is.EqualTo(6));
        room.Close();
        Assert.That(b.Closed, Is.True);
        Assert.That(room.Join("a", "a-key", a), Is.EqualTo(-1));
    }

    [Test]
    public void 并发重试只执行一次且区别冲突和过期请求()
    {
        var room = new Room<int, int>(Key, Seats, new Counter());
        var a = new Inbox();
        room.Join("a", "a-key", a);
        Parallel.For(0, 64, _ => room.Submit(0, a, 1, 3));
        Assert.That(a.Frames.Count(f => f.Duplicate), Is.EqualTo(63));
        room.Submit(0, a, 1, 4);
        Assert.That(a.Last.Status, Is.EqualTo(Status.Conflict));
        room.Submit(0, a, 4, 3);
        Assert.That(a.Last.Status, Is.EqualTo(Status.OutOfOrder));
        room.Submit(0, a, 2, -1);
        room.Submit(0, a, 2, -1);
        Assert.That(a.Last.Status, Is.EqualTo(Status.Rejected));
        Assert.That(a.Last.Duplicate, Is.True);
        room.Submit(0, a, 1, 3);
        Assert.That(a.Last.Status, Is.EqualTo(Status.OutOfOrder));
        Assert.That(a.Last.View, Is.EqualTo(3));
    }

    [Test]
    public void 隐蔽操作不通知对手且截止时刻先推进时间()
    {
        var clock = new Clock();
        var room = new Room<int, int>(Key, Seats, new Counter(), clock);
        var a = new Inbox();
        var b = new Inbox();
        room.Join("a", "a-key", a);
        room.Join("b", "b-key", b);
        room.Submit(0, a, 1, 42);
        Assert.That(b.Frames.Count, Is.EqualTo(1));
        Assert.That(a.Last.View, Is.EqualTo(42));
        clock.Seconds = 60;
        room.Submit(0, a, 2, 1);
        Assert.That(a.Last.Status, Is.EqualTo(Status.Finished));
        Assert.That(a.Last.View, Is.EqualTo(42));
        Assert.That(b.Last.Finished, Is.True);
        Assert.That(b.Last.View, Is.Zero);
    }

    [Test]
    public void 空名单重复账号或凭证均不能开房()
    {
        Assert.Throws<ArgumentException>(() => new Room<int, int>(Key, [], new Counter()));
        Assert.Throws<ArgumentException>(() => new Room<int, int>(Key, [Seats[0], new("b", "a-key")], new Counter()));
        Assert.Throws<ArgumentException>(() => new Room<int, int>(Key, [Seats[0], new("a", "b-key")], new Counter()));
    }

    [Test]
    public async Task 同名比赛的不同局次和重开相互隔离()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        await using var server = new LocalServer<int, int>();
        var next = new RoomKey(Key.Match, 2, 1);
        var rerun = new RoomKey(Key.Match, 1, 2);
        foreach (var key in new[] { Key, next, rerun })
            Assert.That(server.Add(new Room<int, int>(key, Seats, new Counter())), Is.True);
        using var original = await LocalClient<int, int>.Connect(server.Port, Key, Seats[0], token);
        using var b = await LocalClient<int, int>.Connect(server.Port, next, Seats[0], token);
        using var c = await LocalClient<int, int>.Connect(server.Port, rerun, Seats[0], token);
        await original.Send(7, token);
        Assert.That((await original.Receive(token)).View, Is.EqualTo(7));
        Assert.That(server.Remove(Key), Is.True);
        Assert.That(server.Remove(Key), Is.False);
        Assert.That(server.RoomCount, Is.EqualTo(2));
        await b.Send(2, token);
        await c.Send(3, token);
        Assert.That((await b.Receive(token)).View, Is.EqualTo(2));
        Assert.That((await c.Receive(token)).View, Is.EqualTo(3));
    }

    [Test]
    public void 时钟倒退或非有限时间不得进入规则层()
    {
        var clock = new Clock { Seconds = 10 };
        var room = new Room<int, int>(Key, Seats, new Counter(), clock);
        room.Tick();
        foreach (var time in new[] { 9, double.PositiveInfinity, double.NaN })
        {
            clock.Seconds = time;
            Assert.Throws<InvalidOperationException>(room.Tick);
        }
        clock.Seconds = 11;
        Assert.DoesNotThrow(room.Tick);
    }

    [Test]
    public async Task 非法帧和错误局次无法影响合法会话()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        await using var server = new LocalServer<int, int>();
        var faults = new ConcurrentQueue<Exception>();
        server.Faulted += faults.Enqueue;
        Assert.That(server.Add(new Room<int, int>(Key, Seats, new Counter())), Is.True);
        Assert.That(server.Add(new Room<int, int>(Key, Seats, new Counter())), Is.False);
        using var a = await LocalClient<int, int>.Connect(server.Port, Key, Seats[0], token);
        using var bad = new TcpClient();
        await bad.ConnectAsync(IPAddress.Loopback, server.Port, token);
        await bad.GetStream().WriteAsync(new byte[] { 127, 255, 255, 255 }, token);
        Assert.That(await bad.GetStream().ReadAsync(new byte[1], token), Is.Zero);
        Assert.ThrowsAsync<EndOfStreamException>(async () =>
            await LocalClient<int, int>.Connect(server.Port, new RoomKey("counter", 1, 2), Seats[1], token));
        await a.Send(5, token);
        Assert.That((await a.Receive(token)).View, Is.EqualTo(5));
        Assert.That(faults, Is.Empty);
    }
}
