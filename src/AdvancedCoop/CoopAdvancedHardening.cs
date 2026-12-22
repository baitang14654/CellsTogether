using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using dc;
using dc.en;
using dc.hl.types;
using dc.pr;
using dc.tool;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using ModCore.Events.Interfaces.Game.Hero;
using ModCore.Utilities;
using Serilog;

namespace DeadCellsMultiplayerMod.AdvancedCoop;

/// <summary>
/// Lobby heartbeat and permanent unlock progression layer on top of the multiplayer base.
/// This is not enemy/mob sync — combat entities are owned by <c>MobsSynchronization</c>.
/// It deliberately avoids constructing fake heroes/items during HeroInit.
/// </summary>
public sealed class CoopAdvancedHardening :
    IEventReceiver,
    IOnAdvancedModuleInitializing,
    IOnFrameUpdate,
    IOnHeroUpdate
{
    private static ILogger? _log;
    private static long _nextLobbyHeartbeatTicks;
    private static long _nextHudStatusTicks;
    private static int _lastKnownRemoteCount = -1;
    private static bool _wasConnected;
    private static NetNode? _hudSessionNet;
    private static bool _connectedHudMessageShown;

    private const double LobbyHeartbeatSeconds = 0.50;
    private const double HudStatusSeconds = 3.00;

    public CoopAdvancedHardening(ModEntry entry)
    {
        _log = entry.Logger;
        EventSystem.AddReceiver(this);
    }

    void IOnAdvancedModuleInitializing.OnAdvancedModuleInitializing(ModEntry entry)
    {
        _log = entry.Logger;
        entry.Logger.Information("\x1b[32m[[CoopAdvancedHardening] Initializing advanced co-op hardening...]\x1b[0m ");
    }

    void IOnFrameUpdate.OnFrameUpdate(double dt)
    {
        var net = LobbySession.NetRef;
        if (net == null || !net.IsAlive)
        {
            _wasConnected = false;
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (_nextLobbyHeartbeatTicks == 0 || now >= _nextLobbyHeartbeatTicks)
        {
            _nextLobbyHeartbeatTicks = now + SecondsToTicks(LobbyHeartbeatSeconds);
            SendLobbyHeartbeat(net);
            LobbySession.RefreshRoomStatusMenuIfVisible();
        }

        if (_nextHudStatusTicks == 0 || now >= _nextHudStatusTicks)
        {
            _nextHudStatusTicks = now + SecondsToTicks(HudStatusSeconds);
            PushConnectionHudStatus(net);
        }
    }

    void IOnHeroUpdate.OnHeroUpdate(double dt)
    {

    }

    private static long SecondsToTicks(double seconds) => (long)(Stopwatch.Frequency * seconds);

    private static void SendLobbyHeartbeat(NetNode net)
    {
        try
        {
            var level = ModEntry.me?._level?.map?.id?.ToString() ?? ModEntry.Instance?.levelId ?? string.Empty;
            var seed = LobbySession.TryGetKnownSeed(out var knownSeed) ? knownSeed : 0;
            net.SendLobbyState(LobbySession.Username, level, seed, string.Empty);
        }
        catch (Exception ex)
        {
            _log?.Warning("[CoopAdvanced] Lobby heartbeat failed: {Message}", ex.Message);
        }
    }

    private static void PushConnectionHudStatus(NetNode net)
    {
        try
        {
            if (!ReferenceEquals(_hudSessionNet, net))
            {
                _hudSessionNet = net;
                _connectedHudMessageShown = false;
                _lastKnownRemoteCount = -1;
                _wasConnected = false;
            }

            var connected = net.HasRemote;
            var remoteCount = net.IsHost ? NetNode.ConnectedClientCount : (connected ? 1 : 0);
            if (connected == _wasConnected && remoteCount == _lastKnownRemoteCount)
                return;

            var previousRemoteCount = _lastKnownRemoteCount;
            _wasConnected = connected;
            _lastKnownRemoteCount = remoteCount;
            if (connected)
            {
                // HasRemote can briefly flap while changing levels or while Steam renegotiates its
                // P2P route. Treat the notification as session state, not a heartbeat, so chat is
                // never flooded with repeated "connected" messages during an otherwise healthy run.
                if (!_connectedHudMessageShown || (net.IsHost && remoteCount > System.Math.Max(0, previousRemoteCount)))
                {
                    var status = net.IsHost
                        ? string.Format(CultureInfo.CurrentCulture, LobbySession.Localize("Co-op: {0} friend(s) connected"), remoteCount)
                        : LobbySession.Localize("Co-op: connected to host");
                    MultiplayerUI.PushSystemMessage(status, 4.0, 1.0);
                    _connectedHudMessageShown = true;
                }
            }
        }
        catch
        {
        }
    }

    public static void ReceiveLobbyState(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return;

        // Live-room heartbeat only. Username updates are applied when the value actually changes
        // (ReceiveRemoteUsername is change-gated) so this path must not spam logs/UI refreshes.
        try
        {
            var parts = payload.Split('|');
            var nameIndex = parts.Length >= 2 ? 1 : 0;
            if (parts.Length > nameIndex && !string.IsNullOrWhiteSpace(parts[nameIndex]))
            {
                var name = parts[nameIndex].Trim();
                if (name.Length > 64)
                    name = name[..64];
                LobbySession.ReceiveRemoteUsername(name);
            }
        }
        catch (Exception ex)
        {
            _log?.Warning("[CoopAdvanced] Lobby state parse failed: {Message}", ex.Message);
        }
    }

    internal static void ResetSessionState()
    {
        _nextLobbyHeartbeatTicks = 0;
        _nextHudStatusTicks = 0;
        _lastKnownRemoteCount = -1;
        _wasConnected = false;
        _hudSessionNet = null;
        _connectedHudMessageShown = false;
    }

    internal static User? GetUser()
    {
        if (!LobbySession._inActualRun)
        {
            try { if (LobbySession.GetTitleScreen()?.user is {} titleUser) return titleUser; } catch { }
        }
        try { if (ModEntry.me?._level?.game?.user != null) return ModEntry.me._level.game.user; } catch { }
        try { if (ModEntry.Instance?.game?.user != null) return ModEntry.Instance.game.user; } catch { }
        try { if (dc.pr.Game.Class.ME?.user != null) return dc.pr.Game.Class.ME.user; } catch { }
        try { if (dc.Main.Class.ME?.user != null) return dc.Main.Class.ME.user; } catch { }
        return null;
    }

}
