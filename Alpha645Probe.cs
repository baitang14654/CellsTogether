#if TOGETHER_QA
using System.Globalization;
using System.Runtime.InteropServices;
using dc;
using dc.en;
using dc.tool;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using MobSync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using Math = System.Math;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private int qa645Stage;
    private long qa645Deadline,qa645StepAt;
    private string Qa645Scenario=>Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")??"";
    private bool Qa645IsGuest=>qaRole=="guest";
    private int Qa645OwnSlot=>Qa645IsGuest?8:7;
    private int Qa645OtherSlot=>Qa645IsGuest?7:8;

    private void Qa645PrepareTitle()
    {
        if (Qa645Scenario!="slots645") return;
        foreach(var slot in new[]{7,8})
        {
            var person=new User();
            if (!LobbySession.TryPrepareCustomModeUser(person,out var original) || original.itemMeta==null)
                throw new InvalidOperationException("QA645 native User fixture not initialized");
            var meta=original.itemMeta;
            bool other=slot==7;
            meta.addPermanentItem((other?"LadderKey":"TeleportKey").AsHaxeString());
            var bp=meta.getItemProgress("Flask1".AsHaxeString());
            if(bp==null) throw new InvalidOperationException("QA645 missing native Flask1 row");
            bp.investedCells=other?5:2;
            bp.unlocked=other;
            var bytes=Save.Class.genSave(original,false);
            if(bytes==null || bytes.length<64) throw new InvalidOperationException("QA645 native fixture save empty");
            var raw=new byte[bytes.length];
            Marshal.Copy(bytes.b,raw,0,raw.Length);
            if(!SaveIdentity.IsNative(raw)) throw new InvalidOperationException("QA645 native fixture invalid");
            var path=LobbySession.GetAbsoluteSavePath(LobbySession.GetMultiplayerSaveRelativeFilePath(slot));
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            using var stream=new FileStream(path,FileMode.CreateNew);
            stream.Write(raw);
        }
        Qa644Write("other-slot-"+qaRole,Qa645FileHash(LobbySession.GetMultiplayerSaveRelativeFilePath(Qa645OtherSlot)));
    }

    private static string Qa645FileHash(string key)=>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.IO.File.ReadAllBytes(LobbySession.GetAbsoluteSavePath(key))));

    private bool Qa645PersonalMeta(User? person,int own,out string detail,int guestCells=2)
    {
        var meta=person?.itemMeta;
        bool home=own==7;
        bool ladder=meta?.hasPermanentItem("LadderKey".AsHaxeString())==true;
        bool tele=meta?.hasPermanentItem("TeleportKey".AsHaxeString())==true;
        var bp=meta?.getItemProgress("Flask1".AsHaxeString());
        detail=$"ladder={ladder} teleport={tele} Flask1={bp?.investedCells}/{bp?.unlocked}";
        return ladder==home && tele!=home && bp?.unlocked==home && bp.investedCells==(home?-2:guestCells);
    }

    private bool Qa645CheckLobbySlots()
    {
        if (Qa645Scenario is not ("slots645" or "slotsload645" or "slotsfresh645")) return true;
        if (QaSeen("slots-lobby-"+qaRole)) return true;
        if (LobbySession.ResolveSaveSlotNumber(null)!=Qa645OwnSlot)
        { QaFail("QA645 wrong selected local slot in lobby"); return false; }
        if (Qa645Scenario=="slots645")
        {
            var own=Save.Class.tryLoad.Invoke();
            if (!Qa645PersonalMeta(own,Qa645OwnSlot,out var detail))
            { QaFail("QA645 selected native profile did not match "+detail); return false; }
            Logger.Information("[QA645][SLOTS] lobby role={Role} slot={Slot} {Detail}",qaRole,Qa645OwnSlot,detail);
        }
        QaMark("slots-lobby-"+qaRole);
        return true;
    }

    private void ProbeSlots645(long now)
    {
        if (qa645Deadline==0) qa645Deadline=now+85000;
        if (now>qa645Deadline || QaSeen("failed")) { QaFail($"QA645 private slots stage={qa645Stage}");return; }
        bool continuing=Qa645Scenario=="slotsload645";
        int expectedGuestCells=continuing || Qa645Scenario=="slotsfresh645" || qa645Stage>=2 ? 3 : 2;
        string ownWeapon=Qa645IsGuest?"StartShield":"StartSword";
        string alienWeapon=Qa645IsGuest?"StartSword":"StartShield";
        if (qa645Stage==3)
        {
            if (dc.pr.TitleScreen.Class.ME==null || _net?.IsAlive==true) return;
            Logger.Information("[QA645][SLOTS][PASS] disconnected and returned to native title role={Role} slot={Slot}",qaRole,Qa645OwnSlot);
            QaMark("slots-title-"+qaRole);
            qaStep=0;
            Logger.Information("[QA6] Complete");
            return;
        }
        if (!Qa644Ready() || me._level.game?.user is not {} user) return;
        if (LobbySession.ResolveSaveSlotNumber(null)!=Qa645OwnSlot ||
            !Qa645PersonalMeta(user,Qa645OwnSlot,out var profile,expectedGuestCells))
        { Qa645PersonalMeta(user,Qa645OwnSlot,out profile,expectedGuestCells); QaFail($"QA645 live slot/profile mixed {profile}");return; }
        if (qa645Stage==0)
        {
            if (!continuing)
            {
                me.inventory.removeAllEquipments();
                var item=InventItem.Class.fromItem(ownWeapon.AsHaxeString(),null);
                if (item==null) { QaFail("QA645 missing native equipment ID "+ownWeapon);return; }
                me.inventory.add(item);
                me.inventory.equip(item);
                me.onEquipedItemsChange(Ref<bool>.Null,Ref<bool>.Null,Ref<bool>.Null);
            }
            if (!me.hasWeaponEquipped(ownWeapon.AsHaxeString()) || me.hasWeaponEquipped(alienWeapon.AsHaxeString()))
            { QaFail("QA645 native loadout mixed: expected only "+ownWeapon);return; }
            Logger.Information("[QA645][SLOTS][PASS] native role={Role} slot={Slot} continue={Continue} equipped={Weapon} {Detail}",
                qaRole,Qa645OwnSlot,continuing,ownWeapon,profile);
            QaMark("slots-active-"+qaRole);
            qa645Stage=1;
            qa645StepAt=now;
        }
        if (!QaSeen("slots-active-host") || !QaSeen("slots-active-guest") || now-qa645StepAt<900) return;
        if (qa645Stage==1)
        {
            if (Qa645IsGuest)
            {
                if(Qa645Scenario=="slots645")
                {
                    var row=user.itemMeta.getItemProgress("Flask1".AsHaxeString());
                    user.itemMeta.investOnItemProgress(row.itemId);
                    if(row.investedCells!=3 || row.unlocked) {QaFail("QA645 native personal cell investment didn't advance exactly once");return;}
                    Logger.Information("[QA645][SLOTS] Guest invested its own Collector cell, 2 -> 3");
                }
                WriteGuestCheckpoint();
                if (!HasGuestFile()) { QaFail("QA645 private guest seal not written");return; }
            }
            else Save.Class.save(user,false);
            var other=Qa645FileHash(LobbySession.GetMultiplayerSaveRelativeFilePath(Qa645OtherSlot));
            var file=QaBarrier("other-slot-"+qaRole);
            if (!System.IO.File.Exists(file) || other!=System.IO.File.ReadAllText(file))
            { QaFail("QA645 neighboring slot bytes changed");return; }
            if (continuing && Qa645IsGuest && !QaSeen("guest-native-read"))
            { QaFail("QA645 guest did not pass through the scoped native reader");return; }
            Logger.Information("[QA645][SLOTS][PASS] neighboring slot unchanged role={Role} selected={Slot} scope={Scope}",qaRole,Qa645OwnSlot,CurrentWorldScope);
            QaMark("slots-checkpoint-"+qaRole);
            qa645Stage=2;
        }
        if (!QaSeen("slots-checkpoint-host") || !QaSeen("slots-checkpoint-guest")) return;
        qa645Stage=3;
        LobbySession.ForceExitToMainMenu();
    }

    private long qa645NextCapture;
    private readonly Dictionary<(int Peer,int Id),int> qa645RenderedFrames=[];
    private readonly HashSet<(int Peer,int Id)> qa645GpuDraws=[];
    private readonly Dictionary<(int Peer,int Id),int> qa645FrameKinds=[];
    private sealed record QaRenderPair((int Peer,int Id) Key,RemoteVisual View,string File,string Facts,int N);
    private QaRenderPair? qa645PendingPair;
    private (dc.h2d.Object? Art,bool ArtWas,dc.h2d.Object? Fx,bool FxWas) qa645HiddenForFrame;

    private void Qa645BeforeRender()
    {
        Qa6410PrepareArt();
        if(qa645PendingPair is not {} p || p.View.Scope!=CurrentWorldScope) return;
        var art=p.View.Image;
        var fx=p.View.ReflectFx;
        qa645HiddenForFrame=(art,art?.visible==true,fx,fx?.visible==true);
        if(art!=null) art.visible=false;
        if(fx!=null) fx.visible=false;
    }

    private void Qa645RestoreDraw()
    {
        var old=qa645HiddenForFrame;
        qa645HiddenForFrame=default;
        if(old.Art!=null) old.Art.visible=old.ArtWas;
        if(old.Fx!=null) old.Fx.visible=old.FxWas;
    }

    private void Qa645InstallRenderWitness()
    {
        if (Qa645Scenario is "parry645" or "parry647natural" or "shield647")
            dc.en.Hook_Hero.onPerfectParry += (orig,hero,attack)=>
            {
                orig(hero,attack);
                if(hero==me)
                    Logger.Information("[QA645][NATIVE-PARRY] native perfect parry callback role={Role} attack={Attack}",qaRole,attack?.source?.GetType().Name);
            };
        if(Qa645Scenario=="player648") Qa648InstallPlayerDamageWitness();
        Qa649InstallWitness();
        if(Qa645Scenario=="damage649") Qa649DamageInstall();
        if (Qa645Scenario is not ("parry644" or "parry645" or "parry647" or "parry647natural" or "view645" or "shield647" or "combat648" or "details648" or "conceal648" or "grenade649" or "roof6410")) return;
        dc.h2d.Hook_RenderContext.drawTile += (orig,ctx,drawable,tile) =>
        {
            bool drawn=orig(ctx,drawable,tile);
            if (drawn && (Qa645Scenario is "parry644" or "parry645"))
            {
                foreach (var (key,v) in displays)
                    if (v.ReflectedKind>0 && v.Image==drawable) qa645GpuDraws.Add(key);
            }
            if (drawn && Qa645Scenario is ("combat648" or "details648" or "conceal648")) Qa648DrawWitness(drawable);
            if (drawn && Qa645Scenario=="grenade649") Qa649Draw(drawable);
            if (drawn && Qa645Scenario=="roof6410") Qa6410Draw(drawable);
            if (drawn && Qa645Scenario=="parry647")
            {
                if(qaParryReflected is {} reflected && reflected.spr==drawable) qa647FixtureReflectedDraws++;
                if(qaParryIncoming is {} initial && initial.spr==drawable) qa647FixtureIncomingDraws++;
            }
            if (drawn && Qa645Scenario=="parry647natural")
            {
                if (qa647DrawProjectile is {} native && native.spr==drawable) qa647NativeProjectileDraws++;
                if (qa647IncomingOwner>0)
                    foreach(var (entity,shot) in projectiles)
                        if(entity.spr==drawable && !entity.destroyed && shot.Point(entity).Owner==qa647IncomingOwner)
                        { qa647NativeIncomingDraws++; break; }
            }
            if (drawn && Qa645Scenario=="view645" && qa645TrackedMob?.spr==drawable)
                qa645MobDrawThisFrame=true;
            return drawn;
        };
    }

    private static void Qa645ReadWorldPng(dc.pr.Level level,string file)
    {
        // Native Heaps render target after the world/lighting pass, not a proxy sprite
        // or a Windows desktop capture. It contains only this isolated game viewport.
        var tx=level.scroller?.tileOutput?.innerTex;
        if (tx==null || tx.width<16 || tx.height<16)
            throw new InvalidOperationException("No native world render target");
        var pixels=tx.capturePixels(Ref<int>.Null,Ref<int>.Null);
        var png=pixels?.toPNG(null);
        if (png==null || png.length<128) throw new InvalidOperationException("Native GPU frame readback empty");
        var bytes=new byte[png.length];
        Marshal.Copy(png.b,bytes,0,bytes.Length);
        System.IO.File.WriteAllBytes(file,bytes);
    }

    private void Qa645AfterRender()
    {
        if (qaStep<3 || me?._level is not {destroyed:false} level) {qa645PendingPair=null;return;}
        if(Qa645Scenario is "combat648" or "details648" or "conceal648") {Qa648AfterRender(level);return;}
        if(Qa645Scenario=="grenade649") {Qa649AfterRender(level);return;}
        if(Qa645Scenario=="roof6410"){Qa6410AfterRender(level);return;}
        if(Qa645Scenario=="damage649"){Qa649DamageRender(level);return;}
        if(Qa6413){Qa6413Render(level);return;}
        if (Qa645Scenario=="view645") { Qa645WitnessMobFrame(level); return; }
        if (Qa645Scenario=="parry647")
        {
            var tag=$"parry644-{qaParryCase}";
            try
            {
                var folder=System.IO.Path.GetDirectoryName(QaBarrier("path"))!;
                if(qa647FixtureIncomingDraws>0)
                    Qa648SampleIncomingProjectile();
                if(qa647FixtureIncomingDraws>0 && !QaSeen(tag+"-incoming-gpu-"+qaRole))
                {
                    Qa645ReadWorldPng(level,System.IO.Path.Combine(folder,$"incoming-{qaParryCase}-{qaRole}.png"));
                    Qa644Write(tag+"-incoming-gpu-"+qaRole,System.Diagnostics.Stopwatch.GetTimestamp().ToString());
                }
                if(qa647FixtureReflectedDraws>0 && !QaSeen(tag+"-local-gpu"))
                {
                    Qa645ReadWorldPng(level,System.IO.Path.Combine(folder,$"reflected-{qaParryCase}-{qaRole}.png"));
                    QaMark(tag+"-local-gpu");
                    Logger.Information("[QA647][PROJECTILE] Native reflected sprite drew on player's own GPU frame role={Role} case={Case} draws={Draws}",
                        qaRole,qaParryCase,qa647FixtureReflectedDraws);
                }
            }
            catch(Exception e) {QaFail($"QA647 screenshot not readable: {e.Message}");}
            return;
        }
        if (Qa645Scenario=="parry647natural")
        {
            if(qa647NativeProjectileDraws>0 && !QaSeen($"parry647-render-{qa645ParryCase}"))
            {
                Qa645ReadWorldPng(level,System.IO.Path.Combine(System.IO.Path.GetDirectoryName(QaBarrier("path"))!,$"parry647-{qa645ParryCase}-{qaRole}.png"));
                QaMark($"parry647-render-{qa645ParryCase}");
                Logger.Information("[QA647][PROJECTILE] Native reflected sprite drew on player's own GPU frame role={Role} case={Case} draws={Draws}",
                    qaRole,qa645ParryCase,qa647NativeProjectileDraws);
            }
            return;
        }
        if (Qa645Scenario=="warn645") { Qa645WarningRender(level);return; }
        if (Qa645Scenario is not ("parry644" or "parry645")) return;
        var now=Environment.TickCount64;
        if (qa645PendingPair is {} old)
        {
            qa645PendingPair=null;
            if(old.View.Scope!=CurrentWorldScope) return;
            try
            {
                Qa645ReadWorldPng(level,old.File+"-off.png");
                qa645RenderedFrames[old.Key]=old.N+1;
                qa645FrameKinds[old.Key]=old.View.ReflectedKind;
                Qa644Write(System.IO.Path.GetFileName(old.File)[8..]+"-facts",old.Facts);
                if(old.N==0)
                    Logger.Information("[QA645][PIXELS] GPU frame pair role={Role} peer={Peer} visual={Id} kind={Kind}",
                        qaRole,old.Key.Peer,old.Key.Id,old.View.ReflectedKind);
            }
            catch (Exception ex) { Qa645ReportFrameFailure(ex); }
            return;
        }
        if(now<qa645NextCapture) return;
        foreach(var (key,v) in displays)
        {
            if(v.ReflectedKind<=0 || v.Scope!=CurrentWorldScope || v.ReflectFx is not {visible:true} ||
                level.viewport?.getNormalizeScreenPos(v.State.X,v.State.Y) is not {} pos ||
                pos.x<0.03 || pos.x>0.97 || pos.y<0.03 || pos.y>0.97) continue;
            qa645RenderedFrames.TryGetValue(key,out int n);
            if(n>=3) continue;
            qa645NextCapture=now+45;
            var dst=QaBarrier($"frame645-{qaRole}-{key.Peer}-{key.Id}-{n}");
            try
            {
                Qa645ReadWorldPng(level,dst+"-on.png");
                var facts=FormattableString.Invariant($"{key.Peer},{key.Id},{v.ReflectedKind},{v.State.X},{v.State.Y},{pos.x},{pos.y},{qa645GpuDraws.Contains(key)}");
                qa645PendingPair=new(key,v,dst,facts,n);
            }
            catch (Exception ex) { Qa645ReportFrameFailure(ex); }
            return;
        }
    }

    private void Qa645ReportFrameFailure(Exception ex)
    {
        if (QaSeen("frame-failed-"+qaRole)) return;
        Logger.Warning(ex,"[QA645][PIXELS] Native world frame capture unavailable");
        QaMark("frame-failed-"+qaRole);
    }

    private Mob? qa645TrackedMob;
    private bool qa645MobDrawThisFrame,qa645LastMobDraw;
    private void Qa645WitnessMobFrame(dc.pr.Level level)
    {
        qa645LastMobDraw=qa645MobDrawThisFrame;
        qa645MobDrawThisFrame=false;
    }

    private int qa645ParryCase;
    private long qa645CaseStarted,qa645NextParry;
    private dc.tool.weap.BaseShield? qa645Shield;
    private readonly HashSet<int> qa645TriedShots=[];
    private bool qa645ParryArmed;
    private Entity? qa647DrawProjectile;
    private int qa647NativeProjectileDraws,qa647NativeIncomingDraws,qa647IncomingOwner;
    private long qa647SawTurnAt;

    private void QaNativeTurn645(Entity reflected,int kind,ShotPoint? incoming)
    {
        if(Qa645Scenario is not ("parry645" or "parry647natural") || !qa645ParryArmed ||
            (incoming==null && Qa645Scenario!="parry647natural") || qa645ParryCase>=4) return;
        if((qa645ParryCase>=2?2:1)!=kind || (qa645ParryCase%2==0)!=Qa645IsGuest) return;
        var owned=reflected is Bullet b ? b.atk?.source==me : reflected.parent==me;
        if(!owned) return;
        var name=reflected.spr?.groupName?.ToString()??"pending-art";
        Logger.Information("[QA645][NATIVE-PARRY] actual shield counter role={Role} case={Case} kind={Kind} source={Source} owner={Owner} dx={Dx} sprite={Sprite}",
            qaRole,qa645ParryCase,kind,incoming?.Owner??0,_net?.id,reflected.dx,name);
        if(Qa645Scenario=="parry647natural") qa647DrawProjectile=reflected;
        Qa644Write($"parry-real-turn-{qa645ParryCase}",$"{_net!.id},{kind},{reflected.dx.ToString(CultureInfo.InvariantCulture)}");
        qa645ParryArmed=false;
    }

    private void ProbeNaturalParry645(long now)
    {
        if(qa645Deadline==0) qa645Deadline=now+180000;
        if(now>qa645Deadline || QaSeen("failed")) {QaFail($"QA645 native parry case={qa645ParryCase}");return;}
        if(!Qa644Ready()) return;
        var level=me._level;
        if(qa645ParryCase>=4)
        {
            Logger.Information(Qa645Scenario=="parry647natural"
                ?"[QA647][PROJECTILE] BOTH_ROLES_LOCAL_NATIVE_AND_NO_REMOTE_REFLECTION"
                :"[QA645][NATIVE-PARRY] BOTH_ROLES_NATURAL_ARROWS_AND_GRENADES");
            qaStep=0;
            Logger.Information("[QA6] Complete");
            return;
        }
        if(qa645CaseStarted==0) qa645CaseStarted=now;
        if(now-qa645CaseStarted<400) return;
        var tag=$"native-parry-{qa645ParryCase}";
        bool turnsGuest=qa645ParryCase%2==0, grenade=qa645ParryCase>=2, turnHere=turnsGuest==Qa645IsGuest;
        if (_localFakeDead) return;
        me.maxLife=me.life=50000;
        if(QaSeen(tag+"-guest") && QaSeen(tag+"-host"))
        {
            qa645ParryCase++;
            qa645CaseStarted=now;
            qa645TriedShots.Clear();
            qa647DrawProjectile=null;
            qa647NativeProjectileDraws=qa647NativeIncomingDraws=qa647IncomingOwner=0;
            qa647SawTurnAt=0;
            qa645ParryArmed=false;
            return;
        }
        if(QaSeen(tag+"-"+qaRole)) return;
        if(!Qa645IsGuest && !QaSeen(tag+"-target"))
        {
            var source=Enumerable.Range(0,level.entities.length)
                .Select(i=>level.entities.getDyn(i)).OfType<Mob>()
                .Where(m=>!m.destroyed && m.life>0 && (grenade?m is dc.en.mob.Grenader:m is dc.en.mob.Archer))
                .OrderBy(m=>Math.Abs(m.cx-me.cx)).FirstOrDefault(m=>MobSync.ApiTryGetSyncId(m)>0);
            if(source==null) return;
            Qa644Write(tag+"-target",$"{MobSync.ApiTryGetSyncId(source)},{source.cx},{source.cy}");
            Logger.Information("[QA645][NATIVE-PARRY] selected existing native {Type} id={Id} at {X},{Y}",source.GetType().Name,MobSync.ApiTryGetSyncId(source),source.cx,source.cy);
        }
        if(!QaSeen(tag+"-target")) return;
        var info=System.IO.File.ReadAllText(QaBarrier(tag+"-target")).Split(',');
        int id=int.Parse(info[0]), x=int.Parse(info[1]), y=int.Parse(info[2]);
        if(Qa645Scenario=="parry647natural") qa647IncomingOwner=id;
        var sourceMob=MobSync.ApiTryGetMobBySyncId(id);
        if(sourceMob==null || sourceMob.destroyed) return;
        if(!QaSeen(tag+"-placed-"+qaRole))
        {
            var position=Math.Max(2,x-(turnHere?4:7));
            me.setPosCase(position,y,null,null);
            me.dir=1;
            if (turnHere)
            {
                me.inventory.removeAllEquipments();
                var item=InventItem.Class.fromItem("StartShield".AsHaxeString(),null);
                me.inventory.add(item);
                me.inventory.equip(item);
                me.onEquipedItemsChange(Ref<bool>.Null,Ref<bool>.Null,Ref<bool>.Null);
            }
            QaMark(tag+"-placed-"+qaRole);
        }
        if(!QaSeen(tag+"-placed-host") || !QaSeen(tag+"-placed-guest")) return;
        if(QaSeen($"parry-real-turn-{qa645ParryCase}"))
        {
            if (Qa645Scenario=="parry647natural")
            {
                if(turnHere)
                {
                    if(QaSeen($"parry647-render-{qa645ParryCase}")) QaMark(tag+"-"+qaRole);
                }
                else
                {
                    if(qa647SawTurnAt==0) qa647SawTurnAt=now;
                    if(displays.Values.Any(v=>v.ReflectedKind>0)) {QaFail("unexpected reflected proxy after selected visual-only degradation");return;}
                    if(qa647NativeIncomingDraws>0 && now-qa647SawTurnAt>500)
                    {
                        Logger.Information("[QA647][PROJECTILE] Other player drew actual incoming shot, no bounced proxy role={Role} case={Case} renders={N}",
                            qaRole,qa645ParryCase,qa647NativeIncomingDraws);
                        QaMark(tag+"-"+qaRole);
                    }
                }
            }
            else if (turnHere) QaMark(tag+"-"+qaRole);
            else
            {
                int peer=turnsGuest?2:1;
                if (displays.Any(d=>d.Key.Peer==peer && d.Value.ReflectedKind==(grenade?2:1) &&
                    qa645RenderedFrames.TryGetValue(d.Key,out int frames)&&frames>=1) ||
                    qa645FrameKinds.Any(d=>d.Key.Peer==peer && d.Value==(grenade?2:1) && qa645RenderedFrames.TryGetValue(d.Key,out int k)&&k>=1))
                {
                    Logger.Information("[QA645][NATIVE-PARRY][PASS] watcher={Role} nativeCase={Case} incomingOwner={Id} peer={Peer} renderedPairs>=1",qaRole,qa645ParryCase,id,peer);
                    QaMark(tag+"-"+qaRole);
                }
            }
            return;
        }
        if (!turnHere || now<qa645NextParry) return;
        var nativeWeapons=me.weaponsManager?.mainWeapons;
        qa645Shield=null;
        for(int i=0;nativeWeapons!=null && i<nativeWeapons.length;i++)
            if(nativeWeapons.getDyn(i) is dc.tool.weap.BaseShield shield) { qa645Shield=shield;break; }
        if(qa645Shield==null) return;
        double heroX=(me.cx+me.xr)*24, heroY=(me.cy+me.yr)*24;
        foreach(var (bullet,shot) in projectiles)
        {
            if(bullet.destroyed || grenade && bullet is not dc.en.gr.EnemyGrenade ||
                !grenade && bullet is not Bullet) continue;
            var incoming=shot.Point(bullet);
            if(incoming.Owner!=id || Math.Abs(incoming.X-heroX)>96 ||
                Math.Abs(incoming.Y-heroY)>64) continue;
            // The chosen natural Archer shoots one ledge up from the hero's floor.
            // Put the test player on the incoming trajectory like a jump would;
            // leave the projectile, collision, and native shield input untouched.
            double alignedY=heroY+incoming.Y-(me.get_headY()+7);
            me.setPosPixel(heroX,alignedY);
            me.fallStartY=alignedY;
            if(Math.Abs(incoming.X-heroX)>(grenade?40:42) ||
                !qa645TriedShots.Add(bullet.__uid)) continue;
            qa645NextParry=now+150;
            qa645ParryArmed=true;
            me.dir=incoming.X>=heroX?1:-1;
            // Same shield start as normal input. Do not call counterBullet, counterGrenade,
            // send synthetic packets, or directly construct a reflected projectile.
            bool used=qa645Shield.tryToUse();
            Logger.Information("[QA645][NATIVE-PARRY] shield input role={Role} shot={Id} dx={Dx} distance={Gap:F0} height={Y:F0} used={Used}",
                qaRole,shot.Id,bullet.dx,incoming.X-heroX,incoming.Y-heroY,used);
            break;
        }
    }

    private int qa645ViewPhase;
    private Mob? qa645Orphan;
    private long qa645OrphanAt;
    private int qa645OrphanVisibleChecks;
    private long qa645ViewPositionAt,qa645ViewNextLog;
    private (int Id,int Ax,int Ay,int Bx,int By)? qa645ViewTargets;

    private void ProbeView645(long now)
    {
        if(qa645Deadline==0) qa645Deadline=now+145000;
        if(now>qa645Deadline || QaSeen("failed")) {QaFail($"QA645 viewport phase={qa645ViewPhase}");return;}
        if(!Qa644Ready(requireControls:false)) return;
        me.maxLife=me.life=50000;
        if(Area!="PrisonStart")
        {
            if(Area!="T_Courtyard" || qa645ViewPhase<4) return;
            QaMark("view645-passage-"+qaRole);
            if(!QaSeen("view645-passage-host") || !QaSeen("view645-passage-guest")) return;
            if (!Qa645IsGuest)
            {
                if (Enumerable.Range(0,me._level.entities.length).Select(i=>me._level.entities.getDyn(i)).OfType<Mob>()
                    .Any(m=>!m.destroyed && m.life>0 && m._team==me._level.teamMob))
                { QaFail("QA645 host passage wasn’t empty");return; }
                QaMark("view645-host-no-entity");
            }
            else if (QaSeen("view645-host-no-entity"))
            {
                if(qa645Orphan==null)
                {
                    int tier=1;
                    qa645Orphan=Mob.Class.create("Zombie".AsHaxeString(),me._level,me.cx+2,me.cy,1,Ref<int>.From(ref tier));
                    qa645OrphanAt=now;
                    qa645TrackedMob=qa645Orphan;
                    return;
                }
                if(qa645Orphan is {destroyed:false} ghost)
                {
                    if(ghost._isOnScreen() && now-qa645OrphanAt>150)
                    {
                        if(MobSync.ApiTryGetSyncId(ghost)>0 || qa645LastMobDraw)
                        { QaFail("QA645 local-only orphan showed in an otherwise empty host viewport");return; }
                        qa645OrphanVisibleChecks++;
                    }
                    return;
                }
                if(qa645OrphanVisibleChecks<2)
                { QaFail("QA645 orphan disposed before its on-screen suppression was evaluated");return; }
                Logger.Information("[QA645][VIEW][PASS] local-only orphan absent from GPU draw and removed; host native roster empty; onCameraSamples={Samples}",qa645OrphanVisibleChecks);
                QaMark("view645-orphan-suppressed");
            }
            if(!QaSeen("view645-orphan-suppressed")) return;
            qaStep=0;
            Logger.Information("[QA645][VIEW][PASS] guest native exit and both peers in T_Courtyard");
            Logger.Information("[QA6] Complete");
            return;
        }
        var level=me._level;
        var cfg=QaBarrier("view645-points");
        if(!Qa645IsGuest && !QaSeen("view645-points"))
        {
            var mobs=Enumerable.Range(0,level.entities.length).Select(i=>level.entities.getDyn(i)).OfType<Mob>()
                .Where(m=>!m.destroyed && m.life>0 && !m.hidden && m.hasGravity && MobSync.ApiTryGetSyncId(m)>0).ToArray();
            var a=mobs.OrderBy(m=>Math.Abs(m.cx-me.cx)+Math.Abs(m.cy-me.cy)).FirstOrDefault();
            var b=a==null?null:mobs.OrderByDescending(m=>Math.Abs(m.cx-a.cx)).FirstOrDefault();
            if(a==null || b==null || Math.Abs(a.cx-b.cx)<45) return;
            // Use two native enemy ground positions on the real map. The fixture relocates
            // exactly one host-owned mob, never fakes a network state or camera bounds.
            Qa644Write("view645-points",$"{MobSync.ApiTryGetSyncId(a)},{a.cx},{a.cy},{b.cx},{b.cy}");
        }
        if(!QaSeen("view645-points")) return;
        if(qa645ViewTargets==null)
        {
            var d=System.IO.File.ReadAllText(cfg).Split(',').Select(int.Parse).ToArray();
            qa645ViewTargets=(d[0],d[1],d[2],d[3],d[4]);
        }
        var (targetId,ax,ay,bx,by)=qa645ViewTargets.Value;
        var tracked=MobSync.ApiTryGetMobBySyncId(targetId);
        qa645TrackedMob=tracked;
        if(qa645ViewPhase>=4)
        {
            if(Qa645IsGuest && !QaSeen("view645-trigger"))
            {
                var door=Enumerable.Range(0,level.entities.length).Select(i=>level.entities.getDyn(i)).OfType<dc.en.inter.Exit>()
                    .FirstOrDefault(e=>!e.destroyed && e.destLevel?.ToString()=="T_Courtyard");
                if(door==null) return;
                QaMark("view645-trigger");
                me.setPosCase(door.cx,door.cy,null,null);
                door.onActivate(me,false);
            }
            return;
        }
        string tag=$"view645-step-{qa645ViewPhase}";
        if(QaSeen(tag+"-host")&&QaSeen(tag+"-guest"))
        {
            qa645ViewPhase++;
            qa645ViewPositionAt=0;
            return;
        }
        if(tracked is not {destroyed:false,life:>0}) return;
        bool atB=qa645ViewPhase is 1 or 2;
        bool visible=qa645ViewPhase switch {1=>!Qa645IsGuest,2=>Qa645IsGuest,_=>true};
        int tx=atB?bx:ax,ty=atB?by:ay;
        if(QaSeen(tag+"-"+qaRole)) return;
        if(qa645ViewPositionAt==0)
        {
            qa645ViewPositionAt=now;
            int playerX=visible?tx:(atB?ax:bx), playerY=visible?ty:(atB?ay:by);
            me.setPosCase(playerX+2,playerY,null,null);
#if TOGETHER_QA
            if(!Qa645IsGuest)
            {
                tracked.setPosCase(tx,ty,null,null);
                tracked.dx=tracked.dy=tracked.bdx=tracked.bdy=0;
                tracked.fallStartY=(tracked.cy+tracked.yr)*24;
            }
#endif
            QaMark(tag+"-placed-"+qaRole);
        }
        if(now-qa645ViewPositionAt<1900 || !QaSeen(tag+"-placed-host") || !QaSeen(tag+"-placed-guest")) return;
        var localScope=CurrentWorldScope;
        bool viewport=tracked._isOnScreen(), nativeSprite=tracked.spr is {destroyed:false,parent:not null,visible:true};
        bool nearPosition=Math.Abs(tracked.cx-tx)<9 && Math.Abs(tracked.cy-ty)<6;
        if(now>=qa645ViewNextLog)
        {
            qa645ViewNextLog=now+1500;
            Logger.Information("[QA645][VIEW] role={Role} phase={Phase} id={Id} player={Px},{Py} pos={X},{Y} target={TX},{TY} viewport={View} sprite={Sprite} draw={Draw} HP={Hp}/{Max}",
                qaRole,qa645ViewPhase,targetId,me.cx,me.cy,tracked.cx,tracked.cy,tx,ty,viewport,nativeSprite,qa645LastMobDraw,tracked.life,tracked.maxLife);
        }
        if(!nearPosition || viewport!=visible || visible && (!nativeSprite || !qa645LastMobDraw) || !visible && qa645LastMobDraw) return;
        if(qa645ViewPhase==2 && Environment.GetEnvironmentVariable("QA_MAPS")=="farhit")
        {
            if(Qa645IsGuest && !QaSeen("648-far-strike"))
            {
                Qa644Write("648-far-strike",tracked.life.ToString());
                me.setPosCase(tracked.cx-1,tracked.cy,null,null);
                _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,7,null,tracked);
                return;
            }
            if(!QaSeen("648-far-strike"))return;
            int hpBefore=int.Parse(System.IO.File.ReadAllText(QaBarrier("648-far-strike")));
            if(tracked.life>=hpBefore)return;
            Logger.Information("[QA648][FAR][PASS] same id={Id} role={Role} viewport={View} draw={Draw} native attack HP {Before}->{After}",targetId,qaRole,viewport,qa645LastMobDraw,hpBefore,tracked.life);
        }
        Qa644Write(tag+"-facts-"+qaRole,$"{localScope},{targetId},{tracked.GetType().Name},{tracked.cx},{tracked.cy},{tracked.life},{tracked.maxLife},{viewport},{qa645LastMobDraw}");
        QaMark(tag+"-"+qaRole);
        Logger.Information("[QA645][VIEW][PASS] phase={Phase} role={Role} identified id={Id} viewport={View} nativeDraw={Draw}",
            qa645ViewPhase,qaRole,targetId,viewport,qa645LastMobDraw);
    }

    private int qa645WarnPhase,qa645WarnMobId;
    private long qa645WarnPositionAt,qa645WarnReceiptAt;
    private (int Phase,int Serial,double X,double Y)? qa645WarnCapture;

    private void QaAttackWarning645(Mob mob,int serial,bool source)
    {
        if(Qa645Scenario!="warn645" || qa645WarnPhase>=3 || qa645WarnMobId!=MobSync.ApiTryGetSyncId(mob) ||
            !QaSeen($"warn-position-{qa645WarnPhase}-host") || !QaSeen($"warn-position-{qa645WarnPhase}-guest") ||
            Environment.TickCount64-qa645WarnPositionAt<500) return;
        if(!source && qa645WarnPhase==1)
        {
            QaFail("QA645 off-screen guest warning incorrectly rendered");
            return;
        }
        var role=source?"host":"guest";
        var tag=$"warn-native-{qa645WarnPhase}-{role}";
        if(QaSeen(tag)) return;
        Qa644Write(tag,$"{serial},{CurrentWorldScope},{qa645WarnMobId}");
        Logger.Information("[QA645][WARN] native effect role={Role} serial={Serial} mob={Id} phase={Phase} camera={View}",role,serial,qa645WarnMobId,qa645WarnPhase,mob._isOnScreen());
        if(mob._isOnScreen())
            qa645WarnCapture=(qa645WarnPhase,serial,mob.get_headX(),mob.get_headY());
    }

    private void QaAttackReceipt645(AttackCue cue)
    {
        if(Qa645Scenario!="warn645" || qa645WarnPhase!=1 || cue.MobId!=qa645WarnMobId ||
            !QaSeen("warn-position-1-host") || !QaSeen("warn-position-1-guest") ||
            Environment.TickCount64-qa645WarnPositionAt<500 || qa645WarnReceiptAt!=0) return;
        qa645WarnReceiptAt=Environment.TickCount64;
        Logger.Information("[QA645][WARN] received same-room host warning with guest off-screen serial={Serial} id={Id}",cue.Serial,cue.MobId);
    }

    private void Qa645WarningRender(dc.pr.Level level)
    {
        if(qa645WarnCapture is not {} c || level.viewport?.getNormalizeScreenPos(c.X,c.Y) is not {} pixel) return;
        qa645WarnCapture=null;
        try
        {
            Qa645ReadWorldPng(level,QaBarrier($"warn-frame-{c.Phase}-{qaRole}")+".png");
            Qa644Write($"warn-frame-{c.Phase}-{qaRole}-facts",FormattableString.Invariant($"{c.Serial},{pixel.x},{pixel.y},{CurrentWorldScope}"));
            QaMark($"warn-frame-{c.Phase}-{qaRole}");
        }
        catch(Exception ex){Qa645ReportFrameFailure(ex);}
    }

    private void ProbeWarning645(long now)
    {
        if(qa645Deadline==0) qa645Deadline=now+95000;
        if(now>qa645Deadline || QaSeen("failed")) {QaFail($"QA645 warning stage={qa645WarnPhase}");return;}
        if(!Qa644Ready(requireControls:false)) return;
        var level=me._level;
        me.maxLife=me.life=50000;
        if(Area=="T_Courtyard" && qa645WarnPhase>=3)
        {
            if(pendingAttackCues.Count!=0) {QaFail("QA645 old-level warning queue not empty");return;}
            QaMark("warn-exit-"+qaRole);
            if(!QaSeen("warn-exit-guest") || !QaSeen("warn-exit-host")) return;
            Logger.Information("[QA645][WARN][PASS] Native archer cue, opposite cameras, empty next room");
            qaStep=0;
            Logger.Information("[QA6] Complete");
            return;
        }
        if(Area!="PrisonStart") return;
        if(!Qa645IsGuest && !QaSeen("warn-target"))
        {
            var mobs=Enumerable.Range(0,level.entities.length).Select(i=>level.entities.getDyn(i)).OfType<Mob>().ToArray();
            var source=mobs.OfType<dc.en.mob.Archer>().OrderBy(m=>Math.Abs(m.cx-me.cx))
                .FirstOrDefault(m=>!m.destroyed && MobSync.ApiTryGetSyncId(m)>0);
            var far=source==null?null:mobs.Where(m=>!m.destroyed).OrderByDescending(m=>Math.Abs(m.cx-source.cx)).FirstOrDefault();
            if(source==null || far==null || Math.Abs(source.cx-far.cx)<50) return;
            Qa644Write("warn-target",$"{MobSync.ApiTryGetSyncId(source)},{source.cx},{source.cy},{far.cx},{far.cy}");
        }
        if(!QaSeen("warn-target")) return;
        var d=System.IO.File.ReadAllText(QaBarrier("warn-target")).Split(',').Select(int.Parse).ToArray();
        qa645WarnMobId=d[0];
        if (qa645WarnPhase>=3)
        {
            if(Qa645IsGuest&&!QaSeen("warn-trigger"))
            {
                var door=Enumerable.Range(0,level.entities.length).Select(i=>level.entities.getDyn(i)).OfType<dc.en.inter.Exit>()
                    .FirstOrDefault(e=>!e.destroyed && e.destLevel?.ToString()=="T_Courtyard");
                if(door==null) return;
                QaMark("warn-trigger");
                me.setPosCase(door.cx,door.cy,null,null);
                door.onActivate(me,false);
            }
            return;
        }
        string tag=$"warn-phase-{qa645WarnPhase}";
        if(QaSeen(tag+"-host") && QaSeen(tag+"-guest"))
        {
            qa645WarnPhase++;
            qa645WarnPositionAt=0;
            return;
        }
        if(QaSeen(tag+"-"+qaRole)) return;
        if(qa645WarnPositionAt==0)
        {
            qa645WarnPositionAt=now;
            bool far=qa645WarnPhase==1 && Qa645IsGuest || qa645WarnPhase==2 && !Qa645IsGuest;
            me.setPosCase(far?d[3]:Math.Max(2,d[1]-5),far?d[4]:d[2],null,null);
            QaMark($"warn-position-{qa645WarnPhase}-{qaRole}");
        }
        if(qa645WarnPhase==1 && Qa645IsGuest)
        {
            if(qa645WarnReceiptAt==0 || now-qa645WarnReceiptAt<700) return;
            if(QaSeen("warn-native-1-guest")) {QaFail("QA645 old/off-camera warning escaped");return;}
        }
        else
        {
            if(!QaSeen($"warn-native-{qa645WarnPhase}-{qaRole}")) return;
            if(qa645WarnPhase!=2 || Qa645IsGuest)
                if(!QaSeen($"warn-frame-{qa645WarnPhase}-{qaRole}")) return;
        }
        QaMark(tag+"-"+qaRole);
    }

    private bool Dispatch645(long now)
    {
        if(Qa645Scenario is not ("slots645" or "slotsload645" or "slotsfresh645" or "parry645" or "parry647natural" or "view645" or "warn645")) return false;
        if (qaStep>=3 && now>=qaNext)
        {
            qaNext=now+(Qa645Scenario is "parry645" or "parry647natural"?18:160);
            if(Qa645Scenario is "parry645" or "parry647natural") ProbeNaturalParry645(now);
            else if(Qa645Scenario=="view645") ProbeView645(now);
            else if(Qa645Scenario=="warn645") ProbeWarning645(now);
            else ProbeSlots645(now);
        }
        return true;
    }
}
#endif
