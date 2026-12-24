using System;
using UnityEngine;
using YuriSync.Core;

namespace YuriSync.Unity
{
    /// <summary>跨程序集只暴露通道和状态。平台初始化、回调及身份核对由相应适配器负责。</summary>
    public interface IUnityPairLink : IPairLink
    {
        string Hint { get; }
        string LobbyId { get; }
        void Invite();
    }

    public static class YuriPairTransport
    {
        public static Func<string, IUnityPairLink> OpenSteam { get; set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Reset() => OpenSteam = null;
    }
}
