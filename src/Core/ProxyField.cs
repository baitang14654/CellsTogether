using HaxeProxy.Runtime;
using HaxeProxy.Runtime.Internals;
using HaxeProxy.Runtime.Internals.Cache;

namespace DeadCellsMultiplayerMod;

// These readers walk arbitrary weapon and process instances. Field metadata
// can be reused, but a cached value belongs to exactly one native object.
internal static class ProxyField
{
    internal static object? Read(HaxeProxyBase owner, string name, ref ObjFieldInfoCache field)
    {
        object? value = null;
        return HaxeProxyHelper.GetFieldById<object>(owner, name, ref field, ref value);
    }

    internal static void Write(HaxeProxyBase owner, object? value, string name, ref ObjFieldInfoCache field)
    {
        object? cached = null;
        HaxeProxyHelper.SetFieldById(owner, value, name, ref field, ref cached);
    }
}
