using System.Buffers.Binary;
using System.Text;
using System.IO.Compression;
using StbImageSharp;

namespace DeadCellsMultiplayerMod;

// Local assets only. Chat transports the ordinary text :name:. No incoming
// string is ever joined to a path, passed as image data, or used as a URL.
internal sealed record ChatEmote(string Token, int Width, int Height, byte[] Pixels);

internal static class EmotePack
{
    internal const int Slots = 8;
    internal const int MaxSide = 128, MaxBytes = 128 * 1024;
    internal static bool ValidName(string name)
    {
        int n = 0;
        foreach(var c in name.EnumerateRunes())
            if (++n>12 || !Rune.IsLetterOrDigit(c) && c.Value is not ('-' or '_')) return false;
        return n>0;
    }

    // One optional reaction at the end of a normal line. Missing assets
    // leave both the sent message and history completely readable.
    internal static string? Suffix(string line)
    {
        if(line.Length<3 || line[^1]!=':')return null;
        int index = line.LastIndexOf(':',line.Length-2);
        if(index<0 || index!=0 && !char.IsWhiteSpace(line[index-1]) && line[index-1]!='：')return null;
        return ValidName(line[(index+1)..^1]) ? line[index..] : null;
    }

    internal static string Insert(string draft,string token)
    {
        string line=draft.TrimEnd();
        if(Suffix(line) is {} previous)line=line[..^previous.Length].TrimEnd();
        string result=line.Length==0?token:line+" "+token;
        return result.Length<=80?result:draft;
    }

    private static bool Header(ReadOnlySpan<byte> png,out int width,out int height)
    {
        width=height=0;
        if(png.Length is <57 or >MaxBytes ||
            !png[..8].SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}) ||
            BinaryPrimitives.ReadUInt32BigEndian(png[8..])!=13 || !png.Slice(12,4).SequenceEqual("IHDR"u8))return false;
        width=BinaryPrimitives.ReadInt32BigEndian(png[16..]);
        height=BinaryPrimitives.ReadInt32BigEndian(png[20..]);
        return width is >=1 and <=MaxSide && height is >=1 and <=MaxSide &&
            (png[24]==8 || png[24] is 1 or 2 or 4 && png[25] is 0 or 3) && png[25] is 0 or 2 or 3 or 4 or 6 &&
            png[26]==0 && png[27]==0 && png[28]==0 && png.Slice(png.Length-8,4).SequenceEqual("IEND"u8);
    }

    // Bound the inflated data too. Some decoders accept surplus scanlines
    // or allocate space for them before checking the requested dimensions.
    private static bool ValidRows(ReadOnlySpan<byte> png,int width,int height)
    {
        int channels=png[25] switch { 0 or 3=>1, 2=>3, 4=>2, _=>4 };
        int stride=1+(width*channels*png[24]+7)/8;
        using var compressed=new MemoryStream(png.Length);
        var remaining=png[33..];
        while(remaining.Length>=12)
        {
            int count=BinaryPrimitives.ReadInt32BigEndian(remaining);
            if(count<0 || count>remaining.Length-12)return false;
            var type=remaining.Slice(4,4);
            if(type.SequenceEqual("IHDR"u8) || type.SequenceEqual("acTL"u8))return false;
            if(type.SequenceEqual("IDAT"u8))compressed.Write(remaining.Slice(8,count));
            if(type.SequenceEqual("IEND"u8))
            {
                if(count!=0 || remaining.Length!=12 || compressed.Length==0)return false;
                compressed.Position=0;
                using var bytes=new ZLibStream(compressed,CompressionMode.Decompress);
                Span<byte> row=stackalloc byte[stride];
                for(int i=0;i<height;i++)
                {
                    bytes.ReadExactly(row);
                    if(row[0]>4)return false;
                }
                return bytes.ReadByte()==-1;
            }
            remaining=remaining[(12+count)..];
        }
        return false;
    }

    internal static ChatEmote? Decode(string name,byte[] png)
    {
        if(!ValidName(name) || !Header(png,out int w,out int h))return null;
        try
        {
            if(!ValidRows(png,w,h))return null;
            // DCCM already ships the decoder used by the mod loader.
            var image=ImageResult.FromMemory(png,ColorComponents.RedGreenBlueAlpha);
            return image.Width==w && image.Height==h && image.Data.Length==w*h*4
                ? new ChatEmote($":{name}:",w,h,image.Data) : null;
        }
        catch(Exception){return null;}
    }

    internal static Dictionary<string,ChatEmote> Load(string? directory)
    {
        var pack=new Dictionary<string,ChatEmote>(StringComparer.OrdinalIgnoreCase);
        if(string.IsNullOrEmpty(directory))return pack;
        try
        {
            var root=new DirectoryInfo(directory);
            if(!root.Exists || (root.Attributes & FileAttributes.ReparsePoint)!=0)return pack;
            foreach(var file in root.EnumerateFiles("*.png").Take(128).OrderBy(f=>f.Name,StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    string name=Path.GetFileNameWithoutExtension(file.Name);
                    if(!ValidName(name) || (file.Attributes & FileAttributes.ReparsePoint)!=0 ||
                        file.Length is <57 or >MaxBytes)continue;
                    using var stream=file.OpenRead();
                    if(stream.Length is <57 or >MaxBytes)continue;
                    byte[] data=new byte[(int)stream.Length];
                    stream.ReadExactly(data);
                    if(Decode(name,data) is {} item)pack.TryAdd(item.Token,item);
                    if(pack.Count==Slots)break;
                }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {}
            }
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException) {}
        return pack;
    }
}
