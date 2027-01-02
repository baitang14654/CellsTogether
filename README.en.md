# Cells Together · 共生 | Dead Cells Online Co-op

**English** · [简体中文](README.md) · [Download Full](https://github.com/baitang14654/CellsTogether/releases/download/v1.0.37/CellsTogether-1.0.37-Full.zip) · [Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3860823531&l=english) · [What’s new in 1.0.37](https://github.com/baitang14654/CellsTogether/releases/tag/v1.0.37)

<img align="right" width="32%" src="src/docs/cover.jpg" alt="A swordsman and an archer strike the Giant’s fist together">

**This time, you don’t have to go alone.**

Stuck on a boss? Bring a friend. Too many doors to explore? Split up. Down in the middle of a mob? The friend you saved two rooms ago is already on the way.

**Cells Together brings online co-op to Dead Cells for 2–8 players.** Invite Steam friends, share a room code or play over LAN. Everyone plays their own character, picks their own gear and builds around their favorite stat.

[**Start your first run**](#start-your-first-run) · [Menu names and controls](#menu-names-and-controls)

[Follow 喵白糖呀 on Bilibili](https://space.bilibili.com/302241789) · [Support development on Afdian](https://afdian.com/a/baitangya)

<br clear="right">

## “I’ve got 51 HP. I can get you up.”

The Concierge knocks your archer down on the Black Bridge. You have 100 max HP and 51 left. A revive costs 50. A third player draws the boss away. You roll in and pick up the archer.

You’re on **1 HP**. The Concierge turns back to you. An arrow flies past your head and finishes the fight.

### Fight the same enemies

Hit an elite with your sword and watch your friend’s arrow take another chunk off the same health bar. When teammates in the same area damage the same enemy within **4 seconds**, you’ll see who’s focusing it. Land the killing blow and you’ll see **联手击破** (joint takedown). Recent contributors see **助攻** (assist).

Look at the top of the screen to see who the boss is targeting. Distance, recent damage and time spent chasing someone all matter. Even the archer can draw attention. A swing that’s already aimed will still go after its original target, so finish that dodge.

### “You started the boss fight without me?”

In **Split Up**, the first player to reach a supported boss can go in alone. Friends still searching the previous biome don’t inflate its health bar.

1. **Reach the same biome.** Press **F5** within 15 seconds of the invite. Missed it? Open **Esc → 队伍** (Party) to request entry.
2. **Find your footing.** You get two seconds of protection when you arrive. Attacking ends it early. Phase changes or a lack of safe landing spots can delay entry.
3. **Finish what your friend started.** In a four-player run, the second fighter joined the Concierge at **52%**. Its maximum HP tripled, but it still had **52%** left. Every hit before the rescue counted.

Even if everyone inside goes down, a friend still alive outside may be able to join and save the run. Regroup before special bosses, the Lighthouse and major story sequences.

### Share the loot, keep your build

| Your friend says | Your move |
| --- | --- |
| “I’m down, just below you!” | Follow the red cross and direction marker. Check your remaining HP on the revive prompt, then press the displayed key, usually **R**. It costs half your max HP, rounded up. You must have at least 1 HP left. |
| “I’m out of heals.” | Stand close and use **Esc → 交换 · 赠送** (Trade & Gift) to share a sip of your flask. You can trade gear or give away a weapon here, too. |
| “I want Tactics. You need Brutality.” | Eligible players in the same biome each choose a stat from a shared scroll. Press **F7** to decide later, then use **Esc → 待领卷轴** (Pending Scrolls). |
| “Anyone need a bow?” | Press **F6**, then **5** to mark the gear for teammates in your area. You can also flag danger or call for help. |

## Start your first run

Everyone needs **Windows x64**, **Dead Cells v35 on Steam**, the [.NET 11 Runtime for Windows x64](https://dotnet.microsoft.com/en-us/download/dotnet/11.0) and **Cells Together 1.0.37**. Older builds can’t join, even with the same protocol number (`35059`).

1. **Pick one install method.** For a first run, [download Full](https://github.com/baitang14654/CellsTogether/releases/download/v1.0.37/CellsTogether-1.0.37-Full.zip). It includes [DCCM 35.17.4](https://github.com/dead-cells-core-modding/core/releases/tag/v35.17.4). Extract the entire `CellsTogether-1.0.37` folder into your game directory, next to `deadcells.exe` and `res.pak`.
2. **Launch.** Keep Steam online and run `CellsTogether-1.0.37\Start-Relay.cmd`. Look for **共生 · Cells Together 1.0.37** on the main menu.
3. **Host.** Open **Multiplayer (多人游戏)**, create a Steam or LAN room, choose a fresh co-op save slot and pick a route. Try **Stay Together (共同出发)** for your first run.
4. **Join.** Use a Steam invite, room code or LAN address. Check the available DLC and ready up. The host starts the run.

New runs use the DLC everyone has installed. Joining mid-run or loading a save requires the content that run uses.

<details>
<summary>Using Steam Workshop or your own DCCM installation?</summary>

- **Workshop** — Follow the [DCCM Workshop setup guide](https://dead-cells-core-modding.github.io/docs/docs/tutorial/install-workshop/), [subscribe to Cells Together](https://steamcommunity.com/sharedfiles/filedetails/?id=3860823531&l=english) and start the game through DCCM. The subscription supplies the mod itself.
- **Manual DCCM 35.17.4** — [Download Lite](https://github.com/baitang14654/CellsTogether/releases/download/v1.0.37/CellsTogether-1.0.37-Lite.zip), put the `CellsTogether` folder inside `coremod\mods\` and use your DCCM launcher.
- Load only one copy of the mod. Full uses a separate profile and won’t import existing saves automatically. Keep your previous installation and saves.

</details>

## Menu names and controls

Some co-op menus and prompts are still in Chinese. Match the labels below to the ones you see in game.

| In game | What it does |
| --- | --- |
| 共同出发 · Stay Together | Each survivor confirms at the same exit. Press **F5** when prompted. Keep fighting while a friend shops. Everyone has to agree to skip a shared cutscene. |
| 自由分队 · Split Up | Take separate exits. You can head to the Promenade of the Condemned while a friend searches the Prisoners’ Quarters. A biome pauses when the last player leaves. |
| 联机规则 · Lobby Rules | Before starting, the host can tune enemy HP and friendly fire. Friendly fire is off by default. |
| 队伍 · Party | Press **Esc** to find teammates or request entry to a supported boss fight. |
| 传送至队友 · Teleport to Teammate | Regroup when the map is known and there’s a safe landing spot. Otherwise, take the normal route. |
| 待领卷轴 · Pending Scrolls | Choose the stats you put aside with **F7**. |
| 交换 · 赠送 (Trade & Gift) | Stand close to trade gear or share a flask charge. |

<details>
<summary>How much health do enemies have?</summary>

| Default HP | 1 player | 2 players | 3 players | 4 players | 5 players | 6 players | 7 players | 8 players |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Regular enemies | ×1 | ×1.25 | ×1.5 | ×1.75 | ×2 | ×2.25 | ×2.5 | ×2.75 |
| Elites | ×1 | ×3 | ×5 | ×7 | ×9 | ×11 | ×13 | ×15 |
| Bosses | ×1 | ×3 | ×5 | ×7 | ×9 | ×11 | ×13 | ×15 |

Regular enemies and elites count players in their area. In Split Up, supported bosses count fighters who have entered and are ready. The host can set a fixed multiplier for each category before the run.

</details>

## Lost your connection?

Have the host keep the run open. Rejoin with the same identity to recover your last synced state. If you went down before disconnecting, you still need a revive.

After closing the game, back up the entire `Play\Profile` folder if you use Full. Send friends the original ZIP so everyone gets their own identity and progress.

**Who’s always calling for help, and who always comes back?** Tell [喵白糖呀 on Bilibili](https://space.bilibili.com/302241789) about your closest save, or [support the mod on Afdian](https://afdian.com/a/baitangya).

[More controls (中文)](src/docs/Preview.md) · [Build notes (中文)](BUILD.md) · [MIT License](LICENSE) · [Credits](NOTICE.txt)

Cells Together is based on [DeadCellsMultiplayerMod](https://github.com/vaiserYT/DeadCellsMultiplayerMod) by Alexey and contributors.
