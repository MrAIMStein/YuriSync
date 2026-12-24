using System;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;
using Steamworks;
using YuriSync.Unity;

namespace YuriSync.Steam
{
    /// <summary>两席 Steam 好友房。只接收本桌对端的专用可靠通道。</summary>
    public sealed class YuriSteamPair : IUnityPairLink
    {
        private const int Channel = 17503;
        private readonly string RoomTag;
        private readonly Func<bool> isRunning;
        private readonly string Protocol;
        private readonly IntPtr[] buffer = new IntPtr[1];
        private readonly CSteamID self;
        private CSteamID target, lobby, owner, remote;
        private SteamNetworkingIdentity identity;
        private readonly CallResult<LobbyCreated_t> created;
        private readonly CallResult<LobbyEnter_t> entered;
        private readonly Callback<SteamNetworkingMessagesSessionRequest_t> request;
        private readonly Callback<SteamNetworkingMessagesSessionFailed_t> failure;
        private readonly Callback<GameLobbyJoinRequested_t> invited;
        private bool authenticated, joining, disposed;
        private double since, lastSeen, lastPing;
        private string fault;
        private static double Now => Time.realtimeSinceStartupAsDouble;
        public bool IsHost { get; }
        public bool Ready => remote.IsValid();
        public string LobbyId => lobby.IsValid() ? lobby.m_SteamID.ToString() : "";
        public string RoomId => "steam-" + Protocol + "-" + lobby.m_SteamID;
        public string Hint => !authenticated ? "正在验证 Steam 网络连接…" :
            Ready ? "正在连接对手…" :
            lobby.IsValid() && IsHost ? $"普通房 {lobby.m_SteamID}    等待对手 · F2 邀请好友" :
            !IsHost && !target.IsValid() ? "已就绪，等待 Steam 好友邀请…" :
            IsHost ? "正在创建 Steam 好友房…" : "正在加入 Steam 好友房…";

        public YuriSteamPair(string arg, string tag, string roomTag = "yurisync.pair", Func<bool> isRunning = null)
        {
            if (string.IsNullOrWhiteSpace(tag)) throw new ArgumentException(nameof(tag));
            Protocol = tag;
            RoomTag = roomTag;
            this.isRunning = isRunning;
            IsHost = arg == "host";
            if (!IsHost && arg != "wait")
            {
                if (!ulong.TryParse(arg, out var id) || !(target = new CSteamID(id)).IsLobby())
                    throw new InvalidDataException("房间号无效");
            }
            if (isRunning?.Invoke() == false || !SteamUser.BLoggedOn() || !(self = SteamUser.GetSteamID()).IsValid())
                throw new IOException("请登录有游戏权限的 Steam 账号");
            created = CallResult<LobbyCreated_t>.Create(Created);
            entered = CallResult<LobbyEnter_t>.Create(Entered);
            invited = Callback<GameLobbyJoinRequested_t>.Create(Invited);
            request = Callback<SteamNetworkingMessagesSessionRequest_t>.Create(Requested);
            failure = Callback<SteamNetworkingMessagesSessionFailed_t>.Create(Failed);
            SteamNetworkingSockets.InitAuthentication();
            SteamNetworkingUtils.InitRelayNetworkAccess();
            since = Now;
        }

        private void Created(LobbyCreated_t result, bool failed)
        {
            if (failed || result.m_eResult != EResult.k_EResultOK)
            {
                fault = "Steam 建房失败 " + result.m_eResult;
                return;
            }
            lobby = new CSteamID(result.m_ulSteamIDLobby);
            owner = self;
            if (SteamMatchmaking.GetLobbyOwner(lobby) != self ||
                !SteamMatchmaking.SetLobbyData(lobby, RoomTag, Protocol))
                fault = "普通房初始化失败";
        }

        private void Entered(LobbyEnter_t result, bool failed)
        {
            var response = (EChatRoomEnterResponse)result.m_EChatRoomEnterResponse;
            if (failed || response != EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                fault = "加入失败，请核对房间号和好友关系 " + result.m_EChatRoomEnterResponse;
                return;
            }
            lobby = new CSteamID(result.m_ulSteamIDLobby);
            owner = SteamMatchmaking.GetLobbyOwner(lobby);
            if (lobby != target || !owner.IsValid() || owner == self ||
                SteamMatchmaking.GetLobbyData(lobby, RoomTag) != Protocol ||
                SteamMatchmaking.GetLobbyMemberLimit(lobby) != 2)
                fault = "不是同版本的双人测试房";
        }

        public void Invite()
        {
            if (IsHost && lobby.IsValid() && !Ready) SteamFriends.ActivateGameOverlayInviteDialog(lobby);
        }

        private void Invited(GameLobbyJoinRequested_t data)
        {
            if (!IsHost && !target.IsValid() && !joining && data.m_steamIDLobby.IsLobby())
                target = data.m_steamIDLobby;
        }

        private void Requested(SteamNetworkingMessagesSessionRequest_t data)
        {
            if (!disposed && Ready && data.m_identityRemote.GetSteamID() == remote && MemberPresent())
                SteamNetworkingMessages.AcceptSessionWithUser(ref data.m_identityRemote);
        }

        private void Failed(SteamNetworkingMessagesSessionFailed_t data)
        {
            if (Ready && data.m_info.m_identityRemote.GetSteamID() == remote)
                fault = "Steam 对端连接失败 " + data.m_info.m_eEndReason;
        }

        private bool MemberPresent()
        {
            if (!lobby.IsValid() || SteamMatchmaking.GetLobbyOwner(lobby) != owner ||
                SteamMatchmaking.GetNumLobbyMembers(lobby) != 2) return false;
            var a = SteamMatchmaking.GetLobbyMemberByIndex(lobby, 0);
            var b = SteamMatchmaking.GetLobbyMemberByIndex(lobby, 1);
            return a == self && b == remote || b == self && a == remote;
        }

        public void Pump()
        {
            if (disposed) throw new ObjectDisposedException(nameof(YuriSteamPair));
            if (fault != null) throw new IOException(fault);
            if (!authenticated)
            {
                var state = SteamNetworkingSockets.GetAuthenticationStatus(out _);
                if (state != ESteamNetworkingAvailability.k_ESteamNetworkingAvailability_Current)
                {
                    if (Now - since > 120) throw new IOException("Steam 网络认证超时 " + (int)state);
                    return;
                }
                authenticated = true;
            }
            if (!joining)
            {
                if (!IsHost && !target.IsValid()) return;
                joining = true;
                since = Now;
                if (IsHost)
                    created.Set(SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, 2));
                else entered.Set(SteamMatchmaking.JoinLobby(target));
                return;
            }
            if (!lobby.IsValid())
            {
                if (Now - since > 35) throw new IOException("Steam 大厅等待超时");
                return;
            }
            if (SteamMatchmaking.GetLobbyOwner(lobby) != owner)
                throw new IOException("房主已离开，本桌结束");
            if (!Ready)
            {
                if (SteamMatchmaking.GetNumLobbyMembers(lobby) != 2) return;
                var first = SteamMatchmaking.GetLobbyMemberByIndex(lobby, 0);
                remote = first == self ? SteamMatchmaking.GetLobbyMemberByIndex(lobby, 1) : first;
                if (!Ready || remote == self || !MemberPresent() || !IsHost && remote != owner)
                    throw new IOException("房间成员与预期不符");
                if (IsHost && !SteamMatchmaking.SetLobbyJoinable(lobby, false))
                    throw new IOException("锁定普通房失败");
                identity.SetSteamID(remote);
                lastSeen = Now;
                // 双方主动发送握手。即使会话请求早于成员回调，也能建立已认证通道。
                Ping();
            }
            if (!MemberPresent()) throw new IOException("对手已离开，本桌结束");
            if (Now - lastSeen > 35) throw new IOException("对手连接超时，本桌结束");
            if (Now - lastPing > 4) Ping();
        }

        private void Ping()
        {
            Send(new byte[] { 0 });
            lastPing = Now;
        }

        public void Send(byte[] data)
        {
            if (disposed || !Ready || data.Length == 0 || data.Length > 262144)
                throw new InvalidDataException("无效的 Steam 消息");
            var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                var result = SteamNetworkingMessages.SendMessageToUser(ref identity, pin.AddrOfPinnedObject(),
                    (uint)data.Length, Constants.k_nSteamNetworkingSend_ReliableNoNagle, Channel);
                if (result != EResult.k_EResultOK) throw new IOException("Steam 发送失败 " + result);
            }
            finally { pin.Free(); }
        }

        public bool TryReceive(out byte[] data)
        {
            data = null;
            for (int i = 0; i < 8; i++)
            {
                int count = SteamNetworkingMessages.ReceiveMessagesOnChannel(Channel, buffer, 1);
                if (count < 0) throw new IOException("Steam 接收失败");
                if (count == 0) return false;
                try
                {
                    var message = SteamNetworkingMessage_t.FromIntPtr(buffer[0]);
                    if (message.m_identityPeer.GetSteamID() != remote || message.m_nChannel != Channel) continue;
                    if (message.m_cbSize < 1 || message.m_cbSize > (IsHost ? 16384 : 262144))
                        throw new InvalidDataException("Steam 消息大小异常");
                    lastSeen = Now;
                    if (message.m_cbSize == 1 && Marshal.ReadByte(message.m_pData) == 0) continue;
                    data = new byte[message.m_cbSize];
                    Marshal.Copy(message.m_pData, data, 0, data.Length);
                    return true;
                }
                finally { SteamNetworkingMessage_t.Release(buffer[0]); }
            }
            return false;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            request.Dispose();
            failure.Dispose();
            invited.Dispose();
            entered.Dispose();
            created.Dispose();
            if (isRunning?.Invoke() == false) return;
            if (Ready) SteamNetworkingMessages.CloseChannelWithUser(ref identity, Channel);
            if (lobby.IsValid()) SteamMatchmaking.LeaveLobby(lobby);
        }
    }
}
