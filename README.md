# 共生 · Cells Together

《死亡细胞》2–4 人合作模组，支持 Steam 好友房和局域网。当前测试版为 **Alpha 6.6.0 HybridHero 2**。

[下载完整版](https://github.com/baitang14654/CellsTogether/releases/download/v1.0.31-alpha6.6.0-hybridhero.2/CellsTogether-Alpha6.6.0-HybridHero2-Full.zip) · [下载简易版](https://github.com/baitang14654/CellsTogether/releases/download/v1.0.31-alpha6.6.0-hybridhero.2/CellsTogether-Alpha6.6.0-HybridHero2-Lite.zip) · [校验值](https://github.com/baitang14654/CellsTogether/releases/download/v1.0.31-alpha6.6.0-hybridhero.2/SHA256.txt) · [Steam 创意工坊](https://steamcommunity.com/sharedfiles/filedetails/?id=3860823531)

首次安装推荐 **Full**，已包含 DCCM 35.14.2。**Lite** 会复用已有的同版 DCCM，缺少时自动下载并校验。两包可互联。请下载带 Full 或 Lite 的 ZIP，GitHub 自动生成的 Source code 压缩包只有仓库文档。

## 安装与启动

每位玩家需要 Windows x64、Steam 版《死亡细胞》v35、[.NET 10 x64 运行时](https://dotnet.microsoft.com/download/dotnet/10.0/runtime) 和巨人崛起、坏种、致命坠落、王后与海、重返恶魔城。

1. 关闭游戏。在 Steam 库右键《死亡细胞》，选择管理 → 浏览本地文件。
2. 把 ZIP 内的整个 Players 文件夹解压到游戏目录，与 deadcells.exe 同级。
3. 双击 Players/Install.cmd，看到 Installed 后保持 Steam 在线。
4. 双击游戏根目录的 **Start Together.cmd**。进入多人游戏，由房主创建房间，队友通过邀请、房间码或局域网地址加入。

所有人须使用 1.0.31-alpha6.6.0-hybridhero.2，不能与普通 Alpha 6.6.0 混用。请避免工坊和独立包重复加载。卸载时关闭游戏，将 coremod/mods/CellsTogether 移出 mods。

## 本版变化

调整黑色大桥常规看守者在客机上的红圈、地火和跳扑表现，改进部分普通怪物对队友的视野和追击判断。

本仓库用于分发玩家安装包。共生基于 Alexey 等贡献者的 [DeadCellsMultiplayerMod](https://github.com/vaiserYT/DeadCellsMultiplayerMod) 开发，安装包内附原项目 MIT 许可证及署名。加载器使用 [DCCM 35.14.2](https://github.com/dead-cells-core-modding/core/releases/tag/v35.14.2)。
