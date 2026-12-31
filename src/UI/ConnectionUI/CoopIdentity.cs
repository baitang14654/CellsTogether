using System.Diagnostics;
using System.Globalization;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;

namespace DeadCellsMultiplayerMod
{
    internal static partial class LobbySession
    {
        internal const string ContinueReasonOk = "OK";
        internal static readonly Dictionary<int, RemoteCoopState> _remoteCoopStates = new();
        internal static bool _receivedLaunchPayload;
        internal static bool _receivedNewCoopWorldPrepared;
        internal static bool _pendingNewCoopWorldIdAssigned;
        private sealed record SlotWorld(int Slot,string Root,string World);
        private static SlotWorld? pendingHostWorld;
        private static SlotWorld? activeGuestWorld;

        internal static string? GetGuestWorld(int slot) =>
            _role==NetRole.Client && activeGuestWorld is {} w && w.Slot==slot &&
            string.Equals(w.Root,GetSaveRootPath(),StringComparison.OrdinalIgnoreCase)?w.World:null;

        private static string? GetPendingHostWorld() =>
            _role==NetRole.Host && _pendingNewCoopWorldIdAssigned && pendingHostWorld is {} w &&
            w.Slot==ResolveSaveSlotNumber(null) &&
            string.Equals(w.Root,GetSaveRootPath(),StringComparison.OrdinalIgnoreCase)?w.World:null;

        internal static string? GetAdvertisedCoopWorld() => GetPendingHostWorld() ?? MUser.GetCurrentCoopId();

        internal static void CommitHostNewWorld(int seed)
        {
            if (_role!=NetRole.Host) return;
            PrepareCoopIdentityForPendingLaunch(PendingLaunchAction.NewGame);
            if (GetPendingHostWorld() is not {} world ||
                !MUser.SetCoopId(world,_playerId,seed,targetSlot:ResolveSaveSlotNumber(null),guestOnly:false))
            {
                _log?.Warning("[Together][Save] Could not assign new world to selected local slot");
                return;
            }
            InvalidateLocalContinueSaveStateCache();
            _log?.Information("[Together][Save] Committed new host world UI slot={Slot} index={Index}",
                ResolveSaveSlotNumber(null)+1,ResolveSaveSlotNumber(null));
            SendLaunchModeToRemote();
            SendCoopStateToRemote();
        }
        internal static int _continueSaveCacheSlot = -1;
        internal static long _continueSaveCacheTicks;
        internal static bool _continueSaveCacheValid;
        internal static bool _continueSaveCacheHasSave;
        internal static string _continueSaveCacheReason = ContinueReasonOk;
        internal static string _lastLoggedClientContinueBlockReason = string.Empty;
        internal const double ContinueSaveCacheSeconds = 1.0;

        public static void ReceiveRemoteCoopState(int userId, string? coopId, bool hasContinueSave)
        {
            if (userId <= 0)
                return;

            var normalized = MUser.NormalizeCoopId(coopId);
            lock (Sync)
            {
                _remoteCoopStates[userId] = new RemoteCoopState(normalized, hasContinueSave);
            }

            TryStoreRemoteCoopIdForPendingNewGame();
            RequestLobbyMenuRefresh();
        }

        internal static void ResetRemoteCoopStateLocked()
        {
            _remoteCoopStates.Clear();
            _receivedLaunchPayload = false;
            _receivedNewCoopWorldPrepared = false;
            _pendingNewCoopWorldIdAssigned = false;
            pendingHostWorld=null;
            activeGuestWorld=null;
            ClearLateJoinContext();
            _lastLoggedClientContinueBlockReason = string.Empty;
        }

        internal static void SendCoopStateToRemote()
        {
            var net = NetRef;
            if (net == null || !net.IsAlive)
                return;

            var localCoopId = GetAdvertisedCoopWorld() ?? string.Empty;
            var hasContinueSave = _role==NetRole.Host &&
                string.Equals(MUser.GetCurrentCoopId(),localCoopId,StringComparison.Ordinal) &&
                HasLocalContinueSaveState(out _);

            try
            {
                net.SendCoopState(localCoopId, hasContinueSave);
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to send coop id: {Message}", ex.Message);
            }
        }

        internal static void NotifyMultiplayerSaveSlotChanged()
        {
            InvalidateLocalContinueSaveStateCache();
            ModEntry.CancelResume();
            lock (Sync)
            {
                if (pendingHostWorld?.Slot!=ResolveSaveSlotNumber(null))
                {
                    pendingHostWorld=null;
                    _pendingNewCoopWorldIdAssigned=false;
                }
            }
            TryStoreRemoteCoopIdForPendingNewGame(notify:false);
            _ConnectionUI.RefreshLocalHeroCosmeticsForSaveSlot();
            SendCoopStateToRemote();
            SendLocalCosmeticsToRemote();
            RequestLobbyMenuRefresh();
        }

        internal static void PrepareCoopIdentityForPendingLaunch(PendingLaunchAction action)
        {
            if (_role!=NetRole.Host) return;
            int slot=ResolveSaveSlotNumber(null);
            string root=GetSaveRootPath();
            lock (Sync)
            {
                if (action!=PendingLaunchAction.NewGame)
                {
                    pendingHostWorld=null;
                    _pendingNewCoopWorldIdAssigned=false;
                }
                else if (!_pendingNewCoopWorldIdAssigned || pendingHostWorld is not {} w || w.Slot!=slot ||
                         !string.Equals(w.Root,root,StringComparison.OrdinalIgnoreCase))
                {
                    // A proposed run in the title/confirmation menu must not overwrite a slot.
                    pendingHostWorld=new(slot,root,Guid.NewGuid().ToString("N"));
                    _pendingNewCoopWorldIdAssigned=true;
                }
            }
        }

        internal static void TryStoreRemoteCoopIdForPendingNewGame() =>
            TryStoreRemoteCoopIdForPendingNewGame(notify:true);

        private static void TryStoreRemoteCoopIdForPendingNewGame(bool notify)
        {
            if (_role!=NetRole.Client) return;
            int slot=ResolveSaveSlotNumber(null);
            string root=GetSaveRootPath();
            lock (Sync)
            {
                if (!_remoteCoopStates.TryGetValue(1,out var host) || MUser.NormalizeCoopId(host.CoopId) is not {} world)
                    return;
                if (activeGuestWorld is {} old && old.Slot==slot && old.World==world &&
                    string.Equals(old.Root,root,StringComparison.OrdinalIgnoreCase)) return;
                // The foreign world identifies a guest checkpoint, never the local host index.
                activeGuestWorld=new(slot,root,world);
            }
            InvalidateLocalContinueSaveStateCache();
            if (notify) SendCoopStateToRemote();
        }

        internal static bool CanHostStartContinue(out string reason)
        {
            if (!AllPlayersReady())
            {
                reason = "Not all players ready";
                return false;
            }

            return IsHostContinueCompatible(out reason);
        }

        internal static bool IsHostContinueCompatible(out string reason)
        {
            // Only the selected host slot is load authority. A guest's local file
            // can neither satisfy this check nor block the host's own Continue.
            if(!TryGetLocalContinueReadiness(out var world,out reason))return false;
            if(ModEntry.SavedRoomContent(world) is {} required &&
               !RoomDlc.Covers(NativeWorldContentMask(),required))
            {
                reason="此存档需要全队安装 "+RoomDlc.Describe(required & ~NativeWorldContentMask());
                return false;
            }
            return true;
        }

        internal static bool CanClientAcceptContinueLaunchLocked(out string reason)
        {
            if (!_remoteCoopStates.TryGetValue(1, out var hostState))
            {
                reason = "Host coop id not received";
                return false;
            }

            if (!hostState.HasContinueSave)
            {
                reason = "Host has no continue save";
                return false;
            }

            if (string.IsNullOrWhiteSpace(hostState.CoopId))
            {
                reason = "Host has no coop id";
                return false;
            }

            if (MatchingRunningWorld() is not {CanBootstrap:true} running || running.World!=hostState.CoopId ||
                MatchingRoomResources(running.Seed)==null)
            {
                reason="Waiting for host room resources and layout";
                return false;
            }

            reason = ContinueReasonOk;
            return true;
        }

        internal static bool TryGetLocalContinueReadiness(out string localCoopId, out string reason)
        {
            localCoopId = string.Empty;

            if (!HasLocalContinueSaveState(out reason))
                return false;

            var coopId = MUser.GetCurrentCoopId();
            if (string.IsNullOrWhiteSpace(coopId))
            {
                reason = "No local coop id";
                return false;
            }

            localCoopId = coopId;
            reason = ContinueReasonOk;
            return true;
        }

        internal static bool HasLocalContinueSaveState(out string reason)
        {
            var slot = ResolveCurrentSaveSlotForCache();
            var now = Stopwatch.GetTimestamp();
            lock (Sync)
            {
                if (_continueSaveCacheValid &&
                    _continueSaveCacheSlot == slot &&
                    Stopwatch.GetElapsedTime(_continueSaveCacheTicks, now).TotalSeconds < ContinueSaveCacheSeconds)
                {
                    reason = _continueSaveCacheReason;
                    return _continueSaveCacheHasSave;
                }
            }

            var hasSave = ReadLocalContinueSaveState(out reason);
            lock (Sync)
            {
                _continueSaveCacheSlot = slot;
                _continueSaveCacheTicks = now;
                _continueSaveCacheValid = true;
                _continueSaveCacheHasSave = hasSave;
                _continueSaveCacheReason = reason;
            }

            return hasSave;
        }

        internal static bool ReadLocalContinueSaveState(out string reason)
        {
            try
            {
                if (_role==NetRole.Client)
                {
                    reason="Only the host room can be continued";
                    return false;
                }
                var relativePath = GetMultiplayerSaveRelativeFilePath(null);
                if (!dc.tool.File.Class.exists.Invoke(MakeHLString(relativePath)))
                {
                    reason = "No continue save";
                    return false;
                }

                // Lobby readiness only needs to know whether a local continue file exists.
                // Do NOT deserialize the live Dead Cells save here. Repeated Save.readSave calls
                // from the lobby can instantiate engine-owned cooldown/reference graphs and, on
                // some saves, fatally cross-cast CdInst/Cooldown before the player even presses
                // Continue. Vanilla remains responsible for the real load when Continue is chosen.
                reason = ContinueReasonOk;
                return true;
            }
            catch (Exception ex)
            {
                reason = "No continue save";
                _log?.Warning("[NetMod] Failed to check multiplayer continue save presence: {Message}", ex.Message);
                return false;
            }
        }

        internal static void InvalidateLocalContinueSaveStateCache()
        {
            lock (Sync)
            {
                _continueSaveCacheValid = false;
                _continueSaveCacheSlot = -1;
                _continueSaveCacheTicks = 0;
                _continueSaveCacheHasSave = false;
                _continueSaveCacheReason = ContinueReasonOk;
            }
        }

        internal static int ResolveCurrentSaveSlotForCache() => ResolveSaveSlotNumber(null);

        internal static void LogClientContinueBlockReasonLocked(string reason)
        {
            if (string.Equals(_lastLoggedClientContinueBlockReason, reason, StringComparison.Ordinal))
                return;

            _lastLoggedClientContinueBlockReason = reason;
            _log?.Warning("[NetMod] Continue Coop blocked on client: {Reason}", reason);
        }

        internal static string GetRemoteHostIdentity()
        {
            if (_steamHostSteamId != 0UL)
                return _steamHostSteamId.ToString(CultureInfo.InvariantCulture);

            return string.IsNullOrWhiteSpace(_remoteUsername)
                ? "host"
                : _remoteUsername.Trim();
        }

        internal readonly struct RemoteCoopState
        {
            public readonly string? CoopId;
            public readonly bool HasContinueSave;

            public RemoteCoopState(string? coopId, bool hasContinueSave)
            {
                CoopId = coopId;
                HasContinueSave = hasContinueSave;
            }
        }
    }
}
