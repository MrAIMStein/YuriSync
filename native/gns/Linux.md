# GNS 原生桥的 Linux x64 构建

Windows 和 Linux 都使用 GameNetworkingSockets 1.6.1、protobuf 21.12 和相同的六个 C 导出函数。Windows 使用 BCrypt，Linux 使用系统 OpenSSL 3。消息头、序号、方向、随机数和认证标记的格式保持一致。Linux 发布物静态链接 GNS、protobuf，动态加载宿主的 libcrypto.so.3、glibc 和 libstdc++。产物不含 Ubuntu 软件包或编译工具。

## Linux 本机构建

需要 Python 3.10 或更新版本、CMake 3.20 或更新版本、Ninja、C/C++ 编译器、binutils、OpenSSL 3 开发文件、curl 和 tar。在仓库外准备独立的输出目录。首次构建需要访问固定版本源码，此后可以指定 `--offline`。

```bash
python3 native/gns/build_linux.py --output "$out/native"
dotnet publish tests/GnsCheck/GnsCheck.csproj -c Release -r linux-x64 --self-contained true --artifacts-path "$out/obj" -o "$out/check"
cp "$out/native/libYuriSyncGns.so" "$out/check/"
"$out/check/GnsCheck"
```

## Windows 交叉编译

使用 VS 2022 x64 C++ 工具、PowerShell 7、CMake、Ninja、Python 3.10 或更新版本、Windows tar 和可生成 x86_64-linux-gnu 目标的 LLVM。将 CMake、Ninja 放入 PATH，设置 `$llvm` 为含 clang、clang++、ld.lld 和 llvm-* 的 bin 目录。只需 Windows 编译器，无需注册 Linux 子系统。

```powershell
python -m pip install --target "$out/python" zstandard==0.23.0
$env:PYTHONPATH = "$out/python"
./native/gns/Build-Windows.ps1 -OutputRoot "$out/win"
python native/gns/build_linux.py --output "$out/linux" --cache "$out/win/src" --llvm "$llvm" --protoc "$out/win/pb/bin/protoc.exe"
```

[固定的 Ubuntu 22.04 amd64 开发包清单](jammy-amd64.json)来自 [Ubuntu Jammy 主仓库索引](https://archive.ubuntu.com/ubuntu/dists/jammy/main/binary-amd64/)。工具核对下载文件的 SHA-256，只提取目标平台头文件和链接文件。编译使用宿主 protoc，链接目标平台 protobuf。不要在不同工具链之间复用同一个 CMake 构建目录。更新上游版本时同步检查 Windows 和 Linux 的源码哈希、protoc 版本及双进程用例。

## 验收范围

`GnsCheck` 可通过 dotnet 或自包含程序启动，父子进程测试入场、消息校验、96 KiB 快照、实时移动、静默超时和重连去重。`--frame-client` 与 `--frame-server` 只通过标准输入输出交换固定测试帧，验证两套系统密码库双向互通。它们不验证公网 UDP 可达性。`--join-probe` 只使用回环端口和临时测试席位，收到首个玩家视图才算通过。

构建参数参考 [GNS 1.6.1 构建说明](https://github.com/ValveSoftware/GameNetworkingSockets/blob/v1.6.1/BUILDING.md)。Linux 消息处理使用 [OpenSSL EVP 接口](https://docs.openssl.org/3.0/man3/EVP_EncryptInit/)。
