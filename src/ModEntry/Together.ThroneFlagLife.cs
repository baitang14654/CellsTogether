using dc.en.inter;
using ModCore.Utilities;
namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed class StandardLink(StandardDrop drop,KingsHandBomb flag,int seq,int slot)
    {
        internal readonly StandardDrop Drop=drop;
        internal readonly KingsHandBomb Flag=flag;
        internal readonly ThroneFlagStamp Stamp=new(drop.Run,drop.Seat.Epoch,drop.Seat.World.Generation,drop.Id,seq,slot);
        internal readonly ThroneFlagLedger Ledger=new();
        internal readonly int Max=flag.maxLife,Uid=flag.__uid;
        internal int Revision,Value=flag.life,Claim,Support;
        internal readonly int From=BannerHeight(flag);
        internal double Waiting=-1;
        internal bool Firing,Done;
        internal bool Owner=>Drop.Replay==null;
    }
    private readonly List<StandardLink> standardLinks=[];
    private StandardLink? ActiveFlag(KingsHandBomb b)
    {
        foreach(var r in standardLinks)
            if(!r.Done && r.Uid==b.__uid && SameNativeProxy(r.Flag,b))return r;
        return null;
    }

    private bool CurrentFlag(StandardLink r)
    {
        var d=r.Drop;
        return d.Net==_net && d.Run==actorEpoch && d.Net.IsAlive && d.Net.DrivesCombat==r.Owner &&
            !d.Hand.destroyed && d.Hand.__uid==d.Uid && d.Hand.life>0 && r.Flag.__uid==r.Uid &&
            SameNativeProxy(r.Flag._level,d.Hand._level) && d.Hand._level.ftime-d.Start is >=0 and <1050 &&
            (r.Owner || d.Lease>0 && d.Net.MobLease(d.Seat.Owner)==d.Lease);
    }

    private bool RoutedFlag(StandardLink r)
    {
        var d=r.Drop;
        return CurrentFlag(r) && ThroneRoute(d.Net,d.Hand,Environment.TickCount64,out var id)==d.Seat && id==d.Id;
    }

    private static int BannerHeight(KingsHandBomb b)=>(int)Math.Round((b.cy+b.yr)*96);
    private static void PlaceBanner(StandardLink r,int y)
    {
        var b=r.Flag;
        if(BannerHeight(b)!=y)
            b.setPosPixel((r.Drop.Left+r.Drop.Columns[r.Stamp.Slot]+.5)*24,y*.25);
        b.dy=0;
    }

    private void PublishFlag(StandardLink r,int value,int support=0)
    {
        if(r.Done || !r.Owner || (value==0 && support==0) || value>r.Max || !RoutedFlag(r))return;
        var d=r.Drop;
        var n=d.Net;
        r.Done=value<0;
        if(value!=0)r.Value=value;
        else r.Support=Math.Max(0,support);
        string payload=r.Stamp.Encode(false,++r.Revision,value,value<0?BannerHeight(r.Flag):support);
        for(int peer=2;peer<=4;peer++)
            if(peer!=n.id && d.Seat.Contains(peer) && (!n.IsHost || ConfirmedSeatMember(n,d.Seat,peer)))
                n.SendTogetherTo(peer,payload);
#if TOGETHER_QA
        if(value==0){QaFlag(r,"support",support);return;}
        QaFlag(r,value switch
        {
            ThroneFlagStamp.Broken=>"break",ThroneFlagStamp.Exploded=>"burst",_=>"life"
        },value);
#endif
    }

    private void ReceiveFlag(NetNode n,int sender,string[] p)
    {
        if(p.Length is not (9 or 10) || n!=_net || !n.IsAlive || !n.HasRemote)return;
        foreach(var row in standardLinks)
        {
            var drop=row.Drop;
            var b=row.Flag;
            if(row.Done || b.destroyed || b.life<=0 ||
               !row.Stamp.Read(p,drop.Seat,actorEpoch,n.id,sender,n.DrivesCombat,out int rev,out int value,out int height) ||
               !RoutedFlag(row))continue;
            if(row.Owner)
            {
                if(row.Firing || !b._targetable || DownIndicator(sender) ||
                   n.IsHost && !ConfirmedSeatMember(n,drop.Seat,sender))return;
                int delta=row.Ledger.Claim(sender,rev,value,row.Max,b.life);
                if(delta==0)return;
#if TOGETHER_QA
                QaFlag(row,"accept",delta);
#endif
                // Entity.kill (#846) requires strictly positive life. Let
                // #24231 run once, including the native sound and shards.
                if(delta==b.life)b.kill();
                else
                {
                    b.life-=delta;
                    b.hitDistort=1;
                    PublishFlag(row,b.life);
                }
                return;
            }
            if(value<=0 && !ThroneFlagStamp.WithinDrop(height,row.From,b._level.map.hei))return;
            if(value==0)
            {
                if(!row.Ledger.Position(rev))return;
                row.Support=Math.Max(0,height);
                PlaceBanner(row,Math.Abs(height));
                // A fast owner can place the body before the replica hits
                // the floor. #24233 owns the permanent latch, @29698 dirt,
                // sound and camera bump. Never replay after native contact.
                if(height>0 && !b.cd.fastCheck.exists(1864368128))
                    b.onLand(Math.Max(0,(height-row.From)/96d));
#if TOGETHER_QA
                QaFlag(row,"support",height);
#endif
                return;
            }
            if(!row.Ledger.Follow(rev,value,row.Max))return;
            row.Value=value;
            if(value>0)
            {
                b.life=value;
                b.hitDistort=1;
#if TOGETHER_QA
                QaFlag(row,"life",value);
#endif
                return;
            }
            // A temporary platform can break on different frames. Place
            // the true blast center before @29699 checks the local Hero.
            row.Done=true;
            PlaceBanner(row,height);
            if(value==ThroneFlagStamp.Exploded)
            {
                // #24239 pc17..20. This closure was assigned by @29697.
                // @29699 iterates this player's team and applies the
                // original radius, power, FX, invulnerability and hit rules.
#if TOGETHER_QA
                ObserveFlagTrigger(row,()=>b.onTrigger?.Invoke());
#else
                b.onTrigger?.Invoke();
#endif
            }
#if TOGETHER_QA
            QaFlag(row,value==ThroneFlagStamp.Broken?"break":"burst",value);
#endif
            if(!b.destroyed && b.life>0)b.kill();
            return;
        }
    }

    private void RetireFlags(NetNode n)
    {
        if(pendingStandards is {} pending && (pending.Net!=n || pending.Hand.destroyed ||
           pending.Hand._level==null || pending.Hand._level.ftime-pending.Start>2))pendingStandards=null;
        for(int i=standardLinks.Count-1;i>=0;i--)
        {
            var r=standardLinks[i];
            if(!r.Done && !r.Flag.destroyed && !r.Drop.Hand.destroyed && r.Flag.life>0 &&
               // A host publishes assignments and never receives its own LocalSeat.
               CurrentFlag(r) && WatchGroup(n)==r.Drop.Seat && !IsRecoveryBarrierBlocking(n))continue;
            standardLinks.RemoveAt(i);
            if(!r.Owner && !r.Done && !r.Flag.destroyed && r.Flag.__uid==r.Uid)r.Flag.destroy();
        }
    }

    private void InstallFlagOutcomes()
    {
        Hook_KingsHandBomb.onDamage+=(orig,b,a)=>
        {
            var link=ActiveFlag(b);
            orig(b,a);
            if(link==null || link.Done || b.destroyed || !CurrentFlag(link))return;
            if(link.Owner)
            {
                if(b.life>0 && b.life<link.Value)PublishFlag(link,b.life);
                return;
            }
            // Entity.applyAttackResult #852 writes life at pc207 and calls
            // onDamage at 219 before deciding death at 220..225. Keep the
            // native hit presentation, postpone only the lethal transition.
            int lost=Math.Min(link.Value,Math.Max(0,a.inflictedDmg));
            int observed=Math.Max(0,link.Value-Math.Max(0,b.life));
            b.life=link.Value;
            lost=Math.Min(lost,observed);
            if(lost<=0 || link.Claim>=link.Max || _localFakeDead || me==null || me.life<=0 ||
               a.source==null || !SameNativeProxy(a.source._team,me._team) || !RoutedFlag(link))return;
            link.Claim+=Math.Min(link.Max-link.Claim,lost);
            link.Drop.Net.SendTogether(link.Stamp.Encode(true,++link.Revision,link.Claim));
#if TOGETHER_QA
            QaFlag(link,"claim",lost);
#endif
        };
        Hook_KingsHandBomb.onDie+=(orig,b)=>
        {
            var link=ActiveFlag(b);
            if(link is {Owner:true})PublishFlag(link,link.Firing?ThroneFlagStamp.Exploded:ThroneFlagStamp.Broken);
            orig(b);
        };
        Hook_KingsHandBomb.fixedUpdate+=(orig,b)=>
        {
            var link=ActiveFlag(b);
            if(link==null){orig(b);return;}
            bool due=!b.cd.fastCheck.exists(132120576);
            if(!link.Owner && (!CurrentFlag(link) || due))
            {
                // Do not let a slightly faster guest clock explode an
                // already broken standard. A lost seat has no live hazard.
                if(!CurrentFlag(link)){link.Done=true;b.destroy();return;}
                double t=b._level.ftime;
                if(link.Waiting<0)link.Waiting=t;
                if(t-link.Waiting<180)return;
                link.Done=true;
                b.destroy();
                return;
            }
            link.Firing=due;
            try
            {
#if TOGETHER_QA
                if(due)ObserveFlagTrigger(link,()=>orig(b));
                else
#endif
                orig(b);
            }
            finally{link.Firing=false;}
            if(!link.Done && !b.destroyed && link.Support>0)
            {
                if(!link.Owner)PlaceBanner(link,link.Support);
                else if(Math.Abs(BannerHeight(b)-link.Support)>1)
                    PublishFlag(link,0,-BannerHeight(b));
            }
        };
        Hook_KingsHandBomb.onLand+=(orig,b,floors)=>
        {
            orig(b,floors);
            if(ActiveFlag(b) is not {} link)return;
            if(link.Owner && BannerHeight(b)!=link.Support)
                PublishFlag(link,0,BannerHeight(b));
#if TOGETHER_QA
            QaFlag(link,"land",b.life);
#endif
        };
    }
}
