using System.Security.Cryptography;

namespace DeadCellsMultiplayerMod;

internal static class SaveIdentity
{
    public static bool IsNative(ReadOnlySpan<byte> data) =>
        data.Length is >=64 and <=33554432 && data[0]==0xde && data[1]==0xad && data[2]==0xce && data[3]==0x11;

    public static bool IsGuestCheckpoint(ReadOnlySpan<byte> data,string checksum) =>
        IsNative(data) && checksum.Length==64 && Convert.ToHexString(SHA256.HashData(data))==checksum;

    // The same original run may be imported into different numbered slots.
    public static string ImportId(ReadOnlySpan<byte> data) =>
        "import_"+Convert.ToHexString(SHA256.HashData(data))[..32];
}
