# 发布 YuriSync

## 开发与预览

使用 Python 3.10 及以上版本、.NET 10 SDK 和 Git。发布脚本从干净的 Git 提交解出源码，避免误带本机配置。唯一版本号是 `Directory.Build.props` 的 Version。源码分支只维护一份代码。两个 package.json 模板的版本、Steam 对基础包的版本依赖均由脚本填写。

在仓库根目录执行 `python build/release.py`，将得到 `artifacts/preview/v版本号/upm` 和 `nuget`。离线环境可追加 `--source 已备齐依赖的本地包源目录`。发布脚本会执行框架测试并检查包名、依赖、元数据和 GUID。Unity 专项编译、原生平台测试由接入工程分别进行。

| 源文件 | 发布位置 |
| --- | --- |
| src/YuriSync.Core、Client、Gns | 参与 .NET 编译，同时复制到基础包 Runtime/Session/Shared |
| src/YuriSync.Unity | 基础包的 Editor、Runtime/Objects 和 Runtime/Session |
| src/YuriSync.Steam | 扩展包的 Runtime/Steam |
| tests/Unity | 仅在编辑器或联测条件下编译，和对应程序集一起分发 |
| native/gns/win-x64 | 基础包 Runtime/Plugins/x86_64 下的原生库与两份许可 |
| build/upm | 按包内路径保存导入配置。新增资源时一并收录 Unity 生成的 .meta，移动已有文件时保持标识不变 |

## 发布操作

1. 同步 main 及已有的 upm 分支与标签。如果本地没有 upm 而远端已有，先执行 `git branch --track upm origin/upm`。确认本地 upm 与远端一致，避免丢失已有发布历史。
2. 在 main 更新版本号，完成审查并提交。运行 `python build/release.py --tag`。命令会在本地生成 upm 分支的新提交与同名版本标签，无需切换工作区。发布结果保存在 `artifacts/releases/v版本号`。禁止覆盖已发布的标签或同版附件。
3. 核对标签中 release.json 的 source、version 与五个包的 SHA-256。在目标 Unity 和 .NET 工程通过验证后再上传。下面的示例使用 PowerShell 7 和已登录的 GitHub CLI。脚本本身不上传任何文件。

```powershell
$tag = 'v' + ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup.Version
$path = "artifacts/releases/$tag"
$release = Get-Content "$path/upm/release.json" -Raw | ConvertFrom-Json -AsHashtable
if ((git rev-parse HEAD) -ne $release.source -or (git rev-parse upm) -ne (git rev-parse $tag)) { throw '版本已变化' }
$assets = foreach ($name in $release.packages.Keys) {
    $file = Get-Item -LiteralPath "$path/nuget/$name"
    if ((Get-FileHash $file.FullName).Hash -ne $release.packages[$name]) { throw $name }
    $file.FullName
}
git push --atomic origin main upm "refs/tags/$tag"
if ($LASTEXITCODE -ne 0) { throw '推送失败' }
gh release create $tag --verify-tag --title "YuriSync $tag" --notes "源码提交 $($release.source)" @assets
```

版本标签指向已生成的 UPM 文件树。要读该版本源码，按 release.json 的 source 字段查看 main 上的对应提交。NuGet 附件由同一次构建产生，使用已发布文件的散列校验，不能用重打的同版本归档替换。下载地址为 `https://github.com/MrAIMStein/YuriSync/releases/download/v版本号/文件名`。无需推送到公共 NuGet 源。
