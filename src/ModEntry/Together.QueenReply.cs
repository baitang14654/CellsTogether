using dc.en.mob.boss;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    internal int? ShowQueenItem(Queen q,dc.Entity obj,string name)
    {
        if(_net is not {DrivesCombat:true} n || QueenReplySeat(n,q)==null ||
           !SameNativeProxy(obj.parent,me) || !SameNativeProxy(obj._level,q._level) ||
           obj.destroyed || QueenType(obj)==default)return null;
        if(name=="killPet")TrackThrown(obj);
        if(!devices.TryGetValue(obj,out var view) || view.ReflectedKind!=0)return null;
        var marker=new QueenPick(n.id,view.Id,QueenType(obj));
        if(!marker.Valid || marker.Skill!=name)return null;
        PublishVisual(n,view,obj,Environment.TickCount64);
        return view.Scope==CurrentWorldScope && view.Last!=null?marker.Pack():null;
    }

    internal QueenPoint? QueenItemPosition(int peer,int id)
    {
        if(id is <=0 or >10000000 || !displays.TryGetValue((peer,id),out var v) ||
           v.Scope!=CurrentWorldScope || v.ReflectedKind!=0 || v.State.Id!=id ||
           Environment.TickCount64-v.Updated is <0 or >560 || string.IsNullOrEmpty(v.State.Group))return null;
        var point=v.Position(Environment.TickCount64);
        return new(point.X,point.Y);
    }

    // #8714 selects both halves together, falling back to the infantry
    // grenade if either atlas frame is absent. Read only the owner's art.
    internal string? QueenGrenadeGroup(int owner,QueenPoint p)
    {
        string? group=null;
        double nearest=48*48;
        long now=Environment.TickCount64;
        foreach(var (key,view) in displays)
        {
            var frame=view.State;
            if(key.Peer!=owner || key.Id<=0 || view.Scope!=CurrentWorldScope || now-view.Updated>450 ||
               frame.Library!=1 || string.IsNullOrEmpty(frame.Group))continue;
            double dx=frame.X-p.X,dy=frame.Y-p.Y,d2=dx*dx+dy*dy;
            if(d2>=nearest || !HasFrame(dc.Assets.Class.fx,(frame.Group+"_left").AsHaxeString(),0) ||
               !HasFrame(dc.Assets.Class.fx,(frame.Group+"_right").AsHaxeString(),0))continue;
            group=frame.Group;
            nearest=d2;
        }
        return group;
    }

    internal void QueenGrenadePieces(Queen q,int owner,QueenPoint p,string? preparedGroup)
    {
        string group=QueenGrenadeGroup(owner,p)??preparedGroup??"infantryGrenade";
        var fx=q._level.fx;
        for(int d=-1;d<=1;d+=2)
        {
            var name=(group+(d<0?"_left":"_right")).AsHaxeString();
            if(!HasFrame(dc.Assets.Class.fx,name,0))continue;
            double x=.5,y=.5;
            var tile=fx.getTile(name,Ref<double>.From(ref x),Ref<double>.From(ref y));
            if(tile==null)continue;
            var piece=fx.allocTopNormal(tile,p.X,p.Y,Ref<bool>.Null,null,Ref<bool>.Null);
            piece.dx=d*(5+5*Random.Shared.NextDouble());
            piece.dy=-8-4*Random.Shared.NextDouble();
            piece.scaleY=piece.scaleX=1;
            piece.dr=.2*Random.Shared.NextDouble()-.1;
            piece.frictX=piece.frictY=.88+.07*Random.Shared.NextDouble();
            piece.gy=1.55+.1*Random.Shared.NextDouble();
            piece.setFadeS(1,0,1.75);
            piece.set_lifeS(2);
            piece.onUpdate=new HlAction<dc.libs.heaps.HParticle>(fx._physics);
#if TOGETHER_QA
            if(qrDevices && QrLive(q))QrLog("piece",new {group,d,x=p.X,y=p.Y,piece.dx,piece.dy});
#endif
        }
    }

    internal CombatSeat? QueenReplySeat(NetNode n,Queen q)=>
        n==_net && actorEpoch>0 && q is {destroyed:false,life:>0,
            _level:{destroyed:false,map:{}} l} && SameNativeProxy(l,me?._level) &&
        !IsRecoveryBarrierBlocking(n) && ListeningGroup(n,Environment.TickCount64) is {Epoch:>0,Count:>=2} seat &&
        seat.Contains(seat.Owner) && seat.Contains(n.id) && n.DrivesCombat==(n.id==seat.Owner) &&
        MayMergeNativeWorld(n) ? seat : null;
}
