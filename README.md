# 共生 · Cells Together

**死亡不再是一场孤独的旅程。**

《共生》是一款为《死亡细胞》（Dead Cells）开发的 2–4 人在线合作模组，支持 Steam 好友联机与局域网联机。

与你的朋友一同踏上这座被疫病侵蚀的岛屿，从被囚者的牢房出发，探索地图、构筑装备、挑战强敌，共同经历一次又一次的死亡与重生。

当前测试版本：**Alpha 6.6.0 HybridHero 2**

[下载完整版](https://github.com/baitang14654/CellsTogether/releases/download/v1.0.31-alpha6.6.0-hybridhero.2/CellsTogether-Alpha6.6.0-HybridHero2-Full.zip) · [下载简易版](https://github.com/baitang14654/CellsTogether/releases/download/v1.0.31-alpha6.6.0-hybridhero.2/CellsTogether-Alpha6.6.0-HybridHero2-Lite.zip) · [校验值](https://github.com/baitang14654/CellsTogether/releases/download/v1.0.31-alpha6.6.0-hybridhero.2/SHA256.txt) · [Steam 创意工坊](https://steamcommunity.com/sharedfiles/filedetails/?id=3860823531)

## 模组概述

《共生》希望在尽可能保留《死亡细胞》原有动作体验、随机探索与 Roguelite 成长机制的基础上，将原本的单人冒险拓展为多人合作体验。

你可以邀请朋友从零开始，共同培养一份联机存档，在不断探索和挑战的过程中逐渐成长。

模组的开发目标不仅仅是让多个玩家出现在同一张地图中，更是让每一名玩家真正参与游戏世界，在战斗、探索和成长过程中发挥自己的作用。

## 玩法介绍

### 多人合作冒险

支持 2–4 名玩家共同游玩。

与朋友一起探索岛屿上的不同区域，面对怪物、陷阱和未知的危险，共同推进冒险。

### 合作战斗

告别独自面对敌人的战斗方式。

玩家可以尝试不同的战斗风格，通过近战输出、远程攻击、控制敌人等方式相互配合，在战斗中形成不同的分工。

### 多样化装备构筑

保留《死亡细胞》原有的装备与构筑特色。

玩家可以尝试不同的武器、技能及流派组合，探索适合多人合作的战斗方式，发掘原版单人模式中难以体验的配合乐趣。

### 共同挑战 Boss

与你的队友共同面对岛屿上的强大敌人，在混乱的战斗中寻找输出机会，尝试通过团队配合完成挑战。

### 从零开始的成长之旅

推荐与朋友开启一段全新的冒险，从最初的探索开始，逐步体验装备成长、内容解锁和难度挑战带来的乐趣。

## 模组特色

- 支持 2–4 人合作游玩。
- 支持 Steam 好友房与局域网房间。
- 支持邀请、房间码及局域网地址加入。
- 尽可能保留原版游戏的操作手感与核心玩法。
- 持续改善多人环境下的怪物行为与战斗表现。
- 提供完整安装包与轻量安装包。
- 开源开发，持续维护与迭代。

## 下载说明

首次安装推荐使用 **Full 完整版**，已包含 DCCM 35.14.2。

**Lite 简易版**会复用已有的同版本 DCCM，缺少时自动下载并校验。

Full 与 Lite 可以互相联机，无须使用相同类型的安装包。

请下载文件名带有 Full 或 Lite 的 ZIP 安装包。原始发布标签早于源码公开，开发者请下载发布页面提供的完整源码包。

## 安装与启动

### 环境要求

每位玩家均需要：

- Windows x64 操作系统
- Steam 版《死亡细胞》v35
- [.NET 10 x64 运行时](https://dotnet.microsoft.com/download/dotnet/10.0/runtime)
- DCCM 35.14.2

同时需要以下游戏扩展内容：

- 巨人崛起（Rise of the Giant）
- 坏种（The Bad Seed）
- 致命坠落（Fatal Falls）
- 王后与海（The Queen and the Sea）
- 重返恶魔城（Return to Castlevania）

### 安装步骤

1. 关闭游戏。
2. 在 Steam 库中右键《死亡细胞》，选择管理 → 浏览本地文件。
3. 将 ZIP 内的整个 Players 文件夹解压至游戏根目录，与 deadcells.exe 位于同一级目录。
4. 双击 Players/Install.cmd，等待出现 Installed 提示。
5. 保持 Steam 在线，双击游戏根目录中的 **Start Together.cmd**。
6. 在游戏主菜单中进入多人游戏。

### 如何与朋友联机

房主进入多人游戏并创建房间。

其他玩家可以通过以下方式加入：

- Steam 好友邀请
- 房间码
- 局域网地址

所有玩家必须使用相同版本的模组。

当前版本标识为 `1.0.31-alpha6.6.0-hybridhero.2`，不能与普通 Alpha 6.6.0 混用。

### 卸载方法

关闭游戏，将 `coremod/mods/CellsTogether` 移出 mods 文件夹。

请避免 Steam 创意工坊版本与独立安装包重复加载。

## 当前开发状态

本模组目前仍处于 Alpha 测试阶段，并非正式稳定版本。

由于《死亡细胞》原本是为单人游戏设计的，部分游戏机制在多人环境下仍需要进行适配与重构。

在游玩过程中，可能遇到：

- 玩家或怪物状态不同步。
- 部分怪物与 Boss 行为异常。
- 战斗特效或交互动画显示不一致。
- 部分地图及特殊游戏机制兼容性问题。
- 网络连接与游戏稳定性问题。

建议使用独立存档进行测试，并提前备份重要存档。

## 本版更新内容

### Alpha 6.6.0 HybridHero 2

- 调整boss在客机上的表现。
- 改进部分普通怪物对队友的视野与追击判断。

## 后续开发方向

《共生》的长期目标是提供更加完整、自然且稳定的多人合作体验。

目前主要关注以下方向：

- 普通怪物和 Boss 的多人行为适配。
- 玩家之间的互动与合作机制。
- 多人环境下的游戏难度与玩法平衡。
- 存档及游戏进度管理。
- 多人游戏界面与操作体验。

## 问题反馈

如果你在游玩过程中遇到了 Bug，欢迎通过 [GitHub Issues](https://github.com/baitang14654/CellsTogether/issues) 提交反馈。

为了帮助开发者定位问题，请尽可能提供：

- 模组版本。
- 联机人数。
- 问题发生在房主还是客机。
- 所处地图及游戏进度。
- 问题的具体表现。
- 能够复现问题的操作步骤。
- 相关截图、录像或游戏日志。

也欢迎提出关于多人合作玩法、游戏平衡及功能设计的建议。

## 开源与致谢

本仓库提供 HybridHero 2 源码及玩家安装包。

《共生》基于 Alexey 等贡献者开发的 [DeadCellsMultiplayerMod](https://github.com/vaiserYT/DeadCellsMultiplayerMod) 项目进行开发，安装包内附有原项目的 MIT 许可证及相关署名。

模组加载器使用 [DCCM 35.14.2](https://github.com/dead-cells-core-modding/core/releases/tag/v35.14.2)。

感谢原项目开发者、模组工具开发者，以及每一位参与测试、提供反馈的玩家。

本项目为非官方社区模组，与《死亡细胞》官方开发团队无关。

---

**一同探索，一同战斗，一同重生。**

**Cells Together.**
