using System.IO.Compression;
using System.Security.Cryptography;

namespace DeadCellsMultiplayerMod;

internal static class SavedMapPacket
{
    public const int MaxSize=4*1024*1024;
    private const int MaxCompressed=700000;
    private static bool ValidRequest(string request,string area)=>
        Guid.TryParseExact(request,"N",out _) && NativeWorldRecipe.Name(area,64);
    public static string? Pack(string request,string area,int count,int seed,byte[] raw)
    {
        if(!ValidRequest(request,area) || raw.Length is <64 or >MaxSize || count is <1 or >64) return null;
        using var output=new MemoryStream();
        using(var compressor=new DeflateStream(output,CompressionLevel.Fastest,true)) compressor.Write(raw);
        if(output.Length>MaxCompressed) return null;
        return $"{request}|{area}|{count}|{seed}|{raw.Length}|{Convert.ToHexString(SHA256.HashData(raw))}|{Convert.ToBase64String(output.ToArray())}";
    }

    public static byte[]? Unpack(string packet,string request,string area,out int count,out int seed)
    {
        count=seed=0;
        if(packet.Length>950000 || !ValidRequest(request,area)) return null;
        var p=packet.Split('|',7);
        if(p.Length!=7 || p[0]!=request || p[1]!=area || !int.TryParse(p[2],out int maps) ||
            maps is <1 or >64 || !int.TryParse(p[3],out int mapSeed) || !int.TryParse(p[4],out int size) ||
            size is <64 or >MaxSize || p[5].Length!=64) return null;
        try
        {
            var compressed=Convert.FromBase64String(p[6]);
            if(compressed.Length is 0 or >MaxCompressed)return null;
            using var input=new DeflateStream(new MemoryStream(compressed),CompressionMode.Decompress);
            var raw=new byte[size];
            input.ReadExactly(raw);
            if(input.ReadByte()!=-1 || Convert.ToHexString(SHA256.HashData(raw))!=p[5])return null;
            count=maps;
            seed=mapSeed;
            return raw;
        }
        catch(Exception e) when(e is InvalidDataException or IOException or FormatException) { return null; }
    }
}
