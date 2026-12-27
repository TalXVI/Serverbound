using System;
using System.Reflection;
using HarmonyLib;

namespace Serverbound.Compatibility
{
    // ValheimPerformanceOptimizations 2.5.3 only starts eight new zones per zone update, and lets four wait for their
    // ground. It clears that up whenever the game loads the zones around somebody. Core has nobody to do that for on an
    // empty server, so another mod that loads zones there would get its first eight and then nothing until a player joins.
    internal static class VpoZoneLimit
    {
        private static AccessTools.FieldRef<int>? started;
        private static Func<bool>? finishWaiting;
        private static Action? dropUnused;

        internal static void Bind(Assembly vpo)
        {
            Release();
            Type? zones = vpo.GetType("ValheimPerformanceOptimizations.Patches.HeightmapGeneration.ThreadedHeightmapCollisionBakePatch");
            FieldInfo? count = zones == null ? null : AccessTools.DeclaredField(zones, "_terrainRequestsThisScan");
            if (count == null) return; // older builds have no limit

            finishWaiting = AccessTools.MethodDelegate<Func<bool>>(Guard.Method(zones!, "FinishWaitingZone", typeof(bool)));
            dropUnused = AccessTools.MethodDelegate<Action>(Guard.Method(zones!, "DestroyUnusedGhostZone", typeof(void)));
            started = AccessTools.StaticFieldRefAccess<int>(count);
        }

        internal static void Release()
        {
            started = null;
            finishWaiting = null;
            dropUnused = null;
        }

        // True if a zone that was waiting got loaded
        internal static bool NextUpdate()
        {
            if (started == null) return false;

            started() = 0;
            dropUnused!();
            return finishWaiting!();
        }
    }
}
