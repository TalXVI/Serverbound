#nullable disable
using Serverbound.FeatureModel;
using HarmonyLib;
using Serverbound.Settings;
using Steamworks;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using UnityEngine;

namespace Serverbound.Features
{
	/*
		The server-side part of BetterNetworking by CW-Jesse (MIT,
		https://github.com/CW-Jesse/valheim-betternetworking): raises the two limits on how fast the
		server sends world data to each player.

		With this mod the server sends the updates of every object it simulates, so the limits are
		reached sooner than on a vanilla server -- mostly in bursts, when a player enters a new area
		or comes out of a portal. Clients stay vanilla. BetterNetworking's compression is not
		included: it needs the mod on both ends.
	*/
	public class Networking : IFeature
	{
		private const int VanillaQueueSize = 10240;

		public bool FeatureEnabled()
		{
			return Configuration.networkingEnabled.Value;
		}

		public static int QueueSize()
		{
			return Mathf.Clamp(Configuration.networkQueueSizeKB.Value, 10, 80) * 1024;
		}

		[HarmonyPatch(typeof(ZDOMan), "SendZDOs")]
		public static class ZDOMan_SendZDOs_Patch
		/*
			SendZDOs sends nothing to a peer while more than 10 KB is queued for it, and otherwise sends
			at most 10 KB minus what is queued. It runs 20 times a second, so ~200 KB/s per player at
			best. Both uses of the constant are replaced by the configured size.

			Other mods raise the same limit. Runs last, so if one already replaced the constants we
			leave theirs alone instead of both claiming it.
		*/
		{
			private static readonly MethodInfo queueSize = AccessTools.Method(typeof(Networking), nameof(QueueSize));

			// Whether QueueSizeKB is the limit SendZDOs actually uses. The stats only mean something then.
			internal static bool s_applied;

			// The transpiler reruns every time another mod patches SendZDOs, so only log when the answer changes.
			private static string s_reported;

			[HarmonyPriority(Priority.Last)]
			static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
			{
				List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
				int found = codes.Count(code => code.LoadsConstant(VanillaQueueSize));
				s_applied = found == 2;
				if (!s_applied)
				{
					string method = $"{__originalMethod.DeclaringType.Name}.{__originalMethod.Name}";
					if (PatchProcessor.GetOriginalInstructions(__originalMethod).Count(code => code.LoadsConstant(VanillaQueueSize)) != 2)
					{
						Report($"{method}: found {found} send queue limit(s), expected 2. The game changed this method; it was left unchanged and the patch needs reviewing.", warning: true);
					}
					else
					{
						Report($"Networking: another mod already sets the send queue limit in {method}, so QueueSizeKB and the send queue stats aren't used.");
					}
					return codes;
				}
				for (int i = 0; i < codes.Count; i++)
				{
					if (codes[i].LoadsConstant(VanillaQueueSize))
					{
						CodeInstruction call = new CodeInstruction(OpCodes.Call, queueSize);
						call.labels.AddRange(codes[i].labels);
						call.blocks.AddRange(codes[i].blocks);
						codes[i] = call;
					}
				}
				Report($"Networking: send queue {QueueSize() / 1024} KB per player");
				return codes;
			}

			private static void Report(string message, bool warning = false)
			{
				if (message == s_reported)
				{
					return;
				}
				s_reported = message;
				if (warning)
				{
					Plugin.logger.LogWarning(message);
				}
				else
				{
					Plugin.logger.LogInfo(message);
				}
			}

			static void Prefix(ZDOMan.ZDOPeer peer, bool flush)
			{
				Stats.Record(peer.m_peer, flush);
			}
		}

		[HarmonyPatch(typeof(ZSteamSocket), "RegisterGlobalCallbacks")]
		public static class ZSteamSocket_RegisterGlobalCallbacks_Patch
		/*
			Valheim sets Steam's send rate to exactly 150 KB/s per connection here. Set the configured
			range after it. Crossplay (PlayFab) connections do not use this setting.

			Other mods set this range too. Runs last, and if the range is no longer Valheim's (and not
			ours from an earlier call) somebody else owns it, so we leave it alone.
		*/
		{
			private const int VanillaSendRate = 153600;
			private static bool s_yieldLogged;

			[HarmonyPriority(Priority.Last)]
			static void Postfix()
			{
				int max = Configuration.networkSendRateMaxKB.Value * 1024;
				int min = Math.Min(Configuration.networkSendRateMinKB.Value * 1024, max);
				int currentMin = GetSteamConfig(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMin);
				int currentMax = GetSteamConfig(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMax);
				if (currentMin == min && currentMax == max)
				{
					return;
				}
				if (currentMin != VanillaSendRate || currentMax != VanillaSendRate)
				{
					if (!s_yieldLogged)
					{
						s_yieldLogged = true;
						Plugin.logger.LogInfo($"Networking: another mod already set Steam's send rate to {currentMin / 1024}-{currentMax / 1024} KB/s, so SteamSendRateMinKB and SteamSendRateMaxKB aren't used.");
					}
					return;
				}
				SetSteamConfig(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMin, min);
				SetSteamConfig(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMax, max);
				Plugin.logger.LogInfo($"Networking: Steam send rate {min / 1024}-{max / 1024} KB/s");
			}

			private static int GetSteamConfig(ESteamNetworkingConfigValue key)
			{
				GCHandle handle = GCHandle.Alloc(0, GCHandleType.Pinned);
				try
				{
					ulong size = sizeof(int);
					SteamGameServerNetworkingUtils.GetConfigValue(key, ESteamNetworkingConfigScope.k_ESteamNetworkingConfig_Global, IntPtr.Zero, out _, handle.AddrOfPinnedObject(), ref size);
					return (int)handle.Target;
				}
				finally
				{
					handle.Free();
				}
			}

			private static void SetSteamConfig(ESteamNetworkingConfigValue key, int value)
			{
				GCHandle handle = GCHandle.Alloc(value, GCHandleType.Pinned);
				try
				{
					SteamGameServerNetworkingUtils.SetConfigValue(key, ESteamNetworkingConfigScope.k_ESteamNetworkingConfig_Global, IntPtr.Zero, ESteamNetworkingConfigDataType.k_ESteamNetworkingConfig_Int32, handle.AddrOfPinnedObject());
				}
				finally
				{
					handle.Free();
				}
			}
		}

		/*
			How often each player's send queue was too full for SendZDOs to send anything, so the
			effect of QueueSizeKB can be measured instead of guessed.
		*/
		private static class Stats
		{
			private class PeerStats
			{
				public string name;
				public int ticks;
				public int full;
				public int maxQueued;
			}

			private static readonly Dictionary<long, PeerStats> s_peers = new Dictionary<long, PeerStats>();
			private static float s_nextReport = -1f;

			public static void Record(ZNetPeer peer, bool flush)
			{
				int minutes = Configuration.networkStatsMinutes.Value;
				if (minutes <= 0 || !ZDOMan_SendZDOs_Patch.s_applied || flush || peer == null || peer.m_socket == null)
				{
					return;
				}
				int queued = peer.m_socket.GetSendQueueSize();
				if (!s_peers.TryGetValue(peer.m_uid, out PeerStats stats))
				{
					stats = new PeerStats();
					s_peers[peer.m_uid] = stats;
				}
				stats.name = peer.m_playerName;
				stats.ticks++;
				// The same test SendZDOs makes: under 2 KB of room left means nothing is sent.
				if (QueueSize() - queued < 2048)
				{
					stats.full++;
				}
				stats.maxQueued = Math.Max(stats.maxQueued, queued);

				float now = Time.realtimeSinceStartup;
				if (s_nextReport < 0f)
				{
					s_nextReport = now + minutes * 60f;
				}
				else if (now >= s_nextReport)
				{
					Report();
					s_nextReport = now + minutes * 60f;
				}
			}

			private static void Report()
			{
				foreach (PeerStats stats in s_peers.Values)
				{
					Plugin.logger.LogInfo($"Networking {stats.name}: send queue full in {100f * stats.full / stats.ticks:0.0}% of {stats.ticks} send ticks, at most {stats.maxQueued / 1024} of {QueueSize() / 1024} KB queued");
				}
				s_peers.Clear();
			}
		}
	}
}
