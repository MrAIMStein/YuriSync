# YuriSync

YuriSync 是一个 C# 多人游戏同步框架。每个房间持有独立规则实例，玩家提交操作，服务端按席位生成各自的完整快照。当前版本为公开预览，采用 [MIT 许可证](LICENSE)。

## 如何使用

- 框架开发使用 main。共享 C# 源码直接放在 src 的 Core、Client 和 Gns 项目中。Unity 和 Steam 适配分别在 src/YuriSync.Unity 和 src/YuriSync.Steam。tests 存放测试与仅在测试条件下编译的辅助代码。build/upm 保存两个包的清单模板与原有 Unity 导入标识。
- Unity 从版本标签安装[基础包和 Steam 扩展](#unity-客户端)。upm 分支只存发布结果。
- .NET 从 [GitHub Releases](https://github.com/MrAIMStein/YuriSync/releases) 获取同版本的 NuGet 附件，放在任意本地包源即可还原。每个项目只需引用用到的模块，NuGet 会还原它们依赖的其余模块。GNS 原生桥由部署方按目标系统配套提供。
- [发布流程](docs/release.md)使用一个版本号、一个源码提交，同时打包两个 Unity 包和五个 NuGet 包。常规 .NET 编译和发布产物集中在 artifacts，不提交到源码分支。

## 运行示例

安装 .NET 10 SDK 后，从本仓库根目录执行以下命令。示例只用本机回环网络，构建时需要能还原 .NET 引用包，测试项目还需要 NUnit 及测试适配器。

```powershell
dotnet build YuriSync.slnx -c Release
dotnet test YuriSync.slnx -c Release --no-build
dotnet run --project samples/Counter -c Release --no-build
dotnet pack YuriSync.slnx -c Release --no-build -o artifacts/packages
```

[双人计数示例](samples/Counter/Program.cs) 启动一个服务端和两个客户端。A 加 3 分后，双方都看到总分为 3，A 看到个人贡献为 3，B 看到个人贡献为 0。A 用原编号重试，总分保持 3。

| 组件 | 目标环境 | 负责内容 |
| --- | --- | --- |
| [YuriSync.Core](src/YuriSync.Core) | .NET Standard 2.1 | 独立房间、席位、时钟、序号与定向快照 |
| [PairSession](src/YuriSync.Core/PairSession.cs) | .NET Standard 2.1 | 使用可靠有序的双端通道，由其中一端托管房间 |
| [HostedSession](src/YuriSync.Core/HostedSession.cs) | .NET Standard 2.1 | 多席房主管理、定向快照、逐席独立回执与离席处理 |
| [YuriSync.Tcp](src/YuriSync.Tcp) | .NET 10 | 回环连接、长度前缀、序列化、定时推进和本地客户端 |
| [YuriSync.Gns](src/YuriSync.Gns) | .NET Standard 2.1、Windows x64 和 Linux x64 | 可选 GNS 端点及客户端适配，需要独立原生库 |
| [YuriSync.Gns.Server](src/YuriSync.Gns.Server) | .NET 10、Windows x64 和 Linux x64 | 复用房间及席位逻辑，可靠消息与实时位置分别传输 |
| [YuriSync.Client](src/YuriSync.Client) | .NET Standard 2.1 | 跨引擎客户端、收包、重连、回执和补发 |
| [Unity 会话](src/YuriSync.Unity/Session/UnityRoomSession.cs) | Unity 2022.3、Newtonsoft.Json | 主线程派发快照、管理断线状态和销毁时释放 |
| [自动测试](tests/YuriSync.Tests) | .NET 10 | 重试、隔离、隐蔽操作、接管、错误帧及截止时间 |

## 两人房主模式

两端各自创建 `PairSession<TAction, TView>`，传入同一版本的编解码器、平台通道及规则工厂。每帧调用 `Update()`，以 `Received` 获取本席视图。只有房主调用规则工厂。每人同时只保留一条待确认操作，房主同样调用 `Submit`。离房时双方释放自己的会话。

通道实现 `IPairLink`，在固定房主和唯一客人身份核实后设置 `Ready`。双方的 `RoomId` 应一致且每桌唯一。接收时必须校验实际发送者。房号用于区分消息，不能用它证明对端身份。断开、房主变化或异常应使会话失效。两人房主模式不提供主机迁移或公正仲裁，可信比赛应交由独立服务运行。

## 多人房主模式

在可靠、有序且能验证发送者的传输上实现 `IHostedLink`。开桌前确定所有成员和固定席位，房主为 0，其他玩家只与房主通信。传输层负责识别真实发件人、检测离开、关闭指定通道。不可从操作载荷读取发送者席位。传输只在名单完整后报告 `Ready`。多人模式复用 `IPairCodec` 的序列化接口。

每端各建一个 `HostedSession<TAction, TView>`，主线程调用 `Update`，按 `Received` 更新本席界面。房主也经由 `Submit` 进入同一个房间。已有操作等待回执时禁止再次提交。房主只把经过 `View(seat)` 过滤的消息发往该席。连接断开后房主通知规则并继续计时，断线席位不重新分配。房主离开结束本桌。需要中途恢复原席位或公正裁决时使用独立比赛服。

例如多人同时确认选择时，使用同一个阶段号校验请求。公开进度变化可以递增 `Version`，但不应让同阶段其他席位的合法请求过期。每席的操作序号由框架独立维护，玩法自行验证该席是否已确认。

## 运行 GNS 双进程验证

Linux x64 原生桥支持[在 Linux 构建或从 Windows 交叉编译](native/gns/Linux.md)。两个平台使用同一个 C 接口和消息协议。

在 Windows x64 上使用带 C++ 桌面工具和 CMake 的 Visual Studio 2022、PowerShell 7 和 .NET 10。原生库独立构建，普通测试和 TCP 路径不加载它。在仓库根目录提供外部工作目录 `$out` 后运行以下命令。

```powershell
./native/gns/Build-Windows.ps1 -OutputRoot $out
dotnet build tests/GnsCheck -c Release --artifacts-path "$out/check"
$test = "$out/check/bin/GnsCheck/release"
Copy-Item -LiteralPath "$out/gns-build/YuriSyncGns.dll" -Destination $test -Force
dotnet "$test/GnsCheck.dll"
```

脚本固定 Valve GameNetworkingSockets 1.6.1 与 Protobuf 21.12 源码包并核对 SHA-256。测试会拉起第二个 .NET 进程，检查席位认证、可靠重试、实时移动、乱序、静默超时和同席恢复。测试消息和局面不包含具体游戏内容。详见[协议约定](docs/protocol.md)。

## 接入一种玩法

1. 定义不可变、按内容比较的操作类型和一个只包含该玩家可见数据的视图类型。建议使用值类型或不可变 record。避免在操作中使用按引用比较的数组。
2. 实现 [IWorld](src/YuriSync.Core/Protocol.cs)。在 `Advance` 中处理超时，在 `Apply` 中验证行动人、阶段和参数。拒绝某项操作前不要修改游戏状态。
3. 在需要公开刷新时改变 `Version`。私下提交的选择可保持版本不变，只给本人回执。游戏规则应自行判断并发选择是否适用同一版本。
4. 为每局创建一份规则对象、唯一的 `RoomKey` 和有序席位表。客户端不能指定自己的席位号，服务器根据已核验的入场身份决定席位。
5. 通过 `LocalServer.Add` 注册房间。结束后由宿主保存结果并调用 `Remove`，同一场重开必须递增重开编号。

## 传输与部署范围

本机协议见[协议说明](docs/protocol.md)。示例凭证仅用于本机测试。TCP 实现绑定 IPv4 回环地址，未实现加密传输、生产身份签发、跨进程恢复或公网接入。规则和回执只驻留内存，进程退出会失去同一进程中的全部对局。

同一套规则可以使用房主托管或独立服务端。普通房在冻结的身份表上实现 `IHostedLink` 或 `IRealtimeHostedLink`。独立服务端采用 `LocalServer` 或 `GnsServer`。可靠操作按席位编号，移动帧按物理步丢弃过期数据。两种模式分别决定离席、重连和结算权限。

## Unity 客户端

在 Unity Package Manager 通过 Add package from git URL 安装基础包，需要 Steam 大厅时再装第二个。以下使用 v0.1.0，升级时两个地址使用同一个已发布标签。Steam 扩展要求工程已安装 Steamworks.NET。请一并提交 manifest.json 和 packages-lock.json。

    https://github.com/MrAIMStein/YuriSync.git?path=/com.yurisync.unity#v0.1.0
    https://github.com/MrAIMStein/YuriSync.git?path=/com.yurisync.steam#v0.1.0

联调时可使用 build/release.py 生成的预览目录中的 package.json。请勿直接安装 build/upm 下的模板。打包时从 src 收集同一份共享源码，.NET 项目无需依赖 Unity。

Windows x64 客户端由基础包携带原生库。构建时 Unity 自动导入插件，包的构建回调检查 DLL 并复制随附的两份第三方许可证。升级 Windows 原生库时，使用 native/gns/Build-Windows.ps1 构建，将 DLL 和两份许可证一同更新至 native/gns/win-x64，保留现有元数据。

在编辑器或明确启用 YURISYNC_TESTING 的联测构建中，可以调用 YuriTableTransport.OpenLoopback(host, portFile, seats) 在本机进程间测试多人会话。由房主创建独占的端口文件，来宾读取同一路径。测试结束后由启动器清理端口文件。普通玩家构建不编译这个入口。

- `com.yurisync.unity` 提供 Unity 主线程会话、房间和场景对象同步，依赖 Newtonsoft.Json 3.2.1。程序集分别为 YuriSync.Unity 和 YuriSync.Objects。
- `com.yurisync.steam` 提供 Steam 大厅和消息传输，依赖基础包和项目已安装的 Steamworks.NET 程序集 com.rlabrecque.steamworks.net。应用负责初始化 Steam 和派发回调。平台账号、房间密码和游戏准入策略由应用持有。
- .NET 10 服务使用 `dotnet pack YuriSync.slnx -c Release -o artifacts/packages` 生成的 NuGet 包。将该目录登记为本地源，按版本引用 YuriSync.Gns.Server 或 YuriSync.Tcp。无需 Unity 或 Steam。

1. 由房间服务逐席分发端口、比赛定位信息和本人凭证。TCP 限本机回环。其他平台使用 GNS 时另行安装匹配平台的原生库。桌面端已编译托管桥，其他支持的平台可定义 `YURISYNC_GNS`，分配单设置 `Transport = "gns"` 和明确的 IPv4 地址。客户端无需拿到全员名单。
2. 在主线程创建 `YuriSync.Unity.GameSession<TAction,TView>`。普通房传入链路、编解码器和规则工厂，独立服通过 `RoomEntry.Open<TAction,TView>()` 创建。订阅 `Received`、`Moved`，独立服的断线状态通过 `Lost` 通知。在 MonoBehaviour 的 `Update` 调用会话的 `Update()`，在 `OnDestroy` 调用 `Dispose()`。网络线程不执行游戏代码。
3. 将每个快照作为整体使用，按服务器时间驱动表现。操作上送前检查连接、未确认操作和当前局面。调用 `Submit` 返回真，仅代表已接受发送，最终采纳以回执为准。
4. 掉线期间暂停本地输入。原会话保留未确认操作的序号和完整字节。新连接收到入场快照后，按服务器进度补发或领取重复回执。跨席、进度倒退、非法帧等错误应停止当前会话并提示用户。进程退出后未确认操作不会持久化。

客户端示例只处理一名玩家的一个房间。请将身份授权、设备管理、重试频率限制和封禁策略留给外层业务。

## 可选的移动同步

连续移动采用独立的输入序号和位置确认。实现 `IMotionWorld` 的房间按固定时间步消费 `MotionInbox` 中的输入，自选物理引擎并逐席生成位置。客户端用 `Move` 提交方向、朝向和跳跃，在 `Moved` 回调中按服务器位置校正。使用 `MotionPredictor` 重放本机尚未确认的输入，使用 `MotionTrack` 对其他可见角色的位置插值。

房主和独立服共用 `Move` 与 `Moved`。连续方向和位置可以丢弃，跳跃走可靠通道。更多说明见[传输协议](docs/protocol.md)。

## 许可证

YuriSync 的原创代码采用 [MIT 许可证](LICENSE)。可以在商业游戏和闭源项目中使用、修改及分发。分发本软件的副本或实质性部分时，请保留版权声明和许可声明。

GameNetworkingSockets、Protobuf、OpenSSL 等第三方依赖各自适用原许可证。分发包含这些依赖的原生库时，请一并遵守相应的许可条款。


## 场景对象与对局入口

1. 在游戏的 asmdef 引用 `YuriSync.Unity` 和 `YuriSync.Objects`。场景对象使用 `YuriIdentity` 和 `YuriBehaviour`。对象、字段、集合与动作路由都由 `YuriRoomRuntime` 处理。
2. 通过 `YuriRoomRuntime.Open(settings, createSession)` 传入场景设置与会话工厂。在帧开始调用 `Pump()`，在帧末调用 `Flush()`，离开时调用 `Stop()`。工厂创建 `ObjectSession` 并交给它一个 `IObjectLink`。Steam 大厅使用 `YuriSync.Steam.YuriSteamLobbyLink`，大厅创建、邀请和平台初始化由游戏持有。需要密码等策略时扩展准入回调，身份必须由已认证连接解析。
3. 房主运行 `RoomHostSession<TAction,TView>` 或直接托管 `Room<TAction,TView>`。普通房通过 `MatchSync<TAction,TView>.InRoom` 绑定对象、局号、身份解析器和规则回调。状态变化调用 `MatchRoomWire.Publish(owner)`，接收人只能看到自己的快照。独立比赛采用 `MatchSync<TAction,TView>.Bind` 绑定已有的 `GameSession`，连接生命周期由创建者持有。
4. 玩法统一订阅 `Received` 并调用 `Submit`、`Update` 和 `Dispose`。提交返回值表示请求已送出，最终裁决以对应回执为准。`MatchSync` 和 `MatchRoomWire` 位于 `YuriSync.Objects`，规则库只需要 `YuriSync.Core`。
