using System;
using System.IO;
using UnityEngine;
using Steamworks;
using YuriSync.Unity;
using YuriSync.Core;

namespace YuriSync.Steam
{
    /// <summary>多人 Steam 好友房。按冻结的成员表校验可靠和实时通道。</summary>
    public sealed class YuriSteamTable : IUnityTableLink, IRealtimeHostedLink
    {
        private const int Channel = 17504, MotionChannel = 17505;
        private bool nextRealtime;
        public double RttMs { get; private set; } = -1;
        public int Heartbeats { get; private set; }
        public int RealtimeProbes { get; private set; }
        private readonly string RoomTag;
        private readonly Func<bool> isRunning;
        private readonly string protocol;
        private readonly IntPtr[] buffer = new IntPtr[1];
        private readonly CSteamID self;
        private CSteamID target, lobby, owner;
        private readonly CSteamID[] members;
        private readonly double[] seen;
        public int Count => members.Length;
        public int Seat { get; private set; } = -1;
        private readonly CallResult<LobbyCreated_t> created;
        private readonly CallResult<LobbyEnter_t> entered;
        private readonly Callback<SteamNetworkingMessagesSessionRequest_t> request;
        private readonly Callback<SteamNetworkingMessagesSessionFailed_t> failure;
        private readonly Callback<GameLobbyJoinRequested_t> invited;
        private bool authenticated, joining, disposed;
        private double since, lastPing;
        private string fault;
        private static double Now => Time.realtimeSinceStartupAsDouble;
        public bool IsHost { get; }
        public bool Ready => Seat >= 0;
        public string LobbyId => lobby.IsValid() ? lobby.m_SteamID.ToString() : "";
        public string RoomId => "steam-" + protocol + "-" + lobby.m_SteamID;
        public string Hint => !authenticated ? "正在验证 Steam 网络连接…" :
            Ready ? "正在连接对手…" :
            lobby.IsValid() && IsHost ? $"普通房 {lobby.m_SteamID}    等待对手 · F2 邀请好友" :
            !IsHost && !target.IsValid() ? "已就绪，等待 Steam 好友邀请…" :
            IsHost ? "正在创建 Steam 好友房…" : "正在加入 Steam 好友房…";

        public YuriSteamTable(string arg, string tag, int count, string roomTag = "yurisync.table", Func<bool> isRunning = null)
        {
            RoomTag = roomTag;
            this.isRunning = isRunning;
            if (count < 2 || count > 24 || string.IsNullOrWhiteSpace(tag) || tag.Length > 48)
                throw new ArgumentException("无效的桌型。");
            members = new CSteamID[count];
            seen = new double[count];
            protocol = "ys2-" + tag;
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
                !SteamMatchmaking.SetLobbyData(lobby, RoomTag, protocol))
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
                SteamMatchmaking.GetLobbyData(lobby, RoomTag) != protocol ||
                SteamMatchmaking.GetLobbyMemberLimit(lobby) != Count)
                fault = "房间规则或人数不匹配";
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

        private int Source(CSteamID id)
        {
            if (!Ready || !id.IsValid()) return -1;
            int index = Array.IndexOf(members, id);
            return index != Seat && (IsHost || index == 0) ? index : -1;
        }

        private void Requested(SteamNetworkingMessagesSessionRequest_t data)
        {
            if (!disposed && Source(data.m_identityRemote.GetSteamID()) >= 0)
                SteamNetworkingMessages.AcceptSessionWithUser(ref data.m_identityRemote);
        }

        private void Failed(SteamNetworkingMessagesSessionFailed_t data)
        {
            int index = Source(data.m_info.m_identityRemote.GetSteamID());
            if (!disposed && index >= 0) Drop(index);
        }

        // 各端看到的大厅枚举顺序可能不同。固定房主为 0 号，其他身份按相同次序分配，开局后不补位。
        private void Freeze()
        {
            if (SteamMatchmaking.GetNumLobbyMembers(lobby) != Count) return;
            for (int i = 0; i < Count; i++)
            {
                var id = SteamMatchmaking.GetLobbyMemberByIndex(lobby, i);
                if (!id.IsValid() || Array.IndexOf(members, id, 0, i) >= 0) return;
                members[i] = id;
            }
            int host = Array.IndexOf(members, owner);
            if (host < 0 || Array.IndexOf(members, self) < 0) return;
            if (IsHost && !SteamMatchmaking.SetLobbyJoinable(lobby, false)) throw new IOException("锁定普通房失败");
            members[host] = members[0];
            members[0] = owner;
            Array.Sort(members, 1, Count - 1);
            Seat = Array.IndexOf(members, self);
            for (int i = 0; i < Count; i++) seen[i] = Now;
            Ping();
        }

        private bool Member(CSteamID id)
        {
            int n = SteamMatchmaking.GetNumLobbyMembers(lobby);
            for (int i = 0; i < n; i++)
                if (SteamMatchmaking.GetLobbyMemberByIndex(lobby, i) == id) return true;
            return false;
        }

        public void Pump()
        {
            if (disposed) throw new ObjectDisposedException(nameof(YuriSteamTable));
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
                    created.Set(SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, Count));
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
            if (!Ready) { Freeze(); return; }
            for (int i = 0; i < Count; i++)
                if (Source(members[i]) >= 0 && (!Member(members[i]) || Now - seen[i] > 35)) Drop(i);
            if (Now - lastPing > 4) Ping();
        }

        public bool Present(int index) => members[index].IsValid();

        public void Drop(int index)
        {
            if (index == Seat || !Present(index)) return;
            if (IsHost || index == 0)
            {
                YuriSteamChannel.Close(members[index], Channel, MotionChannel);
            }
            members[index] = default;
        }

        private void Ping()
        {
            for (int i = 0; i < Count; i++)
            {
                if (Source(members[i]) < 0) continue;
                try
                {
                    Send(i, new byte[] { 0 });
                    Send(i, new byte[] { 0 }, true);
                    var remote = new SteamNetworkingIdentity();
                    remote.SetSteamID(members[i]);
                    if (SteamNetworkingMessages.GetSessionConnectionInfo(ref remote, out _, out var status) ==
                        ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected)
                        RttMs = status.m_nPing;
                }
                catch (IOException) { Drop(i); }
            }
            lastPing = Now;
        }

        public void Send(int to, byte[] data) => Send(to, data, false);

        public void Send(int to, byte[] data, bool realtime)
        {
            if (disposed || to < 0 || to >= Count || Source(members[to]) != to)
                throw new IOException("无效的 Steam 目标席位");
            YuriSteamChannel.Send(members[to], realtime ? MotionChannel : Channel, realtime, data);
        }

        public bool TryReceive(out int from, out byte[] data) => TryReceive(out from, out data, out _);

        public bool TryReceive(out int from, out byte[] data, out bool realtime)
        {
            realtime = false;
            int empty = 0;
            from = -1;
            data = null;
            for (int i = 0; i < 16; i++)
            {
                realtime = nextRealtime;
                nextRealtime = !nextRealtime;
                int channel = realtime ? MotionChannel : Channel;
                if (!YuriSteamChannel.Read(channel, realtime, buffer, 262144,
                    id => Source(id) >= 0, out var user, out data))
                {
                    if (++empty == 2) return false;
                    continue;
                }
                empty = 0;
                if (data == null) continue;
                from = Source(user);
                if (IsHost && data.Length > 16384) { Drop(from); continue; }
                seen[from] = Now;
                if (data.Length == 1 && data[0] == 0)
                {
                    if (realtime) RealtimeProbes++; else Heartbeats++;
                    continue;
                }
                return true;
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
            if (Ready) for (int i = 0; i < Count; i++) Drop(i);
            if (lobby.IsValid()) SteamMatchmaking.LeaveLobby(lobby);
        }
    }
}
