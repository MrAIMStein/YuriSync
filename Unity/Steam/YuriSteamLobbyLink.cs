using System;
using System.Collections.Generic;
using System.IO;
using Steamworks;

using YuriSync.Objects;

namespace YuriSync.Steam
{
    /// <summary>借用已经加入的 Steam 大厅。建房、邀请和离厅始终由 应用管理。</summary>
    public sealed class YuriSteamLobbyLink : IObjectLink
    {
        private const int Reliable = 17506, Realtime = 17507;
        private readonly CSteamID lobby, owner, self;
        private readonly Callback<SteamNetworkingMessagesSessionRequest_t> requested;
        private readonly Callback<SteamNetworkingMessagesSessionFailed_t> failed;
        private readonly HashSet<CSteamID> open = new();
        private readonly HashSet<CSteamID> awaiting = new();
        private readonly IntPtr[] buffer = new IntPtr[1];
        private bool disposed;
        private bool alternate;
        public event Action<ulong> Lost;

        private readonly Func<bool> isRunning;
        public YuriSteamLobbyLink(CSteamID lobby, CSteamID owner, Func<bool> isRunning = null)
        {
            this.isRunning = isRunning;
            this.lobby = lobby;
            this.owner = owner;
            self = SteamUser.GetSteamID();
            if (!lobby.IsLobby() || !owner.IsValid() || !self.IsValid() ||
                SteamMatchmaking.GetLobbyOwner(lobby) != owner || !Member(self))
                throw new IOException("Steam 房间已变更。");
            requested = Callback<SteamNetworkingMessagesSessionRequest_t>.Create(OnRequest);
            failed = Callback<SteamNetworkingMessagesSessionFailed_t>.Create(OnFailure);
            SteamNetworkingSockets.InitAuthentication();
            SteamNetworkingUtils.InitRelayNetworkAccess();
        }

        private bool Member(CSteamID id)
        {
            int count = SteamMatchmaking.GetNumLobbyMembers(lobby);
            for (int i = 0; i < count; ++i)
                if (SteamMatchmaking.GetLobbyMemberByIndex(lobby, i) == id) return true;
            return false;
        }

        private bool Eligible(CSteamID id) =>
            !disposed && id.IsValid() && id != self && (self == owner || id == owner);

        private bool Allowed(CSteamID id) => Eligible(id) && Member(id);

        private void OnRequest(SteamNetworkingMessagesSessionRequest_t notice)
        {
            var id = notice.m_identityRemote.GetSteamID();
            if (!Eligible(id)) return;
            // Steam 消息请求可能比大厅成员变更回调早一帧。
            if (!Member(id))
            {
                if (awaiting.Count < 24) awaiting.Add(id);
                return;
            }
            if (SteamNetworkingMessages.AcceptSessionWithUser(ref notice.m_identityRemote)) open.Add(id);
        }

        private void OnFailure(SteamNetworkingMessagesSessionFailed_t notice)
        {
            CSteamID id = notice.m_info.m_identityRemote.GetSteamID();
            if (!disposed && open.Remove(id)) Lost?.Invoke(id.m_SteamID);
        }

        public void Poll()
        {
            if (SteamMatchmaking.GetLobbyOwner(lobby) != owner || !Member(self))
                throw new IOException("房主已离开或本机已不在大厅。");
            if (awaiting.Count == 0) return;
            foreach (var id in new List<CSteamID>(awaiting))
            {
                if (!Allowed(id)) continue;
                var remote = new SteamNetworkingIdentity();
                remote.SetSteamID(id);
                if (SteamNetworkingMessages.AcceptSessionWithUser(ref remote)) open.Add(id);
                awaiting.Remove(id);
            }
        }

        public bool Contains(ulong id) => Allowed(new CSteamID(id));

        public void Send(ulong to, byte[] data, bool realtime)
        {
            var user = new CSteamID(to);
            if (!Allowed(user) || data == null || data.Length == 0 || data.Length > 262144)
                throw new IOException("无效的房间消息或收件人。");
            open.Add(user);
            YuriSteamChannel.Send(user, realtime ? Realtime : Reliable, realtime, data);
        }

        public bool Read(out ulong from, out bool realtime, out byte[] data)
        {
            for (int i = 0; i < 2; i++)
            {
                realtime = alternate;
                alternate = !alternate;
                if (!YuriSteamChannel.Read(realtime ? Realtime : Reliable, realtime, buffer,
                    self == owner ? 65536 : 262144, Allowed, out var id, out data)) continue;
                from = id.m_SteamID;
                return true;
            }
            from = 0;
            realtime = false;
            data = null;
            return false;
        }

        public void Drop(ulong steamId)
        {
            var user = new CSteamID(steamId);
            awaiting.Remove(user);
            if (open.Remove(user)) YuriSteamChannel.Close(user, Reliable, Realtime);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            requested.Dispose();
            failed.Dispose();
            if (isRunning == null || isRunning())
                foreach (var user in open) YuriSteamChannel.Close(user, Reliable, Realtime);
            open.Clear();
            awaiting.Clear();
        }
    }
}
