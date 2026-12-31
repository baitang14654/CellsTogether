using dc.en.mob.boss;
using HaxeProxy.Runtime;
using dc.en.mob.boss.giant;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DeadCellsMultiplayerMod;

// v35 native AI compares some actions by reference, some by index.
// "new KHAction.KH_Wait()" passes a switch, but misses #10501 pc6.
// The generated readers below only take one no-payload tag and
// return the engine's existing singleton. Reuse per entity, retain no
// scene globally. Never pass packet buffers to the engine serializer.
internal static class NativeBossActions
{
    // Dynamic values from Type.createEnumIndex and RandList can
    // arrive as the underlying HashLink enum rather than a typed proxy.
    internal static T? Action<T>(object? raw) where T:class =>
        raw as T ?? (raw is Hashlink.Proxy.Values.HashlinkEnum native?native.AsHaxe() as T:null);

    private static class Cache<T> where T:class
    {
        internal static readonly ConditionalWeakTable<dc.Entity,Dictionary<int,T>> Values=new();
    }

    private static T? Resolve<T>(dc.Entity entity,int i,int count,Func<dc.hxbit.Serializer,T> read,Func<T,int> index)
        where T:class
    {
        if((uint)i>=(uint)count)return null;
        var cache=Cache<T>.Values.GetOrCreateValue(entity);
        if(cache.TryGetValue(i,out var cached))return cached;
        var tag=dc.haxe.io.Bytes.Class.alloc(1);
        Marshal.WriteByte(tag.b,(byte)(i+1));
        var reader=new dc.hxbit.Serializer();
        reader.begin();
        reader.setInput(tag,0);
        var token=read(reader);
        if(token is null || index(token)!=i)return null;
        cache[i]=token;
        return token;
    }

    // #29635, #29745, #29610, #29327 and #29423 respectively.
    internal static GHAction? Hand(Giant owner,int index)=>Resolve<GHAction>(owner,index,9,
        static r=>dc.hxbit.enumSer.En_mob_boss_giant_GHAction.Class.doUnserialize.Invoke(r),static v=>(int)v.Index);
    internal static KHAction? Throne(KingsHand owner,int index)=>Resolve<KHAction>(owner,index,11,
        static r=>dc.hxbit.enumSer.En_mob_boss_KHAction.Class.doUnserialize.Invoke(r),static v=>(int)v.Index);
    internal static BossAction? Garden(GardenerBoss owner,int index)=>Resolve<BossAction>(owner,index,23,
        static r=>dc.hxbit.enumSer.En_mob_boss_BossAction.Class.doUnserialize.Invoke(r),static v=>(int)v.Index);
    internal static DookuAction? Dracula(Dooku owner,int index)=>Resolve<DookuAction>(owner,index,11,
        static r=>dc.hxbit.enumSer.En_mob_boss_DookuAction.Class.doUnserialize.Invoke(r),static v=>(int)v.Index);
#if TOGETHER_QA
    internal static DookuBeastAction? Beast(DookuBeast owner,int index)=>Resolve<DookuBeastAction>(owner,index,17,
        static r=>dc.hxbit.enumSer.En_mob_boss_DookuBeastAction.Class.doUnserialize.Invoke(r),static v=>(int)v.Index);
#endif
}
