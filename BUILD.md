# 构建共生 1.0.36

想和朋友联机，直接使用[发布页](https://github.com/baitang14654/CellsTogether/releases/tag/v1.0.36)的完整版即可。下面是从源码生成模组的步骤。

在 Windows x64 上安装 [.NET 11 SDK](https://dotnet.microsoft.com/zh-cn/download/dotnet/11.0)。本版使用 11.0.101，运行时为 11.0.1。准备自己拥有的 Steam 版《死亡细胞》v35，以及 [DCCM 35.17.4 的 win-x64.zip](https://github.com/dead-cells-core-modding/core/releases/tag/v35.17.4)。请使用含 MDK 的版本。用这份 DCCM 在游戏目录运行一次，生成 `coremod\cache\GameProxy.dll` 后退出。

将源码文件夹放在 `coremod` 旁，在源码根目录的 PowerShell 中执行以下命令。MDK 可能沿用旧包版本号，因此这里使用独立的包缓存。

```powershell
$env:DOTNET_ROOT = Split-Path (Get-Command dotnet.exe).Source
$env:DCCM_ROOT = (Resolve-Path ..\coremod).Path + '\'
$env:DCCM_MDK_ROOT = Join-Path $env:DCCM_ROOT 'core\mdk'
$env:NUGET_PACKAGES = Join-Path $PWD 'build\packages-35.17.4'
$proxy = (Resolve-Path ..\coremod\cache\GameProxy.dll).Path
$project = 'src\DeadCellsMultiplayerMod.csproj'
dotnet restore $project --source "$env:DCCM_MDK_ROOT\packages" "-p:GameProxyPath=$proxy" -p:AutoInstallMod=false -p:NuGetAudit=false
if ($LASTEXITCODE -ne 0) { throw 'Restore failed' }
dotnet build $project -c Release --no-restore "-p:GameProxyPath=$proxy" -p:AutoInstallMod=false
```

输出位于 `src\bin\Release\net11.0\win-x64\output\CellsTogether`。构建不会自动安装到游戏目录。模组名称、版本与联机协议来自 [version.props](version.props)。完整版权及依赖说明见 [NOTICE.txt](NOTICE.txt) 和 [LICENSE](LICENSE)。
