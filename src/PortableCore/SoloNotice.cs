namespace DeadCellsMultiplayerMod;

// Self-rescue grants live elsewhere. A notice describes only an otherwise
// eligible split floor, its confirmed wallet and the current hold.
internal enum SoloNoticeKind { Hidden, Ready, Release, Pending, Short, Used }

internal readonly record struct SoloNotice(SoloNoticeKind Kind,int Wallet,int Cost)
{
    internal static SoloNotice Describe(SoloRescue ticket,bool used,bool pending,bool released)
    {
        if(ticket.ActorEpoch<=0 || ticket.Seat<=0 || ticket.Down<=0 ||
           ticket.Wallet is <0 or >100_000_000)return default;
        if(used)return new(SoloNoticeKind.Used,ticket.Wallet,0);
        if(ticket.Wallet<SoloRescue.Minimum)return new(SoloNoticeKind.Short,ticket.Wallet,0);
        return new(pending?SoloNoticeKind.Pending:released?SoloNoticeKind.Ready:SoloNoticeKind.Release,
            ticket.Wallet,ticket.Price);
    }

    internal string Action => Kind switch
    {
        SoloNoticeKind.Ready => $"长按 [{(char)RescueBinding.DefaultKey}] 两秒自救",
        SoloNoticeKind.Release => $"先松开 [{(char)RescueBinding.DefaultKey}]",
        SoloNoticeKind.Pending => "正在确认自救…",
        SoloNoticeKind.Used => "本图已使用自救",
        SoloNoticeKind.Short => $"自救还差 {SoloRescue.Minimum-Wallet} 金币",
        _ => ""
    };

    internal string Note => Kind switch
    {
        SoloNoticeKind.Used or SoloNoticeKind.Short => "等待队友救援",
        SoloNoticeKind.Hidden => "",
        _ => $"本图限一次  ·  自救后剩 {Wallet-Cost} 金币"
    };

    internal int Accent => Kind switch
    {
        SoloNoticeKind.Pending => 0x83E7E0,
        SoloNoticeKind.Used or SoloNoticeKind.Short => 0xFF9389,
        _ => 0xFFDA86
    };

    internal double Fraction(long from,long now)=>Kind switch
    {
        SoloNoticeKind.Pending => 1,
        SoloNoticeKind.Ready when from>0 && now>from => Math.Min(1,(now-from)/(double)SoloRescue.HoldMs),
        _ => 0
    };
}
