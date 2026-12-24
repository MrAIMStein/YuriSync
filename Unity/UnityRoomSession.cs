using System;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;
using YuriSync.Client;
using YuriSync.Core;

namespace YuriSync.Unity
{
    /// <summary>在 Unity 的 Update 内派发快照。场景退出时由持有者释放。</summary>
    public sealed class UnityRoomSession<T> : IDisposable
    {
        private sealed class Codec : IJsonCodec
        {
            private static readonly JsonSerializerSettings Settings = new()
            {
                TypeNameHandling = TypeNameHandling.None,
                MetadataPropertyHandling = MetadataPropertyHandling.Ignore,
                MaxDepth = 32
            };
            public string Encode(object data) => JsonConvert.SerializeObject(data, Settings);
            public TData Decode<TData>(string json) => JsonConvert.DeserializeObject<TData>(json, Settings);
        }

        private readonly RoomClient<T> client;
        private double offlineSince;
        public bool Online => client.Connected;
        public bool Pending => client.Pending;
        public double Time => client.ServerTime;
        public int Joins => client.Joins;
        public NetworkStats Stats => client.Stats;
        public event Action<Snapshot<T>> Received;
        public event Action Lost;
        public event Action<MotionFrame> Moved;

        public UnityRoomSession(int port, string match, int round, int attempt, string player, string ticket)
            : this(port, match, round, attempt, player, ticket, null) { }

        public UnityRoomSession(int port, string match, int round, int attempt, string player, string ticket,
            RoomLinkFactory factory)
        {
            client = new RoomClient<T>(new Codec(), port, match, round, attempt, player, ticket, factory);
            client.Moved += frame => Moved?.Invoke(frame);
            offlineSince = UnityEngine.Time.realtimeSinceStartupAsDouble;
        }

        public bool Submit<TAction>(TAction action) => client.Submit(action);
        public bool Move(MotionInput input) => client.Move(input);
        public void Reconnect()
        {
            if (!Online) return;
            client.Reconnect();
            offlineSince = UnityEngine.Time.realtimeSinceStartupAsDouble;
            Lost?.Invoke();
        }

        public void Update()
        {
            bool wasOnline = Online;
            for (int i = 0; i < 16 && client.Poll(out var next); i++)
            {
                wasOnline = true;
                Received?.Invoke(next);
            }
            if (Online) return;
            if (wasOnline)
            {
                offlineSince = UnityEngine.Time.realtimeSinceStartupAsDouble;
                Lost?.Invoke();
            }
            if (UnityEngine.Time.realtimeSinceStartupAsDouble - offlineSince > 90)
                throw new IOException("恢复连接超时。");
        }

        public void Dispose()
        {
            client.Dispose();
            Received = null;
            Lost = null;
            Moved = null;
        }
    }

    /// <summary>启动器只给本席的分配单。传输不可用时明确拒绝入场，避免误连其他服务。</summary>
    public sealed class RoomEntry
    {
        public int Port { get; set; }
        public int Round { get; set; }
        public int Attempt { get; set; }
        public string Match { get; set; }
        public string Player { get; set; }
        public string Ticket { get; set; }
        public string Transport { get; set; } = "tcp";
        public string Address { get; set; } = "127.0.0.1";

        public GameSession<TAction, TView> Open<TAction, TView>() where TAction : notnull
        {
            RoomLinkFactory factory = null;
            if (Transport == "gns")
            {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE || YURISYNC_GNS
                var ticket = Ticket;
                var address = Address;
                factory = (p, hello, timer) => new YuriSync.Gns.GnsRoomLink(p, hello, timer, ticket, address);
#else
                throw new IOException("此客户端未安装 GNS 模块。");
#endif
            }
            else if (Transport != "tcp" || Address != "127.0.0.1")
                throw new InvalidDataException("传输未启用或回环地址不正确。");
            return new GameSession<TAction, TView>(Port, Match, Round, Attempt, Player, Ticket, factory);
        }
    }

    /// <summary>玩法只持有一份会话。大厅和比赛服分别负责身份及离席策略，共用操作、快照和移动接口。</summary>
    public sealed class GameSession<TAction, TView> : IDisposable where TAction : notnull
    {
        private readonly HostedSession<TAction, TView> hosted;
        private readonly UnityRoomSession<TView> dedicated;
        public bool Online => hosted?.Online ?? dedicated.Online;
        public bool Pending => hosted?.Pending ?? dedicated.Pending;
        public int Joins => dedicated?.Joins ?? (Online ? 1 : 0);
        public double Time => hosted?.Time ?? dedicated.Time;
        public NetworkStats Stats => hosted?.Stats ?? dedicated.Stats;
        public event Action<Snapshot<TView>> Received;
        public event Action Lost;
        public event Action<MotionFrame> Moved;

        public GameSession(IHostedLink link, IPairCodec codec, Func<IWorld<TAction, TView>> create)
        {
            hosted = new HostedSession<TAction, TView>(link, codec, create);
            hosted.Moved += value => Moved?.Invoke(value);
            hosted.Received += f => Received?.Invoke(new Snapshot<TView>
            {
                Seat = f.Seat, Version = f.Version, Time = f.Time, Sequence = f.Sequence, Next = f.Next,
                Status = (Receipt)f.Status, Duplicate = f.Duplicate, Finished = f.Finished, View = f.View
            });
        }

        public GameSession(int port, string match, int round, int attempt, string player, string ticket,
            RoomLinkFactory transport = null)
        {
            dedicated = new UnityRoomSession<TView>(port, match, round, attempt, player, ticket, transport);
            dedicated.Received += value => Received?.Invoke(value);
            dedicated.Moved += value => Moved?.Invoke(value);
            dedicated.Lost += () => Lost?.Invoke();
        }

        public bool Submit(TAction action) => hosted?.Submit(action) ?? dedicated.Submit(action);
        public bool Move(MotionInput input) => hosted?.Move(input) ?? dedicated.Move(input);
        public void Reconnect() => dedicated?.Reconnect();
        public void Update()
        {
            if (hosted != null) hosted.Update();
            else dedicated.Update();
        }

        public void Dispose()
        {
            hosted?.Dispose();
            dedicated?.Dispose();
            Received = null;
            Lost = null;
            Moved = null;
        }
    }
}
