using dc;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using System.Runtime.InteropServices;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed record NativeSlot(int Number,string Root,NetRole Role,bool ReadOnly=false);
    [ThreadStatic] private static NativeSlot? nativeSlot;
    private static (User Person,NativeSlot Slot)? liveSaveSlot;
    private static User? blankNativeUser;
    internal static int? ScopedMultiplayerSlot=>nativeSlot?.Number;

    private static NativeSlot SelectedNativeSlot(NetRole role) =>
        new(LobbySession.ResolveSaveSlotNumber(null),LobbySession.GetSaveRootPath(),role);

    internal static User? ReadSelectedHostCoopUser()
    {
        if(LobbySession.CurrentRole!=NetRole.Host)return null;
        var selected=SelectedNativeSlot(NetRole.Host) with {ReadOnly=true};
        if(!File.Exists(Path.Combine(selected.Root,NativeSlotName(selected.Number))))return null;
        var prior=nativeSlot;
        nativeSlot=selected;
        try{return dc.tool.Save.Class.tryLoad.Invoke();}
        finally{nativeSlot=prior;}
    }

    private static string NativeSlotName(int number)=>$"MSave/user_{number}.dat";

    private static bool TryNativeSavePath(string? key,out string path,out bool writeAllowed)
    {
        path="";
        writeAllowed=true;
        if (string.IsNullOrWhiteSpace(key)) return false;
        string name=key.Replace('\\','/');
        var scoped=nativeSlot;
        bool direct=name.StartsWith("MSave/user_",StringComparison.OrdinalIgnoreCase);
        bool listing=LobbySession._multiplayerSaveMenuKind==LobbySession.MultiplayerSaveMenuKind.MultiplayerSlots;
        if (!direct && ((!listing && scoped==null) || !name.StartsWith("user_",StringComparison.OrdinalIgnoreCase))) return false;
        int start=direct?11:5;
        int dot=name.IndexOf('.',start);
        if (dot<start+1 || !int.TryParse(name.AsSpan(start,dot-start),out var number) || number is <0 or >255)
            return false;
        string ext=name[dot..].ToLowerInvariant();
        if (ext is not (".dat" or ".modded.json")) return false;
        // Bare names only occur on native paths that bypass a function-level fileName hook.
        // Never let such a path fall through into a different single-player slot.
        if (!direct && scoped!=null) number=scoped.Number;
        string root=scoped?.Root??LobbySession.GetSaveRootPath();
        path=Path.Combine(root,"MSave",$"user_{number}{ext}");
        writeAllowed=PersonalSaveBoundary.CanWriteNativeSlot(number,direct,listing,scoped?.Number,
            scoped?.ReadOnly==true,scoped?.Role==NetRole.Client,
            PersonalSaveBoundary.IsGuestRunActive(
                LobbySession._inActualRun,
                LobbySession.CurrentRole==NetRole.Client,
                LobbySession.NetRef is {IsAlive:true,IsHost:false},
                LobbySession._hostDisconnectCountdownActive,
                IsBorrowedGuestRunLive()));
        return true;
    }

    internal static bool CanRemoveMultiplayerSlot(int slot) =>
        !LobbySession._inActualRun &&
        LobbySession._multiplayerSaveMenuKind==LobbySession.MultiplayerSaveMenuKind.MultiplayerSlots &&
        TryNativeSavePath(NativeSlotName(slot),out var path,out var allowed) && allowed &&
        string.Equals(Path.GetFullPath(path),LobbySession.GetMultiplayerSaveLivePath(slot),StringComparison.OrdinalIgnoreCase);

    private static dc.haxe.io.Bytes NativeSaveBytes(byte[] value)
    {
        var data=dc.haxe.io.Bytes.Class.alloc(value.Length);
        Marshal.Copy(value,0,data.b,value.Length);
        return data;
    }

    private void InstallNativeSlotFiles()
    {
        dc.tool.Hook__File.saveBytes += (orig,key,data) =>
        {
            if (!TryNativeSavePath(key?.ToString(),out string path,out bool writeAllowed))
            { orig(key,data);return; }
            if (!writeAllowed || data==null || data.length is <0 or >33554432) return;
            try
            {
                var value=new byte[data.length];
                Marshal.Copy(data.b,value,0,value.Length);
                if (path.EndsWith(".dat",StringComparison.OrdinalIgnoreCase) && !SaveIdentity.IsNative(value)) return;
#if TOGETHER_QA
                if(GjOmitPostImage(path))return;
#endif
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var tmp=path+"."+Environment.ProcessId+"."+Guid.NewGuid().ToString("N")+".tmp";
                try
                {
                    File.WriteAllBytes(tmp,value);
                    File.Move(tmp,path,true);
                    activeTradeWrite?.Replaced(Path.GetFullPath(path));
                }
                finally { if(File.Exists(tmp)) File.Delete(tmp); }
            }
            catch (IOException ex) { Logger.Warning("[Together][Save] Native co-op save failed: {Reason}",ex.Message); }
            catch (UnauthorizedAccessException ex) { Logger.Warning("[Together][Save] Native co-op save failed: {Reason}",ex.Message); }
        };
        dc.tool.Hook__File.delete += (orig,key) =>
        {
            if (!TryNativeSavePath(key?.ToString(),out string path,out bool writeAllowed))
            { orig(key);return; }
            if (!writeAllowed || !File.Exists(path)) return;
            // The vanilla delete button still clears the selected item, while allowing recovery.
            try { File.Move(path,path+"."+DateTime.UtcNow.Ticks+".removed",false); }
            catch (IOException ex) { Logger.Warning("[Together][Save] Native co-op archive failed: {Reason}",ex.Message); }
            catch (UnauthorizedAccessException ex) { Logger.Warning("[Together][Save] Native co-op archive failed: {Reason}",ex.Message); }
        };
    }
}
