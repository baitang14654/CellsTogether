# 共生 · Cells Together

《死亡细胞》2–4 人合作模组，支持 Steam 好友房和局域网。当前测试版为 **Alpha 6.6.0 HybridHero 2**。

[下载完整版](https://github.com/baitang14654/CellsTogether/releases/download/v1.0.31-alpha6.6.0-hybridhero.2/CellsTogether-Alpha6.6.0-HybridHero2-Full.zip) · [下载简易版](https://github.com/baitang14654/CellsTogether/releases/download/v1.0.31-alpha6.6.0-hybridhero.2/CellsTogether-Alpha6.6.0-HybridHero2-Lite.zip) · [校验值](https://github.com/baitang14654/CellsTogether/releases/download/v1.0.31-alpha6.6.0-hybridhero.2/SHA256.txt) · [Steam 创意工坊](https://steamcommunity.com/sharedfiles/filedetails/?id=3860823531)

首次安装推荐 **Full**，已包含 DCCM 35.14.2。**Lite** 会复用已有的同版 DCCM，缺少时自动下载并校验。两包可互联。请下载带 Full 或 Lite 的 ZIP，原始发布标签早于源码公开，开发者请下载下方的完整源码包。

## 安装与启动

每位玩家需要 Windows x64、Steam 版《死亡细胞》v35、[.NET 10 x64 运行时](https://dotnet.microsoft.com/download/dotnet/10.0/runtime) 和巨人崛起、坏种、致命坠落、王后与海、重返恶魔城。

1. 关闭游戏。在 Steam 库右键《死亡细胞》，选择管理 → 浏览本地文件。
2. 把 ZIP 内的整个 Players 文件夹解压到游戏目录，与 deadcells.exe 同级。
3. 双击 Players/Install.cmd，看到 Installed 后保持 Steam 在线。
4. 双击游戏根目录的 **Start Together.cmd**。进入多人游戏，由房主创建房间，队友通过邀请、房间码或局域网地址加入。

所有人须使用 1.0.31-alpha6.6.0-hybridhero.2，不能与普通 Alpha 6.6.0 混用。请避免工坊和独立包重复加载。卸载时关闭游戏，将 coremod/mods/CellsTogether 移出 mods。

## 本版变化

调整黑色大桥常规看守者在客机上的红圈、地火和跳扑表现，改进部分普通怪物对队友的视野和追击判断。

本仓库提供 HybridHero 2 源码和玩家安装包。共生基于 Alexey 等贡献者的 [DeadCellsMultiplayerMod](https://github.com/vaiserYT/DeadCellsMultiplayerMod) 开发，安装包内附原项目 MIT 许可证及署名。加载器使用 [DCCM 35.14.2](https://github.com/dead-cells-core-modding/core/releases/tag/v35.14.2)。

## 开发与测试

[完整源码 ZIP](https://github.com/baitang14654/CellsTogether/releases/download/v1.0.31-alpha6.6.0-hybridhero.2/CellsTogether-Alpha6.6.0-HybridHero2-Source.zip) · [主项目](src/DeadCellsMultiplayerMod.csproj) · [协议与回归测试](src/ProtocolReplay.Tests) · [本版实现说明](src/docs/HybridHero.md)

这是 HybridHero 2 的工作区快照，包含主项目、语言资源、测试、15 个可选 QA 探针和工具。src 下的旧 README 为上游资料，当前版本以主项目中的版本配置为准。

### 在 Windows x64 上构建

1. 安装 .NET 10 SDK，准备带 MDK 的 DCCM 35.14.2，在自己的游戏目录运行一次 DCCM 以生成 coremod/cache/GameProxy.dll。玩家安装包中的 no-mdk 版本不含开发工具。
2. 将本仓库放在游戏根目录的直接子目录，例如 Dead Cells/HybridHero。确认 coremod 与 HybridHero 同级，coremod/core/mdk/tools 下有 DCCMTool.dll 和 Steamworks.NET.dll。
3. 从仓库根目录运行以下 PowerShell 命令。首次还原需要能访问 NuGet 包源。

```powershell
$env:DCCM_ROOT = (Resolve-Path ../coremod).Path + '\'
$env:DCCM_MDK_ROOT = (Resolve-Path ../coremod/core/mdk).Path
$env:DOTNET_ROOT = Split-Path (Get-Command dotnet.exe).Source
dotnet build src/DeadCellsMultiplayerMod.csproj -c Release -p:AutoInstallMod=false
dotnet test src/ProtocolReplay.Tests/ProtocolReplay.Tests.csproj -c Release -p:AutoInstallMod=false
```

输出目录为 src/bin/Release/net10.0/win-x64/output/CellsTogether。常规构建关闭探针。开发时可加 -p:TogetherProbe=yes 启用探针，联机分发前请重新构建常规版本。

维护者的离线构建入口为 python src/Tools/build_hybrid.py --probe，需要同级 Together 目录下预备 sdk、dccm14 和 packages。BridgeLab.ps1 另需本地双开实验环境。源码包不含游戏、第三方 SDK、缓存、存档和测试现场数据。
