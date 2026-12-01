#nullable disable
using HarmonyLib;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

namespace Serverbound
{
	/*
		Valheim 1.0 added `Player.m_localPlayer.X()` calls to code that in vanilla only ever
		runs on a client -- the owner of an object, or every instance of it. Once this mod makes
		the dedicated server instantiate and own world objects, that code runs on the server too,
		where Player.m_localPlayer is always null.

		The helpers below stand in for those member calls and return what "no local player"
		should mean. `NullSafeLocalPlayer` is a transpiler body that swaps them in.
	*/
	public static class ServerSafe
	{
		public static ZDOID LocalPlayerZDOID()
		{
			return Player.m_localPlayer ? Player.m_localPlayer.GetZDOID() : ZDOID.None;
		}

		public static long LocalPlayerID()
		{
			return Player.m_localPlayer ? Player.m_localPlayer.GetPlayerID() : 0L;
		}

		public static long LocalPlayerPeerID()
		{
			return Player.m_localPlayer ? ZNet.GetUID() : 0L;
		}

		public static string LocalPlayerName()
		{
			return Player.m_localPlayer ? Player.m_localPlayer.GetPlayerName() : "";
		}

		private static readonly Dictionary<string, MethodInfo> Replacements = new Dictionary<string, MethodInfo>
		{
			{ nameof(Character.GetZDOID), AccessTools.Method(typeof(ServerSafe), nameof(LocalPlayerZDOID)) },
			{ nameof(Player.GetPlayerID), AccessTools.Method(typeof(ServerSafe), nameof(LocalPlayerID)) },
			{ nameof(Player.GetPlayerName), AccessTools.Method(typeof(ServerSafe), nameof(LocalPlayerName)) },
		};

		private static readonly FieldInfo localPlayer = AccessTools.Field(typeof(Player), nameof(Player.m_localPlayer));
		private static readonly MethodInfo znetGetUid = AccessTools.Method(typeof(ZNet), nameof(ZNet.GetUID));
		private static readonly MethodInfo localPlayerPeerId = AccessTools.Method(typeof(ServerSafe), nameof(LocalPlayerPeerID));
		private static readonly FieldInfo crafterIdField = AccessTools.Field(typeof(ItemDrop.ItemData), nameof(ItemDrop.ItemData.m_crafterID));

		private static bool Replacement(CodeInstruction code) =>
			code.opcode == OpCodes.Callvirt && code.operand is MethodInfo callee
			&& callee.DeclaringType.IsAssignableFrom(typeof(Player)) && Replacements.ContainsKey(callee.Name);

		private static bool StoresCrafterId(CodeInstruction code) => code.StoresField(crafterIdField);

		private static int[] FindLocalPlayerSites(List<CodeInstruction> codes) =>
			Enumerable.Range(0, codes.Count).Where(i => ILMatch.Shape(codes, i, ILMatch.Loads(localPlayer), Replacement)).ToArray();

		private static void ReplaceLocalPlayerSites(List<CodeInstruction> codes, int[] sites)
		{
			for (int s = sites.Length - 1; s >= 0; s--)
			{
				int i = sites[s];
				CodeInstruction call = new CodeInstruction(OpCodes.Call, Replacements[((MethodInfo)codes[i + 1].operand).Name]);
				call.labels.AddRange(codes[i].labels);
				call.blocks.AddRange(codes[i].blocks);
				codes[i] = call;
				codes.RemoveAt(i + 1);
			}
		}

		/*
			Replaces each `ldsfld Player::m_localPlayer; callvirt GetZDOID|GetPlayerID|GetPlayerName`
			pair with a call to the matching helper. Labels and blocks on the first instruction
			are retained; the second instruction must have none.

			`expected` is how many pairs the method had when the patch was written. A different count
			means the game changed the method, so it is logged -- a transpiler that silently stops
			matching is exactly how these regressions go unnoticed.
		*/
		public static IEnumerable<CodeInstruction> NullSafeLocalPlayer(IEnumerable<CodeInstruction> instructions, MethodBase original, int expected)
		{
			List<CodeInstruction> codes = instructions.Select(i => new CodeInstruction(i)).ToList();
			int[] sites = FindLocalPlayerSites(codes);
			bool matched = sites.Length == expected && sites.All(i => ILMatch.Plain(codes[i + 1]));
			CoreVerification.Record(original, matched);
			if (!matched)
			{
				Plugin.logger.LogWarning($"{original.DeclaringType.Name}.{original.Name}: found {sites.Length} Player.m_localPlayer call(s), expected {expected}. The game changed this method; it was left unchanged and the patch needs reviewing.");
				return codes;
			}
			ReplaceLocalPlayerSites(codes, sites);
			return codes;
		}

		/*
			Valheim 1.0.16-1.0.21 reads both m_crafterID and m_crafterName from Player.m_localPlayer
			(2 pairs, no ZNet.GetUID call). Valheim 1.0.32 reads m_crafterID from ZNet.GetUID() and
			m_crafterName from Player.m_localPlayer.GetPlayerName() (1 ZNet.GetUID -> m_crafterID
			write and 1 local-player pair). On a dedicated server both are guarded so no server UID
			or blank "Crafted by:" tooltip is recorded.
		*/
		public static IEnumerable<CodeInstruction> NullSafeCookingCrafter(IEnumerable<CodeInstruction> instructions, MethodBase original)
		{
			List<CodeInstruction> codes = instructions.Select(i => new CodeInstruction(i)).ToList();
			int totalUidCalls = codes.Count(c => c.Calls(znetGetUid));
			if (totalUidCalls == 0)
			{
				return NullSafeLocalPlayer(codes, original, expected: 2);
			}

			int[] uidSites = Enumerable.Range(0, codes.Count)
				.Where(i => ILMatch.Shape(codes, i, ILMatch.Calls(znetGetUid), StoresCrafterId))
				.ToArray();
			int[] sites = FindLocalPlayerSites(codes);
			bool matched = totalUidCalls == 1 && uidSites.Length == 1 && sites.Length == 1 && ILMatch.Plain(codes[sites[0] + 1]);
			CoreVerification.Record(original, matched);
			if (!matched)
			{
				Plugin.logger.LogWarning($"{original.DeclaringType.Name}.{original.Name}: found {sites.Length} Player.m_localPlayer call(s) and {uidSites.Length}/{totalUidCalls} ZNet.GetUID -> m_crafterID site(s). The game changed this method; it was left unchanged and the patch needs reviewing.");
				return codes;
			}

			codes[uidSites[0]].opcode = OpCodes.Call;
			codes[uidSites[0]].operand = localPlayerPeerId;
			ReplaceLocalPlayerSites(codes, sites);
			return codes;
		}
	}
}
