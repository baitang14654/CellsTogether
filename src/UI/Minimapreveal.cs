using dc.h2d;
using dc.ui.hud;
using Math=System.Math;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // The game still owns the terrain, MapFow, hero icon, atlas, markers
    // for doors/items and the decision to supply a HUD in the first place.
    // A sibling of MapContainer cannot draw pixels into exploration memory.
    private MiniMap? partyMap;
    private dc.h2d.Object? mutedCorner;
    private readonly MapBadge?[] mapBadges=new MapBadge?[5];
    private long refreshMapAt;
    private bool partyMapWarning;

    private sealed class MapBadge(dc.h2d.Object parent)
    {
        internal readonly Graphics View=new(parent);
        private (int Peer,int Dx,int Dy,bool Down) drawn;
        internal PartyMapPoint Point;
        internal bool Down=>drawn.Down;
        internal void Show(int peer,bool down,PartyMapPoint pin,double unit)
        {
            var key=(peer,pin.ArrowX,pin.ArrowY,down);
            if(key!=drawn)
            {
                Draw(View,peer,down,pin.ArrowX,pin.ArrowY);
                drawn=key;
            }
            Point=pin;
            View.set_visible(true);
            View.x=Math.Round(pin.X);
            View.y=Math.Round(pin.Y);
            View.scaleX=View.scaleY=unit;
            View.posChanged=true;
        }

        private static void Draw(Graphics g,int peer,bool down,int dx,int dy)
        {
            g.clear();
            const int ink=0x090D1A;
            int tint=down ? 0xFF796E : PartyMapLayout.Color(peer);
            void Box(double x,double y,double w,double h,int color)=>FillRect(g,x,y,w,h,color,1);
            Box(-4.5,-3.5,9,7,ink);
            Box(-3.5,-4.5,7,9,ink);
            Box(-3.5,-2.5,7,5,tint);
            Box(-2.5,-3.5,5,7,tint);
            // 3×5 pixel numerals remain unambiguous without colour or a font.
            int digit=peer switch {
                1=>0b010_110_010_010_111,
                2=>0b111_001_111_100_111,
                3=>0b111_001_111_001_111,
                _=>0b101_101_111_001_001 };
            for(int row=0;row<5;row++)
            {
                int bits=(digit>>(3*(4-row)))&7;
                if(bits==7)Box(-1.5,row-2.5,3,1,ink);
                else for(int c=0;c<3;c++)if((bits&(4>>c))!=0)Box(c-1.5,row-2.5,1,1,ink);
            }
            if(dx!=0 || dy!=0)
            {
                for(int i=0;i<3;i++)
                {
                    int r=2-i;
                    if(dx==0)Box(-r-.5,dy*(i+5)-.5,2*r+1,1,tint);
                    else Box(dx*(i+5)-.5,-r-.5,1,2*r+1,tint);
                }
            }
            if(!down)return;
            double cx=dx==1?-4:4,cy=dy==-1?4:-4;
            Box(cx-3,cy-3,6,6,ink);
            Box(cx-2.5,cy-2.5,5,5,0xC62842);
            Box(cx-.5,cy-2,1,4,0xFFFFFF);
            Box(cx-2,cy-.5,4,1,0xFFFFFF);
        }
    }

    private void InstallPartyMap()
    {
        Hook_MiniMap.initContainers+=(orig,self,bytes)=>
        {
            if(SameNativeProxy(partyMap,self))ReleasePartyMap();
            orig(self,bytes);
        };
        Hook_MiniMap.onDispose+=(orig,self)=>
        {
            if(SameNativeProxy(partyMap,self))ReleasePartyMap();
            orig(self);
        };
        Hook_MiniMap.fullscreen+=(orig,self)=>
        {
            if(SameNativeProxy(partyMap,self))RestoreCornerRoot();
            orig(self);
            TickPartyMap(self,true);
        };
        Hook_MiniMap.restore+=(orig,self)=>
        {
            orig(self);
            TickPartyMap(self,true);
        };
        Hook_MiniMap.postUpdate+=(orig,self)=>
        {
            orig(self);
            TickPartyMap(self,false);
        };
    }

    private void RestoreCornerRoot()
    {
        var owned=mutedCorner;
        mutedCorner=null;
        if(owned!=null)try { owned.set_visible(true); } catch { }
    }

    private void ReleasePartyMap()
    {
        RestoreCornerRoot();
        for(int peer=1;peer<=4;peer++)
        {
            if(mapBadges[peer] is {} badge)
                try { badge.View.remove(); } catch { }
            mapBadges[peer]=null;
        }
        partyMap=null;
        refreshMapAt=0;
    }

    private void HidePartyBadges(int shown=0)
    {
        for(int peer=1;peer<=4;peer++)
            if((shown&(1<<peer))==0 && mapBadges[peer] is {} badge && badge.View.visible)
                badge.View.set_visible(false);
    }

    private void TickPartyMap(MiniMap self,bool force)
    {
        try
        {
            if(_net is not {IsAlive:true} n || !LobbySession._inActualRun)
            {
                if(partyMap!=null)ReleasePartyMap();
                return;
            }
            if(me is not {destroyed:false,_level:{destroyed:false,map:{} terrain} level} hero ||
               !SameNativeProxy(level,self.level) || self.root is not {} root ||
               self.mask is not {} mask || self.map is not {} plane)return;
            if(!SameNativeProxy(partyMap,self))
            {
                ReleasePartyMap();
                partyMap=self;
            }
            bool full=self.isFullscreen,enabled=MultiplayerSettingsStorage.ShowPartyMap;
            if(!full && !enabled)
            {
                if(root.visible)
                {
                    mutedCorner=root;
                    root.set_visible(false);
                }
                HidePartyBadges();
                refreshMapAt=0;
                return;
            }
            if(mutedCorner!=null)RestoreCornerRoot();
            long now=Environment.TickCount64;
            if(!force && now<refreshMapAt)return;
            refreshMapAt=now+42;
            if(!root.visible || !mask.visible || !PartyMapLayout.CanShow(enabled,full,full && self.get_showWorldMap()) ||
               ListeningGroup(n,now) is not {} group || IsRecoveryBarrierBlocking(n))
            {
                HidePartyBadges();
                return;
            }
            double w=self.innerWid,h=mask.height,unit=PartyMapLayout.Unit(h,full);
            double sx=plane.scaleX,sy=plane.scaleY,ox=plane.x,oy=plane.y;
            if(!(sx>0 && sy>0 && w>0 && h>0)){HidePartyBadges();return;}
            int shown=0,count=0;
            Span<PartyMapPoint> occupied=stackalloc PartyMapPoint[4];
            double mineX=ox+(hero.cx+hero.xr)*sx,mineY=oy+(hero.cy+hero.yr-.5)*sy;
            if(mineX>=0 && mineX<w && mineY>=0 && mineY<h)
                occupied[count++]=new(mineX,mineY);
            for(int peer=1;peer<=4;peer++)
            {
                if(!locations.TryGetValue(peer,out var loc) ||
                   !PartyMapLayout.Eligible(n.id,peer,group.Contains(peer),group.World.Map,group.World.Branch,
                       loc.Map,loc.Branch,now-loc.Seen,loc.X,loc.Y,terrain.wid,terrain.hei))continue;
                double x=loc.X+.5,y=loc.Y+.5;
                bool down=RecentCard(peer,now) is {Down:>0} card && card.Run==group.World.Run;
                if(down && _remoteDowned.TryGetValue(peer,out var body) && body.LevelId==loc.Map)
                {
                    x=body.X/24;
                    y=body.Y/24-.5;
                }
                else if(!down && TryGetClientIndex(n.id,peer,out int slot) && clientIds[slot]==peer &&
                    clients[slot] is {destroyed:false} actor && SameNativeProxy(actor._level,level) &&
                    TryGetGhostLogicalPixelPosition(actor,out double gx,out double gy) &&
                    gx>0 && gy>0 && gx<terrain.wid*24.0 && gy<terrain.hei*24.0)
                {
                    x=gx/24;
                    y=gy/24-.5;
                }
                if(x<0 || y<0 || x>=terrain.wid || y>=terrain.hei ||
                   !PartyMapLayout.TryPlace(ox+x*sx,oy+y*sy,w,h,unit,occupied[..count],out var pin))continue;
                var marker=mapBadges[peer]??=new MapBadge(mask);
                marker.Show(peer,down,pin,unit);
                occupied[count++]=pin;
                shown|=1<<peer;
            }
            HidePartyBadges(shown);
        }
        catch(Exception e)
        {
            ReleasePartyMap();
            if(partyMapWarning)return;
            partyMapWarning=true;
            Logger.Warning(e,"[Together] Party markers unavailable. Restoring native map.");
        }
    }
}