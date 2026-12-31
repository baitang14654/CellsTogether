namespace DeadCellsMultiplayerMod;

// The default v35 profile maps R twice. Action 6 requires no native focus,
// and action 34 swaps backpack weapons only inside ui.pause.DefaultPause.
// The caller clears prompts and rejects presses while a menu is active.
internal readonly record struct RescueBinding(int Key,int? Focus)
{
    internal const int DefaultKey='R';
    // Plain letters only. F5-F8, camera cycle, wheel, chat and menu keys stay reserved.
    private const string Alternates="VHBJKUON";

    internal static uint Occupy(uint occupied,int action,int code)
    {
        if(code is <'A' or >'Z' || code==DefaultKey && action is 6 or 34)return occupied;
        return occupied | (1u<<(code-'A'));
    }

    internal static RescueBinding Choose(int? focus,uint occupied)
    {
        bool Available(int key)=>(occupied&(1u<<(key-'A')))==0;
        if(!focus.HasValue && Available(DefaultKey))return new(DefaultKey,null);
        foreach(char c in Alternates)
            if(Available(c))return new(c,focus);
        return new(-1,focus);
    }

    // A native interaction consumes only the matching input frame and key.
    internal bool Consumed(int? nativeFrame,int current) => Key==DefaultKey && nativeFrame==current;

    internal bool Armed(RescueBinding displayed)=>Key>0 && this==displayed;
    internal string Label(string hint)=>Key>0 ? $"[{(char)Key}]  {hint}" :
        Key<0 ? $"无空闲救援键  ·  {hint}" : hint;
}
