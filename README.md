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
| [YuriSync.Tcp](src/YuriSync.Tcp) | .NET 10 | 回环连接、长度前缀、序列化、定时推进和本地客户端 |
| [自动测试](tests/YuriSync.Tests) | .NET 10 | 重试、隔离、隐蔽操作、接管、错误帧及截止时间 |

## 接入一种玩法

1. 定义不可变、按内容比较的操作类型和一个只包含该玩家可见数据的视图类型。建议使用值类型或不可变 record。避免在操作中使用按引用比较的数组。
2. 实现 [IWorld](src/YuriSync.Core/Protocol.cs)。在 `Advance` 中处理超时，在 `Apply` 中验证行动人、阶段和参数。拒绝某项操作前不要修改游戏状态。
3. 在需要公开刷新时改变 `Version`。私下提交的选择可保持版本不变，只给本人回执。游戏规则应自行判断并发选择是否适用同一版本。
4. 为每局创建一份规则对象、唯一的 `RoomKey` 和有序席位表。客户端不能指定自己的席位号，服务器根据已核验的入场身份决定席位。
5. 通过 `LocalServer.Add` 注册房间。结束后由宿主保存结果并调用 `Remove`，同一场重开必须递增重开编号。

## 传输与部署范围

本机协议见[协议说明](docs/protocol.md)。示例凭证仅用于本机测试。TCP 实现绑定 IPv4 回环地址，未实现加密传输、生产身份签发、跨进程恢复或公网接入。规则和回执只驻留内存，进程退出会失去同一进程中的全部对局。

现阶段支持动作驱动的完整快照。实时运动同步、游戏引擎专用适配和其他网络通道尚未交付。
