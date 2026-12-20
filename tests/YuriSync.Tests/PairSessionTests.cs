using System.Text.Json;
using NUnit.Framework;
using YuriSync.Core;

namespace YuriSync.Tests;

public class PairSessionTests
{
    private sealed class Codec : IPairCodec
    {
        public byte[] Write<T>(T message) => JsonSerializer.SerializeToUtf8Bytes(message);
        public T Read<T>(byte[] data) => JsonSerializer.Deserialize<T>(data)!;
    }

    private sealed class Pipe : IPairLink
    {
        internal readonly Queue<byte[]> Queue = new();
        internal Pipe Partner = null!;
        public bool Ready { get; set; } = true;
        public bool IsHost { get; set; }
        public string RoomId { get; set; } = "room-1";
        public void Pump() { }
        public bool TryReceive(out byte[] data) => Queue.TryDequeue(out data!);
        public void Send(byte[] data) => Partner.Queue.Enqueue(data);
        public void Dispose() => Ready = false;
    }

    private sealed class Clock : IClock { public double Seconds { get; set; } }
    private sealed class World : IWorld<int, string>
    {
        public long Version { get; private set; }
        public bool Finished => Version >= 3;
        public readonly int[] Totals = new int[2];
        public void Advance(double now) { }
        public void Connected(int seat, double now) { }
        public void Disconnected(int seat, double now) { }
        public bool Apply(int seat, int action, double now)
        {
            if (action < 1) return false;
            Totals[seat] += action;
            Version++;
            return true;
        }
        public string View(int seat) => $"private-{seat}-{Totals[seat]}";
    }

    private readonly Codec codec = new();
    private Pipe first = null!, second = null!;
    private World world = null!;
    private Clock clock = null!;
    private PairSession<int, string> host = null!, guest = null!;

    [SetUp]
    public void JoinBoth()
    {
        clock = new Clock();
        world = new World();
        first = new Pipe { IsHost = true };
        second = new Pipe { Partner = first };
        first.Partner = second;
        host = new PairSession<int, string>(first, codec, () => world, clock);
        guest = new PairSession<int, string>(second, codec, () => throw new AssertionException("客人创建了规则"), clock);
        host.Update();
        Assert.That(host.Online, Is.False);
        guest.Update();
        host.Update();
        guest.Update();
        Assert.That(host.Current!.Seat, Is.Zero);
        Assert.That(guest.Current!.Seat, Is.EqualTo(1));
    }

    [TearDown]
    public void Stop()
    {
        host.Dispose();
        guest.Dispose();
        Assert.That(first.Ready || second.Ready, Is.False);
    }

    [Test]
    public void BothSeatsValidatedAndPrivateViewsDoNotCross()
    {
        Assert.That(host.Submit(-2));
        Assert.That(host.Submit(2), Is.False);
        host.Update();
        Assert.That(host.Current!.Status, Is.EqualTo(Status.Rejected));
        Assert.That(guest.Submit(7));
        Assert.That(host.Submit(2));
        host.Update();
        Assert.That(System.Text.Encoding.UTF8.GetString(second.Queue.Peek()), Does.Not.Contain("private-0-"));
        guest.Update();
        Assert.That(host.Current.View, Is.EqualTo("private-0-2"));
        Assert.That(guest.Current!.View, Is.EqualTo("private-1-7"));
        Assert.That(world.Totals, Is.EqualTo(new[] { 2, 7 }));
        Assert.That(guest.Submit(1));
        host.Update();
        guest.Update();
        Assert.That(host.Current.Finished && guest.Current.Finished, Is.True);
        Assert.That(host.Submit(9) || guest.Submit(9), Is.False);
    }

    [Test]
    public void DuplicateGuestPacketDoesNotActTwice()
    {
        int receipts = 0;
        guest.Received += frame => { if (frame.Sequence > 0) receipts++; };
        Assert.That(guest.Submit(6));
        first.Queue.Enqueue(first.Queue.Peek());
        host.Update();
        Assert.That(world.Totals, Is.EqualTo(new[] { 0, 6 }));
        Assert.That(second.Queue.Count, Is.EqualTo(2));
        Assert.That(codec.Read<PairSession<int, string>.Delivery>(second.Queue.Last()).Frame.Duplicate);
        guest.Update();
        Assert.That(receipts, Is.EqualTo(1));
        Assert.That(guest.Pending, Is.False);
        Assert.That(guest.Submit(2));
        host.Update();
        guest.Update();
        Assert.That(receipts, Is.EqualTo(2));
        Assert.That(world.Totals[1], Is.EqualTo(8));
    }

    [Test]
    public void LateDuplicateDoesNotClearNextPendingAction()
    {
        Assert.That(guest.Submit(5));
        var original = first.Queue.Peek();
        host.Update();
        guest.Update();
        first.Queue.Enqueue(original);
        host.Update();
        Assert.That(guest.Submit(3));
        guest.Update();
        Assert.That(guest.Pending, Is.True);
        host.Update();
        guest.Update();
        Assert.That(guest.Pending, Is.False);
        Assert.That(world.Totals[1], Is.EqualTo(8));
    }

    [Test]
    public void ForeignRoomAndUnboundPeerCannotPlay()
    {
        first.Queue.Enqueue(codec.Write(new PairSession<int, string>.Request { Room = "other", Sequence = 1, Action = 6 }));
        Assert.Throws<InvalidDataException>(host.Update);
        Assert.That(world.Totals, Is.EqualTo(new int[2]));
        second.RoomId = "changed";
        Assert.Throws<IOException>(guest.Update);
    }

    [Test]
    public void GuestRejectsFramesForHost()
    {
        second.Queue.Enqueue(codec.Write(new PairSession<int, string>.Delivery { Room = first.RoomId, Frame = host.Current! }));
        Assert.Throws<InvalidDataException>(guest.Update);
    }

    [Test]
    public void MissingReceiptTimesOutAndCloseIsLocal()
    {
        Assert.That(guest.Submit(5));
        clock.Seconds = 21;
        Assert.Throws<IOException>(guest.Update);
        guest.Dispose();
        Assert.That(guest.Submit(3), Is.False);
        Assert.That(first.Ready, Is.True);
    }
}
