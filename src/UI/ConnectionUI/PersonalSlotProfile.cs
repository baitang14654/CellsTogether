using System.Security.Cryptography;
using System.Text.Json;
using dc;
using dc.haxe.ds;
using dc.hl.types;
using dc.tool;
using ModCore.Utilities;
using Serilog;
using IOFile=System.IO.File;
using IOPath=System.IO.Path;

namespace DeadCellsMultiplayerMod;

/// <summary>Personal progress earned as a guest survives joining a different world on the same local slot.</summary>
internal static class PersonalSlotProfile
{
    private sealed record Project(string Id,int Cells,bool Unlocked,bool New);
    private sealed record Profile(int Format,int Slot,string Base,Project[] Projects,string[] Permanent,
        Dictionary<int,int> Forge,string? Skin,string? Head);
    private static string PathForSlot(int slot)=>LobbySession.GetAbsoluteSavePath($"MSave/user_{slot}.personal.json");
    private static bool ValidId(string? id)=>id is {Length:>0 and <=128} && !id.Any(char.IsControl);

    // Tie the overlay to the exact underlying local slot, not to a process-global catalog.
    // A new explicit import, replacement/deletion, or host save cannot resurrect an old overlay.
    private static string? Baseline(int slot)
    {
        var path=LobbySession.GetAbsoluteSavePath(LobbySession.GetMultiplayerSaveRelativeFilePath(slot));
        var file=new FileInfo(path);
        if (!file.Exists) return "empty";
        if (file.Length is <64 or >33554432) return null;
        byte[] bytes=IOFile.ReadAllBytes(path);
        return SaveIdentity.IsNative(bytes)?Convert.ToHexString(SHA256.HashData(bytes)):null;
    }

    internal static void Write(int slot,User user)
    {
        if (LobbySession.NetRef is not {IsHost:false} || user.itemMeta is not {} meta ||
            slot!=LobbySession.ResolveSaveSlotNumber(null)) return;
        try
        {
            var fingerprint=Baseline(slot);
            if(fingerprint==null) return;
            var projects=new List<Project>();
            var unlocked=new List<string>();
            var forge=new Dictionary<int,int>();
            var progress=meta.itemProgress;
            var permanent=meta.permanentItems;
            var nativeForge=meta.forgeInvestedCells;
            if(progress?.length>4096 || permanent?.length>4096) return;
            for(int i=0;progress!=null && i<progress.length;i++)
                if(progress.getDyn(i) is ItemProgress row && ValidId(row.itemId?.ToString()))
                    projects.Add(new(row.itemId!.ToString(),row.investedCells,row.unlocked,row.isNew));
            for(int i=0;permanent!=null && i<permanent.length;i++)
            {
                string? id=((object?)permanent.getDyn(i))?.ToString();
                if (ValidId(id)) unlocked.Add(id!);
            }
            var keys=nativeForge?.keys();
            while(keys!=null && keys.hasNext() && forge.Count<128)
            {
                var tier=keys.next();
                if(nativeForge!.get(tier) is int cells) forge[tier]=cells;
            }
            var data=JsonSerializer.SerializeToUtf8Bytes(new Profile(1,slot,fingerprint,projects.ToArray(),
                unlocked.ToArray(),forge,user.heroSkin?.ToString(),user.heroHeadSkin?.ToString()));
            var dst=PathForSlot(slot);
            System.IO.Directory.CreateDirectory(IOPath.GetDirectoryName(dst)!);
            var tmp=dst+"."+Environment.ProcessId+".tmp";
            IOFile.WriteAllBytes(tmp,data);
            IOFile.Move(tmp,dst,true);
        }
        catch(Exception ex) { Log.Warning(ex,"[Together][Save] Could not store private Collector progress slot={Slot}",slot); }
    }

    internal static User Apply(int slot,User? original)
    {
        try
        {
            var path=PathForSlot(slot);
            var info=new FileInfo(path);
            if (!info.Exists || info.Length is <10 or >524288 || Baseline(slot) is not {} expected) return original!;
            var profile=JsonSerializer.Deserialize<Profile>(IOFile.ReadAllBytes(path));
            if(profile is not {Format:1,Projects:{Length:<=4096},Permanent:{Length:<=4096},Forge:{Count:<=128}} ||
                profile.Slot!=slot || profile.Base!=expected ||
                profile.Projects.Any(p=>p==null || !ValidId(p.Id) || p.Cells is < -2 or >100000000) ||
                profile.Permanent.Any(s=>!ValidId(s))) return original!;

            var user=original??new User();
            var meta=user.itemMeta??new ItemMetaManager(user);
            var rows=ArrayUtils.CreateDyn();
            var runes=ArrayUtils.CreateDyn();
            var forge=new IntMap();
            foreach(var p in profile.Projects)
                rows.array.pushDyn(new ItemProgress(p.Id.AsHaxeString()) { investedCells=p.Cells,unlocked=p.Unlocked,isNew=p.New });
            foreach(var id in profile.Permanent) runes.array.pushDyn(id.AsHaxeString());
            foreach(var (tier,cells) in profile.Forge) forge.set(tier,cells);
            meta.itemProgress=(ArrayObj)rows.array;
            meta.permanentItems=(ArrayObj)runes.array;
            meta.forgeInvestedCells=forge;
            meta._user=user;
            user.itemMeta=meta;
            if(ValidId(profile.Skin)) user.heroSkin=profile.Skin!.AsHaxeString();
            user.heroHeadSkin=ValidId(profile.Head)?profile.Head!.AsHaxeString():null!;
            Log.Information("[Together][Save] Loaded personal Collector profile from local slot {Slot}",slot);
            return user;
        }
        catch(Exception ex) { Log.Warning(ex,"[Together][Save] Private profile left untouched slot={Slot}",slot);return original!; }
    }
}
