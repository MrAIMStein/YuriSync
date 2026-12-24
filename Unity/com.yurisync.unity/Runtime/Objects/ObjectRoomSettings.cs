using System;
using System.Collections.Generic;
using UnityEngine;

namespace YuriSync.Objects
{
    /// <summary>由应用提供场景、预制体和生命周期回调。会话只持有本次房间的设置。</summary>
    public sealed class ObjectRoomSettings
    {
        public string OnlineScene;
        public string OfflineScene;
        public GameObject PlayerPrefab;
        public IEnumerable<GameObject> SpawnPrefabs = Array.Empty<GameObject>();
        public Action StartHost, StartClient, StopHost, StopClient, Disconnected;
        public Action<RoomPeer> Disconnecting;
        public Action<RoomPeer, PacketReader> Request;
        public Action<PacketReader> Response;
    }
}
