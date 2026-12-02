using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace Serverbound.Compatibility
{
    // VCP skips its client spawning fix on headless servers. Core runs spawning there.
    internal static class VcpBaseSpawnsPatch
    {
        internal const string Owner = Plugin.PluginGUID + ".VcpBaseSpawns";
        private const string Vendor = "MidnightsFX.ValheimCommunityPatch";
        private abstract class Mode { }

        private sealed class AdaptedVendorMode : Mode { }

        private sealed class StandaloneMode : Mode
        {
            internal readonly Func<bool> Enabled;
            internal readonly Func<Vector3, bool> UnderUnloadedBase;
            internal readonly Action RestoreRegistry;

            internal StandaloneMode(Func<bool> enabled, Func<Vector3, bool> underUnloadedBase, Action restoreRegistry)
            {
                Enabled = enabled;
                UnderUnloadedBase = underUnloadedBase;
                RestoreRegistry = restoreRegistry;
            }
        }

        private static Mode? activeMode;

        // SimulationPatch has already checked the exact VCP and dedicated game builds.
        internal static void Install(Assembly vcp)
        {
            if (vcp.GetName().Version < new System.Version(0, 42, 0, 0)) return;

            Type group = Guard.Type(vcp, "ValheimCommunityPatch.Patches.Correctness.SpawnInsideBasePatch");
            Type toggleType = Guard.Type(vcp, "ValheimCommunityPatch.FixToggle");
            FieldInfo toggleField = AccessTools.DeclaredField(group, "Enabled");
            MethodInfo valueGetter = Guard.Method(toggleType, "get_Value", typeof(bool));
            MethodInfo baseCheck = Guard.Method(group, "IsUnderUnloadedBase", typeof(bool), typeof(Vector3));
            MethodInfo zoneNear = Guard.Method(group, "IsZoneNear", typeof(bool), typeof(Vector2s));
            MethodInfo spawnTarget = Guard.Method(typeof(SpawnSystem), "IsSpawnPointGood", typeof(bool),
                typeof(SpawnSystem.SpawnData), typeof(Vector3).MakeByRefType());
            MethodInfo updateTarget = Guard.Method(typeof(SpawnSystem), "UpdateSpawning", typeof(void));
            MethodInfo receiveTarget = Guard.Method(typeof(ZDOMan), "RPC_ZDOData", typeof(void),
                typeof(ZRpc), typeof(ZPackage));
            MethodInfo vendorSpawnHook = Guard.Method(group, "IsSpawnPointGoodPostfix", typeof(void),
                typeof(SpawnSystem.SpawnData), typeof(Vector3).MakeByRefType(), typeof(bool).MakeByRefType());
            MethodInfo vendorUpdateHook = Guard.Method(group, "UpdateSpawningPrefix", typeof(void));
            MethodInfo vendorReceivePrefix = Guard.Method(group, "ReceivePrefix", typeof(void),
                typeof(ZDOMan), typeof(int).MakeByRefType());
            MethodInfo vendorReceivePostfix = Guard.Method(group, "ReceivePostfix", typeof(void),
                typeof(ZDOMan), typeof(int));
            MethodInfo hook = Guard.Method(typeof(VcpBaseSpawnsPatch), nameof(Postfix), typeof(void),
                typeof(SpawnSystem.SpawnData), typeof(Vector3).MakeByRefType(), typeof(bool).MakeByRefType());
            MethodInfo zoneNearHook = Guard.Method(typeof(VcpBaseSpawnsPatch), nameof(ZoneNearPrefix), typeof(bool),
                typeof(bool).MakeByRefType());
            if (toggleField == null || !toggleField.IsStatic || toggleField.FieldType != toggleType
                || valueGetter.IsStatic || !baseCheck.IsStatic || !zoneNear.IsStatic)
                throw new NotSupportedException("VCP base-spawn members changed.");

            var vendorHooks = new[]
            {
                (Target: (MethodBase)spawnTarget, Hook: vendorSpawnHook, Kind: HarmonyPatchType.Postfix),
                (Target: (MethodBase)updateTarget, Hook: vendorUpdateHook, Kind: HarmonyPatchType.Prefix),
                (Target: (MethodBase)receiveTarget, Hook: vendorReceivePrefix, Kind: HarmonyPatchType.Prefix),
                (Target: (MethodBase)receiveTarget, Hook: vendorReceivePostfix, Kind: HarmonyPatchType.Postfix),
            };
            int present = 0;
            foreach (var item in vendorHooks)
            {
                if (!SimulationPatch.All(item.Target).Any(p => p.PatchMethod == item.Hook)) continue;
                SimulationPatch.ExactHook(item.Target, item.Hook, Vendor, item.Kind);
                present++;
            }
            if (present != 0 && present != vendorHooks.Length)
                throw new NotSupportedException("VCP base-spawn hooks are only partly installed.");

            Action? restoreRegistry = null;
            try
            {
                // Patch Every Side can install the complete client class on a dedicated server.
                // Removing its postfix makes VCP's HookAudit stand SpawnInsideBasePatch down at world start,
                // so keep all four VCP hooks intact and bypass only its single-reference zone check.
                if (present == vendorHooks.Length)
                {
                    new Harmony(Owner).Patch(zoneNear, prefix: new HarmonyMethod(zoneNearHook));
                    SimulationPatch.ExactHook(zoneNear, zoneNearHook, Owner, HarmonyPatchType.Prefix);
                    activeMode = new AdaptedVendorMode();
                    CompatibilityInstaller.Info("VCP.BaseSpawns: APPLIED; adapted vendor base-spawn zone check for dedicated spawning and preserved its registrations.");
                    return;
                }

                var readEnabled = new DynamicMethod("VcpBaseSpawnsEnabled", typeof(bool), Type.EmptyTypes,
                    typeof(VcpBaseSpawnsPatch), true);
                ILGenerator il = readEnabled.GetILGenerator();
                il.Emit(OpCodes.Ldsfld, toggleField);
                il.Emit(OpCodes.Callvirt, valueGetter);
                il.Emit(OpCodes.Ret);
                var enabled = (Func<bool>)readEnabled.CreateDelegate(typeof(Func<bool>));
                var underUnloadedBase = (Func<Vector3, bool>)Delegate.CreateDelegate(typeof(Func<Vector3, bool>), baseCheck);

                new Harmony(Owner).Patch(spawnTarget, postfix: new HarmonyMethod(hook));
                SimulationPatch.ExactHook(spawnTarget, hook, Owner, HarmonyPatchType.Postfix);
                restoreRegistry = VcpFixRegistry.MarkApplied(vcp, group);
                activeMode = new StandaloneMode(enabled, underUnloadedBase, restoreRegistry);
                restoreRegistry = null;
                CompatibilityInstaller.Info("VCP.BaseSpawns: APPLIED; unloaded base areas follow dedicated spawning and retain the vendor setting.");
            }
            catch
            {
                Reset();
                restoreRegistry?.Invoke();
                throw;
            }
        }

        private static bool ZoneNearPrefix(ref bool __result)
        {
            if (!(activeMode is AdaptedVendorMode)) return true;
            __result = true;
            return false;
        }

        private static void Postfix(SpawnSystem.SpawnData spawn, ref Vector3 spawnPoint, ref bool __result)
        {
            if (activeMode is StandaloneMode standalone && __result && !spawn.m_insidePlayerBase
                && standalone.Enabled() && standalone.UnderUnloadedBase(spawnPoint))
                __result = false;
        }

        internal static void Reset()
        {
            Mode? previous = activeMode;
            activeMode = null;
            new Harmony(Owner).UnpatchSelf();
            if (previous is StandaloneMode standalone) standalone.RestoreRegistry();
        }
    }
}
