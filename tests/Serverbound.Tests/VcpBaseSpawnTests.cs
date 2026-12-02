using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using BepInEx.Configuration;
using HarmonyLib;
using Serverbound;
using Serverbound.Compatibility;
using UnityEngine;

internal static class VcpBaseSpawnTests
{
    private const string Vendor = "MidnightsFX.ValheimCommunityPatch";
    private static bool vanillaResult;

    internal static void Run(string lab, Action<string, Action> test)
    {
        Assembly vcp = Assembly.LoadFrom(Directory.GetFiles(Path.Combine(lab, "BepInEx/plugins"), "ValheimCommunityPatch.dll", SearchOption.AllDirectories).Single());
        if (vcp.GetName().Version < new System.Version(0, 42, 0, 0)) return;

        test("VCP blocks dedicated spawns over unloaded base objects", () => Exercise(vcp));
    }

    private static void Exercise(Assembly vcp)
    {
        Type group = vcp.GetType("ValheimCommunityPatch.Patches.Correctness.SpawnInsideBasePatch", true)!;
        Type registry = vcp.GetType("ValheimCommunityPatch.FixRegistry", true)!;
        Type areaType = group.GetNestedType("BaseArea", BindingFlags.NonPublic)!;
        MethodInfo target = AccessTools.DeclaredMethod(typeof(SpawnSystem), "IsSpawnPointGood");
        MethodInfo vendorHook = AccessTools.DeclaredMethod(group, "IsSpawnPointGoodPostfix");
        FieldInfo toggle = AccessTools.Field(group, "Enabled");
        FieldInfo tableScene = AccessTools.Field(group, "s_tableScene");
        FieldInfo tableCount = AccessTools.Field(group, "s_tablePrefabCount");
        FieldInfo searchRadius = AccessTools.Field(group, "s_searchRadius");
        var areas = (IDictionary)AccessTools.Field(group, "AreasByPrefab").GetValue(null);
        DictionaryEntry[] previousAreas = areas.Cast<DictionaryEntry>().ToArray();
        object oldToggle = toggle.GetValue(null), oldTableScene = tableScene.GetValue(null);
        object oldCount = tableCount.GetValue(null), oldRadius = searchRadius.GetValue(null);
        ZDOMan oldManager = ZDOMan.s_instance;
        ZNetScene oldScene = ZNetScene.s_instance;
        ZNet oldNet = ZNet.m_instance;
        bool oldServer = ZNet.m_isServer;
        Type? hookAudit = vcp.GetType("ValheimCommunityPatch.HookAudit");
        Type? apiReceiver = vcp.GetType("ValheimCommunityPatch.APIReceiver");
        Type vcpPlugin = vcp.GetType("ValheimCommunityPatch.ValheimCommunityPatch", true)!;
        FieldInfo vcpLog = AccessTools.Field(vcpPlugin, "Log");
        object? oldVcpLog = vcpLog.GetValue(null);
        IList? auditHooks = hookAudit != null ? (IList)AccessTools.Field(hookAudit, "Hooks").GetValue(null)! : null;
        object? auditReported = hookAudit != null ? AccessTools.Field(hookAudit, "Reported").GetValue(null) : null;
        object[]? savedAuditHooks = auditHooks != null ? auditHooks.Cast<object>().ToArray() : null;
        object[]? savedAuditReported = auditReported != null ? ((IEnumerable)auditReported).Cast<object>().ToArray() : null;
        Type idleGroup = vcp.GetType("ValheimCommunityPatch.Patches.Performance.SceneIdleSkipPatch", true)!;
        Type[] trackedFixes = { group, idleGroup };
        MethodInfo getRegistryEntry = AccessTools.DeclaredMethod(registry, "Get");
        Type entryType = vcp.GetType("ValheimCommunityPatch.FixRegistry+Entry", true)!;
        FieldInfo outcomeField = AccessTools.Field(entryType, "Outcome");
        FieldInfo stoodDownField = AccessTools.Field(entryType, "StoodDown");
        FieldInfo switchField = AccessTools.Field(entryType, "Switch");
        FieldInfo offField = AccessTools.Field(switchField.FieldType, "_off");
        var savedEntries = trackedFixes.Select(f =>
        {
            object e = getRegistryEntry.Invoke(null, new object[] { f })!;
            object sw = switchField.GetValue(e)!;
            return (Entry: e, Outcome: outcomeField.GetValue(e), StoodDown: stoodDownField.GetValue(e), Switch: sw, Off: offField.GetValue(sw));
        }).ToArray();
        var fixture = new Harmony("Serverbound.Tests.BaseSpawn");
        var vendor = new Harmony(Vendor);
        var core = new Harmony(SimulationPatch.CoreOwner);
        var errors = new List<string>();
        Action<string> oldInfo = CompatibilityInstaller.Info, oldWarning = CompatibilityInstaller.Warning, oldError = CompatibilityInstaller.Error;
        try
        {
            vcpLog.SetValue(null, new BepInEx.Logging.ManualLogSource("offline VCP"));
            var cfg = new ConfigFile(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sandbox/vcp-base-spawns.cfg"), false) { SaveOnConfigSet = false };
            ConfigEntry<bool> enabled = cfg.Bind("test", "enabled", true);
            object fixSwitch = AccessTools.DeclaredMethod(registry, "SwitchOf").Invoke(null, new object[] { group });
            toggle.SetValue(null, Activator.CreateInstance(toggle.FieldType, BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { (object)enabled, fixSwitch }, null));
            AccessTools.DeclaredMethod(registry, "RecordSkipped").Invoke(null, new object[] { group });

            var manager = (ZDOMan)FormatterServices.GetUninitializedObject(typeof(ZDOMan));
            ZDOMan.s_instance = manager;
            Set(manager, "m_objectsBySector", new List<ZDO>[512 * 512]);
            Set(manager, "m_portalObjects", new Dictionary<ZoneSystem.SectorIndex, List<ZDO>>());
            ZNetScene scene = Fake<ZNetScene>();
            ZNetScene.s_instance = scene;
            Set(scene, "m_namedPrefabs", new Dictionary<int, GameObject>());
            Set(scene, "m_instances", new Dictionary<ZDO, ZNetView>());
            ZNet net = Fake<ZNet>();
            ZNet.m_instance = net;
            ZNet.m_isServer = true;
            Set(net, "m_referencePosition", new Vector3(1000000f, 0f, 1000000f));
            Set(net, "m_simulationDistance", new SimulationDistance(2, 1, true));

            Vector3 point = new Vector3(1024, 0, 1024);
            var zdo = (ZDO)FormatterServices.GetUninitializedObject(typeof(ZDO));
            zdo.m_position = point;
            Set(zdo, "m_prefab", 12345);
            manager.m_objectsBySector[ZoneSystem.SectorToIndex(ZoneSystem.GetZone(point)).Sector] = new List<ZDO> { zdo };
            object area = Activator.CreateInstance(areaType)!;
            AccessTools.Field(areaType, "Radius").SetValue(area, 20f);
            Array areaArray = Array.CreateInstance(areaType, 1);
            areaArray.SetValue(area, 0);
            areas.Clear();
            areas.Add(12345, areaArray);
            tableScene.SetValue(null, scene);
            tableCount.SetValue(null, 0);
            searchRadius.SetValue(null, 20f);
            // The fixture supplies the prefab geometry and Unity rotation. It does not instantiate a native scene.
            fixture.Patch(AccessTools.DeclaredMethod(typeof(ZDO), "GetRotation"), prefix: new HarmonyMethod(typeof(VcpBaseSpawnTests), nameof(Rotation)));
            fixture.Patch(target, prefix: new HarmonyMethod(typeof(VcpBaseSpawnTests), nameof(Vanilla)));
            var spawn = new SpawnSystem.SpawnData();
            vanillaResult = true;
            Check(Spawn(target, spawn, point), "fixture did not reproduce the unloaded-base window");

            VcpSpawnTests.Start(core, vendor, vcp, errors.Add);
            Check(SimulationPatch.Active && errors.Count == 0, "dedicated integration did not activate: " + string.Join("; ", errors));
            Check(!Spawn(target, spawn, point), "an unloaded base did not reject the spawn");
            Check(Spawn(target, spawn, new Vector3(1124, 0, 1124)), "an unrelated location was rejected");
            scene.m_instances[zdo] = Fake<ZNetView>();
            Check(Spawn(target, spawn, point), "a loaded base did not defer to the vanilla result");
            scene.m_instances.Clear();
            spawn.m_insidePlayerBase = true;
            Check(Spawn(target, spawn, point), "a spawn allowed in player bases was rejected");
            spawn.m_insidePlayerBase = false;
            enabled.Value = false;
            Check(Spawn(target, spawn, point), "the vendor setting was ignored");
            enabled.Value = true;
            vanillaResult = false;
            Check(!Spawn(target, spawn, point), "an existing rejection was reversed");
            vanillaResult = true;
            Plugin.DisableSimulation();
            Check(Spawn(target, spawn, point), "rollback retained the adapter");
            Check(!SimulationPatch.All(target).Any(p => p.owner == VcpBaseSpawnsPatch.Owner), "rollback retained the adapter hook");

            Vector3 clearPoint = new Vector3(1124, 0, 1124);
            MethodInfo zoneNear = AccessTools.DeclaredMethod(group, "IsZoneNear");
            MethodInfo updateTarget = AccessTools.DeclaredMethod(typeof(SpawnSystem), "UpdateSpawning");
            MethodInfo updateVendorHook = AccessTools.DeclaredMethod(group, "UpdateSpawningPrefix");
            vendor.CreateClassProcessor(group).Patch();
            AccessTools.DeclaredMethod(registry, "RecordPatched").Invoke(null, new object[] { group, true });
            if (hookAudit != null)
            {
                auditHooks!.Clear();
                AccessTools.Method(auditReported!.GetType(), "Clear").Invoke(auditReported, null);
                AccessTools.DeclaredMethod(hookAudit, "Snapshot").Invoke(null, new object[] { vendor });
            }
            errors.Clear();
            VcpSpawnTests.Start(core, vendor, vcp, errors.Add);
            Check(SimulationPatch.Active && errors.Count == 0, "dedicated integration rejected the complete vendor base-spawn class");
            Patch kept = Harmony.GetPatchInfo(target).Postfixes.Single(p => p.PatchMethod == vendorHook);
            Check(kept.owner == Vendor, "vendor postfix registration was not preserved intact");
            Check(SimulationPatch.All(updateTarget).Any(p => p.PatchMethod == updateVendorHook && p.owner == Vendor), "vendor UpdateSpawning prefix was not preserved");
            Check(SimulationPatch.All(zoneNear).Any(p => p.owner == VcpBaseSpawnsPatch.Owner), "IsZoneNear adaptation hook was not installed");
            if (hookAudit != null)
            {
                AccessTools.DeclaredMethod(hookAudit, "Report").Invoke(null, null);
                if (apiReceiver != null)
                    Check((int)AccessTools.DeclaredMethod(apiReceiver, "GetFixState").Invoke(null, new object[] { group.Name })! == 1,
                        "VCP HookAudit stood down SpawnInsideBasePatch");
            }
            Check(!Spawn(target, spawn, point), "unloaded-base protection stopped blocking spawns after HookAudit");
            Check(Spawn(target, spawn, clearPoint), "single-reference zone check rejected a clear remote spawn point");
            enabled.Value = false;
            Check(Spawn(target, spawn, point), "vendor config disable did not take effect");
            enabled.Value = true;
            Check(!Spawn(target, spawn, point), "vendor config re-enable did not take effect");
            Plugin.DisableSimulation();
            Patch afterRollback = Harmony.GetPatchInfo(target).Postfixes.Single(p => p.PatchMethod == vendorHook);
            Check(afterRollback.owner == Vendor, "rollback changed the vendor postfix owner");
            Check(!SimulationPatch.All(zoneNear).Any(p => p.owner == VcpBaseSpawnsPatch.Owner), "rollback retained the IsZoneNear adaptation hook");
            Check(!Spawn(target, spawn, clearPoint), "rollback did not restore VCP's original IsZoneNear behavior");

            // A partial registration (missing a sibling hook) would be stood down by HookAudit at world start.
            vendor.Unpatch(updateTarget, updateVendorHook);
            errors.Clear();
            VcpSpawnTests.Start(core, vendor, vcp, errors.Add);
            Check(!SimulationPatch.Active && errors.Any(message => message.Contains("Simulation: REJECTED BUILD/REGISTRATIONS"))
                && !SimulationPatch.All(target).Any(p => p.owner == VcpBaseSpawnsPatch.Owner)
                && !SimulationPatch.All(zoneNear).Any(p => p.owner == VcpBaseSpawnsPatch.Owner),
                "partial vendor base-spawn registration was not rejected intact");
            vendor.UnpatchSelf();

            vendor.Patch(target, prefix: new HarmonyMethod(vendorHook));
            errors.Clear();
            VcpSpawnTests.Start(core, vendor, vcp, errors.Add);
            Check(!SimulationPatch.Active && errors.Any(message => message.Contains("Simulation: REJECTED BUILD/REGISTRATIONS"))
                && Harmony.GetPatchInfo(target).Prefixes.Any(p => p.PatchMethod == vendorHook)
                && !SimulationPatch.All(target).Any(p => p.owner == VcpBaseSpawnsPatch.Owner)
                && !SimulationPatch.All(zoneNear).Any(p => p.owner == VcpBaseSpawnsPatch.Owner), "unexpected registration was not rejected intact");
        }
        finally
        {
            Plugin.DisableSimulation();
            vendor.UnpatchSelf();
            core.UnpatchSelf();
            fixture.UnpatchSelf();
            if (auditHooks != null)
            {
                auditHooks.Clear();
                foreach (object item in savedAuditHooks!) auditHooks.Add(item);
            }
            if (auditReported != null)
            {
                MethodInfo clearReported = AccessTools.Method(auditReported.GetType(), "Clear");
                MethodInfo addReported = AccessTools.Method(auditReported.GetType(), "Add");
                clearReported.Invoke(auditReported, null);
                foreach (object item in savedAuditReported!) addReported.Invoke(auditReported, new[] { item });
            }
            foreach (var saved in savedEntries)
            {
                outcomeField.SetValue(saved.Entry, saved.Outcome);
                stoodDownField.SetValue(saved.Entry, saved.StoodDown);
                offField.SetValue(saved.Switch, saved.Off);
            }
            vcpLog.SetValue(null, oldVcpLog);
            ZNet.m_instance = oldNet;
            ZNet.m_isServer = oldServer;
            ZDOMan.s_instance = oldManager;
            ZNetScene.s_instance = oldScene;
            toggle.SetValue(null, oldToggle);
            tableScene.SetValue(null, oldTableScene);
            tableCount.SetValue(null, oldCount);
            searchRadius.SetValue(null, oldRadius);
            areas.Clear();
            foreach (DictionaryEntry previous in previousAreas) areas.Add(previous.Key, previous.Value);
            CompatibilityInstaller.Info = oldInfo;
            CompatibilityInstaller.Warning = oldWarning;
            CompatibilityInstaller.Error = oldError;
        }
    }

    private static bool Spawn(MethodInfo target, SpawnSystem.SpawnData spawn, Vector3 point) =>
        (bool)target.Invoke(Fake<SpawnSystem>(), new object[] { spawn, point });
    private static bool Vanilla(ref bool __result) { __result = vanillaResult; return false; }
    private static bool Rotation(ref Quaternion __result) { __result = Quaternion.identity; return false; }
    private static void Set(object instance, string name, object value) => AccessTools.Field(instance.GetType(), name).SetValue(instance, value);
    private static T Fake<T>() where T : UnityEngine.Object
    {
        var value = (T)FormatterServices.GetUninitializedObject(typeof(T));
        AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr").SetValue(value, new IntPtr(4321));
        return value;
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}
