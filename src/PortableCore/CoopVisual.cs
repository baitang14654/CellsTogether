namespace DeadCellsMultiplayerMod;

// Object zero is the hero's rendered pose. Positive ids belong to this sender only.
internal readonly record struct CoopVisual(int Id, int Library, string Group, int Frame,
    int X, int Y, int ScaleX, int ScaleY, int Angle, string Icon,int Layer=8,int PivotX=50,int PivotY=100)
{
    public string BaseWire => FormattableString.Invariant($"{Id}|{Library}|{Group}|{Frame}|{X}|{Y}|{ScaleX}|{ScaleY}|{Angle}|{Icon}");
    public string Wire => (Layer,PivotX,PivotY)==(8,50,100)?BaseWire:
        FormattableString.Invariant($"{BaseWire}|{Layer}|{PivotX}|{PivotY}");
    private static bool Token(string text) => text.Length <= 120 &&
        text.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ' ' or '/');

    public static bool Read(string[] p,out CoopVisual value)
    {
        value = default;
        int layer=8,px=50,py=100;
        if (p.Length is not (13 or 16) ||
            p.Length==16 && (!int.TryParse(p[13],out layer) || layer is <5 or >15 ||
                !int.TryParse(p[14],out px) || px is <0 or >100 ||
                !int.TryParse(p[15],out py) || py is <0 or >100) || !int.TryParse(p[3],out int id) || id is <0 or >10000000 ||
            !int.TryParse(p[4],out int lib) || lib is <0 or >5 || !Token(p[5]) || !Token(p[12]) ||
            !int.TryParse(p[6],out int frame) || frame is <0 or >4095 ||
            !int.TryParse(p[7],out int x) || x is < -50000 or >1000000 ||
            !int.TryParse(p[8],out int y) || y is < -50000 or >1000000 ||
            !int.TryParse(p[9],out int sx) || sx is < -800 or >800 ||
            !int.TryParse(p[10],out int sy) || sy is < -800 or >800 ||
            !int.TryParse(p[11],out int angle) || angle is < -6300 or >6300 ||
            (id==0 && (lib!=0 || p[5].Length==0))) return false;
        value = new(id,lib,p[5],frame,x,y,sx,sy,angle,p[12],layer,px,py);
        return true;
    }
}
