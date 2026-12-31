namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    /// <summary>
    /// Per-frame incoming network consume for mob sync. Keep this synchronous: async state machines and
    /// <c>Task.Yield()</c> in the frame path create avoidable scheduler churn and sync-over-async stalls.
    /// </summary>
    public partial class MobsSynchronization
    {
        private static void RunHostIncomingFrameConsume(NetNode net)
        {
            if (!IsIncomingMobIdentityReady())
                return;

            ConsumeIncomingClientMobStates(net);
            ConsumeIncomingMobDraws(net);
            ConsumeIncomingMobDies(net);
            ConsumeIncomingMobHits(net);
        }

        private static void RunClientIncomingFrameConsume(NetNode net)
        {
            if (!IsIncomingMobIdentityReady())
                return;

#if TOGETHER_QA
            QaDelayAfterBurst();
#endif
            // Bind NetIds from the host spawn table before applying state/move/die packets.
            ConsumeIncomingMobRegistry(net);
            ConsumeIncomingMobDies(net);
            var snapshot=ConsumeIncomingHostMobStates(net);
            try
            {
                ConsumeIncomingHostMobMoves(net);
                AdvanceDormantReplicaPlacement();
                ConsumeIncomingHostMobAttacks(net,snapshot);
            }
            finally{snapshot?.Apply();}
            RetrySummonRegistry(net);
            RetryPendingClientBossAttacks();
            FlushFlyingHardyDeaths(net);
            FlushFlyingHardyZeros(net);
            ConsumeIncomingMobHits(net);
            ProcessClientKillOwnerTimeouts();

            // After all authoritative packets for this frame have been applied, complete any boss
            // death the packets alone could not finish (unresolved MOBDIE, stranded zero-life boss).
            ProcessClientBossDeathWatchdog();

            lock (Sync)
            {
                FlushClientDiagPerfLocked();
            }
        }
    }
}
