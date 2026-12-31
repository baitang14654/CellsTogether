using System.Runtime.InteropServices;
using dc.en;
using dc.hl.types;
using dc.hxd;
using dc.pr;
using dc.tool;
using dc.ui;

namespace DeadCellsMultiplayerMod;

internal static partial class LobbySession
{
    internal const int ReviveInteractKeyCode = RescueBinding.DefaultKey;

    internal static RescueBinding BloodRescueBinding(Hero hero)
    {
        int? focus=null;
        try
        {
            if(hero.focused is {destroyed:false} target)focus=target.__uid;
            if(hero.controller?.parent is not {} controller)return new(-1,focus);
            var bindings=controller.get_bindings();
            if(bindings.primary==null)return new(-1,focus);
            uint occupied=0;
            bool Scan(ArrayBytes_Int? map)
            {
                if(map==null)return true;
                int size=map.length;
                if(size is <0 or >512)return false;
                var bytes=map.bytes;
                if(size>0 && bytes==0)return false;
                for(int i=0;i<size;i++)
                    occupied=RescueBinding.Occupy(occupied,i,Marshal.ReadInt32(bytes,i<<2));
                return true;
            }
            if(Scan(bindings.primary) && Scan(bindings.secondary) && Scan(bindings.third))
                return RescueBinding.Choose(focus,occupied);
        }
        catch { }
        return new(-1,focus);
    }

    internal static bool IsBloodRevivePressed(Hero? hero,RescueBinding binding)
    {
        if(hero==null || binding.Key<=0)return false;
        try
        {
            if(hero.controller is not {} access || access.manualLock || access.parent is not {} controller ||
               controller.isLocked || controller.exclusiveId!=null && controller.exclusiveId!=access.id ||
               GetCurrentUnixTimeSeconds()<controller.suspendTimer ||
               (controller.mode & Controller.Class.ENABLE_KEY)==0)return false;
            return dc.hxd.Key.Class.isPressed(binding.Key) &&
                   !dc.hxd.Key.Class.isDown(17) && !dc.hxd.Key.Class.isDown(18);
        }
        catch { return false; }
    }

    /// <summary>Hold-to-revive: keyboard R plus gamepad face buttons / primary-secondary (same binding resolution as menus).</summary>
    internal static bool IsReviveHoldInputDown(Hero? hero)
    {
        if (hero == null)
            return false;

        try
        {
            if (dc.hxd.Key.Class.isDown(ReviveInteractKeyCode))
                return true;
        }
        catch
        {
        }

#pragma warning disable CS8602
        try
        {
            if (hero.controller is not ControllerAccess access)
                return false;
            if (access.manualLock)
                return false;

            var controller = access.parent;
            if (controller == null || controller.isLocked)
                return false;

            var bindings = controller.get_bindings();

            bool PadHeld(ArrayBytes_Int? bind)
            {
                if (bind == null)
                    return false;
                try
                {
                    for (var i = 0; i < bind.length; i++)
                    {
                        var code = Marshal.ReadInt32(bind.bytes, i << 2);
                        if (code < 0)
                            continue;
                        if (controller.padIsDown(code))
                            return true;
                    }
                }
                catch
                {
                }

                return false;
            }

            bool KeyHeld(ArrayBytes_Int? bind)
            {
                if (bind == null)
                    return false;
                try
                {
                    for (var i = 0; i < bind.length; i++)
                    {
                        var code = Marshal.ReadInt32(bind.bytes, i << 2);
                        if (code < 0)
                            continue;
                        if (dc.hxd.Key.Class.isDown(code))
                            return true;
                    }
                }
                catch
                {
                }

                return false;
            }

            if (PadHeld(bindings.padA))
                return true;
            if (PadHeld(bindings.padB))
                return true;
            if (PadHeld(bindings.padC))
                return true;
            if (KeyHeld(bindings.primary))
                return true;
            if (KeyHeld(bindings.secondary))
                return true;
            if (KeyHeld(bindings.third))
                return true;
        }
        catch
        {
        }
#pragma warning restore CS8602

        return false;
    }
}
