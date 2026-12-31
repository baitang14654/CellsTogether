using dc.h2d;
using dc.ui;
using HaxeProxy.Runtime;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private Dictionary<string,ChatEmote>? chatEmotes;
    private readonly Dictionary<string,dc.h3d.mat.Texture> chatTextures = [];
    private readonly Dictionary<int,(dc.h2d.Object Row,long Until)> chatReactions = [];
    private Dictionary<string,ChatEmote> ChatEmotes
    {
        get
        {
            if(chatEmotes!=null)return chatEmotes;
            var directory=LobbySession.RelayProfile is {} save ? Directory.GetParent(save)?.FullName : null;
#if TOGETHER_QA
            if (Qa645Scenario=="relay" && Environment.GetEnvironmentVariable("QA_MAPS")=="emote")
                directory=Environment.GetEnvironmentVariable("DCCM_OverridePath_CORE_CONFIG");
#endif
            return chatEmotes=EmotePack.Load(directory==null?null:Path.Combine(directory,"Emotes"));
        }
    }

    private bool DrawChatEmote(dc.h2d.Object parent,ChatEmote emote,double cx,double cy,double side)
    {
        try
        {
            if(!chatTextures.TryGetValue(emote.Token,out var texture))
            {
                // HashLink compares pixel-format values by identity before
                // dispatching conversions. Reuse the engine's RGBA singleton.
                var native=dc.h3d.mat.Texture.Class.nativeFormat;
                var pixels=new dc.hxd.Pixels(emote.Width,emote.Height,NativeSaveBytes(emote.Pixels),
                    native is dc.hxd.PixelFormat.RGBA?native:new dc.hxd.PixelFormat.RGBA(),Ref<int>.Null);
                texture=dc.h3d.mat.Texture.Class.fromPixels(pixels,null!);
                texture.preventAutoDispose();
                chatTextures[emote.Token]=texture;
            }
            var icon=new Bitmap(Tile.Class.fromTexture(texture),parent);
            double scale=side/Math.Max(emote.Width,emote.Height);
            icon.scaleX=icon.scaleY=scale;
            icon.x=cx-.5*scale*emote.Width;
            icon.y=cy-.5*scale*emote.Height;
            return true;
        }
        catch(Exception ex)
        {
            Logger.Debug(ex,"[Relay] Could not draw chat image {Token}",emote.Token);
            return false;
        }
    }

    private void DrawEmotePicker(dc.h2d.Object root,double width)
    {
        int index=0;
        double step=Math.Min(41,(width-16)/EmotePack.Slots);
        foreach(var item in ChatEmotes.Values)
        {
            double x=9+step*index++;
            var button=AddInteractivePillButton(root,x,172,step-3,31,"",0x19253A,0x32486A,0x485977,0xFFEFC6,
                .48,()=>{if(typing && historyRoot==root)draft=EmotePack.Insert(draft,item.Token);});
#if TOGETHER_QA
            if(item.Token==":金星:")qaEmoteButton=button;
#endif
            DrawChatEmote(root,item,x+(step-3)/2,187,Math.Min(step-7,26));
        }
    }

    private void ShowEmote(int sender,string name,string message)
    {
        if(chatReactions.Remove(sender,out var prior))prior.Row.remove();
        if(EmotePack.Suffix(message) is not {} token || !ChatEmotes.TryGetValue(token,out var item) ||
            HUD.Class.ME?.root is not {} hud)return;
        var row=new dc.h2d.Object(hud);
        var background=new Graphics(row);
        FillRect(background,0,0,138,39,0x0C1423,.86);
        FillRect(background,0,0,2,39,0xEAC16F,.96);
        if(!DrawChatEmote(row,item,23,19.5,32)){row.remove();return;}
        OverlayText(row,TogetherRules.Clean(name,14),45,7,0xF5DFA6,.54,88);
        chatReactions[sender]=(row,Environment.TickCount64+4500);
    }

    private void TickChatReactions()
    {
        if(chatReactions.Count==0)return;
        var hud=HUD.Class.ME?.root;
        var scene=hud?.getScene();
        int index=0;
        foreach(var (sender,view) in chatReactions)
        {
            if(view.Until<=Environment.TickCount64 || scene==null || view.Row.parent!=hud)
            {
                view.Row.remove();
                chatReactions.Remove(sender);
                continue;
            }
            view.Row.visible=!typing && !LocalMenuOpen;
            double scale=DisplayStamp.Read(scene).View.Scale;
            view.Row.scaleX=view.Row.scaleY=scale;
            view.Row.x=12*scale;
            view.Row.y=(49+43*index++)*scale;
        }
    }

    private void ClearChatImages()
    {
        foreach(var view in chatReactions.Values)try { view.Row.remove(); }catch {}
        chatReactions.Clear();
        foreach(var texture in chatTextures.Values)try { texture.dispose(); }catch {}
        chatTextures.Clear();
        chatEmotes=null;
    }
}
