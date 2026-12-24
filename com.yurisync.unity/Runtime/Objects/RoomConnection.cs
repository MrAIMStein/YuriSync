using System.Collections.Generic;

namespace YuriSync.Objects
{
    /// <summary>普通房里一条已知的连接。传输、认证和掉线策略由房间持有。</summary>
    public abstract class RoomConnection
    {
        public int connectionId { get; }
        public virtual string address => string.Empty;
        public bool isAuthenticated;
        public bool isReady;
        public object authenticationData;
        public YuriIdentity identity { get; internal set; }
        protected RoomConnection(int id) => connectionId = id;
        public abstract void Disconnect();
        public void AttachPlayer(YuriIdentity player) => identity = player;
    }

    public class RoomPeer : RoomConnection
    {
        public readonly HashSet<YuriIdentity> owned = new();
        public RoomPeer(int id) : base(id) { }
        public override void Disconnect() => isReady = isAuthenticated = false;
    }

    public class ClientPeer : RoomConnection
    {
        public ClientPeer() : base(0) { }
        public override void Disconnect() => isReady = isAuthenticated = false;
    }

    public enum RoomConnectionError { Disconnected, InvalidMessage, Timeout, Unavailable }
}
