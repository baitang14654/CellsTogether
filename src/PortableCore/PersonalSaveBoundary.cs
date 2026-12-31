using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace DeadCellsMultiplayerMod;

/// <summary>Local storage provenance. Neither a peer's slot number nor its unlocks are inputs.</summary>
internal static class PersonalSaveBoundary
{
    internal static bool IsLegacyProgressAction(string action) =>
        action is "book" or "lore" or "rune" or "invest" or "receipt";

    internal static bool IsGuestRunActive(bool inActualRun,bool roleIsClient,bool liveClientNet,
        bool disconnectCountdownActive,bool liveBorrowedGuestGame)=>
        disconnectCountdownActive || liveBorrowedGuestGame || (inActualRun && (roleIsClient || liveClientNet));

    internal static bool CanReleaseGuestAtTitle(bool clientEntry,bool attached,bool liveGame,bool leaving,bool scoped)=>
        clientEntry && !attached && !liveGame && !leaving && !scoped;

    internal static bool CanWriteNativeSlot(int number,bool direct,bool listing,int? bound,
        bool readOnly,bool scopedClient,bool guestInRun) =>
        number is >=0 and <=255 && (direct || !listing) && !guestInRun && !readOnly &&
        !scopedClient && (bound==null || bound==number);

    internal static int ResolveSlot(int? requested, int? localSelection, string? processSlot, int? nativeSlot)
    {
        if (requested is >=0 and <=255) return requested.Value;
        if (localSelection is >=0 and <=255) return localSelection.Value;
        if (int.TryParse(processSlot, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) &&
            parsed is >=0 and <=255) return parsed;
        return nativeSlot is >=0 and <=255 ? nativeSlot.Value : 0;
    }

    internal static string WorldHash(string world) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(world)))[..32];

    internal static string CheckpointPath(int slot,string world) =>
        FormattableString.Invariant($"MSave/guest_{slot}_{WorldHash(world)}.bin");

    internal static string Seal(int slot,string world,ReadOnlySpan<byte> nativeBytes) =>
        FormattableString.Invariant($"CT-LOCAL-1|{slot}|{WorldHash(world)}|{Convert.ToHexString(SHA256.HashData(nativeBytes))}");

    internal static string SealRun(int slot,string world,int runSeed,ReadOnlySpan<byte> nativeBytes) =>
        FormattableString.Invariant($"CT-LOCAL-2|{slot}|{runSeed}|{WorldHash(world)}|{Convert.ToHexString(SHA256.HashData(nativeBytes))}");

    internal static bool IsCheckpoint(int slot,string world,ReadOnlySpan<byte> nativeBytes,string metadata,int? exactRunSeed=null)
    {
        if (metadata.Length is <110 or >145 || !SaveIdentity.IsNative(nativeBytes)) return false;
        if (metadata.StartsWith("CT-LOCAL-1|",StringComparison.Ordinal))
            return exactRunSeed==null && string.Equals(Seal(slot,world,nativeBytes),metadata,StringComparison.Ordinal);
        var fields=metadata.Split('|');
        return fields.Length==5 && fields[0]=="CT-LOCAL-2" &&
            int.TryParse(fields[2],NumberStyles.None,CultureInfo.InvariantCulture,out int seed) && seed>0 &&
            (exactRunSeed==null || seed==exactRunSeed) &&
            string.Equals(SealRun(slot,world,seed,nativeBytes),metadata,StringComparison.Ordinal);
    }
}


// Save.listSlots only sees native .dat files. A guest-only profile can
// occupy a co-op slot even when the native window reports exists=false.
internal sealed record MultiplayerSlotFiles(int Slot,string Folder,string Live)
{
    internal static MultiplayerSlotFiles? Find(string saveRoot,int slot)
    {
        if(slot is <0 or >255)return null;
        var folder=Path.GetFullPath(Path.Combine(saveRoot,"MSave"));
        var native=Path.Combine(folder,$"user_{slot}.dat");
        var personal=Path.Combine(folder,$"user_{slot}.personal.json");
        if(File.Exists(native))return new(slot,folder,native);
        return File.Exists(personal)?new(slot,folder,personal):null;
    }

    // Only move the selected slot's known files, with no wildcard matching.
    // Move the live record first. A failed move must leave its sidecars alone.
    internal void Archive()
    {
        var destination=Path.Combine(Folder,"BeforeSlotDelete",$"{Slot}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(destination);
        var moved=new List<(string Source,string Backup)>();
        void Move(string source)
        {
            var target=Path.Combine(destination,Path.GetFileName(source));
            File.Move(source,target);
            moved.Add((source,target));
        }
        try
        {
            Move(Live);
            foreach(var name in new[]{$"user_{Slot}.personal.json",$"user_{Slot}.coop.json",
                $"user_{Slot}.modded.json",$"player_states_{Slot}.json",$"room_{Slot}.json",
                $"user_{Slot}.dat.bak",$"user_{Slot}.dat.bak2",$"launch_guard_{Slot}.txt"})
            {
                var source=Path.Combine(Folder,name);
                if(source!=Live && File.Exists(source))Move(source);
            }
        }
        catch
        {
            for(int i=moved.Count-1;i>=0;i--)File.Move(moved[i].Backup,moved[i].Source);
            throw;
        }
    }
}

// A deferred affirmative belongs to one exact selection and storage root.
internal sealed class ConfirmedSlotRemoval(int slot,string liveFile)
{
    private int finished;
    private readonly string actualLive=Path.GetFullPath(liveFile);
    internal void Cancel(Action? originalCancel)
    {
        if(Interlocked.Exchange(ref finished,1)==0)originalCancel?.Invoke();
    }
    internal void Accept(int? currentSlot,string? currentLive,Action originalYes,Action? originalCancel,Action archive)
    {
        if(Interlocked.Exchange(ref finished,1)!=0)return;
        if(slot is <0 or >255 || currentSlot!=slot || currentLive==null ||
            !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(currentLive),actualLive))
        {
            originalCancel?.Invoke();return;
        }
        var existed=File.Exists(actualLive);
        originalYes();
        if(existed && !File.Exists(actualLive))archive();
    }
}
