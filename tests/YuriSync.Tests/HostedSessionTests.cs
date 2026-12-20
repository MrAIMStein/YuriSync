using System.Text.Json;
using NUnit.Framework;
using YuriSync.Core;

namespace YuriSync.Tests;

public class HostedSessionTests
{
    private sealed class Codec : IPairCodec
    {
        public byte[] Write<T>(T message) => JsonSerializer.SerializeToUtf8Bytes(message);
        public T Read<T>(byte[] data)
        {
            try { return JsonSerializer.Deserialize<T>(data)!; }
            catch (JsonException e) { throw new InvalidDataException("消息无效", e); }
        }
    }

    private sealed class Link(int index, Link[] table) : IRealtimeHostedLink
    {
        public int Seat => index;
        public int Count => table.Length;
        public bool Ready { get; private set; } = true;
        public string RoomId => "table";
        public readonly Queue<(int From, byte[] Data, bool Realtime)> Messages = new();
        public void Pump() { }
        public bool Present(int seat) => table[seat].Ready;
        public void Drop(int seat) => table[seat].Dispose();
        public double RttMs => 18;
        public void Send(int to, byte[] data) => Send(to, data, false);
        public void Send(int to, byte[] data, bool realtime)
        {
            Assert.That(to == 0 || index == 0);
            table[to].Messages.Enqueue((index, data, realtime));
        }
        public bool TryReceive(out int from, out byte[] data) => TryReceive(out from, out data, out _);
        public bool TryReceive(out int from, out byte[] data, out bool realtime)
        {
            bool found = Messages.TryDequeue(out var packet);
            realtime = packet.Realtime;
            from = packet.From;
            data = packet.Data!;
            return found;
        }
        public void Dispose() => Ready = false;
    }

    private sealed class World : IWorld<int, string>, IMotionWorld
    {
        public long Version { get; private set; }
        public bool Finished => false;
        public readonly Dictionary<int, int> Totals = new();
        public void Connected(int seat, double now) => Totals.Add(seat, 0);
        public void Disconnected(int seat, double now) { Totals.Remove(seat); Version++; }
        public long MotionVersion { get; private set; }
        public void Advance(double now) => MotionVersion++;
        public readonly Dictionary<int, MotionInput> Inputs = new();
        public void Input(int seat, MotionInput input) => Inputs[seat] = input;
        public void ResetInput(int seat) => Inputs.Remove(seat);
        public MotionFrame Motion(int seat) => new()
        {
            Tick = MotionVersion, Seat = seat, Ack = Inputs.GetValueOrDefault(seat).Number
        };
        public bool Apply(int seat, int action, double now)
        {
            if (action < 1) return false;
            Totals[seat] += action;
            Version++;
            return true;
        }
        public string View(int seat) => $"seat-{seat}-{Totals[seat]}";
    }

    private Link[] links = null!;
    private World world = null!;
    private HostedSession<int, string>[] clients = null!;
    private readonly Codec codec = new();

    private void Start(int count = 4)
    {
        world = new World();
        links = new Link[count];
        for (int i = 0; i < count; i++) links[i] = new Link(i, links);
        clients = links.Select(link => new HostedSession<int, string>(link, codec,
            () => link.Seat == 0 ? world : throw new AssertionException("客人不得创建规则"))).ToArray();
        foreach (var client in clients.Reverse()) client.Update();
        foreach (var client in clients) client.Update();
    }

    [TearDown]
    public void Close()
    {
        foreach (var client in clients) client.Dispose();
    }

    [Test]
    public void 房主客人共享双通道且迟到位置不会覆盖新帧()
    {
        Start(2);
        var guest = clients[1];
        Assert.That(guest.Move(new MotionInput { Number = 1, X = 1 }));
        Assert.That(guest.Move(new MotionInput { Number = 2, Jump = true }));
        Assert.That(guest.Submit(7));
        Assert.That(links[0].Messages.Select(p => p.Realtime), Is.EqualTo(new[] { true, false, false }));
        clients[0].Update();
        var last = links[1].Messages.Last();
        Assert.That(last.Realtime);
        links[1].Messages.Enqueue(last);
        var accepted = new List<long>();
        guest.Moved += f => accepted.Add(f.Ack);
        guest.Update();
        Assert.That(accepted, Is.EqualTo(new long[] { 2 }));
        Assert.That(guest.Stats.StaleFrames, Is.EqualTo(1));
        Assert.That(guest.Stats.RttMs, Is.EqualTo(18));
        Assert.That(guest.Current!.Next, Is.EqualTo(2));
        Assert.That(world.Inputs[1].Jump);
        Assert.That(world.Totals[1], Is.EqualTo(7));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void 实时通道不能提交可靠动作或跳跃(bool jump)
    {
        Start(3);
        var request = new HostedSession<int, string>.Request
        {
            Room = "table", Sequence = jump ? 0 : 1, Action = 7,
            Input = jump ? new MotionInput { Number = 1, Jump = true } : null
        };
        links[1].Send(0, codec.Write(request), true);
        clients[0].Update();
        Assert.That(links[1].Ready, Is.False);
        Assert.That(world.Totals.Keys, Is.EquivalentTo(new[] { 0, 2 }));
    }

    [TestCase(2)]
    [TestCase(4)]
    [TestCase(6)]
    [TestCase(12)]
    public void ConcurrentSubmissionsArePerConnection(int count)
    {
        Start(count);
        for (int i = 0; i < count; i++)
        {
            Assert.That(clients[i].Current!.Seat, Is.EqualTo(i));
            Assert.That(clients[i].Submit(i + 1));
            Assert.That(clients[i].Submit(99), Is.False);
        }
        foreach (var client in clients) client.Update();
        for (int i = 0; i < count; i++)
        {
            Assert.That(world.Totals[i], Is.EqualTo(i + 1));
            Assert.That(clients[i].Current!.View, Is.EqualTo($"seat-{i}-{i + 1}"));
            Assert.That(clients[i].Current!.Version, Is.EqualTo(count));
            Assert.That(clients[i].Pending, Is.False);
        }
    }

    [Test]
    public void RetryDoesNotCountTwiceAndOtherGuestStillWorks()
    {
        Start();
        int receipts = 0;
        clients[2].Received += f => { if (f.Sequence > 0) receipts++; };
        Assert.That(clients[2].Submit(8));
        links[0].Messages.Enqueue(links[0].Messages.Peek());
        Assert.That(clients[3].Submit(6));
        foreach (var client in clients) client.Update();
        Assert.That(receipts, Is.EqualTo(1));
        Assert.That(world.Totals[2], Is.EqualTo(8));
        Assert.That(world.Totals[3], Is.EqualTo(6));
    }

    [Test]
    public void BadPeerAndWrongRoomOnlyRemoveThatSender()
    {
        Start();
        links[2].Send(0, new byte[] { 1 });
        links[3].Send(0, codec.Write(new HostedSession<int, string>.Request { Room = "other", Sequence = 1, Action = 50 }));
        clients[1].Submit(4);
        clients[0].Update();
        clients[1].Update();
        Assert.That(world.Totals.Keys, Is.EquivalentTo(new[] { 0, 1 }));
        Assert.That(world.Totals[1], Is.EqualTo(4));
        Assert.That(clients[1].Current!.View, Is.EqualTo("seat-1-4"));
    }

    [Test]
    public void DepartedSenderCannotActAndHostLossIsTerminal()
    {
        Start();
        clients[1].Submit(9);
        clients[1].Dispose();
        clients[0].Update();
        Assert.That(world.Totals.ContainsKey(1), Is.False);
        Assert.That(clients[2].Submit(7));
        clients[0].Update();
        clients[2].Update();
        Assert.That(world.Totals[2], Is.EqualTo(7));
        clients[0].Dispose();
        Assert.Throws<IOException>(clients[2].Update);
    }

    [Test]
    public void RecipientRejectsAnotherSeatsSnapshot()
    {
        Start();
        links[0].Send(2, codec.Write(new HostedSession<int, string>.Delivery
            { Room = "table", Frame = clients[1].Current! }));
        Assert.Throws<InvalidDataException>(clients[2].Update);
    }
}
