using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using BepInEx.Logging;
using HarmonyLib;
using Serverbound;
using Serverbound.Features;
using Serverbound.Settings;

// SendZDOs is stubbed to count calls. The offline host has no Unity clock or Steam, so the scheduler test only
// runs the stand-aside path and the Steam send-rate postfix isn't tested here.
internal static class SendSchedulerTests
{
    private static int s_sends;

    internal static void Run(Action<string, Action> test)
    {
        test("the send scheduler stands aside when another mod already replaced world sending", () =>
        {
            var stub = new Harmony("Serverbound.Tests.SendScheduler.Stub");
            var feature = new Harmony("Serverbound.Tests.SendScheduler.Feature");
            int interval = Configuration.sendIntervalMs.Value;
            Plugin.logger ??= new ManualLogSource("offline Serverbound");
            var logged = new List<string>();
            EventHandler<LogEventArgs> listen = (_, e) => logged.Add(e.Data.ToString());
            Plugin.logger.LogEvent += listen;
            try
            {
                Configuration.sendIntervalMs.Value = 100;
                stub.Patch(AccessTools.DeclaredMethod(typeof(ZDOMan), "SendZDOs"), prefix: new HarmonyMethod(typeof(SendSchedulerTests), nameof(Count)));
                stub.Patch(AccessTools.DeclaredMethod(typeof(ZDOMan), "SendZDOToPeers2"), prefix: new HarmonyMethod(typeof(SendSchedulerTests), nameof(Replace)));
                feature.CreateClassProcessor(typeof(Performance.ZDOMan_SendZDOToPeers2_Patch)).Patch();
                var man = (ZDOMan)FormatterServices.GetUninitializedObject(typeof(ZDOMan));
                var peers = new List<ZDOMan.ZDOPeer>();
                for (int i = 0; i < 4; i++) peers.Add((ZDOMan.ZDOPeer)FormatterServices.GetUninitializedObject(typeof(ZDOMan.ZDOPeer)));
                AccessTools.Field(typeof(ZDOMan), "m_peers").SetValue(man, peers);

                man.SendZDOToPeers2(1f);

                Check(s_sends == 0, "the scheduler sent on top of another mod's replacement");
                Check(logged.Exists(line => line.Contains("SendIntervalMs isn't used")), "the scheduler didn't run or didn't say it stood aside");
            }
            finally
            {
                Plugin.logger.LogEvent -= listen;
                feature.UnpatchSelf();
                stub.UnpatchSelf();
                Configuration.sendIntervalMs.Value = interval;
            }
        });
        QueueLimit(test);
    }

    private static void QueueLimit(Action<string, Action> test)
    {
        test("the send queue limit is left to another mod that already replaced it", () =>
        {
            var feature = new Harmony("Serverbound.Tests.SendScheduler.Queue");
            var other = new Harmony("Serverbound.Tests.SendScheduler.OtherQueue");
            MethodInfo sendZdos = AccessTools.DeclaredMethod(typeof(ZDOMan), "SendZDOs");
            MethodInfo queueSize = AccessTools.Method(typeof(Networking), nameof(Networking.QueueSize));
            Plugin.logger ??= new ManualLogSource("offline Serverbound");
            var logged = new List<string>();
            EventHandler<LogEventArgs> listen = (_, e) => logged.Add(e.Data.ToString());
            Plugin.logger.LogEvent += listen;
            try
            {
                feature.CreateClassProcessor(typeof(Networking.ZDOMan_SendZDOs_Patch)).Patch();
                Check(PatchProcessor.GetCurrentInstructions(sendZdos).Count(code => code.Calls(queueSize)) == 2, "the queue limit wasn't replaced on its own");
                Check(Networking.ZDOMan_SendZDOs_Patch.s_applied, "the queue limit wasn't marked as ours");

                other.Patch(sendZdos, transpiler: new HarmonyMethod(typeof(SendSchedulerTests), nameof(OtherQueueLimit)));
                List<CodeInstruction> code = PatchProcessor.GetCurrentInstructions(sendZdos);
                Check(!code.Any(c => c.Calls(queueSize)) && code.Count(c => c.LoadsConstant(20480)) == 2, "replaced another mod's queue limit");
                Check(!Networking.ZDOMan_SendZDOs_Patch.s_applied, "the queue stats still assume our limit");
                Check(logged.Exists(line => line.Contains("QueueSizeKB and the send queue stats aren't used")), "didn't say it left the queue limit alone");
                Check(!logged.Exists(line => line.Contains("The game changed this method")), "blamed a game change for another mod's limit");
            }
            finally
            {
                Plugin.logger.LogEvent -= listen;
                other.UnpatchSelf();
                feature.UnpatchSelf();
            }
        });
    }

    private static IEnumerable<CodeInstruction> OtherQueueLimit(IEnumerable<CodeInstruction> instructions) =>
        instructions.Select(code => code.LoadsConstant(10240) ? new CodeInstruction(OpCodes.Ldc_I4, 20480) { labels = code.labels, blocks = code.blocks } : code);

    private static bool Count()
    {
        s_sends++;
        return false;
    }

    private static bool Replace() => false;

    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
}
