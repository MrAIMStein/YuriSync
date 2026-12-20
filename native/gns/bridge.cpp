// 只通过固定宽度的 C 接口传递消息。GNS 对象及回调均由本模块持有，避免与 Steam SDK 混用。
#include <steam/steamnetworkingsockets.h>
#include <steam/isteamnetworkingutils.h>
#ifdef _WIN32
#include <windows.h>
#include <bcrypt.h>
#define API extern "C" __declspec(dllexport) int __cdecl
#else
#include <openssl/crypto.h>
#include <openssl/evp.h>
#define API extern "C" __attribute__((visibility("default"))) int
#endif
#include <cstdint>
#include <cstring>
#include <deque>
#include <unordered_set>

namespace {
    constexpr int maxSize = 256 * 1024 + 128;
    bool loopback = true;
#ifdef _WIN32
    BCRYPT_ALG_HANDLE aes = nullptr;
#endif
    constexpr int maxConnections = 256;
    enum Kind { Empty, Connected, Disconnected, Reliable, Unreliable };
    struct Event { HSteamNetConnection connection; Kind kind; };
    std::deque<Event> events;
    std::unordered_set<HSteamNetConnection> peers;
    ISteamNetworkingSockets* api = nullptr;
    HSteamListenSocket listener = 0;
    HSteamNetPollGroup group = 0;
    bool overflow = false;

    void notify(HSteamNetConnection connection, Kind kind) {
        if (events.size() >= maxConnections * 2) overflow = true;
        else events.push_back({connection, kind});
    }

    void onStatus(SteamNetConnectionStatusChangedCallback_t* update) {
        const auto connection = update->m_hConn;
        const auto& info = update->m_info;
        switch (info.m_eState) {
        case k_ESteamNetworkingConnectionState_Connecting:
            if (!listener || info.m_hListenSocket != listener) return;
            if ((loopback && (info.m_addrRemote.GetIPv4() >> 24) != 127) || peers.size() >= maxConnections ||
                api->AcceptConnection(connection) != k_EResultOK ||
                !api->SetConnectionPollGroup(connection, group)) {
                api->CloseConnection(connection, 0, nullptr, false);
                return;
            }
            peers.insert(connection);
            break;
        case k_ESteamNetworkingConnectionState_Connected:
            if (peers.count(connection)) notify(connection, Connected);
            break;
        case k_ESteamNetworkingConnectionState_ClosedByPeer:
        case k_ESteamNetworkingConnectionState_ProblemDetectedLocally:
            if (peers.erase(connection)) {
                api->CloseConnection(connection, 0, nullptr, false);
                notify(connection, Disconnected);
            }
            break;
        default: break;
        }
    }

    void shutdownHost() {
        if (!api) return;
        for (auto peer : peers) api->CloseConnection(peer, 0, nullptr, false);
        if (listener) api->CloseListenSocket(listener);
        if (group) api->DestroyPollGroup(group);
#ifdef _WIN32
        if (aes) BCryptCloseAlgorithmProvider(aes, 0);
        aes = nullptr;
#endif
        GameNetworkingSockets_Kill();
        api = nullptr;
        group = listener = 0;
        events.clear();
        peers.clear();
        overflow = false;
    }
}

// 一个进程一个端点，可承载多房间。必须绑定明确的 IPv4 地址，旧的回环桥不能误载新版参数。
API ys_gns_open_v2(int server, uint32_t address, int port, uint32_t* connection) {
    if (api || !connection || port < 1 || port > 65535 || !(address >> 24) || (address >> 24) >= 224) return -1;
    loopback = (address >> 24) == 127;
    SteamNetworkingErrMsg error{};
    if (!GameNetworkingSockets_Init(nullptr, error)) return -2;
    api = SteamNetworkingSockets();
    group = api->CreatePollGroup();
    if (
#ifdef _WIN32
        BCryptOpenAlgorithmProvider(&aes, BCRYPT_AES_ALGORITHM, nullptr, 0) < 0 ||
        BCryptSetProperty(aes, BCRYPT_CHAINING_MODE, (PUCHAR)BCRYPT_CHAIN_MODE_GCM, sizeof(BCRYPT_CHAIN_MODE_GCM), 0) < 0 ||
#endif
        !group || !SteamNetworkingUtils()->SetGlobalCallback_SteamNetConnectionStatusChanged(onStatus)) {
        shutdownHost();
        return -3;
    }
    SteamNetworkingIPAddr endpoint{};
    endpoint.SetIPv4(address, static_cast<uint16_t>(port));
    *connection = 0;
    if (server) {
        listener = api->CreateListenSocketIP(endpoint, 0, nullptr);
        if (listener) return 1;
    } else {
        const auto peer = api->ConnectByIPAddress(endpoint, 0, nullptr);
        if (peer && api->SetConnectionPollGroup(peer, group)) {
            *connection = peer;
            peers.insert(peer);
            return 1;
        }
    }
    shutdownHost();
    return -4;
}

API ys_gns_send(uint32_t connection, const uint8_t* data, int length, int reliable) {
    if (!api || !peers.count(connection) || !data || length <= 0 || length > maxSize) return -1;
    const int flags = (reliable ? k_nSteamNetworkingSend_Reliable : k_nSteamNetworkingSend_Unreliable)
        | k_nSteamNetworkingSend_NoNagle;
    return static_cast<int>(api->SendMessageToConnection(connection, data, length, flags, nullptr));
}

API ys_gns_poll(uint32_t* connection, uint8_t* data, int capacity, int* size) {
    if (!api || !connection || !data || !size) return -1;
    *size = 0;
    *connection = 0;
    api->RunCallbacks();
    if (overflow) return -2;
    if (!events.empty()) {
        const auto event = events.front();
        events.pop_front();
        *connection = event.connection;
        return event.kind;
    }
    SteamNetworkingMessage_t* packet = nullptr;
    const int count = api->ReceiveMessagesOnPollGroup(group, &packet, 1);
    if (count <= 0) return count;
    *connection = packet->m_conn;
    *size = packet->m_cbSize;
    const int kind = packet->m_nFlags & k_nSteamNetworkingSend_Reliable ? Reliable : Unreliable;
    const bool valid = *size > 0 && *size <= capacity && *size <= maxSize;
    if (valid) std::memcpy(data, packet->m_pData, *size);
    packet->Release();
    if (!valid) {
        if (peers.erase(*connection)) api->CloseConnection(*connection, 0, nullptr, false);
        return Disconnected;
    }
    return kind;
}

// 密钥、随机数和标记长度固定。仅在系统验证通过后才把解密结果交给上层。
API ys_gns_protect(int encrypt, uint8_t* secret, uint8_t* nonce, uint8_t* aad, int aadSize,
                   uint8_t* input, int size, uint8_t* output, uint8_t* tag) {
    if (!api || !secret || !nonce || !aad || !input || !output || !tag ||
        aadSize != 41 || size < 1 || size > 256 * 1024) return 0;
#ifdef _WIN32
    BCRYPT_KEY_HANDLE key = nullptr;
    if (BCryptGenerateSymmetricKey(aes, &key, nullptr, 0, secret, 32, 0) < 0) return 0;
    BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO info;
    BCRYPT_INIT_AUTH_MODE_INFO(info);
    info.pbNonce = nonce;
    info.cbNonce = 12;
    info.pbAuthData = aad;
    info.cbAuthData = aadSize;
    info.pbTag = tag;
    info.cbTag = 16;
    ULONG length = 0;
    const auto status = encrypt
        ? BCryptEncrypt(key, input, size, &info, nullptr, 0, output, size, &length, 0)
        : BCryptDecrypt(key, input, size, &info, nullptr, 0, output, size, &length, 0);
    BCryptDestroyKey(key);
    if (status >= 0 && length == static_cast<ULONG>(size)) return 1;
    SecureZeroMemory(output, size);
#else
    // 保持与 Windows BCrypt 相同的 AES-256-GCM 参数和帧格式。认证失败时清除临时明文。
    EVP_CIPHER_CTX* ctx = EVP_CIPHER_CTX_new();
    if (!ctx) return 0;
    int length = 0, tail = 0;
    uint8_t finalBlock[EVP_MAX_BLOCK_LENGTH]{};
    const bool ok = EVP_CipherInit_ex(ctx, EVP_aes_256_gcm(), nullptr, secret, nonce, encrypt ? 1 : 0) == 1 &&
        EVP_CipherUpdate(ctx, nullptr, &length, aad, aadSize) == 1 &&
        EVP_CipherUpdate(ctx, output, &length, input, size) == 1 && length == size &&
        (encrypt || EVP_CIPHER_CTX_ctrl(ctx, EVP_CTRL_GCM_SET_TAG, 16, tag) == 1) &&
        EVP_CipherFinal_ex(ctx, finalBlock, &tail) == 1 && tail == 0 &&
        (!encrypt || EVP_CIPHER_CTX_ctrl(ctx, EVP_CTRL_GCM_GET_TAG, 16, tag) == 1);
    EVP_CIPHER_CTX_free(ctx);
    if (ok) return 1;
    OPENSSL_cleanse(output, size);
#endif
    return 0;
}

API ys_gns_close(uint32_t connection) {
    if (api && peers.erase(connection)) api->CloseConnection(connection, 0, nullptr, false);
    return 1;
}

API ys_gns_stop() {
    shutdownHost();
    return 1;
}
