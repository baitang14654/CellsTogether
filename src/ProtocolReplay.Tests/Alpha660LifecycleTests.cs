using DeadCellsMultiplayerMod.PortableCore;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public class Alpha660LifecycleTests
{
    [Fact]
    public void MissingClientIdentityIsNotZeroBinding()
    {
        var known = new Dictionary<int, int>();
        bool found = known.TryGetValue(42, out var id);
        Assert.False(found);
        Assert.Equal(0, id);
        Assert.Equal(MobRegistration.AwaitHost, MobIdentity.Registration(found,id,true,true));
        Assert.Equal(MobRegistration.Reject, MobIdentity.Registration(found,id,false,true));
        Assert.Equal(MobRegistration.Reject, MobIdentity.Registration(true,17,true,false));
        Assert.Equal(MobRegistration.Bound, MobIdentity.Registration(true,17,true,true));
        Assert.Equal(MobRegistration.Bound, MobIdentity.Registration(true,17,false,true));
        Assert.Equal(MobRegistration.AwaitHost, MobIdentity.Registration(false,17,true,true));
        Assert.Equal(MobRegistration.Reject, MobIdentity.Registration(true,0,false,true));
    }

    [Fact]
    public void NativeIdentityRequiresTwoMatchingNonzeroPointers()
    {
        Assert.True(MobIdentity.SameNative(14,14));
        Assert.False(MobIdentity.SameNative(14,15));
        Assert.False(MobIdentity.SameNative(0,0));
        Assert.False(MobIdentity.SameNative(14,0));
    }

    [Fact]
    public void CancellationRetainsEarlierScrollReceipts()
    {
        var ledger=new ScrollLedger();
        Assert.True(ledger.Finish(1,"a"));
        Assert.True(ledger.Open(2,"b"));
        ledger.CancelActive();
        Assert.Equal(1,ledger.Receipt("a"));
        Assert.False(ledger.Finish(2,"b"));
        Assert.False(ledger.Open(3,"a"));
        Assert.True(ledger.Open(3,"b"));
    }

    [Fact]
    public void SameCellKeysStaySeparateAcrossSaveAndReplay()
    {
        var ledger=new WorldPickups();
        var first=new WorldPickups.Receipt("room","key",1,2,"CastleKey",4);
        var second=first with {Kind="VillageKey",Ticket=5};
        Assert.True(ledger.Observe(first));
        Assert.True(ledger.Observe(first));
        Assert.False(ledger.Observe(first with {Ticket=5}));
        Assert.Equal(first,ledger.Get("room","key",1,2));
        Assert.True(ledger.Commit(second));
        var copy=new WorldPickups();
        copy.Restore(ledger.Capture());
        Assert.Null(copy.Get("room","key",1,2));
        Assert.Equal(first,copy.Get("room","key",1,2,first.Kind));
        Assert.Equal(second,copy.Get("room","key",1,2,second.Kind));
        Assert.False(copy.Commit(second));
    }

    [Fact]
    public void PickupReplayIncludesEveryReceiptThenWraps()
    {
        var ledger=new WorldPickups();
        for(int i=1;i<=321;i++)Assert.True(ledger.Commit(new("room","key",i,0,"CastleKey",i)));
        Assert.True(ledger.Commit(new("other","key",1,1,"CastleKey",322)));
        int offset=0;
        var all=new List<int>();
        for(int i=0;i<3;i++)all.AddRange(ledger.NextPage("room",ref offset).Select(r=>r.Ticket));
        Assert.Equal(Enumerable.Range(1,321),all);
        Assert.Equal(1,ledger.NextPage("room",ref offset)[0].Ticket);
    }

    [Fact]
    public void UnrelatedOpcodeCannotDisplacePendingBook()
    {
        ProgressPages pages=new();
        Assert.Null(pages.Read("book|1|0|2|A".Split('|')));
        Assert.Null(pages.Read("other|9|0|1|X".Split('|')));
        Assert.Equal("AB",pages.Read("book|1|1|2|B".Split('|')));
        Assert.Empty(ProgressPages.Encode("a",0));
    }

    [Fact]
    public void NativeSlotGuardProtectsGuestWithoutBreakingMenuOperations()
    {
        Assert.False(PersonalSaveBoundary.CanWriteNativeSlot(1,true,false,null,false,false,true));
        Assert.False(PersonalSaveBoundary.CanWriteNativeSlot(1,true,false,1,false,true,false));
        Assert.False(PersonalSaveBoundary.CanWriteNativeSlot(1,true,false,1,true,false,false));
        Assert.False(PersonalSaveBoundary.CanWriteNativeSlot(1,true,false,2,false,false,false));
        Assert.True(PersonalSaveBoundary.CanWriteNativeSlot(1,true,true,null,false,false,false));
        Assert.False(PersonalSaveBoundary.CanWriteNativeSlot(1,false,true,null,false,false,false));
        Assert.True(PersonalSaveBoundary.CanWriteNativeSlot(1,false,false,1,false,false,false));
    }

    [Fact]
    public void OversizedBatchCountsBothSkippedAndEvictedPackets()
    {
        var queue=new NetNode.PendingQueue<int>(3);
        queue.AddBounded(1);
        queue.AppendBounded([2,3,4,5,6]);
        Assert.Equal(3,queue.DroppedCount);
        queue.AddBounded(7);
        Assert.Equal(4,queue.DroppedCount);
        Assert.True(queue.TryConsume(out var last));
        Assert.Equal(new[]{5,6,7},last);
        Assert.False(queue.TryConsume(out _));
    }

    [Theory]
    [InlineData("book")]
    [InlineData("wpage")]
    [InlineData("mobBranch|35|abdced1122334455")]
    [InlineData("roster|room|35")]
    [InlineData("restore|35|2")]
    public void EverySnapshotEnvelopeUsesTheSameFourFieldBody(string header)
    {
        string command=header.Split('|')[0], payload=new string('x',401);
        var pages=ProgressPages.Encode(payload,7,header).ToArray();
        Assert.Equal(header+"|7|1|2|x",pages[1]);
        var receiver=new ProgressPages();
        Assert.Null(receiver.Read(pages[1].Split('|'),command));
        Assert.Null(receiver.Read(pages[0].Split('|'),command=="book"?"wpage":"book"));
        Assert.Equal(payload,receiver.Read(pages[0].Split('|'),command));
        Assert.Null(receiver.Read(pages[0].Split('|'),command));
    }

    [Fact]
    public void InvalidMapNeverPublishesPartialMetadata()
    {
        string request=Guid.NewGuid().ToString("N");
        var data=new byte[96];
        Assert.Null(SavedMapPacket.Pack("invalid","Castle",2,7,data));
        Assert.Null(SavedMapPacket.Pack(request,"Castle|Other",2,7,data));
        var parts=SavedMapPacket.Pack(request,"Castle",2,7,data)!.Split('|');
        parts[5]=new string('0',64);
        Assert.Null(SavedMapPacket.Unpack(string.Join('|',parts),request,"Castle",out int maps,out int seed));
        Assert.Equal(0,maps);
        Assert.Equal(0,seed);
    }

    [Fact]
    public void KeySettlementRetriesOnPreAwardThrowOrAsyncCancelAndCommitsOnMutation()
    {
        var ledger = new WorldPickups();
        Assert.True(ledger.TryBeginInFlight("room", "key", 10, 20, "CastleKey", 1));
        Assert.True(ledger.IsInFlight("room", "key", 10, 20, "CastleKey"));
        Assert.False(ledger.TryBeginInFlight("room", "key", 10, 20, "CastleKey", 2));
        Assert.Equal(1, ledger.InFlightCount);

        string[] stocks = ["CastleKey", "VillageKey"];
        int[] before = [0, 0];
        int[] unchanged = [0, 0];
        int[] unrelated = [0, 1];
        int[] awarded = [1, 0];

        Assert.False(WorldPickups.HasKeyPickupBagMutation("CastleKey", stocks, before, unchanged));
        Assert.False(WorldPickups.HasKeyPickupBagMutation("CastleKey", stocks, before, unrelated));
        Assert.True(WorldPickups.HasKeyPickupBagMutation("CastleKey", stocks, before, awarded));

        // Throw before native award leaves no mutation -> Retry (caller cancels in-flight, no receipt).
        Assert.Equal(KeySettlementOutcome.Retry,
            WorldPickups.ClassifyKeySettlement(threw: true, callbackInvoked: false, callbackPicked: false, bagMutated: false, sourceDestroyed: false, hasAsyncCallback: false));
        // Throw AFTER native award already mutated the bag -> Commit (no double award).
        Assert.Equal(KeySettlementOutcome.Commit,
            WorldPickups.ClassifyKeySettlement(threw: true, callbackInvoked: false, callbackPicked: false, bagMutated: true, sourceDestroyed: false, hasAsyncCallback: false));
        // Async callback pending before user decision -> Pending.
        Assert.Equal(KeySettlementOutcome.Pending,
            WorldPickups.ClassifyKeySettlement(threw: false, callbackInvoked: false, callbackPicked: false, bagMutated: false, sourceDestroyed: false, hasAsyncCallback: true));
        // Async cancel (#18933 PC5 picked==false) -> Retry, never durable receipt.
        Assert.Equal(KeySettlementOutcome.Retry,
            WorldPickups.ClassifyKeySettlement(threw: false, callbackInvoked: true, callbackPicked: false, bagMutated: false, sourceDestroyed: false, hasAsyncCallback: true));
        // Async accept (#18933 PC10 picked==true) -> Commit.
        Assert.Equal(KeySettlementOutcome.Commit,
            WorldPickups.ClassifyKeySettlement(threw: false, callbackInvoked: true, callbackPicked: true, bagMutated: true, sourceDestroyed: true, hasAsyncCallback: true));

        ledger.CancelInFlight("room", "key", 10, 20, "CastleKey");
        Assert.False(ledger.IsInFlight("room", "key", 10, 20, "CastleKey"));
        Assert.True(ledger.TryBeginInFlight("room", "key", 10, 20, "CastleKey", 3));
        Assert.True(ledger.Commit(new WorldPickups.Receipt("room", "key", 10, 20, "CastleKey", 3)));
        Assert.False(ledger.IsInFlight("room", "key", 10, 20, "CastleKey"));
    }

    [Fact]
    public void KeyBagMutationRecognizesTridentAndStsCompositeTransforms()
    {
        // #2011 PC1135-1195: 4th TridentMapQuarter consumes quarters and grants TridentMap.
        Assert.True(WorldPickups.IsRelatedKeyStock("TridentMapQuarter", "TridentMap"));
        Assert.True(WorldPickups.HasKeyPickupBagMutation("TridentMapQuarter",
            ["TridentMapQuarter", "TridentMap"], [3, 0], [0, 1]));

        // #2011 PC1124-1134: TridentKey removes TridentMap and grants TridentKey.
        Assert.True(WorldPickups.IsRelatedKeyStock("TridentKey", "TridentMap"));
        Assert.True(WorldPickups.HasKeyPickupBagMutation("TridentKey",
            ["TridentKey", "TridentMap"], [0, 1], [1, 0]));

        // #2009 PC155-169: 3rd STS key triggers unlock and removes all three STS keys.
        Assert.True(WorldPickups.IsRelatedKeyStock("STSMerchantKey", "STSAltarKey"));
        Assert.True(WorldPickups.HasKeyPickupBagMutation("STSMerchantKey",
            ["STSAltarKey", "STSEliteKey", "STSMerchantKey"], [1, 1, 0], [0, 0, 0]));
    }

    [Fact]
    public void LegacySideRecoveryDeduplicatesIdenticalPairsAndRejectsAmbiguousSameNameSeeds()
    {
        // Duplicate portal + subLevel (or multi-part same seed) collapses cleanly to 1 entry.
        Assert.True(NativeWorldRecipe.TrySelectLegacySides("PrisonStart",
            [("PrisonStart", 100), ("Challenge", 501), ("Challenge", 501)],
            out var single));
        Assert.Single(single);
        Assert.Equal(("Challenge", 501), single[0]);

        // Two distinct side maps sharing the same name with different seeds must be refused.
        Assert.False(NativeWorldRecipe.TrySelectLegacySides("PrisonStart",
            [("Challenge", 501), ("Challenge", 502)],
            out var ambiguous));
        Assert.Empty(ambiguous);

        // More than 8 distinct side maps are refused.
        var tooMany = Enumerable.Range(1, 9).Select(i => ($"Side_{i}", 1000 + i));
        Assert.False(NativeWorldRecipe.TrySelectLegacySides("PrisonStart", tooMany, out var overflow));
        Assert.Empty(overflow);
    }

    [Fact]
    public void GuestSlotProtectionSurvivesDisconnectCountdownWhileKeepingMenuOpsOpen()
    {
        // Connected client in run -> blocked.
        Assert.True(PersonalSaveBoundary.IsGuestRunActive(inActualRun: true, roleIsClient: true, liveClientNet: true, disconnectCountdownActive: false, liveBorrowedGuestGame: false));
        // Host disconnected mid-run: role flipped to None & NetRef=null, countdown + borrowed Game still active -> STILL blocked.
        var disconnectedGuest = PersonalSaveBoundary.IsGuestRunActive(inActualRun: false, roleIsClient: false, liveClientNet: false, disconnectCountdownActive: true, liveBorrowedGuestGame: true);
        Assert.True(disconnectedGuest);
        Assert.False(PersonalSaveBoundary.CanWriteNativeSlot(0, direct: true, listing: false, bound: null, readOnly: false, scopedClient: false, guestInRun: disconnectedGuest));

        // Client in waiting menu (not in run) -> explicit menu delete/import remain allowed.
        var clientInMenu = PersonalSaveBoundary.IsGuestRunActive(inActualRun: false, roleIsClient: true, liveClientNet: true, disconnectCountdownActive: false, liveBorrowedGuestGame: false);
        Assert.False(clientInMenu);
        Assert.True(PersonalSaveBoundary.CanWriteNativeSlot(2, direct: true, listing: true, bound: null, readOnly: false, scopedClient: false, guestInRun: clientInMenu));
        Assert.True(PersonalSaveBoundary.CanWriteNativeSlot(2, direct: true, listing: false, bound: null, readOnly: false, scopedClient: false, guestInRun: clientInMenu));
    }

    [Fact]
    public void SameCellExitSelectionPrefersExactDestinationAndPortalIdentity()
    {
        var sameCell = new ExitCandidateInfo[]
        {
            new(0, "PrisonDepths", IsAvailable: true, IsInteractive: true, IsPortal: false, PortalSeed: null, PortalLayout: 0),
            new(1, "SewerDepths", IsAvailable: true, IsInteractive: true, IsPortal: false, PortalSeed: null, PortalLayout: 0),
            new(2, "Challenge", IsAvailable: false, IsInteractive: false, IsPortal: true, PortalSeed: 700, PortalLayout: 0xAAUL),
            new(3, "Challenge", IsAvailable: true, IsInteractive: true, IsPortal: true, PortalSeed: 701, PortalLayout: 0xBBUL),
        };

        Assert.Equal(1, ExitCandidateSelection.SelectIndex(sameCell, requiredDestination: "SewerDepths"));
        Assert.Equal(2, ExitCandidateSelection.SelectIndex(sameCell, requiredDestination: "Challenge", expectedPortalSeed: 700, expectedPortalLayout: 0xAAUL));
        Assert.Equal(3, ExitCandidateSelection.SelectIndex(sameCell, requiredDestination: "Challenge", expectedPortalSeed: 701, expectedPortalLayout: 0xBBUL));
        Assert.Equal(-1, ExitCandidateSelection.SelectIndex(sameCell, requiredDestination: "Challenge", expectedPortalSeed: 701, expectedPortalLayout: 0xCCUL));

        // Unfiltered selection prefers available interactive exit over unavailable trigger on same tile.
        var mixed = new ExitCandidateInfo[]
        {
            new(0, "DookuArena", IsAvailable: false, IsInteractive: false, IsPortal: false, PortalSeed: null, PortalLayout: 0),
            new(1, "StiltVillage", IsAvailable: true, IsInteractive: true, IsPortal: false, PortalSeed: null, PortalLayout: 0),
        };
        Assert.Equal(1, ExitCandidateSelection.SelectIndex(mixed));
    }

    [Fact]
    public void HostIgnoresClientMobEventDieAndDisconnectClearsTransportAndRecipeCaches()
    {
        using var log = new Serilog.LoggerConfiguration().CreateLogger();
        using var host = NetNode.CreateHost(log, new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var core = typeof(NetNode).GetMethod("TryHandleMobTrafficLineCore", flags)!;

        // Client-origin MOBEVENT die must neither enqueue a death nor forward to other clients.
        var args = new object?[] { "MOBEVENT|12,100,200,1,Zombie§die", 2, true, null };
        Assert.True((bool)core.Invoke(host, args)!);
        Assert.Null(args[3]);
        Assert.False(host.TryConsumeMobDies(out _));

        // Client-origin MOBEVENT hit is still accepted on host.
        var hitArgs = new object?[] { "MOBEVENT|12,100,200,1,Zombie§hit|10", 2, true, null };
        Assert.True((bool)core.Invoke(host, hitArgs)!);
        Assert.True(host.TryConsumeMobHits(out var hits));
        Assert.Single(hits);

        // Dispose clears together transport, travel packet, and world recipe caches.
        var recipe = new NativeWorldRecipe("room", 1, 100, 100, "PrisonStart", 200, 1234UL, 5,
            new string('a', 64), 42.0, 0, false, [], [], new(), new());
        host.PublishNativeWorldRecipe(recipe);
        Assert.NotNull(host.GetNativeWorldRecipe("room", 100, "PrisonStart"));
        typeof(NetNode).GetField("travelPacket", flags)!.SetValue(host, "cached-map");
        host.Dispose();
        Assert.Null(host.GetNativeWorldRecipe("room", 100, "PrisonStart"));
        Assert.Null(host.TakeTravelPacket());
    }
}
