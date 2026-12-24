using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using YuriSync.Core;

namespace YuriSync.Unity
{
    public interface IUnityTableLink : IHostedLink
    {
        bool IsHost { get; }
        string Hint { get; }
        string LobbyId { get; }
        void Invite();
    }

    public static class YuriTableTransport
    {
        public static Func<long> ReadSteamClock;
        public static Func<string, string, int, IUnityTableLink> OpenSteam;

#if UNITY_EDITOR || YURISYNC_TESTING
        /// <summary>在同一台机器的多个进程之间联测，端口文件由房主创建。</summary>
        public static IUnityTableLink OpenLoopback(bool host, string portFile, int seats) =>
            new Testing.YuriLocalTable(host, portFile, seats);
#endif
    }

    public sealed class YuriTableCodec : IPairCodec
    {
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly JsonSerializerSettings Settings = new()
        {
            TypeNameHandling = TypeNameHandling.None, MetadataPropertyHandling = MetadataPropertyHandling.Ignore,
            MissingMemberHandling = MissingMemberHandling.Error, MaxDepth = 32, CheckAdditionalContent = true
        };

        public byte[] Write<T>(T value) => Utf8.GetBytes(JsonConvert.SerializeObject(value, Settings));

        public T Read<T>(byte[] data)
        {
            try { return JsonConvert.DeserializeObject<T>(Utf8.GetString(data), Settings); }
            catch (JsonException e) { throw new InvalidDataException("普通桌消息格式错误。", e); }
        }
    }
}
