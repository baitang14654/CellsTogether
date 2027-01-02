using dc;
using dc.en;
using dc.en.mob;
using dc.h2d;
using dc.hxd;
using dc.libs._Cooldown;
using dc.pr;
using dc.tool;
using dc.ui;
using dc.ui.hud;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Utilities;
using Serilog;
using Cooldown = CooldownHelper.Cooldown;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using ModCore.Events.Interfaces.Game.Hero;

namespace DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI
{

    public partial class MultiplayerUI :
        IEventReceiver,
        IOnAdvancedModuleInitializing,
        IOnHeroUpdate
    {
        private sealed class LifeSlot
        {
            public int SlotIndex { get; }
            public int RemoteId { get; set; }
            public dc.ui.hud.LifeBar LifeBar { get; }
            public FlowBox Container { get; }
            public dc.h2d.Object LabelBox { get; }
            public Graphics? ChipGraphics { get; set; }
            public dc.ui.Text? LabelText { get; set; }
            public dc.ui.Text? StatusText { get; set; }
            public dc.ui.Text? TagText { get; set; }
            internal DisplayStamp Display;
            public string? LastLabel { get; set; }
            public string? LastStatus { get; set; }
            public string? LastTag { get; set; }
            public int LastTagColor { get; set; }
            public int LastLife { get; set; } = int.MinValue;
            public int LastMaxLife { get; set; } = int.MinValue;
            public int LastLif { get; set; } = int.MinValue;
            public int LastBonusLife { get; set; } = int.MinValue;
            public int LastRecover { get; set; } = int.MinValue;
            public int LastCurse { get; set; } = int.MinValue;
            public double TrailRatio { get; set; } = -1.0;
            public double LastDrawnTrailRatio { get; set; } = -1.0;
            public bool LastIsHost { get; set; }

            public LifeSlot(int slotIndex, dc.ui.hud.LifeBar lifeBar, FlowBox container, dc.h2d.Object labelBox)
            {
                SlotIndex = slotIndex;
                LifeBar = lifeBar;
                Container = container;
                LabelBox = labelBox;
            }
        }

        private ModEntry mod { get; set; }
        private dc.h2d.Flow toplib { get; set; } = null!;
        public static dc.h2d.Flow flowContainer = null!;
        private static NetNode? _net;
        private NetNode? _boundNet;
        public int SlotIndex { get; set; }

        private LifeSlot?[] _slots = System.Array.Empty<LifeSlot?>();
        private bool[] _slotActive = System.Array.Empty<bool>();
        private HUD? _hud;
        private long _hudReadyAfterTicks;

        private int lastLife = 0;
        private int lastMaxLife = 0;
        private int lastBonusLife;
        private int _lastHostConnectedClientCount = -1;
        private long nextHealthRefresh;

        // Throttle: KingLifeUpdate is hooked on updateLifeBar AND called from OnHeroUpdate, so
        // without this it ran twice per frame during combat. ~33ms keeps HUD response invisible.
        private long _lastKingLifeUpdateTicks;
        private static readonly long KingLifeUpdateMinIntervalTicks =
            System.Diagnostics.Stopwatch.Frequency / 30;

        private static MultiplayerUI? _instance;

        // Rewritten Gothic Tactical Party Card layout (panel-local units).
        private const double PlateTotalW = 258.0;
        private const double PlateTotalH = 48.0;
        private const double CrestX = 7.0;
        private const double CrestY = 7.0;
        private const double CrestSize = 34.0;
        private const double ContentX = 48.0;
        private const double PartyBarX = 48.0;
        private const double PartyBarY = 26.0;
        private const double PartyBarW = 202.0;
        private const double PartyBarH = 14.0;
        private const int PartyBarSegments = 4;


        public MultiplayerUI(ModEntry Entry, int slotIndex = 0)
        {
            mod = Entry;
            SlotIndex = slotIndex;
            _instance = this;
            EventSystem.AddReceiver(this);
        }

        void IOnAdvancedModuleInitializing.OnAdvancedModuleInitializing(ModEntry entry)
        {

            entry.Logger.Information("\x1b[32m[[ModEntry.MultiplayerUI] Initializing MultiplayerUI...]\x1b[0m ");
            Hook_HUD.initHero += Hook_HUD_initking;
            Hook_Hero.updateLifeBar += Hook_Hero_kinglifupdate;
        }

        private void Hook_HUD_initking(Hook_HUD.orig_initHero orig, HUD self)
        {
            // The custom plate is owned by a vanilla FlowBox, so old HUD disposal owns its
            // render lifecycle. Drop our references before initializing the replacement HUD.
            try { ClearSlots(); } catch { }

            orig(self);

            _hud = self;
            int slotCount = NetNode.MaxClientSlots;
            _slots = new LifeSlot?[slotCount];
            _slotActive = new bool[slotCount];

            // Remote HP is already cached during a level transition. Do not create font-backed
            // custom labels from inside Game.loadMainLevel; wait until the new HUD has settled.
            _hudReadyAfterTicks = System.Diagnostics.Stopwatch.GetTimestamp()
                + (long)(System.Diagnostics.Stopwatch.Frequency * 1.5);
        }
        public bool CanUseJumpHit()
        {
            try
            {
                var fastCheck = ModEntry.me?.cd?.fastCheck;
                if (fastCheck == null)
                    return false;

                int key = Cooldown.Encode(Cooldown.Keys.JUMP_HIT);
                return !fastCheck.exists(key);
            }
            catch { return false; }
        }
        public void Debugkeys()
        {
            // Developer spawn/perk/cooldown hotkeys are intentionally disabled in production.
            // They previously wrote directly into engine-owned fastCheck maps and constructed
            // runtime perk items during combat, both of which can poison Hashlink state.
        }
        private void Hook_Hero_kinglifupdate(Hook_Hero.orig_updateLifeBar orig, Hero self)
        {
            orig(self);
            KingLifeUpdate(self);
        }

        private dc.libs.Process process()
        {
            bool? titleLib = null;
            return new TitleScreen(titleLib);
        }

        public void KingLifeUpdate(Hero self)
        {
            // A late update from a previous floor must not publish under the new hero's seat
            // or eat its refresh interval. Allow the network teardown below even without a hero.
            if (ModEntry._net != null && (!ModEntry.SameNativeProxy(self, ModEntry.me) || self.destroyed))
                return;

            // Driven from both Hook_Hero.updateLifeBar and OnHeroUpdate — in combat that is two
            // full passes per frame (snapshot lock, label Trim/allocations, percent formatting per
            // slot). One pass per rendered frame is enough; HP changes are picked up by the next
            // frame at worst.
            var nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            if (nowTicks - _lastKingLifeUpdateTicks < KingLifeUpdateMinIntervalTicks)
                return;
            _lastKingLifeUpdateTicks = nowTicks;

            _net = ModEntry._net;
            var net = _net;
            if (net == null)
            {
                if (_boundNet != null)
                {
                    _boundNet = null;
                    lastLife = int.MinValue;
                    lastMaxLife = int.MinValue;
                    _lastHostConnectedClientCount = -1;
                    ClearSlots();
                }
                return;
            }

            if (!ReferenceEquals(_boundNet, net))
            {
                _boundNet = net;
                lastLife = int.MinValue;
                lastMaxLife = int.MinValue;
                _lastHostConnectedClientCount = -1;
                ClearSlots();
            }

            if (net.IsHost)
            {
                var connectedClients = NetNode.ConnectedClientCount;
                if (connectedClients != _lastHostConnectedClientCount)
                {
                    _lastHostConnectedClientCount = connectedClients;
                    lastLife = int.MinValue;
                    lastMaxLife = int.MinValue;
                }
            }
            else
            {
                _lastHostConnectedClientCount = -1;
            }


            // An unreliable HP change can be the last packet before a quiet period.
            // Refresh once shortly after the latest change, then use the idle cadence.
            var life = self.life;
            var maxLife = self.maxLife;
            var bonusLife = self.bonusLife;
            bool changed = lastLife != life || lastMaxLife != maxLife || lastBonusLife != bonusLife;
            if (changed || nowTicks >= nextHealthRefresh)
            {
                net.SendHP(life, maxLife, life, bonusLife, self.radius);
                long frequency = System.Diagnostics.Stopwatch.Frequency;
                nextHealthRefresh = nowTicks + (changed ? frequency / 3 : 2 * frequency);
                lastLife = life;
                lastMaxLife = maxLife;
                lastBonusLife = bonusLife;
            }

            if (_slots.Length == 0)
                return;

            if (!net.TryGetRemoteHpSnapshots(out var snapshots) || snapshots.Count == 0)
            {
                ClearSlots();
                return;
            }

            try
            {
                System.Array.Clear(_slotActive, 0, _slotActive.Length);
                var localId = net.id;
                var display=DisplayStamp.Read(_hud?.root?.getScene());
                bool resizeParty = false;
                foreach (var remote in snapshots)
                {
                    if (!ModEntry.TryGetClientIndex(localId, remote.Id, out var slotIndex))
                        continue;
                    if (slotIndex < 0 || slotIndex >= _slots.Length)
                        continue;

                    // Position/name packets can create a remote snapshot before the first HP packet arrives.
                    // Do not render a broken 0 / 0 party frame; wait for real HP data.
                    if (remote.MaxLife <= 0)
                        continue;

                    var slot = _slots[slotIndex];
                    if (slot == null)
                    {
                        if (System.Diagnostics.Stopwatch.GetTimestamp() < _hudReadyAfterTicks)
                            continue;
                        var hud = _hud;
                        if (hud == null)
                            continue;
                        var lifeBar = new dc.ui.hud.LifeBar(new LifeBarColorMode.Normal(), null);
                        slot = initkingLife(hud, slotIndex, lifeBar);
                        _slots[slotIndex] = slot;
                        Log.Information("[NetMod][PartyHUD] created plate slot={Slot}", slotIndex);
                    }

                    slot.RemoteId = remote.Id;
                    var displayName = ModEntry.GetClientLabel(slotIndex);
                    if (string.IsNullOrWhiteSpace(displayName) ||
                        string.Equals(displayName, "Guest", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(displayName, LobbySession.RemoteUsername, StringComparison.Ordinal))
                    {
                        if (!string.IsNullOrWhiteSpace(remote.Username))
                            displayName = remote.Username.Trim();
                    }
                    if (string.IsNullOrWhiteSpace(displayName))
                        displayName = remote.Id == 1 ? "房主" : $"玩家{remote.Id}";
                    displayName=net.PartyLabel(remote.Id,displayName,showSeat:true);
                    bool resized = display.Valid && slot.Display != display;
                    if(resized)
                    {
                        slot.Display=display;
                        // Scale the whole plate once, including its bars and
                        // status indicators. Re-fit labels after a font swap.
                        var size=display.View.Fit(PlateTotalW,PlateTotalH*PartyLimits.MaxGuests,0,.84);
                        slot.LabelBox.scaleX=slot.LabelBox.scaleY=size;
                        // Direct proxy field writes bypass Heaps' scale setter.
                        // Invalidate the cached transform before Flow.getBounds.
                        slot.LabelBox.posChanged = true;
                        slot.LabelBox.syncPos();
                        resizeParty = true;
                        slot.LastLabel=slot.LastStatus=slot.LastTag=null;
                    }
                    // Flow excludes invisible children from its measurements.
                    // Keep the slot's width while pause hides the plate, or a
                    // resize anchors only the crest to the right edge on resume.
                    slot.LabelBox.alpha = ModEntry.TeamOverlayVisible ? 0 : 1;
                    UpdateSlotLabel(slot, displayName);
                    UpdateLifeBar(slot, remote.Id, remote.Life, remote.MaxLife, remote.Lif, remote.BonusLife, remote.Recover);
                    if (resized) slot.Container.reflow();
                    _slotActive[slotIndex] = true;
                }

                // HUD.onResize can already have aligned the right column using
                // the previous plate widths. Measure the updated children first,
                // then align both native parent flows once per display change.
                if (resizeParty)
                {
                    toplib.reflow();
                    _hud?.topRightFlow?.reflow();
                }
            }
            finally
            {
                NetNode.ReleaseConsumedList(snapshots);
            }

            RemoveInactiveSlots();
        }


        private LifeSlot initkingLife(HUD self, int slotIndex, dc.ui.hud.LifeBar kinglifeui)
        {
            this.toplib = self.topRightFlowT;

            // The OUTER owner is a vanilla-managed FlowBox. The inner panel is a plain Object so
            // its graphics/text keep exact positions, but it cannot outlive the owning HUD.
            FlowBox owner = FlowBox.Class.createBoxValidation(
                null, Ref<double>.Null, Ref<double>.Null, Ref<bool>.Null, null);
            owner.isVertical = false;
            owner.box.alpha = 0;
            owner.set_horizontalAlign(new FlowAlign.Middle());
            owner.set_verticalAlign(new FlowAlign.Middle());

            var panel = new dc.h2d.Object(null);
            owner.addChild(panel);

            var chip = new Graphics(panel);
            chip.visible = true;

            var displayName = ModEntry.GetClientLabel(slotIndex);
            if (string.IsNullOrWhiteSpace(displayName))
                displayName = "队友";
            displayName = FitDisplayName(displayName);

            dc.ui.Text nameText = Assets.Class.makeText(
                displayName.AsHaxeString(),
                dc.ui.Text.Class.COLORS.get("WO".AsHaxeString()),
                false,
                panel);
            nameText.x = ContentX;
            nameText.y = -1.0;
            nameText.textColor = 0xF5E9CE;
            FitPartyName(nameText, displayName);

            dc.ui.Text tagText = Assets.Class.makeText(
                "".AsHaxeString(),
                dc.ui.Text.Class.COLORS.get("WO".AsHaxeString()),
                false,
                panel);
            tagText.x = PlateTotalW - 60.0;
            tagText.y = 0.0;
            tagText.textColor = 0x9FB2CC;
            HudLayout.Fit(tagText,86,19);

            dc.ui.Text statusText = Assets.Class.makeText(
                "0 / 1".AsHaxeString(),
                dc.ui.Text.Class.COLORS.get("WO".AsHaxeString()),
                false,
                panel);
            statusText.y = PartyBarY - 6.0;
            statusText.textColor = 0xF8FBFF;
            HudLayout.Fit(statusText,PartyBarW-8,17);
            CenterText(statusText, "0 / 1", PartyBarX, PartyBarW);

            try { kinglifeui.visible = false; } catch { }

            this.toplib.addChild(owner);
            this.toplib.isVertical = true;
            this.toplib.set_verticalAlign(new FlowAlign.Top());
            this.toplib.set_horizontalAlign(new FlowAlign.Right());

            var slot = new LifeSlot(slotIndex, kinglifeui, owner, panel)
            {
                ChipGraphics = chip,
                LabelText = nameText,
                TagText = tagText,
                StatusText = statusText,
                LastLabel = displayName,
                LastStatus = "0 / 1",
                LastTag = string.Empty
            };
            DrawPartyChip(slot, isHost: false, life: 0, maxLife: 1, bonusLife: 0, percent: 0, trailRatio: 0.0, curseCount: 0, tagPillBg: 0, tagPillBorder: 0, tagPillW: 0.0);
            return slot;
        }

        /// <summary>Centers a dc.ui.Text horizontally inside [regionX, regionX + regionW].</summary>
        private static void CenterText(dc.ui.Text? text, string label, double regionX, double regionW)
        {
            if (text == null)
                return;

            double textWidth = MeasureTextWidth(text, label);
            text.x = System.Math.Max(regionX + 4.0, regionX + (regionW - textWidth) * 0.5);
        }

        private static double MeasureTextWidth(dc.ui.Text? text, string label)
        {
            if (text == null)
                return label.Length * 7.5;
            try
            {
                double w = text.textWidth * text.scaleX;
                return w > 0 ? w : label.Length * 7.5;
            }
            catch
            {
                return label.Length * 7.5;
            }
        }

        /// <summary>Trim long Steam names so they stay cleanly inside the card header.</summary>
        private static string FitDisplayName(string displayName)
        {
            if (string.IsNullOrWhiteSpace(displayName)) return "队友";
            // World labels can contain temporary speech above the actual name.
            // The HUD always needs one line with room for the right-hand status.
            displayName = displayName[(displayName.LastIndexOf('\n')+1)..].Trim();
            return TogetherRules.Clean(displayName, 11);
        }

        private static void FitPartyName(dc.ui.Text text, string name)
        {
            HudLayout.CenterLine(text,ContentX,1,102,23,21,0,false);
        }

        private static void UpdateSlotLabel(LifeSlot slot, string displayName)
        {
            if (string.IsNullOrWhiteSpace(displayName))
                displayName = "队友";
            displayName = FitDisplayName(displayName);

            if (slot.LabelText != null && slot.LastLabel != displayName)
            {
                slot.LabelText.set_text(displayName.AsHaxeString());
                slot.LabelText.onResize();
                FitPartyName(slot.LabelText, displayName);
                slot.LabelText.x = ContentX;
                slot.LastLabel = displayName;
            }
        }

        private static void UpdateLifeBar(LifeSlot slot, int remoteId, int life, int maxLife, int lif, int bonusLife, int recover)
        {
            var safeMaxLife = System.Math.Max(1, maxLife);
            var safeLife = System.Math.Max(0, System.Math.Min(life, safeMaxLife));
            if (ModEntry.DownIndicator(remoteId)) safeLife = 0;
            var safeLif = System.Math.Max(0, System.Math.Min(lif <= 0 ? safeLife : lif, safeMaxLife));
            var percent = safeLife == 0 ? 0 : System.Math.Max(1, (int)System.Math.Round((safeLife * 100.0) / safeMaxLife));
            var ratio = (double)safeLife / safeMaxLife;

            // Smooth rally/damage trail animation
            if (slot.TrailRatio < 0.0 || ratio >= slot.TrailRatio)
                slot.TrailRatio = ratio;
            else
                slot.TrailRatio = System.Math.Max(ratio, slot.TrailRatio - 0.035);

            bool isHost = remoteId == 1;
            int curseCount = ModEntry.GetRemoteCurseCount(remoteId);
            bool downed = safeLife <= 0;

            string status = downed ? "0 / " + safeMaxLife : $"{safeLife} / {safeMaxLife}";
            if (safeMaxLife >= 100000)
                status = downed ? "0%" : $"{percent}%";

            // Resolve right-hand status pill (Curse > Downed > Other Biome > Sublevel > Percent)
            string tagText = $"{percent}%";
            int tagColor = percent <= 25 ? 0xFFA3A3 : percent <= 55 ? 0xFFE2A8 : 0x9FB7D4;
            int pillBg = 0;
            int pillBorder = 0;

            if (curseCount > 0 && !downed)
            {
                tagText = $"诅咒 {curseCount}";
                tagColor = 0xF0D4FF;
                pillBg = 0x3D1763;
                pillBorder = 0xC47AFF;
            }
            else if (downed)
            {
                tagText = "已倒地";
                tagColor = 0xFFB8B8;
                pillBg = 0x54151A;
                pillBorder = 0xF26868;
            }
            else if (ModEntry.MenuIndicator(remoteId))
            {
                tagText = ModEntry.MenuLabel(remoteId);
                tagColor = 0xFFE1AB;
                pillBg = 0x382613;
                pillBorder = 0xC4924B;
            }
            else if (ModEntry.TryGetRemoteLocationSummary(remoteId, out var rMap, out var rBranch, out _))
            {
                var lMap = ModEntry.GetLocalAreaId();
                var lBranch = ModEntry.GetLocalBranchId();
                if (!string.IsNullOrEmpty(rMap) && !string.Equals(rMap, lMap, StringComparison.Ordinal))
                {
                    var label = ModEntry.TravelName(rMap);
                    tagText = label.Length > 6 ? label[..5] + "…" : label;
                    tagColor = 0xA8ECFF;
                    pillBg = 0x132B3A;
                    pillBorder = 0x4A9BB8;
                }
                else if (rBranch != lBranch)
                {
                    tagText = "支线中";
                    tagColor = 0xFFE0A3;
                    pillBg = 0x302514;
                    pillBorder = 0xC79B46;
                }
            }

            bool trailMoved = System.Math.Abs(slot.TrailRatio - slot.LastDrawnTrailRatio) >= 0.004;
            bool stateChanged =
                slot.LastLife != safeLife ||
                slot.LastMaxLife != safeMaxLife ||
                slot.LastLif != safeLif ||
                slot.LastBonusLife != bonusLife ||
                slot.LastRecover != recover ||
                slot.LastCurse != curseCount ||
                slot.LastIsHost != isHost ||
                trailMoved ||
                !string.Equals(slot.LastStatus, status, StringComparison.Ordinal) ||
                !string.Equals(slot.LastTag, tagText, StringComparison.Ordinal) ||
                slot.LastTagColor != tagColor;

            if (!stateChanged)
                return;

            double pillW = 0.0;
            if (slot.TagText != null)
            {
                if (!string.Equals(slot.LastTag, tagText, StringComparison.Ordinal) || slot.LastTagColor != tagColor)
                {
                    slot.TagText.set_text(tagText.AsHaxeString());
                    slot.TagText.textColor = tagColor;
                    HudLayout.Fit(slot.TagText,85,19);
                    slot.LastTag = tagText;
                    slot.LastTagColor = tagColor;
                }
                double tw = MeasureTextWidth(slot.TagText, tagText);
                pillW = pillBg != 0 ? System.Math.Max(34.0, tw + 10.0) : 0.0;
                double rightEdge = PlateTotalW - 8.0;
                slot.TagText.x = pillBg != 0
                    ? rightEdge - pillW + (pillW - tw) * 0.5
                    : rightEdge - tw;
                slot.TagText.y=(24-slot.TagText.textHeight*slot.TagText.scaleY)*.5;
            }

            DrawPartyChip(slot, isHost, safeLife, safeMaxLife, bonusLife, percent, slot.TrailRatio, curseCount, pillBg, pillBorder, pillW);

            if (slot.StatusText != null && !string.Equals(slot.LastStatus, status, StringComparison.Ordinal))
            {
                slot.StatusText.set_text(status.AsHaxeString());
                slot.StatusText.textColor = downed ? 0xFFB0B0 : 0xF8FBFF;
                HudLayout.CenterLine(slot.StatusText,PartyBarX,PartyBarY-2,PartyBarW,PartyBarH+4,17);
                slot.LastStatus = status;
            }

            slot.LastLife = safeLife;
            slot.LastMaxLife = safeMaxLife;
            slot.LastLif = safeLif;
            slot.LastBonusLife = bonusLife;
            slot.LastRecover = recover;
            slot.LastCurse = curseCount;
            slot.LastIsHost = isHost;
            slot.LastDrawnTrailRatio = slot.TrailRatio;
        }

        private static void FillPartyRect(Graphics g, double x, double y, double w, double h, int color, double alpha)
        {
            if (w <= 0 || h <= 0)
                return;
            int c = color;
            double a = alpha;
            g.beginFill(Ref<int>.From(ref c), Ref<double>.From(ref a));
            g.drawRect(x, y, w, h);
            g.endFill();
        }

        private static void DrawPartyChip(
            LifeSlot slot,
            bool isHost,
            int life,
            int maxLife,
            int bonusLife,
            int percent,
            double trailRatio,
            int curseCount,
            int tagPillBg,
            int tagPillBorder,
            double tagPillW)
        {
            var g = slot.ChipGraphics;
            if (g == null)
                return;

            try
            {
                g.clear();

                bool downed = life <= 0;
                bool cursed = curseCount > 0;
                int accentBorder = downed ? 0xD94343 : cursed ? 0xA85DF5 : isHost ? 0xD4A24E : 0x5D8FC7;
                int accentHighlight = downed ? 0xFF8A8A : cursed ? 0xD9B3FF : isHost ? 0xF7DA8C : 0x9BCBFF;

                // --- Soft drop shadow ---
                FillPartyRect(g, 3.0, 3.0, PlateTotalW, PlateTotalH, 0x000000, 0.48);

                // --- Chamfered Gothic Iron & Gold Card Shell ---
                FillPartyRect(g, 2.0, 0.0, PlateTotalW - 4.0, PlateTotalH, 0x060810, 1.0);
                FillPartyRect(g, 0.0, 2.0, PlateTotalW, PlateTotalH - 4.0, 0x060810, 1.0);
                FillPartyRect(g, 1.0, 1.0, PlateTotalW - 2.0, PlateTotalH - 2.0, accentBorder, 0.92);
                FillPartyRect(g, 2.0, 2.0, PlateTotalW - 4.0, PlateTotalH - 4.0, 0x0F1422, 0.95);

                // Subtle top specular highlight + corner rivets
                FillPartyRect(g, 4.0, 1.0, PlateTotalW - 8.0, 1.5, accentHighlight, 0.85);
                FillPartyRect(g, 4.0, 2.0, PlateTotalW - 8.0, 4.0, 0xFFFFFF, 0.05);
                FillPartyRect(g, 3.0, PlateTotalH - 4.0, PlateTotalW - 6.0, 2.0, 0x000000, 0.35);

                // --- Left Role / Status Emblem Well ---
                FillPartyRect(g, CrestX - 1.0, CrestY - 1.0, CrestSize + 2.0, CrestSize + 2.0, 0x060810, 1.0);
                FillPartyRect(g, CrestX, CrestY, CrestSize, CrestSize, 0x1A2236, 1.0);
                FillPartyRect(g, CrestX + 1.0, CrestY + 1.0, CrestSize - 2.0, CrestSize - 2.0, 0x0B0F1A, 1.0);
                FillPartyRect(g, CrestX + 1.0, CrestY + 1.0, CrestSize - 2.0, 2.0, accentBorder, 0.55);

                double cx = CrestX + CrestSize * 0.5;
                double cy = CrestY + CrestSize * 0.5;
                if (downed)
                {
                    // Crimson downed X emblem
                    for (int k = -5; k <= 5; k++)
                    {
                        FillPartyRect(g, cx + k - 1.5, cy + k - 1.5, 3.0, 3.0, 0xE84D4D, 1.0);
                        FillPartyRect(g, cx + k - 1.5, cy - k - 1.5, 3.0, 3.0, 0xE84D4D, 1.0);
                    }
                }
                else if (cursed)
                {
                    // Violet pixel skull icon for cursed teammate
                    FillPartyRect(g, cx - 6.0, cy - 6.0, 12.0, 9.0, 0xD9A8FF, 1.0);
                    FillPartyRect(g, cx - 4.0, cy - 8.0, 8.0, 2.0, 0xF0D6FF, 1.0);
                    FillPartyRect(g, cx - 4.0, cy + 3.0, 8.0, 4.0, 0xC17DFF, 1.0);
                    // Eye sockets + jaw teeth
                    FillPartyRect(g, cx - 4.0, cy - 3.0, 2.5, 3.0, 0x260A3D, 1.0);
                    FillPartyRect(g, cx + 1.5, cy - 3.0, 2.5, 3.0, 0x260A3D, 1.0);
                    FillPartyRect(g, cx - 2.0, cy + 5.0, 1.5, 2.0, 0x260A3D, 1.0);
                    FillPartyRect(g, cx + 0.5, cy + 5.0, 1.5, 2.0, 0x260A3D, 1.0);
                }
                else if (isHost)
                {
                    // Antique gold 3-point crown pixel icon for Host
                    FillPartyRect(g, cx - 8.0, cy + 2.0, 16.0, 5.0, 0xD49B38, 1.0);
                    FillPartyRect(g, cx - 8.0, cy - 3.0, 3.0, 6.0, 0xF5CE67, 1.0);
                    FillPartyRect(g, cx - 2.0, cy - 6.0, 4.0, 9.0, 0xFFE699, 1.0);
                    FillPartyRect(g, cx + 5.0, cy - 3.0, 3.0, 6.0, 0xF5CE67, 1.0);
                    FillPartyRect(g, cx - 6.0, cy + 1.0, 12.0, 2.0, 0xFFF0B8, 0.9);
                    FillPartyRect(g, cx - 1.0, cy + 3.0, 2.0, 2.0, 0xE84B55, 1.0);
                }
                else
                {
                    // Azure-cyan beheaded flame diamond crest for Guest
                    FillPartyRect(g, cx - 3.0, cy - 8.0, 6.0, 16.0, 0x4EAEE8, 1.0);
                    FillPartyRect(g, cx - 6.0, cy - 4.0, 12.0, 8.0, 0x4EAEE8, 1.0);
                    FillPartyRect(g, cx - 3.0, cy - 5.0, 6.0, 10.0, 0x99E5FF, 1.0);
                    FillPartyRect(g, cx - 1.5, cy - 2.0, 3.0, 4.0, 0xFFFFFF, 0.95);
                }

                // --- Right-hand status/curse/biome badge pill ---
                if (tagPillBg != 0 && tagPillW > 0.0)
                {
                    double px = PlateTotalW - 8.0 - tagPillW;
                    double py = 6.0;
                    double ph = 15.0;
                    FillPartyRect(g, px, py, tagPillW, ph, tagPillBorder, 0.95);
                    FillPartyRect(g, px + 1.0, py + 1.0, tagPillW - 2.0, ph - 2.0, tagPillBg, 0.95);
                }

                // --- Recessed HP Bar Channel ---
                FillPartyRect(g, PartyBarX - 1.5, PartyBarY - 1.5, PartyBarW + 3.0, PartyBarH + 3.0, 0x060810, 1.0);
                FillPartyRect(g, PartyBarX, PartyBarY, PartyBarW, PartyBarH, 0x151B2B, 1.0);
                FillPartyRect(g, PartyBarX, PartyBarY, PartyBarW, 2.0, 0x0A0E18, 0.7);

                var safeMax = System.Math.Max(1, maxLife);
                var safeLife = System.Math.Max(0, System.Math.Min(life, safeMax));
                var fillW = PartyBarW * safeLife / safeMax;
                var trailW = PartyBarW * System.Math.Clamp(trailRatio, 0.0, 1.0);

                // Rally / damage trail bar behind current HP
                if (trailW > fillW + 0.5)
                {
                    FillPartyRect(g, PartyBarX + fillW, PartyBarY, trailW - fillW, PartyBarH, 0xE69A3A, 0.88);
                    FillPartyRect(g, PartyBarX + fillW, PartyBarY, trailW - fillW, 2.0, 0xFFD994, 0.75);
                }

                // Primary HP fill with 3-tone pixel shading
                if (fillW > 0)
                {
                    int fillColor = percent <= 25 ? 0xD43B43 : percent <= 55 ? 0xDC8E2E : 0x38B862;
                    int fillHighlight = percent <= 25 ? 0xF57A7A : percent <= 55 ? 0xF7BE68 : 0x6EE890;
                    int fillShade = percent <= 25 ? 0x8A1E24 : percent <= 55 ? 0x945916 : 0x227840;

                    FillPartyRect(g, PartyBarX, PartyBarY, fillW, PartyBarH, fillColor, 1.0);
                    FillPartyRect(g, PartyBarX, PartyBarY, fillW, 2.5, fillHighlight, 0.95);
                    FillPartyRect(g, PartyBarX, PartyBarY + PartyBarH - 2.5, fillW, 2.5, fillShade, 0.95);
                    // Crisp leading gleam
                    if (fillW >= 3.0)
                        FillPartyRect(g, PartyBarX + fillW - 1.5, PartyBarY, 1.5, PartyBarH, 0xFFFFFF, 0.35);
                }

                // Bonus / shield HP sheen
                if (!downed && bonusLife > 0)
                {
                    double bonusW = System.Math.Min(PartyBarW, PartyBarW * bonusLife / safeMax);
                    FillPartyRect(g, PartyBarX, PartyBarY, bonusW, 2.0, 0x7DF2FF, 0.9);
                }

                // Subtle translucent quarter notches
                for (int i = 1; i < PartyBarSegments; i++)
                {
                    double dividerX = PartyBarX + PartyBarW * i / PartyBarSegments;
                    FillPartyRect(g, dividerX, PartyBarY + 1.0, 1.0, PartyBarH - 2.0, 0x070A12, 0.32);
                }
            }
            catch
            {
            }
        }

        private void ClearSlots()
        {
            if (_slots.Length == 0)
                return;

            var removed = 0;
            for (int i = 0; i < _slots.Length; i++)
            {
                var slot = _slots[i];
                if (slot == null)
                    continue;
                try
                {
                    toplib?.removeChild(slot.Container);
                    slot.Container.remove();
                    removed++;
                }
                catch { }
                _slots[i] = null;
            }

            if (removed > 0)
                Log.Information("[NetMod][PartyHUD] cleared {Count} plate(s)", removed);
        }

        private void RemoveInactiveSlots()
        {
            if (_slots.Length == 0)
                return;

            for (int i = 0; i < _slots.Length; i++)
            {
                if (_slotActive[i])
                    continue;
                var slot = _slots[i];
                if (slot == null)
                    continue;
                try
                {
                    toplib?.removeChild(slot.Container);
                    slot.Container.remove();
                }
                catch { }
                _slots[i] = null;
            }
        }


        private sealed class SystemMessageEntry
        {
            public dc.ui.Text Text = null!;
            public int Peer;
            public PartyHint Hint;
            public bool NeedsHelp => Hint is PartyHint.Fallen or PartyHint.Rescue;
            public bool InChatHistory;
            public double LifetimeSeconds;
            public double FadeSeconds;
            public double ElapsedSeconds;
        }

        private sealed class PendingSystemMessage
        {
            public string Text = string.Empty;
            public int Peer;
            public PartyHint Hint;
            public bool InChatHistory;
            public double LifetimeSeconds;
            public double FadeSeconds;
        }

        private static readonly object SystemMsgSync = new();
        private static readonly Queue<PendingSystemMessage> PendingSystemMessages = new();
        private static readonly List<SystemMessageEntry> ActiveSystemMessages = new();

        private const int MaxSystemMessages = 8;
        private const double DefaultSystemMsgLifetimeSeconds = 10.0;
        private const double DefaultSystemMsgFadeSeconds = 2.5;
        private static DisplayStamp messageDisplay;
        private static double messageWidth, lastHistoryBottom;

        private static void SizeSystemText(dc.ui.Text text)
        {
            text.maxWidthWanted=100000;
            text.customScale=1;
            text.onResize();
            HudLayout.Fit(text,double.MaxValue,22);
            text.maxWidthWanted=messageWidth;
            text.onResize();
        }

        public static void PushSystemMessage(string message, double lifetimeSeconds = DefaultSystemMsgLifetimeSeconds, double fadeSeconds = DefaultSystemMsgFadeSeconds)
            => QueueMessage(message,lifetimeSeconds,fadeSeconds,false);

        internal static void PushChatMessage(string message) => QueueMessage(message,14,1,true);

        // Only consume or remove HXD objects on the game thread. The same queue
        // orders hints and explicit clears during reconnects and fast revives.
        internal static void ShowPartyHint(int peer, PartyHint hint, string message = "", double lifetime = 5.5)
        {
            if (peer is <1 or >PartyLimits.MaxPlayers || hint == PartyHint.None ||
                hint.Displays() && string.IsNullOrWhiteSpace(message)) return;
            QueueMessage(message,lifetime,1,true,peer,hint);
        }

        private static void QueueMessage(string message, double lifetimeSeconds, double fadeSeconds, bool inChatHistory,
            int peer=0, PartyHint hint=PartyHint.None)
        {
            if (hint==PartyHint.None && string.IsNullOrWhiteSpace(message))
                return;

            var normalizedLifetime = System.Math.Max(0.25, lifetimeSeconds);
            var normalizedFade = System.Math.Max(0.15, System.Math.Min(fadeSeconds, normalizedLifetime));
            lock (SystemMsgSync)
            {
                PendingSystemMessages.Enqueue(new PendingSystemMessage
                {
                    Text = message.Trim(),
                    Peer = peer,
                    Hint = hint,
                    InChatHistory = inChatHistory && hint != PartyHint.Fallen,
                    LifetimeSeconds = normalizedLifetime,
                    FadeSeconds = normalizedFade
                });
            }
        }

        public void DebugUI(string @string)
        {
            PushSystemMessage(@string, 5.0, 1.5);
        }

        private static bool EnsureSystemMessageFlow()
        {
            var hud = HUD.Class.ME;
            var root = hud?.root;
            if (root == null)
                return false;
            if (hud == null)
                return false;

            if (flowContainer == null || flowContainer.parent == null || !ReferenceEquals(flowContainer.parent, root))
            {
                try { flowContainer?.remove(); } catch { }
                messageDisplay=default;
                flowContainer = new dc.h2d.Flow(root);
                foreach(var entry in ActiveSystemMessages)flowContainer.addChild(entry.Text);
                flowContainer.multiline = true;
                flowContainer.isVertical = true;
                flowContainer.set_verticalAlign(new FlowAlign.Top());
                flowContainer.set_horizontalAlign(new FlowAlign.Left());
            }

            var display=DisplayStamp.Read(root.getScene());
            if(!display.Valid)return false;
            double historyBottom=ModEntry.ChatHistoryBottom;
            if(messageDisplay!=display || lastHistoryBottom!=historyBottom)
            {
                messageDisplay=display;
                lastHistoryBottom=historyBottom;
                var view=display.View;
                double scale=view.Fit(320,235);
                var pos=new dc.h2d.col.Point(Ref<double>.Null,Ref<double>.Null)
                    {x=display.Left+view.Edge*1.5,y=display.Top+System.Math.Max(view.Height*.405,historyBottom+view.Edge)};
                root.globalToLocal(pos);
                flowContainer.scaleX=flowContainer.scaleY=scale;
                flowContainer.x=pos.x;
                flowContainer.y=pos.y;
                flowContainer.posChanged=true;
                messageWidth=System.Math.Min(660,(view.Width-view.Edge*3)*.86/scale);
                foreach(var item in ActiveSystemMessages)SizeSystemText(item.Text);
            }
            flowContainer.alpha = 1;
            flowContainer.visible = true;
            return true;
        }

        private static void RemoveSystemMessageAt(int index)
        {
            if (index < 0 || index >= ActiveSystemMessages.Count)
                return;

            var entry = ActiveSystemMessages[index];
            try
            {
                flowContainer?.removeChild(entry.Text);
                entry.Text.remove();
            }
            catch
            {
            }
            ActiveSystemMessages.RemoveAt(index);
        }

        private static void EnqueueSystemMessageInternal(PendingSystemMessage pending)
        {
            if (flowContainer == null || pending == null)
                return;
            if (pending.Peer != 0)
            {
                for (int i=ActiveSystemMessages.Count-1;i>=0;i--)
                {
                    var previous=ActiveSystemMessages[i];
                    if (previous.Peer != pending.Peer) continue;
                    if (PartyHints.Preserve(previous.Hint,pending.Hint)) return;
                    RemoveSystemMessageAt(i);
                }
                if (!pending.Hint.Displays()) return;
            }

            var text = Assets.Class.makeText(
                pending.Text.AsHaxeString(),
                dc.ui.Text.Class.COLORS.get("WO".AsHaxeString()),
                false,
                flowContainer);
            SizeSystemText(text);
            text.textColor = 0xFFFFFF;
            text.alpha = 1;

            ActiveSystemMessages.Add(new SystemMessageEntry
            {
                Text = text,
                Peer = pending.Peer,
                Hint = pending.Hint,
                InChatHistory = pending.InChatHistory,
                LifetimeSeconds = pending.LifetimeSeconds,
                FadeSeconds = pending.FadeSeconds,
                ElapsedSeconds = 0
            });

            if (ActiveSystemMessages.Count > MaxSystemMessages)
            {
                int oldest = ActiveSystemMessages.FindIndex(static msg => !msg.NeedsHelp);
                RemoveSystemMessageAt(System.Math.Max(0, oldest));
            }
        }

        private void UpdateSystemMessages(double dt)
        {
            if (!EnsureSystemMessageFlow())
                return;

            lock (SystemMsgSync)
            {
                while (PendingSystemMessages.Count > 0)
                    EnqueueSystemMessageInternal(PendingSystemMessages.Dequeue());
            }

            if (ActiveSystemMessages.Count == 0)
                return;

            for (int i = ActiveSystemMessages.Count - 1; i >= 0; i--)
            {
                var msg = ActiveSystemMessages[i];
                // Keep room notifications while the history is open. Rows
                // already in the history must not peek through its lower edge.
                bool show = !msg.InChatHistory || lastHistoryBottom <= 0;
                if (msg.Text.visible != show)
                {
                    msg.Text.visible = show;
                    flowContainer.needReflow = true;
                }
                msg.ElapsedSeconds += dt;

                var fadeStart = System.Math.Max(0.0, msg.LifetimeSeconds - msg.FadeSeconds);
                if (msg.ElapsedSeconds >= fadeStart)
                {
                    var fadeT = (msg.ElapsedSeconds - fadeStart) / System.Math.Max(0.01, msg.FadeSeconds);
                    var alpha = 1.0 - fadeT;
                    if (alpha < 0) alpha = 0;
                    msg.Text.alpha = alpha;
                }

                if (msg.ElapsedSeconds >= msg.LifetimeSeconds)
                    RemoveSystemMessageAt(i);
            }
            // Budget the visible rows only. Reserve space for teammates in need
            // first, then retain the newest other lines without changing their order.
            double space = messageDisplay.Height * .32 / System.Math.Max(.01, flowContainer.scaleY);
            double total = 0;
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = ActiveSystemMessages.Count - 1; i >= 0; i--)
                {
                    var message = ActiveSystemMessages[i];
                    if (message.NeedsHelp != (pass == 0) || !message.Text.visible) continue;
                    double height = message.Text.textHeight * System.Math.Abs(message.Text.scaleY);
                    if (total > 0 && total + height > space) RemoveSystemMessageAt(i);
                    else total += height;
                }
            }
        }

        void IOnHeroUpdate.OnHeroUpdate(double dt)
        {
            UpdateSystemMessages(dt);
            var hero = ModEntry.me;
            if (hero != null)
                KingLifeUpdate(hero);
            Debugkeys();
        }
    }
}
