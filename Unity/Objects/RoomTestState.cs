#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEngine;

namespace YuriSync.Objects
{
    // 离线夹具的身份、时间与可见对象由测试控制。实际传输仍由房间运行时独占。
    public enum FixtureConnectionState { None, Connecting, Connected, Disconnecting, Disconnected }

    public static class FixtureHost
    {
        public static bool active { get; internal set; }
        public static bool activeHost => active && localConnection != null;
        public static bool isLoadingScene;
        public static RoomPeer localConnection { get; internal set; }
        public static readonly Dictionary<int, RoomPeer> connections = new();
        public static readonly Dictionary<uint, YuriIdentity> spawned = new();
        private static uint sequence;

        public static void Spawn(GameObject obj, RoomPeer owner = null)
        {
            if (!active) throw new System.InvalidOperationException("尚未开启测试房间。");
            var identity = obj.GetComponent<YuriIdentity>();
            while (spawned.ContainsKey(++sequence) || sequence == 0) { }
            identity.Bind(sequence, true, owner != null && owner == localConnection, false, owner, FixtureClient.connection);
            identity.isClient = activeHost;
            spawned.Add(sequence, identity);
            foreach (var view in identity.Views) view.OnStartServer();
        }

        public static void Destroy(GameObject obj)
        {
            var identity = obj.GetComponent<YuriIdentity>();
            if (identity == null || !spawned.Remove(identity.netId)) return;
            foreach (var view in identity.Views) if (view != null) view.OnStopServer();
            identity.Unbind();
            Object.Destroy(obj);
        }
    }

    public static class FixtureClient
    {
        internal static FixtureConnectionState connectState;
        internal static double localTimeline;
        public static bool active => isConnected || connectState == FixtureConnectionState.Connecting;
        public static bool isConnected => connectState == FixtureConnectionState.Connected;
        public static bool isLoadingScene;
        public static bool ready;
        public static RoomConnection connection { get; internal set; }
        public static YuriIdentity localPlayer { get; internal set; }
        public static readonly Dictionary<uint, YuriIdentity> spawned = new();
    }

    public static class FixtureClock
    {
        // 离线夹具可先投递快照再连接，非房主时始终采用测试注入的时间线。
        public static double time => FixtureHost.active ? Time.unscaledTimeAsDouble : FixtureClient.localTimeline;
    }
}
#endif
