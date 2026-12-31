using System.Text;

namespace DeadCellsMultiplayerMod;

// Keep an unfinished line as bytes. TCP can split a UTF-8 character,
// combine the end of a large map with a ping or deliver a byte at a time.
// Scan each byte once. The existing sender limit includes the newline.
internal sealed class TcpLines(int maximumBytes)
{
    private static readonly UTF8Encoding Utf8=new(false,true);
    private byte[] partial=[];
    private int used;

    internal bool Read(ReadOnlySpan<byte> input,ref int offset,out string line)
    {
        line="";
        var pending=input[offset..];
        int lf=pending.IndexOf((byte)'\n');
        int length=lf<0 ? pending.Length : lf;
        if(length>=maximumBytes-used)
            throw new InvalidDataException($"Protocol line exceeds {maximumBytes} bytes.");

        if(lf<0 || used>0)
        {
            if(partial.Length<used+length)
                Array.Resize(ref partial,Math.Min(maximumBytes,Math.Max(used+length,Math.Max(256,partial.Length*2))));
            pending[..length].CopyTo(partial.AsSpan(used));
            used+=length;
            if(lf<0){offset=input.Length;return false;}
            line=Utf8.GetString(partial,0,used).Trim();
            used=0;
            if(partial.Length>65536)partial=[];
        }
        else line=Utf8.GetString(pending[..length]).Trim();
        offset+=length+1;
        return true;
    }
}
