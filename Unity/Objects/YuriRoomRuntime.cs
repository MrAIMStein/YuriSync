using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;
using Guest = YuriSync.Objects.ObjectSession.Guest;

namespace YuriSync.Objects
{
    /// <summary>生命周期只由普通房入口持有，退出后清空全部对象、回调和加载句柄。</summary>
    public static partial class YuriRoomRuntime
    {
        private sealed class LocalView : ClientPeer
        {
            public override void Disconnect() => Lost();
        }

        private static ObjectSession session;
        private static ObjectRoomSettings config;
        private static bool stopping, sceneReady;
        private static readonly List<Guest> waiting = new();
        private static readonly Dictionary<int, RoomPeer> peers = new();
        private static readonly Dictionary<uint, YuriIdentity> objects = new();
        private static readonly Dictionary<ulong, YuriIdentity> existing = new();
        private static readonly Dictionary<uint, GameObject> prefabs = new();
        private static uint lastId;
        public static bool Active => session != null;
        internal static bool IsHost => session?.IsHost == true;
        internal static bool Ready => sceneReady && Player != null;
        internal static bool Loading { get; private set; }
        internal static ClientPeer Local { get; private set; }
        internal static YuriIdentity Player { get; private set; }
        internal static RoomPeer Host => peers.TryGetValue(0, out var host) ? host : null;
        internal static Dictionary<int, RoomPeer> Peers => peers;
        internal static Dictionary<uint, YuriIdentity> Objects => objects;
        internal static double TimeOffset => session?.ClockOffset ?? 0;
        internal static double PingVariance => session?.PingVariance ?? 0;
        internal static double Ping => session?.PingSeconds ?? 0;

        public static void Open(ObjectRoomSettings manager, Func<ObjectSession> createSession)
        {
            if (Active || stopping || manager == null || manager.PlayerPrefab == null ||
                string.IsNullOrEmpty(manager.OnlineScene)) throw new InvalidOperationException("房间启动条件不满足。");
            session = createSession() ?? throw new InvalidOperationException("创建房间会话失败。");
            config = manager;
            session.Admitted += Join;
            session.Removed += Leave;
            session.Enter += Enter;
            session.Disconnected += Lost;
            session.Loaded += Loaded;
            session.Message += Receive;
            Local = new LocalView();
            try
            {
                if (IsHost) manager.StartHost?.Invoke();
                manager.StartClient?.Invoke();
                session.Begin();
            }
            catch
            {
                Stop(false);
                throw;
            }
        }

        private static void Join(Guest member)
        {
            peers.Add(member.connectionId, member);
            RoomServer.OnConnectedEvent?.Invoke(member);
        }

        private static void Enter()
        {
            Local.isAuthenticated = true;
            Loading = true;
            RoomClient.OnConnectedEvent?.Invoke();
            var current = session;
            var operation = SceneManager.LoadSceneAsync(config.OnlineScene);
            if (operation == null) throw new IOException("无法载入普通房场景。");
            operation.completed += _ =>
            {
                if (current != session) return;
                try { BeginScene(); }
                catch (Exception ex)
                {
                    Debug.LogError("普通房场景初始化失败。" + ex);
                    Lost();
                }
            };
        }

        private static void BeginScene()
        {
            foreach (var prefab in config.SpawnPrefabs) Register(prefab);
            Register(config.PlayerPrefab);
            foreach (var entity in UnityEngine.Object.FindObjectsOfType<YuriIdentity>(true))
            {
                if (entity.sceneId == 0 || !entity.gameObject.scene.isLoaded) continue;
                existing.Add(entity.sceneId, entity);
                if (!IsHost && entity.gameObject.activeSelf) entity.gameObject.SetActive(false);
            }
            if (IsHost)
                foreach (var entity in existing.Values.OrderBy(e => e.sceneId))
                    Spawn(entity.gameObject, null);
            sceneReady = true;
            Loading = false;
            session.SceneLoaded();
            foreach (var member in waiting.ToArray()) Loaded(member);
            waiting.Clear();
        }

        private static void Register(GameObject prefab)
        {
            if (prefab != null && prefab.TryGetComponent(out YuriIdentity identity) && identity.assetId != 0)
                prefabs[identity.assetId] = prefab;
        }

        private static void Loaded(Guest member)
        {
            if (!sceneReady) { waiting.Add(member); return; }
            if (!member.isAuthenticated || member.isReady) return;
            member.isReady = true;
            foreach (var entity in objects.Values.ToArray())
                Observe(entity, member);
            var handler = UnityEngine.Object.Instantiate(config.PlayerPrefab);
            Spawn(handler, member, true);
            if (member.connectionId != 0) SendTo(member, Op.Ready, null);
        }

        private static void Leave(Guest member)
        {
            waiting.Remove(member);
            config?.Disconnecting?.Invoke(member);
            peers.Remove(member.connectionId);
            foreach (var entity in objects.Values) entity?.observers.Remove(member.connectionId);
            foreach (var entity in member.owned.ToArray())
                if (entity != null) Destroy(entity.gameObject);
            RoomServer.OnDisconnectedEvent?.Invoke(member);
        }

        public static void SetPlaying(bool playing) => session?.SetPlaying(playing);

        public static void Pump()
        {
            if (session == null || stopping) return;
            try { session.Pump(); }
            catch (Exception ex)
            {
                Debug.LogWarning("普通房连接中断。" + ex.GetType().Name);
                Lost();
            }
        }

        private static void Lost()
        {
            if (stopping || !Active) return;
            config?.Disconnected?.Invoke();
            if (Active) Stop();
        }

        public static void Stop(bool returnToMenu = true)
        {
            if (session == null || stopping) return;
            stopping = true;
            string offline = config == null ? null : config.OfflineScene;
            bool leaveScene = Loading || sceneReady;
            try
            {
                if (IsHost) config?.StopHost?.Invoke();
                config?.StopClient?.Invoke();
                session.Dispose();
                RoomClient.OnDisconnectedEvent?.Invoke();
            }
            finally
            {
                // 后生成的玩法在退出时还会清理物资和房间屏幕。所有停止回调结束后再撤销管理器的写权限。
                var remaining = objects.OrderByDescending(pair => pair.Key).Select(pair => pair.Value).ToArray();
                foreach (var entity in remaining)
                    if (entity != null && objects.Remove(entity.netId)) StopViews(entity);
                foreach (var entity in remaining)
                    if (entity != null && entity.netId != 0) Unbind(entity);
                objects.Clear();
                existing.Clear();
                poses.Clear();
                peers.Clear();
                prefabs.Clear();
                waiting.Clear();
                RoomServer.Clear();
                RoomClient.Clear();
                lastId = 0;
                Local = null;
                Player = null;
                config = null;
                session = null;
                stopping = Loading = sceneReady = false;
                if (leaveScene && returnToMenu && !string.IsNullOrEmpty(offline))
                    SceneManager.LoadSceneAsync(offline);
            }
        }
    }
}
