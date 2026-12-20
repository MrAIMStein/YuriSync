using System.Diagnostics;
using System.Text.Json;
using YuriSync.Client;
using YuriSync.Core;
using YuriSync.Gns;

namespace YuriSync.Tests.GnsCheck;

// 独立进程测试，需要先把相同的桥接库放在可执行文件旁。普通框架测试无需原生依赖。
internal static class Program
{
    private static readonly string fixture = new('a', 64);
    private static readonly string large = new('Z', 96 * 1024);

    private sealed class Codec : IJsonCodec
    {
        public string Encode(object data) => JsonSerializer.Serialize(data);
        public T Decode<T>(string json) => JsonSerializer.Deserialize<T>(json)!;
    }

    private sealed class World : IWorld<int, string>, IMotionWorld
    {
        public int Applied;
        public long Version => Applied;
        public bool Finished => false;
        public long MotionVersion { get; private set; }
        public long Ack { get; private set; }
        public readonly TaskCompletionSource Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Advance(double now) => MotionVersion = (long)(now * 15);
        public void Connected(int seat, double now) { }
        public void Disconnected(int seat, double now) { }
        public string View(int seat) => Applied == 0 ? large : Applied.ToString();
        public void Input(int seat, MotionInput input) => Ack = input.Number;
        public void ResetInput(int seat) { }
        public MotionFrame Motion(int seat) => new() { Tick = MotionVersion, Ack = Ack, Seat = seat };
        public bool Apply(int seat, int action, double now)
        {
            if (action != 41) return false;
            Applied++;
            Changed.TrySetResult();
            return true;
        }
    }

    private static async Task Host(CancellationToken token)
    {
        var world = new World();
        await using var server = new GnsServer<int, string>(idleSeconds: 4);
        var grants = new[] { new SeatGrant("local", fixture) };
        var room = new Room<int, string>(new RoomKey("fixture"), grants, world);
        if (!server.Add(room, grants)) throw new InvalidOperationException("开房失败。");
        Console.WriteLine(server.Port);
        await world.Changed.Task.WaitAsync(token);
        Console.WriteLine("applied");
        if (await Console.In.ReadLineAsync(token) != "done" || !server.Remove(room.Key) || server.RoomCount != 0 ||
            world.Applied != 1) throw new InvalidDataException("重连后操作重复或房间未回收。");
        Console.WriteLine(JsonSerializer.Serialize(server.Statistics()));
    }

    // 先在同一系统密码库上验证消息认证的边界，再由独立进程验证房间状态。
    private static void VerifyProtection()
    {
        var challenge = GnsProtection.RandomBytes(32);
        var client = new GnsProtection(fixture, challenge, false);
        var server = new GnsProtection(fixture, challenge, true);
        var frame = client.Seal([1, 2, 3], Delivery.Reliable);
        static void Refused(Action check)
        {
            try { check(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("消息不应通过验证。");
        }
        var damaged = frame.ToArray();
        damaged[^1] ^= 1;
        Refused(() => server.Open(damaged, Delivery.Reliable, out _));
        Refused(() => client.Open(frame, Delivery.Reliable, out _));
        Refused(() => server.Open(frame, Delivery.Realtime, out _));
        var replacement = new GnsProtection(fixture, GnsProtection.RandomBytes(32), true);
        Refused(() => replacement.Open(frame, Delivery.Reliable, out _));
        if (!server.Open(frame, Delivery.Reliable, out var value) || !value.SequenceEqual(new byte[] { 1, 2, 3 }))
            throw new InvalidDataException("合法消息未通过。");
        Refused(() => server.Open(frame, Delivery.Reliable, out _));
        var early = client.Seal([1], Delivery.Realtime);
        var late = client.Seal([2], Delivery.Realtime);
        if (!server.Open(late, Delivery.Realtime, out _) || server.Open(early, Delivery.Realtime, out _))
            throw new InvalidDataException("未过滤乱序消息。");
    }

    // 跨平台联测仅交换两条固定测试消息，不接受任意目标地址或业务凭证。
    private static async Task Exchange(bool server, CancellationToken token)
    {
        await using var endpoint = new GnsServer<int, string>();
        async Task<byte[]> Read()
        {
            var line = await Console.In.ReadLineAsync(token);
            if (line == null || line.Length > 1024) throw new InvalidDataException("互通测试数据无效。");
            return Convert.FromBase64String(line);
        }
        var challenge = server ? GnsProtection.RandomBytes(32) : await Read();
        var channel = new GnsProtection(fixture, challenge, server);
        if (server) Console.WriteLine(Convert.ToBase64String(challenge));
        else Console.WriteLine(Convert.ToBase64String(channel.Seal("join"u8.ToArray(), Delivery.Reliable)));
        var packet = await Read();
        if (!channel.Open(packet, server ? Delivery.Reliable : Delivery.Realtime, out var data) ||
            !data.AsSpan().SequenceEqual(server ? "join"u8 : "move"u8))
            throw new InvalidDataException("两端消息不兼容。");
        if (server) Console.WriteLine(Convert.ToBase64String(channel.Seal("move"u8.ToArray(), Delivery.Realtime)));
        else Console.WriteLine("ok");
    }

    // 使用一次性席位真实进房。仅回报成功与否，不输出凭证和玩家视图。
    private static async Task JoinProbe(CancellationToken token)
    {
        var port = int.Parse(await Console.In.ReadLineAsync(token) ?? "0");
        var ticket = await Console.In.ReadLineAsync(token) ?? throw new EndOfStreamException();
        using var client = new RoomClient<JsonElement>(new Codec(), port, "probe", 1, 1, "player0", ticket,
            (p, hello, clock) => new GnsRoomLink(p, hello, clock, ticket));
        while (true)
        {
            if (client.Poll(out var item) && item.Status == Receipt.Joined)
            {
                if (item.Seat != 0 || item.View.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("首个席位或视图无效。");
                Console.WriteLine("ok");
                return;
            }
            await Task.Delay(5, token);
        }
    }

    private static async Task Main(string[] args)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = timeout.Token;
        if (args is ["--frame-server"] or ["--frame-client"]) { await Exchange(args[0] == "--frame-server", token); return; }
        if (args is ["--join-probe"]) { await JoinProbe(token); return; }
        if (args is ["--host"]) { await Host(token); return; }
        // 同时支持 dotnet 启动和自包含发布，不要求目标机器安装 SDK。
        var executable = Environment.ProcessPath ?? throw new IOException("找不到当前进程路径。");
        var info = new ProcessStartInfo(executable)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false,
            CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(Program).Assembly.Location);
        info.ArgumentList.Add("--host");
        using var server = Process.Start(info) ?? throw new IOException("无法启动 GNS 进程。");
        try
        {
            int port = int.Parse(await server.StandardOutput.ReadLineAsync(token) ?? "0");
            var invalid = new Codec().Encode(new { Protocol = 1, Match = "fixture", Round = 1, Attempt = 1,
                Player = "wrong-seat", Ticket = fixture });
            using (var denied = new GnsRoomLink(port, System.Text.Encoding.UTF8.GetBytes(invalid), Stopwatch.StartNew(), fixture))
            {
                VerifyProtection();
                while (!denied.Ended)
                {
                    if (denied.TryReceive(out _, out _, out _)) throw new InvalidDataException("席位不匹配仍收到局面。");
                    await Task.Delay(5, token);
                }
            }
            using var client = new RoomClient<string>(new Codec(), port, "fixture", 1, 1, "local", fixture,
                (p, hello, clock) => new GnsRoomLink(p, hello, clock, fixture));
            long ack = 0;
            client.Moved += m => ack = m.Ack;
            async Task<Snapshot<string>> WaitFor(Func<Snapshot<string>, bool> condition)
            {
                while (true)
                {
                    while (client.Poll(out var item)) if (condition(item)) return item;
                    await Task.Delay(5, token);
                }
            }
            var first = await WaitFor(x => x.Status == Receipt.Joined);
            if (first.View != large) throw new InvalidDataException("大快照不完整。");
            if (!client.Move(new MotionInput { Number = 1, X = 1 })) throw new IOException("移动未发送。");
            while (ack != 1) { client.Poll(out _); await Task.Delay(5, token); }
            if (!client.Submit(41) || await server.StandardOutput.ReadLineAsync(token) != "applied")
                throw new InvalidDataException("操作未生效。");
            // 控制管道确认服务器已执行，此时故意不读取旧连接的操作回执。
            client.Reconnect();
            var receipt = await WaitFor(x => x.Sequence == 1);
            if (!receipt.Duplicate || receipt.Status != Receipt.Applied || receipt.View != "1" || client.Pending ||
                client.Joins != 2) throw new InvalidDataException("重连去重异常。");
            // 暂停客户端轮询，GNS 底层连接仍可用。确认应用级静默也会超时，并且能自动回原席。
            await Task.Delay(4700, token);
            var resumed = await WaitFor(x => x.Status == Receipt.Joined);
            // 入场快照排在心跳回复之前，首次 RTT 样本需等一次来回。
            var probe = Stopwatch.StartNew();
            while (client.Stats.RttMs < 0 && probe.Elapsed.TotalSeconds < 2)
            {
                client.Poll(out _);
                await Task.Delay(5, token);
            }
            if (resumed.View != "1" || resumed.Next != 2 || resumed.Seat != first.Seat ||
                client.Joins != 3 || client.Stats.Reconnects != 2 || client.Stats.RttMs < 0)
                throw new InvalidDataException($"静默后恢复异常，视图 {resumed.View.Length} 序号 {resumed.Next} 席位 {resumed.Seat} 入场 {client.Joins} 重连 {client.Stats.Reconnects} 延迟 {client.Stats.RttMs}。");
            await server.StandardInput.WriteLineAsync("done");
            string summary = await server.StandardOutput.ReadLineAsync(token) ?? throw new EndOfStreamException();
            await server.WaitForExitAsync(token);
            if (server.ExitCode != 0) throw new IOException("服务端异常退出。");
            using var report = JsonDocument.Parse(summary);
            var counts = report.RootElement;
            if (counts.GetProperty("refused").GetInt32() != 1 || counts.GetProperty("timeouts").GetInt32() != 1 ||
                counts.GetProperty("heartbeats").GetInt32() < 2 || counts.GetProperty("connected").GetInt32() != 0)
                throw new InvalidDataException("拒绝、心跳或超时统计不正确。");
            Console.WriteLine(summary);
            Console.WriteLine("席位认证、跨连接隔离、丢弃过期移动和静默超时自动重入通过。");
            Console.WriteLine("GNS 双进程通过。96 KiB 快照完整，实时移动已确认，丢弃回执后原席重连，操作只执行一次。");
        }
        finally
        {
            if (!server.HasExited) { server.StandardInput.Close(); if (!server.WaitForExit(2000)) server.Kill(); }
        }
    }
}
