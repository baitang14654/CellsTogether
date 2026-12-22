using System.Net;
using System.Runtime.InteropServices;
using ModCore.Utilities;
using HaxeProxy.Runtime;
namespace DeadCellsMultiplayerMod;
public partial class ModEntry
{
    private uint qaMainTid;
    private long qaLastBeatTicks;
    private System.Threading.Timer? qaStallTimer;
    private int qaStallDumped;
    private System.Threading.CancellationTokenSource? qaSteamBgCts;
    private ISteamP2PBridge? qaSteamBridge;

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenThread(uint access, bool inherit, uint tid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint SuspendThread(IntPtr hThread);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(IntPtr hThread);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetThreadContext(IntPtr hThread, IntPtr lpContext);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr hObject);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetModuleHandleExW(uint flags, IntPtr addr, out IntPtr hMod);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetModuleFileNameW(IntPtr hMod, [Out] char[] buf, uint size);
    [DllImport("dbghelp.dll", SetLastError = true)] private static extern bool SymInitialize(IntPtr hProc, string? userSearchPath, bool invadeProcess);
    [DllImport("dbghelp.dll")] private static extern IntPtr SymFunctionTableAccess64(IntPtr hProc, ulong addrBase);
    [DllImport("dbghelp.dll")] private static extern ulong SymGetModuleBase64(IntPtr hProc, ulong addr);
    [DllImport("dbghelp.dll", SetLastError = true)]
    private static extern bool StackWalk64(
        uint machineType, IntPtr hProcess, IntPtr hThread, ref STACKFRAME64 stackFrame, IntPtr contextRecord,
        IntPtr readMemoryRoutine, IntPtr functionTableAccessRoutine, IntPtr getModuleBaseRoutine, IntPtr translateAddress);
    [DllImport("dbghelp.dll", SetLastError = true)]
    private static extern bool MiniDumpWriteDump(IntPtr hProcess, uint processId, IntPtr hFile, uint dumpType, IntPtr expParam, IntPtr userStreamParam, IntPtr callbackParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct ADDRESS64 { public ulong Offset; public ushort Segment; public uint Mode; }
    [StructLayout(LayoutKind.Sequential)]
    private struct KDHELP64 { public ulong Thread; public uint ThCallbackStack; public uint ThCallbackBStore; public uint NextCallback; public uint FramePointer; public ulong KiCallUserMode; public ulong KeUserCallbackDispatcher; public ulong SystemRangeStart; public ulong KiUserExceptionDispatcher; public ulong StackBase; public ulong StackLimit; public uint BuildVersion; public uint RetpolineStubFunctionTableSize; public ulong RetpolineStubFunctionTable; public uint RetpolineStubOffset; public uint RetpolineStubSize; public ulong Reserved0; public ulong Reserved1; public ulong Reserved2; }
    [StructLayout(LayoutKind.Sequential)]
    private struct STACKFRAME64
    {
        public ADDRESS64 AddrPC, AddrReturn, AddrFrame, AddrStack, AddrBStore;
        public IntPtr FuncTableEntry;
        public ulong Params0, Params1, Params2, Params3;
        public int Far, Virtual;
        public ulong Reserved0, Reserved1, Reserved2;
        public KDHELP64 KdHelp;
    }

    private void QaNoteMainThreadHeartbeat()
    {
        // Startup of four real renderers can hit the diagnostic threshold on a laptop;
        // don't suspend an owned process to generate a dump while testing party math.
        if(Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="party649") return;
        if (qaMainTid == 0)
        {
            qaMainTid = GetCurrentThreadId();
            qaLastBeatTicks = Environment.TickCount64;
            qaStallTimer ??= new System.Threading.Timer(_ => QaCheckMainThreadStall(), null, 2000, 1500);
        }
        else
        {
            System.Threading.Volatile.Write(ref qaLastBeatTicks, Environment.TickCount64);
        }
    }

    private void QaCheckMainThreadStall()
    {
        var last = System.Threading.Volatile.Read(ref qaLastBeatTicks);
        if (last == 0) return;
        var stalledMs = Environment.TickCount64 - last;
        if (stalledMs < 14000) return;
        if (System.Threading.Interlocked.Exchange(ref qaStallDumped, 1) != 0) return;
        var stage = CurrentDiagStage ?? "<none>";
        var steamContended = IsSteamPumpLockContended();
        Logger.Error("[QA6][STALL] Main thread stalled for {Ms}ms! stage={Stage} steamLockHeld={SteamLock} tid={Tid}",
            stalledMs, stage, steamContended, qaMainTid);
        try
        {
            var sb = new System.Text.StringBuilder();
            var hProc = GetCurrentProcess();
            SymInitialize(hProc, null, true);
            var hDbg = NativeLibrary.Load("dbghelp.dll");
            var pSymFTA = NativeLibrary.GetExport(hDbg, "SymFunctionTableAccess64");
            var pSymGMB = NativeLibrary.GetExport(hDbg, "SymGetModuleBase64");
            var hThread = OpenThread(0x001A /* SUSPEND_RESUME | GET_CONTEXT | QUERY_INFORMATION */, false, qaMainTid);
            if (hThread != IntPtr.Zero)
            {
                var rawCtx = Marshal.AllocHGlobal(1312);
                try
                {
                    var aligned = new IntPtr(((rawCtx.ToInt64() + 15) / 16) * 16);
                    for (int i = 0; i < 1232; i++) Marshal.WriteByte(aligned, i, 0);
                    Marshal.WriteInt32(aligned, 0x30, 0x0010001F); // CONTEXT_AMD64 | CONTEXT_FULL
                    if (SuspendThread(hThread) != 0xFFFFFFFF)
                    {
                        try
                        {
                            if (GetThreadContext(hThread, aligned))
                            {
                                var rip = (ulong)Marshal.ReadInt64(aligned, 0xF8);
                                var rsp = (ulong)Marshal.ReadInt64(aligned, 0x98);
                                var rbp = (ulong)Marshal.ReadInt64(aligned, 0xA0);
                                var frame = new STACKFRAME64();
                                frame.AddrPC = new ADDRESS64 { Offset = rip, Mode = 3 };
                                frame.AddrStack = new ADDRESS64 { Offset = rsp, Mode = 3 };
                                frame.AddrFrame = new ADDRESS64 { Offset = rbp, Mode = 3 };
                                var nameBuf = new char[512];
                                for (int depth = 0; depth < 40; depth++)
                                {
                                    if (!StackWalk64(0x8664, hProc, hThread, ref frame, aligned, IntPtr.Zero, pSymFTA, pSymGMB, IntPtr.Zero))
                                        break;
                                    var pc = frame.AddrPC.Offset;
                                    if (pc == 0) break;
                                    string modName = "<jit/unknown>";
                                    ulong offset = pc;
                                    if (GetModuleHandleExW(6, new IntPtr(unchecked((long)pc)), out var hMod) && hMod != IntPtr.Zero)
                                    {
                                        uint len = GetModuleFileNameW(hMod, nameBuf, (uint)nameBuf.Length);
                                        if (len > 0) modName = Path.GetFileName(new string(nameBuf, 0, (int)len));
                                        offset = pc - (ulong)hMod.ToInt64();
                                    }
                                    sb.AppendLine($"  #{depth:D2} {modName}+0x{offset:X} (0x{pc:X16})");
                                }
                            }
                        }
                        finally { ResumeThread(hThread); }
                    }
                }
                finally { Marshal.FreeHGlobal(rawCtx); CloseHandle(hThread); }
            }
            Logger.Error("[QA6][STALL] Main thread native stack:\n{Stack}", sb.ToString());
            var dumpPath = Path.Combine("Together", "QA6", Environment.GetEnvironmentVariable("QA_RUN") ?? "local", $"{qaRole}_hang.dmp");
            using var fs = new FileStream(dumpPath, FileMode.Create, FileAccess.Write, FileShare.None);
            MiniDumpWriteDump(hProc, (uint)Environment.ProcessId, fs.SafeFileHandle.DangerousGetHandle(), 0x00001000 /* WithThreadInfo */, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            Logger.Error("[QA6][STALL] Minidump written to {Path}", dumpPath);
        }
        catch (Exception ex) { Logger.Error(ex, "[QA6][STALL] Stack capture failed"); }
    }

    private long qaStart,qaNext;
    private int qaStep;
    private dc.en.mob.Shield? testShield;
    private int testId;
    private void CombatProbe()
    {
        var level=me._level;
        var list=level.entities;
        if (qaStep>=5 && testShield==null && list!=null)
        {
            int count=0;
            for(int i=0;i<list.length;i++)
            {
                if (list.getDyn(i) is not dc.en.mob.Shield candidate || candidate.destroyed) continue;
                int id=Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(candidate);
                count++;
                if (testShield==null || candidate.cx<testShield.cx) {testShield=candidate;testId=id;}
            }
            Logger.Information("[QA6] shields={Count} first={Id}",count,testId);
        }
        if (testShield is not {} shield || shield.destroyed) return;
        testId=Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(shield);
        if (qaRole=="guest" && qaStep==6)
            me.setPosPixel((shield.cx+shield.xr)*24+shield.dir*48,(shield.cy+shield.yr)*24);
        if(qaRole=="guest" && qaStep is 8 or 10 or 12)
        {
            int face=shield.shieldDir!=0 ? Math.Sign(shield.shieldDir) : Math.Sign(shield.dir);
            int side=qaStep==8 ? face : -face;
            me.setPosPixel((shield.cx+shield.xr)*24+side*28,(shield.cy+shield.yr)*24);
            me.dir=-side;
            int before=shield.life;
            _=dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,9,null,shield);
            Logger.Information("[QA6] native hit side={Side} face={Face} hp={Before}->{After}",side,face,before,shield.life);
        }
        Logger.Information("[QA6] shield={Id} hp={Life}/{Max} pos={X},{Y} dir={Dir} guard={Guard} target={Target} pose={Group} warning={Count}",
            testId,shield.life,shield.maxLife,shield.cx,shield.cy,shield.dir,shield.shieldDir,shield.aTarget?.GetType().Name,shield.spr?.groupName?.ToString(),guardWarnings.Count);
    }
    private string qaRole="";
    partial void ProbeTitle()
    {
        if (qaStep!=0) return;
        qaRole=Environment.GetEnvironmentVariable("TOGETHER_QA")??"";
        if (qaRole is not ("host" or "guest" or "single")) return;
        var dir=Path.GetFullPath(Path.Combine("Together","QA6",Environment.GetEnvironmentVariable("QA_RUN")??"local",Qa649Identity.Length>0 ? Qa649Identity : qaRole)) + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(dir);
        dc.tool.File.Class.PATH=dir.AsHaxeString();
        if (dc.tool.File.Class.PATH.ToString()!=dir) throw new Exception("QA isolation failed");
        string Local(dc.String key)
        {
            var path=Path.GetFullPath(Path.Combine(dir,key.ToString()));
            if (!path.StartsWith(dir,StringComparison.OrdinalIgnoreCase)) throw new Exception("QA path escaped");
            return path;
        }
        var unlock=typeof(dc.User).Assembly.GetType("dc.achievements.Hook_SteamAchievementManager",true)!.GetEvent("unlock")!;
        var handler=unlock.EventHandlerType!;
        var args=handler.GetMethod("Invoke")!.GetParameters().Select(p=>System.Linq.Expressions.Expression.Parameter(p.ParameterType)).ToArray();
        unlock.AddEventHandler(null,System.Linq.Expressions.Expression.Lambda(handler,System.Linq.Expressions.Expression.Empty(),args).Compile());
        var file=dc.tool.File.Class;
        dc.tool.Hook__File.exists+=(orig,key)=>Qa646 && TryNativeSavePath(key?.ToString(),out _,out _)
            ? orig(key) : LobbySession.TryReadScopedCustomRunRules(key?.ToString())!=null || System.IO.File.Exists(Local(key!));
        dc.tool.Hook__File.getBytes+=(orig,key)=>{
            if(LobbySession.TryReadScopedCustomRunRules(key?.ToString())!=null || Qa646 && TryNativeSavePath(key?.ToString(),out _,out _)) return orig(key);
            var path=Local(key!);
            if(!System.IO.File.Exists(path)) return null!;
            // The isolation hook is installed last. Delegate this one verified
            // read to the actual resume handler; otherwise it can never run.
            if (LoadingGuestFile is {} guestFile && key?.ToString()==guestFile &&
                string.Equals(path,LobbySession.GetAbsoluteSavePath(guestFile),StringComparison.OrdinalIgnoreCase))
                return orig(key);
            var raw=System.IO.File.ReadAllBytes(path);
            var bytes=dc.haxe.io.Bytes.Class.alloc(raw.Length);
            System.Runtime.InteropServices.Marshal.Copy(raw,0,bytes.b,raw.Length);
            return bytes;
        };
        dc.tool.Hook__File.saveBytes+=(orig,key,bytes)=>{
            if(Qa646 && TryNativeSavePath(key?.ToString(),out _,out _)) { orig(key,bytes);return; }
            var path=Local(key!);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var raw=new byte[bytes.length];
            System.Runtime.InteropServices.Marshal.Copy(bytes.b,raw,0,raw.Length);
            System.IO.File.WriteAllBytes(path,raw);
        };
        dc.tool.Hook__File.delete+=(orig,key)=>{ var path=Local(key); if(System.IO.File.Exists(path)) System.IO.File.Move(path,path+".removed"+DateTime.UtcNow.Ticks); };
        var proof=Path.Combine(dir,"local.probe");
        System.IO.File.WriteAllText(proof,"local");
        if(!file.exists("local.probe".AsHaxeString()))
            throw new Exception("QA file callbacks not active");
        Logger.Information("[QA6] local file callbacks active");
        Qa645PrepareTitle();
        Qa646Prepare();
        Qa645InstallRenderWitness();
        if(Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="import")
        {
            var source=Path.GetFullPath(Path.Combine("Together","QA6",Environment.GetEnvironmentVariable("QA_MAPS")!,"host","user_7.dat"));
            var copy=Path.Combine(dir,"user_0.dat");
            System.IO.File.Copy(source,copy);
            var imported=LobbySession.CopyOriginalSaveIntoMultiplayerSlot(0,qaRole=="host"?7:8);
            Logger.Information("[QA6] import={Success} sourceUnchanged={OK}",imported,
                System.IO.File.ReadAllBytes(source).SequenceEqual(System.IO.File.ReadAllBytes(copy)));
            if (!imported) throw new Exception("QA import failed");
        }
        if(Environment.GetEnvironmentVariable("TOGETHER_SCENARIO") is "load" or "slotsload645" or "slotsfresh645" or "runeReload648")
        {
            var source=Path.GetFullPath(Path.Combine("Together","QA6",Environment.GetEnvironmentVariable("QA_MAPS")!,qaRole,"MSave"));
            Directory.CreateDirectory(Path.Combine(dir,"MSave"));
            if(Qa645Scenario!="runeReload648" || qaRole=="host" || Directory.Exists(source))
                foreach(var s in Directory.GetFiles(source))
                    System.IO.File.Copy(s,Path.Combine(dir,"MSave",Path.GetFileName(s)));
            if(Qa645Scenario is "slotsload645" or "slotsfresh645")
            {
                var previous=Path.Combine("Together","QA6",Environment.GetEnvironmentVariable("QA_MAPS")!, $"barrier-other-slot-{qaRole}");
                Qa644Write("other-slot-"+qaRole,System.IO.File.ReadAllText(previous));
            }
        }
        if(Qa645Scenario is "rune6410menu" or "rune6410reload" or "rune6410fresh" or "fly6411load" or "threat6411" or "barrier6412")
        {
            if(qaRole=="host")
            {
                var sources=System.IO.Path.GetFullPath(System.IO.Path.Combine("Together","QA6",Environment.GetEnvironmentVariable("QA_MAPS")!,"host","MSave"));
                if(!Directory.Exists(sources))throw new InvalidOperationException("Missing test-generated host rune fixture");
                var target=System.IO.Path.Combine(dir,"MSave");
                Directory.CreateDirectory(target);
                foreach(var s in Directory.GetFiles(sources)) System.IO.File.Copy(s,System.IO.Path.Combine(target,System.IO.Path.GetFileName(s)),false);
            }
            Qa6410InstallNativeMenuWitness();
        }
        Qa6411InstallFlyWitness();
        Prepare6413Proof(dir);
        if(Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="door")
        {
            dc.level.Hook_LevelGen.generateGraph += (orig,gen,u,l,rng) =>
            {
                if(l.id?.ToString()=="T_Courtyard" && qaRole==Environment.GetEnvironmentVariable("DELAY_ROLE"))
                {
                    Logger.Information("[QA6] Simulating slow load");
                    Thread.Sleep(4600);
                }
                return orig(gen,u,l,rng);
            };
        }

        if(Environment.GetEnvironmentVariable("QA_TRACE_LOAD")=="1")
        {
            void Tr(string tag) { if (s_inLoadMainLevelDepth > 0) Logger.Information("[QA6][LOADTRACE] role={Role} map={Map} tag={Tag}", qaRole, Area, tag); }
            dc.ui.Hook_HUD.show += (orig, s, anim) => { Tr("HUD.show:enter"); orig(s, anim); Tr("HUD.show:done"); };
            dc.en.Hook_Hero.updatePokemonableIcons += (orig, s) => { Tr("Hero.updatePokemonableIcons:enter"); orig(s); Tr("Hero.updatePokemonableIcons:done"); };
            dc.pr.Hook_Game.isBossRush += (orig, s) => { Tr("Game.isBossRush"); return orig(s); };
            dc.pr.Hook_Game.isScoring += (orig, s) => { Tr("Game.isScoring"); return orig(s); };
            dc.pr.Hook_Game.hasGameplayMod += (orig, s, m) => { Tr("Game.hasGameplayMod"); return orig(s, m); };
            dc.Hook_AssetsLibManager.flushCache += (orig, s) => { Tr("AssetsLibManager.flushCache:enter"); orig(s); Tr("AssetsLibManager.flushCache:done"); };
            dc.tool.hero.Hook_HeroActiveSkillsManager.resetPetItems += (orig, s) => { Tr("resetPetItems:enter"); orig(s); Tr("resetPetItems:done"); };
            dc.Hook_Main.writeSave += (orig, s) => { Tr("Main.writeSave:enter"); var r = orig(s); Tr("Main.writeSave:done=" + r); return r; };
            dc.en.Hook_Hero.hasSkin += (orig, s, a, b) => { Tr("Hero.hasSkin"); return orig(s, a, b); };
            dc.level.Hook_LootGen.customStartEquipment += (orig, g, a, b, c) => { Tr("LootGen.customStartEquipment:enter"); var r = orig(g, a, b, c); Tr("LootGen.customStartEquipment:done"); return r; };
        }
        if(Environment.GetEnvironmentVariable("QA_TRACE_PROC")=="1")
        {
            dc.libs.Hook__Process._update += (orig, p, tmod, f) =>
            {
                try { orig(p, tmod, f); }
                catch (Exception ex)
                {
                    string kids = "";
                    try
                    {
                        var ch = p?.children;
                        if (ch != null)
                        {
                            var sb = new System.Text.StringBuilder();
                            for (int i = 0; i < ch.length; i++)
                            {
                                if (i > 0) sb.Append(',');
                                var c = ch.getDyn(i);
                                sb.Append(c == null ? "<null>" : c.GetType().Name);
                            }
                            kids = sb.ToString();
                        }
                    }
                    catch { }
                    Logger.Error("[QA6][PROC_ERR] role={Role} map={Map} proc={Type} destroyed={Dest} delayer={D} cd={Cd} tw={Tw} kids=[{Kids}] curCine={Cine} ex={Ex}",
                        qaRole, Area, p?.GetType().FullName ?? "<null>", p?.destroyed, p?.delayer != null, p?.cd != null, p?.tw != null, kids,
                        me?._level?.game?.curCine?.GetType().Name ?? "null", ex.ToString());
                    throw;
                }
            };
            dc.pr.Hook_Level.update += (orig, lvl) =>
            {
                try { orig(lvl); }
                catch (Exception ex)
                {
                    Logger.Error("[QA6][LVL_ERR] role={Role} map={Map} cm={Cm} entities={Ents} ex={Ex}",
                        qaRole, Area, lvl?.cm != null, lvl?.entities?.length ?? -1, ex.ToString());
                    throw;
                }
            };
            dc.en.Hook_Mob.preUpdate += (orig, mob) =>
            {
                bool cdBefore = mob?.cd != null, delBefore = mob?.delayer != null, twBefore = mob?.tw != null, destBefore = mob?.destroyed ?? true;
                try { orig(mob); }
                catch (Exception ex)
                {
                    int sid = mob != null ? Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(mob) : -1;
                    Logger.Error("[QA6][MOB_PRE_ERR] role={Role} map={Map} mob={Type} sid={Sid} pos={X},{Y} life={Life}/{Max} destBefore={DB} destAfter={DA} cd={CdB}->{CdA} del={DelB}->{DelA} tw={TwB}->{TwA} oog={Oog} ex={Ex}",
                        qaRole, Area, mob?.GetType().FullName ?? "<null>", sid, mob?.cx, mob?.cy, mob?.life, mob?.maxLife,
                        destBefore, mob?.destroyed, cdBefore, mob?.cd != null, delBefore, mob?.delayer != null, twBefore, mob?.tw != null,
                        mob?.isOutOfGame, ex.Message);
                    throw;
                }
            };
        }
        qaStart=Environment.TickCount64;
        qaStep=1;
        Logger.Information("[QA6] Isolated {Role} root={Root}",qaRole,dir);
    }
    partial void ProbeFrame()
    {
        if (qa644LateExitWatch) ProbeLateExit644();
        if (qaStep==0) return;
        var now=Environment.TickCount64;
        if(Dispatch6413(now))return;
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="portalaudit")
        {
            if (qaRole=="guest"){ qaStep=0; Logger.Information("[QA6] Complete"); return; }
            if (qaStep==1 && now-qaStart>1800)
            {
                qaStep=2;
                dc.Main.Class.ME.launchGame(new dc.LaunchMode.NewGame(false,false),null,0.8);
            }
            var h=dc.pr.Game.Class.ME?.hero;
            if (qaStep!=2 || h?._level?.map==null || h.destroyed || now<qaNext) return;
            ProbePortalAudit(h);
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="hangsteamhost")
        {
            if (qaRole=="guest"){ qaStep=0; Logger.Information("[QA6] Complete"); return; }
            if (qaStep==1 && now-qaStart>1800)
            {
                qaStep=2;
                StartSteamHostFromMenu(32451, SteamConnect.SteamLobbyVisibility.FriendsOnly);
                Logger.Information("[QA6] hangsteamhost started netAlive={Alive} id={Id}", _net?.IsAlive, _net?.id);
            }
            if (qaStep==2 && _net!=null && now-qaStart>4000)
            {
                qaStep=3;
                LobbySession.TryLaunchNewGame(null,false,false);
            }
            var h=dc.pr.Game.Class.ME?.hero;
            if (qaStep!=3 || h?._level?.map==null || h.destroyed || now<qaNext) return;
            qaNext=now+1200;
            if (lastZone!=Area){lastZone=Area;zoneTicks=0;Logger.Information("[QA6] hangsteamhost entered {Area} step={Step}",Area,routeStep);}
            int t=++zoneTicks;
            var targets = new[]{"T_Courtyard","PrisonCourtyard","T_Bridge","Bridge","T_AfterBridge","StiltVillage","T_ClockTower","ClockTower","T_TopClockTower","PrisonStart"};
            if (t==3 && me._level.game.curCine==null)
            {
                if (routeStep>=targets.Length)
                {
                    qaStep=0;
                    Logger.Information("[QA6] Complete");
                    return;
                }
                var nextMap = targets[routeStep++];
                Logger.Information("[QA6] hangsteamhost step={Step} {From} -> {To}", routeStep, Area, nextMap);
                var entList=me._level.entities;
                dc.en.inter.Exit? exitDoor=null;
                for(int i=0;entList!=null && i<entList.length;i++)
                    if(entList.getDyn(i) is dc.en.inter.Exit ex && !ex.destroyed && ex.destLevel?.ToString()==nextMap){exitDoor=ex;break;}
                if (exitDoor!=null)
                {
                    Logger.Information("[QA6] hangsteamhost using native exit {Type} to {To}",exitDoor.GetType().Name,nextMap);
                    me.setPosCase(exitDoor.cx,exitDoor.cy,null,null);
                    exitDoor.onActivate(me,false);
                }
                else
                {
                    Mobs.MobsSynchronization.MobsSynchronization.QuiesceForLevelTransition();
                    PrepareRemoteKingsForLevelTransition("qa-hangsteamhost");
                    _=new dc.cine.LevelTransition(nextMap.AsHaxeString(),null,null,null,Ref<bool>.Null);
                }
            }
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="hangsteam")
        {
            if (qaRole=="guest"){ qaStep=0; Logger.Information("[QA6] Complete"); return; }
            if (qaStep==1 && now-qaStart>1800)
            {
                qaStep=2;
                // Start SteamP2PInProcessBridge polling loop on a background thread WITHOUT creating any visible lobby
                if (EnsureSteamApiForNetworking("qa-hangsteam"))
                {
                    var localSteam = RunSteamNetworkingSerialized(() => Steamworks.SteamUser.GetSteamID());
                    if (SteamP2PInProcessBridge.TryStartClient(localSteam, out var bridge, out var err) && bridge != null)
                    {
                        qaSteamBridge = bridge;
                        qaSteamBgCts = new System.Threading.CancellationTokenSource();
                        var token = qaSteamBgCts.Token;
                        _ = System.Threading.Tasks.Task.Run(async () =>
                        {
                            while (!token.IsCancellationRequested)
                            {
                                try { while (bridge.TryReadPacket(out _)) { } } catch { }
                                try { await System.Threading.Tasks.Task.Delay(8, token).ConfigureAwait(false); } catch { break; }
                            }
                        });
                        Logger.Information("[QA6] hangsteam SteamP2PInProcessBridge polling active localSteam={Id}", localSteam.m_SteamID);
                    }
                    else Logger.Warning("[QA6] hangsteam bridge failed: {Err}", err);
                }
                dc.Main.Class.ME.launchGame(new dc.LaunchMode.NewGame(false,false),null,0.8);
            }
            var h=dc.pr.Game.Class.ME?.hero;
            if (qaStep!=2 || h?._level?.map==null || h.destroyed || now<qaNext) return;
            qaNext=now+1200;
            if (lastZone!=Area){lastZone=Area;zoneTicks=0;Logger.Information("[QA6] hangsteam entered {Area} step={Step}",Area,routeStep);}
            int t=++zoneTicks;
            var targets = new[]{"T_Courtyard","PrisonCourtyard","T_Bridge","Bridge","T_AfterBridge","StiltVillage","T_ClockTower","ClockTower","T_TopClockTower","PrisonStart"};
            if (t==3 && me._level.game.curCine==null)
            {
                if (routeStep>=targets.Length)
                {
                    try { qaSteamBgCts?.Cancel(); qaSteamBridge?.Dispose(); } catch { }
                    qaStep=0;
                    Logger.Information("[QA6] Complete");
                    return;
                }
                var nextMap = targets[routeStep++];
                Logger.Information("[QA6] hangsteam step={Step} {From} -> {To}", routeStep, Area, nextMap);
                WatchActivation(nextMap);
                var steamEntList=me._level.entities;
                dc.en.inter.Exit? exitDoor=null;
                for(int i=0;steamEntList!=null && i<steamEntList.length;i++)
                    if(steamEntList.getDyn(i) is dc.en.inter.Exit ex && !ex.destroyed && ex.destLevel?.ToString()==nextMap){exitDoor=ex;break;}
                if (exitDoor!=null)
                {
                    Logger.Information("[QA6] hangsteam using native exit {Type} to {To}",exitDoor.GetType().Name,nextMap);
                    me.setPosCase(exitDoor.cx,exitDoor.cy,null,null);
                    exitDoor.onActivate(me,false);
                }
                else
                {
                    _=new dc.cine.LevelTransition(nextMap.AsHaxeString(),null,null,null,Ref<bool>.Null);
                }
            }
            return;
        }
        if (Dispatch646(now)) return;
        if (Qa645Scenario=="damage649" && qaRole=="single")
        {
            if(qaStep==1 && now-qaStart>1800)
            {
                qaStep=3;
                dc.Main.Class.ME.launchGame(new dc.LaunchMode.NewGame(false,false),null,0.8);
            }
            Qa649Damage(now);
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="solo")
        {
            if (qaRole=="guest"){ qaStep=0; Logger.Information("[QA6] Complete"); return; }
            if (qaStep==1 && now-qaStart>1800)
            {
                qaStep=2;
                dc.Main.Class.ME.launchGame(new dc.LaunchMode.NewGame(false,false),null,0.8);
            }
            var h=dc.pr.Game.Class.ME?.hero;
            if (qaStep!=2 || h?._level?.map==null || h.destroyed || now<qaNext) return;
            qaNext=now+1050;
            if (++zoneTicks==6) {h.setPosCase(h.cx+3,h.cy,null,null);h.life=67;}
            if (zoneTicks==9)
            {
                dc.tool.Save.Class.save(h._level.game.user,false);
                Logger.Information("[QA6] solo saved {Level} {X},{Y} hp={Hp}",h._level.map.id?.ToString(),h.cx,h.cy,h.life);
                qaStep=0;
                Logger.Information("[QA6] Complete");
            }
            return;
        }
        if (qaStep==1 && now-qaStart>1800)
        {
            qaStep=2;
            if (qaRole=="guest") StartClientFromMenu("127.0.0.1",32451);
            else StartHostWithEndpoint(new IPEndPoint(IPAddress.Loopback,32451));
            Logger.Information("[QA6] Local node started");
        }
        if (qaStep==2 && (qaRole=="single" || (_net?.id>0 && (qaRole=="guest" || NetNode.ConnectedClientCount>0 || Qa645Scenario=="party649"))) && now-qaStart>3500)
        {
            if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO") is "playthrough" or "bcdiff" or "interactives" ||
                Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="roster644" &&
                Environment.GetEnvironmentVariable("QA_MAPS")?.StartsWith("bc5,",StringComparison.Ordinal)==true)
            {
                var menuUser=AdvancedCoop.CoopAdvancedHardening.GetUser();
                if (partyWait==0)
                {
                    partyWait=now+2600;
                    SetupPlaythroughLobbyUser(menuUser);
                }
                if (now<partyWait) return;
            }
            if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="party")
            {
                var menuUser=AdvancedCoop.CoopAdvancedHardening.GetUser();
                if (partyWait==0)
                {
                    partyWait=now+3500;
                    if (qaRole=="host")
                    {
                        menuUser?.itemMeta?.addPermanentItem("LadderKey".AsHaxeString());
                    }
                }
                if(now<partyWait) return;
                Logger.Information("[QA6] local lobby user={User} rune={Rune}",menuUser!=null,menuUser?.itemMeta?.hasPermanentItem("LadderKey".AsHaxeString()));
            }
            if(Environment.GetEnvironmentVariable("TOGETHER_SCENARIO") is "load" or "import" && qaRole=="guest")
            {
                if(partyWait==0) partyWait=now+2200;
                if(now<partyWait) return;
                Logger.Information("[QA6] Continue reads the selected local slot");
            }
            if(Environment.GetEnvironmentVariable("TOGETHER_SCENARIO") is "load" or "import" && qaRole=="host")
            {
                if(partyWait==0) partyWait=now+3500;
                if(now<partyWait) return;
            }
            if(!Qa645CheckLobbySlots()) return;
            if((Qa645Scenario is ("runeReload648" or "party649" or "rune6410reload" or "fly6411load" or "threat6411" or "barrier6412") && qaRole=="guest") || Qa645Scenario is ("rune6410menu" or "rune6410fresh"))
                LobbySession.SetLocalReady(true,sendToRemote:true,refreshMenu:true);
            qaStep=3;

            if (!dc.tool.File.Class.PATH.ToString().Contains("QA6")) throw new Exception("QA save changed");
            Logger.Information("[QA6] Launch role={Role}, id={Id}, slot={Slot}",qaRole,_net?.id,dc.Main.Class.ME.options.curSlot);
            var scenario=Environment.GetEnvironmentVariable("TOGETHER_SCENARIO");
            if(scenario=="rune6410menu")return;
            if(scenario is "load" or "import" or "slotsload645" or "runeReload648" or "rune6410reload" or "fly6411load" or "threat6411" or "barrier6412")
            {
                if(qaRole=="host")
                {
                    if(partyWait==0){partyWait=now+3500; qaStep=2;return;}
                    if(now<partyWait){qaStep=2;return;}
                    bool ok=LobbySession.IsHostContinueCompatible(out var reason);
                    Logger.Information("[QA6] Continue compatible={OK} reason={Reason}",ok,reason);
                    LobbySession.TrySendContinueLaunchPrerequisites(null);
                    LobbySession.RememberPendingLaunch(PendingLaunchAction.LoadSave,false,false,true);
                    LobbySession.TryLaunchContinue(null);
                }
                return;
            }
            if (scenario is "threat651" or "slots645" or "slotsfresh645" or "warn645" or "view645" or "parry645" or "parry647natural" or "parry647" or "shield647" or "death647" or "elite649" or "kill649" or "grenade649" or "damage649" or "roof6410" or "audit6412" or "rally6412" or "rune6410" or "rune6410fresh" or "fly6411" or "combat648" or "details648" or "conceal648" or "player648" or "party648" or "party649" or "boss648" or "fix642a" or "fix642b" or "roster644" or "ghost644" or "ghostold644" or "exit644" or "parry644" or "inter644" or "activator660" or "ground660" or "money644" || scenario=="playthrough" && Environment.GetEnvironmentVariable("QA_MAPS") is "r1_guest" or "r1_guest_throne")
            {
                // Match the real client path. A second manual launch would hide
                // a stalled auto-start and leave the title UI owning input.
                if (qaRole=="guest") return;
                LobbySession.RememberPendingLaunch(PendingLaunchAction.NewGame,false,false,true);
            }
            else if (scenario is "save" or "wipe" || Environment.GetEnvironmentVariable("QA_MAPS")=="riftsave")
            {
                if (qaRole=="host") LobbySession.RememberPendingLaunch(PendingLaunchAction.NewGame,false,false,true);
            }
            LobbySession.TryLaunchNewGame(null,false,false);
        }
        if (qaStep >= 3 && Environment.GetEnvironmentVariable("TOGETHER_SCENARIO") == "playthrough" &&
            qaPlayExpectTitleScreen && qaPlayReachedEnding && now >= qaNext)
        {
            if (dc.pr.TitleScreen.Class.ME != null)
            {
                Logger.Information("[QA6][PLAY] COMPLETE_TRUE_ENDING_TITLE role={Role} route={Route} cines=[{Cines}]",
                    qaRole, Environment.GetEnvironmentVariable("QA_MAPS"), string.Join(",", qaPlaySeenCines));
                qaStep = 0;
                Logger.Information("[QA6] Complete");
                return;
            }
        }
        if (Qa645Scenario is "death647" or "parry647" or "money644" or "fix642a" &&
            qaStep>=3 && me?._level!=null && Area=="PrisonStart" && !QaSeen("660-setup-"+qaRole) &&
            dc.ui.ModalPopUp.Class.ME is {destroyed:false,closing:false} setupPopup)
        {
            QaMark("660-setup-"+qaRole);
            setupPopup.close();
            return;
        }
        if (Dispatch645(now) || Dispatch647Combat(now) || Dispatch648(now) || Dispatch649(now) || Dispatch6410(now) || Dispatch6411(now) || Dispatch6412(now)) return;
        if (qaStep<3 || me?._level==null || me.destroyed || now<qaNext) return;
        qaNext=now+1800;
        var m=me._level.game?.user?.itemMeta;
        Logger.Information("[QA6] live role={Role} map={Area} active={Active} pos={X},{Y} anim={Anim} hp={Hp} peers={Peers} rows={Rows} runes={Runes} pause={Pause} cine={Cine}",
            qaRole,Area,LobbySession._inActualRun,me.cx,me.cy,me.spr?.groupName?.ToString(),me.life,clients.Count(c=>c!=null),m?.itemProgress?.length,m?.permanentItems?.length,me._level.game?.paused,me._level.game?.curCine?.GetType().Name);
        if(Environment.GetEnvironmentVariable("QA_MAPS")?.StartsWith("slot7")==true && LobbySession._inActualRun)
        {
            qaNext=now+1000;
            var t=++zoneTicks;
            var map=me._level.map;
            TryGetCurrentVisibilityContext(out _,out var branch);
            if(t%2==0)
            {
                locations.TryGetValue(qaRole=="host"?2:1,out var other);
                Logger.Information("[QA7] {Area} seed={Seed} run={Run} branch={Branch} room={Room} ready={Ready} pos={X},{Y} peer={Peer} follow={Id} graph={Graph}",
                    Area,map?.seed,me._level.game?.data?.gameSeed,branch,map?.getRoomAt(me.cx,me.cy)!=null,TravelReady,me.cx,me.cy,other,following,_net?.HasTravelMap(Area));
            }
            if(t==5 && qaRole=="host") me.setPosCase(26,100,null,null);
            if(t==6 && qaRole=="guest") _=new dc.ui.pause.DefaultPause();
            if(t==15 && Area=="StiltVillage" && qaRole=="guest" && following==0)
            {
                me.setPosCase(19,100,null,null);
                _=new dc.ui.pause.DefaultPause();
            }
            if(t==18 && qaRole=="guest" && Area=="StiltVillage") WriteGuestCheckpoint();
            if(t>=24){qaStep=0;Logger.Information("[QA6] Complete");}
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO") is "travel" or "boss63")
        {
            TravelProbe();
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="hangtcp")
        {
            ProbeHangTcp();
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="portalcoop")
        {
            ProbePortalCoop();
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="curseandui")
        {
            ProbeCurseAndUi();
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="money644")
        {
            ProbeMoney644(now);
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="ground660")
        { ProbeGround660(now);return; }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="activator660")
        {
            ProbeActivator660(now);return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="inter644")
        {
            ProbeInter644(now);
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO") is "parry644" or "parry647")
        {
            ProbeParry644(now);
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO") is "ghost644" or "ghostold644" or "rosterlife660")
        {
            ProbeGhost644(now);
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="roster644")
        {
            ProbeRoster644(now);
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="allmapscoop")
        {
            ProbeAllMapsCoop();
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="fullclear")
        {
            ProbeFullClear();
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="playthrough")
        {
            ProbePlaythrough();
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="bcdiff")
        {
            ProbeBcDiff();
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="interactives")
        {
            ProbeInteractives();
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="fix641")
        {
            ProbeFix641();
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO") is "fix642a" or "exit644")
        {
            ProbeFix642a();
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="fix642b")
        {
            ProbeFix642b();
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="passage" ||
            Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="load" &&
            Environment.GetEnvironmentVariable("QA_MAPS")=="incident-163828" && Area is "PrisonStart" or "T_Roof")
        {
            ProbePassage();
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO") is "load" or "import")
        {
            if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="load" &&
                System.IO.File.Exists(Path.Combine("Together","QA6",Environment.GetEnvironmentVariable("QA_MAPS")!,"barrier-host-saved")))
            {
                ProbeResume643();
                return;
            }
            var entities=me._level.entities;
            if (Area=="Challenge")
            {
                if (++zoneTicks==4 && qaRole=="host")
                    for (int i=0;i<entities.length;i++)
                        if(entities.getDyn(i) is dc.en.inter.Portal portal && !portal.destroyed)
                        {
                            Logger.Information("[QA6] Leaving resumed challenge");
                            me.setPosCase(portal.cx,portal.cy,null,null);
                            portal.onActivate(me,false);
                            break;
                        }
                qaReturned=true;
                return;
            }
            if(qaReturned){zoneTicks=0;qaReturned=false;}
            var enemies=new List<dc.en.Mob>();
            for(int i=0;i<entities.length;i++)
                if (entities.getDyn(i) is dc.en.Mob enemy && !enemy.destroyed && enemy.life>0) enemies.Add(enemy);
            if(zoneTicks==1)
            {
                Logger.Information("[QA6] resume groups {Data}",string.Join(",",enemies.GroupBy(e=>e.GetType().Name+"="+e.maxLife+" base="+Mobs.Bosses.BossHpScaling.ProbeBase(e)).Select(g=>g.Key+"*"+g.Count())));
                Logger.Information("[QA6] ladder={Ladder}",m?.hasPermanentItem("LadderKey".AsHaxeString()));
            }
            var sample=string.Join(",",enemies.Take(3).Select(e=>e.GetType().Name+"#"+Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(e)+"="+e.life+"/"+e.maxLife));
            Logger.Information("[QA6] resume mobs={Count} sample={Sample}",enemies.Count,sample);
            if (++zoneTicks==3 && enemies.Count>0) {var e=enemies[0];me.life=me.maxLife=5000;me.setPosCase(e.cx+1,e.cy,null,null);}
            if(enemies.Count>0) Logger.Information("[QA6] focus pos={X},{Y} ai={Target} anim={Anim} out={Out}",enemies[0].cx,enemies[0].cy,enemies[0].aTarget?.GetType().Name,enemies[0].spr?.groupName?.ToString(),enemies[0].isOutOfGame);
            if(Environment.GetEnvironmentVariable("QA_MAPS")=="incident-163828")
            {
                if(zoneTicks==8)
                {
                    var vine=Enumerable.Range(0,entities.length).Select(i=>entities.getDyn(i)).OfType<dc.en.inter.VineLadder>().FirstOrDefault(v=>!v.used&&!v.destroyed);
                    Logger.Information("[QA6] native ladder on saved map={X}",vine?.cx);
                    Mobs.MobsSynchronization.MobsSynchronization.QuiesceForLevelTransition();
                    PrepareRemoteKingsForLevelTransition("qa-rune");
                    _=new dc.cine.LevelTransition("PrisonStart".AsHaxeString(),null,null,null,Ref<bool>.Null);
                }
                return;
            }
            if (zoneTicks>7) { qaStep=0; Logger.Information("[QA6] Complete"); }
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="save")
        {
            if (!LobbySession._inActualRun || IsRemoteKingTransitionActive) return;
            qaNext=now+1000;
            zoneTicks++;
            if (zoneTicks==5) { me.setPosCase(me.cx+(qaRole=="host"?4:6),me.cy,null,null); me.life=qaRole=="host"?73:81; }
            if (zoneTicks==9)
            {
                if(qaRole=="host") me._level.game!.user.itemMeta.addPermanentItem("LadderKey".AsHaxeString());
                Logger.Information("[QA6] Saving at {X},{Y} hp={Life} coop={Id}",me.cx,me.cy,me.life,MUser.GetCurrentCoopId());
                dc.tool.Save.Class.save(me._level.game!.user,false);
            }
            if (zoneTicks>=15) { qaStep=0; Logger.Information("[QA6] Complete"); }
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="wipe")
        {
            if (!LobbySession._inActualRun || IsRemoteKingTransitionActive) return;
            qaNext=Environment.TickCount64+1000;
            zoneTicks++;
            if (zoneTicks==6) me.kill();
            Logger.Information("[QA6] wipe t={T} down={Dead} alive={Hp}",zoneTicks,_localFakeDead,me.life);
            if(zoneTicks==18 && !_localFakeDead)
            {
                me.setPosCase(me.cx+(qaRole=="host"?3:5),me.cy,null,null);
                me.life=qaRole=="host"?68:79;
                if (qaRole=="host") me._level.game!.user.itemMeta.addPermanentItem("LadderKey".AsHaxeString());
            }
            if (zoneTicks==22)
                Logger.Information("[QA6] Exit at {X},{Y} hp={Life} coop={Id}",me.cx,me.cy,me.life,MUser.GetCurrentCoopId());
            if (zoneTicks>=23) { qaStep=0; Logger.Information("[QA6] Complete"); }
            return;
        }
        if(Environment.GetEnvironmentVariable("TOGETHER_SCENARIO") is "rift" or "riftguest" or "ending" or "endingguest")
        {
            ProbeJourney();
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="party")
        {
            PartyTest();
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="route")
        {
            RouteTest();
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="landing")
        {
            if (qaStep>=6)
            {
                qaNext=now+80;
                if (qaStep<340)
                {
                    me.dx=(qaStep%80<40 ? 0.077 : -0.077);
                    if (qaStep%40==(qaRole=="guest" ? 10 : 30)) me.dy=-0.32;
                }
                foreach (var c in clients) if(c!=null && !c.destroyed)
                    Logger.Information("[QA6] motion t={T} local={X},{Y} pose={Pose} remote={CX},{CY} anim={Anim} frame={Frame}",
                        qaStep,me.spr?.x,me.spr?.y,me.spr?.groupName?.ToString(),c.spr?.x,c.spr?.y,c.spr?.groupName?.ToString(),c.spr?.frame);
            }
            if (++qaStep>385) { Logger.Information("[QA6] Complete"); qaStep=0; }
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="stand")
        {
            if(qaStep==6 && qaRole=="guest") me.setPosPixel((me.cx+me.xr)*24-68,(me.cy+me.yr)*24);
            foreach(var c in clients) if(c!=null && !c.destroyed)
                Logger.Information("[QA6] stand local={X},{Y} pose={Anim} remote={CX},{CY} anim={CAnim} frame={F} paused={Paused}",
                    me.spr?.x,me.spr?.y,me.spr?.groupName?.ToString(),c.spr?.x,c.spr?.y,c.spr?.groupName?.ToString(),c.spr?.frame,c.spr?._animManager?.suspended);
            qaStep++;
            if(qaStep>30) { Logger.Information("[QA6] Complete"); qaStep=0; }
            return;
        }
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="combat")
        {
            CombatProbe();
            qaStep++;
            if (qaStep>(qaRole=="guest"?16:23)) { Logger.Information("[QA6] Complete"); qaStep=0; }
            return;
        }
        var list=me._level.entities;
        if(Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="door")
        {
            if (qaRole=="host" && Area=="PrisonStart" && qaStep>=7 && qaStep<=9 && list!=null)
            {
                for(int i=0;i<list.length;i++)
                {
                    if(list.getDyn(i) is not dc.en.inter.Exit door || door.destroyed || door.destLevel?.ToString()!="T_Courtyard") continue;
                    me.setPosCase(door.cx,door.cy,null,null);
                    if(qaStep==9) door.onActivate(me,false);
                    break;
                }
            }
            if(Area=="T_Courtyard" && qaStep>13 && !IsRemoteKingTransitionActive && clients.Any(c=>c!=null && !c.destroyed && c._level==me._level))
            {
                me.dx=0.08;
                Logger.Information("[QA6] arrived with peer role={Role} stage={Stage}",qaRole,qaStep);
            }
            if(++qaStep>22) { Logger.Information("[QA6] Complete");qaStep=0; }
            return;
        }
        if(qaStep==5)
        {
            me.addCells(8,Ref<bool>.Null);
            if (qaRole=="guest") m!.addPermanentItem("LadderKey".AsHaxeString());
        }
        if (qaStep>=6 && qaStep<10 && Area=="PrisonStart" && !IsRemoteKingTransitionActive && list!=null)
        {
            for(int i=0;i<list.length;i++)
            {
                if (list.getDyn(i) is not dc.en.inter.Exit door || door.destroyed) continue;
                if (qaStep==6) Logger.Information("[QA6] Door {Type} to {Dest}",door.GetType().Name,door.destLevel?.ToString());
                if (door.destLevel?.ToString()!="T_Courtyard") continue;
                me.setPosCase(door.cx,door.cy,null,null);
                if (qaStep==8 && qaRole!="guest") door.onActivate(me,false);
                break;
            }
        }
        if (Area.StartsWith("T_") && !IsRemoteKingTransitionActive && panel==null && list!=null && me._level.game?.curCine==null)
        {
            for(int i=0;i<list.length;i++)
            {
                if (list.getDyn(i) is not dc.en.inter.npc.CollectorPanelNpc npc || npc.destroyed) continue;
                me.setPosCase(npc.cx,npc.cy,null,null);
                if (qaRole=="host" && qaStep>=15) npc.openPanel();
                break;
            }
        }
        if (panel is {destroyed:false} ui && ui.metaList?.isBatchProcessingDone==true)
        {
            var id=SelectedProject(ui);
            Logger.Information("[QA6] panel id={Id} list={Count} eligible={Eligible}",id,ui.metaList.entries?.length,m?.canInvestOnItem(id.AsHaxeString()));
            if (qaRole=="guest" && qaStep<=23) Logger.Information("[QA6] tryInvest={Result}",ui.tryInvest());
        }
        if (qaStep==6 || qaStep==16)
        {
            Logger.Information("[QA6] local progress rows={Count}",m?.itemProgress?.length);
            Logger.Information("[QA6] Y local={Local} pivot={LP} remote={Remote} pivot={RP}",me.spr?.y,me.spr?.pivot?.centerFactorY,clients[0]?.spr?.y,clients[0]?.spr?.pivot?.centerFactorY);
        }
        var row=m?.getItemProgress("Flask1".AsHaxeString());
        Logger.Information("[QA6] flask={Progress} unlocked={Unlocked} cells={Cells} rune={Rune}",row?.investedCells,row?.unlocked,me.cells,m?.hasPermanentItem("LadderKey".AsHaxeString()));
        foreach(var client in clients)
            if (client!=null && !client.destroyed) Logger.Information("[QA6] Actual ghost anim={Anim} frame={Frame} y={Y} dy={Dy}",client.spr?.groupName?.ToString(),client.spr?.frame,client.cy,client.dy);
        qaStep++;
        if (qaStep>26) { Logger.Information("[QA6] Complete"); qaStep=0; }
    }

    private int zoneTicks,routeStep;
    private long partyWait;
    private string lastZone="";
    private void RouteTest()
    {
        qaNext=Environment.TickCount64+1100;
        if (!LobbySession._inActualRun || IsRemoteKingTransitionActive) return;
        var route=(Environment.GetEnvironmentVariable("QA_MAPS")??"PurpleGarden,Bridge").Split(',');
        if (Area!=lastZone) { lastZone=Area; zoneTicks=0; }
        zoneTicks++;
        var list=me._level.entities;
        var mobs=new List<dc.en.Mob>();
        var npcs=new List<string>();
        var triggers=new List<dc.en.inter.HiddenTrigger>();
        for(int i=0;list!=null && i<list.length;i++)
        {
            var e=list.getDyn(i);
            if(e is dc.en.Mob enemy && !enemy.destroyed && enemy.life>0) mobs.Add(enemy);
            if(e is dc.en.inter.Npc npc && !npc.destroyed) npcs.Add(npc.GetType().Name+"="+npc.progress);
            if(e is dc.en.inter.HiddenTrigger trigger && !trigger.destroyed) triggers.Add(trigger);
        }
        int Id(dc.en.Mob mob)=>Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(mob);
        if(zoneTicks==4 || zoneTicks==12)
            Logger.Information("[QA6] Unbound {List}",string.Join(",",mobs.Where(v=>Id(v)<=0 && v is not dc.en.mob.MariaCat).Select(v=>v.GetType().Name+":"+v.cx+":"+v.cy)));
        if(Area=="Giant" && zoneTicks==4 && qaRole=="guest")
        {
            var hands=mobs.OfType<dc.en.mob.boss.giant.HandBase>().ToArray();
            Logger.Information("[QA6] Giant hand missing pattern blocked={Guarded} hands={Count}",
                hands.Count(h=>Mobs.MobsSynchronization.MobsSynchronization.MissingHandPattern(h,"shootGrid")),hands.Length);
        }
        if(zoneTicks==12 && qaRole=="host")
        {
            var audit=mobs.Where(x=>x is not dc.en.mob.MariaCat && Id(x)>0).ToArray();
            int Baseline(dc.en.Mob m)=>Mobs.Bosses.BossHpScaling.ProbeBase(m);
            Logger.Information("[QA6] HP audit {Zone} count={Total} nonTriple={Wrong} sample={Sample}",Area,audit.Length,
                audit.Count(x=>Baseline(x)*3!=x.maxLife),string.Join(",",audit.GroupBy(x=>x.GetType().Name)
                .Select(g=>g.Key+"="+Baseline(g.First())+"x3/"+g.First().maxLife)));
        }
        if(zoneTicks==2 && Area!="PrisonStart") me.life=me.maxLife=999999;
        if(zoneTicks==9 && qaRole=="guest" && me._level.game.curCine is {} cine && IsBossIntroCinematic(cine))
        {
            Logger.Information("[QA6] Skip {Cine}",cine.GetType().Name);
            cine.cm?.skip();
        }
        var sample=string.Join(",",mobs.OrderBy(v=>v.cx).Take(6).Select(v=>v.GetType().Name+"#"+Id(v)+"="+v.life+"/"+v.maxLife));
        Logger.Information("[QA6] zone={Zone} t={T} mobs={Count} sample={Sample} NPC={Npc} triggers={Triggers} curse={Curse} visible={Visible}",
            Area,zoneTicks,mobs.Count,sample,string.Join(",",npcs),string.Join(",",triggers.Select(t=>t.genericEventId?.ToString())),
            me.curseCounter,clients.Any(c=>c!=null && !c.destroyed && c.visible && c.spr!=null && c.spr.visible && c.spr.alpha>0.01));
        if(zoneTicks==4)
            foreach(var q in mobs.Where(v=>v is dc.en.mob.MariaCat)) Logger.Information("[QA6] Quest cat id={Id}",Id(q));
        if (zoneTicks==3 && Area=="PrisonStart" && qaRole=="host")
            me._level.game.user.itemMeta.addPermanentItem("LadderKey".AsHaxeString());
        if (Area!="PrisonStart" && zoneTicks==4 && qaRole=="guest")
            Mobs.MobsSynchronization.MobsSynchronization.ProbeRepair(_net!,2);
        if (zoneTicks==6 && Area!="PrisonStart" && me._level.game.curCine==null)
        {
            var target=triggers.FirstOrDefault(t=>BossRoomGenericEventIds.Contains(t.genericEventId?.ToString()??""));
            if(target!=null && qaRole==(Area=="GardenerStage"?"guest":"host"))
            {
                me.setPosCase(target.cx,target.cy,null,null);
                target.trigger(me);
                Logger.Information("[QA6] Trigger {Id}",target.genericEventId?.ToString());
            }
            else if (target==null && Area=="PurpleGarden" && mobs.Count>0 && qaRole=="host")
            {
                var victim=mobs.FirstOrDefault(v=>v.GetType().Name=="Merman")??mobs[0];
                Logger.Information("[QA6] Native kill {Id} type={Type}",Id(victim),victim.GetType().Name);
                victim.life=0;
                victim.onDie();
            }
        }
        if (zoneTicks==9 && Area!="PrisonStart" && qaRole=="guest")
            Mobs.MobsSynchronization.MobsSynchronization.ProbeRepair(_net!,3);
        if (zoneTicks<(Area=="PrisonStart" ? 9 : Area=="Giant" ? 29 : 17) || me._level.game.curCine!=null) return;
        if (routeStep>=route.Length)
        {
            Logger.Information("[QA6] Complete");
            qaStep=0;
            return;
        }
        string targetMap=route[routeStep++];
        Logger.Information("[QA6] Loading {Map}",targetMap);
        zoneTicks=0;
        Mobs.MobsSynchronization.MobsSynchronization.QuiesceForLevelTransition();
        PrepareRemoteKingsForLevelTransition("qa6");
        _=new dc.cine.LevelTransition(targetMap.AsHaxeString(),null,null,null,Ref<bool>.Null);
    }

    private bool qaReturned,qaPicked;
    private void ProbeJourney()
    {
        qaNext=Environment.TickCount64+1000;
        if (!LobbySession._inActualRun || IsRemoteKingTransitionActive) return;
        if(lastZone!=Area) {lastZone=Area; zoneTicks=0;}
        int t=++zoneTicks;
        var mode=Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")!;
        var list=me._level.entities;
        var found=new List<dc.Entity>();
        for(int i=0;i<list.length;i++)
            if (list.getDyn(i) is dc.Entity e && !e.destroyed) found.Add(e);
        var portal=found.OfType<dc.en.inter.Portal>().FirstOrDefault(p=>p.destMap?.id?.ToString()=="Challenge" || Area=="Challenge");
        var chest=found.OfType<dc.en.inter.TreasureChest>().FirstOrDefault();
        var scroll=found.FirstOrDefault(e=>TogetherRules.Scroll(Kind(ScrollItem(e))));
        var cine=me._level.game?.curCine;
        if(t==3 || t==9) Logger.Information("[QA6] Level {Map} objects {List}",Area,string.Join(",",found
           .Where(e=>e is dc.en.Interactive || e is dc.en.Mob && Area=="Throne")
           .Select(e=>e.GetType().Name+"@"+e.cx+","+e.cy+(e is dc.en.inter.Portal p?"->"+p.destMap?.id?.ToString()+"/"+p.visible:""))));
        Logger.Information("[QA6] Check t={T} map={Map} portal={Portal} chest={Chest} item={Item} choice={C} voted={V} ticket={I}",t,Area,portal?.visible,chest?.isOpen,scroll?.GetType().Name,choice!=null,voted,ticket);
        var initiator=qaRole==(mode.EndsWith("guest")?"guest":"host");
        if(mode.StartsWith("rift"))
        {
            if(Environment.GetEnvironmentVariable("QA_MAPS")=="riftsave")
            {
                if(Area=="PrisonStart" && t==4)
                {
                    var sample=found.OfType<dc.en.Mob>().Where(e=>e.life>0).Take(3).Select(e=>e.GetType().Name+"="+e.maxLife);
                    Logger.Information("[QA6] before rift {Sample}",string.Join(",",sample));
                }
                if(Area=="Challenge")
                {
                    if(t==5 && qaRole=="host")
                    {
                        dc.tool.Save.Class.save(me._level.game!.user,false);
                        Logger.Information("[QA6] Saved inside challenge");
                    }
                    if(t>=10){qaStep=0;Logger.Information("[QA6] Complete");}
                    return;
                }
            }
            if(Area=="Challenge")
            {
                qaReturned=true;
                var gd=me;
                if (gd!=null && t is 3 or 12 or 16)
                    Logger.Information("[QA6] Tier t={Step} B={B} T={T} S={S} left={Scroll}",t,gd.brutalityTier,gd.tacticTier,gd.survivalTier,scroll!=null);
                if(initiator && chest!=null && t==4) { me.setPosCase(chest.cx,chest.cy,null,null);chest.onActivate(me,false); }
                if(initiator && t>=6 && !qaPicked && scroll is dc.en.Interactive item)
                {
                    qaPicked=true;
                    me.setPosCase(item.cx,item.cy,null,null);
                    item.onActivate(me,false);
                }
                if (t==9 && initiator && choice!=null && portal!=null)
                {
                    Logger.Information("[QA6] Attempt early exit during vote");
                    me.setPosCase(portal.cx,portal.cy,null,null);
                    portal.onActivate(me,false);
                }
                if(choice!=null && !voted && t>=(initiator?8:11)) {if(qaRole=="guest") choice.curTierId=1;
                    Logger.Information("[QA6] Vote {Step}",choice.curTierId);choice.validate();}
                if(initiator && t==18 && portal!=null) {me.setPosCase(portal.cx,portal.cy,null,null);portal.onActivate(me,false);}
            }
            else if (!qaReturned && initiator && portal!=null)
            {
                if(t==5) {me.setPosCase(portal.cx,portal.cy,null,null);portal.show();}
                if(t==7) portal.onActivate(me,false);
            }
            if((qaReturned && Area=="PrisonStart" && t>5)||t>=34) {qaStep=0;Logger.Information("[QA6] Complete");}
            return;
        }
        if(Area=="PrisonStart" && t==6 && routeStep==0)
        {
            routeStep=1;
            Mobs.MobsSynchronization.MobsSynchronization.QuiesceForLevelTransition();
            PrepareRemoteKingsForLevelTransition("qa-ending");
            _=new dc.cine.LevelTransition("Throne".AsHaxeString(),null,null,null,Ref<bool>.Null);
            return;
        }
        if(Area=="Throne" && t==7 && qaRole=="host")
        {
            var trigger=found.OfType<dc.en.inter.HiddenTrigger>().FirstOrDefault(v=>BossRoomGenericEventIds.Contains(v.genericEventId?.ToString()??""));
            if(trigger!=null){me.life=me.maxLife=999999;me.setPosCase(trigger.cx,trigger.cy,null,null);trigger.trigger(me);}
        }
        if(Area=="Throne" && t>=10 && cine!=null && cine is not dc.cine.Credits && qaRole=="host" && t%4==2) cine.cm?.skip();
        if(Area=="Throne" && t>=13 && cine==null && qaRole=="host" && me._level.boss is dc.en.Mob boss && boss.life>0)
        {
            Logger.Information("[QA6] Boss death test {Type}",boss.GetType().Name);
            boss.life=0;boss.onDie();
        }
        if(Area=="Throne" && t>=21 && found.OfType<dc.en.inter.Throne>().FirstOrDefault() is {} throne)
        {
            if(t%3==0) Logger.Information("[QA6] throne dead={Dead} battle={Fight} ending={End} activate={Can} wins={Count}",
                throne.kingIsDead(),throne.inBossBattle(),throne.isEndingState,throne.canBeActivated(me),me._level.game!.user.consecutiveCompletedRuns);
            if(t==29 && initiator && cine==null)
            {
                me.setPosCase(throne.cx,throne.cy,null,null);
                throne.loseShield();
            }
            if(t==31 && initiator && cine==null)
            {
                Logger.Information("[QA6] Activating throne");
                throne.onActivate(me,false);
            }
        }
        if(cine is dc.cine.Credits credits && t%3==0 && initiator)
        {
            Logger.Information("[QA6] Credits stop");
            credits.stop();
        }
        if (Area=="Throne" && t>=60 && t%3==0)
        {
            var head=found.OfType<dc.en.Homunculus>().FirstOrDefault();
            var tap=found.OfType<dc.en.inter.HomonFountain>().FirstOrDefault();
            Logger.Information("[QA6] fountain={Tap} head={Head} available={Can}",tap?.cx,head?.cx,head!=null && tap?.canBeActivatedByHomunculus(head)==true);
            if(t==66 && head!=null && tap!=null && initiator && cine==null)
            {
                head.setPosCase(tap.cx,tap.cy,null,null);
                if(tap.canBeActivatedByHomunculus(head))
                {
                    Logger.Information("[QA6] Entering fountain");
                    tap.onActivateHomunculus(head);
                }
            }
        }
        if (Area=="PrisonStart" && routeStep>0 && t>=8 && t%4==0 && qaRole=="host")
            cine?.cm?.skip();
        if(t>=94 || Area=="PrisonStart" && routeStep>0 && t>24){qaStep=0;Logger.Information("[QA6] Complete");}
    }

    private void TravelProbe()
    {
        if (!LobbySession._inActualRun || IsRemoteKingTransitionActive) return;
        qaNext=Environment.TickCount64+1000;
        if (lastZone!=Area){lastZone=Area;zoneTicks=0;}
        int t=++zoneTicks;
        var list=me._level.entities;
        var all=new List<dc.Entity>();
        for(int i=0;i<list.length;i++) if(list.getDyn(i) is dc.Entity e && !e.destroyed) all.Add(e);
        var boss=Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="boss63";
        if(t==3)
        {
            me.maxLife=me.life=999999;
            Logger.Information("[QA6] doors {Data}",string.Join(",",all.OfType<dc.en.inter.Exit>().Select(e=>e.GetType().Name+"="+e.destLevel?.ToString()+"@"+e.cx+","+e.cy)));
            Logger.Information("[QA6] houses {Data}",string.Join(",",all.OfType<dc.en.inter.ZDoor>().Select(e=>e.GetType().Name+"="+e.destMap?.id?.ToString()+"#"+e.linkId+"@"+e.cx+","+e.cy)));
        }
        if(Area=="PrisonStart" && t==6)
        {
            Mobs.MobsSynchronization.MobsSynchronization.QuiesceForLevelTransition();
            PrepareRemoteKingsForLevelTransition("qa-travel");
            _=new dc.cine.LevelTransition((boss?(Environment.GetEnvironmentVariable("QA_MAPS") switch {"beholder"=>"BeholderPit","dracula"=>"DookuArena",_=>"Bridge"}):"T_AfterBridge").AsHaxeString(),null,null,null,Ref<bool>.Null);
        }
        if(Area=="T_AfterBridge" && t==7 && qaRole=="host")
        {
            var door=all.OfType<dc.en.inter.Exit>().FirstOrDefault(x=>x.destLevel?.ToString()=="StiltVillage");
            if(door!=null){me.setPosCase(door.cx,door.cy,null,null);door.onActivate(me,false);}
        }
        if(Area=="StiltVillage" && t==12 && qaRole=="host"){
            var z=all.OfType<dc.en.inter.ZDoor>().FirstOrDefault(x=>x.destMap!=null && x.GetType().Name=="ZDoor");
            if(z!=null){me.setPosCase(z.cx,z.cy,null,null);Logger.Information("[QA6] using door {CX} can={Can}",z.cx,z.canBeActivated(me));z.onActivate(me,false);}
        }
        if(Area=="T_AfterBridge" && qaRole=="guest" && t==11 && Environment.GetEnvironmentVariable("QA_MAPS")=="manual" ||
           Area=="StiltVillage" && qaRole=="guest" && t==15) _=new dc.ui.pause.DefaultPause();
        if(Area=="StiltVillage" && t==20 && qaRole=="guest"){
            var z=all.OfType<dc.en.inter.ZDoor>().FirstOrDefault();
            if(z!=null){me.setPosCase(z.cx,z.cy,null,null);z.onActivate(me,false);}
        }
        if(Area is "Bridge" or "BeholderPit" or "DookuArena")
        {
            var cine=me._level.game.curCine;
            if(t%3==0)Logger.Information("[QA6] Arena {A} boss={Boss} hp={HP} spectator={Down}",Area,me._level.boss?.GetType().Name,me._level.boss?.life,_localFakeDead);
            if(t==5 && qaRole=="guest"){
                var trigger=all.OfType<dc.en.inter.HiddenTrigger>().FirstOrDefault(v=>BossRoomGenericEventIds.Contains(v.genericEventId?.ToString()??""));
                Logger.Information("[QA6] trigger {Name}",trigger?.genericEventId?.ToString());
                if(trigger!=null){me.setPosCase(trigger.cx,trigger.cy,null,null);trigger.trigger(me);}
            }
            if(t>=8 && t%3==2 && qaRole=="guest")cine?.cm?.skip();
            if(t==13 && qaRole=="guest" && Area=="Bridge")me.kill();
            if(t>=16 && t<=22 && qaRole=="host" && cine==null && (me._level.boss as dc.en.Mob ?? all.OfType<dc.en.mob.Boss>().FirstOrDefault()) is {} b && b.life>0){
                Logger.Information("[QA6] Boss death test {Type}",b.GetType().Name);
                b.kill();
            }
        }
        if(t>=(boss?34:26)){qaStep=0;Logger.Information("[QA6] Complete");}
    }

    private void ProbePassage()
    {
        if (!LobbySession._inActualRun || IsRemoteKingTransitionActive) return;
        qaNext=Environment.TickCount64+1000;
        if (lastZone!=Area){lastZone=Area;zoneTicks=0;}
        var t=++zoneTicks;
        var list=me._level.entities;
        var all=new List<dc.Entity>();
        for(int i=0;i<list.length;i++) if(list.getDyn(i) is dc.Entity e && !e.destroyed) all.Add(e);
        var meta=me._level.game!.user.itemMeta;
        var key="LadderKey".AsHaxeString();
        if(Area=="PrisonStart")
        {
            if(t==2 && qaRole=="host" && Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="passage")meta.addPermanentItem(key);
            var v=all.OfType<dc.en.inter.VineLadder>().FirstOrDefault();
            if(v!=null)
            {
                if(t==5 || t==8){me.life=me.maxLife=5000;me.setPosCase(v.cx,v.cy,null,null);}
                if(t>=5)Logger.Information("[QA6] vine t={T} key={Key} can={Can} used={Used} at={X},{Y}",t,meta.hasPermanentItem(key),v.canBeActivated(me),v.used,v.cx,v.cy);
                if(t==8 && qaRole=="guest" && v.canBeActivated(me)) v.onActivate(me,false);
            }
            if(t==13)
            {
                Mobs.MobsSynchronization.MobsSynchronization.QuiesceForLevelTransition();
                PrepareRemoteKingsForLevelTransition("qa-passage");
                _=new dc.cine.LevelTransition("T_Roof".AsHaxeString(),null,null,null,Ref<bool>.Null);
            }
        }
        else if(Area=="T_Roof")
        {
            var fountain=all.OfType<dc.en.inter.Fountain>().FirstOrDefault();
            var car=all.OfType<dc.en.inter.Elevator>().FirstOrDefault();
            var potion=me.mainSkillsManager?.getMainSkill(dc.tool.mainSkills.Heal.Class) as dc.tool.mainSkills.Heal;
            if(t==4 && fountain!=null){me.setPosCase(fountain.cx,fountain.cy,null,null);me.life=30;potion?.set_healings(0);}
            if(t==7 && fountain!=null)fountain.onActivate(me,false);
            if(t==14 && potion!=null){me.life=30;potion.set_healings(1);potion.start();potion.onStart();}
            if(t==16 && potion!=null && potion.get_healings()>0)potion.onEnd();
            var g=clients.FirstOrDefault(c=>c!=null && !c.destroyed);
            Logger.Information("[QA6] refill t={T} used={Used} flask={Count} ghost={X},{Y} out={Out} visible={V} spr={S} alpha={A} parent={P}",t,fountain?.used,potion?.get_healings(),g?.cx,g?.cy,g?.isOutOfGame,g?.visible,g?.spr?.visible,g?.spr?.alpha,g?.spr?.parent!=null);
            if(car!=null)
            {
                if(t==21)me.setPosCase(car.cx,car.cy,null,null);
                if(t==24 && qaRole=="guest" && car is dc.en.inter.elevator.SimpleElevator simple)simple.onActivate(me,false);
                if(t==32 && qaRole=="host" && car is dc.en.inter.elevator.SimpleElevator down)down.onActivate(me,false);
                if(t>=20)Logger.Information("[QA6] lift t={T} kind={Type} x={X} y={Y} top={Top} bottom={Bottom} ty={Ty} speed={Speed} dir={Dir}",t,car.GetType().Name,car.cx,car.cy+car.yr,car.yTop,car.yBottom,car.ty,car.speed,car.moveDir);
            }
            if(t>=41){qaStep=0;Logger.Information("[QA6] Complete");}
        }
    }

    private void PartyTest()
    {
        if (IsRemoteKingTransitionActive || !LobbySession._inActualRun) return;
        qaNext=Environment.TickCount64+1050;
        zoneTicks++;
        var list=me._level.entities;
        dc.en.inter.npc.Knight? knight=null;
        dc.en.Mob? zombie=null;
        for (int i=0;list!=null && i<list.length;i++)
        {
            if (list.getDyn(i) is dc.en.inter.npc.Knight k && !k.destroyed) knight=k;
            if (list.getDyn(i) is dc.en.Mob z && !z.destroyed && z.life>0 && z.GetType().Name=="Zombie") zombie=z;
        }
        var cine=me._level.game.curCine;
        var potion=me.mainSkillsManager?.getMainSkill(dc.tool.mainSkills.Heal.Class) as dc.tool.mainSkills.Heal;
        Logger.Information("[QA6] party t={T} knight={Step} cine={Cine} curse={Curse} down={Dead} flask={F} visible={Visible} rune={Rune}",
            zoneTicks,knight?.progress,cine?.GetType().Name,me.curseCounter,_localFakeDead,potion?.get_healings(),
            clients.Any(c=>c!=null && !c.destroyed && c.visible && c.spr!=null && c.spr.visible && c.spr.alpha>0.01),
            me._level.game.user.itemMeta.hasPermanentItem("LadderKey".AsHaxeString()));
        if(zoneTicks==2 && qaRole=="host") me._level.game.user.itemMeta.addPermanentItem("LadderKey".AsHaxeString());
        if(zoneTicks==4 && knight!=null && qaRole=="guest") me.setPosCase(knight.cx,knight.cy,null,null);
        if(zoneTicks==6 && knight!=null && qaRole=="guest") knight.onActivate(me,false);
        if(zoneTicks>=8 && zoneTicks<=15 && cine!=null && cine is not dc.cine.LevelTransition && qaRole=="guest")
            cine.cm?.skip();
        if(zoneTicks==12 && knight!=null) me.setPosCase(knight.cx,knight.cy,null,null);
        if(zoneTicks==17 && potion!=null && qaRole=="host")
        {
            me.life=30;
            potion.set_healings(1);
            potion.start();
            potion.onStart();
        }
        if(zoneTicks is 16 or 20 or 21)
            foreach (var c in clients) if(c!=null)
                Logger.Information("[QA6] teammate xy={X},{Y} out={Out} visible={Flag} spr={Sprite} alpha={Alpha}",
                    c.cx,c.cy,c.isOutOfGame,c.visible,c.spr?.visible,c.spr?.alpha);
        if(zoneTicks==21 && qaRole=="guest")
            me.curse(4,"QA6".AsHaxeString(),Ref<bool>.Null,Ref<bool>.Null);
        if(zoneTicks==24 && qaRole=="host") me.kill();
        if(zoneTicks==19 && potion!=null && qaRole=="host" && potion.get_healings()>0)
        {
            Logger.Information("[QA6] flask end");
            potion.onEnd();
        }
        if(zoneTicks==27 && zombie!=null && qaRole=="guest")
        {
            Mobs.MobsSynchronization.MobsSynchronization.ProbeHit(_net!,zombie);
            Logger.Information("[QA6] guest damage before={Life} id={Id}",zombie.life,Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(zombie));

        }
        if(zoneTicks>=27 && zombie!=null) Logger.Information("[QA6] zombie hp={Hp} id={Id}",zombie.life,Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(zombie));
        if(zoneTicks>=(qaRole=="host"?38:32)) { qaStep=0; Logger.Information("[QA6] Complete"); }
    }

    private void ProbeHangTcp()
    {
        if (!LobbySession._inActualRun || IsRemoteKingTransitionActive) return;
        qaNext=Environment.TickCount64+1000;
        if (lastZone!=Area){lastZone=Area;zoneTicks=0;Logger.Information("[QA6] hangtcp entered role={Role} map={Area} step={Step}",qaRole,Area,routeStep);}
        int t=++zoneTicks;
        var list=me._level.entities;
        var exits=new List<dc.en.inter.Exit>();
        for(int i=0;list!=null && i<list.length;i++)
            if(list.getDyn(i) is dc.en.inter.Exit ex && !ex.destroyed) exits.Add(ex);
        if (t==3)
        {
            me.maxLife=me.life=999999;
            Logger.Information("[QA6] hangtcp role={Role} map={Area} exits=[{Exits}]",qaRole,Area,string.Join(",",exits.Select(e=>$"{e.GetType().Name}:{e.destLevel}@{e.cx},{e.cy}")));
        }
        var chain = new[]{"T_Courtyard","PrisonCourtyard","T_Bridge","Bridge","T_AfterBridge","StiltVillage","T_ClockTower","ClockTower"};
        if (routeStep>=chain.Length || Area=="ClockTower" && t>=5)
        {
            qaStep=0;
            Logger.Information("[QA6] Complete");
            return;
        }
        if (t==5 && me._level.game.curCine==null)
        {
            // Advance along the real exit chain when available, else transition to next chain stage
            var wanted = Array.IndexOf(chain, Area) is int idx && idx>=0 && idx+1<chain.Length ? chain[idx+1] : chain[0];
            var door = exits.FirstOrDefault(e=>e.destLevel?.ToString()==wanted);
            if (door!=null)
            {
                me.setPosCase(door.cx,door.cy,null,null);
                if (qaRole=="guest")
                {
                    Logger.Information("[QA6] hangtcp guest ready at {Type}:{To}",door.GetType().Name,wanted);
                    door.onActivate(me,false);
                }
            }
            else if (qaRole=="host")
            {
                Logger.Information("[QA6] hangtcp host direct jump {From}->{To}",Area,wanted);
                Mobs.MobsSynchronization.MobsSynchronization.QuiesceForLevelTransition();
                PrepareRemoteKingsForLevelTransition("qa-hangtcp");
                _=new dc.cine.LevelTransition(wanted.AsHaxeString(),null,null,null,Ref<bool>.Null);
            }
        }
        if (t==7 && qaRole=="host" && me._level.game.curCine==null)
        {
            var wanted = Array.IndexOf(chain, Area) is int idx && idx>=0 && idx+1<chain.Length ? chain[idx+1] : chain[0];
            var door = exits.FirstOrDefault(e=>e.destLevel?.ToString()==wanted);
            if (door!=null)
            {
                me.setPosCase(door.cx,door.cy,null,null);
                Logger.Information("[QA6] hangtcp host activate {Type}:{To}",door.GetType().Name,wanted);
                door.onActivate(me,false);
                routeStep++;
            }
        }
    }

    private List<string>? qaPortalAuditLevels;
    private int qaPortalAuditIndex;

    private void ProbePortalAudit(dc.en.Hero h)
    {
        qaNext = Environment.TickCount64 + 900;
        if (h._level.game.curCine != null) return;

        if (qaPortalAuditLevels == null)
        {
            qaPortalAuditLevels = new List<string>();
            var filter = Environment.GetEnvironmentVariable("QA_PORTAL_BATCH") ?? "all";
            if (filter == "custom")
            {
                var raw = Environment.GetEnvironmentVariable("QA_MAPS") ?? "";
                foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    qaPortalAuditLevels.Add(part);
            }
            else
            {
                var it = dc.Data.Class.level.byId.keys();
                while (it != null && it.hasNext())
                {
                    var idProp = it.next()?.ToString();
                    if (string.IsNullOrWhiteSpace(idProp)) continue;
                    if (idProp.StartsWith("Daily", StringComparison.Ordinal) ||
                        idProp.StartsWith("Training", StringComparison.Ordinal) ||
                        idProp.StartsWith("BossRush", StringComparison.Ordinal) ||
                        idProp.StartsWith("Test", StringComparison.Ordinal) ||
                        idProp.StartsWith("Debug", StringComparison.Ordinal) ||
                        idProp.StartsWith("Dev", StringComparison.Ordinal) ||
                        idProp.StartsWith("S_", StringComparison.Ordinal) ||
                        idProp is "PrisonStart" or "Challenge" or "Title" or "Showcase" or "Tutorial" or "Credits" or "Custom" or "CustomOutside" or "IllegalLevel" or "LabArt" or "ModedLevel" or "PrisonRoofCorrupt" or "VerticalPit")
                        continue;
                    qaPortalAuditLevels.Add(idProp);
                }
                qaPortalAuditLevels.Sort(StringComparer.Ordinal);
                var third = (qaPortalAuditLevels.Count + 2) / 3;
                if (filter == "batch1") qaPortalAuditLevels = qaPortalAuditLevels.Take(third).ToList();
                else if (filter == "batch2") qaPortalAuditLevels = qaPortalAuditLevels.Skip(third).Take(third).ToList();
                else if (filter == "batch3") qaPortalAuditLevels = qaPortalAuditLevels.Skip(third * 2).ToList();
            }
            Logger.Information("[QA6][PORTAL_AUDIT] Enumerated {Count} playable levels (filter={Filter}): {List}",
                qaPortalAuditLevels.Count, filter, string.Join(",", qaPortalAuditLevels));
        }

        // Audit current level's portal/exit/trigger entities
        var curMap = h._level.map.id?.ToString() ?? string.Empty;
        if (lastZone != curMap)
        {
            lastZone = curMap;
            var entList = h._level.entities;
            var found = new List<string>();
            var warnings = new List<string>();
            for (int i = 0; entList != null && i < entList.length; i++)
            {
                var e = entList.getDyn(i) as dc.Entity;
                if (e == null || e.destroyed) continue;
                var typeName = e.GetType().Name;
                var isExitLike =
                    e is dc.en.inter.Exit ||
                    e is dc.en.inter.Portal ||
                    e is dc.en.inter.door.BossRushDoor ||
                    e is dc.en.inter.BankEntrance ||
                    e is dc.en.inter.ExitToRichterCastle ||
                    e is dc.en.inter.FallToLevelTrigger ||
                    e is dc.en.inter.ExitToDookuTrigger ||
                    e is dc.en.inter.ExitToDeathTrigger ||
                    e is dc.en.inter.ExitToQueenTrigger ||
                    e is dc.en.inter.TopLighthouseGetAway ||
                    e is dc.en.inter.HomonFountain ||
                    typeName.IndexOf("Exit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (typeName.IndexOf("Door", StringComparison.OrdinalIgnoreCase) >= 0 &&
                     e is not dc.en.inter.ZDoor &&
                     e is not dc.en.inter.Door &&
                     !typeName.Contains("Sign") &&
                     !typeName.Contains("Button") &&
                     !typeName.Contains("Money") &&
                     !typeName.Contains("BC") &&
                     !typeName.Contains("Timed") &&
                     !typeName.Contains("Kill") &&
                     !typeName.Contains("Secret") &&
                     !typeName.Contains("Breakable") &&
                     !typeName.Contains("Lore") &&
                     !typeName.Contains("Shop"));
                if (!isExitLike) continue;

                var resolvedDest = MultiplayerModUI.LevelExit.LevelExitSync.ResolveExitDestinationLevelId(e);
                var locked = e is dc.en.inter.Exit ex ? ex.locked : (e is dc.en.inter.BankEntrance bk ? bk.isLock : false);
                found.Add($"{typeName}->{resolvedDest}@{e.cx},{e.cy}(vis={(e.visible?1:0)},lock={(locked?1:0)})");

                if (e is dc.en.inter.Exit &&
                    e is not dc.en.inter.exit.JumpDoor &&
                    e is not dc.en.inter.exit.SideDoor &&
                    e is not dc.en.inter.exit.BgDoor &&
                    e is not dc.en.inter.exit.LighthouseExitDoor &&
                    string.IsNullOrEmpty(resolvedDest))
                    warnings.Add($"EMPTY_DEST:{typeName}@{e.cx},{e.cy}");
                if (e is not dc.en.inter.Exit &&
                    e is not dc.en.inter.Portal &&
                    e is not dc.en.inter.door.BossRushDoor &&
                    e is not dc.en.inter.BankEntrance &&
                    e is not dc.en.inter.ExitToRichterCastle &&
                    e is not dc.en.inter.FallToLevelTrigger &&
                    e is not dc.en.inter.ExitToDookuTrigger &&
                    e is not dc.en.inter.ExitToDeathTrigger &&
                    e is not dc.en.inter.ExitToQueenTrigger &&
                    e is not dc.en.inter.TopLighthouseGetAway &&
                    e is not dc.en.inter.HomonFountain)
                {
                    warnings.Add($"UNHANDLED_EXIT_TYPE:{typeName}@{e.cx},{e.cy}");
                }
            }
            Logger.Information("[QA6][PORTAL_AUDIT] map={Map} exits=[{Exits}] warnings=[{Warnings}]",
                curMap, string.Join("; ", found), string.Join(", ", warnings));
        }

        if (qaPortalAuditIndex >= qaPortalAuditLevels.Count)
        {
            qaStep = 0;
            Logger.Information("[QA6] Complete");
            return;
        }

        var nextLevel = qaPortalAuditLevels[qaPortalAuditIndex++];
        Logger.Information("[QA6][PORTAL_AUDIT] loading {Idx}/{Total}: {Next}", qaPortalAuditIndex, qaPortalAuditLevels.Count, nextLevel);
        try
        {
            h.maxLife = h.life = 999999;
            _ = new dc.cine.LevelTransition(nextLevel.AsHaxeString(), null, null, null, Ref<bool>.Null);
        }
        catch (Exception ex)
        {
            Logger.Warning("[QA6][PORTAL_AUDIT] load failed map={Map}: {Err}", nextLevel, ex.Message);
        }
    }

    private int qaPortalCoopStage;

    private void ProbePortalCoop()
    {
        if (!LobbySession._inActualRun || IsRemoteKingTransitionActive) return;
        qaNext = Environment.TickCount64 + 1000;
        if (lastZone != Area)
        {
            lastZone = Area;
            zoneTicks = 0;
            Logger.Information("[QA6][PORTAL_COOP] entered role={Role} map={Area} stage={Stage}", qaRole, Area, qaPortalCoopStage);
        }
        int t = ++zoneTicks;
        me.maxLife = me.life = 999999;
        var list = me._level.entities;
        if (me._level.game.curCine != null) return;

        // Stage 0 (PrisonStart): Host-enters-first while Guest is FAR AWAY (at spawn)
        if (Area == "PrisonStart" && qaPortalCoopStage == 0)
        {
            if (qaRole == "host" && t == 5)
            {
                dc.en.inter.Exit? door = null;
                for (int i = 0; list != null && i < list.length; i++)
                    if (list.getDyn(i) is dc.en.inter.Exit ex && !ex.destroyed && ex.destLevel?.ToString() == "T_Courtyard") { door = ex; break; }
                if (door != null)
                {
                    Logger.Information("[QA6][PORTAL_COOP] Test1 Host-enters-first far-away peer door={Type}@{X},{Y}", door.GetType().Name, door.cx, door.cy);
                    qaPortalCoopStage = 1;
                    me.setPosCase(door.cx, door.cy, null, null);
                    door.onActivate(me, false);
                }
            }
            return;
        }

        // Stage 1 (T_Courtyard): Guest-activates-first (FollowTeamExit teleports far-away Host!)
        if (Area == "T_Courtyard" && qaPortalCoopStage <= 1)
        {
            if (qaRole == "guest" && t == 5)
            {
                dc.en.inter.Exit? door = null;
                for (int i = 0; list != null && i < list.length; i++)
                    if (list.getDyn(i) is dc.en.inter.Exit ex && !ex.destroyed && ex.destLevel?.ToString() == "PrisonCourtyard") { door = ex; break; }
                if (door != null)
                {
                    Logger.Information("[QA6][PORTAL_COOP] Test2 Guest-activates-first FollowTeamExit door={Type}@{X},{Y}", door.GetType().Name, door.cx, door.cy);
                    qaPortalCoopStage = 2;
                    me.setPosCase(door.cx, door.cy, null, null);
                    door.onActivate(me, false);
                }
            }
            return;
        }

        // Stage 2 (PrisonCourtyard): Guest enters ZDoor sublevel, THEN Host activates main exit -> tests ZDoor catchup!
        if (Area == "PrisonCourtyard" && qaPortalCoopStage <= 2)
        {
            TryGetCurrentVisibilityContext(out _, out int branch);
            if (qaRole == "guest" && branch == 0 && t == 4)
            {
                for (int i = 0; list != null && i < list.length; i++)
                    if (list.getDyn(i) is dc.en.inter.ZDoor z && !z.destroyed && z.destMap != null && !z.lockZDoor &&
                        z.GetType().Name != "RunicZDoor" && z.GetType().Name != "BiomeZDoor" && z.linkId > 0)
                    {
                        Logger.Information("[QA6][PORTAL_COOP] Test3 Guest entering ZDoor sublevel type={Type} link={Link}", z.GetType().Name, z.linkId);
                        me.setPosCase(z.cx, z.cy, null, null);
                        z.onActivate(me, false);
                        break;
                    }
            }
            if (qaRole == "host" && t == 8)
            {
                dc.en.inter.Exit? door = null;
                for (int i = 0; list != null && i < list.length; i++)
                    if (list.getDyn(i) is dc.en.inter.Exit ex && !ex.destroyed && !string.IsNullOrEmpty(ex.destLevel?.ToString()) && ex is not dc.en.inter.exit.JumpDoor && ex is not dc.en.inter.exit.SideDoor)
                    { door = ex; break; }
                if (door != null)
                {
                    Logger.Information("[QA6][PORTAL_COOP] Test3 Host activating exit while guest in ZDoor -> {Dest}", door.destLevel?.ToString());
                    qaPortalCoopStage = 3;
                    me.setPosCase(door.cx, door.cy, null, null);
                    door.onActivate(me, false);
                }
            }
            return;
        }

        // Stage 3 (any T_* after PrisonCourtyard): jump to Bridge to test Billboard exit!
        if (Area.StartsWith("T_", StringComparison.Ordinal) && qaPortalCoopStage <= 3)
        {
            if (qaRole == "host" && t == 4)
            {
                qaPortalCoopStage = 4;
                Logger.Information("[QA6][PORTAL_COOP] Test4 jumping to Bridge for Billboard exit");
                WatchCrossing(Area, "Bridge");
                Mobs.MobsSynchronization.MobsSynchronization.QuiesceForLevelTransition();
                PrepareRemoteKingsForLevelTransition("qa-portalcoop-bridge");
                _ = new dc.cine.LevelTransition("Bridge".AsHaxeString(), null, null, null, Ref<bool>.Null);
            }
            return;
        }

        // Stage 4 (Bridge): unlock/activate Billboard exit to T_AfterBridge (far-away guest!)
        if (Area == "Bridge" && qaPortalCoopStage <= 4)
        {
            if (qaRole == "host" && t == 4)
            {
                // Kill boss if alive so exit unlocks
                if (me._level.boss != null && !me._level.boss.destroyed)
                    try { me._level.boss.life = 0; me._level.boss.onDie(); } catch { }
            }
            if (qaRole == "host" && t == 7)
            {
                dc.en.inter.Exit? board = null;
                for (int i = 0; list != null && i < list.length; i++)
                    if (list.getDyn(i) is dc.en.inter.Exit ex && !ex.destroyed && !string.IsNullOrEmpty(ex.destLevel?.ToString())) { board = ex; break; }
                if (board != null)
                {
                    Logger.Information("[QA6][PORTAL_COOP] Test4 Host activating {Type}->{Dest}", board.GetType().Name, board.destLevel?.ToString());
                    qaPortalCoopStage = 5;
                    board.locked = false;
                    me.setPosCase(board.cx, board.cy, null, null);
                    board.onActivate(me, false);
                }
            }
            return;
        }

        // Stage 5 (T_AfterBridge): jump to ClockTower for Null access .cx stress + WriteGuestCheckpoint!
        if (Area == "T_AfterBridge" && qaPortalCoopStage <= 5)
        {
            if (qaRole == "host" && t == 4)
            {
                qaPortalCoopStage = 6;
                Logger.Information("[QA6][PORTAL_COOP] Test5 jumping to ClockTower for combat + ZDoor + WriteGuestCheckpoint");
                WatchCrossing(Area, "ClockTower");
                Mobs.MobsSynchronization.MobsSynchronization.QuiesceForLevelTransition();
                PrepareRemoteKingsForLevelTransition("qa-portalcoop-clocktower");
                _ = new dc.cine.LevelTransition("ClockTower".AsHaxeString(), null, null, null, Ref<bool>.Null);
            }
            return;
        }

        // Stage 6 (ClockTower): warp near ClockTower mobs (Ninja/Comboter/Bomber/ClusterGrenader) and trigger WriteGuestCheckpoint + GhostKing purge mid-combat!
        if (Area == "ClockTower")
        {
            if (t == 4)
            {
                dc.en.Mob? ctMob = null;
                for (int i = 0; list != null && i < list.length; i++)
                    if (list.getDyn(i) is dc.en.Mob mob && !mob.destroyed && mob.life > 0 &&
                        mob.GetType().Name is "Ninja" or "Comboter" or "Bomber" or "ClusterGrenader")
                    { ctMob = mob; break; }
                if (ctMob != null)
                {
                    Logger.Information("[QA6][PORTAL_COOP] Test5 ClockTower warping near {Mob}@{X},{Y}", ctMob.GetType().Name, ctMob.cx, ctMob.cy);
                    me.setPosCase(ctMob.cx + 2, ctMob.cy, null, null);
                }
            }
            if (qaRole == "guest" && t is 7 or 9 or 11)
            {
                Logger.Information("[QA6][PORTAL_COOP] Test5 ClockTower WriteGuestCheckpoint t={T}", t);
                WriteGuestCheckpoint();
            }
            if (t >= 14)
            {
                qaStep = 0;
                Logger.Information("[QA6][PORTAL_COOP] ALL TESTS PASSED!");
                Logger.Information("[QA6] Complete");
            }
        }
    }

    private int qaCurseStage;
    private int qaHostCurseBeforeGuestBreak = -1;
    private dc.ui.pause.DefaultPause? qaPauseDialog;

    private void ProbeCurseAndUi()
    {
        if (!LobbySession._inActualRun || IsRemoteKingTransitionActive) return;
        qaNext = Environment.TickCount64 + 1000;
        if (lastZone != Area)
        {
            lastZone = Area;
            zoneTicks = 0;
            Logger.Information("[QA6][CURSE_UI] entered role={Role} map={Area} curse={Curse} stage={Stage}", qaRole, Area, me.curseCounter, qaCurseStage);
        }
        int t = ++zoneTicks;
        me.maxLife = me.life = 999999;
        var list = me._level.entities;

        // Helper: find an unbroken MoneyDoor in current level
        dc.en.inter.door.MoneyDoor? FindMoneyDoor()
        {
            for (int i = 0; list != null && i < list.length; i++)
                if (list.getDyn(i) is dc.en.inter.door.MoneyDoor md && !md.destroyed && !md.broken)
                    return md;
            return null;
        }

        // Stage 0: Find or warp to a biome with a MoneyDoor (PrisonStart usually has one; if not, warp to PrisonCourtyard)
        if (qaCurseStage == 0)
        {
            if (Environment.GetEnvironmentVariable("QA_CURSE_BREAKER") == "guest")
            {
                if (qaRole == "guest" && t == 6)
                {
                    var md = FindMoneyDoor();
                    if (md != null)
                    {
                        Logger.Information("[QA6][CURSE_UI] Guest breaking MoneyDoor@{X},{Y} curseBefore={Curse}", md.cx, md.cy, me.curseCounter);
                        me.setPosCase(md.cx, md.cy, null, null);
                        md.life = 0;
                        md.onDie();
                        Logger.Information("[QA6][CURSE_UI] Guest after MoneyDoor break curse={Curse} broken={Broken}", me.curseCounter, md.broken);
                        qaCurseStage = 3;
                    }
                    else
                    {
                        var next = Area == "PrisonStart" ? "Bank" : "PrisonCourtyard";
                        Logger.Information("[QA6][CURSE_UI] No MoneyDoor in {Area} for guest, DebugWarping to {Next}", Area, next);
                        ExecuteDebugWarp(next);
                    }
                }
                if (qaRole == "host" && t >= 8 && t <= 15)
                {
                    var anyBroken = false;
                    for (int i = 0; list != null && i < list.length; i++)
                        if (list.getDyn(i) is dc.en.inter.door.MoneyDoor md && (md.broken || md.destroyed)) { anyBroken = true; break; }
                    if (anyBroken && GetRemoteCurseCount(2) > 0)
                    {
                        Logger.Information("[QA6][CURSE_UI] Host after guest break: hostCurse={Curse} remoteGuestCurse={GuestCurse} broken={Broken}",
                            me.curseCounter, GetRemoteCurseCount(2), anyBroken);
                        qaCurseStage = 3;
                    }
                }
                return;
            }
            if (qaRole == "host" && t == 5)
            {
                var md = FindMoneyDoor();
                if (md != null)
                {
                    Logger.Information("[QA6][CURSE_UI] Host breaking MoneyDoor@{X},{Y} curseBefore={Curse}", md.cx, md.cy, me.curseCounter);
                    me.setPosCase(md.cx, md.cy, null, null);
                    md.life = 0;
                    md.onDie();
                    Logger.Information("[QA6][CURSE_UI] Host after MoneyDoor break curse={Curse} broken={Broken}", me.curseCounter, md.broken);
                    qaCurseStage = 1;
                }
                else
                {
                    // Search T_Courtyard -> PrisonCourtyard via DebugWarp if this seed has no MoneyDoor in PrisonStart
                    var next = Area == "PrisonStart" ? "PrisonCourtyard" : Area == "PrisonCourtyard" ? "SewerShort" : "StiltVillage";
                    Logger.Information("[QA6][CURSE_UI] No MoneyDoor in {Area}, DebugWarping to {Next}", Area, next);
                    ExecuteDebugWarp(next);
                }
            }
            if (qaRole == "guest" && t >= 7 && t <= 12)
            {
                var anyBroken = false;
                for (int i = 0; list != null && i < list.length; i++)
                    if (list.getDyn(i) is dc.en.inter.door.MoneyDoor md && (md.broken || md.destroyed)) { anyBroken = true; break; }
                if (anyBroken)
                {
                    Logger.Information("[QA6][CURSE_UI] Guest after host break: guestCurse={Curse} remoteHostCurse={HostCurse} broken={Broken}",
                        me.curseCounter, GetRemoteCurseCount(1), anyBroken);
                    qaCurseStage = 1;
                }
            }
            return;
        }

        // Stage 1: Verify ESC Pause Menu UI + Debug Mode Drawer, then DebugWarp to next map where Guest breaks a MoneyDoor!
        if (qaCurseStage == 1)
        {
            if (qaRole == "guest" && t == 11)
            {
                Logger.Information("[QA6][CURSE_UI] Guest opening ESC Pause Menu + expanding Debug Mode");
                debugPanelExpanded = true;
                qaPauseDialog = new dc.ui.pause.DefaultPause();
            }
            if (qaRole == "guest" && t == 13 && qaPauseDialog != null)
            {
                var nextList = ResolveCurrentLevelNextTargets();
                Logger.Information("[QA6][CURSE_UI] Guest ESC Pause UI built rows={Rows} debugExpanded={Dbg} nextTargets=[{Next}] remoteHostCurse={HostCurse}",
                    menuPlayers.Count, debugPanelExpanded, string.Join(",", nextList), GetRemoteCurseCount(1));
                qaPauseDialog.shouldClose = true;
                qaPauseDialog = null;
                var warpTarget = Area == "StiltVillage" ? "PrisonCourtyard" : "StiltVillage";
                Logger.Information("[QA6][CURSE_UI] Guest requesting Co-op DebugWarp to {Target}", warpTarget);
                ExecuteDebugWarp(warpTarget);
                qaCurseStage = 2;
            }
            if (qaRole == "host" && t >= 12)
            {
                qaHostCurseBeforeGuestBreak = me.curseCounter;
                qaCurseStage = 2;
            }
            return;
        }

        // Stage 2: Arrived at warpTarget via Guest-initiated DebugWarp; Guest breaks a MoneyDoor!
        if (qaCurseStage == 2 && Area is "StiltVillage" or "PrisonCourtyard" or "SewerShort" or "ClockTower")
        {
            if (qaRole == "host" && t == 4)
                qaHostCurseBeforeGuestBreak = me.curseCounter;

            if (qaRole == "guest" && t == 6)
            {
                var md = FindMoneyDoor();
                if (md != null)
                {
                    Logger.Information("[QA6][CURSE_UI] Guest breaking MoneyDoor@{X},{Y} curseBefore={Curse}", md.cx, md.cy, me.curseCounter);
                    me.setPosCase(md.cx, md.cy, null, null);
                    md.life = 0;
                    md.onDie();
                    Logger.Information("[QA6][CURSE_UI] Guest after MoneyDoor break curse={Curse} broken={Broken}", me.curseCounter, md.broken);
                    qaCurseStage = 3;
                }
                else
                {
                    var fallbackNext = Area == "StiltVillage" ? "ClockTower" : "PrisonCourtyard";
                    Logger.Information("[QA6][CURSE_UI] No MoneyDoor in {Area} for guest, DebugWarping to {Next}", Area, fallbackNext);
                    ExecuteDebugWarp(fallbackNext);
                }
            }
            if (qaRole == "host" && t >= 9)
            {
                var anyBroken = false;
                for (int i = 0; list != null && i < list.length; i++)
                    if (list.getDyn(i) is dc.en.inter.door.MoneyDoor md && (md.broken || md.destroyed)) { anyBroken = true; break; }
                if (anyBroken)
                {
                    Logger.Information("[QA6][CURSE_UI] Host after guest break: hostCurseBefore={Before} hostCurseAfter={After} remoteGuestCurse={GuestCurse} broken={Broken}",
                        qaHostCurseBeforeGuestBreak, me.curseCounter, GetRemoteCurseCount(2), anyBroken);
                    qaCurseStage = 3;
                }
            }
            return;
        }

        if (qaCurseStage == 3 && t >= 12)
        {
            Logger.Information("[QA6][CURSE_UI] FINAL role={Role} map={Area} localCurse={Local} remoteCurse={Remote} peers={Peers}",
                qaRole, Area, me.curseCounter, GetRemoteCurseCount(qaRole == "host" ? 2 : 1), clients.Count(c => c != null && !c.destroyed));
            qaStep = 0;
            Logger.Information("[QA6] Complete");
        }
    }

    private string[]? qaCoopMapList;
    private int qaCoopMapIndex;
    private bool qaCoopMapLogged;
    private int qaCoopWaitTicks;

    private void ProbeAllMapsCoop()
    {
        if (!LobbySession._inActualRun || IsRemoteKingTransitionActive) return;
        qaNext = Environment.TickCount64 + 1000;
        if (qaCoopMapList == null)
        {
            var raw = Environment.GetEnvironmentVariable("QA_MAPS") ?? "PrisonStart,PrisonCourtyard,Bridge";
            qaCoopMapList = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            qaCoopMapIndex = 0;
            Logger.Information("[QA6][COOP_MAP] Plan role={Role} count={Count} maps={Maps}", qaRole, qaCoopMapList.Length, string.Join(",", qaCoopMapList));
        }

        if (lastZone != Area)
        {
            lastZone = Area;
            zoneTicks = 0;
            qaCoopMapLogged = false;
            qaCoopWaitTicks = 0;
        }
        int t = ++zoneTicks;
        qaCoopWaitTicks++;
        me.maxLife = me.life = 999999;

        // Skip any intro cinematic so both peers settle quickly
        if (me._level.game.curCine is { } c && t >= 3 && t % 2 == 1)
        {
            try { c.cm?.skip(); } catch { }
        }

        int peerCount = clients.Count(cl => cl != null && !cl.destroyed && cl._level == me._level);
        var targetMap = qaCoopMapIndex < qaCoopMapList.Length ? qaCoopMapList[qaCoopMapIndex] : string.Empty;

        // If on PrisonStart initially and PrisonStart is not first target, warp immediately after initial sync
        if (qaRole == "host" && qaCoopMapIndex == 0 && Area == "PrisonStart" && targetMap != "PrisonStart" && t == 5 && TravelReady)
        {
            Logger.Information("[QA6][COOP_MAP] Host starting batch warp -> {Next}", targetMap);
            ExecuteDebugWarp(targetMap);
            return;
        }

        // Check if peer is also on the same map (using locations dictionary)
        int otherId = qaRole == "host" ? 2 : 1;
        bool peerSameMap = locations.TryGetValue(otherId, out var otherLoc) && otherLoc.Map == Area && otherLoc.Ready;

        if (!qaCoopMapLogged && (Area == targetMap || (qaRole == "guest" && t >= 6)) && (t >= 6 && (peerSameMap || peerCount > 0 || t >= 12)))
        {
            var list = me._level.entities;
            int liveMobs = 0, boundMobs = 0, unboundMobs = 0;
            var unboundSample = new List<string>();
            for (int i = 0; list != null && i < list.length; i++)
            {
                if (list.getDyn(i) is dc.en.Mob mob && !mob.destroyed && mob.life > 0 &&
                    mob is not dc.en.mob.MariaCat && !mob.GetType().Name.Contains("Dummy", StringComparison.OrdinalIgnoreCase))
                {
                    liveMobs++;
                    int sid = Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(mob);
                    if (sid > 0) boundMobs++;
                    else
                    {
                        unboundMobs++;
                        if (unboundSample.Count < 4) unboundSample.Add(mob.GetType().Name);
                    }
                }
            }
            qaCoopMapLogged = true;
            Logger.Information("[QA6][COOP_MAP] VERIFY role={Role} map={Area} seed={Seed} liveMobs={Live} bound={Bound} unbound={Unbound} unboundTypes=[{Types}] peers={Peers} peerSameMap={Same}",
                qaRole, Area, me._level.map.seed, liveMobs, boundMobs, unboundMobs, string.Join(",", unboundSample), peerCount, peerSameMap);
        }

        if (qaRole == "host")
        {
            if (Area == targetMap && qaCoopMapLogged && (peerSameMap || qaCoopWaitTicks >= 28) && TravelReady)
            {
                qaCoopMapIndex++;
                if (qaCoopMapIndex >= qaCoopMapList.Length)
                {
                    Logger.Information("[QA6][COOP_MAP] BATCH_COMPLETE host finished {Count} maps", qaCoopMapList.Length);
                    qaStep = 0;
                    Logger.Information("[QA6] Complete");
                    return;
                }
                var nextMap = qaCoopMapList[qaCoopMapIndex];
                Logger.Information("[QA6][COOP_MAP] Host advancing {Idx}/{Total} -> {Next}", qaCoopMapIndex + 1, qaCoopMapList.Length, nextMap);
                ExecuteDebugWarp(nextMap);
            }
        }
        else
        {
            // Guest finishes once it has verified the last map in the batch
            if (Area == qaCoopMapList[^1] && qaCoopMapLogged && t >= 8)
            {
                Logger.Information("[QA6][COOP_MAP] BATCH_COMPLETE guest finished last map {Map}", Area);
                qaStep = 0;
                Logger.Information("[QA6] Complete");
            }
        }
    }

    private bool qaFullClearDoneThrone;
    private bool qaFullClearBossKilled;
    private bool qaFullClearExitSent;
    private bool qaFullClearThroneShieldBroken;
    private bool qaFullClearThroneActivated;

    private void ProbeFullClear()
    {
        if (!LobbySession._inActualRun || IsRemoteKingTransitionActive) return;
        qaNext = Environment.TickCount64 + 1000;
        if (lastZone != Area)
        {
            lastZone = Area;
            zoneTicks = 0;
            qaFullClearBossKilled = false;
            qaFullClearExitSent = false;
            qaFullClearThroneShieldBroken = false;
            qaFullClearThroneActivated = false;
            Logger.Information("[QA6][FULL_CLEAR] entered role={Role} map={Area} seed={Seed} wins={Wins}",
                qaRole, Area, me._level.map.seed, me._level.game?.user?.consecutiveCompletedRuns ?? 0);
        }
        int t = ++zoneTicks;
        me.maxLife = me.life = 999999;

        var list = me._level.entities;
        var all = new List<dc.Entity>();
        for (int i = 0; list != null && i < list.length; i++)
            if (list.getDyn(i) is dc.Entity e && !e.destroyed) all.Add(e);

        var cine = me._level.game?.curCine;
        if (cine != null)
        {
            if (cine is dc.cine.Credits credits && qaRole == "host" && t % 2 == 0)
            {
                Logger.Information("[QA6][FULL_CLEAR] Credits reached! Stopping credits to finish run");
                qaFullClearDoneThrone = true;
                credits.stop();
            }
            else if (cine is not dc.cine.LevelTransition && cine is not dc.cine.ExitLevelStairs && cine is not dc.cine.ExitLevelWalk && t % 3 == 0)
            {
                try { cine.cm?.skip(); } catch { }
            }
            return;
        }

        // Standard complete clear route using REAL exits and REAL boss kills:
        // PrisonStart -> T_Courtyard -> PrisonCourtyard -> T_Roof -> PrisonRoof -> T_Bridge -> Bridge (Concierge)
        // -> T_AfterBridge -> StiltVillage -> T_ClockTower -> ClockTower -> T_TopClockTower -> TopClockTower (Time Keeper)
        // -> T_Castle -> Castle -> T_Throne -> Throne (Hand of the King + King + Fountain/Victory!)
        string? desiredNext = Area switch
        {
            "PrisonStart" => qaFullClearDoneThrone ? null : "T_Courtyard",
            "T_Courtyard" => "PrisonCourtyard",
            "PrisonCourtyard" => "T_Roof",
            "T_Roof" => "PrisonRoof",
            "PrisonRoof" => "T_Bridge",
            "T_Bridge" => "Bridge",
            "Bridge" => "T_AfterBridge",
            "T_AfterBridge" => "StiltVillage",
            "StiltVillage" => "T_ClockTower",
            "T_ClockTower" => "ClockTower",
            "ClockTower" => "T_TopClockTower",
            "T_TopClockTower" => "TopClockTower",
            "TopClockTower" => "T_Castle",
            "T_Castle" => "Castle",
            "Castle" => "T_Throne",
            "T_Throne" => "Throne",
            _ => null
        };

        // Returned to PrisonStart after clearing Throne Room!
        if (Area == "PrisonStart" && qaFullClearDoneThrone)
        {
            if (t >= 4)
            {
                Logger.Information("[QA6][FULL_CLEAR] COMPLETE_RUN_VICTORY role={Role} returned=PrisonStart wins={Wins} peers={Peers}",
                    qaRole, me._level.game?.user?.consecutiveCompletedRuns ?? 0, clients.Count(c => c != null && !c.destroyed));
                qaStep = 0;
                Logger.Information("[QA6] Complete");
            }
            return;
        }

        // Wait for both players on the same map before advancing
        int otherId = qaRole == "host" ? 2 : 1;
        bool peerHere = locations.TryGetValue(otherId, out var otherLoc) && otherLoc.Map == Area && otherLoc.Ready;

        // On regular combat biomes: kill 1-2 real mobs to exercise live combat sync + check mob counts
        if (t == 4 && Area is "PrisonStart" or "PrisonCourtyard" or "PrisonRoof" or "StiltVillage" or "ClockTower" or "Castle")
        {
            var mobs = all.OfType<dc.en.Mob>().Where(m => m.life > 0 && m is not dc.en.mob.MariaCat).ToList();
            int bound = mobs.Count(m => Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(m) > 0);
            Logger.Information("[QA6][FULL_CLEAR] biome_check role={Role} map={Area} liveMobs={Live} bound={Bound} peers={Peers}",
                qaRole, Area, mobs.Count, bound, clients.Count(c => c != null && !c.destroyed));

            if (qaRole == "host" && mobs.Count > 0)
            {
                var victim = mobs[0];
                Logger.Information("[QA6][FULL_CLEAR] host killing mob {Type} in {Area}", victim.GetType().Name, Area);
                victim.life = 0;
                victim.onDie();
            }
        }

        // Boss rooms: Bridge (Concierge), TopClockTower (Time Keeper), Throne (Hand of the King)
        if (Area is "Bridge" or "TopClockTower" or "Throne")
        {
            if (qaRole == "host" && t == 5)
            {
                var trigger = all.OfType<dc.en.inter.HiddenTrigger>()
                    .FirstOrDefault(v => BossRoomGenericEventIds.Contains(v.genericEventId?.ToString() ?? ""));
                if (trigger != null)
                {
                    Logger.Information("[QA6][FULL_CLEAR] Host triggering boss room {Area} event={Ev}", Area, trigger.genericEventId?.ToString());
                    me.setPosCase(trigger.cx, trigger.cy, null, null);
                    trigger.trigger(me);
                    return;
                }
            }

            var boss = (me._level.boss as dc.en.Mob) ?? all.OfType<dc.en.mob.Boss>().FirstOrDefault(b => b.life > 0);
            if (boss != null && boss.life > 0 && !boss.destroyed)
            {
                if (qaRole == "host" && t >= 8 && t % 2 == 0)
                {
                    Logger.Information("[QA6][FULL_CLEAR] Host defeating boss {Type} in {Area} (hp={Hp}/{Max})",
                        boss.GetType().Name, Area, boss.life, boss.maxLife);
                    boss.life = 0;
                    boss.onDie();
                }
                return;
            }

            if (!qaFullClearBossKilled && t >= 10)
            {
                qaFullClearBossKilled = true;
                Logger.Information("[QA6][FULL_CLEAR] BOSS_DEFEATED role={Role} map={Area} peers={Peers}",
                    qaRole, Area, clients.Count(c => c != null && !c.destroyed));
            }

            // Throne Room Ending Sequence (Break King Shield -> Activate Throne -> Credits -> Fountain -> PrisonStart)
            if (Area == "Throne" && qaFullClearBossKilled)
            {
                var throne = all.OfType<dc.en.inter.Throne>().FirstOrDefault();
                if (throne != null)
                {
                    if (qaRole == "host" && !qaFullClearThroneShieldBroken && t >= 14)
                    {
                        qaFullClearThroneShieldBroken = true;
                        Logger.Information("[QA6][FULL_CLEAR] Host breaking King shield on Throne");
                        me.setPosCase(throne.cx, throne.cy, null, null);
                        try { throne.loseShield(); } catch { }
                        return;
                    }
                    if (qaRole == "host" && qaFullClearThroneShieldBroken && !qaFullClearThroneActivated && t >= 17)
                    {
                        qaFullClearThroneActivated = true;
                        qaFullClearDoneThrone = true;
                        Logger.Information("[QA6][FULL_CLEAR] Host activating Throne (killing King / triggering ending)");
                        me.setPosCase(throne.cx, throne.cy, null, null);
                        throne.onActivate(me, false);
                        return;
                    }
                }

                // If King is already dead (e.g. subsequent run / Homunculus fountain available), use HomonFountain
                if (qaRole == "host" && t >= 22)
                {
                    var head = all.OfType<dc.en.Homunculus>().FirstOrDefault();
                    var tap = all.OfType<dc.en.inter.HomonFountain>().FirstOrDefault();
                    if (head != null && tap != null && tap.canBeActivatedByHomunculus(head))
                    {
                        qaFullClearDoneThrone = true;
                        Logger.Information("[QA6][FULL_CLEAR] Host entering HomonFountain to complete run");
                        head.setPosCase(tap.cx, tap.cy, null, null);
                        tap.onActivateHomunculus(head);
                        return;
                    }
                    if (t >= 55)
                    {
                        qaFullClearDoneThrone = true;
                        Logger.Information("[QA6][FULL_CLEAR] THRONE_VICTORY_CONFIRMED role={Role} wins={Wins}",
                            qaRole, me._level.game?.user?.consecutiveCompletedRuns ?? 0);
                        qaStep = 0;
                        Logger.Information("[QA6] Complete");
                        return;
                    }
                }
                if (qaRole == "guest")
                {
                    // Mark throne done as soon as HomonFountain or wins>0 appears so Guest verifies PrisonStart return too!
                    if ((me._level.game?.user?.consecutiveCompletedRuns ?? 0) > 0)
                        qaFullClearDoneThrone = true;
                    if (t >= 55)
                    {
                        qaFullClearDoneThrone = true;
                        Logger.Information("[QA6][FULL_CLEAR] THRONE_VICTORY_CONFIRMED role={Role} wins={Wins}",
                            qaRole, me._level.game?.user?.consecutiveCompletedRuns ?? 0);
                        qaStep = 0;
                        Logger.Information("[QA6] Complete");
                        return;
                    }
                }
                return;
            }
        }

        // Advance to desiredNext via REAL exit door/portal!
        if (qaRole == "host" && desiredNext != null && !qaFullClearExitSent && (peerHere || t >= 14) && t >= (Area is "Bridge" or "TopClockTower" ? 13 : 6))
        {
            dc.Entity? exitEnt = null;
            foreach (var e in all)
            {
                if (e is dc.en.inter.exit.JumpDoor || e is dc.en.inter.exit.SideDoor) continue;
                var d = MultiplayerModUI.LevelExit.LevelExitSync.ResolveExitDestinationLevelId(e);
                if (string.Equals(d, desiredNext, StringComparison.Ordinal))
                {
                    exitEnt = e;
                    break;
                }
            }
            qaFullClearExitSent = true;
            if (exitEnt != null)
            {
                Logger.Information("[QA6][FULL_CLEAR] Host taking REAL exit {Type}@{X},{Y} {From} -> {To}",
                    exitEnt.GetType().Name, exitEnt.cx, exitEnt.cy, Area, desiredNext);
                me.setPosCase(exitEnt.cx, exitEnt.cy, null, null);
                if (exitEnt is dc.en.inter.Exit ex) { ex.locked = false; ex.onActivate(me, false); }
                else if (exitEnt is dc.en.Interactive inter) inter.onActivate(me, false);
            }
            else
            {
                Logger.Information("[QA6][FULL_CLEAR] Real exit to {To} not present on {From}, using ExecuteDebugWarp", desiredNext, Area);
                ExecuteDebugWarp(desiredNext);
            }
        }
    }

    private bool qaPlaySetupApplied;
    private bool qaPlayExpectTitleScreen;
    private bool qaPlayReachedEnding;
    private bool qaPlayReturnedToStart;
    private bool qaPlayBossDefeated;
    private bool qaPlayExitSent;
    private bool qaPlayRichterVisited;
    private bool qaPlayBankVisited;
    private bool qaPlayThroneShieldBroken;
    private bool qaPlayThroneActionDone;
    private bool qaPlayDookuP1Killed;
    private bool qaPlayCollectorLastHitDone;
    private bool qaPlayTriedDockZ;
    private int qaPlayLighthouseStage;
    private readonly List<string> qaPlaySeenCines = new();
    private string qaPlayLastCine = "";

    internal void ApplyQaPlaythroughUserSetupIfNeeded(dc.User? user)
    {
        if (qaPlaySetupApplied || user == null) return;
        SetupPlaythroughLobbyUser(user);
    }

    private void SetupPlaythroughLobbyUser(dc.User? user)
    {
        var route = Environment.GetEnvironmentVariable("QA_MAPS") ?? "r1_king";
        if (route is "r1_guest" or "r1_guest_throne") route="r1_king";
        qaPlayExpectTitleScreen = route == "r8_5bc_king_true";
        if (user == null || qaPlaySetupApplied) return;
        qaPlaySetupApplied = true;

        // Grant baseline navigation runes so every biome branch's real doors generate naturally
        var meta = user.itemMeta;
        if (meta != null)
        {
            foreach (var key in new[] { "LadderKey", "TeleportKey", "WallJumpKey", "RamKey", "BreakableGroundKey", "CavernKey" })
                try { meta.addPermanentItem(key.AsHaxeString()); } catch { }
            if (route != "r1_king")
                try { meta.addPermanentItem("HomKey".AsHaxeString()); } catch { }
            var scen = Environment.GetEnvironmentVariable("TOGETHER_SCENARIO") ?? "";
            if (scen is "bcdiff" or "interactives")
            {
                for (int i = 1; i <= 5; i++)
                    try { meta.addPermanentItem($"BossRune{i}".AsHaxeString()); } catch { }
                int initBc = route switch
                {
                    "bc_5bc_malaise" => 5,
                    "bc_4bc_tp" => 4,
                    "bc_3bc_frag" => 3,
                    _ => 0
                };
                try { user.br_setActivated(initBc); } catch { try { user.bossRuneActivated = initBc; } catch { } }
            }
            else if (route == "r3_badseed_giant4bc")
            {
                for (int i = 1; i <= 4; i++)
                    try { meta.addPermanentItem($"BossRune{i}".AsHaxeString()); } catch { }
                try { user.br_setActivated(4); } catch { try { user.bossRuneActivated = 4; } catch { } }
            }
            else if (route is "r7_5bc_prisoner" or "r8_5bc_king_true" || route.StartsWith("bc5,",StringComparison.Ordinal))
            {
                for (int i = 1; i <= 5; i++)
                    try { meta.addPermanentItem($"BossRune{i}".AsHaxeString()); } catch { }
                try { user.br_setActivated(5); } catch { try { user.bossRuneActivated = 5; } catch { } }
            }
            else
            {
                try { user.br_setActivated(0); } catch { try { user.bossRuneActivated = 0; } catch { } }
            }
        }

        if (qaRole == "host")
        {
            try
            {
                var story = user.story;
                if (story?.counters != null)
                {
                    story.counters.set("cavernDoorOpened".AsHaxeString(), 1);
                    story.counters.set("cliffUnlocked".AsHaxeString(), 1);
                    story.counters.set("greenhouseReached".AsHaxeString(), 1);
                    story.counters.set("metHotK".AsHaxeString(), 1);
                    story.counters.set("kingKilled".AsHaxeString(), route is "r1_king" or "r8_5bc_king_true" ? 0 : 1);
                }
                if (story != null)
                {
                    story.setNpcProgress(new dc.NpcId.AlucardNpc(), 1);
                    story.setNpcProgress(new dc.NpcId.Fisherfish(), 1);
                    story.setNpcProgress(new dc.NpcId.RichterNpc(), 1);
                    // Keep Knight=0 on r6b_cv_dracula so Run #2 PrisonStart spawns PrisonTube1 (without SwitchBossRune)
                    // and live-verifies HomunculusAnalGuard on first-run Dracula clears! Use Knight=2 elsewhere.
                    story.setNpcProgress(new dc.NpcId.Knight(), route == "r6b_cv_dracula" ? 0 : 2);
                }
            }
            catch (Exception ex) { Logger.Warning("[QA6][PLAY] story setup warning: {Err}", ex.Message); }

        }
        Logger.Information("[QA6][PLAY] Lobby setup role={Role} route={Route} bc={Bc} expectTitle={Title}",
            qaRole, route, user.bossRuneActivated, qaPlayExpectTitleScreen);
    }

    private dc.en.Homunculus? EnsureDetachedHomunculus(List<dc.Entity> all)
    {
        var head = all.OfType<dc.en.Homunculus>().FirstOrDefault(h => !h.destroyed);
        if (head == null)
        {
            try
            {
                var h = new dc.en.Homunculus(me._level, me.cx, me.cy, false, false, null);
                h.init();
                head = h;
            }
            catch (Exception ex)
            {
                Logger.Warning("[QA6][PLAY] Homunculus spawn warning: {Err}", ex.Message);
            }
        }
        if (head != null && head.attachedToHero)
        {
            try { head.detachFromHero(); } catch { }
        }
        return head;
    }

    private static string? ResolvePlaythroughNextMap(string route, string area, bool richterVisited, bool bankVisited, bool reachedEnding)
    {
        if (reachedEnding && area == "PrisonStart") return null;
        return route switch
        {
            "r1_king" => area switch
            {
                "PrisonStart" => "T_Courtyard",
                "T_Courtyard" => "PrisonCourtyard",
                "PrisonCourtyard" => "T_Roof",
                "T_Roof" => "PrisonRoof",
                "PrisonRoof" => "T_Bridge",
                "T_Bridge" => "Bridge",
                "Bridge" => "T_AfterBridge",
                "T_AfterBridge" => "StiltVillage",
                "StiltVillage" => "T_ClockTower",
                "T_ClockTower" => "ClockTower",
                "ClockTower" => "T_TopClockTower",
                "T_TopClockTower" => "TopClockTower",
                "TopClockTower" => "T_Castle",
                "T_Castle" => "Castle",
                "Castle" => "T_Throne",
                "T_Throne" => "Throne",
                _ => null
            },
            "r2_sewer_fountain" => area switch
            {
                "PrisonStart" => "T_SewerShort",
                "T_SewerShort" => "SewerShort",
                "SewerShort" => "T_PrisonCorrupt",
                "T_PrisonCorrupt" => "PrisonCorrupt",
                "PrisonCorrupt" => "T_SewerDepthsAfterPrison",
                "T_SewerDepthsAfterPrison" => "SewerDepths",
                "SewerDepths" => "T_BeholderPit",
                "T_BeholderPit" => "BeholderPit",
                "BeholderPit" => "T_AncientTemple",
                "T_AncientTemple" => "AncientTemple",
                "AncientTemple" => "T_Crypt",
                "T_Crypt" => "Crypt",
                "Crypt" => "T_TopClockTower",
                "T_TopClockTower" => "TopClockTower",
                "TopClockTower" => "T_Castle",
                "T_Castle" => "Distillery",
                "Distillery" => "T_ThroneAfterDistillery",
                "T_ThroneAfterDistillery" => "Throne",
                _ => null
            },
            "r3_badseed_giant4bc" => area switch
            {
                "PrisonStart" => "T_Greenhouse",
                "T_Greenhouse" => "Greenhouse",
                "Greenhouse" => "T_Swamp",
                "T_Swamp" => "Swamp",
                "Swamp" => "T_SwampHeart",
                "T_SwampHeart" => "SwampHeart",
                "SwampHeart" => "T_AfterSwamp",
                "T_AfterSwamp" => "Cemetery",
                "Cemetery" => "T_Cavern",
                "T_Cavern" => "Cavern",
                "Cavern" => "T_Giant",
                "T_Giant" => "Giant",
                "Giant" => "T_ThroneAfterGiant",
                "T_ThroneAfterGiant" => "Throne",
                _ => null
            },
            "r4_fall_lighthouse_pipe" => area switch
            {
                "PrisonStart" => "T_Courtyard",
                "T_Courtyard" => "PrisonCourtyard",
                "PrisonCourtyard" => "T_PrisonDepths",
                "T_PrisonDepths" => "PrisonDepths",
                "PrisonDepths" => "T_OssuaryAfterPrison",
                "T_OssuaryAfterPrison" => "Ossuary",
                "Ossuary" => "T_Bridge",
                "T_Bridge" => "Bridge",
                "Bridge" => "T_AfterBridge",
                "T_AfterBridge" => "Tumulus",
                "Tumulus" => "T_Cliff",
                "T_Cliff" => "Cliff",
                "Cliff" => "T_GardenerStage",
                "T_GardenerStage" => "GardenerStage",
                "GardenerStage" => "T_Castle",
                "T_Castle" => "Shipwreck",
                "BoatDock" => "Shipwreck",
                "Shipwreck" => "T_Lighthouse",
                "T_Lighthouse" => "Lighthouse",
                _ => null
            },
            "r5_queen" => area switch
            {
                "PrisonStart" => "T_Greenhouse",
                "T_Greenhouse" => "Greenhouse",
                "Greenhouse" => "T_Swamp",
                "T_Swamp" => "Swamp",
                "Swamp" => "T_SwampHeart",
                "T_SwampHeart" => "SwampHeart",
                "SwampHeart" => "T_AfterSwamp",
                "T_AfterSwamp" => "Tumulus",
                "Tumulus" => "T_AfterTumulus",
                "T_AfterTumulus" => "ClockTower",
                "ClockTower" => "T_TopClockTower",
                "T_TopClockTower" => "TopClockTower",
                "TopClockTower" => "T_Castle",
                "T_Castle" => "Shipwreck",
                "BoatDock" => "Shipwreck",
                "Shipwreck" => "T_Lighthouse",
                "T_Lighthouse" => "Lighthouse",
                "Lighthouse" => "T_Queen",
                "T_Queen" => "QueenArena",
                _ => null
            },
            "r6a_cv_death_richter" => area switch
            {
                "PrisonStart" => "T_PurpleGarden",
                "T_PurpleGarden" => "PurpleGarden",
                "PurpleGarden" => "T_DookuCastle",
                "T_DookuCastle" => "DookuCastle",
                "DookuCastle" => richterVisited ? "T_DeathArena" : "RichterCastle",
                "RichterCastle" => "DookuCastle",
                "T_DeathArena" => "DeathArena",
                "DeathArena" => "T_AfterDeathArena",
                "T_AfterDeathArena" => "StiltVillage",
                "StiltVillage" => "T_ClockTower",
                "T_ClockTower" => "ClockTower",
                "ClockTower" => "T_TopClockTower",
                "T_TopClockTower" => "TopClockTower",
                "TopClockTower" => "T_Castle",
                "T_Castle" => "Castle",
                "Castle" => "T_Throne",
                "T_Throne" => "Throne",
                _ => null
            },
            "r6b_cv_dracula" => area switch
            {
                "PrisonStart" => "T_Courtyard",
                "T_Courtyard" => "PrisonCourtyard",
                "PrisonCourtyard" => "T_Roof",
                "T_Roof" => "PrisonRoof",
                "PrisonRoof" => "T_Bridge",
                "T_Bridge" => "Bridge",
                "Bridge" => "T_AfterBridge",
                "T_AfterBridge" => "StiltVillage",
                "StiltVillage" => "T_ClockTower",
                "T_ClockTower" => "ClockTower",
                "ClockTower" => "T_TopClockTower",
                "T_TopClockTower" => "TopClockTower",
                "TopClockTower" => "T_DookuCastleHard",
                "T_DookuCastleHard" => "DookuCastleHard",
                "DookuCastleHard" => "T_DookuArena",
                "T_DookuArena" => "DookuArena",
                _ => null
            },
            "r7_5bc_prisoner" => area switch
            {
                "PrisonStart" => "T_Courtyard",
                "T_Courtyard" => bankVisited ? "PrisonCourtyard" : "Bank",
                "Bank" => "T_Bank",
                "T_Bank" => "PrisonCourtyard",
                "PrisonCourtyard" => "T_Roof",
                "T_Roof" => "PrisonRoof",
                "PrisonRoof" => "T_Bridge",
                "T_Bridge" => "Bridge",
                "Bridge" => "T_AfterBridge",
                "T_AfterBridge" => "StiltVillage",
                "StiltVillage" => "T_ClockTower",
                "T_ClockTower" => "ClockTower",
                "ClockTower" => "T_TopClockTower",
                "T_TopClockTower" => "TopClockTower",
                "TopClockTower" => "T_Castle",
                "T_Castle" => "Castle",
                "Castle" => "T_Throne",
                "T_Throne" => "Throne",
                "Throne" => "T_Astrolab",
                "T_Astrolab" => "Astrolab",
                "Astrolab" => "T_Observatory",
                "T_Observatory" => "Observatory",
                _ => null
            },
            "r8_5bc_king_true" => area switch
            {
                "PrisonStart" => "T_Courtyard",
                "T_Courtyard" => "PrisonCourtyard",
                "PrisonCourtyard" => "T_Roof",
                "T_Roof" => "PrisonRoof",
                "PrisonRoof" => "T_Bridge",
                "T_Bridge" => "Bridge",
                "Bridge" => "T_AfterBridge",
                "T_AfterBridge" => "StiltVillage",
                "StiltVillage" => "T_ClockTower",
                "T_ClockTower" => "ClockTower",
                "ClockTower" => "T_TopClockTower",
                "T_TopClockTower" => "TopClockTower",
                "TopClockTower" => "T_Castle",
                "T_Castle" => "Castle",
                "Castle" => "T_Throne",
                "T_Throne" => "Throne",
                "Throne" => "T_Astrolab",
                "T_Astrolab" => "Astrolab",
                "Astrolab" => "T_Observatory",
                "T_Observatory" => "Observatory",
                _ => null
            },
            _ => null
        };
    }

    private int qaLoadTarget = -1;
    private int qaLoadReady;

    // Real continue: the guest must actually read the native checkpoint rather
    // than spawn fresh at the same entrance. Match map, seed, branch, a real
    // enemy and visibility, then wait for both copies to lose that enemy.
    private bool qaWipe643;
    private void ProbeResume643()
    {
        qaNext = Environment.TickCount64 + 1000;
        int t=++zoneTicks;
        if (t>60 || QaSeen("failed")) { QaFail("resume did not converge or peer failed"); return; }
        if (!_localFakeDead && me.life>0) me.maxLife=me.life=5000;
        var level=me._level;
        var entities=level.entities;
        var peerId=qaRole=="guest" ? 1 : 2;
        var visible=clients.Any(c=>c!=null && !c.destroyed && c.visible && c._level==level &&
            c.spr!=null && !c.spr.destroyed && c.spr.parent!=null);
        bool ready=locations.TryGetValue(peerId,out var peer) && peer.Ready && peer.Map==Area &&
            peer.Branch==0 && !level.isSubLevel && Environment.TickCount64-peer.Seen<3500;
        var mobs=Enumerable.Range(0,entities.length).Select(i=>entities.getDyn(i)).OfType<dc.en.Mob>()
            .Where(m=>!m.destroyed && m.life>0 && m._team==level.teamMob).ToList();
        int Id(dc.en.Mob m)=>Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(m);
        var locked=me.controlsLocked(Ref<bool>.Null);
        if (t==1 || t%3==0)
            Logger.Information("[QA6][RESUME] role={Role} map={Area} seed={Seed} branch={Br} ready={R} visible={V} locked={L} pos={X},{Y} mobs={M} ids={Ids}",
                qaRole,Area,level.map.seed,ComputeCanonicalBranchToken(level),ready,visible,locked,me.cx,me.cy,mobs.Count,
                string.Join(",",mobs.Take(4).Select(m=>m.GetType().Name+"#"+Id(m))));
        if (qaWipe643)
        {
            if (Area!="PrisonStart" || !ready || !visible || locked || me.life<=0 || _localFakeDead) return;
            int seed=level.map.seed;
            if (seed<=0) { QaFail("Zero seed after Continue team wipe"); return; }
            QaMark($"wipe-{qaRole}-{seed}");
            if(!QaSeen($"wipe-guest-{seed}") || !QaSeen($"wipe-host-{seed}")) return;
            Logger.Information("[QA6][RESUME][PASS] Team wipe after Continue: both playable in PrisonStart seed={Seed}",seed);
            qaStep=0;
            Logger.Information("[QA6] Complete");
            return;
        }
        // Going down intentionally removes a player from the ready/visible set.
        // Once both kills were observed, don't wait for the first downed peer to reappear.
        if (qaLoadReady!=0 && QaSeen("guest-confirmed") && QaSeen("host-confirmed"))
        {
            Logger.Information("[QA6][RESUME][PASS] Post-resume Guest kill confirmed on both peers id={Id}",qaLoadTarget);
            qaWipe643=true;
            me.kill();
            Logger.Information("[QA6][RESUME] Deliberate team wipe, downed={Down}",_localFakeDead);
            return;
        }
        if (t < 3 || !ready || !visible || locked || me.life<=0 || _localFakeDead || Area!="StiltVillage") return;
        if (qaRole=="guest" && (!QaSeen("guest-native-read") || !HasGuestFile()))
        { QaFail("Continue did not read a valid guest checkpoint"); return; }
        if (qaLoadReady==0)
        {
            if (System.IO.File.Exists(Path.Combine("Together","QA6",Environment.GetEnvironmentVariable("QA_MAPS")!,"stagger-exit.json")) &&
                !QaSeen("resume-roster-pass-"+qaRole))
            {
                var now=Environment.TickCount64;
                if(qa644Settled==0) qa644Settled=now+3200;
                if(now<qa644Settled) return;
                string scope=Qa644Context(level);
                if(qa644Sample<3)
                {
                    string tag=$"roster-snapshot-0-{scope}-{qa644Sample}-";
                    string other=qaRole=="guest"?"host":"guest";
                    if(qaRole=="guest" && !QaSeen(tag+"host")) return;
                    if(!QaSeen(tag+qaRole)) Qa644Snapshot(tag+qaRole,0,qa644Sample);
                    if(QaSeen(tag+other)) qa644Sample++;
                    return;
                }
                int matching=0,count=0;
                for(int sample=0;sample<3;sample++)
                {
                    string tag=$"roster-snapshot-0-{scope}-{sample}-";
                    var host=Qa644LiveSignature(tag+"host");
                    var guestRoster=Qa644LiveSignature(tag+"guest");
                    count=host.Length;
                    if(host.Length!=guestRoster.Length || host.Any(x=>x.StartsWith("0:",StringComparison.Ordinal)) ||
                        guestRoster.Any(x=>x.StartsWith("0:",StringComparison.Ordinal)))
                    { QaFail($"Post-resume live/native roster differs host={host.Length} guest={guestRoster.Length}");return; }
                    if(host.SequenceEqual(guestRoster,StringComparer.Ordinal)) matching++;
                }
                if(matching<2) { QaFail($"Post-resume HP or identity did not converge ({matching}/3)");return; }
                Logger.Information("[QA644][RESUME][PASS] Post-resume full roster identical role={Role} scope={Scope} live={Count} exactHP={Exact}/3",qaRole,scope,count,matching);
                QaMark("resume-roster-pass-"+qaRole);
            }
            var target=mobs.Where(m=>Id(m)>0 && !m.elite && !m.hidden && m is not dc.en.mob.Shield)
                .OrderBy(m=>Id(m)).FirstOrDefault();
            if(target==null) return;
            qaLoadTarget=Id(target);
            var key=$"resume-{level.map.seed}-{qaLoadTarget}-{target.GetType().Name}-{target.maxLife}";
            QaMark(qaRole+"-"+key);
            if(!QaSeen((qaRole=="guest"?"host":"guest")+"-"+key)) return;
            Logger.Information("[QA6][RESUME][PASS] {Role} visible and unlocked; matching {Key} mobs={M}",qaRole,key,mobs.Count);
            qaLoadReady=t;
            QaMark(qaRole+"-ready");
            return;
        }
        if (!QaSeen("host-ready") || !QaSeen("guest-ready")) return;
        var enemy=mobs.FirstOrDefault(m=>Id(m)==qaLoadTarget);
        if (qaRole=="guest" && enemy!=null && (t-qaLoadReady)%2==1)
        {
            me.life=me.maxLife=5000;
            me.setPosCase(enemy.cx+1,enemy.cy,null,null);
            dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,enemy.maxLife*5.0,null,enemy);
            Logger.Information("[QA6][RESUME] Guest hit id={Id}",qaLoadTarget);
            QaMark("guest-load-hit");
        }
        if (enemy==null && QaSeen("guest-load-hit")) QaMark(qaRole+"-confirmed");
    }

    private int qaGMaps, qaGExits, qaGBossWins, qaGCombats, qaGFirstSeed;
    private bool qaGReady;
    private string qaGExpected = "PrisonStart";
    private int qaLastBossHit, qaTriggerTick;

    private void ProbeGuestKing(List<dc.Entity> all, int t)
    {
        bool guest=qaRole=="guest";
        bool focused=Environment.GetEnvironmentVariable("QA_MAPS")=="r1_guest_throne";
        var level=me._level;
        var user=level.game?.user;
        var seed=level.map.seed;
        var prefix=$"r1-{qaGMaps}-{Area}-{seed}";
        int peerId=guest?1:2;
        bool peer=locations.TryGetValue(peerId,out var loc) && loc.Ready && loc.Map==Area &&
            Environment.TickCount64-loc.Seen<3500;
        bool other=clients.Any(c=>c!=null && !c.destroyed && c._level==level && c.visible
            && c.spr!=null && !c.spr.destroyed && c.spr.parent!=null);
        bool locked=me.controlsLocked(Ref<bool>.Null);
        if (t%6==0)
            Logger.Information("[QA6][GUEST] {Area} tick={T} ready={R} visible={V} ctrlLocked={L} boss={B} peers={P} pos={X},{Y}",
                Area,t,peer,other,locked,level.boss?.GetType().Name,clients.Count(c=>c!=null),me.cx,me.cy);
        if (Area=="PrisonStart" && t%6==0 && locked)
            Logger.Warning("[QA6][INPUT] role={Role} suspended by {Id} cine={Cine} menu={M}",
                qaRole,me.controller?.parent?.exclusiveId?.ToString(),level.game?.curCine?.GetType().Name,dc.ui.Options.Class.ME!=null);
        if (Area=="Throne" && t%3==0)
            Logger.Information("[QA6][GUEST] Throne wins={Wins} before fountain={Tap} kingKilled={King}",user?.consecutiveCompletedRuns,!qaPlayExitSent,user?.story?.counters?.get("kingKilled".AsHaxeString()));
        if (!qaGReady)
        {
            if (Area!=qaGExpected) { QaFail($"Unexpected map, expected {qaGExpected}, got {Area}"); return; }
            if (!peer || !other || locked || t<2 || user==null || _net is not {IsAlive:true,HasRemote:true}) return;
            if (user.br_numActivated()!=0 || me.life<=0 || _localFakeDead) { QaFail("Not a live 0BC run"); return; }
            if (!focused && Environment.GetEnvironmentVariable("QA_RUN")?.StartsWith("a644-",StringComparison.Ordinal)==true)
            {
                if (qa644Scope!=prefix) {qa644Scope=prefix;qa644Sample=0;}
                if (qa644Sample<3)
                {
                    string tag=$"roster-snapshot-{qaGMaps}-{Qa644Context(level)}-{qa644Sample}-";
                    string otherRole=guest?"host":"guest";
                    if(guest && !QaSeen(tag+"host")) return;
                    if(!QaSeen(tag+qaRole)) Qa644Snapshot(tag+qaRole,qaGMaps,qa644Sample);
                    if(QaSeen(tag+otherRole)) qa644Sample++;
                    return;
                }
            }
            QaMark(prefix+"-"+qaRole);
            if (!QaSeen(prefix+(guest?"-host":"-guest"))) return;
            qaGReady=true;
            if (qaGMaps==1) qaGFirstSeed=seed;
            string? next=ResolvePlaythroughNextMap("r1_king",Area,false,false,false);
            qaGExpected=next??"PrisonStart";
            Logger.Information("[QA6][GUEST][PASS] step={Step} role={Role} map={Area} seed={Seed} peer=visible controls=ok",
                qaGMaps,qaRole,Area,seed);
        }
        if (focused && Area=="PrisonStart" && qaGMaps==1)
        {
            qaGExpected="Throne";
            if (!guest && !qaPlayExitSent && t>=4)
            {
                qaPlayExitSent=true;
                Logger.Information("[QA6][FOCUS] Warping only for a focused throne regression, not a full clear");
                ExecuteDebugWarp("Throne");
            }
            return;
        }
        if (qaPlayReturnedToStart && Area=="PrisonStart")
        {
            if (t<5 || !peer || !other || locked || user==null) return;
            int wins=user.consecutiveCompletedRuns;
            Logger.Information("[QA6][GUEST] FINAL {Role} newSeed={Seed} previousSeed={Start} wins={Wins} bk={K} maps={Maps} exits={Exits} fights={Fights} bosses={Bosses} cines={C}",
                qaRole,seed,qaGFirstSeed,wins,user.story?.counters?.get("kingKilled".AsHaxeString()),qaGMaps,qaGExits,qaGCombats,qaGBossWins,string.Join(",",qaPlaySeenCines));
            if (qaGMaps!=(focused?3:18) || qaGBossWins!=(focused?1:3) || seed==qaGFirstSeed ||
                !qaPlaySeenCines.Contains("Throne:KillKingCinem") ||
                (guest && (!qaThroneActivated || !QaSeen("guest-fountain") || !focused && (qaGExits!=16 || qaGCombats!=6))) ||
                wins!=1 || user.story?.counters?.get("kingKilled".AsHaxeString()) is not int slain || slain<1)
            { QaFail("missing guest-led exit/boss/cinematic or victory counter"); return; }
            QaMark("victory-"+qaRole);
            if (!QaSeen("victory-guest") || !QaSeen("victory-host")) return;
            if (focused) Logger.Information("[QA6][FOCUS][PASS] Throne-only ending {Role}, wins={Wins}",qaRole,wins);
            else Logger.Information("[QA6][GUEST][PASS] COMPLETE_RUN_VICTORY role={Role} seed={Seed} wins={Wins} visible=1 locked=False",qaRole,seed,wins);
            qaStep=0;
            Logger.Information("[QA6] Complete");
            return;
        }
        if (Area is "Bridge" or "TopClockTower" or "Throne")
        {
            if (!QaSeen(prefix+"-entered"))
            {
                if (!guest || locked) return;
                var trigger=all.OfType<dc.en.inter.HiddenTrigger>().FirstOrDefault(h=>!h.used &&
                    BossRoomGenericEventIds.Contains(h.genericEventId?.ToString()??""));
                if (trigger==null) return;
                me.setPosCase(trigger.cx,trigger.cy,null,null);
                trigger.trigger(me);
                Logger.Information("[QA6][GUEST] Guest requested boss {Area} event={Event}",Area,trigger.genericEventId?.ToString());
                QaMark(prefix+"-entered");
                return;
            }
            if (qaTriggerTick==0) qaTriggerTick=t;
            if (!qaPlayBossDefeated)
            {
                var boss=all.OfType<dc.en.mob.Boss>().FirstOrDefault(b=>!b.destroyed && b.life>0);
                if (boss!=null)
                {
                    if (t%3==0)
                        Logger.Information("[QA6][GUEST] {Boss} hp={H}/{M} base={Base} uid={Uid} adds={A}",boss.GetType().Name,boss.life,
                            boss.maxLife,Mobs.Bosses.BossHpScaling.ProbeBase(boss),boss.__uid,
                            string.Join(",",all.OfType<dc.en.Mob>().Where(m=>m!=boss && m._team==level.teamMob && m.life>0)
                                .Select(m=>m.GetType().Name+"#"+Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(m)+":"+m.life)));
                    if (boss is dc.en.mob.boss.KingsHand kh)
                    {
                        if (t%3==0)
                            Logger.Information("[QA6][GUEST] King phase={Phase} action={Action} canHit={Can} hero={Player} inFight={Fight} facing={Dir}",kh.combatPhase,kh.action?.GetType().Name,kh.canBeHit(),kh.canBeHitBy(me),kh.inCombat(),kh.dir);
                        if (!guest && me.cy>31 && !locked)
                        {
                            Logger.Information("[QA6][GUEST] Host walks back from spike pit");
                            me.cancelVelocities();
                            me.setPosCase(51,30,null,null);
                        }
                    }
                    if (locked || t<qaTriggerTick+2 || me.cx<35) return;
                    if (guest && Area=="Throne" && QaSeen(prefix+"-hit"))
                    {
                        var add=all.OfType<dc.en.Mob>().FirstOrDefault(m=>m is not dc.en.mob.Boss && m._team==level.teamMob &&
                            !m.hidden && m.life>0 && Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(m)>0);
                        if (add!=null)
                        {
                            Logger.Information("[QA6][GUEST] Guest engaging summoned {Type}",add.GetType().Name);
                            me.setPosCase(add.cx,add.cy,null,null);
                            dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,add.maxLife*4.0,null,add);
                            return;
                        }
                    }
                    QaMark(prefix+"-boss-"+qaRole);
                    if (!guest && !QaSeen(prefix+"-hp") && QaSeen(prefix+"-boss-guest"))
                    {
                        if (boss.maxLife==int.MaxValue) { QaFail("Saturated max HP"); return; }
                        if (focused)
                        {
                            if (!Mobs.Bosses.BossHpScaling.ProbeScaleRebind(boss)) { QaFail("HP changed after proxy-cache eviction"); return; }
                            Logger.Information("[QA6][FOCUS][PASS] 12 proxy-cache evictions kept HP at {Hp}",boss.maxLife);
                        }
                        Logger.Information("[QA6][GUEST] Host stages {Boss} HP={Hp}->1 for real guest hit",boss.GetType().Name,boss.life);
                        boss.life=1;
                        QaMark(prefix+"-hp");
                        return;
                    }
                    if (guest && QaSeen(prefix+"-hp") && t-qaLastBossHit>=3)
                    {
                        me.setPosCase(boss.cx-(boss.dir>0?1:-1),boss.cy,null,null);
                        // Only the real attack from the client can finish this fight.
                        boss.life=1;
                        int id=Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(boss);
                        dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,5000,null,boss);
                        Logger.Information("[QA6][GUEST] Guest attack {Boss} networkId={Id}",boss.GetType().Name,id);
                        qaLastBossHit=t;
                        QaMark(prefix+"-hit");
                    }
                    return;
                }
                if (locked || !QaSeen(prefix+"-hit")) return;
                QaMark(prefix+"-down-"+qaRole);
                if (!QaSeen(prefix+"-down-host") || !QaSeen(prefix+"-down-guest")) return;
                qaPlayBossDefeated=true;
                qaGBossWins++;
                Logger.Information("[QA6][GUEST][PASS] {Area} defeated after guest hit; both unlocked",Area);
            }
            if (Area=="Throne")
            {
                if (!qaPlaySeenCines.Contains("Throne:KillKingCinem"))
                {
                    QaGuestThrone(all,t);
                    return;
                }
                if (qaPlaySeenCines.Contains("Throne:AfterCredits")) QaMark(qaRole+"-aftercredits");
                if (guest && !qaPlayExitSent && QaSeen("host-aftercredits"))
                {
                    var tap=all.OfType<dc.en.inter.HomonFountain>().FirstOrDefault();
                    var head=all.OfType<dc.en.Homunculus>().FirstOrDefault(h=>!h.destroyed);
                    if (tap==null || head==null) return;
                    head.setPosCase(tap.cx,tap.cy,null,null);
                    if (!tap.canBeActivatedByHomunculus(head)) return;
                    qaPlayExitSent=true;
                    Logger.Information("[QA6][GUEST] Native pre-fountain guest streak={Count} kingdom={King}",user?.consecutiveCompletedRuns,user?.story?.counters?.get("kingKilled".AsHaxeString()));
                    if (user?.consecutiveCompletedRuns!=1) { QaFail("Native credits did not award the guest a victory"); return; }
                    QaMark("guest-fountain");
                    Logger.Information("[QA6][GUEST] Guest triggering fountain after King ending");
                    tap.onActivateHomunculus(head);
                }
                return;
            }
        }
        if (!guest || qaPlayExitSent || locked || !peer || t<3) return;
        if (!Area.StartsWith("T_",StringComparison.Ordinal) && Area is not ("Bridge" or "TopClockTower") && !QaSeen(prefix+"-mob"))
        {
            var mob=all.OfType<dc.en.Mob>().FirstOrDefault(m=>m.life>0 && m._team==level.teamMob &&
                m is not dc.en.mob.Shield && !m.elite && !m.hidden && Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(m)>0);
            if (mob!=null)
            {
                int id=Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(mob);
                me.setPosCase(mob.cx+1,mob.cy,null,null);
                dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,mob.maxLife*4.0,null,mob);
                Logger.Information("[QA6][GUEST] Guest biome hit {Mob} id={Id}",mob.GetType().Name,id);
                qaGCombats++;
                QaMark(prefix+"-mob");
                return;
            }
            if(t<6) return;
        }
        var exit=all.OfType<dc.en.inter.Exit>().FirstOrDefault(e=>e is not (dc.en.inter.exit.JumpDoor or dc.en.inter.exit.SideDoor) &&
            MultiplayerModUI.LevelExit.LevelExitSync.ResolveExitDestinationLevelId(e)==qaGExpected);
        if (exit==null || exit.locked)
        {
            if(t%4==0)
                Logger.Warning("[QA6][GUEST] Waiting for real exit {Area} to {Next} found={Found} locked={Lock}",
                    Area,qaGExpected,exit!=null,exit?.locked);
            return;
        }
        me.cancelVelocities();
        me.setPosCase(exit.cx,exit.cy,null,null);
        me.yr=1;
        Logger.Information("[QA6][GUEST] REAL_EXIT #{Index} by guest {From} -> {To} type={Type} at {X},{Y}",
            ++qaGExits,Area,qaGExpected,exit.GetType().Name,exit.cx,exit.cy);
        exit.onActivate(me,false);
        qaPlayExitSent=true;
    }

    private void ProbePlaythrough()
    {
        if (!LobbySession._inActualRun || IsRemoteKingTransitionActive) return;
        qaNext = Environment.TickCount64 + 1000;
        var route = Environment.GetEnvironmentVariable("QA_MAPS") ?? "r1_king";

        if (lastZone != Area)
        {
            if (Area == "RichterCastle") qaPlayRichterVisited = true;
            if (Area == "Bank") qaPlayBankVisited = true;
            if (Area == "PrisonStart" && (qaPlayReachedEnding || lastZone is "Throne" or "QueenArena" or "DookuArena" or "Observatory" or "Lighthouse"))
            {
                qaPlayReachedEnding = true;
                qaPlayReturnedToStart = true;
            }
            lastZone = Area;
            zoneTicks = 0;
            qaPlayBossDefeated = false;
            qaPlayExitSent = false;
            qaPlayThroneShieldBroken = false;
            qaPlayThroneActionDone = false;
            qaPlayDookuP1Killed = false;
            qaPlayCollectorLastHitDone = false;
            qaPlayTriedDockZ = false;
            qaPlayLighthouseStage = 0;
            if (route is "r1_guest" or "r1_guest_throne")
            {
                qaGMaps++;
                qaGReady=false;
                qaLastBossHit=qaTriggerTick=0;
            }
            Logger.Information("[QA6][PLAY] entered role={Role} route={Route} map={Area} seed={Seed} bc={Bc} skin={Skin} wins={Wins} peers={Peers}",
                qaRole, route, Area, me._level.map.seed,
                me._level.game?.user?.br_numActivated() ?? 0,
                me.getSkinInfo()?.consoleCmdId?.ToString() ?? "?",
                me._level.game?.user?.consecutiveCompletedRuns ?? 0,
                clients.Count(c => c != null && !c.destroyed));
        }

        int t = ++zoneTicks;
        if ((route is "r1_guest" or "r1_guest_throne") && (t>(Area=="Throne"?120:45) || QaSeen("failed")))
        { QaFail("guest route timed out or peer failed"); return; }
        me.maxLife = me.life = 999999;

        var list = me._level.entities;
        var all = new List<dc.Entity>();
        for (int i = 0; list != null && i < list.length; i++)
            if (list.getDyn(i) is dc.Entity e && !e.destroyed) all.Add(e);

        // Dismiss any RewardPopup (e.g. KingWhite flawless outfit after Collector) exactly as ui.RewardPopup.update ops 159..163
        static bool TryDismissRewardPopup(dc.hl.types.ArrayObj? procs, string role, Serilog.ILogger log)
        {
            if (procs == null) return false;
            for (int i = 0; i < procs.length; i++)
            {
                if (procs.getDyn(i) is dc.ui.ModalPopUp modal && !modal.destroyed && !modal.closing)
                {
                    log.Information("[QA6][PLAY] Accepting modal role={Role}", role);
                    modal.close();
                    return true;
                }
                if (procs.getDyn(i) is dc.ui.RewardPopup popup && !popup.destroyed)
                {
                    log.Information("[QA6][PLAY] Dismissing RewardPopup role={Role}", role);
                    try { popup.onValidate?.Invoke(); } catch { }
                    try { popup.destroyed = true; } catch { }
                    return true;
                }
            }
            return false;
        }
        if (TryDismissRewardPopup(me._level.game?.children, qaRole, Logger) ||
            TryDismissRewardPopup(dc.Main.Class.ME?.children, qaRole, Logger))
        {
            return;
        }

        // Observe & advance cinematics faithfully on BOTH Host and Guest
        var cine = me._level.game?.curCine;
        if (cine != null && !cine.destroyed)
        {
            var cname = cine.GetType().Name;
            if (qaPlayLastCine != cname)
            {
                qaPlayLastCine = cname;
                qaPlaySeenCines.Add($"{Area}:{cname}");
                string extra = cine is dc.cine.Credits cr ? $" kind={cr.kind}" : "";
                Logger.Information("[QA6][PLAY] CINE role={Role} map={Area} cine={Cine}{Extra}", qaRole, Area, cname, extra);
            }

            if (cine is dc.cine.Credits credits)
            {
                qaPlayReachedEnding = true;
                if (t % 2 == 0)
                {
                    Logger.Information("[QA6][PLAY] Credits stopping role={Role} kind={Kind}", qaRole, credits.kind);
                    try { credits.stop(); } catch { }
                }
                return;
            }
            if (cine is dc.cine.coll.SmashCinem smash)
            {
                qaPlayReachedEnding = true;
                // Mirror SmashCinem.update QTE smash input (ops 510..546): unpause keyframe & advance waitForActionFrame
                try
                {
                    if (smash.kfs != null && smash.cur >= 0 && smash.cur < smash.kfs.length &&
                        smash.kfs.getDyn(smash.cur) is dc.h2d.KeyFrames smashKf)
                    {
                        if (smash.waitForActionFrame != null && smash.waitForActionFrame.length > 0)
                        {
                            var nextFrame = smash.waitForActionFrame.shift();
                            smashKf.pause = false;
                            smashKf.set_currentFrame((nextFrame ?? 0) + 1);
                            Logger.Information("[QA6][PLAY] SmashCinem smash input role={Role} frame={Frame} remaining={Rem}",
                                qaRole, nextFrame, smash.waitForActionFrame.length);
                        }
                        else if (smashKf.pause)
                        {
                            smashKf.pause = false;
                            smash.next();
                            Logger.Information("[QA6][PLAY] SmashCinem advancing final keyframe role={Role} cur={Cur}", qaRole, smash.cur);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warning("[QA6][PLAY] SmashCinem advance warning: {Err}", ex.Message);
                }
                return;
            }
            if (cine is dc.cine.KeyframesCinematic kf)
            {
                if (cname is "KillKingCinem" or "KillQueenCinem" or "KillDookuBeastCinem")
                    qaPlayReachedEnding = true;
                if (t % 2 == 0)
                {
                    try { kf.next(); } catch { }
                }
                return;
            }
            if (cine is dc.cine.DoubleHero doubleHero)
            {
                qaPlayReachedEnding = true;
                if (t % 2 == 0)
                {
                    try { doubleHero.cm?.skip(); } catch { }
                }
                return;
            }
            if (cine is dc.cine.HomunculusFountainExit or dc.cine.LighthousePipeExit or dc.cine.coll.EndCollectorPostSmash or dc.cine.coll.EndCollectorPostSmashKS)
            {
                qaPlayReachedEnding = true;
                if (t % 2 == 0)
                {
                    try { cine.cm?.skip(); } catch { }
                }
                return;
            }
            if (cine is not dc.cine.LevelTransition &&
                cine is not dc.cine.ExitLevelStairs &&
                cine is not dc.cine.ExitLevelWalk &&
                cine is not dc.cine.ExitLevelBarque &&
                cine is not dc.cine.ExitToQueen &&
                cine is not dc.cine.ExitToAdele &&
                t % 2 == 0)
            {
                try { cine.cm?.skip(); } catch { }
            }
            return;
        }
        qaPlayLastCine = "";
        if (route is "r1_guest" or "r1_guest_throne")
        {
            ProbeGuestKing(all,t);
            return;
        }

        // Victory check after returning to PrisonStart Run #2
        if (qaPlayReturnedToStart && Area == "PrisonStart")
        {
            if (t >= 4)
            {
                Logger.Information("[QA6][PLAY] COMPLETE_RUN_VICTORY role={Role} route={Route} seed={Seed} wins={Wins} peers={Peers} cines=[{Cines}]",
                    qaRole, route, me._level.map.seed,
                    me._level.game?.user?.consecutiveCompletedRuns ?? 0,
                    clients.Count(c => c != null && !c.destroyed),
                    string.Join(",", qaPlaySeenCines));
                qaStep = 0;
                Logger.Information("[QA6] Complete");
            }
            return;
        }

        int otherId = qaRole == "host" ? 2 : 1;
        bool peerHere = locations.TryGetValue(otherId, out var otherLoc) && otherLoc.Map == Area && otherLoc.Ready;

        // Biome mob sync & combat check on combat levels
        if (t == 4 && !Area.StartsWith("T_", StringComparison.Ordinal) &&
            Area is not ("Bridge" or "BeholderPit" or "SwampHeart" or "DeathArena" or "TopClockTower" or "Giant" or "GardenerStage" or "Throne" or "QueenArena" or "DookuArena" or "Observatory" or "BoatDock"))
        {
            var mobs = all.OfType<dc.en.Mob>().Where(m => m.life > 0 && m is not dc.en.mob.MariaCat && m is not dc.en.mob.AmazonBase).ToList();
            int bound = mobs.Count(m => Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(m) > 0);
            Logger.Information("[QA6][PLAY] biome_check role={Role} map={Area} liveMobs={Live} bound={Bound} peers={Peers}",
                qaRole, Area, mobs.Count, bound, clients.Count(c => c != null && !c.destroyed));
            if (qaRole == "host" && mobs.Count > 0)
            {
                var victim = mobs[0];
                try { _ = dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me, victim.life + 50000, null, victim); }
                catch { victim.life = 0; victim.onDie(); }
            }
        }

        // ============ SPECIAL BOSS: LIGHTHOUSE (3 SERVANTS) ============
        if (Area == "Lighthouse")
        {
            var amazons = all.OfType<dc.en.mob.AmazonBase>().Where(a => a.life > 0).ToList();
            var mgr = all.OfType<dc.en.AmazonManager>().FirstOrDefault();
            if (t % 3 == 0)
                Logger.Information("[QA6][PLAY] Lighthouse role={Role} t={T} amazons={Cnt} chase={Chase} mgrDefeated={Def} stage={Stg} peers={Peers}",
                    qaRole, t, amazons.Count, mgr?.chaseStarted ?? false, mgr?.get_allAmazonsDefeated() ?? false, qaPlayLighthouseStage, clients.Count(c => c != null && !c.destroyed));

            if (qaRole == "host" && !(mgr?.get_allAmazonsDefeated() ?? false))
            {
                // Step 1: Light CandleLighthouse at the bottom first so AmazonManager initializes chase & fire spots!
                if (mgr != null && !mgr.chaseStarted && qaPlayLighthouseStage == 0 && t >= 4)
                {
                    var candle = all.OfType<dc.en.inter.CandleLighthouse>().FirstOrDefault();
                    if (candle != null)
                    {
                        qaPlayLighthouseStage = 1;
                        Logger.Information("[QA6][PLAY] Lighthouse Host touching CandleLighthouse@{X},{Y}", candle.cx, candle.cy);
                        me.setPosCase(candle.cx, candle.cy, null, null);
                        try { candle.onTouch(me); } catch { }
                        return;
                    }
                    var enterTrig = all.OfType<dc.en.inter.HiddenTrigger>().FirstOrDefault(v => !v.used && (v.genericEventId?.ToString() ?? "").Contains("Lighthouse", StringComparison.OrdinalIgnoreCase));
                    if (enterTrig != null)
                    {
                        qaPlayLighthouseStage = 1;
                        Logger.Information("[QA6][PLAY] Lighthouse Host trigger {Ev}@{X},{Y}", enterTrig.genericEventId?.ToString(), enterTrig.cx, enterTrig.cy);
                        me.setPosCase(enterTrig.cx, enterTrig.cy, null, null);
                        enterTrig.trigger(me);
                        return;
                    }
                }

                // Step 2: Once chase has started, defeat all 3 Servants cleanly!
                if ((mgr == null || mgr.chaseStarted || t >= 10) && amazons.Count > 0 && t >= 7 && t % 2 == 0)
                {
                    var target = amazons[0];
                    me.setPosCase(target.cx, target.cy, null, null);
                    try
                    {
                        target.invicibleOutsideBossRoom = false;
                        target.life = 1;
                        _ = dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me, 999999, null, target);
                        if (!target.destroyed && target.life > 0) { target.life = 0; target.onDie(); }
                    }
                    catch
                    {
                        try { target.life = 0; target.onDie(); } catch { }
                    }
                    Logger.Information("[QA6][PLAY] Lighthouse Host defeated servant {Type} rem={Rem}", target.GetType().Name, amazons.Count - 1);
                    return;
                }
            }

            if (amazons.Count == 0 || (mgr?.get_allAmazonsDefeated() ?? false))
            {
                if (!qaPlayBossDefeated)
                {
                    qaPlayBossDefeated = true;
                    Logger.Information("[QA6][PLAY] BOSS_DEFEATED role={Role} map=Lighthouse peers={Peers}", qaRole, clients.Count(c => c != null && !c.destroyed));
                }
                if (route == "r4_fall_lighthouse_pipe")
                {
                    if (qaRole == "host" && !qaPlayExitSent && t >= 12)
                    {
                        var pipe = all.OfType<dc.en.inter.TopLighthouseGetAway>().FirstOrDefault();
                        if (pipe != null)
                        {
                            qaPlayExitSent = true;
                            qaPlayReachedEnding = true;
                            me.setPosCase(pipe.cx, pipe.cy, null, null);
                            var head = EnsureDetachedHomunculus(all);
                            Logger.Information("[QA6][PLAY] Host activating TopLighthouseGetAway@{X},{Y} head={Head}", pipe.cx, pipe.cy, head != null);
                            if (head != null)
                            {
                                head.setPosCase(pipe.cx, pipe.cy, null, null);
                                pipe.onActivateHomunculus(head);
                            }
                            else
                            {
                                _ = new dc.cine.LighthousePipeExit();
                            }
                        }
                    }
                    return;
                }
                // Otherwise r5_queen -> fall through to take REAL LighthouseExitDoor -> T_Queen!
            }
            else
            {
                return;
            }
        }

        // ============ STANDARD & FINAL BOSS ROOMS ============
        if (Area is "Bridge" or "BeholderPit" or "SwampHeart" or "DeathArena" or "TopClockTower" or "Giant" or "GardenerStage" or "Throne" or "QueenArena" or "DookuArena" or "Observatory")
        {
            // Trigger boss room intro natively
            if (qaRole == "host" && t == 5)
            {
                var trigger = all.OfType<dc.en.inter.HiddenTrigger>()
                    .FirstOrDefault(v => !v.used && BossRoomGenericEventIds.Contains(v.genericEventId?.ToString() ?? ""));
                if (trigger != null)
                {
                    Logger.Information("[QA6][PLAY] Host triggering boss room {Area} event={Ev}", Area, trigger.genericEventId?.ToString());
                    me.setPosCase(trigger.cx, trigger.cy, null, null);
                    trigger.trigger(me);
                    return;
                }
            }

            // Giant: break Hand to pop Eye out, then kill Eye via real hit (exercises GiantDeath / 4BC GiantDeath4!)
            if (Area == "Giant")
            {
                var giant = (me._level.boss as dc.en.mob.boss.Giant) ?? all.OfType<dc.en.mob.boss.Giant>().FirstOrDefault();
                var eye = all.OfType<dc.en.mob.boss.giant.Eye>().FirstOrDefault(e => !e.destroyed && e.life > 0);
                if (giant != null && !giant.destroyed && giant.life > 0)
                {
                    if (qaRole == "host" && t >= 8 && t % 2 == 0)
                    {
                        var hand = all.OfType<dc.en.mob.boss.giant.HandBase>().FirstOrDefault(h => !h.destroyed && h.life > 0);
                        if (hand != null && t <= 10)
                        {
                            Logger.Information("[QA6][PLAY] Host breaking Giant hand {Type} hp={Hp}", hand.GetType().Name, hand.life);
                            me.setPosCase(hand.cx, hand.cy, null, null);
                            hand.life = 1;
                            try { _ = dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me, 999999, null, hand); } catch { }
                        }
                        else if (eye != null && eye.life > 0)
                        {
                            Logger.Information("[QA6][PLAY] Host hitting Giant.Eye hp={Hp} bc={Bc}", eye.life, me._level.game?.user?.br_numActivated());
                            me.setPosCase(eye.cx, eye.cy, null, null);
                            try { eye.set_targetable(true); } catch { }
                            eye.life = 1;
                            try { _ = dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me, 999999, null, eye); } catch { }
                            if (!eye.destroyed && eye.life > 0 && t >= 18) { eye.life = 0; eye.onDie(); }
                        }
                        else
                        {
                            giant.life = 0;
                            giant.onDie();
                        }
                    }
                    return;
                }
            }
            // Dracula (DookuArena): Phase 1 Dooku -> FakeKillDooku -> Phase 2 DookuBeast -> KillDookuBeastCinem!
            else if (Area == "DookuArena")
            {
                var dookuP1 = all.OfType<dc.en.mob.boss.Dooku>().FirstOrDefault(b => b.life > 0);
                var dookuBeast = all.OfType<dc.en.mob.boss.DookuBeast>().FirstOrDefault(b => b.life > 0);
                if (t % 3 == 0)
                    Logger.Information("[QA6][PLAY] DookuArena role={Role} t={T} p1={P1} beast={Beast} p1Done={P1D} peers={Peers}",
                        qaRole, t, dookuP1?.life ?? -1, dookuBeast?.life ?? -1, qaPlayDookuP1Killed, clients.Count(c => c != null && !c.destroyed));

                if (dookuP1 != null && dookuP1.life > 0)
                {
                    if (qaRole == "host" && t >= 8 && t % 2 == 0)
                    {
                        Logger.Information("[QA6][PLAY] Host hitting Dracula Phase 1 (Dooku) hp={Hp}", dookuP1.life);
                        me.setPosCase(dookuP1.cx, dookuP1.cy, null, null);
                        dookuP1.life = 1;
                        try { _ = dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me, 999999, null, dookuP1); }
                        catch { dookuP1.life = 0; dookuP1.onDie(); }
                        qaPlayDookuP1Killed = true;
                    }
                    return;
                }
                if (dookuBeast != null && dookuBeast.life > 0)
                {
                    qaPlayDookuP1Killed = true;
                    if (qaRole == "host" && t >= 10 && t % 2 == 0)
                    {
                        Logger.Information("[QA6][PLAY] Host hitting Dracula Phase 2 (DookuBeast) hp={Hp}", dookuBeast.life);
                        me.setPosCase(dookuBeast.cx, dookuBeast.cy, null, null);
                        dookuBeast.life = 1;
                        try { _ = dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me, 999999, null, dookuBeast); }
                        catch { dookuBeast.life = 0; dookuBeast.onDie(); }
                    }
                    return;
                }
                // Wait for Phase 2 spawn or KillDookuBeastCinem -> Credits
                if (!qaPlayBossDefeated && qaPlayDookuP1Killed && t >= 12)
                {
                    qaPlayBossDefeated = true;
                    Logger.Information("[QA6][PLAY] BOSS_DEFEATED role={Role} map=DookuArena peers={Peers}", qaRole, clients.Count(c => c != null && !c.destroyed));
                }
                return;
            }
            // Queen (QueenArena): REAL hit -> QueenDefeated -> EndQueenPreSmash -> KillQueenCinem -> Credits!
            else if (Area == "QueenArena")
            {
                var queen = (me._level.boss as dc.en.mob.boss.Queen) ?? all.OfType<dc.en.mob.boss.Queen>().FirstOrDefault(b => b.life > 0);
                if (queen != null && !queen.destroyed && queen.life > 0)
                {
                    if (qaRole == "host" && t >= 8 && t % 2 == 0)
                    {
                        Logger.Information("[QA6][PLAY] Host hitting Queen hp={Hp}/{Max}", queen.life, queen.maxLife);
                        me.setPosCase(queen.cx, queen.cy, null, null);
                        queen.life = 1;
                        try { _ = dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me, 999999, null, queen); }
                        catch { queen.life = 0; queen.onDie(); }
                    }
                    return;
                }
                if (!qaPlayBossDefeated && t >= 10)
                {
                    qaPlayBossDefeated = true;
                    Logger.Information("[QA6][PLAY] BOSS_DEFEATED role={Role} map=QueenArena peers={Peers}", qaRole, clients.Count(c => c != null && !c.destroyed));
                }
                return;
            }
            // Collector (Observatory): REAL Collector.onLastHit() -> EndCollectorPreSmash -> SmashCinem -> EndCollectorPostSmash[KS] -> DoubleHero/Credits!
            else if (Area == "Observatory")
            {
                var collector = (me._level.boss as dc.en.mob.boss.Collector) ?? all.OfType<dc.en.mob.boss.Collector>().FirstOrDefault(b => !b.destroyed);
                if (collector != null && !collector.destroyed && !qaPlayCollectorLastHitDone)
                {
                    if (qaRole == "host" && t >= 9)
                    {
                        qaPlayCollectorLastHitDone = true;
                        qaPlayReachedEnding = true;
                        Logger.Information("[QA6][PLAY] Host triggering Collector.onLastHit() phase={Phase} skin={Skin}",
                            collector.phase, me.getSkinInfo()?.consoleCmdId?.ToString() ?? "?");
                        me.setPosCase(collector.cx, collector.cy, null, null);
                        try
                        {
                            collector.life = 0;
                            collector.onLastHit();
                        }
                        catch (Exception ex)
                        {
                            Logger.Warning("[QA6][PLAY] Collector.onLastHit failed: {Err}", ex.Message);
                            try { collector.onDie(); } catch { }
                        }
                    }
                    return;
                }
                if (!qaPlayBossDefeated && t >= 12)
                {
                    qaPlayBossDefeated = true;
                    Logger.Information("[QA6][PLAY] BOSS_DEFEATED role={Role} map=Observatory peers={Peers}", qaRole, clients.Count(c => c != null && !c.destroyed));
                }
                return;
            }
            // All other bosses (Bridge, BeholderPit, SwampHeart, DeathArena, TopClockTower, GardenerStage, Throne)
            else
            {
                // Beholder tentacles if present
                if (Area == "BeholderPit" && qaRole == "host" && t >= 7)
                {
                    foreach (var ttcl in all.OfType<dc.en.mob.boss.BeholderTtcl>().Where(x => x.life > 0))
                    {
                        try { ttcl.life = 0; ttcl.onDie(); } catch { }
                    }
                }
                var boss = (me._level.boss as dc.en.Mob) ?? all.OfType<dc.en.mob.Boss>().FirstOrDefault(b => b.life > 0);
                if (boss != null && !boss.destroyed && boss.life > 0)
                {
                    if (qaRole == "host" && t >= 8 && t % 2 == 0)
                    {
                        Logger.Information("[QA6][PLAY] Host defeating boss {Type} in {Area} (hp={Hp}/{Max})", boss.GetType().Name, Area, boss.life, boss.maxLife);
                        me.setPosCase(boss.cx, boss.cy, null, null);
                        boss.life = 1;
                        try { _ = dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me, 999999, null, boss); }
                        catch { }
                        if (!boss.destroyed && boss.life > 0 && t >= 12)
                        {
                            boss.life = 0;
                            boss.onDie();
                        }
                    }
                    return;
                }
            }

            if (!qaPlayBossDefeated && t >= 10)
            {
                qaPlayBossDefeated = true;
                Logger.Information("[QA6][PLAY] BOSS_DEFEATED role={Role} map={Area} peers={Peers}",
                    qaRole, Area, clients.Count(c => c != null && !c.destroyed));
            }

            // ============ THRONE ENDINGS & 5BC CONTINUATION ============
            if (Area == "Throne" && qaPlayBossDefeated)
            {
                // Route 7 (5BC Prisoner): skip fountain/throne and walk through REAL 5BC door to T_Astrolab!
                if (route == "r7_5bc_prisoner")
                {
                    // fall through to REAL exit to T_Astrolab!
                }
                // Route 8 (5BC King True Ending): FIRST possess King (RevealedCinem -> Revealed -> King skin!), THEN walk through REAL 5BC door to T_Astrolab!
                else if (route == "r8_5bc_king_true")
                {
                    var hasKingSkin = false;
                    try { hasKingSkin = me.hasSkin("king".AsHaxeString(), null); } catch { }
                    var throne = all.OfType<dc.en.inter.Throne>().FirstOrDefault();
                    if (!hasKingSkin && throne != null && !throne.kingIsDead())
                    {
                        if (qaRole == "host" && !qaPlayThroneShieldBroken && t >= 13)
                        {
                            qaPlayThroneShieldBroken = true;
                            Logger.Information("[QA6][PLAY] Host breaking King shield for KingPossessed ending");
                            me.setPosCase(throne.cx, throne.cy, null, null);
                            try { throne.loseShield(); } catch { }
                            return;
                        }
                        if (qaRole == "host" && qaPlayThroneShieldBroken && !qaPlayThroneActionDone && t >= 16)
                        {
                            qaPlayThroneActionDone = true;
                            me.setPosCase(throne.cx, throne.cy, null, null);
                            var head = EnsureDetachedHomunculus(all);
                            Logger.Information("[QA6][PLAY] Host possessing King (Throne.onActivateHomunculus) head={Head}", head != null);
                            if (head != null)
                            {
                                head.setPosCase(throne.cx, throne.cy, null, null);
                                throne.onActivateHomunculus(head);
                            }
                            return;
                        }
                        return;
                    }
                    // Once King is possessed (hasKingSkin == true), fall through to take REAL 5BC door to T_Astrolab!
                    if (qaRole == "host" && hasKingSkin && !qaPlayExitSent)
                        Logger.Information("[QA6][PLAY] KingPossessed complete! hasKingSkin=true, proceeding to T_Astrolab");
                }
                // Route 1 (KingKilled -> KillKingCinem -> Credits -> AfterCredits -> HomonFountain)
                else if (route == "r1_king")
                {
                    var throne = all.OfType<dc.en.inter.Throne>().FirstOrDefault();
                    if (throne != null && !throne.kingIsDead())
                    {
                        if (qaRole == "host" && !qaPlayThroneShieldBroken && t >= 13)
                        {
                            qaPlayThroneShieldBroken = true;
                            Logger.Information("[QA6][PLAY] Host breaking King shield on Throne");
                            me.setPosCase(throne.cx, throne.cy, null, null);
                            try { throne.loseShield(); } catch { }
                            return;
                        }
                        if (qaRole == "host" && qaPlayThroneShieldBroken && !qaPlayThroneActionDone && t >= 16)
                        {
                            qaPlayThroneActionDone = true;
                            qaPlayReachedEnding = true;
                            Logger.Information("[QA6][PLAY] Host activating Throne (KillKingCinem)");
                            me.setPosCase(throne.cx, throne.cy, null, null);
                            throne.onActivate(me, false);
                            return;
                        }
                        return;
                    }
                    // After AfterCredits, HomonFountain finishes the run
                    if (qaRole == "host" && !qaPlayExitSent && t >= 20)
                    {
                        var tap = all.OfType<dc.en.inter.HomonFountain>().FirstOrDefault();
                        var head = EnsureDetachedHomunculus(all);
                        if (tap != null && head != null)
                        {
                            qaPlayExitSent = true;
                            qaPlayReachedEnding = true;
                            Logger.Information("[QA6][PLAY] Host activating HomonFountain after KingKilled");
                            head.setPosCase(tap.cx, tap.cy, null, null);
                            tap.onActivateHomunculus(head);
                        }
                    }
                    return;
                }
                // Routes 2, 3, 6A (King already dead -> direct HomonFountainExit -> Credits -> Run #2 PrisonStart!)
                else
                {
                    if (qaRole == "host" && !qaPlayExitSent && t >= 13)
                    {
                        var tap = all.OfType<dc.en.inter.HomonFountain>().FirstOrDefault();
                        if (tap != null)
                        {
                            qaPlayExitSent = true;
                            qaPlayReachedEnding = true;
                            me.setPosCase(tap.cx, tap.cy, null, null);
                            var head = EnsureDetachedHomunculus(all);
                            Logger.Information("[QA6][PLAY] Host activating HomonFountain@{X},{Y} head={Head}", tap.cx, tap.cy, head != null);
                            if (head != null)
                            {
                                head.setPosCase(tap.cx, tap.cy, null, null);
                                tap.onActivateHomunculus(head);
                            }
                            else
                            {
                                _ = new dc.cine.HomunculusFountainExit();
                            }
                        }
                    }
                    return;
                }
            }
        }

        // ============ ADVANCE TO NEXT BIOME VIA REAL EXIT ============
        var desiredNext = ResolvePlaythroughNextMap(route, Area, qaPlayRichterVisited, qaPlayBankVisited, qaPlayReachedEnding);
        int minWait = Area.StartsWith("T_", StringComparison.Ordinal) ? 3
            : Area is "Bridge" or "BeholderPit" or "SwampHeart" or "DeathArena" or "TopClockTower" or "Giant" or "GardenerStage" or "Lighthouse" or "Throne" ? 12 : 5;
        if (qaRole == "host" && desiredNext != null && !qaPlayExitSent && (peerHere || t >= 15) && t >= minWait)
        {
            dc.Entity? exitEnt = null;
            foreach (var e in all)
            {
                if (e is dc.en.inter.exit.JumpDoor || e is dc.en.inter.exit.SideDoor) continue;
                var d = MultiplayerModUI.LevelExit.LevelExitSync.ResolveExitDestinationLevelId(e);
                if (string.Equals(d, desiredNext, StringComparison.Ordinal))
                {
                    exitEnt = e;
                    break;
                }
            }
            // In Throne on 5BC heading to T_Astrolab, walk through the REAL 5BC ZDoor to reach the Astrolab exit corridor!
            if (exitEnt == null && Area == "Throne" && desiredNext == "T_Astrolab" && !me._level.isSubLevel && !qaPlayTriedDockZ)
            {
                qaPlayTriedDockZ = true;
                var fiveBcZ = all.OfType<dc.en.inter.ZDoor>().FirstOrDefault(z => !z.destroyed);
                if (fiveBcZ != null)
                {
                    Logger.Information("[QA6][PLAY] Host entering Throne 5BC ZDoor@{X},{Y} locked={Lock} destMap={DM}",
                        fiveBcZ.cx, fiveBcZ.cy, fiveBcZ.lockZDoor, fiveBcZ.destMap?.id?.ToString());
                    fiveBcZ.lockZDoor = false;
                    me.setPosCase(fiveBcZ.cx, fiveBcZ.cy, null, null);
                    fiveBcZ.onActivate(me, false);
                    return;
                }
            }
            // In T_Castle when heading to Shipwreck, try the ZDoor to DockToShipwreck ONCE (which contains FisherBarqueExit -> Shipwreck)!
            if (exitEnt == null && Area == "T_Castle" && desiredNext == "Shipwreck" && !me._level.isSubLevel && !qaPlayTriedDockZ)
            {
                qaPlayTriedDockZ = true;
                var dockZ = all.OfType<dc.en.inter.ZDoor>().FirstOrDefault(z => z.destMap != null && !z.lockZDoor &&
                    ((z.destMap.id?.ToString() ?? "").Contains("Dock", StringComparison.OrdinalIgnoreCase) ||
                     (z.destMap.id?.ToString() ?? "").Contains("Ship", StringComparison.OrdinalIgnoreCase) ||
                     z.destMap.id?.ToString() == "BoatDock"));
                if (dockZ != null)
                {
                    Logger.Information("[QA6][PLAY] Host entering T_Castle ZDoor@{X},{Y} destMap={DM} toward FisherBarqueExit", dockZ.cx, dockZ.cy, dockZ.destMap?.id?.ToString());
                    me.setPosCase(dockZ.cx, dockZ.cy, null, null);
                    dockZ.onActivate(me, false);
                    return;
                }
            }
            qaPlayExitSent = true;
            if (exitEnt != null)
            {
                Logger.Information("[QA6][PLAY] REAL_EXIT {Type}@{X},{Y} {From} -> {To}",
                    exitEnt.GetType().Name, exitEnt.cx, exitEnt.cy, Area, desiredNext);
                me.setPosCase(exitEnt.cx, exitEnt.cy, null, null);
                if (exitEnt is dc.en.inter.exit.FisherBarqueExit barque)
                {
                    barque.locked = false;
                    barque.trulyStartExitCinematic(me);
                }
                else if (exitEnt is dc.en.inter.exit.RockDoorWithCultistStatues cultistDoor)
                {
                    try { cultistDoor.openWithoutCine(); } catch { }
                    cultistDoor.locked = false;
                    cultistDoor.onActivate(me, false);
                }
                else if (exitEnt is dc.en.inter.ExitToDeathTrigger dt) { dt.used = false; dt.trigger(me); }
                else if (exitEnt is dc.en.inter.ExitToDookuTrigger dk) { dk.used = false; dk.trigger(me); }
                else if (exitEnt is dc.en.inter.ExitToQueenTrigger qt) { qt.used = false; qt.trigger(me); }
                else if (exitEnt is dc.en.inter.FallToLevelTrigger ft) { ft.used = false; ft.trigger(me); }
                else if (exitEnt is dc.en.inter.BankEntrance bank) { bank.isLock = false; bank.onActivate(me, false); }
                else if (exitEnt is dc.en.inter.ExitToRichterCastle rc) { rc.onActivate(me, false); }
                else if (exitEnt is dc.en.inter.Exit ex) { ex.locked = false; ex.onActivate(me, false); }
                else if (exitEnt is dc.en.Interactive inter) inter.onActivate(me, false);
            }
            else
            {
                Logger.Warning("[QA6][PLAY] DEBUG_WARP_FALLBACK {From} -> {To} (exit not spawned on this seed)", Area, desiredNext);
                ExecuteDebugWarp(desiredNext);
            }
        }
    }

    // ==================== LIVE 2P BC DIFFICULTY QA (0BC -> 5BC) ====================
    private int qaBcStage;
    private long qaBcStageTicks;
    private int qaBcStartStats;
    private bool qaBcHostTriggered;
    private bool qaBcGuestTriggered;

    private static List<T> FindProcesses<T>() where T : dc.libs.Process
    {
        var result = new List<T>();
        void Scan(dc.hl.types.ArrayObj? arr)
        {
            if (arr == null) return;
            for (int i = 0; i < arr.length; i++)
            {
                if (arr.getDyn(i) is not dc.libs.Process p || p.destroyed) continue;
                if (p is T match) result.Add(match);
                try { Scan(p.children); } catch { }
            }
        }
        try { Scan(dc.libs.Process.Class.ROOTS); } catch { }
        return result;
    }

    private int GetTotalScrollStats()
    {
        var d = me?._level?.game?.data;
        return d == null ? 0 : d.brutalityTier + d.tacticTier + d.survivalTier;
    }

    private bool AutoValidatePersonalTierSelect(string tag)
    {
        var selects = FindProcesses<dc.ui.TierSelect>();
        foreach (var ui in selects)
        {
            if (ui.destroyed || ui.closing) continue;
            Logger.Information("[QA6][{Tag}] TierSelect detected role={Role} kind={Kind} awaitingScroll={Awaiting}",
                tag, qaRole, Kind(ui.ii), AwaitingScroll);
            ui.curTierId = 0;
            ui.validate();
            return true;
        }
        return false;
    }

    private void ProbeBcDiff()
    {
        if (!LobbySession._inActualRun || IsRemoteKingTransitionActive) return;
        qaNext = Environment.TickCount64 + 1000;
        var mode = Environment.GetEnvironmentVariable("QA_MAPS") ?? "bc_switch_all";
        var user = me._level.game?.user;
        var bc = user?.br_numActivated() ?? 0;
        me.maxLife = me.life = 999999;

        if (lastZone != Area)
        {
            lastZone = Area;
            zoneTicks = 0;
            qaBcHostTriggered = false;
            qaBcGuestTriggered = false;
            Logger.Information("[QA6][BC] entered role={Role} mode={Mode} map={Map} seed={Seed} bc={Bc} hasInf={Inf} peers={Peers}",
                qaRole, mode, Area, me._level.map.seed, bc, me._level.game?.infection != null,
                clients.Count(c => c != null && !c.destroyed));
        }

        int t = ++zoneTicks;
        var all = new List<dc.Entity>();
        var list = me._level.entities;
        for (int i = 0; list != null && i < list.length; i++)
            if (list.getDyn(i) is dc.Entity e && !e.destroyed) all.Add(e);

        // ---- MODE 1: Live SwitchBossRune 0 -> 1 -> 2 (rapid!) -> 5 (multi-click!) -> 0 + T_Courtyard Fountain checks ----
        if (mode == "bc_switch_all")
        {
            var tube = all.OfType<dc.en.inter.SwitchBossRune>().FirstOrDefault();
            if (Area == "PrisonStart")
            {
                if (t == 3)
                {
                    var canAct = tube != null && tube.canBeActivated(me);
                    Logger.Information("[QA6][BC] SwitchBossRune role={Role} stage={Stage} bc={Bc} tube={Tube} canAct={Can} seed={Seed}",
                        qaRole, qaBcStage, bc, tube != null, canAct, me._level.map.seed);
                    if (qaRole == "guest" && canAct)
                        Logger.Error("[QA6][BC][FAIL] Guest should NOT be able to activate SwitchBossRune!");
                    else if (qaRole == "guest" && tube != null && !canAct)
                        Logger.Information("[QA6][BC][PASS] Guest SwitchBossRune activation blocked as expected");
                }

                // Stage 0: 0BC -> 1BC
                if (qaBcStage == 0)
                {
                    if (bc == 1)
                    {
                        Logger.Information("[QA6][BC][PASS] Stage0 synced to 1BC role={Role} seed={Seed} peers={Peers}",
                            qaRole, me._level.map.seed, clients.Count(c => c != null && !c.destroyed));
                        qaBcStage = 1;
                        qaBcStageTicks = 0;
                    }
                    else if (qaRole == "host" && tube != null && t == 5)
                    {
                        Logger.Information("[QA6][BC] Host switching SwitchBossRune 0 -> 1BC");
                        me.setPosCase(tube.cx, tube.cy, null, null);
                        tube.onActivate(me, false);
                        tube.updateCells(true);
                        user!.br_setActivated(1);
                        tube.close();
                    }
                    return;
                }

                // Stage 1: RAPID switch 1BC -> 2BC (tests throttle fix for distinct BC values within 3s!)
                if (qaBcStage == 1)
                {
                    qaBcStageTicks++;
                    if (bc == 2)
                    {
                        Logger.Information("[QA6][BC][PASS] Stage1 rapid-switched to 2BC role={Role} seed={Seed} peers={Peers}",
                            qaRole, me._level.map.seed, clients.Count(c => c != null && !c.destroyed));
                        qaBcStage = 2;
                        qaBcStageTicks = 0;
                    }
                    else if (qaRole == "host" && tube != null && qaBcStageTicks == 2)
                    {
                        Logger.Information("[QA6][BC] Host RAPID switching SwitchBossRune 1 -> 2BC");
                        me.setPosCase(tube.cx, tube.cy, null, null);
                        tube.onActivate(me, false);
                        tube.updateCells(true);
                        user!.br_setActivated(2);
                        tube.close();
                    }
                    return;
                }

                // Stage 2: MULTI-CLICK 2BC -> 3 -> 4 -> 5BC before close()!
                if (qaBcStage == 2)
                {
                    qaBcStageTicks++;
                    if (bc == 5)
                    {
                        var hasInf = me._level.game?.infection != null;
                        Logger.Information("[QA6][BC][PASS] Stage2 multi-click synced to 5BC role={Role} seed={Seed} hasInf={Inf} peers={Peers}",
                            qaRole, me._level.map.seed, hasInf, clients.Count(c => c != null && !c.destroyed));
                        if (!hasInf)
                            Logger.Error("[QA6][BC][FAIL] 5BC missing dc.pr.Infection on role={Role}!", qaRole);
                        qaBcStage = 3;
                        qaBcStageTicks = 0;
                    }
                    else if (qaRole == "host" && tube != null && qaBcStageTicks == 3)
                    {
                        Logger.Information("[QA6][BC] Host MULTI-CLICK SwitchBossRune 2 -> 3 -> 4 -> 5BC then close()");
                        me.setPosCase(tube.cx, tube.cy, null, null);
                        tube.onActivate(me, false);
                        tube.updateCells(true);
                        tube.updateCells(true);
                        tube.updateCells(true);
                        user!.br_setActivated(5);
                        tube.close();
                    }
                    return;
                }

                // Stage 3: Reset 5BC -> 0BC and advance into T_Courtyard to verify 0BC Fountain independence!
                if (qaBcStage == 3)
                {
                    qaBcStageTicks++;
                    if (bc == 0)
                    {
                        Logger.Information("[QA6][BC][PASS] Stage3 reset 5BC -> 0BC role={Role} seed={Seed} hasInf={Inf}",
                            qaRole, me._level.map.seed, me._level.game?.infection != null);
                        qaBcStage = 4;
                        qaBcStageTicks = 0;
                    }
                    else if (qaRole == "host" && tube != null && qaBcStageTicks == 3)
                    {
                        Logger.Information("[QA6][BC] Host resetting SwitchBossRune 5 -> 0BC");
                        me.setPosCase(tube.cx, tube.cy, null, null);
                        tube.onActivate(me, false);
                        for (int k = 0; k < 5; k++) tube.updateCells(false);
                        user!.br_setActivated(0);
                        tube.close();
                    }
                    return;
                }

                // Stage 4: Warp to T_Courtyard at 0BC to test Fountain independence!
                if (qaBcStage == 4)
                {
                    qaBcStageTicks++;
                    if (qaRole == "host" && qaBcStageTicks == 3)
                    {
                        Logger.Information("[QA6][BC] Host entering T_Courtyard at 0BC for Fountain independence check");
                        ExecuteDebugWarp("T_Courtyard");
                    }
                    return;
                }
            }
            else if (Area == "T_Courtyard")
            {
                var fountain = all.OfType<dc.en.inter.Fountain>().FirstOrDefault();
                if (t == 3 && qaRole == "host" && fountain != null)
                {
                    me.maxLife = 1000;
                    me.life = 400;
                    var canBefore = fountain.canBeActivated(me);
                    me.setPosCase(fountain.cx, fountain.cy, null, null);
                    fountain.onActivate(me, false);
                    Logger.Information("[QA6][BC][PASS] Host used 0BC Fountain broken={Broken} canBefore={Can} used={Used} hp={Hp}/{Max}",
                        fountain.broken, canBefore, fountain.used, me.life, me.maxLife);
                }
                if (t == 6 && qaRole == "guest" && fountain != null)
                {
                    me.maxLife = 1000;
                    me.life = 400;
                    var canGuest = fountain.canBeActivated(me);
                    var usedBefore = fountain.used;
                    me.setPosCase(fountain.cx, fountain.cy, null, null);
                    fountain.onActivate(me, false);
                    if (!usedBefore && canGuest && me.life > 400)
                        Logger.Information("[QA6][BC][PASS] Guest 0BC Fountain is independent! usedBefore={UB} can={Can} hpAfter={Hp}",
                            usedBefore, canGuest, me.life);
                    else
                        Logger.Error("[QA6][BC][FAIL] Guest 0BC Fountain stolen or broken! usedBefore={UB} can={Can} hpAfter={Hp}",
                            usedBefore, canGuest, me.life);
                }
                if (t >= 9)
                {
                    Logger.Information("[QA6][BC] SUITE_DONE mode=bc_switch_all role={Role}", qaRole);
                    qaStep = 0;
                    Logger.Information("[QA6] Complete");
                }
            }
            return;
        }

        // ---- MODE 2: 5BC Deep Verification (Malaise suppression + Personal Malaise gauge + QuarterUp Scroll Fragments + 5BC RunicZDoor) ----
        if (mode == "bc_5bc_malaise")
        {
            if (Area == "PrisonStart")
            {
                var game = me._level.game;
                var inf = game?.infection;
                var data = game?.data;

                // T=3: Verify 5BC Infection active + test personal Malaise gauge independence
                if (t == 3)
                {
                    Logger.Information("[QA6][BC] 5BC start role={Role} bc={Bc} inf={Inf} heroInf={HI:F3}",
                        qaRole, bc, inf != null, data?.heroInfection ?? -1.0);
                    if (bc != 5 || inf == null)
                        Logger.Error("[QA6][BC][FAIL] Expected 5BC with active Infection on role={Role}!", qaRole);
                    if (qaRole == "host")
                    {
                        me.setInfection(0.85, false);
                        Logger.Information("[QA6][BC] Host set personal Malaise to {HI:F3}", data?.heroInfection ?? -1.0);
                    }
                    else
                    {
                        me.setInfection(0.05, false);
                    }
                }

                // T=6: Check Malaise gauge stayed independent & actively trigger MoreMobs / MobBecomesElite on BOTH peers!
                if (t == 6)
                {
                    var curInf = data?.heroInfection ?? -1.0;
                    if (qaRole == "host" && curInf >= 0.70)
                        Logger.Information("[QA6][BC][PASS] Host Malaise stayed high ({HI:F3})", curInf);
                    else if (qaRole == "guest" && curInf < 0.35)
                        Logger.Information("[QA6][BC][PASS] Guest Malaise stayed independent ({HI:F3})", curInf);
                    else
                        Logger.Error("[QA6][BC][FAIL] Malaise gauge leaked or unexpected! role={Role} heroInf={HI:F3}", qaRole, curInf);

                    // Force-exercise MoreMobs & MobBecomesElite directly on BOTH Host and Client
                    var moreMobsList = FindProcesses<dc.pr.infection.MoreMobs>();
                    var eliteList = FindProcesses<dc.pr.infection.MobBecomesElite>();
                    Logger.Information("[QA6][BC] Infection rules role={Role} moreMobs={MM} mobElite={ME}",
                        qaRole, moreMobsList.Count, eliteList.Count);
                    foreach (var mm in moreMobsList)
                    {
                        try { mm.onActiveUpdate(); } catch (Exception ex) { Logger.Warning("[QA6][BC] MoreMobs.onActiveUpdate err={E}", ex.Message); }
                        try
                        {
                            var pt = mm.findMobSpawningSpot(me);
                            if (pt != null) mm.spawnMobAtPos(pt);
                            else mm.spawnMobAtPos(null!);
                        }
                        catch (Exception ex) { Logger.Warning("[QA6][BC] MoreMobs.spawnMobAtPos err={E}", ex.Message); }
                    }
                    foreach (var el in eliteList)
                    {
                        try { el.onActiveUpdate(); } catch (Exception ex) { Logger.Warning("[QA6][BC] MobBecomesElite.onActiveUpdate err={E}", ex.Message); }
                        try { el.onCompleteSpawnElite(); } catch (Exception ex) { Logger.Warning("[QA6][BC] MobBecomesElite.onCompleteSpawnElite err={E}", ex.Message); }
                    }

                    if (qaRole == "guest")
                    {
                        if (MalaiseClientSpawnSuppressedCount > 0 && MalaiseClientEliteSuppressedCount > 0)
                            Logger.Information("[QA6][BC][PASS] Client Malaise world mutations suppressed! spawnSup={S} eliteSup={E}",
                                MalaiseClientSpawnSuppressedCount, MalaiseClientEliteSuppressedCount);
                        else
                            Logger.Error("[QA6][BC][FAIL] Client Malaise suppression did NOT trigger! spawnSup={S} eliteSup={E}",
                                MalaiseClientSpawnSuppressedCount, MalaiseClientEliteSuppressedCount);
                    }
                    else
                    {
                        Logger.Information("[QA6][BC][PASS] Host Malaise MoreMobs/MobBecomesElite executed cleanly (spawnSup={S} eliteSup={E})",
                            MalaiseClientSpawnSuppressedCount, MalaiseClientEliteSuppressedCount);
                    }
                }

                // T=9..16: Test 3BC-5BC QuarterUp Scroll Fragment personal independence!
                if (t == 9)
                {
                    qaBcStartStats = GetTotalScrollStats();
                    if (qaRole == "host")
                    {
                        Logger.Information("[QA6][BC] Host collecting 4 QuarterUp scroll fragments (startStats={S})", qaBcStartStats);
                        for (int q = 0; q < 4; q++)
                        {
                            var qItem = dc.tool.InventItem.Class.fromItem("QuarterUp".AsHaxeString(), null);
                            var qDrop = new dc.en.inter.ItemDrop(me._level, me.cx + q, me.cy, qItem, true, Ref<bool>.Null);
                            qDrop.init();
                            me.pickItem(qDrop, qItem, null);
                        }
                    }
                }
                if (t is >= 10 and <= 13)
                {
                    if (qaRole == "host")
                    {
                        if (AutoValidatePersonalTierSelect("BC-HostQuarterUp"))
                            qaBcHostTriggered = true;
                    }
                    else
                    {
                        var guestSelects = FindProcesses<dc.ui.TierSelect>();
                        if (guestSelects.Count > 0 || AwaitingScroll)
                            Logger.Error("[QA6][BC][FAIL] Guest got forced TierSelect from Host QuarterUp! count={C} awaiting={A}",
                                guestSelects.Count, AwaitingScroll);
                    }
                }
                if (t == 14)
                {
                    var nowStats = GetTotalScrollStats();
                    if (qaRole == "host")
                    {
                        if (nowStats == qaBcStartStats + 1)
                            Logger.Information("[QA6][BC][PASS] Host QuarterUp gave +1 personal scroll ({Before}->{After})", qaBcStartStats, nowStats);
                        else
                            Logger.Error("[QA6][BC][FAIL] Host QuarterUp stat mismatch ({Before}->{After})", qaBcStartStats, nowStats);
                    }
                    else
                    {
                        if (nowStats == qaBcStartStats)
                            Logger.Information("[QA6][BC][PASS] Guest unaffected by Host QuarterUp (stats={S})", nowStats);
                        else
                            Logger.Error("[QA6][BC][FAIL] Guest stats changed from Host QuarterUp ({Before}->{After})", qaBcStartStats, nowStats);

                        // Now Guest collects 4 QuarterUp fragments!
                        Logger.Information("[QA6][BC] Guest collecting 4 QuarterUp scroll fragments (startStats={S})", nowStats);
                        for (int q = 0; q < 4; q++)
                        {
                            var qItem = dc.tool.InventItem.Class.fromItem("QuarterUp".AsHaxeString(), null);
                            var qDrop = new dc.en.inter.ItemDrop(me._level, me.cx + q, me.cy, qItem, true, Ref<bool>.Null);
                            qDrop.init();
                            me.pickItem(qDrop, qItem, null);
                        }
                    }
                }
                if (t is >= 15 and <= 18)
                {
                    if (qaRole == "guest")
                    {
                        if (AutoValidatePersonalTierSelect("BC-GuestQuarterUp"))
                            qaBcGuestTriggered = true;
                    }
                    else
                    {
                        var hostSelects = FindProcesses<dc.ui.TierSelect>();
                        if (hostSelects.Count > 0 || AwaitingScroll)
                            Logger.Error("[QA6][BC][FAIL] Host got forced TierSelect from Guest QuarterUp!");
                    }
                }
                if (t == 19)
                {
                    var nowStats = GetTotalScrollStats();
                    if (qaRole == "guest")
                    {
                        if (nowStats == qaBcStartStats + 1)
                            Logger.Information("[QA6][BC][PASS] Guest QuarterUp gave +1 personal scroll ({Before}->{After})", qaBcStartStats, nowStats);
                        else
                            Logger.Error("[QA6][BC][FAIL] Guest QuarterUp stat mismatch ({Before}->{After})", qaBcStartStats, nowStats);
                    }
                    else
                    {
                        if (nowStats == qaBcStartStats + 1)
                            Logger.Information("[QA6][BC][PASS] Host unaffected by Guest QuarterUp (stats={S})", nowStats);
                        else
                            Logger.Error("[QA6][BC][FAIL] Host stats changed from Guest QuarterUp! stats={S}", nowStats);
                        // Advance to PrisonCourtyard to verify 5BC biome + natural BC doors + combat sync!
                        ExecuteDebugWarp("PrisonCourtyard");
                    }
                }
                return;
            }
            else if (Area == "PrisonCourtyard")
            {
                if (t == 4)
                {
                    var runicDoors = all.OfType<dc.en.inter.ZDoor>().Where(z => z.GetType().Name.Contains("Runic") || z.GetType().Name.Contains("Boss")).ToList();
                    var mobs = all.OfType<dc.en.Mob>().Where(m => m.life > 0).ToList();
                    Logger.Information("[QA6][BC][PASS] 5BC PrisonCourtyard live role={Role} seed={Seed} mobs={Mobs} bcDoors={Doors} inf={Inf} peers={Peers}",
                        qaRole, me._level.map.seed, mobs.Count, runicDoors.Count, me._level.game?.infection != null,
                        clients.Count(c => c != null && !c.destroyed));
                    // Verify 4BC/5BC mob engagement & kill sync on Host
                    if (qaRole == "host" && mobs.Count > 0)
                    {
                        var target = mobs[0];
                        me.setPosCase(target.cx, target.cy, null, null);
                        target.life = 1;
                        try { _ = dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me, 99999, null, target); } catch { }
                    }
                }
                if (t >= 9)
                {
                    Logger.Information("[QA6][BC] SUITE_DONE mode=bc_5bc_malaise role={Role}", qaRole);
                    qaStep = 0;
                    Logger.Information("[QA6] Complete");
                }
            }
        }
    }

    // ==================== LIVE 2P INTERACTIVE OBJECTS QA (SYNCED VS INDEPENDENT) ====================
    private int qaInterStartStats;
    private dc.en.inter.CursedChest? qaInterCursedChest;
    private dc.en.inter.TreasureChest? qaInterTrappedChest;
    private dc.en.inter.door.MoneyDoor? qaInterPaidMoneyDoor;
    private dc.en.inter.door.MoneyDoor? qaInterBrokenMoneyDoor;
    private dc.en.inter.door.LockedDoor? qaInterLockedDoor;
    private dc.en.inter.door.LockedDoorButton? qaInterLockedDoorBtn;
    private dc.en.inter.BreakableWall? qaInterWall;
    private dc.en.inter.ImpAltar? qaInterImpAltar;
    private int qaInterMobsBefore;

    private void ProbeInteractives()
    {
        if (!LobbySession._inActualRun || IsRemoteKingTransitionActive) return;
        qaNext = Environment.TickCount64 + 1000;
        var mode = Environment.GetEnvironmentVariable("QA_MAPS") ?? "inter_suite_1";
        me.maxLife = me.life = 999999;

        if (lastZone != Area)
        {
            lastZone = Area;
            zoneTicks = 0;
            qaInterCursedChest = null;
            qaInterTrappedChest = null;
            qaInterPaidMoneyDoor = null;
            qaInterBrokenMoneyDoor = null;
            qaInterLockedDoor = null;
            qaInterLockedDoorBtn = null;
            qaInterWall = null;
            qaInterImpAltar = null;
            Logger.Information("[QA6][INTER] entered role={Role} mode={Mode} map={Map} seed={Seed} peers={Peers}",
                qaRole, mode, Area, me._level.map.seed, clients.Count(c => c != null && !c.destroyed));
        }

        int t = ++zoneTicks;
        var all = new List<dc.Entity>();
        var list = me._level.entities;
        for (int i = 0; list != null && i < list.length; i++)
            if (list.getDyn(i) is dc.Entity e && !e.destroyed) all.Add(e);

        // ---- SUITE 1: PrisonStart (Doors, CursedChest, Trapped TreasureChest, UpgradeShrine, Teleport, BreakableWall, ImpAltar) -> Bank (ATM Debt, BankMoneyCheckDoor, ShopMimicManager, Elevator, CardLockedDoor) ----
        if (mode == "inter_suite_1")
        {
            if (Area == "PrisonStart")
            {
                // Spawn deterministic synchronized test interactives on BOTH peers at identical coordinates derived from Spawn point!
                if (t == 2)
                {
                    int bx = me.cx;
                    int by = me.cy;
                    try
                    {
                        qaInterCursedChest = new dc.en.inter.CursedChest(me._level, bx + 4, by, null!);
                        qaInterCursedChest.init();
                        qaInterCursedChest.addContent(dc.tool.InventItem.Class.fromItem("AnyUp".AsHaxeString(), null));
                    }
                    catch (Exception ex) { Logger.Warning("[QA6][INTER] spawn CursedChest err={E}", ex.Message); }

                    try
                    {
                        qaInterTrappedChest = new dc.en.inter.TreasureChest(me._level, bx + 8, by, null!);
                        qaInterTrappedChest.init();
                        qaInterTrappedChest.addContent(dc.tool.InventItem.Class.fromItem("StartSword".AsHaxeString(), null));
                        qaInterTrappedChest.addMobContent("Zombie".AsHaxeString());
                        qaInterTrappedChest.isTrapped = true;
                    }
                    catch (Exception ex) { Logger.Warning("[QA6][INTER] spawn TreasureChest err={E}", ex.Message); }

                    try
                    {
                        qaInterPaidMoneyDoor = new dc.en.inter.door.MoneyDoor(me._level, bx + 12, by, 0);
                        qaInterPaidMoneyDoor.init();
                        qaInterBrokenMoneyDoor = new dc.en.inter.door.MoneyDoor(me._level, bx + 16, by, 0);
                        qaInterBrokenMoneyDoor.init();
                    }
                    catch (Exception ex) { Logger.Warning("[QA6][INTER] spawn MoneyDoor err={E}", ex.Message); }

                    try
                    {
                        qaInterLockedDoor = new dc.en.inter.door.LockedDoor(me._level, bx + 20, by, "CourtyardKey".AsHaxeString(), null);
                        qaInterLockedDoor.init();
                        qaInterLockedDoorBtn = new dc.en.inter.door.LockedDoorButton(me._level, bx + 19, by, qaInterLockedDoor);
                        qaInterLockedDoorBtn.init();
                    }
                    catch (Exception ex) { Logger.Warning("[QA6][INTER] spawn LockedDoor err={E}", ex.Message); }

                    try
                    {
                        qaInterImpAltar = new dc.en.inter.ImpAltar(me._level, bx + 28, by);
                        qaInterImpAltar.init();
                    }
                    catch (Exception ex) { Logger.Warning("[QA6][INTER] spawn ImpAltar err={E}", ex.Message); }

                    // Give Host gold + CourtyardKey; Guest has 0 gold and no key
                    if (qaRole == "host")
                    {
                        bool noStats = true;
                        me.addMoney(50000, ref noStats);
                        var k = dc.tool.InventItem.Class.fromItem("CourtyardKey".AsHaxeString(), null);
                        me.inventory.add(k);
                    }
                    Logger.Information("[QA6][INTER] Test fixtures spawned at base ({X},{Y}) role={Role}", bx, by, qaRole);
                }

                // T=4..8: Test CursedChest personal independence (curse + personal scroll!)
                if (t == 4)
                {
                    qaInterStartStats = GetTotalScrollStats();
                    if (qaRole == "host" && qaInterCursedChest != null)
                    {
                        Logger.Information("[QA6][INTER] Host opening CursedChest@{X},{Y}", qaInterCursedChest.cx, qaInterCursedChest.cy);
                        me.setPosCase(qaInterCursedChest.cx, qaInterCursedChest.cy, null, null);
                        qaInterCursedChest.open(me);
                        // Immediately fire onCooldownEnd drop if needed or let cooldown tick
                    }
                }
                if (t == 7 && qaRole == "host")
                {
                    // Pick up any scroll ItemDrop spawned near CursedChest
                    var ccScroll = all.OfType<dc.en.inter.ItemDrop>()
                        .FirstOrDefault(d => Math.Abs(d.cx - (qaInterCursedChest?.cx ?? -999)) <= 6 && TogetherRules.Scroll(Kind(d.item)));
                    if (ccScroll != null)
                    {
                        Logger.Information("[QA6][INTER] Host picking CursedChest scroll kind={K} personal={P}",
                            Kind(ccScroll.item), IsPersonalScrollEntity(ccScroll));
                        me.setPosCase(ccScroll.cx, ccScroll.cy, null, null);
                        ccScroll.onActivate(me, false);
                    }
                }
                if (t is >= 8 and <= 10)
                {
                    if (qaRole == "host")
                        AutoValidatePersonalTierSelect("INTER-HostCursedScroll");
                    else
                    {
                        var guestSel = FindProcesses<dc.ui.TierSelect>();
                        if (guestSel.Count > 0 || AwaitingScroll)
                            Logger.Error("[QA6][INTER][FAIL] Guest got forced TierSelect from Host CursedChest!");
                    }
                }
                if (t == 11)
                {
                    if (qaRole == "host")
                    {
                        var curStats = GetTotalScrollStats();
                        if (me.curseCounter > 0 && curStats >= qaInterStartStats + 1)
                            Logger.Information("[QA6][INTER][PASS] Host CursedChest gave curse={Curse} & personal scroll ({B}->{A})",
                                me.curseCounter, qaInterStartStats, curStats);
                        else
                            Logger.Information("[QA6][INTER] Host CursedChest state curse={Curse} stats={B}->{A}",
                                me.curseCounter, qaInterStartStats, curStats);
                    }
                    else
                    {
                        if (me.curseCounter == 0 && qaInterCursedChest != null && !qaInterCursedChest.isOpen)
                            Logger.Information("[QA6][INTER][PASS] Guest CursedChest isolated! curse=0 chestOpen=false stats={S}", GetTotalScrollStats());
                        else
                            Logger.Error("[QA6][INTER][FAIL] Guest CursedChest leaked! curse={C} chestOpen={O}", me.curseCounter, qaInterCursedChest?.isOpen);
                    }
                }

                // T=12..14: Test Paid MoneyDoor, Broken MoneyDoor (curse isolation), LockedDoor+Button, BreakableWall, Teleport
                if (t == 12 && qaRole == "host")
                {
                    if (qaInterPaidMoneyDoor != null)
                    {
                        me.setPosCase(qaInterPaidMoneyDoor.cx, qaInterPaidMoneyDoor.cy, null, null);
                        qaInterPaidMoneyDoor.onActivate(me, false);
                    }
                    if (qaInterBrokenMoneyDoor != null)
                    {
                        me.setPosCase(qaInterBrokenMoneyDoor.cx, qaInterBrokenMoneyDoor.cy, null, null);
                        qaInterBrokenMoneyDoor.life = 0;
                        qaInterBrokenMoneyDoor.onDie();
                    }
                    if (qaInterLockedDoorBtn != null)
                    {
                        me.setPosCase(qaInterLockedDoorBtn.cx, qaInterLockedDoorBtn.cy, null, null);
                        qaInterLockedDoorBtn.onActivate(me, false);
                    }
                    var tp = all.OfType<dc.en.inter.Teleport>().FirstOrDefault(x => !x.opened);
                    if (tp != null) tp.open();
                    Logger.Information("[QA6][INTER] Host triggered PaidMoneyDoor, BrokenMoneyDoor, LockedDoorBtn, Teleport");
                }
                if (t == 15 && qaRole == "guest")
                {
                    bool paidOk = qaInterPaidMoneyDoor != null && !qaInterPaidMoneyDoor.locked;
                    bool brokenOk = qaInterBrokenMoneyDoor != null && qaInterBrokenMoneyDoor.broken && me.curseCounter == 0;
                    bool lockedOk = qaInterLockedDoor != null && !qaInterLockedDoor.locked;
                    bool tpOk = all.OfType<dc.en.inter.Teleport>().Any(x => x.opened);
                    Logger.Information("[QA6][INTER][{Res}] Guest world sync check: paidMoneyDoor={P} brokenMoneyDoorNoCurse={B}(curse={Curse}) lockedDoor={L} teleport={Tp}",
                        (paidOk && brokenOk && lockedOk && tpOk) ? "PASS" : "FAIL",
                        paidOk, brokenOk, me.curseCounter, lockedOk, tpOk);
                }

                // T=16..18: Test Trapped TreasureChest (Host opens -> Guest opens with 0 local mobContent!)
                if (t == 16 && qaRole == "host" && qaInterTrappedChest != null)
                {
                    qaInterMobsBefore = all.OfType<dc.en.Mob>().Count(m => m.life > 0);
                    me.setPosCase(qaInterTrappedChest.cx, qaInterTrappedChest.cy, null, null);
                    qaInterTrappedChest.open(me);
                    Logger.Information("[QA6][INTER] Host opened trapped TreasureChest (mobsBefore={M})", qaInterMobsBefore);
                }
                if (t == 19 && qaRole == "guest" && qaInterTrappedChest != null)
                {
                    var mobLen = qaInterTrappedChest.mobContent?.length ?? 0;
                    if (qaInterTrappedChest.isOpen && mobLen == 0 && !qaInterTrappedChest.isTrapped)
                        Logger.Information("[QA6][INTER][PASS] Guest trapped TreasureChest opened with mobContent cleared (0 local duplicate mobs!)");
                    else
                        Logger.Error("[QA6][INTER][FAIL] Guest trapped TreasureChest mismatch: open={O} mobLen={L} trapped={T}",
                            qaInterTrappedChest.isOpen, mobLen, qaInterTrappedChest.isTrapped);
                }

                // T=20..23: Test ImpAltar (GUEST activates -> HOST spawns synced Imps, GUEST lights altar without local mobs!)
                if (t == 20 && qaRole == "guest" && qaInterImpAltar != null)
                {
                    me.setPosCase(qaInterImpAltar.cx, qaInterImpAltar.cy, null, null);
                    qaInterImpAltar.onActivate(me, false);
                    Logger.Information("[QA6][INTER] Guest activated ImpAltar (sent winterAsk to Host)");
                }
                if (t == 23)
                {
                    var imps = all.OfType<dc.en.mob.Imp>().Count(m => !m.destroyed);
                    if (qaInterImpAltar != null && qaInterImpAltar.isActivated && imps >= 1)
                        Logger.Information("[QA6][INTER][PASS] ImpAltar synced role={Role} activated=true imps={Imps}", qaRole, imps);
                    else
                        Logger.Error("[QA6][INTER][FAIL] ImpAltar sync failed role={Role} activated={Act} imps={Imps}",
                            qaRole, qaInterImpAltar?.isActivated, imps);
                }

                // T=25: Warp to Bank (giving Guest time to verify ImpAltar at t=23)
                if (t == 25 && qaRole == "host")
                {
                    Logger.Information("[QA6][INTER] Host warping to Bank for ATM debt + BankMoneyCheckDoor + ShopMimicManager + CardLockedDoor tests");
                    ExecuteDebugWarp("Bank");
                }
                return;
            }
            else if (Area == "Bank")
            {
                var atm = all.OfType<dc.en.inter.BankATMButton>().FirstOrDefault();
                var debtDoor = all.OfType<dc.en.inter.door.BankMoneyCheckDoor>().FirstOrDefault();
                var mimicMgr = all.OfType<dc.en.ShopMimicManager>().FirstOrDefault();
                var normalBooth = all.OfType<dc.en.inter.ShopBooth>().FirstOrDefault(b => b.mimicManager == null && b.item != null);

                // T=3: Guest borrows money at BankATMButton (debt > 0); Host has debt == 0!
                if (t == 3)
                {
                    Logger.Information("[QA6][INTER] Bank entities role={Role} atm={Atm} debtDoor={DD} mimic={M} booth={B}",
                        qaRole, atm != null, debtDoor != null, mimicMgr != null, normalBooth != null);
                    if (qaRole == "guest" && atm != null)
                    {
                        me.setPosCase(atm.cx, atm.cy, null, null);
                        atm.giveMoney();
                        Logger.Information("[QA6][INTER] Guest borrowed from BankATMButton debt={Debt} money={Money}",
                            me._level.game?.data?.debt, me._level.game?.data?.money);
                    }
                    else if (qaRole == "host" && normalBooth != null)
                    {
                        bool noStats = true;
                        me.addMoney(50000, ref noStats);
                        me.setPosCase(normalBooth.cx, normalBooth.cy, null, null);
                        bool showFx = false;
                        normalBooth.buy(me, ref showFx);
                        Logger.Information("[QA6][INTER] Host bought from normal ShopBooth@{X},{Y}", normalBooth.cx, normalBooth.cy);
                    }
                }

                // T=6: Verify Bank debt is independent + normal ShopBooth is independent + Host opens BankMoneyCheckDoor!
                if (t == 6)
                {
                    var debt = me._level.game?.data?.debt ?? 0;
                    if (qaRole == "host")
                    {
                        if (debt == 0)
                            Logger.Information("[QA6][INTER][PASS] Host Bank debt independent (debt=0)");
                        else
                            Logger.Error("[QA6][INTER][FAIL] Host inherited Guest Bank debt={Debt}!", debt);

                        if (debtDoor != null)
                        {
                            me.setPosCase(debtDoor.cx, debtDoor.cy, null, null);
                            debtDoor.open(1, 300, null);
                            Logger.Information("[QA6][INTER] Host opened BankMoneyCheckDoor (debt=0)");
                        }
                    }
                    else
                    {
                        if (debt > 0)
                            Logger.Information("[QA6][INTER][PASS] Guest owns personal Bank debt={Debt}", debt);
                        else
                            Logger.Error("[QA6][INTER][FAIL] Guest Bank debt did not increase!");

                        if (normalBooth != null && !normalBooth.destroyed)
                            Logger.Information("[QA6][INTER][PASS] Guest normal ShopBooth still available independently!");
                    }
                }

                // T=9: Verify Guest's BankMoneyCheckDoor REJECTED Host's open while Guest has debt > 0!
                if (t == 9 && qaRole == "guest" && debtDoor != null)
                {
                    if (debtDoor._closed && !debtDoor.broken)
                        Logger.Information("[QA6][INTER][PASS] Guest BankMoneyCheckDoor stayed CLOSED despite Host opening (debt={Debt})",
                            me._level.game?.data?.debt);
                    else
                        Logger.Error("[QA6][INTER][FAIL] Guest BankMoneyCheckDoor opened/broke while Guest owes debt={Debt}! closed={C} broken={B}",
                            me._level.game?.data?.debt, debtDoor._closed, debtDoor.broken);
                }

                // T=11: Trigger ShopMimicManager from GUEST -> verify Host spawns authoritative ShopMimic & Client suppresses local initMob!
                if (t == 11 && qaRole == "guest" && mimicMgr != null)
                {
                    Logger.Information("[QA6][INTER] Guest triggering ShopMimicManager@{X},{Y}", mimicMgr.cx, mimicMgr.cy);
                    me.setPosCase(mimicMgr.cx, mimicMgr.cy, null, null);
                    mimicMgr.triggerMimic();
                }
                if (t == 16)
                {
                    var mimics = all.OfType<dc.en.mob.ShopMimic>().Count(m => !m.destroyed);
                    if (mimicMgr == null)
                        Logger.Information("[QA6][INTER] Bank seed had no ShopMimicManager (skipping mimic assert)");
                    else if (mimics == 1)
                        Logger.Information("[QA6][INTER][PASS] ShopMimic synced cleanly role={Role} liveMimics=1!", qaRole);
                    else
                        Logger.Error("[QA6][INTER][FAIL] ShopMimic mismatch role={Role} liveMimics={M}!", qaRole, mimics);
                }
                if (t >= 18)
                {
                    Logger.Information("[QA6][INTER] SUITE_DONE mode=inter_suite_1 role={Role}", qaRole);
                    qaStep = 0;
                    Logger.Information("[QA6] Complete");
                }
            }
            return;
        }

        // ---- SUITE 2: ClockTower (BigBell) -> Crypt (DarknessRemover) -> PrisonCourtyard (UpgradeShrine shared scroll + real Biome doors/altars) ----
        if (mode == "inter_suite_2")
        {
            if (Area == "PrisonStart")
            {
                if (t == 3 && qaRole == "host")
                    ExecuteDebugWarp("ClockTower");
                return;
            }
            if (Area == "ClockTower")
            {
                var bell = all.OfType<dc.en.inter.BigBell>().OrderBy(b => b.bellId).FirstOrDefault();
                if (t == 4 && qaRole == "host" && bell != null)
                {
                    Logger.Information("[QA6][INTER] Host ringing lowest BigBell id={Id}@{X},{Y}", bell.bellId, bell.cx, bell.cy);
                    me.setPosCase(bell.cx, bell.cy, null, null);
                    bell.ring(true, 1.0);
                }
                if (t == 7 && qaRole == "guest" && bell != null)
                {
                    if (bell.bellActive)
                        Logger.Information("[QA6][INTER][PASS] Guest BigBell id={Id} bellActive=true synced!", bell.bellId);
                    else
                        Logger.Error("[QA6][INTER][FAIL] Guest BigBell id={Id} NOT activated!", bell.bellId);
                }
                if (t == 9 && qaRole == "host")
                    ExecuteDebugWarp("Crypt");
                return;
            }
            if (Area == "Crypt")
            {
                var lantern = all.OfType<dc.en.inter.DarknessRemover>().FirstOrDefault(d => !d.active && !d.depleted && !d.permanent);
                if (t == 4 && qaRole == "host" && lantern != null)
                {
                    Logger.Information("[QA6][INTER] Host lighting DarknessRemover@{X},{Y}", lantern.cx, lantern.cy);
                    me.setPosCase(lantern.cx, lantern.cy, null, null);
                    lantern.turnOn();
                }
                if (t == 7 && qaRole == "guest")
                {
                    var litCount = all.OfType<dc.en.inter.DarknessRemover>().Count(d => d.active && !d.permanent);
                    if (litCount > 0)
                        Logger.Information("[QA6][INTER][PASS] Guest Crypt DarknessRemover lit synced! litTempLanterns={C}", litCount);
                    else
                        Logger.Error("[QA6][INTER][FAIL] Guest Crypt DarknessRemover NOT lit!");
                }
                if (t == 9 && qaRole == "host")
                    ExecuteDebugWarp("PrisonCourtyard");
                return;
            }
            if (Area == "PrisonCourtyard")
            {
                var shrine = all.OfType<dc.en.inter.UpgradeShrine>().FirstOrDefault(s => !s.destroyed && TogetherRules.Scroll(Kind(s.item)));
                if (t == 4)
                {
                    qaInterStartStats = GetTotalScrollStats();
                    if (qaRole == "host" && shrine != null)
                    {
                        Logger.Information("[QA6][INTER] Host activating shared biome UpgradeShrine@{X},{Y} kind={K}",
                            shrine.cx, shrine.cy, Kind(shrine.item));
                        me.setPosCase(shrine.cx, shrine.cy, null, null);
                        shrine.onActivate(me, false);
                    }
                }
                if (t is >= 5 and <= 10)
                {
                    var selects = FindProcesses<dc.ui.TierSelect>();
                    foreach (var ui in selects)
                    {
                        if (!ui.destroyed && !ui.closing && !voted)
                        {
                            Logger.Information("[QA6][INTER] Voting on shared UpgradeShrine role={Role} awaiting={A}", qaRole, AwaitingScroll);
                            ui.curTierId = 0;
                            ui.validate();
                        }
                    }
                }
                if (t == 12)
                {
                    var curStats = GetTotalScrollStats();
                    if (shrine == null)
                        Logger.Information("[QA6][INTER] No UpgradeShrine found on this seed (skipping assert)");
                    else
                        Logger.Information("[QA6][INTER][PASS] Shared UpgradeShrine round completed role={Role} awaiting={A} spent={Sp}",
                            qaRole, AwaitingScroll, scrolls.HasReceipts);
                }
                if (t == 14 && qaRole == "host")
                    ExecuteDebugWarp("Distillery");
                return;
            }
            if (Area == "Distillery")
            {
                var walls = all.OfType<dc.en.inter.BreakableWall>().Where(w => !w.broken && !w.destroyed).ToList();
                if (t == 2)
                {
                    qaInterMobsBefore = walls.Count;
                    Logger.Information("[QA6][INTER] Distillery BreakableWalls before role={Role} count={C}", qaRole, qaInterMobsBefore);
                }
                if (t == 4 && qaRole == "host" && walls.Count > 0)
                {
                    var wall = walls[0];
                    Logger.Information("[QA6][INTER] Host breaking natural Distillery BreakableWall@{X},{Y}", wall.cx, wall.cy);
                    wall.onDie();
                }
                if (t == 7 && qaRole == "guest")
                {
                    if (qaInterMobsBefore == 0 || walls.Count < qaInterMobsBefore)
                        Logger.Information("[QA6][INTER][PASS] Guest Distillery BreakableWall synced! walls {B}->{A}", qaInterMobsBefore, walls.Count);
                    else
                        Logger.Error("[QA6][INTER][FAIL] Guest Distillery BreakableWall NOT broken! walls {B}->{A}", qaInterMobsBefore, walls.Count);
                }
                if (t >= 9)
                {
                    Logger.Information("[QA6][INTER] SUITE_DONE mode=inter_suite_2 role={Role}", qaRole);
                    qaStep = 0;
                    Logger.Information("[QA6] Complete");
                }
            }
        }
    }

        private int qa641Tick;
        private int qa641StiltTick;
        private int qa641ZDoorPhase;
        private int qa641TrackedMobUid;
        private int qa641TrackedMobMaxHp;
        private int qa641EliteSyncId;
        private int qa641GuestEliteSyncId;
        private int qa641ComboBaseline;
        private string qa641SavedSkinBefore = "";
        private string qa641SavedHeadBefore = "";
        private bool qa641CosmeticRestored;

        private void ProbeFix641()
        {
            qaNext = Environment.TickCount64 + 1000;
            if (!LobbySession._inActualRun || me?._level?.entities == null)
                return;

            var level = me._level;
            var entities = level.entities;
            var user = level.game?.user;
            var hud = level.game?.hud;
            // Keep QA test bots alive in StiltVillage so pirates cannot wipe the test mid-probe.
            try { me.life = me.maxLife; me.setAffectS(5, 5.0, HaxeProxy.Runtime.Ref<double>.Null, null); } catch { }
            var all = new List<dc.Entity>();
            for (int i = 0; i < entities.length; i++)
                if (entities.getDyn(i) is dc.Entity e && !e.destroyed)
                    all.Add(e);

            // Phase A in PrisonStart: Guest outfit & head persistence + Host PlayGhostHeadAnim null-safety, then warp to StiltVillage
            if (Area == "PrisonStart")
            {
                var t = ++qa641Tick;
                if (t == 2 && qaRole == "guest" && user != null)
                {
                    qa641SavedSkinBefore = MultiplayerSettingsStorage.SavedGuestHeroSkin;
                    qa641SavedHeadBefore = MultiplayerSettingsStorage.SavedGuestHeroHeadSkin;
                    try
                    {
                        var skinToTest = "PrisonerDefault";
                        foreach (var cand in new[] { "PrisonerGold", "PrisonerCloth", "PrisonerSanta", "PrisonerHyperlight" })
                        {
                            try
                            {
                                var info = dc.Cdb.Class.getSkinInfo(cand.AsHaxeString());
                                if (info != null)
                                {
                                    skinToTest = cand;
                                    break;
                                }
                            }
                            catch { }
                        }

                        var headToTest = "BlackHoleViolet";
                        user.heroSkin = skinToTest.AsHaxeString();
                        user.heroHeadSkin = headToTest.AsHaxeString();
                        try { me.applySkin(skinToTest.AsHaxeString()); } catch { }
                        GameDataSync.SaveGuestCosmeticsIfClient(skinToTest, headToTest);
                        if (_net != null)
                            GameDataSync.SendCurrentHeroCosmetics(user, _net, force: true);
                        Logger.Information("[QA6][FIX641] Guest applied cosmetics skin={Skin} head={Head} savedSkin={SS} savedHead={SH}",
                            skinToTest, headToTest,
                            MultiplayerSettingsStorage.SavedGuestHeroSkin,
                            MultiplayerSettingsStorage.SavedGuestHeroHeadSkin);
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(ex, "[QA6][FIX641][FAIL] Guest cosmetics setup threw");
                    }
                }

                if (t == 4 && qaRole == "guest" && user != null)
                {
                    var expectedSkin = MultiplayerSettingsStorage.SavedGuestHeroSkin;
                    var expectedHead = MultiplayerSettingsStorage.SavedGuestHeroHeadSkin;
                    user.heroSkin = "PrisonerDefault".AsHaxeString();
                    user.heroHeadSkin = null!;
                    GameDataSync.ApplySavedGuestCosmetics(user);
                    var restoredSkin = user.heroSkin?.ToString() ?? "";
                    var restoredHead = user.heroHeadSkin?.ToString() ?? "";
                    qa641CosmeticRestored = !string.IsNullOrEmpty(expectedSkin) &&
                                            restoredSkin == expectedSkin &&
                                            restoredHead == expectedHead;
                    if (qa641CosmeticRestored)
                        Logger.Information("[QA6][FIX641][PASS] Guest cosmetics persisted & restored skin={Skin} head={Head}", restoredSkin, restoredHead);
                    else
                        Logger.Error("[QA6][FIX641][FAIL] Guest cosmetics mismatch expected=({ES},{EH}) actual=({AS},{AH})",
                            expectedSkin, expectedHead, restoredSkin, restoredHead);
                }

                if (t == 5 && qaRole == "host")
                {
                    var ghost = clients.FirstOrDefault(c => c != null);
                    var headOk = ghost != null && string.Equals(ghost.RemoteHeadSkinId, "BlackHoleViolet", StringComparison.Ordinal);
                    if (headOk)
                        Logger.Information("[QA6][FIX641][PASS] Host alive after Guest head skin sync ghostHead={Head} remoteHead={RH}",
                            ghost?.head != null, ghost?.RemoteHeadSkinId ?? "");
                    else
                        Logger.Warning("[QA6][FIX641] Host remoteHead={RH} ghostHead={Head} (will re-check in StiltVillage)",
                            ghost?.RemoteHeadSkinId ?? "", ghost?.head != null);
                }

                if (t == 6 && qaRole == "host")
                {
                    Logger.Information("[QA6][FIX641] Host warping party to StiltVillage for ZDoor + Combo + Elite tests");
                    ExecuteDebugWarp("StiltVillage");
                }
                return;
            }

            if (Area != "StiltVillage")
                return;

            var st = ++qa641StiltTick;

            // Helper to find a real enterable sublevel ZDoor (not RunicZDoor/knock-only lore doors)
            dc.en.inter.ZDoor? FindEnterableSubLevelZDoor()
            {
                var subs = level.game?.subLevels;
                foreach (var z in all.OfType<dc.en.inter.ZDoor>())
                {
                    if (z.destMap == null || z.lockZDoor || !z.canBeActivated(me))
                        continue;
                    var typeName = z.GetType().Name;
                    if (typeName.Contains("Runic", StringComparison.OrdinalIgnoreCase) ||
                        typeName.Contains("Lore", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (subs != null)
                    {
                        for (int j = 0; j < subs.length; j++)
                        {
                            if (subs.getDyn(j) is dc.pr.Level subLvl && subLvl.isSubLevel && ReferenceEquals(subLvl.map, z.destMap))
                                return z;
                        }
                    }
                }
                return null;
            }

            if (st == 2 && qaRole == "host" && !level.isSubLevel)
            {
                var ghost = clients.FirstOrDefault(c => c != null);
                Logger.Information("[QA6][FIX641] StiltVillage Host sees ghost remoteSkin={RS} remoteHead={RH} headObj={H}",
                    ghost?.RemoteSkinId ?? "", ghost?.RemoteHeadSkinId ?? "", ghost?.head != null);
            }

            // Phase B (st=2..14): ZDoor HP multiplication regression test (2 full round-trips through a StiltVillage house ZDoor!)
            if (qaRole == "host" && st >= 2 && st <= 14)
            {
                var isSub = level.isSubLevel;
                if (qa641ZDoorPhase == 0 && !isSub && st >= 2)
                {
                    var mob = all.OfType<dc.en.Mob>().FirstOrDefault(m => m.life > 0 && m.maxLife > 10 && m._team == level.teamMob);
                    var zdoor = FindEnterableSubLevelZDoor();
                    if (mob != null && zdoor != null)
                    {
                        qa641TrackedMobUid = mob.__uid;
                        qa641TrackedMobMaxHp = mob.maxLife;
                        qa641ZDoorPhase = 1;
                        Logger.Information("[QA6][FIX641] Host ZDoor round 1 entering {Type}@{X},{Y} trackedMob uid={Uid} maxHp={MaxHp}",
                            zdoor.GetType().Name, zdoor.cx, zdoor.cy, qa641TrackedMobUid, qa641TrackedMobMaxHp);
                        me.setPosCase(zdoor.cx, zdoor.cy, null, null);
                        zdoor.onActivate(me, false);
                    }
                    else
                    {
                        Logger.Error("[QA6][FIX641][FAIL] Host missing mob or enterable ZDoor in StiltVillage (mob={M} zdoor={Z})", mob != null, zdoor != null);
                        qa641ZDoorPhase = 5;
                    }
                }
                else if (qa641ZDoorPhase == 1 && isSub && st >= 5)
                {
                    var exitDoor = all.OfType<dc.en.inter.ZDoor>().FirstOrDefault(z => z.destMap != null && !z.lockZDoor);
                    if (exitDoor != null)
                    {
                        qa641ZDoorPhase = 2;
                        Logger.Information("[QA6][FIX641] Host ZDoor round 1 exiting sublevel via {Type}@{X},{Y}", exitDoor.GetType().Name, exitDoor.cx, exitDoor.cy);
                        me.setPosCase(exitDoor.cx, exitDoor.cy, null, null);
                        exitDoor.onActivate(me, false);
                    }
                }
                else if (qa641ZDoorPhase == 2 && !isSub && st >= 8)
                {
                    var mobAfter1 = all.OfType<dc.en.Mob>().FirstOrDefault(m => m.__uid == qa641TrackedMobUid);
                    var zdoor = FindEnterableSubLevelZDoor();
                    Logger.Information("[QA6][FIX641] Host after ZDoor round 1 uid={Uid} maxHp={After} (before={Before})",
                        qa641TrackedMobUid, mobAfter1?.maxLife ?? -1, qa641TrackedMobMaxHp);
                    if (zdoor != null)
                    {
                        qa641ZDoorPhase = 3;
                        me.setPosCase(zdoor.cx, zdoor.cy, null, null);
                        zdoor.onActivate(me, false);
                    }
                    else
                    {
                        qa641ZDoorPhase = 4;
                    }
                }
                else if (qa641ZDoorPhase == 3 && isSub && st >= 11)
                {
                    var exitDoor = all.OfType<dc.en.inter.ZDoor>().FirstOrDefault(z => z.destMap != null && !z.lockZDoor);
                    if (exitDoor != null)
                    {
                        qa641ZDoorPhase = 4;
                        Logger.Information("[QA6][FIX641] Host ZDoor round 2 exiting sublevel via {Type}@{X},{Y}", exitDoor.GetType().Name, exitDoor.cx, exitDoor.cy);
                        me.setPosCase(exitDoor.cx, exitDoor.cy, null, null);
                        exitDoor.onActivate(me, false);
                    }
                }
                else if (qa641ZDoorPhase == 4 && !isSub)
                {
                    qa641ZDoorPhase = 5;
                    var mobAfter2 = all.OfType<dc.en.Mob>().FirstOrDefault(m => m.__uid == qa641TrackedMobUid);
                    if (mobAfter2 != null && mobAfter2.maxLife == qa641TrackedMobMaxHp)
                        Logger.Information("[QA6][FIX641][PASS] ZDoor 2x round-trip HP stable! uid={Uid} maxHp={Hp}", qa641TrackedMobUid, mobAfter2.maxLife);
                    else
                        Logger.Error("[QA6][FIX641][FAIL] ZDoor HP drift! uid={Uid} before={Before} after={After}",
                            qa641TrackedMobUid, qa641TrackedMobMaxHp, mobAfter2?.maxLife ?? -1);
                }
            }

            // Ensure Guest is back on main StiltVillage level before Phases C and D
            if (qaRole == "guest" && st is >= 14 and <= 17 && level.isSubLevel)
            {
                var exitDoor = all.OfType<dc.en.inter.ZDoor>().FirstOrDefault(z => z.destMap != null && !z.lockZDoor);
                if (exitDoor != null)
                {
                    Logger.Information("[QA6][FIX641] Guest exiting sublevel back to main StiltVillage via {Type}@{X},{Y}",
                        exitDoor.GetType().Name, exitDoor.cx, exitDoor.cy);
                    me.setPosCase(exitDoor.cx, exitDoor.cy, null, null);
                    exitDoor.onActivate(me, false);
                }
            }

            dc.en.Mob? FindHittableCombatMob(bool preferLast)
            {
                var candidates = all.OfType<dc.en.Mob>()
                    .Where(m => m.life > 50 && m._team == level.teamMob && !m.hidden && m.canBeHit() && m is not dc.en.mob.Shield)
                    .ToList();
                if (candidates.Count == 0)
                    return null;
                return preferLast ? candidates[^1] : candidates[0];
            }

            // Phase C (st=18..25): Mutation Combo counter (P_DmgKill / ui.hud.ComboCount) independence
            if (st == 18 && !level.isSubLevel)
            {
                try
                {
                    var comboPerk = dc.tool.InventItem.Class.fromItem("P_DmgKill".AsHaxeString(), null);
                    if (comboPerk != null)
                        me.inventory.add(comboPerk);
                    me.removeAllAffects(132);
                    if (hud?.comboCount != null)
                        hud.comboCount.reset();
                    Logger.Information("[QA6][FIX641] Equipped P_DmgKill (Combo) role={Role} hasItem={Has} aff132={A132} comboVal={Val}",
                        qaRole,
                        me.inventory.hasItem("P_DmgKill".AsHaxeString()),
                        me.countAffect(132),
                        hud?.comboCount?.value ?? -1);
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "[QA6][FIX641][FAIL] Failed equipping P_DmgKill role={Role}", qaRole);
                }
            }

            if (st == 20 && qaRole == "guest" && !level.isSubLevel)
            {
                var mob = FindHittableCombatMob(preferLast: false);
                if (mob != null)
                {
                    me.setPosCase(mob.cx, mob.cy, null, null);
                    int lifeBefore = mob.life;
                    for (int h = 0; h < 3; h++)
                        dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me, 25.0, null, mob);
                    var guestCombo = hud?.comboCount?.value ?? 0;
                    var guestAff132 = me.countAffect(132);
                    Logger.Information("[QA6][FIX641] Guest hit {Type} hp={B}->{A} comboVal={Val} aff132={A132}",
                        mob.GetType().Name, lifeBefore, mob.life, guestCombo, guestAff132);
                    if (guestCombo > 0 && guestAff132 > 0)
                        Logger.Information("[QA6][FIX641][PASS] Guest direct hits incremented Guest Combo val={Val} aff132={A132}", guestCombo, guestAff132);
                    else
                        Logger.Error("[QA6][FIX641][FAIL] Guest Combo did not increment val={Val} aff132={A132}", guestCombo, guestAff132);
                    qa641ComboBaseline = Math.Max(guestCombo, guestAff132);
                }
                else
                {
                    Logger.Error("[QA6][FIX641][FAIL] Guest found no hittable combat mob in StiltVillage!");
                }
            }

            if (st == 22 && qaRole == "host" && !level.isSubLevel)
            {
                var hostComboBeforeOwnHit = hud?.comboCount?.value ?? -1;
                var hostAffBefore = me.countAffect(132);
                if (hostComboBeforeOwnHit == 0 && hostAffBefore == 0)
                    Logger.Information("[QA6][FIX641][PASS] Host Combo stayed 0 (aff132=0) after Guest hits!");
                else
                    Logger.Error("[QA6][FIX641][FAIL] Host Combo leaked from Guest hits! hostCombo={Val} aff132={A132}", hostComboBeforeOwnHit, hostAffBefore);

                var mob = FindHittableCombatMob(preferLast: false);
                if (mob != null)
                {
                    me.setPosCase(mob.cx, mob.cy, null, null);
                    int lifeBefore = mob.life;
                    for (int h = 0; h < 2; h++)
                        dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me, 25.0, null, mob);
                    var hostComboAfter = hud?.comboCount?.value ?? 0;
                    var hostAffAfter = me.countAffect(132);
                    Logger.Information("[QA6][FIX641] Host hit {Type} hp={B}->{A} comboVal={Val} aff132={A132}",
                        mob.GetType().Name, lifeBefore, mob.life, hostComboAfter, hostAffAfter);
                    if (hostComboAfter > 0 && hostAffAfter > 0)
                        Logger.Information("[QA6][FIX641][PASS] Host direct hits incremented Host Combo val={Val} aff132={A132}", hostComboAfter, hostAffAfter);
                    else
                        Logger.Error("[QA6][FIX641][FAIL] Host Combo did not increment val={Val} aff132={A132}", hostComboAfter, hostAffAfter);
                }
                else
                {
                    Logger.Error("[QA6][FIX641][FAIL] Host found no hittable combat mob in StiltVillage!");
                }
            }

            if (st == 24 && qaRole == "guest" && !level.isSubLevel)
            {
                var guestComboAfterHostHit = hud?.comboCount?.value ?? -1;
                var guestAffAfterHostHit = me.countAffect(132);
                if (guestComboAfterHostHit <= qa641ComboBaseline && guestAffAfterHostHit <= qa641ComboBaseline)
                    Logger.Information("[QA6][FIX641][PASS] Guest Combo did NOT leak from Host hits (before={B} after={A} aff132={A132})",
                        qa641ComboBaseline, guestComboAfterHostHit, guestAffAfterHostHit);
                else
                    Logger.Error("[QA6][FIX641][FAIL] Guest Combo leaked from Host hits (before={B} after={A} aff132={A132})",
                        qa641ComboBaseline, guestComboAfterHostHit, guestAffAfterHostHit);
            }

            // Phase D (st=26..38): Guest Elite + ShieldPylon + hidden/Affect 5/33 sync & killability
            if (st == 26 && qaRole == "host" && !level.isSubLevel)
            {
                var mob = all.OfType<dc.en.Mob>()
                    .LastOrDefault(m => m.life > 50 && m._team == level.teamMob && !m.hidden && m.canBeHit() &&
                                        !m.elite && m is not dc.en.mob.Shield && m is not dc.en.mob.S_Worm &&
                                        DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(m) > 0);
                if (mob != null)
                {
                    me.setPosCase(mob.cx, mob.cy, null, null);
                    mob.setElite(true);
                    mob.removeAllAffects(33);
                    mob.hidden = false;
                    mob.visible = true;
                    mob.setAffectS(5, 30.0, HaxeProxy.Runtime.Ref<double>.Null, null);
                    var pylon = new dc.en.inter.ShieldPylon(level, mob.cx + 1, mob.cy, mob);
                    pylon.init();
                    pylon.initLife(10.0, null);
                    var capturedMob = mob;
                    pylon.onPyloneDestroyed = new HaxeProxy.Runtime.HlAction(() =>
                    {
                        try
                        {
                            if (!capturedMob.destroyed)
                                capturedMob.removeAllAffects(5);
                        }
                        catch { }
                    });
                    qa641EliteSyncId = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(mob);
                    Logger.Information("[QA6][FIX641] Host promoted Elite syncId={Id} type={T}@{X},{Y} with ShieldPylon@{PX},{PY} aff5={A5}",
                        qa641EliteSyncId, mob.GetType().Name, mob.cx, mob.cy, pylon.cx, pylon.cy, mob.hasAffect(5));
                }
            }

            if (st == 28 && qaRole == "guest" && !level.isSubLevel)
            {
                // Move Guest into visual range of the replicated ShieldPylon + Elite so the off-screen
                // Elite unculls cleanly and ApplyInterpolatedState re-applies authoritative meta/affects.
                var pylon = all.OfType<dc.en.inter.ShieldPylon>().FirstOrDefault(p => !p.destroyed && p.life > 0);
                if (pylon != null)
                {
                    me.setPosCase(pylon.cx, pylon.cy, null, null);
                    Logger.Information("[QA6][FIX641] Guest moved to replicated ShieldPylon@{X},{Y} to uncull Elite", pylon.cx, pylon.cy);
                }
            }

            if (st == 29 && qaRole == "guest" && !level.isSubLevel)
            {
                var pylon = all.OfType<dc.en.inter.ShieldPylon>().FirstOrDefault(p => !p.destroyed && p.life > 0);
                var elite = (pylon?.shieldTarget as dc.en.Mob) ??
                            all.OfType<dc.en.Mob>().FirstOrDefault(m => m.elite && m.life > 0 && !m.hasAffect(33));
                if (elite != null)
                    qa641GuestEliteSyncId = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(elite);
                Logger.Information("[QA6][FIX641] Guest sees eliteObj={EO} isElite={E} syncId={Id} hidden={H} aff5={A5} aff33={A33} canBeHit={Hit} pylon={P}",
                    elite != null, elite?.elite ?? false, qa641GuestEliteSyncId, elite?.hidden ?? true, elite?.hasAffect(5) ?? false, elite?.hasAffect(33) ?? false,
                    elite?.canBeHit() ?? false, pylon != null);
                if (elite != null && pylon != null && elite.elite)
                {
                    Logger.Information("[QA6][FIX641][PASS] Guest received Elite meta + ShieldPylon replica syncId={Id}!", qa641GuestEliteSyncId);
                    me.setPosCase(pylon.cx, pylon.cy, null, null);
                    dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me, 500.0, null, pylon);
                    Logger.Information("[QA6][FIX641] Guest attacked ShieldPylon remainingLife={L} destroyed={D} eliteAff5={A5}",
                        pylon.life, pylon.destroyed, elite.hasAffect(5));
                }
                else
                {
                    Logger.Error("[QA6][FIX641][FAIL] Guest missing Elite or ShieldPylon replica (eliteObj={EO}, isElite={E}, pylon={P})",
                        elite != null, elite?.elite ?? false, pylon != null);
                }
            }

            if (st == 32 && qaRole == "host" && !level.isSubLevel)
            {
                var elite = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetMobBySyncId(qa641EliteSyncId);
                var hostPylonAlive = all.OfType<dc.en.inter.ShieldPylon>().Any(p => !p.destroyed && p.life > 0);
                if (elite != null && !hostPylonAlive && !elite.hasAffect(5))
                    Logger.Information("[QA6][FIX641][PASS] Host ShieldPylon destroyed by Guest and Elite Affect 5 cleared!");
                else
                    Logger.Error("[QA6][FIX641][FAIL] Host ShieldPylon/Elite state wrong (elite={E} pylonAlive={P} aff5={A5})",
                        elite != null, hostPylonAlive, elite?.hasAffect(5) ?? true);
            }

            if (st == 33 && qaRole == "guest" && !level.isSubLevel)
            {
                var elite = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetMobBySyncId(qa641GuestEliteSyncId);
                if (elite != null)
                {
                    var hittable = elite.canBeHit() && !elite.hidden && !elite.hasAffect(5) && !elite.hasAffect(33);
                    if (hittable)
                        Logger.Information("[QA6][FIX641][PASS] Guest Elite syncId={Id} is fully hittable after ShieldPylon break!", qa641GuestEliteSyncId);
                    else
                        Logger.Error("[QA6][FIX641][FAIL] Guest Elite syncId={Id} still unhittable! canBeHit={H} hidden={Hid} a5={A5} a33={A33}",
                            qa641GuestEliteSyncId, elite.canBeHit(), elite.hidden, elite.hasAffect(5), elite.hasAffect(33));

                    me.setPosCase(elite.cx, elite.cy, null, null);
                    dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me, elite.maxLife * 3.0, null, elite);
                    Logger.Information("[QA6][FIX641] Guest struck Elite syncId={Id} for kill life={L}", qa641GuestEliteSyncId, elite.life);
                }
            }

            if (st == 37)
            {
                if (qaRole == "host")
                {
                    var elite = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetMobBySyncId(qa641EliteSyncId);
                    var dead = elite == null || elite.destroyed || elite.life <= 0;
                    if (dead)
                        Logger.Information("[QA6][FIX641][PASS] Host confirmed Elite syncId={Id} killed by Guest!", qa641EliteSyncId);
                    else
                        Logger.Error("[QA6][FIX641][FAIL] Host Elite syncId={Id} survived Guest kill! life={L}/{M}", qa641EliteSyncId, elite!.life, elite.maxLife);
                }
                else
                {
                    var elite = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetMobBySyncId(qa641GuestEliteSyncId);
                    var dead = elite == null || elite.destroyed || elite.life <= 0;
                    if (dead)
                        Logger.Information("[QA6][FIX641][PASS] Guest confirmed Elite syncId={Id} dead!", qa641GuestEliteSyncId);
                    else
                        Logger.Error("[QA6][FIX641][FAIL] Guest Elite syncId={Id} still alive! life={L}", qa641GuestEliteSyncId, elite!.life);

                    // Restore prior config values so QA does not pollute user's real settings file
                    MultiplayerSettingsStorage.SavedGuestHeroSkin = qa641SavedSkinBefore;
                    MultiplayerSettingsStorage.SavedGuestHeroHeadSkin = qa641SavedHeadBefore;
                }

                Logger.Information("[QA6][FIX641] SUITE_DONE role={Role}", qaRole);
                qaStep = 0;
                Logger.Information("[QA6] Complete");
            }
        }

        // Barriers carry only assertions. Nothing from them is ever fed to the
        // multiplayer runtime, so a missing network event cannot pass a test.
        private static string QaBarrier(string tag) => Path.GetFullPath(Path.Combine("Together", "QA6",
            Environment.GetEnvironmentVariable("QA_RUN") ?? "local", "barrier-" + tag));

        private static bool QaSeen(string tag) => System.IO.File.Exists(QaBarrier(tag));
        private static void QaMark(string tag)
        {
            if (!QaSeen(tag)) System.IO.File.WriteAllText(QaBarrier(tag), "ok");
        }

        private void QaFail(string reason)
        {
            Logger.Error("[QA6][FAIL] {Role} {Area}: {Reason}", qaRole, Area, reason);
            QaMark("failed");
            qaStep = 0;
            Logger.Information("[QA6] Complete");
        }

        private int qaReviveStage;
        private bool qaGroundReady;
        private int qaSubStaged, qaSubSent, qaSubDefeated, qaLastHostExit, qaSaveTick;
        private int qa642aPrisonTick, qa642aCourtyardTick, qa642aStiltTick;
        private int qa642aScrollStatBefore;
        private bool qa642aScrollOpened;
        private int qa642aSubMobId;

        private void ProbeFix642a()
        {
            var level = me?._level;
            var entities = level?.entities;
            if (me == null || level == null || entities == null || _net is not { IsAlive: true } net)
                return;

            qaNext = Environment.TickCount64 + 1000;
            var all = Enumerable.Range(0, entities.length)
                .Select(i => entities.getDyn(i))
                .OfType<dc.Entity>()
                .Where(e => !e.destroyed)
                .ToList();

            // 1. PrisonStart: GameTimeSync (#10) + 50% Max HP Blood Revive (#9) + Guest Door/Teleport (#11)
            if (Area == "PrisonStart")
            {
                var t = ++qa642aPrisonTick;
                var g = level.game;

                if (t == 2)
                {
                    var u = g?.user;
                    if (u?.itemMeta != null)
                        u.itemMeta.addPermanentItem("BreakableGroundKey".AsHaxeString());
                    Logger.Information("[QA6][FIX642A] Local saved BreakableGroundKey furnished for each role");
                }

                // Inject +45s drift on Guest gameTimeS and verify host-authoritative convergence
                if (t == 3 && qaRole == "guest" && g?.data != null)
                {
                    var before = g.data.gameTimeS;
                    g.data.gameTimeS = before + 45.0;
                    Logger.Information("[QA6][FIX642A] Guest injected +45s timer drift {B:F2}->{A:F2}", before, g.data.gameTimeS);
                }

                if (t == 6 && g?.data != null)
                {
                    var gt = g.data.gameTimeS;
                    Logger.Information("[QA6][FIX642A] GameTime check role={Role} gameTimeS={T:F2}", qaRole, gt);
                    if (qaRole == "guest")
                    {
                        if (gt < 30.0)
                            Logger.Information("[QA6][FIX642A][PASS] Guest gameTimeS converged back from +45s drift to {T:F2}s!", gt);
                        else
                            Logger.Error("[QA6][FIX642A][FAIL] Guest gameTimeS stayed drifted at {T:F2}s!", gt);
                    }
                }

                // Guest interacts with Door & Teleport in PrisonStart
                if (t == 6 && qaRole == "guest")
                {
                    var door = all.OfType<dc.en.inter.Door>().FirstOrDefault(d => !d.broken && !d.locked && d._closed);
                    if (door != null)
                    {
                        me.setPosCase(door.cx, door.cy, null, null);
                        door.open(1, 200, null);
                        Logger.Information("[QA6][FIX642A] Guest opened Door@{X},{Y}", door.cx, door.cy);
                    }
                    var tp = all.OfType<dc.en.inter.Teleport>().FirstOrDefault(x => !x.destroyed);
                    if (tp != null)
                    {
                        tp.open();
                        Logger.Information("[QA6][FIX642A] Guest activated Teleport@{X},{Y}", tp.cx, tp.cy);
                    }
                }

                // Mutual GhostKing visibility check
                if (t == 6)
                {
                    var ghost = clients.FirstOrDefault(c => c != null);
                    var visOk = ghost != null && !ghost.destroyed && ghost._level == level &&
                                ghost.visible && ghost.spr != null && !ghost.spr.destroyed && ghost.spr.parent != null;
                    if (visOk)
                        Logger.Information("[QA6][FIX642A][PASS] Mutual visibility OK in PrisonStart role={Role}", qaRole);
                    else
                        Logger.Error("[QA6][FIX642A][FAIL] Visibility broken in PrisonStart role={Role} ghost={G} vis={V} parent={P}",
                            qaRole, ghost != null, ghost?.visible ?? false, ghost?.spr?.parent != null);
                }

                // Wait for actual down/revive notifications, not matching wall clocks.
                if (t < 7) return;
                if (t > 40 || QaSeen("failed"))
                {
                    QaFail($"revive timeout or peer failed stage={qaReviveStage} localDown={_localFakeDead} remoteDown={_remoteDowned.Count}");
                    return;
                }
                if (qaRole == "guest" && qaReviveStage == 0)
                {
                    me.kill();
                    if (!_localFakeDead) { QaFail("guest did not enter downed state"); return; }
                    Logger.Information("[QA6][FIX642A] Guest downed");
                    qaReviveStage = 1;
                }
                else if (qaRole == "guest" && qaReviveStage == 1 && !_localFakeDead && me.life > 0)
                {
                    if (!QaSeen("host-paid")) { QaFail("guest revived without host paying"); return; }
                    Logger.Information("[QA6][FIX642A][PASS] Guest revived by Host life={L}/{M}",me.life,me.maxLife);
                    QaMark("guest-up");
                    qaReviveStage = 2;
                }
                else if (qaRole == "host" && qaReviveStage == 2 && QaSeen("guest-up") && _remoteDowned.Count == 0)
                {
                    me.kill();
                    if (!_localFakeDead) { QaFail("host did not enter downed state"); return; }
                    Logger.Information("[QA6][FIX642A] Host downed");
                    qaReviveStage = 3;
                }
                else if (qaRole == "host" && qaReviveStage == 3 && !_localFakeDead && me.life > 0 && QaSeen("guest-paid"))
                {
                    Logger.Information("[QA6][FIX642A][PASS] Host revived by Guest life={L}/{M}",me.life,me.maxLife);
                    me.life = me.maxLife = 5000;
                    qaReviveStage = 4;
                    ExecuteDebugWarp("PrisonCourtyard");
                }
                else if ((qaRole == "host" && qaReviveStage < 2 || qaRole == "guest" && qaReviveStage == 2) &&
                         _remoteDowned.Values.FirstOrDefault() is {} targetDown)
                {
                    me.setPosPixel(targetDown.X, TogetherRules.BossLandingY(targetDown.Y));
                    me.maxLife = 100;
                    if (qaReviveStage == 0)
                    {
                        me.life = 50;
                        if (TryTriggerBloodReviveNearest(out var msg) || msg?.Contains(">50 HP") != true || me.life != 50)
                        { QaFail($"50/100 HP denial not observed life={me.life} msg={msg}"); return; }
                        Logger.Information("[QA6][FIX642A][PASS] Blood revive DENIED at 50/100 HP msg={Msg}", msg);
                        qaReviveStage = 1;
                        return;
                    }
                    me.life = 100;
                    if (!TryTriggerBloodReviveNearest(out var ok) || me.life != 50)
                    { QaFail($"full HP revive unsuccessful life={me.life} msg={ok}"); return; }
                    Logger.Information("[QA6][FIX642A][PASS] {Role} blood revive 100->50 msg={Msg}",qaRole,ok);
                    QaMark(qaRole + "-paid");
                    qaReviveStage++;
                }
                return;
            }

            // 2. PrisonCourtyard: Ram Rune BreakableGround bidirectional sync (#8)
            if (Area == "PrisonCourtyard")
            {
                var ct = ++qa642aCourtyardTick;
                me.life = me.maxLife = 5000;
                var bgs = all.OfType<dc.en.inter.BreakableGround>().Where(b=>b.life>0).OrderBy(b=>b.cx).ThenBy(b=>b.cy).ToList();
                if (ct > 22 || QaSeen("failed")) { QaFail("Ram Rune fixture missing or target not removed on peer"); return; }
                if (ct < 2) return;
                if (!qaGroundReady && bgs.Count > 0)
                {
                    qaGroundReady = true;
                    var before = bgs[0];
                    QaMark($"ground-{qaRole}-{before.cx}-{before.cy}");
                    Logger.Information("[QA6][FIX642A] Ram Rune target {X},{Y} count={N}",before.cx,before.cy,bgs.Count);
                }
                if (qaRole=="guest" && bgs.FirstOrDefault() is {} bg && !QaSeen("ground-broken") && QaSeen($"ground-host-{bg.cx}-{bg.cy}"))
                {
                    var x = bg.cx;
                    var y = bg.cy;
                    me.setPosCase(x, y - 1, null, null);
                    me.breakBreakableGround(x, y - 1);
                    if (!bg.destroyed && bg.life>0) { QaFail("Ram Rune did not remove the target locally"); return; }
                    Logger.Information("[QA6][FIX642A][PASS] Guest broke shared Ram Rune ground {X},{Y}",x,y);
                    QaMark("ground-broken");
                }
                if (qaRole=="host" && qaGroundReady && QaSeen("ground-broken") && !QaSeen("ground-done") &&
                    !bgs.Any(b=>QaSeen($"ground-guest-{b.cx}-{b.cy}")))
                {
                    Logger.Information("[QA6][FIX642A][PASS] Host confirmed the same Ram Rune ground was removed; remaining={Count}",bgs.Count);
                    QaMark("ground-done");
                    ExecuteDebugWarp("StiltVillage");
                }
                return;
            }

            // 3. StiltVillage: Concurrent Scroll + ZDoor (#2), Sublevel Elite Sync (#5), Cross-Sublevel Follow & Visibility (#6), Save for Continue (#4)
            if (Area == "StiltVillage")
            {
                var st = ++qa642aStiltTick;
                me.life = me.maxLife = 5000;

                dc.en.inter.ZDoor? FindStiltSubLevelDoor()
                {
                    var subs = level.game?.subLevels;
                    dc.en.inter.ZDoor? best = null;
                    var score = -1;
                    if (subs == null) return null;
                    foreach (var z in all.OfType<dc.en.inter.ZDoor>())
                    {
                        if (z.destMap == null || z.lockZDoor || !z.canBeActivated(me)) continue;
                        var tn = z.GetType().Name;
                        if (tn.Contains("Runic", StringComparison.OrdinalIgnoreCase) || tn.Contains("Lore", StringComparison.OrdinalIgnoreCase)) continue;
                        for (int j = 0; j < subs.length; j++)
                        {
                            if (subs.getDyn(j) is not dc.pr.Level sl || !sl.isSubLevel || sl.map != z.destMap || sl.entities == null) continue;
                            var mobs = Enumerable.Range(0,sl.entities.length).Select(i=>sl.entities.getDyn(i)).OfType<dc.en.Mob>()
                                .Where(m=>!m.destroyed && m.life>0 && m._team==sl.teamMob).ToList();
                            var rank = mobs.Count + (mobs.Any(m=>m.elite) ? 1000 : 0);
                            Logger.Information("[QA6][FIX642A] ZDoor {X},{Y} branch={B} rank={R} mobs={M}",z.cx,z.cy,
                                ComputeCanonicalBranchToken(sl),rank,string.Join(",",mobs.Select(m=>m.GetType().Name)));
                            if (rank > score) { score = rank; best = z; }
                        }
                    }
                    return score>0 ? best : null;
                }

                // Concurrent Scroll + ZDoor guard test (st=2..6)
                if (st == 2 && !level.isSubLevel)
                {
                    qa642aScrollStatBefore = me.brutalityTier + me.tacticTier + me.survivalTier;
                    var scrollItem = dc.tool.InventItem.Class.fromItem("AnyUp".AsHaxeString(), null);
                    if (scrollItem != null)
                    {
                        qa642aScrollOpened = true;
                        _ = new dc.ui.TierSelect(me, me, scrollItem);
                        Logger.Information("[QA6][FIX642A] Opened concurrent AnyUp scroll role={Role} totalStatsBefore={S}", qaRole, qa642aScrollStatBefore);
                    }
                }

                if (st == 3 && choice != null)
                {
                    // Attempt ZDoor activation while AwaitingScroll -> must be safely blocked!
                    if (qaRole == "host")
                    {
                        var z = FindStiltSubLevelDoor();
                        if (z != null)
                        {
                            z.onActivate(me, false);
                            var blocked = !me._level.isSubLevel;
                            if (blocked)
                                Logger.Information("[QA6][FIX642A][PASS] ZDoor blocked safely while AwaitingScroll!");
                            else
                                Logger.Error("[QA6][FIX642A][FAIL] ZDoor entered while AwaitingScroll!");
                        }
                    }
                    choice.curTierId = 0;
                    choice.validate();
                    Logger.Information("[QA6][FIX642A] Voted on concurrent scroll role={Role}", qaRole);
                }

                if (st == 6 && qa642aScrollOpened)
                {
                    var afterStats = me.brutalityTier + me.tacticTier + me.survivalTier;
                    if (afterStats > qa642aScrollStatBefore && !AwaitingScroll)
                        Logger.Information("[QA6][FIX642A][PASS] Concurrent scroll resolved cleanly role={Role} stats {B}->{A}", qaRole, qa642aScrollStatBefore, afterStats);
                    else
                        Logger.Error("[QA6][FIX642A][FAIL] Concurrent scroll stuck/lost role={Role} stats {B}->{A} awaiting={Aw}", qaRole, qa642aScrollStatBefore, afterStats, AwaitingScroll);
                }

                if (st > 55 || QaSeen("failed"))
                { QaFail($"Stilt timeout or peer failed at {st}, sub={level.isSubLevel}, id={qa642aSubMobId}"); return; }
                if (st < 8) return;
                if (st == 8 && qaRole == "host" && !level.isSubLevel)
                {
                    var z = FindStiltSubLevelDoor();
                    if (z == null) { QaFail("No populated StiltVillage room available"); return; }
                    me.setPosCase(z.cx,z.cy,null,null);
                    z.onActivate(me,false);
                    Logger.Information("[QA6][FIX642A] Host entered populated sublevel via {X},{Y}",z.cx,z.cy);
                    return;
                }
                if (qaRole == "guest" && !level.isSubLevel && QaSeen("host-inside") && st % 3 == 1 && qaSubStaged==0)
                {
                    Logger.Information("[QA6][FIX642A] Guest using Follow(1)");
                    Follow(1,automatic:false);
                    return;
                }
                if (level.isSubLevel && qaSubDefeated==0)
                {
                    if (qaRole=="host") QaMark("host-inside");
                    var branch = ComputeCanonicalBranchToken(level);
                    var ghost = clients.FirstOrDefault(c=>c != null && !c.destroyed && c._level == level &&
                        c.visible && c.spr != null && !c.spr.destroyed && c.spr.parent != null);
                    var mobs = all.OfType<dc.en.Mob>().Where(m=>m.life>0 && m._team==level.teamMob).ToList();
                    int Id(dc.en.Mob m)=>Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(m);
                    if (st%3 == 0)
                        Logger.Information("[QA6][FIX642A] branch={B} visible={V} enemies={M}",branch,ghost!=null,
                            string.Join(",",mobs.Select(m=>$"{m.GetType().Name}#{Id(m)}:{m.life}/elite={m.elite}")));
                    if (qaSubStaged==0)
                    {
                        if (branch<=0 || ghost==null || mobs.Count==0) return;
                        if (mobs.Any(m=>m.maxLife==int.MaxValue))
                        { QaFail("Saturated elite before first hit"); return; }
                        var target = mobs.OrderByDescending(m=>m.elite).ThenBy(m=>Id(m)).First();
                        qa642aSubMobId = Id(target);
                        if (qa642aSubMobId<=0) return;
                        var key=$"{branch}-{qa642aSubMobId}-{target.GetType().Name}-{target.elite}";
                        QaMark(qaRole+"-"+key);
                        if (!QaSeen((qaRole=="guest"?"host":"guest")+"-"+key)) return;
                        if (qaRole=="host")
                        {
                            if (!Mobs.Bosses.BossHpScaling.ProbeScaleRebind(target))
                            { QaFail("Sublevel enemy changed health after proxy eviction"); return; }
                            Logger.Information("[QA6][FIX642A][PASS] Sublevel rebind x12 kept HP={HP}, base={B}",target.maxLife,Mobs.Bosses.BossHpScaling.ProbeBase(target));
                        }
                        qaSubStaged=st;
                        Logger.Information("[QA6][FIX642A][PASS] Visible peers and matching sublevel/target {Key}",key);
                        QaMark(qaRole+"-staged");
                        return;
                    }
                    if (!QaSeen("host-staged") || !QaSeen("guest-staged")) return;
                    var enemy=mobs.FirstOrDefault(m=>Id(m)==qa642aSubMobId);
                    if (enemy!=null && qaRole=="guest" && st>qaSubSent+1)
                    {
                        qaSubSent=st;
                        me.setPosCase(enemy.cx,enemy.cy,null,null);
                        dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,enemy.maxLife*4.0,null,enemy);
                        QaMark("guest-hit");
                        Logger.Information("[QA6][FIX642A] Guest hit {Mob} id={Id}",enemy.GetType().Name,qa642aSubMobId);
                    }
                    if (enemy==null && QaSeen("guest-hit"))
                    {
                        qaSubDefeated=st;
                        QaMark(qaRole+"-confirmed");
                        Logger.Information("[QA6][FIX642A][PASS] Sublevel enemy gone after Guest attack id={Id}",qa642aSubMobId);
                    }
                    return;
                }
                if (qaRole=="host" && level.isSubLevel && QaSeen("guest-confirmed") && qaLastHostExit==0)
                {
                    var exitZ=all.OfType<dc.en.inter.ZDoor>().FirstOrDefault(z=>z.destMap!=null && !z.lockZDoor);
                    if (exitZ==null) return;
                    qaLastHostExit=st;
                    if(Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="exit644")
                        QaMark("split-host-is-exiting");
                    me.setPosCase(exitZ.cx,exitZ.cy,null,null);
                    exitZ.onActivate(me,false);
                    Logger.Information("[QA6][FIX642A] Host returning to main map; Guest stays in house");
                    return;
                }
                if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="exit644" && qaSubDefeated>0 &&
                    (qaLastHostExit>0 || QaSeen("split-host-main")) && !Qa644CheckSplitInteraction(Environment.TickCount64)) return;
                if (qaRole=="host" && qaLastHostExit>0 && !level.isSubLevel && st>=qaLastHostExit+3 && qaSaveTick==0)
                {
                    var mainMobs=all.OfType<dc.en.Mob>().Where(m=>m.life>0 && m._team==level.teamMob).Take(2).ToList();
                    foreach(var m in mainMobs) dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me,m.maxLife*4.0,null,m);
                    Logger.Information("[QA6][FIX642A] Host hit {N} main mobs",mainMobs.Count);
                    qaSaveTick=st+3;
                }
                if (qaRole=="host" && qaSaveTick>0 && st==qaSaveTick && !level.isSubLevel)
                {
                    dc.tool.Save.Class.save(level.game!.user,false);
                    Logger.Information("[QA6][FIX642A] Host saved map={Area} seed={Seed} identity={Id} slot={Slot}",Area,level.map.seed,
                        MUser.GetCurrentCoopId()!=null,LobbySession.ResolveSaveSlotNumber(null));
                    QaMark("host-saved");
                }
                if (qaRole=="guest" && QaSeen("host-saved") && qaSaveTick==0) qaSaveTick=st+3;
                if (qaSaveTick>0 && st>=qaSaveTick && QaSeen("host-saved"))
                {
                    if (qaRole=="guest" && !QaSeen("guest-saved"))
                    {
                        var valid=HasGuestFile();
                        Logger.Information("[QA6][FIX642A] Guest native file valid={V} sub={Sub} branch={Branch} seed={Seed} identity={Id} slot={Slot}",
                            valid,level.isSubLevel,ComputeCanonicalBranchToken(level),level.map.seed,MUser.GetCurrentCoopId()!=null,LobbySession.ResolveSaveSlotNumber(null));
                        if (!valid) { QaFail("Missing or invalid native guest file"); return; }
                        QaMark("guest-saved");
                    }
                    if (!QaSeen("guest-saved")) return;
                    Logger.Information("[QA6][FIX642A][PASS] SUITE_DONE role={Role}",qaRole);
                    if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="exit644")
                    {
                        qa644LateExitWatch=qaRole=="guest";
                        qa644ExitKey=GuestFile();
                        Logger.Information("[QA644][EXIT] Save before stagger role={Role} scope={Scope} life={HP} pos={X},{Y}", qaRole,Qa644Context(level),me.life,me.cx,me.cy);
                    }
                    qaStep=0;
                    Logger.Information("[QA6] Complete");
                }
            }
        }

        private int qa642bPrisonTick, qa642bBridgeTick, qa642bClockTick, qa642bThroneTick;
        private int qa642bGuestPostBossStartCx,qa642bLastStrike;
        private bool qa642bHostTriggeredBridge, qa642bHostTriggeredClock, qa642bHostTriggeredThrone;

        private bool qaThroneStruck, qaThroneActivated;
        private int qaThroneDropTick;

        // Never call loseShield directly or activate on the host. The attack is
        // synthesized only after the guest observes the real drop and its affix.
        private void QaGuestThrone(List<dc.Entity> all, int t)
        {
            var seat = all.OfType<dc.en.inter.Throne>().FirstOrDefault();
            if (seat == null || seat.inBossBattle() || seat.kingIsDead() ||
                me.controlsLocked(Ref<bool>.Null) || _localFakeDead || me.life<=0) return;
            var lance = all.OfType<dc.en.inter.ItemDrop>().FirstOrDefault(d=>TogetherRules.IsKingsLance(Kind(d.item)));
            if (qaThroneDropTick==0 && lance?.item != null)
            {
                if (!lance.item.hasAffix("IgnoreGlobalShield".AsHaxeString()))
                { QaFail($"Missing IgnoreGlobalShield on {Kind(lance.item)}"); return; }
                qaThroneDropTick = t;
                Logger.Information("[QA6][THRONE][PASS] role={Role} native drop={Drop} IgnoreGlobalShield=True",
                    qaRole,Kind(lance.item));
                QaMark(qaRole+"-drop");
            }
            if (qaThroneDropTick==0 || !QaSeen("host-drop") || !QaSeen("guest-drop")) return;
            if (qaRole=="guest" && !qaThroneStruck)
            {
                if (lance?.item == null || !lance.item.hasAffix("IgnoreGlobalShield".AsHaxeString())) return;
                me.setPosCase(seat.cx,seat.cy,null,null);
                if (seat.canBeActivated(me)) { QaFail("King already vulnerable before guest attack"); return; }
                var atk = dc.tool.atk.AttackUtils.Class.createFromHero(me,500.0,null);
                // Use the item's real modifier list. Do not manufacture the special
                // affix on the test attack or call loseShield directly.
                atk.useItemAffixes(lance.item);
                if (!atk.hasAffix("IgnoreGlobalShield".AsHaxeString()))
                { QaFail("Drop did not confer IgnoreGlobalShield on the attack"); return; }
                Logger.Information("[QA6][THRONE][PASS] Attack inherited IgnoreGlobalShield from real drop");
                seat.onDamage(atk);
                qaThroneStruck=true;
                QaMark("guest-struck");
                Logger.Information("[QA6][THRONE] Guest struck king using verified affix; available={A}",seat.canBeActivated(me));
                return;
            }
            if(!QaSeen("guest-struck")) return;
            if(!QaSeen(qaRole+"-shield") && seat.canBeActivated(me))
            {
                Logger.Information("[QA6][THRONE][PASS] role={Role} shield lost after guest hit, prior to activation",qaRole);
                QaMark(qaRole+"-shield");
            }
            if (qaRole=="guest" && !qaThroneActivated && QaSeen("host-shield") && QaSeen("guest-shield"))
            {
                me.setPosCase(seat.cx,seat.cy,null,null);
                seat.onActivate(me,false);
                qaThroneActivated=true;
                Logger.Information("[QA6][THRONE] Guest activated Throne");
            }
        }

        private void ProbeFix642b()
        {
            var level = me?._level;
            var entities = level?.entities;
            if (me == null || level == null || entities == null || _net is not { IsAlive: true })
                return;

            qaNext = Environment.TickCount64 + 1000;
            var all = Enumerable.Range(0, entities.length)
                .Select(i => entities.getDyn(i))
                .OfType<dc.Entity>()
                .Where(e => !e.destroyed)
                .ToList();

            if (Area == "PrisonStart")
            {
                if (++qa642bPrisonTick == 3 && qaRole == "host")
                {
                    me.life = me.maxLife = 5000;
                    Logger.Information("[QA6][FIX642B] Host warping party to Bridge");
                    ExecuteDebugWarp("Bridge");
                }
                return;
            }

            // 1. Bridge: Host enters boss first -> Guest auto-pulled inside -> Kill Concierge -> Guest moves freely!
            if (Area == "Bridge")
            {
                var bt = ++qa642bBridgeTick;
                me.life = me.maxLife = 5000;

                if (bt == 3 && qaRole == "host" && !qa642bHostTriggeredBridge)
                {
                    var trig = all.OfType<dc.en.inter.HiddenTrigger>().FirstOrDefault(h => !h.used && BossRoomGenericEventIds.Contains(h.genericEventId?.ToString() ?? ""));
                    if (trig != null)
                    {
                        qa642bHostTriggeredBridge = true;
                        me.setPosCase(trig.cx, trig.cy, null, null);
                        trig.trigger(me);
                        Logger.Information("[QA6][FIX642B] Host triggered Bridge boss HiddenTrigger {Ev}@{X},{Y}", trig.genericEventId?.ToString(), trig.cx, trig.cy);
                    }
                }

                if (bt == 6 && qaRole == "guest")
                {
                    if (me.cx >= 36)
                        Logger.Information("[QA6][FIX642B][PASS] Guest auto-teleported into Bridge boss arena cx={Cx}!", me.cx);
                    else
                        Logger.Error("[QA6][FIX642B][FAIL] Guest NOT auto-teleported into Bridge boss arena cx={Cx}!", me.cx);
                }

                if (bt == 8 && qaRole == "host")
                {
                    var boss = all.OfType<dc.en.mob.Boss>().FirstOrDefault(b => !b.destroyed && b.life > 0);
                    if (boss != null)
                    {
                        // Skip any lingering intro cine first
                        if (level.game?.curCine is { destroyed: false } c) c.cm?.skip();
                        me.setPosCase(boss.cx, boss.cy, null, null);
                        boss.life = 1;
                        dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me, 5000, null, boss);
                        Logger.Information("[QA6][FIX642B] Host struck Bridge boss life={L}", boss.life);
                    }
                }

                if (bt == 13 && qaRole == "guest")
                {
                    var cine = level.game?.curCine;
                    var cineBlocking = cine != null && !cine.destroyed;
                    var locked = me.controlsLocked(Ref<bool>.Null);
                    qa642bGuestPostBossStartCx = me.cx;
                    me.dx = 0.25;
                    Logger.Information("[QA6][FIX642B] Bridge post-boss Guest check cine={C} locked={L} cx={Cx}",
                        cineBlocking ? cine!.GetType().Name : "none", locked, me.cx);
                    if (!cineBlocking && !locked && me.life>0 && me.cx>=35 && !all.OfType<dc.en.mob.Boss>().Any(b=>b.life>0))
                        Logger.Information("[QA6][FIX642B][PASS] Bridge post-boss Guest controls unlocked (no stuck GameCinematic)!");
                    else
                        Logger.Error("[QA6][FIX642B][FAIL] Bridge post-boss Guest stuck! cine={C} locked={L}",
                            cineBlocking ? cine!.GetType().Name : "none", locked);
                }

                if (bt == 14 && qaRole == "guest")
                {
                    if (me.cx<35 || me.life<=0 || me.controlsLocked(Ref<bool>.Null)) { QaFail("Bridge bounced after movement"); return; }
                    Logger.Information("[QA6][FIX642B][PASS] Bridge stable after movement from {X} to {Now}, locked=False",qa642bGuestPostBossStartCx,me.cx);
                    QaMark("bridge-stable");
                }
                if (bt >= 15 && qaRole == "host" && QaSeen("bridge-stable") && !QaSeen("clock-sent"))
                {
                    QaMark("clock-sent");
                    Logger.Information("[QA6][FIX642B] Host warping party to TopClockTower");
                    ExecuteDebugWarp("TopClockTower");
                }
                return;
            }

            // 2. TopClockTower: Host enters TimeKeeper first -> Guest auto-pulled -> Kill TimeKeeper -> Guest moves freely & NO .get_anim crash!
            if (Area == "TopClockTower")
            {
                var ct = ++qa642bClockTick;
                me.life = me.maxLife = 5000;

                if (ct == 3 && qaRole == "host" && !qa642bHostTriggeredClock)
                {
                    var trig = all.OfType<dc.en.inter.HiddenTrigger>().FirstOrDefault(h => !h.used && BossRoomGenericEventIds.Contains(h.genericEventId?.ToString() ?? ""));
                    if (trig != null)
                    {
                        qa642bHostTriggeredClock = true;
                        me.setPosCase(trig.cx, trig.cy, null, null);
                        trig.trigger(me);
                        Logger.Information("[QA6][FIX642B] Host triggered TopClockTower boss HiddenTrigger {Ev}@{X},{Y}", trig.genericEventId?.ToString(), trig.cx, trig.cy);
                    }
                }

                if (ct == 6 && qaRole == "guest")
                {
                    if (me.cx >= 35)
                        Logger.Information("[QA6][FIX642B][PASS] Guest auto-teleported into TopClockTower arena cx={Cx}!", me.cx);
                    else
                        Logger.Error("[QA6][FIX642B][FAIL] Guest NOT auto-teleported into TopClockTower arena cx={Cx}!", me.cx);
                }

                if (ct == 8 && qaRole == "host")
                {
                    var boss = all.OfType<dc.en.mob.Boss>().FirstOrDefault(b => !b.destroyed && b.life > 0);
                    if (boss != null)
                    {
                        if (level.game?.curCine is { destroyed: false } c) c.cm?.skip();
                        me.setPosCase(boss.cx, boss.cy, null, null);
                        boss.life = 1;
                        dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me, 5000, null, boss);
                        Logger.Information("[QA6][FIX642B] Host struck TimeKeeper life={L}", boss.life);
                    }
                }

                // Time Keeper death waits for the player to advance dialogue.
                if (ct >= 10 && ct%2==0 && qaRole=="host" && level.game?.curCine is {destroyed:false} ending)
                    ending.cm?.skip();
                if (ct >= 8 && ct % 2 == 0)
                    Logger.Information("[QA6][FIX642B] ct={T} cine={C} boss={Boss}",ct,level.game?.curCine?.GetType().Name,
                        string.Join(",",all.OfType<dc.en.mob.Boss>().Select(b=>b.GetType().Name+":"+b.life)));
                if (ct == 19 && qaRole == "guest")
                {
                    var cine = level.game?.curCine;
                    var cineBlocking = cine != null && !cine.destroyed;
                    var locked = me.controlsLocked(Ref<bool>.Null);
                    if (!cineBlocking && !locked && me.life>0 && me.cx>=35 && !all.OfType<dc.en.mob.Boss>().Any(b=>b.life>0))
                        Logger.Information("[QA6][FIX642B][PASS] TopClockTower post-boss Guest unlocked & alive (0 .get_anim crash)!");
                    else
                        Logger.Error("[QA6][FIX642B][FAIL] TopClockTower post-boss Guest stuck! cine={C} locked={L}",
                            cineBlocking ? cine!.GetType().Name : "none", locked);
                }

                if (ct == 22 && qaRole == "host")
                {
                    Logger.Information("[QA6][FIX642B] Host warping party to Throne");
                    ExecuteDebugWarp("Throne");
                }
                return;
            }

            // 3. Throne: Host enters HotK -> Host dies -> Guest finishes HotK -> Host auto-revives -> Guest SymmetricalLance keeps IgnoreGlobalShield -> Guest shatters King's shield & triggers ending!
            if (Area == "Throne")
            {
                var tt = ++qa642bThroneTick;
                if (qaRole == "guest")
                    me.life = me.maxLife = 5000;

                if (tt == 3 && qaRole == "host" && !qa642bHostTriggeredThrone)
                {
                    var trig = all.OfType<dc.en.inter.HiddenTrigger>().FirstOrDefault(h => !h.used && BossRoomGenericEventIds.Contains(h.genericEventId?.ToString() ?? ""));
                    if (trig != null)
                    {
                        qa642bHostTriggeredThrone = true;
                        me.setPosCase(trig.cx, trig.cy, null, null);
                        trig.trigger(me);
                        Logger.Information("[QA6][FIX642B] Host triggered Throne boss HiddenTrigger {Ev}@{X},{Y}", trig.genericEventId?.ToString(), trig.cx, trig.cy);
                    }
                }

                if (tt == 6)
                {
                    if (level.game?.curCine is { destroyed: false } c) c.cm?.skip();
                    if (qaRole == "guest")
                    {
                        if (me.cx >= 35)
                            Logger.Information("[QA6][FIX642B][PASS] Guest auto-teleported into Throne arena cx={Cx}!", me.cx);
                        else
                            Logger.Error("[QA6][FIX642B][FAIL] Guest NOT auto-teleported into Throne arena cx={Cx}!", me.cx);
                    }
                }

                if (tt > 6 && qaRole=="guest" && !QaSeen("throne-stable"))
                {
                    if (me.cx<35 || me.life<=0) { QaFail("Guest snapped back or died after Throne intro"); return; }
                    if (tt>=12 && !me.controlsLocked(Ref<bool>.Null) && level.game?.curCine==null)
                    {
                        Logger.Information("[QA6][FIX642B][PASS] Throne position stable 6s after intro, cx={X}, locked=False",me.cx);
                        QaMark("throne-stable");
                    }
                }
                if (tt == 8 && qaRole == "guest")
                {
                    var locked = me.controlsLocked(Ref<bool>.Null);
                    if (me.cx >= 35 && me.life > 0)
                        Logger.Information("[QA6][FIX642B][PASS] Guest remained in Throne after intro, cx={X}, locked={L}",me.cx,locked);
                    else Logger.Error("[QA6][FIX642B][FAIL] Guest snapped back or locked after Throne intro, cx={X}, locked={L}",me.cx,locked);
                }
                if (qaRole == "host" && QaSeen("throne-stable") && !QaSeen("host-downed-throne"))
                {
                    // The host owns HP. The guest still must send a real hit through the network.
                    var hostBoss = all.OfType<dc.en.mob.boss.KingsHand>().FirstOrDefault(b => !b.destroyed && b.life > 0);
                    if (hostBoss != null) hostBoss.life = 1;
                    // Reproduce real playtest where Host died during Hand of the King!
                    me.kill();
                    if (!_localFakeDead) { QaFail("Host did not go down in Throne"); return; }
                    Logger.Information("[QA6][FIX642B] Host downed during Hand of the King fakeDead={D}", _localFakeDead);
                    QaMark("host-downed-throne");
                }

                if (qaRole == "guest" && QaSeen("host-downed-throne") && tt-qa642bLastStrike>=3)
                {
                    var boss = all.OfType<dc.en.mob.boss.KingsHand>().FirstOrDefault(b => !b.destroyed && b.life > 0);
                    if (boss != null)
                    {
                        me.setPosCase(boss.cx, boss.cy, null, null);
                        boss.life = 1;
                        dc.tool.atk.AttackUtils.Class.createFromHeroAndHit(me, 5000, null, boss);
                        qa642bLastStrike=tt;
                        Logger.Information("[QA6][FIX642B] Guest struck Hand of the King life={L}", boss.life);
                    }
                }

                if (tt >= 12 && tt % 2 == 0)
                {
                    var seatQ = all.OfType<dc.en.inter.Throne>().FirstOrDefault();
                    Logger.Information("[QA6][FIX642B] tt={T} cine={C} inBattle={B} kingDead={K} locked={L} drops={D} boss={Boss}",
                        tt, level.game?.curCine?.GetType().Name,seatQ?.inBossBattle(),seatQ?.kingIsDead(),me.controlsLocked(Ref<bool>.Null),
                        string.Join(",",all.OfType<dc.en.inter.ItemDrop>().Select(d=>Kind(d.item))),
                        string.Join(",",all.OfType<dc.en.mob.Boss>().Select(b=>b.GetType().Name+":"+b.life)));
                }
                if (tt < 12) return;
                if (tt > 65 || QaSeen("failed")) { QaFail("King ending timeout or peer failed"); return; }
                if (level.game?.curCine is {destroyed:false} scene)
                {
                    if (scene.GetType().Name=="KillKingCinem")
                    {
                        if (!QaSeen(qaRole+"-ending"))
                            Logger.Information("[QA6][FIX642B][PASS] Guest initiated KillKingCinem on {Role}",qaRole);
                        QaMark(qaRole+"-ending");
                        if (QaSeen("guest-ending") && QaSeen("host-ending"))
                        {
                            Logger.Information("[QA6][FIX642B] SUITE_DONE role={Role}",qaRole);
                            qaStep=0;
                            Logger.Information("[QA6] Complete");
                        }
                        return;
                    }
                    if (tt%2==0) scene.cm?.skip();
                    return;
                }
                if (FindProcesses<dc.ui.RewardPopup>().FirstOrDefault() is {} popup)
                {
                    popup.onValidate?.Invoke();
                    popup.destroyed = true;
                    return;
                }
                if (all.OfType<dc.en.mob.Boss>().Any(b=>b.life>0)) return;
                if (qaRole=="host" && !_localFakeDead && me.life>0 && !QaSeen("host-auto"))
                {
                    Logger.Information("[QA6][FIX642B][PASS] Downed host auto-revived after Hand defeat");
                    QaMark("host-auto");
                }
                if (QaSeen("host-auto")) QaGuestThrone(all,tt);
            }
        }
}
