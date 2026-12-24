using System;
using System.Collections.Generic;
using UnityEngine;

namespace YuriSync.Objects
{
    /// <summary>
    /// 预制体以资源编号生成，场景对象以烘焙编号配对，运行时编号只在本次房间内有效。
    /// 注册、所有权与销毁由 YuriSync 房间驱动，不维护跨房间的全局对象表。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class YuriIdentity : MonoBehaviour
    {
        [HideInInspector] public ulong sceneId;
        [SerializeField, HideInInspector] private uint _assetId;
        public uint assetId => _assetId;
        public uint netId { get; internal set; }
        public bool isServer { get; internal set; }
        public bool isClient { get; internal set; }
        public bool isOwned { get; internal set; }
        public bool isLocalPlayer { get; internal set; }
        private RoomPeer owner;
        public RoomPeer connectionToClient
        {
            get => owner;
            internal set
            {
                if (owner == value) return;
                if (owner != null)
                {
                    owner.owned.Remove(this);
                    if (owner.identity == this) owner.identity = null;
                }
                owner = value;
                owner?.owned.Add(this);
            }
        }
        public RoomConnection connectionToServer { get; internal set; }
        public readonly Dictionary<int, RoomPeer> observers = new();
        public YuriBehaviour[] Views { get; private set; } = Array.Empty<YuriBehaviour>();

        public static uint AssetGuidToUint(Guid guid) => unchecked((uint)guid.GetHashCode());

        public void InitializeViews()
        {
            var all = GetComponentsInChildren<YuriBehaviour>(true);
            var attached = new List<YuriBehaviour>(all.Length);
            foreach (var view in all)
            {
                if (view.GetComponentInParent<YuriIdentity>(true) != this) continue;
                if (attached.Count > byte.MaxValue) throw new InvalidOperationException("房间对象组件数量超过 256。");
                view.Attach(this, (byte)attached.Count);
                attached.Add(view);
            }
            Views = attached.ToArray();
        }

        private void Awake() => InitializeViews();

        public void Bind(uint id, bool host, bool mine, bool player, RoomPeer peer, RoomConnection local)
        {
            if (id == 0 || netId != 0) throw new InvalidOperationException("房间对象编号无效或重复绑定。");
            if (player && !mine) throw new InvalidOperationException("本地角色必须由本机持有。");
            InitializeViews();
            netId = id;
            isServer = host;
            isClient = true;
            isOwned = mine;
            isLocalPlayer = player;
            connectionToClient = peer;
            connectionToServer = mine ? local : null;
            if (player) local?.AttachPlayer(this);
            foreach (var view in Views) view.BeginSync();
        }

        public void Unbind()
        {
            foreach (var view in Views) if (view != null) view.EndSync();
            if (connectionToServer?.identity == this) connectionToServer.AttachPlayer(null);
            connectionToServer = null;
            connectionToClient = null;
            observers.Clear();
            netId = 0;
            isServer = isClient = isOwned = isLocalPlayer = false;
        }

#if UNITY_EDITOR
        // 仅在制作资源时补齐缺失的编号。不能在编辑器播放、实例化或场景加载中重写已烘焙的编号。
        private void OnValidate()
        {
            if (Application.isPlaying || UnityEditor.EditorApplication.isPlayingOrWillChangePlaymode) return;
            string path = UnityEditor.AssetDatabase.GetAssetPath(gameObject);
            if (!string.IsNullOrEmpty(path) && path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
            {
                if (_assetId == 0 && Guid.TryParse(UnityEditor.AssetDatabase.AssetPathToGUID(path), out var guid))
                    _assetId = AssetGuidToUint(guid);
                return;
            }
            if (sceneId != 0 || !gameObject.scene.IsValid() || string.IsNullOrEmpty(gameObject.scene.path) ||
                !gameObject.scene.path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) ||
                UnityEditor.SceneManagement.EditorSceneManager.IsPreviewSceneObject(gameObject)) return;
            sceneId = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0);
        }
#endif
    }
}
