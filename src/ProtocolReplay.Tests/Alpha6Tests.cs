using System.Net;
using System.Reflection;
using DeadCellsMultiplayerMod.PortableCore;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using Serilog;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class Alpha6Tests
{
    [Theory]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(false, false, true, false)]
    public void DirectClientLaunchRequiresClientAndHostExecutionOrCustomMode(bool client, bool custom, bool execute, bool direct) =>
        Assert.Equal(direct, TogetherRules.DirectClientLaunch(client, custom, execute));

    [Theory]
    [InlineData(false, true,  500, 1, 0, true)]
    [InlineData(false, true,  500, 4, 3, true)]
    [InlineData(true,  true,  500, 1, 0, false)]
    [InlineData(false, false, 500, 1, 0, false)]
    [InlineData(false, true, 1001, 1, 0, false)]
    [InlineData(false, true,  500, 0, 0, false)]
    [InlineData(false, true,  500, 1, 1, false)]
    [InlineData(false, true,  500, 1, 2, false)]
    public void GuestVictoryIsLocalAndExpires(bool host, bool sameRoom, long now, int earned, int loaded, bool expected) =>
        Assert.Equal(expected, TogetherRules.MayCarryGuestVictory(host, sameRoom, now, 1000, earned, loaded));

    [Theory]
    [InlineData(648, 26)] // Bridge
    [InlineData(744, 30)] // Throne
    [InlineData(840, 34)] // TopClockTower
    public void ArenaCineSnapStaysAboveTileBoundary(double feetY, int row)
    {
        var y = TogetherRules.BossLandingY(feetY);
        Assert.Equal(row, (int)Math.Floor(y / 24.0));
        Assert.Equal(y, TogetherRules.BossLandingY(y));
        Assert.Equal(feetY - 2.5, TogetherRules.BossLandingY(feetY - 2.5));
    }

    [Fact]
    public void ReboundEliteIsScaledOnlyOnceAndNativeReinitClearsAllAliases()
    {
        var ledger = new BossHpScaling.ScaleLedger();
        var key = ((nint)1001, 621299);
        var a = ledger.Bind(key);
        var b = ledger.Bind(key);
        Assert.Same(a, b);
        int hp = 7188;
        for (int i=0; i<16; i++)
        {
            var state = i%2==0 ? a : b;
            var result = BossHpScaling.ComputeScaledHpCore(hp,hp,3.0,state.AppliedMaxLife,state.BaseMaxLife,state.AppliedMultiplier);
            hp = state.AppliedMaxLife = result.NewMaxLife;
            state.BaseMaxLife = result.NewBaseMaxLife;
            state.AppliedMultiplier = 3.0;
            Assert.Equal(21564, hp);
        }
        Assert.NotSame(a,ledger.Bind(((nint)1002,621299)));
        Assert.NotSame(a,ledger.Bind(((nint)1001,621300)));
        ledger.Reinitialize(key);
        Assert.Equal(0,b.AppliedMaxLife);
        Assert.Same(a,ledger.Bind(key));
        ledger.Clear();
        Assert.NotSame(a,ledger.Bind(key));
    }

    [Fact]
    public void SavedLayoutRequiresCurrentRequestAndIntactPayload()
    {
        var id=Guid.NewGuid().ToString("N");
        var raw=new byte[729951];
        for(int i=0;i<raw.Length;i+=113) raw[i]=(byte)i;
        var data=SavedMapPacket.Pack(id,"StiltVillage",10,86308,raw)!;
        Assert.Equal(raw,SavedMapPacket.Unpack(data,id,"StiltVillage",out int count,out int seed));
        Assert.Equal(10,count);
        Assert.Equal(86308,seed);
        Assert.Null(SavedMapPacket.Unpack(data,Guid.NewGuid().ToString("N"),"StiltVillage",out _,out _));
        Assert.Null(SavedMapPacket.Unpack(data,id,"Bridge",out _,out _));
        foreach(var bad in new[]{data[..^100],data+"?",data.Replace("|729951|","|99999999|"),data.Replace("|10|","|0|"),data.Replace("|729951|","|729950|")})
            Assert.Null(SavedMapPacket.Unpack(bad,id,"StiltVillage",out _,out _));
    }

    [Theory]
    [InlineData("loc|2|T_AfterBridge|0|25|100|1",1,2,true)]
    [InlineData("loc|3|Bridge|0|5|5|0",2,1,true)]
    [InlineData("loc|3|Bridge|0|5|5|0",1,2,false)]
    [InlineData("loc|3|Bridge|0|5|5|0",2,3,false)]
    [InlineData("loc|2|Bridge|0|5|5|0",2,1,false)]
    [InlineData("loc|2|../Bad|0|5|5|1",1,2,false)]
    [InlineData("loc|2|Bridge|0|5|-2|1",1,2,false)]
    [InlineData("loc|2|Bridge|0|5|5",1,2,false)]
    public void TravelLocationsAreBoundToTheSender(string wire,int local,int sender,bool ok) =>
        Assert.Equal(ok,TogetherRules.ReadLocation(wire.Split('|'),local,sender,local==1,out _,out _,out _,out _));

    [Fact]
    public void RetryOnlyForFreshReportsFromPreviousMap()
    {
        Assert.True(TogetherRules.MayRecoverPassage("A","A",1000,7500,8000));
        Assert.False(TogetherRules.MayRecoverPassage("A","B",1000,7500,8000));
        Assert.False(TogetherRules.MayRecoverPassage("A","A",1000,5000,8000));
        Assert.False(TogetherRules.MayRecoverPassage("A","A",1000,1500,2000));
        Assert.False(TogetherRules.MayRecoverPassage("A","A",1000,51000,52000));
    }

    [Fact]
    public void LiftCallsAreReliableAndBoundToTheSenderAndMap()
    {
        using var log=new LoggerConfiguration().CreateLogger();
        using var host=NetNode.CreateHost(log,new IPEndPoint(IPAddress.Loopback,0));
        var handle=typeof(NetNode).GetMethod("HandleLine",BindingFlags.Instance|BindingFlags.NonPublic)!;
        const string line="INTERELEVSTATE|1|110|27|19|672|2856|1|T_Roof";
        foreach (var name in new[]{"IsDroppableTcpRealtimeLine","IsRealtimeSteamLine"})
            Assert.False((bool)typeof(NetNode).GetMethod(name,BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,[line])!);
        foreach (var input in new[]{line.Replace("672","NaN"),line.Replace("2856","Infinity"),
                 line.Replace("|19|","|0|"),line.Replace("T_Roof",""),line})
            handle.Invoke(host,[input,2,null]);
        Assert.True(host.TryConsumeInterElevatorStateEvents(out var calls));
        var call=Assert.Single(calls);
        Assert.Equal(2,call.UserId);
        Assert.Equal(672d,call.TargetY);
        Assert.Equal(2856d,call.PlatformY);
        Assert.Equal("T_Roof",call.LevelId);
        NetNode.ReleaseConsumedList(calls);
    }

    [Fact]
    public void ChallengeChestHasOneReceiptAcrossScatteredDrops()
    {
        var book=new ScrollLedger();
        var first=ScrollLedger.RewardKey("Challenge","AnyUp",28,55);
        var second=ScrollLedger.RewardKey("Challenge","AnyUp",35,55);
        Assert.True(book.Open(1,first));
        Assert.True(book.Finish(1,second));
        Assert.True(book.Spent(first));
        Assert.False(book.Open(2,second));
        book.ClearLevel();
        Assert.False(book.Spent(second));
        Assert.NotEqual(ScrollLedger.RewardKey("PrisonStart","AnyUp",28,55),
                        ScrollLedger.RewardKey("PrisonStart","AnyUp",35,55));
    }

    [Fact]
    public void NativeImportValidatesHeaderAndUsesContentIdentity()
    {
        var bytes=new byte[128];
        Assert.False(SaveIdentity.IsNative(bytes));
        new byte[]{0xde,0xad,0xce,0x11}.CopyTo(bytes,0);
        Assert.False(SaveIdentity.IsNative(bytes.AsSpan(0,63)));
        Assert.True(SaveIdentity.IsNative(bytes));
        var id=SaveIdentity.ImportId(bytes);
        Assert.Equal(id,SaveIdentity.ImportId(bytes.ToArray()));
        bytes[^1]++;
        Assert.NotEqual(id,SaveIdentity.ImportId(bytes));
    }

    [Fact]
    public void GuestCheckpointRejectsTruncationAndSameLengthCorruption()
    {
        var data=new byte[128];
        new byte[]{0xde,0xad,0xce,0x11}.CopyTo(data,0);
        var digest=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
        Assert.True(SaveIdentity.IsGuestCheckpoint(data,digest));
        Assert.False(SaveIdentity.IsGuestCheckpoint(data.AsSpan(0,127),digest));
        Assert.False(SaveIdentity.IsGuestCheckpoint(data,""));
        data[^1]++;
        Assert.False(SaveIdentity.IsGuestCheckpoint(data,digest));
    }

    [Fact]
    public void AlternatingDeadDrawsAreCoalescedBeforeConsumption()
    {
        using var log=new LoggerConfiguration().CreateLogger();
        using var host=NetNode.CreateHost(log,new IPEndPoint(IPAddress.Loopback,0));
        var handle=typeof(NetNode).GetMethod("TryHandleMobTrafficLineCore",BindingFlags.NonPublic|BindingFlags.Instance)!;
        void Read(string line,int sender) => Assert.True((bool)handle.Invoke(host,[line,sender,true,null])!);
        for (int i=0;i<24966;i++) Read($"MOBDRAW|2|{(i%2==0?357:360)}|0|1|1430893488",2);
        Read("MOBDRAW|2|357|1|0|1430893488",2);
        Read("MOBDRAW|3|357|0|1|1430893488",3);
        Read("MOBDRAW|2|357|0|1|42",2);
        Assert.True(host.TryConsumeMobDraws(out var rows));
        Assert.Equal(4,rows.Count);
        Assert.Single(rows,r=>r.UserId==2 && r.MobIndex==357 && r.IsOutOfGame && r.Generation==1430893488);
        Assert.False(host.TryConsumeMobDraws(out _));
        Read("MOBDRAW|2|357|0|1|1430893488",2);
        Assert.True(host.TryConsumeMobDraws(out var fresh));
        Assert.False(Assert.Single(fresh).IsOutOfGame);
    }

    [Fact]
    public void FailuresEscalateOnlyWhilePersistent()
    {
        var w=new RecoveryWindow();
        void Burst(long t) { for(int i=0;i<3;i++) w.Observe(357,t+i); }
        w.Observe(357,20);
        Assert.False(w.Take(21,out _,out _));
        Burst(100);
        Assert.True(w.Take(103,out int first,out var id));
        Assert.Equal(1,first);
        Assert.Equal(357,id);
        Burst(140);
        Assert.False(w.Take(150,out _,out _));
        Burst(1400);
        Assert.True(w.Take(1404,out int full,out _));
        Assert.Equal(2,full);
        Burst(5500);
        Assert.True(w.Take(5503,out int rebuild,out _));
        Assert.Equal(3,rebuild);
        Burst(20000);
        Assert.True(w.Take(20004,out int after,out _));
        Assert.Equal(1,after);
    }

    [Fact]
    public void MultipleMobsRequestWholeLevelAndResetClearsFailures()
    {
        var w=new RecoveryWindow();
        foreach(int id in new[]{357,360,357}) w.Observe(id,300);
        Assert.True(w.Take(300,out var tier,out _));
        Assert.Equal(2,tier);
        w.Reset();
        Assert.False(w.Take(301,out _,out _));
    }

    [Theory]
    [InlineData(1,1)]
    [InlineData(2,3)]
    [InlineData(3,5)]
    [InlineData(4,7)]
    public void SamePartyScaleForBossesAndDlc(int party,int scale)
        => Assert.Equal((double)scale,BossSyncConstants.PartyHpMultiplier(party));

    [Fact]
    public void MixedRepairIsAtomicAndCanArriveOutOfOrder()
    {
        var states=Enumerable.Range(1,150).Select(i=>new NetNode.MobStateSnapshot(i,5,8,1,
            i<=12 ? 0:390,i<=12 ? -1:390,"idle","Merman|Merman","",1430893488)).ToList();
        Assert.True(MobWireBinary.TryBuildMobStatesBinary(states,out var data));
        var parts=ProgressPages.Encode(Convert.ToBase64String(data!),9).Reverse().ToList();
        var inbox=new ProgressPages();
        foreach (string part in parts.SkipLast(1)) Assert.Null(inbox.Read(part.Split('|')));
        var payload=inbox.Read(parts.Last().Split('|'));
        Assert.NotNull(payload);
        var decoded=new List<NetNode.MobStateSnapshot>();
        Assert.True(MobWireBinary.TryParseMobStatesBase64(payload,decoded));
        Assert.Equal(12,decoded.Count(r=>r.MaxLife==-1));
        Assert.Equal(138,decoded.Count(r=>r.MaxLife==390));
        foreach(string part in parts) Assert.Null(inbox.Read(part.Split('|')));
    }

    [Fact]
    public void PositiveDelayedSnapshotCannotUndoDeathInSameGeneration()
    {
        var ledger=new MobLifecycleLedger();
        ledger.MarkDead(12,357);
        ledger.MarkActive(12,357);
        Assert.True(ledger.IsDead(12,357));
        Assert.False(ledger.IsDead(13,357));
    }

    [Fact]
    public void MobReplicaConstructorSupportsHaxeStringAndTierArgs()
    {
        var mobSyncType = typeof(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization);
        var resolveCtor = mobSyncType.GetMethod("ResolveMobReplicaConstructor", BindingFlags.NonPublic | BindingFlags.Static);
        var extractKey = mobSyncType.GetMethod("ExtractTypeIdKey", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(resolveCtor);
        Assert.NotNull(extractKey);

        Assert.Equal("Worm", extractKey!.Invoke(null, new object?[] { "Worm|S_Worm" }));
        Assert.Equal("BatKamikaze", extractKey.Invoke(null, new object?[] { "BatKamikaze|BatKamikaze" }));
        Assert.Equal("Zombie", extractKey.Invoke(null, new object?[] { "Zombie" }));

        foreach (var mobType in new[] { typeof(dc.en.mob.S_Worm), typeof(dc.en.mob.Bat), typeof(dc.en.mob.BatKamikaze) })
        {
            var ctor = resolveCtor!.Invoke(null, new object?[] { mobType });
            Assert.NotNull(ctor);
        }
    }

    [Fact]
    public void LevelExitSyncCoversAllSpecialPortalAndTriggerHooks()
    {
        var exitSyncType = typeof(DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit.LevelExitSync);
        foreach (var hookName in new[]
        {
            "Hook_Exit_onActivate",
            "Hook_FisherBarqueExit_trulyStartExitCinematic",
            "Hook_Portal_onActivate",
            "Hook_BossRushDoor_onActivate",
            "Hook_BankEntrance_onActivate",
            "Hook_ExitToRichterCastle_onActivate",
            "Hook_FallToLevelTrigger_trigger",
            "Hook_ExitToDookuTrigger_trigger",
            "Hook_ExitToDeathTrigger_trigger",
            "Hook_ExitToQueenTrigger_trigger",
            "Hook_TopLighthouseGetAway_onActivateHomunculus",
            "Hook_HomonFountain_onActivateHomunculus"
        })
        {
            Assert.NotNull(exitSyncType.GetMethod(hookName, BindingFlags.NonPublic | BindingFlags.Instance));
        }

        Assert.Equal(string.Empty, DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit.LevelExitSync.ResolveExitDestinationLevelId(null));
    }

    [Fact]
    public void ClientSkillReplayGuardsExistForOldMobSkill()
    {
        var mobSyncType = typeof(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization);
        foreach (var methodName in new[] { "Hook_OldMobSkill_update", "Hook_OldMobSkill_executeOnArea" })
            Assert.NotNull(mobSyncType.GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Instance));
        foreach (var methodName in new[] { "OnPlayerEntityDisposing", "EnsureClientMobSkillTargetOrAbort", "HandleClientSkillReplayException" })
            Assert.NotNull(mobSyncType.GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Static));
    }

    [Fact]
    public void SteamP2PBridgeEnforcesMainThreadIoPump()
    {
        DeadCellsMultiplayerMod.SteamP2PInProcessBridge.PumpActiveMainThreadIo();
        var bridgeType = typeof(DeadCellsMultiplayerMod.SteamP2PInProcessBridge);
        Assert.NotNull(bridgeType.GetField("_ownerThreadId", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(bridgeType.GetField("_inboundQueue", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(bridgeType.GetField("_outboundQueue", BindingFlags.NonPublic | BindingFlags.Instance));
    }

    [Fact]
    public void IndependentCurseSuppressionScopeIsRefCountedAndHooksExist()
    {
        var syncType = typeof(DeadCellsMultiplayerMod.Interaction.InteractionSync);
        Assert.False(DeadCellsMultiplayerMod.Interaction.InteractionSync.IsRemoteCurseSuppressed);

        DeadCellsMultiplayerMod.Interaction.InteractionSync.RunWithSuppressedRemoteCurse(() =>
        {
            Assert.True(DeadCellsMultiplayerMod.Interaction.InteractionSync.IsRemoteCurseSuppressed);
            DeadCellsMultiplayerMod.Interaction.InteractionSync.RunWithSuppressedRemoteCurse(() =>
            {
                Assert.True(DeadCellsMultiplayerMod.Interaction.InteractionSync.IsRemoteCurseSuppressed);
            });
            Assert.True(DeadCellsMultiplayerMod.Interaction.InteractionSync.IsRemoteCurseSuppressed);
        });

        Assert.False(DeadCellsMultiplayerMod.Interaction.InteractionSync.IsRemoteCurseSuppressed);

        foreach (var hookName in new[] { "Hook_Hero_curse", "Hook_Hero_displayCursePopup", "Hook_MoneyDoor_get_curse" })
            Assert.NotNull(syncType.GetMethod(hookName, BindingFlags.NonPublic | BindingFlags.Instance));
    }

    [Fact]
    public void EscDebugModeWarpCatalogAndChineseNamesAreComplete()
    {
        var modType = typeof(DeadCellsMultiplayerMod.ModEntry);
        var travelName = modType.GetMethod("TravelName", BindingFlags.NonPublic | BindingFlags.Static);
        var isValidTarget = modType.GetMethod("IsValidDebugWarpTarget", BindingFlags.NonPublic | BindingFlags.Static);
        var categoriesField = modType.GetField("DebugMapCategories", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(travelName);
        Assert.NotNull(isValidTarget);
        Assert.NotNull(categoriesField);

        Assert.Equal("被囚者的牢房", travelName!.Invoke(null, new object?[] { "PrisonStart" }));
        Assert.Equal("王座之间·王手", travelName.Invoke(null, new object?[] { "Throne" }));
        Assert.Equal("里希特模式", travelName.Invoke(null, new object?[] { "RichterCastle" }));
        Assert.Equal("银行", travelName.Invoke(null, new object?[] { "Bank" }));

        Assert.True((bool)isValidTarget!.Invoke(null, new object?[] { "PrisonStart" })!);
        Assert.True((bool)isValidTarget.Invoke(null, new object?[] { "RichterCastle" })!);
        Assert.True((bool)isValidTarget.Invoke(null, new object?[] { "T_Courtyard" })!);
        Assert.False((bool)isValidTarget.Invoke(null, new object?[] { "" })!);
        Assert.False((bool)isValidTarget.Invoke(null, new object?[] { "Bad|Map" })!);

        var categories = (System.Collections.IEnumerable)categoriesField!.GetValue(null)!;
        int catCount = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cat in categories)
        {
            catCount++;
            var maps = (System.Collections.IEnumerable)cat.GetType().GetField("Item2")!.GetValue(cat)!;
            int catEntries = 0;
            foreach (var entry in maps)
            {
                catEntries++;
                var map = (string)entry.GetType().GetProperty("Id")!.GetValue(entry)!;
                var label = (string)entry.GetType().GetProperty("Label")!.GetValue(entry)!;
                Assert.False(string.IsNullOrWhiteSpace(label));
                Assert.True(seen.Add(map), $"Duplicate debug warp map: {map}");
                Assert.True((bool)isValidTarget.Invoke(null, new object?[] { map })!);
            }
            Assert.True(catEntries > 0);
        }
        Assert.Equal(4, catCount);
        Assert.True(seen.Count >= 40);
    }

    [Fact]
    public void RewrittenPartyHudAndPauseUiComponentsExist()
    {
        var uiType = typeof(DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI);
        var lifeSlot = uiType.GetNestedType("LifeSlot", BindingFlags.NonPublic);
        Assert.NotNull(lifeSlot);
        Assert.NotNull(lifeSlot!.GetProperty("TrailRatio"));
        Assert.NotNull(lifeSlot.GetProperty("LastCurse"));
        Assert.NotNull(uiType.GetMethod("DrawPartyChip", BindingFlags.NonPublic | BindingFlags.Static));

        var modType = typeof(DeadCellsMultiplayerMod.ModEntry);
        Assert.NotNull(modType.GetMethod("InstallPauseMenuUi", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(modType.GetMethod("ExecuteDebugWarp", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(modType.GetMethod("ReceiveCurseOrDebugMessage", BindingFlags.NonPublic | BindingFlags.Instance));
    }

    [Fact]
    public void SpriteLibDestroyGuardAndBossReplicaSafetyExist()
    {
        var modType = typeof(DeadCellsMultiplayerMod.ModEntry);
        Assert.NotNull(modType.GetMethod("Hook_SpriteLib_destroy", BindingFlags.NonPublic | BindingFlags.Instance));

        var mobSyncType = typeof(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization);
        Assert.NotNull(mobSyncType.GetMethod("CleanupFailedClientMobReplica", BindingFlags.NonPublic | BindingFlags.Static));
        Assert.False(DeadCellsMultiplayerMod.PortableCore.MobIdentity.AcceptPostCreate(true, false));
        Assert.True(DeadCellsMultiplayerMod.PortableCore.MobIdentity.AcceptPostCreate(true, true));
        Assert.True(DeadCellsMultiplayerMod.PortableCore.MobIdentity.AcceptPostCreate(false, false));

        Assert.True(DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers.IsBossTypeSignature("Medusa|Medusa"));
        Assert.True(DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers.IsBossTypeSignature("KingsHand|KingsHand"));
        Assert.False(DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers.IsBossTypeSignature("Zombie|Zombie"));
    }

    [Fact]
    public void ComputeNextCoopRunSeedIsDeterministicAndPositive()
    {
        int s1a = DeadCellsMultiplayerMod.GameDataSync.ComputeNextCoopRunSeed(981471, 1);
        int s1b = DeadCellsMultiplayerMod.GameDataSync.ComputeNextCoopRunSeed(981471, 1);
        int s2 = DeadCellsMultiplayerMod.GameDataSync.ComputeNextCoopRunSeed(981471, 2);
        Assert.Equal(s1a, s1b);
        Assert.NotEqual(s1a, s2);
        Assert.True(s1a > 0);
        Assert.True(s2 > 0);
    }

    [Fact]
    public void LighthouseServantsAreClassifiedAsBossesAndGhostKingDestroyIsGuarded()
    {
        foreach (var sig in new[]
        {
            "AmazonBase|AmazonBase",
            "AmazonBrutal|AmazonBrutal",
            "AmazonTactic|AmazonTactic",
            "AmazonSurvival|AmazonSurvival"
        })
        {
            Assert.True(BossSyncHelpers.IsBossTypeSignature(sig), $"Expected boss signature: {sig}");
        }

        var ghostKingType = typeof(DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing);
        foreach (var methodName in new[] { "destroy", "canBeHit", "canBeHitBy", "onDamage", "onDie", "kill", "onFatalFallDamage" })
        {
            var m = ghostKingType.GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            Assert.NotNull(m);
        }
    }

    [Fact]
    public void GiantChargeClampAndHomunculusAnalSwitchGuardProtectBossAndDraculaEndings()
    {
        Assert.False(ModEntry.ShouldAllowActivateSwitchBossRune(false));
        Assert.True(ModEntry.ShouldAllowActivateSwitchBossRune(true));

        var modType = typeof(ModEntry);
        Assert.NotNull(modType.GetMethod("Hook_Giant_updateSuperCharges", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(modType.GetMethod("Hook_Giant_updateSlotsGfx", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(modType.GetMethod("Hook_HomunculusAnal_activateSwitchBossRune", BindingFlags.NonPublic | BindingFlags.Instance));
    }

    [Fact]
    public void BossOutroAuthorizationPersistsForCurrentAreaWithoutPrematureExpiry()
    {
        Assert.True(ModEntry.IsBossOutroAuthorizedForArea("Observatory", "Observatory"));
        Assert.True(ModEntry.IsBossOutroAuthorizedForArea("QueenArena", "QueenArena"));
        Assert.False(ModEntry.IsBossOutroAuthorizedForArea("Observatory", "Throne"));
        Assert.False(ModEntry.IsBossOutroAuthorizedForArea("", "Observatory"));
        Assert.False(ModEntry.IsBossOutroAuthorizedForArea(null, "Observatory"));
        Assert.False(ModEntry.IsBossOutroAuthorizedForArea("Observatory", ""));
    }

    [Fact]
    public void CoopEndingHooksCoverHomunculusFountainThronePossessionAndCollectorLastHit()
    {
        var exitSyncType = typeof(DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit.LevelExitSync);
        Assert.NotNull(exitSyncType.GetMethod("EnsureDetachedHomunculusForExit", BindingFlags.NonPublic | BindingFlags.Static));

        var modType = typeof(ModEntry);
        Assert.NotNull(modType.GetField("pendingCollectorLastHit", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(modType.GetField("replayingCollectorLastHit", BindingFlags.NonPublic | BindingFlags.Instance));

        var routesField = modType.GetField("FallbackNextLevelRoutes", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(routesField);
        var routes = (IReadOnlyDictionary<string, string[]>)routesField!.GetValue(null)!;
        Assert.True(routes.TryGetValue("T_Castle", out var castleNext));
        Assert.Contains("Castle", castleNext!);
        Assert.Contains("Distillery", castleNext!);
        Assert.Contains("Shipwreck", castleNext!);
        Assert.Contains("DookuCastleHard", castleNext!);
    }

    [Fact]
    public void RemoteDoorOpenPolicyProtectsBossAndPersonalBankDebtWhileUnlockingWorldDoors()
    {
        // Boss arena seal: reject while locked or while a tracked boss lives; allow once unlocked & boss dead.
        Assert.True(DeadCellsMultiplayerMod.Interaction.InteractionSync.ShouldRejectRemoteDoorOpenCore(isBossDoor: true, isBankDebtDoor: false, isDoorLocked: true, hasLivingTrackedBoss: false, localBankDebt: 0));
        Assert.True(DeadCellsMultiplayerMod.Interaction.InteractionSync.ShouldRejectRemoteDoorOpenCore(isBossDoor: true, isBankDebtDoor: false, isDoorLocked: false, hasLivingTrackedBoss: true, localBankDebt: 0));
        Assert.False(DeadCellsMultiplayerMod.Interaction.InteractionSync.ShouldRejectRemoteDoorOpenCore(isBossDoor: true, isBankDebtDoor: false, isDoorLocked: false, hasLivingTrackedBoss: false, localBankDebt: 0));

        // Bank exit debt-check door: personal per player's own unpaid ATM debt.
        Assert.True(DeadCellsMultiplayerMod.Interaction.InteractionSync.ShouldRejectRemoteDoorOpenCore(isBossDoor: false, isBankDebtDoor: true, isDoorLocked: false, hasLivingTrackedBoss: false, localBankDebt: 2000));
        Assert.False(DeadCellsMultiplayerMod.Interaction.InteractionSync.ShouldRejectRemoteDoorOpenCore(isBossDoor: false, isBankDebtDoor: true, isDoorLocked: true, hasLivingTrackedBoss: false, localBankDebt: 0));

        // Regular world doors (LockedDoor, MoneyDoor, TimedDoor, TriggeredDoor, etc.): allow teammate unlock/open even if locked locally.
        Assert.False(DeadCellsMultiplayerMod.Interaction.InteractionSync.ShouldRejectRemoteDoorOpenCore(isBossDoor: false, isBankDebtDoor: false, isDoorLocked: true, hasLivingTrackedBoss: true, localBankDebt: 5000));
        Assert.False(DeadCellsMultiplayerMod.Interaction.InteractionSync.ShouldRejectRemoteDoorOpenCore(isBossDoor: false, isBankDebtDoor: false, isDoorLocked: false, hasLivingTrackedBoss: false, localBankDebt: 0));
    }

    [Fact]
    public void MalaiseWorldMutationsSuppressOnlyConnectedClientAndPersonalScrollsIsolateCursedAndQuarterUp()
    {
        Assert.True(ModEntry.ShouldSuppressClientMalaiseWorldMutation(isNetAlive: true, isHost: false));
        Assert.False(ModEntry.ShouldSuppressClientMalaiseWorldMutation(isNetAlive: true, isHost: true));
        Assert.False(ModEntry.ShouldSuppressClientMalaiseWorldMutation(isNetAlive: false, isHost: false));

        // CursedChest drops and 3BC-5BC QuarterUp fragments stay personal; normal biome scrolls remain shared.
        Assert.True(ModEntry.ShouldTreatScrollAsPersonal(isCursedChestDrop: true, sourceDropItemKind: "AnyUp"));
        Assert.True(ModEntry.ShouldTreatScrollAsPersonal(isCursedChestDrop: false, sourceDropItemKind: "QuarterUp"));
        Assert.False(ModEntry.ShouldTreatScrollAsPersonal(isCursedChestDrop: false, sourceDropItemKind: "AnyUp"));
        Assert.False(ModEntry.ShouldTreatScrollAsPersonal(isCursedChestDrop: false, sourceDropItemKind: "BTUp"));
        Assert.False(ModEntry.ShouldTreatScrollAsPersonal(isCursedChestDrop: false, sourceDropItemKind: null));
    }

    [Fact]
    public void WorldInterMessageCodecValidatesAllKindsAndLatchingRules()
    {
        foreach (var kind in new[] { "wall", "bridge", "slever", "light", "bell", "candle", "imp", "mimic" })
        {
            Assert.True(ModEntry.TryParseWorldInterMessage(
                new[] { "winter", "Distillery", kind, "56", "161" },
                out var verb, out var area, out var parsedKind, out var cx, out var cy));
            Assert.Equal("winter", verb);
            Assert.Equal("Distillery", area);
            Assert.Equal(kind, parsedKind);
            Assert.Equal(56, cx);
            Assert.Equal(161, cy);
        }

        Assert.True(ModEntry.TryParseWorldInterMessage(
            new[] { "winterAsk", "Bank", "mimic", "187", "505" },
            out var askVerb, out _, out var askKind, out _, out _));
        Assert.Equal("winterAsk", askVerb);
        Assert.Equal("mimic", askKind);

        // Reject invalid verbs, kinds, arity, empty areas, and out-of-range coordinates.
        Assert.False(ModEntry.TryParseWorldInterMessage(new[] { "other", "Bank", "wall", "10", "10" }, out _, out _, out _, out _, out _));
        Assert.False(ModEntry.TryParseWorldInterMessage(new[] { "winter", "", "wall", "10", "10" }, out _, out _, out _, out _, out _));
        Assert.False(ModEntry.TryParseWorldInterMessage(new[] { "winter", "Bank", "unknown", "10", "10" }, out _, out _, out _, out _, out _));
        Assert.False(ModEntry.TryParseWorldInterMessage(new[] { "winter", "Bank", "wall", "-1", "10" }, out _, out _, out _, out _, out _));
        Assert.False(ModEntry.TryParseWorldInterMessage(new[] { "winter", "Bank", "wall", "10", "50001" }, out _, out _, out _, out _, out _));
        Assert.False(ModEntry.TryParseWorldInterMessage(new[] { "winter", "Bank", "wall", "10" }, out _, out _, out _, out _, out _));

        // Persistent world state kinds latch for heartbeat convergence; transient/ordered events do not.
        foreach (var latched in new[] { "wall", "bridge", "slever", "imp", "mimic" })
            Assert.True(ModEntry.IsLatchedWorldInterKind(latched));
        foreach (var transient in new[] { "light", "bell", "candle" })
            Assert.False(ModEntry.IsLatchedWorldInterKind(transient));
    }

    [Fact]
    public void DoorKickFastHooksAndCellRecipeSequenceFence()
    {
        var interType = typeof(DeadCellsMultiplayerMod.Interaction.InteractionSync);
        Assert.NotNull(interType.GetMethod("Hook_Door_openWithAKick", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(interType.GetMethod("Hook_Door_openFast", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(interType.GetMethod("Hook_Door_closeFast", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(interType.GetMethod("PrepareRemoteDoorUnlockForOpen", BindingFlags.NonPublic | BindingFlags.Static));

        Assert.False(GameDataSync.ShouldApplyCellRecipe(true,7,7));
        Assert.False(GameDataSync.ShouldApplyCellRecipe(true,7,6));
        Assert.True(GameDataSync.ShouldApplyCellRecipe(true,7,8));
        Assert.True(GameDataSync.ShouldApplyCellRecipe(false,7,1));
        Assert.False(GameDataSync.ShouldApplyCellRecipe(false,7,0));
    }

    [Fact]
    public void BuildInfoCentralVersionAndTitleBannerFormattingStayConsistent()
    {
        Assert.Equal("Cells Together", BuildInfo.EnglishName);
        Assert.False(string.IsNullOrWhiteSpace(BuildInfo.DisplayVersion));
        Assert.False(string.IsNullOrWhiteSpace(BuildInfo.SemVer));
        Assert.False(string.IsNullOrWhiteSpace(BuildInfo.Version));
        Assert.True(BuildInfo.NetworkProtocolVersion >= 35011);
        Assert.Contains(BuildInfo.Version, BuildInfo.SourceMarker);
        Assert.Contains(BuildInfo.EnglishName, BuildInfo.TitleBannerText);
        Assert.Contains(BuildInfo.DisplayVersion, BuildInfo.TitleBannerText);
        Assert.Contains(BuildInfo.SemVer, BuildInfo.TitleBannerText);

        Assert.Equal("Cells Together  Alpha 6.4 (v1.0.11)", BuildInfo.FormatTitleBanner("Cells Together", "Alpha 6.4", "1.0.11"));
        Assert.Equal("Cells Together  v2.0.0", BuildInfo.FormatTitleBanner("Cells Together", "", "2.0.0"));
        Assert.Equal("Cells Together  v2.0.0", BuildInfo.FormatTitleBanner("Cells Together", "v2.0.0", "2.0.0"));
        Assert.Equal("Alpha 6.4 (v1.0.11)", BuildInfo.FormatTitleVersionTag("Alpha 6.4", "1.0.11"));

        var lobbyType = typeof(LobbySession);
        Assert.NotNull(lobbyType.GetMethod("EnsureTitleVersionBanner", BindingFlags.NonPublic | BindingFlags.Static));
        Assert.NotNull(lobbyType.GetMethod("LayoutTitleVersionBanner", BindingFlags.NonPublic | BindingFlags.Static));
        Assert.NotNull(lobbyType.GetMethod("DisposeTitleVersionBanner", BindingFlags.NonPublic | BindingFlags.Static));
    }

    [Fact]
    public void GuestCrashGuardsBlockTitleScreenReloadAndDependentHelperSpawns()
    {
        Assert.True(GameDataSync.ShouldAllowClientLevelReloadCore(
            isNetAlive: true,
            isHost: false,
            inActualRun: true,
            onTitleScreen: false,
            isDowned: false,
            isRestartPending: false,
            heroAlive: true,
            levelAlive: true,
            gameAlive: true,
            matchesActiveGame: true));
        Assert.False(GameDataSync.ShouldAllowClientLevelReloadCore(
            isNetAlive: true,
            isHost: false,
            inActualRun: true,
            onTitleScreen: true,
            isDowned: false,
            isRestartPending: false,
            heroAlive: true,
            levelAlive: true,
            gameAlive: true,
            matchesActiveGame: true));
        Assert.False(GameDataSync.ShouldAllowClientLevelReloadCore(
            isNetAlive: true,
            isHost: false,
            inActualRun: false,
            onTitleScreen: false,
            isDowned: false,
            isRestartPending: false,
            heroAlive: true,
            levelAlive: true,
            gameAlive: true,
            matchesActiveGame: true));
        Assert.False(GameDataSync.ShouldAllowClientLevelReloadCore(
            isNetAlive: true,
            isHost: false,
            inActualRun: true,
            onTitleScreen: false,
            isDowned: false,
            isRestartPending: false,
            heroAlive: false,
            levelAlive: true,
            gameAlive: true,
            matchesActiveGame: true));
        Assert.False(GameDataSync.ShouldAllowClientLevelReloadCore(
            isNetAlive: true,
            isHost: false,
            inActualRun: true,
            onTitleScreen: false,
            isDowned: false,
            isRestartPending: false,
            heroAlive: true,
            levelAlive: true,
            gameAlive: true,
            matchesActiveGame: false));

        var mobSync = typeof(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization);
        Assert.True(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ShouldAllowClientReplicaSpawnCore("Zombie"));
        Assert.True(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ShouldAllowClientReplicaSpawnCore("BatKamikaze"));
        Assert.True(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ShouldAllowClientReplicaSpawnCore("Merman"));
        foreach (var helper in new[] { "MariaCat", "AnimatedPaw", "WeakHomunculusHead", "ScreamerSword", "DookuMagmaBallSpr", "TimeKeeperSword", "DeathChain", "CollectorBomb" })
            Assert.False(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ShouldAllowClientReplicaSpawnCore(helper));

        Assert.Equal(1, DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ClampReplicaGridCoord(-500.0, 120));
        Assert.Equal(118, DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ClampReplicaGridCoord(99999.0, 120));
        Assert.Equal(10, DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ClampReplicaGridCoord(240.0, 120));
        Assert.NotNull(mobSync);
    }

    [Fact]
    public void SavedGuestCosmeticsNormalizeAndHooksAreWired()
    {
        Assert.Equal("PrisonerDefault", MultiplayerSettingsStorage.NormalizeSavedCosmeticId("  PrisonerDefault  "));
        Assert.Equal("BlackHoleViolet", MultiplayerSettingsStorage.NormalizeSavedCosmeticId("BlackHoleViolet"));
        Assert.Equal("BaseFlame", MultiplayerSettingsStorage.NormalizeSavedCosmeticId("BaseFlame"));
        Assert.Equal(string.Empty, MultiplayerSettingsStorage.NormalizeSavedCosmeticId(null));
        Assert.Equal(string.Empty, MultiplayerSettingsStorage.NormalizeSavedCosmeticId("   "));
        Assert.Equal(string.Empty, MultiplayerSettingsStorage.NormalizeSavedCosmeticId("Bad|Id"));
        Assert.Equal(string.Empty, MultiplayerSettingsStorage.NormalizeSavedCosmeticId("Bad\nId"));

        Assert.NotNull(typeof(ModEntry).GetMethod("Hook_HeadSelector_close", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(typeof(ModEntry).GetMethod("ApplySavedGuestCosmeticsToActiveHero", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(typeof(GameDataSync).GetMethod("ApplySavedGuestCosmetics", BindingFlags.NonPublic | BindingFlags.Static));
    }

    [Fact]
    public void BossHpScalingPreservesSingleMultiplierAcrossRepeatedZDoorSerializations()
    {
        // Simulate a 2P zombie (base maxLife=100) entering and exiting 10 ZDoors in a row.
        // Without serialized UID tracking, each ZDoor return re-multiplied by 3x (3x -> 9x -> 27x -> 59049x!).
        const int baseMaxLife = 100;
        const int party = 2;
        var mult = BossSyncConstants.PartyHpMultiplier(party); // 3.0
        var first = BossHpScaling.ComputeScaledHpCore(
            currentLife: baseMaxLife,
            currentMaxLife: baseMaxLife,
            targetMultiplier: mult,
            previousAppliedMaxLife: 0,
            previousBaseMaxLife: 0,
            previousAppliedMultiplier: 0.0);
        Assert.Equal(300, first.NewMaxLife);
        Assert.Equal(300, first.NewLife);
        Assert.Equal(100, first.NewBaseMaxLife);
        Assert.True(first.Changed);

        var curMax = first.NewMaxLife;
        var curLife = 210; // Took 90 damage before entering ZDoor.
        var saved = new BossHpScaling.SerializedScaleRecord(party, first.NewBaseMaxLife, curMax, mult);

        for (int zdoorRound = 0; zdoorRound < 10; zdoorRound++)
        {
            // Serialize -> Dispose -> Unserialize new Mob with same __uid and curMax/curLife.
            Assert.True(BossHpScaling.TryMatchSerializedScaleCore(curMax, saved, out var matched));
            Assert.Equal(baseMaxLife, matched.BaseMaxLife);
            Assert.Equal(3.0, matched.AppliedMultiplier);

            // EnsureScaled runs again on the unserialized Mob -> must stay strictly 3x (300 maxLife, 210 life, Changed=false).
            var afterReturn = BossHpScaling.ComputeScaledHpCore(
                currentLife: curLife,
                currentMaxLife: curMax,
                targetMultiplier: mult,
                previousAppliedMaxLife: matched.AppliedMaxLife,
                previousBaseMaxLife: matched.BaseMaxLife,
                previousAppliedMultiplier: matched.AppliedMultiplier);
            Assert.Equal(300, afterReturn.NewMaxLife);
            Assert.Equal(210, afterReturn.NewLife);
            Assert.Equal(100, afterReturn.NewBaseMaxLife);
            Assert.False(afterReturn.Changed);

            curMax = afterReturn.NewMaxLife;
            curLife = afterReturn.NewLife;
            saved = new BossHpScaling.SerializedScaleRecord(party, afterReturn.NewBaseMaxLife, curMax, mult);
        }

        // If a mob underwent a genuine vanilla HP rewrite (e.g. different unserializedMaxLife), mismatch rejects stale scale.
        Assert.False(BossHpScaling.TryMatchSerializedScaleCore(500, saved, out _));
    }

    [Fact]
    public void MobMetaStateCodecAndEliteShrineShieldPylonProtocolRoundTrip()
    {
        var encoded = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.AppendMobMetaStateCore(
            "5.33", isElite: true, isHidden: true, isRevealInvuln: true);
        Assert.Equal("5.33.me:1.mh:1.mr:1", encoded);

        DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ParseMobMetaStateCore(
            encoded, out var isElite, out var isHidden, out var isRevealInvuln);
        Assert.True(isElite);
        Assert.True(isHidden);
        Assert.True(isRevealInvuln);

        // Numeric affect parser must ignore non-numeric meta tokens.
        var parseAffects = typeof(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization)
            .GetMethod("ParseAffectStatePayload", BindingFlags.NonPublic | BindingFlags.Static)!;
        var affects = (HashSet<int>)parseAffects.Invoke(null, new object?[] { encoded })!;
        Assert.Equal(2, affects.Count);
        Assert.Contains(5, affects);
        Assert.Contains(33, affects);

        // Empty payload with elite only.
        var eliteOnly = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.AppendMobMetaStateCore(
            "", isElite: true, isHidden: false, isRevealInvuln: false);
        Assert.Equal("me:1", eliteOnly);
        DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ParseMobMetaStateCore(
            eliteOnly, out isElite, out isHidden, out isRevealInvuln);
        Assert.True(isElite);
        Assert.False(isHidden);
        Assert.False(isRevealInvuln);

        // EliteShrine WorldInter kind is valid and latched.
        Assert.True(ModEntry.TryParseWorldInterMessage(
            new[] { "winter", "PrisonStart", "eshrine", "42", "18" },
            out var esVerb, out var esArea, out var esKind, out var esCx, out var esCy));
        Assert.Equal("winter", esVerb);
        Assert.Equal("PrisonStart", esArea);
        Assert.Equal("eshrine", esKind);
        Assert.Equal(42, esCx);
        Assert.Equal(18, esCy);
        Assert.True(ModEntry.IsLatchedWorldInterKind("eshrine"));

        // ShieldPylon spawn and die wire protocol.
        Assert.True(ModEntry.TryParseShieldPylonMessage(
            new[] { "pylon", "spawn", "StiltVillage", "7", "120", "45", "10", "312" },
            out var pAct, out var pArea, out var pId, out var pCx, out var pCy, out var pLife, out var pTarget));
        Assert.Equal("spawn", pAct);
        Assert.Equal("StiltVillage", pArea);
        Assert.Equal(7, pId);
        Assert.Equal(120, pCx);
        Assert.Equal(45, pCy);
        Assert.Equal(10, pLife);
        Assert.Equal(312, pTarget);

        Assert.True(ModEntry.TryParseShieldPylonMessage(
            new[] { "pylon", "die", "StiltVillage", "7", "120", "45" },
            out var dAct, out _, out var dId, out _, out _, out _, out _));
        Assert.Equal("die", dAct);
        Assert.Equal(7, dId);

        Assert.False(ModEntry.TryParseShieldPylonMessage(
            new[] { "pylon", "spawn", "StiltVillage", "0", "120", "45", "10", "312" },
            out _, out _, out _, out _, out _, out _, out _));
        Assert.False(ModEntry.TryParseShieldPylonMessage(
            new[] { "pylon", "spawn", "StiltVillage", "7", "120", "45", "0", "312" },
            out _, out _, out _, out _, out _, out _, out _));
        Assert.False(ModEntry.TryParseShieldPylonMessage(
            new[] { "pylon", "spawn", "StiltVillage", "7", "120", "45", "10", "0" },
            out _, out _, out _, out _, out _, out _, out _));
        Assert.False(ModEntry.TryParseShieldPylonMessage(
            new[] { "pylon", "die", "StiltVillage", "7", "120" },
            out _, out _, out _, out _, out _, out _, out _));
    }

    [Fact]
    public void RemotePlayerHitReplaySuppressesLocalHeroMutationsAndComboCounter()
    {
        Assert.False(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.IsReplayingRemotePlayerHit);
        DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.RunWithRemotePlayerHitReplay(() =>
        {
            Assert.True(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.IsReplayingRemotePlayerHit);
            DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.RunWithRemotePlayerHitReplay(() =>
            {
                Assert.True(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.IsReplayingRemotePlayerHit);
            });
            Assert.True(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.IsReplayingRemotePlayerHit);
        });
        Assert.False(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.IsReplayingRemotePlayerHit);

        // Host replaying a guest hit -> MUST suppress local hero direct-hit mutations (Combo counter).
        Assert.True(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ShouldSuppressDirectHitHeroMutationCore(
            isReplayingRemotePlayerHit: true,
            sourceIsLocalHero: true,
            sourceIsKnownEntity: true));

        // Attack whose source is a remote player's GhostKing (known entity != local hero) -> MUST suppress.
        Assert.True(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ShouldSuppressDirectHitHeroMutationCore(
            isReplayingRemotePlayerHit: false,
            sourceIsLocalHero: false,
            sourceIsKnownEntity: true));

        // Local player's own direct hit -> MUST allow Combo mutation increment.
        Assert.False(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ShouldSuppressDirectHitHeroMutationCore(
            isReplayingRemotePlayerHit: false,
            sourceIsLocalHero: true,
            sourceIsKnownEntity: true));
    }

    [Fact]
    public void BloodReviveCostAndThresholdEnforceStrictlyMoreThanHalfMaxHp()
    {
        // Exactly 50% HP (50/100) must NOT revive because sacrificing 50 HP would kill the reviver.
        Assert.False(TogetherRules.TryComputeBloodRevive(50, 100, out var cost50, out var life50));
        Assert.Equal(50, cost50);
        Assert.Equal(50, life50);

        Assert.False(TogetherRules.TryComputeBloodRevive(49, 100, out _, out _));
        Assert.False(TogetherRules.TryComputeBloodRevive(0, 100, out _, out _));
        Assert.False(TogetherRules.TryComputeBloodRevive(1, 1, out _, out _));

        // 51/100 leaves 1 HP alive after sacrificing 50 HP -> allowed.
        Assert.True(TogetherRules.TryComputeBloodRevive(51, 100, out var cost51, out var life51));
        Assert.Equal(50, cost51);
        Assert.Equal(1, life51);

        // Full 100/100 -> costs 50, leaves 50.
        Assert.True(TogetherRules.TryComputeBloodRevive(100, 100, out var costFull, out var lifeFull));
        Assert.Equal(50, costFull);
        Assert.Equal(50, lifeFull);

        // Odd max HP (101): half rounded up is 51 -> 51/101 denied, 52/101 leaves 1 HP.
        Assert.False(TogetherRules.TryComputeBloodRevive(51, 101, out var costOddDeny, out _));
        Assert.Equal(51, costOddDeny);
        Assert.True(TogetherRules.TryComputeBloodRevive(52, 101, out var costOddOk, out var lifeOddOk));
        Assert.Equal(51, costOddOk);
        Assert.Equal(1, lifeOddOk);
    }

    [Fact]
    public void ClientItemAffixRerollProtectsSymmetricalLanceLegendariesAndBossArenas()
    {
        // Regular new gear in a normal biome may re-roll its ordinary misc affixes.
        Assert.True(TogetherRules.ShouldRerollClientItemAffixes(
            isNew: true, group: 0, canBeForged: true, miscAffixCount: 2, totalAffixCount: 2,
            hasPairedOrAlt: false, isLegendary: false, hasIgnoreGlobalShield: false,
            area: "PrisonStart", itemId: "RustySword"));

        Assert.False(TogetherRules.ShouldRerollClientItemAffixes(
            true, 2, true, 2, 2, false, false, false, "Castle", "KingsSpear"));
        // Symmetrical Lance / IgnoreGlobalShield affix / Throne / Observatory / Legendaries must NEVER be wiped.
        Assert.False(TogetherRules.ShouldRerollClientItemAffixes(
            isNew: true, group: 0, canBeForged: true, miscAffixCount: 1, totalAffixCount: 1,
            hasPairedOrAlt: false, isLegendary: false, hasIgnoreGlobalShield: true,
            area: "Throne", itemId: "SymmetricalLance"));
        Assert.False(TogetherRules.ShouldRerollClientItemAffixes(
            isNew: true, group: 0, canBeForged: true, miscAffixCount: 1, totalAffixCount: 1,
            hasPairedOrAlt: false, isLegendary: false, hasIgnoreGlobalShield: false,
            area: "PrisonStart", itemId: "SymmetricalLance"));
        Assert.False(TogetherRules.ShouldRerollClientItemAffixes(
            isNew: true, group: 0, canBeForged: true, miscAffixCount: 2, totalAffixCount: 2,
            hasPairedOrAlt: false, isLegendary: true, hasIgnoreGlobalShield: false,
            area: "StiltVillage", itemId: "BalancedBlade"));
        Assert.False(TogetherRules.ShouldRerollClientItemAffixes(
            isNew: true, group: 0, canBeForged: true, miscAffixCount: 2, totalAffixCount: 2,
            hasPairedOrAlt: false, isLegendary: false, hasIgnoreGlobalShield: false,
            area: "Observatory", itemId: "BroadSword"));
    }

    [Fact]
    public void GameTimeSyncSnapsLargeDriftAndConvergesSmallDriftWithoutJitter()
    {
        // Huge 71s drift snaps immediately.
        Assert.True(TogetherRules.ResolveSyncedGameTime(1184.0, 1255.0, forceSnap: false, out var next1, out var delta1));
        Assert.Equal(1255.0, next1, 3);
        Assert.Equal(71.0, delta1, 3);

        // Backward drift snaps with negative delta so skill cooldowns can adjust cleanly.
        Assert.True(TogetherRules.ResolveSyncedGameTime(150.0, 120.0, forceSnap: false, out var next2, out var delta2));
        Assert.Equal(120.0, next2, 3);
        Assert.Equal(-30.0, delta2, 3);

        // Medium drift (0.40s) converges halfway (0.20s) without visible jitter.
        Assert.True(TogetherRules.ResolveSyncedGameTime(100.0, 100.40, forceSnap: false, out var next3, out var delta3));
        Assert.Equal(100.20, next3, 3);
        Assert.Equal(0.20, delta3, 3);

        // Tiny RTT noise (< 0.15s) does not churn local timer unless forced.
        Assert.False(TogetherRules.ResolveSyncedGameTime(100.0, 100.08, forceSnap: false, out _, out _));
        Assert.True(TogetherRules.ResolveSyncedGameTime(100.0, 100.08, forceSnap: true, out var nextForce, out _));
        Assert.Equal(100.08, nextForce, 3);

        // Invalid values rejected.
        Assert.False(TogetherRules.ResolveSyncedGameTime(100.0, -5.0, forceSnap: true, out _, out _));
        Assert.False(TogetherRules.ResolveSyncedGameTime(100.0, double.NaN, forceSnap: true, out _, out _));
    }

    [Fact]
    public void CanonicalSubLevelBranchTokenIsVisitOrderIndependentAndDistinguishesHouses()
    {
        // Main level always has branch token 0.
        Assert.Equal(0, TogetherRules.ComputeCanonicalSubLevelBranchToken("StiltVillage", false, 300, 150, new[] { "1:start::0:0:20:20" }));

        // Visit order / room enumeration order does not change canonical sublevel identity.
        var houseA1 = TogetherRules.ComputeCanonicalSubLevelBranchToken(
            "StiltVillage", true, 60, 40,
            new[] { "1:Entry::0:0:20:20", "2:EliteRoom::20:0:40:40" });
        var houseA2 = TogetherRules.ComputeCanonicalSubLevelBranchToken(
            "StiltVillage", true, 60, 40,
            new[] { "2:EliteRoom::20:0:40:40", "1:Entry::0:0:20:20" });
        Assert.True(houseA1 > 0);
        Assert.Equal(houseA1, houseA2);

        // Distinct house in same biome gets a distinct canonical branch token.
        var houseB = TogetherRules.ComputeCanonicalSubLevelBranchToken(
            "StiltVillage", true, 52, 36,
            new[] { "1:Entry::0:0:20:20", "3:TreasureRoom::20:0:32:36" });
        Assert.True(houseB > 0);
        Assert.NotEqual(houseA1, houseB);
    }

    [Fact]
    public void BossArenaAutoPullAndClientTryToPreventDeathRulesWorkAcrossBosses()
    {
        // Guest outside boss gate on same boss map -> pull in.
        Assert.True(TogetherRules.ShouldPullGuestIntoBossArena("Bridge", "Bridge", true, false, 432.0, 624.0, 1104.0, 624.0));
        // Wrong map (still in T_Bridge) -> do not pull yet.
        Assert.False(TogetherRules.ShouldPullGuestIntoBossArena("Bridge", "T_Bridge", false, false, 432.0, 624.0, 1104.0, 624.0));
        // Already inside arena -> do not re-pull.
        Assert.False(TogetherRules.ShouldPullGuestIntoBossArena("Bridge", "Bridge", true, true, 432.0, 624.0, 1104.0, 624.0));
        // Already right next to host -> no teleport needed.
        Assert.False(TogetherRules.ShouldPullGuestIntoBossArena("Bridge", "Bridge", true, false, 1080.0, 624.0, 1104.0, 624.0));

        // Client boss tryToPreventDeath rules:
        // During host-confirmed authoritative death, ALL bosses return false so vanilla onDie runs directly.
        foreach (var boss in new[] { "Behemoth", "TimeKeeper", "KingsHand", "DookuBeast", "MamaTick", "Dooku", "Collector" })
        {
            Assert.True(TogetherRules.ShouldSuppressClientBossTryToPreventDeath(boss, isAuthoritativeHostDeath: true, out var retAuth));
            Assert.False(retAuth);
        }

        // Before host death: standard bosses suppress local anonymous GameCinematic (return true, hold life>=1).
        foreach (var boss in new[] { "Behemoth", "TimeKeeper", "KingsHand", "DookuBeast", "MamaTick", "Death", "Queen" })
        {
            Assert.True(TogetherRules.ShouldSuppressClientBossTryToPreventDeath(boss, isAuthoritativeHostDeath: false, out var retPre));
            Assert.True(retPre);
        }

        // Phase-1 Dracula (Dooku) and Collector preserve mid-fight native phase/panacea hooks until authoritative death.
        Assert.False(TogetherRules.ShouldSuppressClientBossTryToPreventDeath("Dooku", isAuthoritativeHostDeath: false, out _));
        Assert.False(TogetherRules.ShouldSuppressClientBossTryToPreventDeath("Collector", isAuthoritativeHostDeath: false, out _));
    }

    [Fact]
    public void Alpha642SyncHooksAndHelpersAreWired()
    {
        var modType = typeof(ModEntry);
        Assert.NotNull(modType.GetMethod("ReceiveBossPull", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(modType.GetMethod("TickPendingBossPull", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(modType.GetMethod("CleanupOrphanedBossDeathCinematicOnClient", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(modType.GetMethod("OnBossDefeatedPostCleanup", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(modType.GetMethod("ComputeCanonicalBranchToken", BindingFlags.NonPublic | BindingFlags.Static));
        Assert.NotNull(modType.GetMethod("BroadcastHostGameTime", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(modType.GetMethod("ReceiveGameTimeSync", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(modType.GetMethod("ReceiveBloodRevive", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(modType.GetMethod("TryTriggerBloodReviveNearest", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(modType.GetMethod("HasAnyScrollActivity", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(typeof(LobbySession).GetMethod("IsBloodRevivePressed", BindingFlags.NonPublic | BindingFlags.Static));
        Assert.NotNull(typeof(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization)
            .GetMethod("OnLevelActivated", BindingFlags.NonPublic | BindingFlags.Static));
        Assert.NotNull(typeof(DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization)
            .GetMethod("HandleClientBossTryToPreventDeath", BindingFlags.NonPublic | BindingFlags.Static));
        Assert.NotNull(typeof(DeadCellsMultiplayerMod.Interaction.InteractionSync)
            .GetMethod("BreakMatchingBreakableGroundsDirectly", BindingFlags.NonPublic | BindingFlags.Static));
    }
}
