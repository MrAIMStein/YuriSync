using NUnit.Framework;
using YuriSync.Core;

namespace YuriSync.Tests;

public sealed class MotionTests
{
    [Test]
    public void 实时附带消息有上限且保持方向时不重发()
    {
        var input = new MotionInbox();
        Assert.That(input.Accept(new MotionInput { Number = 1, Payload = new byte[MotionInput.MaxPayload + 1] }), Is.False);
        var packet = new byte[MotionInput.MaxPayload];
        Assert.That(input.Accept(new MotionInput { Number = 1, X = 1, Payload = packet }), Is.True);
        Assert.That(input.Consume().Payload, Is.SameAs(packet));
        var held = input.Consume();
        Assert.That(held.X, Is.EqualTo(1));
        Assert.That(held.Payload, Is.Null);
        Assert.Throws<System.ArgumentOutOfRangeException>(() => new MotionFrame { Payload = new byte[MotionFrame.MaxPayload + 1] });
    }

    [Test]
    public void 可靠跳跃晚于方向时只补一次且不回退()
    {
        var input = new MotionInbox();
        Assert.That(input.Accept(new MotionInput { Number = 4, X = 1, Yaw = 30 }));
        input.Consume();
        var jump = new MotionInput { Number = 3, Jump = true, X = -1 };
        Assert.That(input.Accept(jump));
        var step = input.Consume();
        Assert.That(step.Jump && step.Number == 4 && step.X == 1 && step.Yaw == 30);
        Assert.That(input.Accept(jump), Is.False);
        Assert.That(input.Consume().Jump, Is.False);
        input.Reset();
        Assert.That(input.Accept(new MotionInput { Number = 4, Jump = true }), Is.False);
    }

    [Test]
    public void 抖动丢帧和集中到达不会让播放时间后退或越过已知帧()
    {
        var clock = new MotionPlayback(30, 2);
        clock.Observe(10, 0);
        double cursor = clock.Sample(0);
        Assert.That(cursor, Is.EqualTo(7));
        int newest = 10;
        for (int i = 1; i <= 600; i++)
        {
            double seconds = i / 60.0;
            if (i % 8 == 0)
            {
                newest += 4;
                if (i % 24 != 0) clock.Observe(newest - 2, seconds);
                clock.Observe(newest, seconds);
                clock.Observe(newest - 4, seconds);
            }
            double next = clock.Sample(seconds);
            Assert.That(next, Is.InRange(cursor, Math.Min(newest, cursor + .561)));
            cursor = next;
        }
        Assert.That(clock.DelayTicks, Is.InRange(4.0, 7.0));
        Assert.That(clock.Sample(15), Is.EqualTo(newest));
        clock.Observe(500, 15);
        Assert.That(clock.Sample(15), Is.InRange(493.0, 497.0));
        for (int i = 1; i <= 120; i++)
        {
            clock.Observe(500 + 2 * i, 15 + i / 15.0);
            cursor = clock.Sample(15 + i / 15.0);
        }
        Assert.That(clock.DelayTicks, Is.EqualTo(3).Within(.001));
        Assert.That(cursor, Is.EqualTo(737).Within(.01));
        clock.Reset();
        Assert.Throws<InvalidOperationException>(() => clock.Sample(23));
        clock.Observe(5, 24);
        Assert.That(clock.Sample(24), Is.EqualTo(2));
    }

    [Test]
    public void 平稳网络每秒推进三十步且保留三步缓冲()
    {
        var clock = new MotionPlayback(30, 2);
        for (int i = 0; i < 120; i++)
        {
            double seconds = i / 60.0;
            if (i % 4 == 0) clock.Observe(10 + i / 2, seconds);
            Assert.That(clock.Sample(seconds), Is.EqualTo(7 + .5 * i).Within(.00001));
        }
    }

    [Test]
    public void 每步只取最新合法输入且跳跃不重复失联归零()
    {
        var inbox = new MotionInbox(3);
        Assert.That(inbox.Accept(new() { Number = 1, X = 1, Jump = true }));
        Assert.That(inbox.Accept(new() { Number = 2, Z = 1 }));
        Assert.That(inbox.Accept(new() { Number = 1, Z = -1 }), Is.False);
        Assert.That(inbox.Accept(new() { Number = 3, X = float.NaN }), Is.False);
        Assert.That(inbox.Accept(new() { Number = 3, Yaw = float.PositiveInfinity }), Is.False);
        Assert.That(inbox.Accept(new() { Number = 3, X = 2 }), Is.False);
        Assert.That(inbox.Accept(new() { Number = 999 }), Is.False);
        Assert.That(inbox.Ack, Is.Zero);
        var first = inbox.Consume();
        Assert.That(first.Jump && first.X == 0 && first.Z == 1 && inbox.Ack == 2);
        Assert.That(inbox.Consume().Jump, Is.False);
        Assert.That(inbox.Consume().Z, Is.EqualTo(1));
        Assert.That(inbox.Consume().Z, Is.Zero);
        inbox.Accept(new() { Number = 3, X = 1 });
        inbox.Reset();
        Assert.That(inbox.Ack, Is.EqualTo(3));
        Assert.That(inbox.Consume().X, Is.Zero);
    }

    [Test]
    public void 权威校正只重放未确认输入且重连不复用历史()
    {
        var prediction = new MotionPredictor();
        for (int i = 0; i < 5; i++) prediction.Record(1, 0, 0, false);
        var replay = new List<long>();
        prediction.Reconcile(3, input => replay.Add(input.Number));
        Assert.That(replay, Is.EqualTo(new[] { 4L, 5L }));
        Assert.Throws<InvalidOperationException>(() => prediction.Reconcile(2, _ => { }));
        Assert.Throws<InvalidOperationException>(() => prediction.Reconcile(6, _ => { }));
        prediction.Reset(4);
        Assert.That(prediction.Pending, Is.Zero);
        Assert.That(prediction.Record(0, 0, 0, false).Number, Is.EqualTo(5));
    }

    [Test]
    public void 远端插值跨零度且不向墙后外推()
    {
        var track = new MotionTrack();
        track.Push(5, new MotionPose { X = 1, Yaw = 350, Vertical = -2 });
        track.Push(7, new MotionPose { X = 3, Yaw = 10, Grounded = true });
        track.Push(6, new MotionPose { X = 8 });
        Assert.That(track.Sample(6).X, Is.EqualTo(2));
        Assert.That(track.Sample(6).Yaw % 360, Is.Zero);
        Assert.That(track.Sample(6).Vertical, Is.EqualTo(-1));
        Assert.That(track.Sample(6).Grounded, Is.False);
        Assert.That(track.Sample(7).Grounded);
        Assert.That(track.Sample(10).X, Is.EqualTo(3));
        Assert.That(track.Sample(0).X, Is.EqualTo(1));
    }
}
