using YuriSync.Core;
using YuriSync.Tcp;

namespace YuriSync.Samples.Counter;

internal sealed record Add(int Amount);
internal sealed record Score(int Total, int Mine);

// 每个人都看得到总和，但只能查询自己的贡献。
internal sealed class CounterWorld : IWorld<Add, Score>
{
    private readonly int[] counts = new int[2];
    public long Version { get; private set; }
    public bool Finished => counts.Sum() >= 10;
    public void Connected(int seat, double now) { }
    public void Disconnected(int seat, double now) { }
    public void Advance(double now) { }

    public bool Apply(int seat, Add action, double now)
    {
        if (action.Amount is < 1 or > 5) return false;
        counts[seat] += action.Amount;
        Version++;
        return true;
    }

    public Score View(int seat) => new(counts.Sum(), counts[seat]);
}

internal static class Program
{
    private static async Task Main()
    {
        var key = new RoomKey("example");
        var seats = new[] { new SeatGrant("A", "test-a"), new SeatGrant("B", "test-b") };
        await using var server = new LocalServer<Add, Score>();
        server.Add(new Room<Add, Score>(key, seats, new CounterWorld()));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        using var a = await LocalClient<Add, Score>.Connect(server.Port, key, seats[0], token);
        using var b = await LocalClient<Add, Score>.Connect(server.Port, key, seats[1], token);
        await a.Receive(token); // B 入场。
        long id = await a.Send(new Add(3), token);
        var first = await a.Receive(token);
        var other = await b.Receive(token);
        await a.Retry(id, new Add(3), token);
        var retry = await a.Receive(token);
        if (first.View != new Score(3, 3) || other.View != new Score(3, 0) ||
            !retry.Duplicate || retry.View.Total != 3) throw new InvalidOperationException();
        Console.WriteLine("通过：两席总分均为 3，个人贡献分别为 3 和 0，重试没有重复加分。");
    }
}
