# YuriSync

YuriSync 是一个 C# 多人游戏同步框架。每个房间持有独立规则实例，玩家提交操作，服务端按席位生成各自的完整快照。当前版本为本地私有预览，尚未选择开源许可。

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
| [YuriSync.Client](src/YuriSync.Client) | .NET Standard 2.1 | 跨引擎客户端、收包、重连、回执和补发 |
| [Unity 接入示例](Unity/UnityRoomSession.cs) | Unity 2022.3、Newtonsoft.Json | 主线程派发快照、管理断线状态和销毁时释放 |
| [自动测试](tests/YuriSync.Tests) | .NET 10 | 重试、隔离、隐蔽操作、接管、错误帧及截止时间 |

## 两人房主模式

两端各自创建 `PairSession<TAction, TView>`，传入同一版本的编解码器、平台通道及规则工厂。每帧调用 `Update()`，以 `Received` 获取本席视图。只有房主调用规则工厂。每人同时只保留一条待确认操作，房主同样调用 `Submit`。离房时双方释放自己的会话。

通道实现 `IPairLink`，在固定房主和唯一客人身份核实后设置 `Ready`。双方的 `RoomId` 应一致且每桌唯一。接收时必须校验实际发送者。房号用于区分消息，不能用它证明对端身份。断开、房主变化或异常应使会话失效。两人房主模式不提供主机迁移或公正仲裁，可信比赛应交由独立服务运行。

## 多人房主模式

在可靠、有序且能验证发送者的传输上实现 `IHostedLink`。开桌前确定所有成员和固定席位，房主为 0，其他玩家只与房主通信。传输层负责识别真实发件人、检测离开、关闭指定通道。不可从操作载荷读取发送者席位。传输只在名单完整后报告 `Ready`。多人模式复用 `IPairCodec` 的序列化接口。

每端各建一个 `HostedSession<TAction, TView>`，主线程调用 `Update`，按 `Received` 更新本席界面。房主也经由 `Submit` 进入同一个房间。已有操作等待回执时禁止再次提交。房主只把经过 `View(seat)` 过滤的消息发往该席。连接断开后房主通知规则并继续计时，断线席位不重新分配。房主离开结束本桌。需要中途恢复原席位或公正裁决时使用独立比赛服。

例如多人同时确认选择时，使用同一个阶段号校验请求。公开进度变化可以递增 `Version`，但不应让同阶段其他席位的合法请求过期。每席的操作序号由框架独立维护，玩法自行验证该席是否已确认。

## 接入一种玩法

1. 定义不可变、按内容比较的操作类型和一个只包含该玩家可见数据的视图类型。建议使用值类型或不可变 record。避免在操作中使用按引用比较的数组。
2. 实现 [IWorld](src/YuriSync.Core/Protocol.cs)。在 `Advance` 中处理超时，在 `Apply` 中验证行动人、阶段和参数。拒绝某项操作前不要修改游戏状态。
3. 在需要公开刷新时改变 `Version`。私下提交的选择可保持版本不变，只给本人回执。游戏规则应自行判断并发选择是否适用同一版本。
4. 为每局创建一份规则对象、唯一的 `RoomKey` 和有序席位表。客户端不能指定自己的席位号，服务器根据已核验的入场身份决定席位。
5. 通过 `LocalServer.Add` 注册房间。结束后由宿主保存结果并调用 `Remove`，同一场重开必须递增重开编号。

## 传输与部署范围

本机协议见[协议说明](docs/protocol.md)。示例凭证仅用于本机测试。TCP 实现绑定 IPv4 回环地址，未实现加密传输、生产身份签发、跨进程恢复或公网接入。规则和回执只驻留内存，进程退出会失去同一进程中的全部对局。

现阶段支持动作驱动的完整快照。实时运动同步和其他网络通道尚未交付。

## Unity 客户端

项目可以直接使用 `src/YuriSync.Client/RoomClient.cs` 与 `Unity/UnityRoomSession.cs`，后者需要 Unity 的 Newtonsoft.Json 包。也可以仅引用前者编译出的 DLL，再添加后者的源码。不要同时引入同一类型的源码和 DLL。独立 .NET 解决方案只编译跨引擎客户端，Unity 适配在游戏工程中编译。

1. 由房间服务逐席分发端口、比赛定位信息和本人凭证。当前仅连接本机 IPv4 回环端口，测试机可经受控隧道接入。客户端无需拿到全员名单。
2. 在主线程创建 `YuriSync.Unity.UnityRoomSession<TView>`，订阅 `Received` 与 `Lost`。在 MonoBehaviour 的 `Update` 调用会话的 `Update()`，在 `OnDestroy` 调用 `Dispose()`。网络线程不执行游戏代码。
3. 将每个快照作为整体使用，按服务器时间驱动表现。操作上送前检查连接、未确认操作和当前局面。调用 `Submit` 返回真，仅代表已接受发送，最终采纳以回执为准。
4. 掉线期间暂停本地输入。原会话保留未确认操作的序号和完整字节。新连接收到入场快照后，按服务器进度补发或领取重复回执。跨席、进度倒退、非法帧等错误应停止当前会话并提示用户。进程退出后未确认操作不会持久化。

客户端示例只处理一名玩家的一个房间。请将身份授权、设备管理、重试频率限制和封禁策略留给外层业务。
