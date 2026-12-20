# 在独立产物目录编译依赖和桥接库。只需 VS 2022 的 x64 C++ 工具及 CMake，不改变系统 PATH。
[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputRoot, [switch]$Offline)
$ErrorActionPreference='Stop'
$stage=[IO.Path]::GetFullPath($OutputRoot)
$src=Join-Path $stage 'src'
$null=New-Item -ItemType Directory -Force -Path $src
function Get-YuriGnsSource([string]$Repository,[string]$Tag,[string]$Directory,[string]$Sha256){
    $file=Join-Path $src "$Directory.tar.gz"
    if(!(Test-Path -LiteralPath $file)){
        if($Offline){throw "离线模式缺少 $file"}
        curl.exe --retry 2 --max-time 180 --fail --location --silent --show-error "https://codeload.github.com/$Repository/tar.gz/refs/tags/$Tag" --output "$file.part"
        if($LASTEXITCODE -ne 0 -or (Get-FileHash -LiteralPath "$file.part").Hash -ne $Sha256){throw "来源或哈希异常 $Repository"}
        Move-Item -LiteralPath "$file.part" -Destination $file
    }
    if((Get-FileHash -LiteralPath $file).Hash -ne $Sha256){throw "源码包哈希不匹配 $file"}
    # 这两个目录只含 CI 与 vcpkg 打包脚本，Windows 解包时无需创建其中的符号链接。
    tar.exe -xzf $file -C $src --exclude "$Directory/.github" --exclude "$Directory/vcpkg_ports"
    if($LASTEXITCODE -ne 0){throw "解压失败 $file"}
}
Get-YuriGnsSource ValveSoftware/GameNetworkingSockets v1.6.1 GameNetworkingSockets-1.6.1 4091DDCB5285134D5D0E97385AE4792B828E5B103C8AE2C79652DC7D177366D9
Get-YuriGnsSource protocolbuffers/protobuf v21.12 protobuf-21.12 22FDAF641B31655D4B2297F9981FA5203B2866F8332D3C6333F6B0107BB320DE

$vs=& "${env:ProgramFiles(x86)}/Microsoft Visual Studio/Installer/vswhere.exe" -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
Import-Module "$vs/Common7/Tools/Microsoft.VisualStudio.DevShell.dll"
Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64' *> $null
$env:PATH="$vs/Common7/IDE/CommonExtensions/Microsoft/CMake/Ninja;$vs/Common7/IDE/CommonExtensions/Microsoft/CMake/CMake/bin;$env:PATH"
$env:VSLANG='1033'

$src="$stage/src"
$pb="$stage/pb-build"
$prefix="$stage/pb"
cmake -S "$src/protobuf-21.12" -B $pb -G Ninja -DCMAKE_BUILD_TYPE=Release "-DCMAKE_INSTALL_PREFIX=$prefix" -Dprotobuf_BUILD_TESTS=OFF -Dprotobuf_BUILD_SHARED_LIBS=OFF -Dprotobuf_WITH_ZLIB=OFF -Dprotobuf_MSVC_STATIC_RUNTIME=OFF *> "$stage/config-pb.log"
if($LASTEXITCODE -ne 0){Get-Content "$stage/config-pb.log" -Tail 15;throw 'protobuf 配置失败'}
cmake --build $pb --target install --parallel 10 *> "$stage/build-pb.log"
if($LASTEXITCODE -ne 0){Get-Content "$stage/build-pb.log" -Tail 12;throw 'protobuf 构建失败'}
& "$prefix/bin/protoc.exe" --version

$build="$stage/gns-build"
cmake -S "$PSScriptRoot" -B "$build" -G Ninja -DCMAKE_BUILD_TYPE=Release "-DGNS_SOURCE=$stage/src/GameNetworkingSockets-1.6.1" "-DCMAKE_PREFIX_PATH=$stage/pb" *> "$stage/gns-config.log"
if($LASTEXITCODE -ne 0){Get-Content "$stage/gns-config.log" -Tail 18;throw 'GNS 配置失败'}
cmake --build "$build" --target YuriSyncGns --parallel 9 *> "$stage/gns-build.log"
if($LASTEXITCODE -ne 0){Select-String "error [A-Z0-9]+:|FAILED:|Error |FAILED|fatal error" "$stage/gns-build.log"|Select-Object -First 5|ForEach-Object {$_.Line.Substring(0,[Math]::Min(220,$_.Line.Length))};Get-Content "$stage/gns-build.log" -Tail 3;throw 'GNS 构建失败'}

dumpbin /nologo /dependents "$build/YuriSyncGns.dll" |Set-Content "$stage/native-dependencies.txt"
if($LASTEXITCODE -ne 0){throw '无法检查原生库'}
Copy-Item -LiteralPath "$src/GameNetworkingSockets-1.6.1/LICENSE" -Destination "$build/GNS-LICENSE.txt" -Force
Copy-Item -LiteralPath "$src/protobuf-21.12/LICENSE" -Destination "$build/protobuf-LICENSE.txt" -Force
Get-FileHash -LiteralPath "$build/YuriSyncGns.dll"
