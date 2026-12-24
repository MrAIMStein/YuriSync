using System;
using System.Collections.Generic;
using UnityEngine;

namespace YuriSync.Objects
{
#if UNITY_EDITOR
    // 仅连接离线测试使用的假身份和对象表。实际普通房始终优先，构建不含测试入口。
    public static class RoomEditFixtures
    {
        internal static bool Isolated => !YuriRoomRuntime.Active && (!Application.isPlaying || Spawn != null);
        internal static Action<GameObject, RoomPeer> Spawn { get; private set; }
        internal static Action<GameObject> Destroy { get; private set; }

        public static void BeginIsolatedPlay(Action<GameObject, RoomPeer> spawn,
            Action<GameObject> destroy)
        {
            if (YuriRoomRuntime.Active || Spawn != null || !Application.isPlaying ||
                !string.IsNullOrEmpty(UnityEngine.SceneManagement.SceneManager.GetActiveScene().path))
                throw new InvalidOperationException("仅允许在隔离测试场景中接管假对象表。");
            Spawn = spawn;
            Destroy = destroy;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        public static void EndIsolatedPlay()
        {
            Spawn = null;
            Destroy = null;
        }
    }
#endif

    /// <summary>普通房由房主分配对象编号，并在每个连接加载完成后下发初始状态。</summary>
    public static class RoomServer
    {
        public static bool active
        {
            get
            {
#if UNITY_EDITOR
                if (RoomEditFixtures.Isolated) return FixtureHost.active;
#endif
                return YuriRoomRuntime.IsHost;
            }
        }
        public static bool isLoadingScene
        {
            get
            {
#if UNITY_EDITOR
                if (RoomEditFixtures.Isolated) return FixtureHost.isLoadingScene;
#endif
                return active && YuriRoomRuntime.Loading;
            }
        }
        public static RoomPeer localConnection
        {
            get
            {
#if UNITY_EDITOR
                if (RoomEditFixtures.Isolated) return FixtureHost.localConnection;
#endif
                return YuriRoomRuntime.Host;
            }
        }
        public static Dictionary<int, RoomPeer> connections
        {
            get
            {
#if UNITY_EDITOR
                if (RoomEditFixtures.Isolated) return FixtureHost.connections;
#endif
                return YuriRoomRuntime.Peers;
            }
        }
        public static Dictionary<uint, YuriIdentity> spawned
        {
            get
            {
#if UNITY_EDITOR
                if (RoomEditFixtures.Isolated) return FixtureHost.spawned;
#endif
                return YuriRoomRuntime.Objects;
            }
        }
        public static Action<RoomPeer> OnConnectedEvent;
        public static Action<RoomPeer> OnDisconnectedEvent;
        public static Action<RoomPeer, RoomConnectionError, string> OnErrorEvent;
        public static void Spawn(GameObject obj, RoomPeer owner = null)
        {
#if UNITY_EDITOR
            if (RoomEditFixtures.Isolated && RoomEditFixtures.Spawn != null)
            {
                RoomEditFixtures.Spawn(obj, owner);
                return;
            }
#endif
            YuriRoomRuntime.Spawn(obj, owner);
        }

        public static void Destroy(GameObject obj)
        {
#if UNITY_EDITOR
            if (RoomEditFixtures.Isolated && RoomEditFixtures.Destroy != null)
            {
                RoomEditFixtures.Destroy(obj);
                return;
            }
#endif
            YuriRoomRuntime.Destroy(obj);
        }
        internal static void Clear()
        {
            OnConnectedEvent = OnDisconnectedEvent = null;
            OnErrorEvent = null;
        }
    }

    public static class RoomClient
    {
        public static bool active
        {
            get
            {
#if UNITY_EDITOR
                if (RoomEditFixtures.Isolated) return FixtureClient.active;
#endif
                return YuriRoomRuntime.Active;
            }
        }
        public static bool isConnected
        {
            get
            {
#if UNITY_EDITOR
                if (RoomEditFixtures.Isolated) return FixtureClient.isConnected;
#endif
                return connection?.isAuthenticated == true;
            }
        }
        public static bool isLoadingScene
        {
            get
            {
#if UNITY_EDITOR
                if (RoomEditFixtures.Isolated) return FixtureClient.isLoadingScene;
#endif
                return YuriRoomRuntime.Loading;
            }
        }
        public static bool ready
        {
            get
            {
#if UNITY_EDITOR
                if (RoomEditFixtures.Isolated) return FixtureClient.ready;
#endif
                return YuriRoomRuntime.Ready;
            }
        }
        public static YuriIdentity localPlayer
        {
            get
            {
#if UNITY_EDITOR
                if (RoomEditFixtures.Isolated) return FixtureClient.localPlayer;
#endif
                return YuriRoomRuntime.Player;
            }
        }
        public static RoomConnection connection
        {
            get
            {
#if UNITY_EDITOR
                if (RoomEditFixtures.Isolated) return FixtureClient.connection;
#endif
                return YuriRoomRuntime.Local;
            }
        }
        public static Dictionary<uint, YuriIdentity> spawned
        {
            get
            {
#if UNITY_EDITOR
                if (RoomEditFixtures.Isolated) return FixtureClient.spawned;
#endif
                return YuriRoomRuntime.Objects;
            }
        }
        public static Action OnConnectedEvent;
        public static Action OnDisconnectedEvent;
        public static Action<RoomConnectionError, string> OnErrorEvent;
        public static void Disconnect() => connection?.Disconnect();
        internal static void Clear()
        {
            OnConnectedEvent = OnDisconnectedEvent = null;
            OnErrorEvent = null;
        }
    }

    public static class RoomClock
    {
        public static double time
        {
            get
            {
#if UNITY_EDITOR
                if (RoomEditFixtures.Isolated) return FixtureClock.time;
#endif
                // 同一帧的规则判断、快照与按钮读取同一个时刻。传输层另用实时钟计算往返耗时。
                return Time.unscaledTimeAsDouble + YuriRoomRuntime.TimeOffset;
            }
        }
        public static double rtt => YuriRoomRuntime.Ping;
        public static double rttVariance => YuriRoomRuntime.PingVariance;
    }
}
