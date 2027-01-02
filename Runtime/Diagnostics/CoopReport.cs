using System;
using System.Globalization;
using System.IO;
using System.Text;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
	public static class CoopReport
	{
		public static string Write(CoopBehaviour coop)
		{
			try
			{
				string dir = Path.Combine(BepInEx.Paths.GameRootPath, "debug");
				string path = WriteUniqueDebugFile(dir, "coop-report-" + SessionRole(coop).ToLowerInvariant(), Build(coop), DateTime.Now);
				return "Report written: " + path;
			}
			catch (Exception e)
			{
				Plugin.Logger.LogError("[CoopReport] Export failed: " + e);
				return "Report failed: " + e.Message;
			}
		}

		internal static string WriteUniqueDebugFile(string directory, string prefix, string content, DateTime timestamp)
		{
			Directory.CreateDirectory(directory);
			// Different copies can generate a same-role snapshot in the same millisecond.
			string name = prefix + "-" + timestamp.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) +
				"-" + Guid.NewGuid().ToString("N") + ".txt";
			string path = Path.Combine(directory, name);
			WriteNewDebugFile(path, content);
			return path;
		}

		private static void WriteNewDebugFile(string path, string content)
		{
			using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
			using (var writer = new StreamWriter(stream, Encoding.UTF8))
				writer.Write(content);
		}

		/// <summary>DLLs under <c>BepInEx/plugins</c> in mod folders (or loose in the root) that hold no
		/// loaded plugin, relative to the plugins folder. Folders with a loaded plugin are skipped as
		/// a whole: their other DLLs are that plugin's libraries.</summary>
		private static System.Collections.Generic.List<string> UnloadedPluginFiles()
		{
			var result = new System.Collections.Generic.List<string>();
			try
			{
				string root = BepInEx.Paths.PluginPath;
				if (!Directory.Exists(root)) return result;
				var loadedUnits = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
				foreach (var plugin in BepInEx.Bootstrap.Chainloader.PluginInfos.Values)
					if (plugin != null && Sync.ModCatalog.TryUnit(root, plugin.Location, out string folder, out string relative))
						loadedUnits.Add(folder.Length > 0 ? folder : relative);
				foreach (string file in Directory.GetFiles(root, "*.dll", SearchOption.AllDirectories))
				{
					if (!Sync.ModCatalog.TryUnit(root, file, out string folder, out string relative)) continue;
					if (loadedUnits.Contains(folder.Length > 0 ? folder : relative)) continue;
					result.Add(folder.Length > 0 ? folder + "/" + relative : relative);
				}
			}
			catch (Exception e) { result.Add("(could not list: " + e.Message + ")"); }
			return result;
		}

		internal static string SessionRole(CoopBehaviour coop) =>
			coop?.IsBubbleHosting == true ? "EmbeddedHost" :
			(coop?.Dedicated?.State ?? DedicatedClientState.Idle) != DedicatedClientState.Idle ? "WorldServerClient" : "none";

		internal static string ActiveProtocolVersion(CoopBehaviour coop) =>
			coop?.IsDedicatedActive == true || coop?.IsBubbleHosting == true
				? Protocol.Version.ToString(CultureInfo.InvariantCulture)
				: "none";

		internal static void AppendWorldServerLink(StringBuilder sb, CoopBehaviour coop, string roleKey)
		{
			var session = coop?.Dedicated;
			bool linked = session?.IsActive == true && session.IsConnected;
			Put(sb, roleKey, SessionRole(coop));
			Put(sb, "net.state", session?.State ?? DedicatedClientState.Idle);
			Put(sb, "net.connected", linked);
			Put(sb, "net.published", linked && session.HasPublishedWorldSession);
			Put(sb, "net.myNetId", linked ? session.AssignedNetId : 0u);
			var clock = linked ? coop.SessionClock : null;
			bool sampled = clock?.HasSample == true;
			Put(sb, "net.rtt.ms", sampled ? clock.RttMs.ToString("0.###", CultureInfo.InvariantCulture) : "unknown");
			Put(sb, "net.clockOffset.ms", sampled ? clock.OffsetMs.ToString("0.###", CultureInfo.InvariantCulture) : "unknown");
			Put(sb, "net.serverTick.ms", sampled ? clock.ServerTick.ToString(CultureInfo.InvariantCulture) : "unknown");
		}

		private static void AppendWorldServerRoster(StringBuilder sb, DedicatedClientSession session)
		{
			var scope = session?.AuthorityInternal;
			bool live = session?.HasPublishedWorldSession == true && session.IsConnected;
			if (!live || scope?.HasBubbleAssignment != true || scope.LocalNetId == 0u ||
				scope.LocalNetId != session.AssignedNetId)
			{
				Put(sb, "roster.state", live ? "awaiting bubble" : "not live");
				Put(sb, "roster.count", 0);
				return;
			}

			Put(sb, "net.bubble.id", scope.ActiveBubbleId);
			Put(sb, "net.bubble.epoch", scope.ActiveBubbleEpoch);
			Put(sb, "net.peers", session.Bubbles.OtherMemberCount);
			var roster = session.LatestCrewRoster;
			bool hasRoster = session.PlayerId != Guid.Empty && roster?.LocalPlayerId == session.PlayerId;
			Put(sb, "roster.state", hasRoster ? "current bubble" : "membership only");
			uint[] members = session.Bubbles.CopyMemberNetIds();
			Put(sb, "roster.count", members.Length);
			for (int i = 0; i < members.Length; i++)
			{
				uint id = members[i];
				string name = hasRoster ? session.ResolveOnlinePlayerName(id) : null;
				if (string.IsNullOrWhiteSpace(name)) name = id == scope.LocalNetId ? session.LocalPlayerName : "unknown";
				ushort ping = OnlinePlayerEntryDto.UnknownPing;
				if (hasRoster && roster.OnlinePlayers != null)
				{
					foreach (var row in roster.OnlinePlayers)
					{
						if (row?.NetId != id) continue;
						ping = row.PingMs;
						break;
					}
				}
				Put(sb, "roster." + i, "id=" + id + "; name=" + SafeDisplayName(name) +
					"; local=" + (id == scope.LocalNetId) + "; bubbleLeader=" + (id == scope.LeaderNetId) +
					"; ping=" + (ping == OnlinePlayerEntryDto.UnknownPing ? "unknown" : ping.ToString(CultureInfo.InvariantCulture)));
			}
		}

		private static void AppendWorldServerJoin(StringBuilder sb, DedicatedClientSession session)
		{
			if (session == null) return;
			Put(sb, "net.lastReject", session.LastRejectReason);
			// The UI and existing log tail keep the free-form details. Do not copy
			// endpoint addresses, filesystem paths or arbitrary server text into the summary.
			Put(sb, "net.hasErrorDetail", !string.IsNullOrEmpty(session.LastError));
			Put(sb, "net.hasDisconnectDetail", !string.IsNullOrEmpty(session.LastDisconnectReason));
			if (!session.IsActive) return;
			Put(sb, "join.templateReady", session.Bootstrap.TemplateReady);
			Put(sb, "join.bootstrapReady", session.Bootstrap.BootstrapReady);
		}

		private static string SafeDisplayName(string text)
		{
			if (string.IsNullOrEmpty(text)) return "";
			int len = Math.Min(text.Length, 64);
			var line = new StringBuilder(len);
			for (int i = 0; i < len; i++)
			{
				char c = text[i];
				line.Append(char.IsControl(c) || c == '\u2028' || c == '\u2029' ? ' ' : c);
			}
			return line.ToString();
		}

		internal static string Build(CoopBehaviour coop)
		{
			var sb = new StringBuilder(4096);
			Put(sb, "generated.utc", DateTime.UtcNow.ToString("O"));
			Put(sb, "generated.local", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
			Put(sb, "mod.version", Plugin.Version);
			Put(sb, "mod.edition", Plugin.Edition);
			Put(sb, "protocol.version", ActiveProtocolVersion(coop));
			Put(sb, "unity.version", Application.unityVersion);
			Put(sb, "application.version", Application.version);
			Put(sb, "logging.enabled", Plugin.Logger.Enabled);
			Put(sb, "game.playing", GameState.playing);
			Section(sb, "water", () => coop?.CrestWater?.AppendDiagnostics(sb, coop));
			Section(sb, "plugins", () =>
			{
				foreach (var plugin in BepInEx.Bootstrap.Chainloader.PluginInfos.Values)
					Put(sb, "plugin", plugin.Metadata.GUID + " " + plugin.Metadata.Version);
				// A plugin that throws while the loader starts it is dropped from PluginInfos, so the
				// list above and the mod comparison cannot see it. Its DLL is still on disk.
				foreach (string dll in UnloadedPluginFiles())
					Put(sb, "plugin.notLoaded", dll);
			});
			Section(sb, "player", () =>
			{
				Put(sb, "time.scale", Time.timeScale);
				Put(sb, "time.fixedStep", Time.fixedDeltaTime.ToString("0.0000"));
				Put(sb, "sun.timescale", Sun.sun == null ? "unknown" : Sun.sun.timescale.ToString("G4"));
				Put(sb, "sun.localTime", Sun.sun == null ? "unknown" : Sun.sun.localTime.ToString("0.00"));
				Put(sb, "needs", "sleep=" + PlayerNeeds.sleep.ToString("0.0") + "; sleepDebt=" + PlayerNeeds.sleepDebt.ToString("0.0") +
					"; water=" + PlayerNeeds.water.ToString("0.0") + "; food=" + PlayerNeeds.food.ToString("0.0") +
					"; foodDebt=" + PlayerNeeds.foodDebt.ToString("0.0") + "; vitamins=" + PlayerNeeds.vitamins.ToString("0.0") +
					"; protein=" + PlayerNeeds.protein.ToString("0.0") + "; alcohol=" + PlayerNeeds.alcohol.ToString("0.0"));
				Put(sb, "state", "inBed=" + (GameState.inBed != null) + "; sleeping=" + GameState.sleeping +
					"; recovering=" + GameState.recovering + "; loading=" + GameState.currentlyLoading +
					"; onBoat=" + (GameState.currentBoat != null) + "; cursorMenu=" + GameState.inCursorMenu);
			});
			AppendWorldServerLink(sb, coop, "net.role");
			AppendWorldServerJoin(sb, coop?.Dedicated);
			AppendWorldServerRoster(sb, coop?.Dedicated);
			if (coop != null)
			{
				Put(sb, "save.currentSlot", SaveSlots.currentSlot);
				Put(sb, "joinPause.active", coop.Pause != null && coop.Pause.Active);
				Put(sb, "joinPause.pending", coop.Pause == null ? 0 : coop.Pause.PendingCount);
				Section(sb, "session", () =>
				{
					Put(sb, "sleep", coop.Sleep == null ? "unknown" : coop.Sleep.SleepText);
					Put(sb, "host.timeScale", coop.Env == null || !coop.Env.HasHostState ? "unknown" : coop.Env.HostTimeScale.ToString("G4"));
					Put(sb, "wallet.shared", coop.Wallet != null && coop.Wallet.Shared);
					Put(sb, "player.boat", coop.Players == null ? "unknown" : coop.Players.LocalBoatIndex.ToString());
					if (coop.Voice != null)
					{
						string vmode = !Plugin.Cfg.VoiceEnabled.Value ? "off"
							: Plugin.Cfg.VoiceOpenMic.Value ? "open"
							: "ptt";
						Put(sb, "voice", string.Format(
							"mode={0} codec={1} rnnoise={2} speakers={3} tx={4} rx={5} fec={6} plc={7} inDrop={8}",
							vmode,
							coop.Voice.CodecReady ? "opus" : "err",
							coop.Voice.NativeRnnoiseReady,
							coop.Voice.ActiveSpeakersCount,
							coop.Voice.TxFrames,
							coop.Voice.RxFrames,
							coop.Voice.FecRecovered,
							coop.Voice.PlcFrames,
							coop.Voice.InboundDroppedDistance));
					}
				});
			}
			Put(sb, "patchHealth", PatchHealth.Summary);
			if (!string.IsNullOrEmpty(PatchHealth.Blocker))
				Put(sb, "patchHealth.blocker", PatchHealth.Blocker);
			if (!string.IsNullOrEmpty(PatchHealth.FaultedSets))
				Put(sb, "patchHealth.faulted", PatchHealth.FaultedSets);
			if (!string.IsNullOrEmpty(PatchHealth.ProblemDetails))
				Put(sb, "patchHealth.problems", PatchHealth.ProblemDetails);
			Put(sb, "patchHealth.details", PatchHealth.Details);
			Put(sb, "notice", CoopBehaviour.LastNotice);
			sb.AppendLine();
			sb.AppendLine("[acceptance telemetry]");
			Section(sb, "telemetry", () =>
			{
				if (coop?.Dedicated != null)
				{
					Put(sb, "telemetry.join", coop.Dedicated.Telemetry.ReadJoinSnapshot().FormatSummary());
					Put(sb, "telemetry.ops", coop.Dedicated.Telemetry.ReadOperationSnapshot().FormatSummary());
				}
				if (coop?.EmbeddedHost != null)
					Put(sb, "telemetry.embeddedTick", coop.EmbeddedHost.ReadTickCadenceSnapshot().FormatSummary());
			});
			sb.AppendLine();
			sb.AppendLine("[network traffic]");
			Put(sb, "traffic.tx.total", NetTrafficStats.TotalSentPackets + " pkts / " + NetTrafficStats.TotalSentBytes + " bytes");
			Put(sb, "traffic.rx.total", NetTrafficStats.TotalRecvPackets + " pkts / " + NetTrafficStats.TotalRecvBytes + " bytes");
			for (int i = 0; i < 256; i++)
			{
				long txP = NetTrafficStats.SentPackets[i];
				long txB = NetTrafficStats.SentBytes[i];
				long rxP = NetTrafficStats.RecvPackets[i];
				long rxB = NetTrafficStats.RecvBytes[i];
				if (txP == 0 && rxP == 0) continue;
				Put(sb, "traffic." + (MsgType)i, "tx=" + txP + "/" + txB + " rx=" + rxP + "/" + rxB);
			}
			sb.AppendLine();
			sb.AppendLine("[recent diagnostics]");
			string[] recent = Plugin.Logger.RecentSnapshot();
			for (int i = 0; i < recent.Length; i++) sb.AppendLine(recent[i]);
			sb.AppendLine();
			sb.AppendLine("[log, last lines, kept whether logging is on or not]");
			string[] trail = Plugin.Logger.TrailSnapshot();
			for (int i = 0; i < trail.Length; i++) sb.AppendLine(trail[i]);
			return sb.ToString();
		}

		/// <summary>A part of the report that reads live game state: if the game is not in a state
		/// to answer, the report says so and goes on.</summary>
		private static void Section(StringBuilder sb, string name, Action write)
		{
			try { write(); }
			catch (Exception e) { Put(sb, name + ".unavailable", e.GetType().Name + ": " + e.Message); }
		}

		private static void Put(StringBuilder sb, string key, object value)
		{
			sb.Append(key).Append(" = ").Append(value ?? "").AppendLine();
		}
	}
}
