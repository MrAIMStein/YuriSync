using System;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;
using YuriSync.Client;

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
        public event Action<Snapshot<T>> Received;
        public event Action Lost;

        public UnityRoomSession(int port, string match, int round, int attempt, string player, string ticket)
        {
            client = new RoomClient<T>(new Codec(), port, match, round, attempt, player, ticket);
            offlineSince = UnityEngine.Time.realtimeSinceStartupAsDouble;
        }

        public bool Submit<TAction>(TAction action) => client.Submit(action);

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
        }
    }
}
