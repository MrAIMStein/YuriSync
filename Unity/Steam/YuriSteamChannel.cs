using System;
using System.IO;
using System.Runtime.InteropServices;
using Steamworks;

namespace YuriSync.Steam
{
    /// <summary>共用 Steam 消息收发。只从平台读取对端身份，不解析业务包里的玩家编号。</summary>
    public static class YuriSteamChannel
    {
        public delegate EResult SendMessage(ref SteamNetworkingIdentity recipient, IntPtr buffer, uint length,
            int flags, int channel);
        private static readonly SendMessage PlatformSend = SteamNetworkingMessages.SendMessageToUser;

        public static void Send(CSteamID user, int channel, bool realtime, byte[] data,
            SendMessage send = null)
        {
            if (!user.IsValid() || data == null || data.Length == 0 || data.Length > 262144)
                throw new IOException("无效的 Steam 消息或目标席位");
            var identity = new SteamNetworkingIdentity();
            identity.SetSteamID(user);
            var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                var result = (send ?? PlatformSend)(ref identity, pin.AddrOfPinnedObject(),
                    (uint)data.Length, realtime ? Constants.k_nSteamNetworkingSend_UnreliableNoNagle :
                    Constants.k_nSteamNetworkingSend_ReliableNoNagle, channel);
                if (realtime && result == EResult.k_EResultLimitExceeded) return;
                if (result != EResult.k_EResultOK) throw new IOException("Steam 发送失败 " + result);
            }
            finally { pin.Free(); }
        }

        public static bool Read(int channel, bool realtime, IntPtr[] buffer, int limit,
            Func<CSteamID, bool> accept, out CSteamID sender, out byte[] data)
        {
            sender = default;
            data = null;
            int count = SteamNetworkingMessages.ReceiveMessagesOnChannel(channel, buffer, 1);
            if (count < 0) throw new IOException("Steam 接收失败");
            if (count == 0) return false;
            try
            {
                var message = SteamNetworkingMessage_t.FromIntPtr(buffer[0]);
                sender = message.m_identityPeer.GetSteamID();
                // 无效包也消耗一次读取预算，原生内存在同一帧释放。
                if (message.m_nChannel != channel || message.m_cbSize < 1 || message.m_cbSize > limit
                    || ((message.m_nFlags & Constants.k_nSteamNetworkingSend_Reliable) != 0) == realtime
                    || !accept(sender)) return true;
                data = new byte[message.m_cbSize];
                Marshal.Copy(message.m_pData, data, 0, data.Length);
                return true;
            }
            finally { SteamNetworkingMessage_t.Release(buffer[0]); }
        }

        public static void Close(CSteamID user, int reliable, int realtime)
        {
            var identity = new SteamNetworkingIdentity();
            identity.SetSteamID(user);
            SteamNetworkingMessages.CloseChannelWithUser(ref identity, reliable);
            SteamNetworkingMessages.CloseChannelWithUser(ref identity, realtime);
        }
    }
}
