using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
	/// <summary>
	/// Presents personal sleep and reports bed presence to the current WorldServer.
	/// The server alone determines when the world clock can accelerate. Local sleep, wake,
	/// recovery and onsen presentation remain local; unmodded Solo uses the game's own sleep.
	/// </summary>
	public sealed class SleepSync
	{
		public static SleepSync Instance { get; private set; }
		public const float FadeSeconds = 2.5f;
		private const float EntranceTimeout = 45f;
		/// <summary>A personal sleep recovers as if time ran this fast for the sleeper alone.</summary>
		public const float PersonalWarp = 4f;
		private const float PresencePeriod = 0.25f, PresenceResend = 2f;
		private const float RestedSleep = 99.99f;
		/// <summary>Sleep meter values at or above this threshold mark the player as rested.</summary>
		private const float NeedsSleepBelow = 99f;
		private const float AlarmPeriod = 10f;
		// The first crewmate up ends the shared sleep, and the others may not have felt the bottom yet.
		private const float SailedAsleepGrace = 3f;
		private const float DeferredEntranceRetryPeriod = 1f;
		public const float AfkThresholdSeconds = SharedSleepTiming.AfkThresholdSeconds;
		/// <summary>The game's recovery takes a few seconds plus the loading of the port.</summary>
		private const float MaxRecoverySeconds = 120f;

		/// <summary>The local player's needs before the game's own PlayerNeeds.LateUpdate.</summary>
		internal struct NeedsSnapshot
		{
			internal bool Captured;
			internal float Sleep, Debt, Food, FoodDebt, Water, Protein, Vitamins;
		}

		private readonly Dictionary<string, SleepAddress> _entrances = new Dictionary<string, SleepAddress>();
		private readonly Dictionary<string, SleepAddress> _deferredEntrances = new Dictionary<string, SleepAddress>();
		private readonly List<string> _appliedEntrances = new List<string>();
		private readonly Dictionary<GPButtonOnsenEntrance, string> _savedEntranceTexts = new Dictionary<GPButtonOnsenEntrance, string>();
		private readonly Dictionary<int, float> _alarmAt = new Dictionary<int, float>();
		private readonly HullGroundingCooldown _groundingAlarms = new HullGroundingCooldown();
		private SleepRequestMsg _pendingEntrance;
		private uint _nextRequest;
		private float _entranceRetryAt, _entrancePendingAge, _deferredEntranceRetryAt;
		private float _presenceAt, _presenceResendAt, _personalAge, _recoveryAge;
		private float _sailedAsleepAt = float.NegativeInfinity;
		private int _sentPresence = -1;
		private uint _sentTelemetryKey;
		private byte _sentMaxRate, _sentProxCap, _sentHazardFlags;
		private float _lastUrgentPresenceSentAt = float.NegativeInfinity;
		private bool _personal, _applying, _recovery, _restoreLookAfterMenu, _deferredWakeFade;
		private float _secondsSinceLocalInput;
		private float _nextPointerScanAt;
		private GoPointer[] _cachedPointers;
		private static bool DedicatedWarpActive => SessionGateway.IsDedicatedPlaying &&
			CoopBehaviour.Instance?.Env?.DedicatedWarpActive == true;
		private Coroutine _fade;
		public bool IsLocalAfk => SharedSleepTiming.IsAfk(_secondsSinceLocalInput);
		public bool ClientAsleep => _personal;
		/// <summary>Personal sleep and lying awake use local needs rules.</summary>
		internal bool AdjustsNeeds => _personal || GameState.inBed != null;
		internal bool BlockBedInput => SharedSleepTiming.BlockBedInput(
			SessionGateway.IsDedicatedPlaying, _personal, GameState.recovering, _personalAge);
		internal bool Connected => SessionGateway.IsGameplayConnected() &&
			CoopBehaviour.Instance?.Dedicated?.HasPublishedWorldSession == true;
		internal bool OwnsSleep => _personal;
		internal bool Applying => _applying;
		public string SleepText => _personal ? "personal" : "awake";

		public SleepSync() => Instance = this;

		private uint NextRequest()
		{
			if (++_nextRequest == 0) ++_nextRequest;
			return _nextRequest;
		}

		/// <summary>
		/// In a published WorldServer session, replace FallAsleep with local sleep.
		/// The server reconciles the reported presence with the other players' presence.
		/// </summary>
		internal void FallAsleep(SleepAddress input)
		{
			if (!Connected || _applying) return;
			if (_personal) return;
			bool tavern = input != null && input.Source == SleepSource.Tavern;
			// A house bed puts even a rested player to sleep. Alone that would only blink the
			// screen; in bed he still counts as wanting to sleep (see LocalPresence).
			bool dedicatedMooredOrHouse = SessionGateway.IsDedicatedActive && (CurrentBoatMoored() || GameState.currentHouse != null);
			if (!tavern && !dedicatedMooredOrHouse && !GameState.recovering && PlayerNeeds.sleep >= 99f) return;

			StartPersonalSleep(tavern);
		}

		private void StartPersonalSleep(bool tavern)
		{
			_personal = true;
			_recovery = false;
			_personalAge = 0f;
			GameState.sleepingInTavern = tavern;
			global::Sleep.timeskipSleep = false;
			PlayerNeedsUI.instance.CloseNeedsUI();
			MouseLook.ToggleMouseLook(false);
			SetNativeField("currentSleepDuration", 0f);
			Refs.SetPlayerControl(false);
			Fade(true);
			_presenceAt = PresencePeriod;
			Log("personal sleep starts" + (tavern ? " (tavern)" : "") + (GameState.recovering ? " (recovery)" : ""));
		}

		// A WorldServer clock alarm wakes only the local sleeper, not the entire world.
		internal bool CanWakeFromClockAlarm => Connected && !_applying && _personal &&
			!GameState.sleepingInTavern && !GameState.recovering;

		internal void WakeFromClockAlarm()
		{
			if (!CanWakeFromClockAlarm) return;
			Log("personal sleep ends: alarm clock");
			EndEffects(leaveBed: true);
		}

		private void Log(string text)
			=> Plugin.Logger.LogInfo("[SleepSync] " + text + " | sleep=" + PlayerNeeds.sleep.ToString("F1") +
			                         " debt=" + PlayerNeeds.sleepDebt.ToString("F1") + " water=" + PlayerNeeds.water.ToString("F1") +
			                         " food=" + PlayerNeeds.food.ToString("F1") + " foodDebt=" + PlayerNeeds.foodDebt.ToString("F1") +
			                         " vit=" + PlayerNeeds.vitamins.ToString("F1") + " prot=" + PlayerNeeds.protein.ToString("F1") +
			                         " inBed=" + (GameState.inBed != null) + " timeScale=" + Time.timeScale +
			                         " sun=" + (Sun.sun == null ? "?" : Sun.sun.timescale.ToString("G4")));

		/// <summary>
		/// Host: a boat was hit or takes in water. The game wakes its sleeper from that; a personal
		/// sleep is not the game's, so the host tells the players asleep on that boat.
		/// </summary>
		/// <param name="damaged">The transform of the boat's BoatDamage: the parent of its hulls.</param>
		/// <returns>False when nobody was told: no hull of the crew, or one was reported moments ago.</returns>
		internal bool BoatAlarm(Transform damaged)
		{
			if (!Connected || !SessionGateway.IsBubbleLeader() || damaged == null) return false;
			float now = Time.realtimeSinceStartup;
			int key = damaged.GetInstanceID();
			if (_alarmAt.TryGetValue(key, out float last) && now - last < AlarmPeriod) return false;
			_alarmAt[key] = now;
			bool sent = false;
			// Players are addressed by hull (BoatLocator), and a hull is a child of this transform.
			foreach (var hull in BoatLocator.FindBoats())
			{
				if (hull != null && hull.IsChildOf(damaged))
				{
					var notice = new GameplayNoticeMsg
					{
						Kind = GameplayNoticeKind.BoatAlarm,
						ActorNetId = 0u,
						Detail = BoatLocator.IndexOf(hull).ToString(),
					};
					SessionGateway.Send(notice, DeliveryMethod.ReliableOrdered);
					OnNotice(notice);
					sent = true;
				}
			}
			return sent;
		}

		/// <summary>
		/// The bottom scrapes a hull whose crew sleeps at sea. A crew aground can lie down again, so this
		/// repeats once a minute, like the game's own warning. The game looks only at the local player's
		/// hull, and the leader may be aboard another one, so everybody listens for himself.
		/// </summary>
		internal void GroundingAlarm(Transform body)
		{
			if (body == null || !SailsAsleep(body)) return;
			float now = Time.realtimeSinceStartup;
			int hull = body.GetInstanceID();
			if (!_groundingAlarms.Ready(hull, now)) return;
			if (SessionGateway.IsBubbleLeader() ? BoatAlarm(body) : WakeFromHull(body))
				_groundingAlarms.MarkSent(hull, now);
		}

		/// <summary>Only the leader's hulls are dynamic and collide, so it reports hits for every crew.</summary>
		internal void ImpactAlarm(Transform body)
		{
			if (SailsAsleep(body)) BoatAlarm(body);
		}

		// Hulls rub at a mooring as a matter of course, and a time skip does not sail.
		private bool SailsAsleep(Transform body)
			=> Connected && SailedAsleep() && !Moored(body);

		private bool SailedAsleep()
		{
			float now = Time.realtimeSinceStartup;
			if (CoopBehaviour.Instance?.Env?.SeaSleepRate > 1f) _sailedAsleepAt = now;
			return now - _sailedAsleepAt < SailedAsleepGrace;
		}

		private bool WakeFromHull(Transform body)
		{
			if (!_personal || GameState.recovering || GameState.currentBoat == null || !GameState.currentBoat.IsChildOf(body)) return false;
			Log("personal sleep ends: aground");
			EndEffects(SessionGateway.IsDedicatedPlaying);
			return true;
		}

		public void OnNotice(GameplayNoticeMsg msg)
		{
			if (msg == null || !Connected) return;
			if (msg.Kind == GameplayNoticeKind.SleepEnded && SessionGateway.IsDedicatedActive)
			{
				if (!GameState.recovering && (_personal || GameState.inBed != null || GameState.sleepingInTavern))
				{
					Log("dedicated sleep ended by server: " + msg.Detail);
					EndEffects(true);
				}
				return;
			}
			if (msg.Kind != GameplayNoticeKind.BoatAlarm || !_personal) return;
			// A passed-out player is brought round by the game's recovery, not by an alarm.
			if (GameState.recovering) return;
			if (int.TryParse(msg.Detail, out int index) && index == CoopBehaviour.Instance.Players.LocalBoatIndex)
			{
				Log("personal sleep ends: boat alarm");
				EndEffects(SessionGateway.IsDedicatedPlaying);
			}
		}

		/// <summary>A key pressed in bed gets the player up; that also ends his personal sleep.</summary>
		internal void LeftBed(bool fromSleepLoop)
		{
			if (!Connected || _applying) return;
			Log("left bed: " + (fromSleepLoop ? "player input" : "external LeaveBed") +
			    " personal=" + _personal + " warp=" + DedicatedWarpActive);
			if (_personal) EndEffects(false);
			_presenceAt = PresencePeriod;
		}

		internal void EntranceCommitted(GPButtonOnsenEntrance entrance)
		{
			if (!Connected || _applying || entrance == null) return;
			MarkEntranceSignOpen(entrance);
			var request = new SleepRequestMsg
			{
				RequestId = NextRequest(), Phase = SleepPhase.Awake,
				Address = AddressFor(entrance.transform, SleepSource.Onsen)
			};
			if (!string.IsNullOrEmpty(request.Address.Path))
				_entrances[request.Address.Path] = request.Address;
			SessionGateway.Send(request, DeliveryMethod.ReliableOrdered);
			_pendingEntrance = request;
			_entrancePendingAge = _entranceRetryAt = 0f;
		}

		internal void EntranceCommittedByCols(GameObject cols)
		{
			if (!Connected || _applying || cols == null) return;
			foreach (var entrance in Resources.FindObjectsOfTypeAll<GPButtonOnsenEntrance>())
			{
				if (entrance != null && entrance.gameObject.scene.IsValid() && entrance.cols == cols)
				{
					EntranceCommitted(entrance);
					return;
				}
			}
		}

		private static bool TryGetWorldServerSleepActor(NetPeer peer, out uint actor)
		{
			actor = 0;
			var client = CoopBehaviour.Instance?.Dedicated;
			if (client == null || !client.IsServerPeer(peer) || !SessionGateway.IsServerPushInDedicated(peer) ||
				(!(client.HasPublishedWorldSession && SessionGateway.IsGameplayConnected()) && !client.IsApplyingJoinCatchUp(peer)))
				return false;
			actor = SessionGateway.LocalNetId();
			return actor != 0;
		}

		public void OnSleepState(SleepStateMsg state, NetPeer peer)
		{
			if (state == null || !TryGetWorldServerSleepActor(peer, out uint myNetId)) return;
			if (state.EntranceCommitted && state.Entrance != null && state.Entrance.Source == SleepSource.Onsen &&
				!string.IsNullOrEmpty(state.Entrance.Path))
			{
				bool isNew = !_entrances.ContainsKey(state.Entrance.Path);
				_entrances[state.Entrance.Path] = state.Entrance;
				if (!ApplyEntrance(state.Entrance, out Vector3 worldPos, out bool hasPos))
					_deferredEntrances[state.Entrance.Path] = state.Entrance;
				if (isNew && state.Requester != 0 && state.Requester != myNetId)
					NotifyRemoteEntranceOpened(state.Requester, worldPos, hasPos);
			}
			if (_pendingEntrance != null && state.Requester == myNetId && state.RequestId == _pendingEntrance.RequestId)
				_pendingEntrance = null;
		}

		internal bool HasPendingCleanup => _restoreLookAfterMenu || _deferredWakeFade;

		internal void TickPendingCleanup()
		{
			if (_deferredWakeFade && !SleepFastForwardController.NeedWakeBarrier)
			{
				_deferredWakeFade = false;
				if (!_personal && !GameState.recovering && !RecoveryPatches.PassingOutInPlace)
					Fade(false);
			}
			if (_restoreLookAfterMenu && !MenuTakesInput())
			{
				_restoreLookAfterMenu = false;
				if (PresentationReady() && !ClientAsleep && !GameState.recovering && GameState.inBed == null)
					MouseLook.ToggleMouseLook(true);
			}
		}

		public void Tick(float dt)
		{
			TickPendingCleanup();
			if (!Connected)
			{
				if (_personal) Clear();
				return;
			}
			SailedAsleep();

			if (_deferredEntrances.Count != 0 && PresentationReady())
			{
				_deferredEntranceRetryAt += dt;
				if (_deferredEntranceRetryAt >= DeferredEntranceRetryPeriod)
				{
					_deferredEntranceRetryAt = 0f;
					_appliedEntrances.Clear();
					foreach (var entrance in _deferredEntrances)
						if (ApplyEntrance(entrance.Value))
							_appliedEntrances.Add(entrance.Key);
					for (int i = 0; i < _appliedEntrances.Count; i++)
						_deferredEntrances.Remove(_appliedEntrances[i]);
					_appliedEntrances.Clear();
				}
			}
			else _deferredEntranceRetryAt = 0f;

			// Not behind the pause check below: a client's recovery runs on its own clock while the
			// host's world is stopped. With the own clock stopped the game's recovery waits too.
			if (PresentationReady() && Time.timeScale > 0f) TickRecovery(dt);
			if (Paused() || !PresentationReady()) return;

			if (_pendingEntrance != null)
			{
				_entrancePendingAge += dt;
				_entranceRetryAt += dt;
				if (_entrancePendingAge >= EntranceTimeout)
				{
					_pendingEntrance = null;
				}
				else if (_entranceRetryAt >= 1f)
				{
					_entranceRetryAt = 0f;
					SessionGateway.Send(_pendingEntrance, DeliveryMethod.ReliableOrdered);
				}
			}

			UpdateLocalInputActivity(Time.unscaledDeltaTime);
			TickPersonal(dt);
			TickPresence(dt);
		}

		/// <summary>
		/// The game's recovery has no way out of its own waits. A stuck one leaves the flag set for
		/// good: a dark screen in a personal sleep, and in any case needs that stand still, no
		/// boarding and no autosave.
		/// </summary>
		private void TickRecovery(float dt)
		{
			if (!GameState.recovering)
			{
				_recoveryAge = 0f;
				return;
			}

			_recoveryAge += dt;
			if (_recoveryAge < MaxRecoverySeconds) return;
			Plugin.Logger.LogWarning("[SleepSync] The game's recovery did not finish in " +
			                         MaxRecoverySeconds + " s, ending it here");
			_recoveryAge = 0f;
			// What is left of the game's coroutines must not run later: it would take the fee and
			// give control back over whatever the player is doing then.
			RecoveryPatches.Cancel();
			VesselRelocationRunner.Cancel();
			GameState.recovering = false;
			if (global::Sleep.instance != null && global::Sleep.instance.recoveryText != null)
				global::Sleep.instance.recoveryText.text = "";
			if (_personal)
			{
				Log("personal sleep ends: recovery ended here");
				EndEffects(false);
				return;
			}

			// A bed and an open game menu hold the look for their own reasons.
			if (GameState.inBed != null) return;
			_restoreLookAfterMenu = MenuTakesInput();
			if (!_restoreLookAfterMenu) MouseLook.ToggleMouseLook(true);
			var coopResume = CoopBehaviour.Instance;
			if (coopResume != null && coopResume.HostPause != null)
				coopResume.HostPause.RestoreControlWhenReady();
		}

		private void TickPersonal(float dt)
		{
			var coop = CoopBehaviour.Instance;
			bool serverWarping = DedicatedWarpActive;
			// A bed counts immediately on WorldServer. Vanilla waits 3-6 seconds before
			// FallAsleep and never calls it for a rested crew member at sea.
			if (SharedSleepTiming.ShouldJoinWarp(serverWarping, GameState.inBed != null, ClientAsleep, GameState.recovering))
			{
				if (TooWeakToSleep())
				{
					Log("leaving bed: too weak for server sleep");
					EndEffects(true);
					return;
				}
				StartPersonalSleep(GameState.sleepingInTavern);
			}
			if (!_personal) return;
			_personalAge += dt;
			// The game's recovery (passed out from thirst, hunger, sinking) keeps the screen dark
			// for its own text and wakes the player itself when it is done.
			if (GameState.recovering)
			{
				_recovery = true;
				return;
			}

			if (serverWarping && TooWeakToSleep())
			{
				Log("personal sleep ends: too weak during server warp");
				EndEffects(true);
				return;
			}
			if (_personalAge < SharedSleepTiming.FadeInSeconds) return;

			// SleepEnded completes the group sleep. If someone gets up, the others
			// resume personal sleep until rested, just as on a shared sleep cancellation.
			bool rested = !serverWarping && PlayerNeeds.sleep >= RestedSleep;
			bool keyWake = GameState.inBed == null && !MenuTakesInput() && !Runtime.CoopKeybinds.SuppressGameplayInput &&
			               !(coop != null && (coop.CoopMenuOpen || coop.ModalOverlayOpen || coop.MenuTypingText)) && Input.anyKeyDown;
			if (!_recovery && !rested && !keyWake) return;
			Log("personal sleep ends: " + (_recovery ? "recovery done" : rested ? "rested" : "key") +
			    " after " + _personalAge.ToString("F0") + "s");
			EndEffects(false);
		}

		/// <summary>Report changes and renew presence while the WorldServer session is live.</summary>
		private void TickPresence(float dt)
		{
			_presenceAt += dt;
			_presenceResendAt += dt;
			bool isLeader = SessionGateway.IsHostOrBubbleLeader();
			if (!isLeader && _presenceAt < PresencePeriod) return;
			// Only hazard telemetry can make a leader send before the ordinary presence period.
			byte telemetryFlags = 0;
			SleepFastForwardController.FillPresenceTelemetry(
				isLeader, ref telemetryFlags, out byte maxRate, out byte sustRate, out byte proxCap, out byte hazards);

			bool urgentSafetyDrop = isLeader && Time.unscaledTime - _lastUrgentPresenceSentAt >= 0.05f &&
				((_sentProxCap > 0 && proxCap > 0 && proxCap < _sentProxCap) ||
				 (_sentMaxRate > 0 && maxRate > 0 && maxRate < _sentMaxRate) ||
				 (((hazards & (SleepPresenceMsg.HazardHeavyStorm | SleepPresenceMsg.HazardMenuOpen)) != 0) &&
				  ((_sentHazardFlags & (SleepPresenceMsg.HazardHeavyStorm | SleepPresenceMsg.HazardMenuOpen)) !=
				   (hazards & (SleepPresenceMsg.HazardHeavyStorm | SleepPresenceMsg.HazardMenuOpen)))));

			if (!urgentSafetyDrop && _presenceAt < PresencePeriod) return;
			byte mine = (byte)(LocalPresence() | telemetryFlags);
			_presenceAt = 0f;
			uint telemetryKey = ((uint)maxRate << 24) | ((uint)sustRate << 16) | ((uint)proxCap << 8) | hazards;
			if (mine != _sentPresence || telemetryKey != _sentTelemetryKey || _presenceResendAt >= PresenceResend)
			{
				SendPresence(mine, maxRate, sustRate, proxCap, hazards, telemetryKey);
				if (urgentSafetyDrop) _lastUrgentPresenceSentAt = Time.unscaledTime;
			}
		}

		private void SendPresence(byte flags, byte maxRate, byte sustRate, byte proxCap, byte hazards, uint telemetryKey)
		{
			SessionGateway.Send(new SleepPresenceMsg
			{
				Flags = flags,
				MaxSupportedSeaRate = maxRate,
				SustainableSeaRate = sustRate,
				ProximityCapRate = proxCap,
				HazardFlags = hazards,
			}, DeliveryMethod.ReliableOrdered);
			_sentPresence = flags;
			_sentTelemetryKey = telemetryKey;
			_sentMaxRate = maxRate;
			_sentProxCap = proxCap;
			_sentHazardFlags = hazards;
			_presenceResendAt = 0f;
		}

		private byte LocalPresence()
		{
			byte flags = 0;
			bool inBed = GameState.inBed != null;
			// Being recovered is neither lying down nor asleep, wherever it happens: the crew's
			// shared sleep must not start over a recovery, and one going on stops for it.
			if (!GameState.recovering)
			{
				if (inBed) flags |= SleepPresenceMsg.InBed;
				if (_personal || (inBed && GameState.currentHouse != null)) flags |= SleepPresenceMsg.Wants;
			}
			float restedAt = DedicatedWarpActive ? RestedSleep : NeedsSleepBelow;
			if (PlayerNeeds.sleep >= restedAt) flags |= SleepPresenceMsg.Rested;
			// A house bed sleeps like a tavern night in the game (Sleep.Update: no waking when
			// rested, morning between 7 and 10); the flag only asks the host for that ending.
			if (GameState.sleepingInTavern || (inBed && GameState.currentHouse != null)) flags |= SleepPresenceMsg.Tavern;
			if (GameState.sleepingInTavern || GameState.currentBoat == null || CurrentBoatMoored() || CurrentBoatIsUnownedShowroom())
				flags |= SleepPresenceMsg.Timeskip;
			if (Sun.sun != null && Sun.sun.localTime >= 7f && Sun.sun.localTime < 10f)
				flags |= SleepPresenceMsg.MorningWindow;
			if (SessionGateway.IsDedicatedActive && !ClientAsleep && !GameState.recovering && !RecoveryPatches.PassingOutInPlace && IsLocalAfk)
				flags |= SleepPresenceMsg.Afk;
			return flags;
		}

		/// <summary>Water and food debt: below these the game does not put a player in a bed to
		/// sleep. Vitamins and protein: a night's drain away from passing out. A tavern feeds.</summary>
		private static bool TooWeakToSleep()
			=> !GameState.sleepingInTavern && (PlayerNeeds.water <= 10f || PlayerNeeds.foodDebt <= 10f ||
			                                   PlayerNeeds.vitamins <= 5f || PlayerNeeds.protein <= 5f);

		/// <summary>AFK spectators do not lose needs while WorldServer is skipping time.</summary>
		internal static float NeedsDeltaTime()
		{
			try
			{
				var sleep = Instance;
				var coop = CoopBehaviour.Instance;
				var env = coop != null ? coop.Env : null;
				if (SessionGateway.IsDedicatedActive)
				{
					bool warp = env != null && env.DedicatedWarpActive;
					if (warp && sleep != null && !sleep.ClientAsleep && sleep.IsLocalAfk)
						return 0f;
				}
				return Time.deltaTime;
			}
			catch (Exception error)
			{
				Plugin.Logger?.LogWarning("[SleepSync] NeedsDeltaTime failed: " + error.Message);
				return Time.deltaTime;
			}
		}

		/// <summary>Recover sleep locally and preserve nutrition while sleeping alone or lying awake.</summary>
		internal void AdjustNeeds(NeedsSnapshot before)
		{
			if (!AdjustsNeeds || Sun.sun == null) return;
			var coop = CoopBehaviour.Instance;
			var env = coop != null ? coop.Env : null;
			bool serverWarping = SessionGateway.IsDedicatedActive && env != null && env.DedicatedWarpActive;
			float scale = _personal && Time.timeScale > 0f && !HostPauseHolds() && !PauseHolds()
				? (serverWarping ? 1f : PersonalWarp)
				: 0f;
			bool tavern = GameState.sleepingInTavern;

			float amount = SleepPhysics.SimulatedUnscaledDelta * Sun.sun.timescale * scale * 8f;
			if (tavern) amount *= 4f;
			float debt = before.Debt;
			if (debt < 100f)
			{
				debt = Mathf.Min(100f, debt + amount);
				amount *= 0.2f;
			}

			PlayerNeeds.sleepDebt = debt;
			PlayerNeeds.sleep = Mathf.Min(100f, before.Sleep + amount);

			// A tavern night feeds the sleeper; during server night warp, nutrition drains at server clock speed.
			if (tavern || serverWarping) return;
			PlayerNeeds.food = before.Food;
			PlayerNeeds.foodDebt = before.FoodDebt;
			PlayerNeeds.water = before.Water;
			PlayerNeeds.protein = before.Protein;
			PlayerNeeds.vitamins = before.Vitamins;
		}

		internal void CancelForPassOut()
		{
			_deferredWakeFade = false;
			SleepFastForwardController.ForceRestoreAll();
			var behaviour = CoopBehaviour.Instance;
			if (_fade != null && behaviour != null)
			{
				try { behaviour.StopCoroutine(_fade); } catch { }
			}
			_fade = null;
			if (_personal)
			{
				_personal = false;
				_recovery = false;
				GameState.sleepingInTavern = false;
				global::Sleep.timeskipSleep = false;
				_presenceAt = PresencePeriod;
			}
		}

		internal void EndSoloSleepForRejoin()
		{
			_pendingEntrance = null;
			_entrancePendingAge = _entranceRetryAt = 0f;
			if (GameState.recovering || _personal) return;
			if (!GameState.sleeping && !GameState.eyesFullyClosed && !global::Sleep.timeskipSleep)
			{
				try
				{
					var nativeIdle = global::Sleep.instance;
					if (nativeIdle != null) nativeIdle.StopAllCoroutines();
					var camFade = Camera.main != null ? Camera.main.GetComponent<OVRScreenFade>() : null;
					if (Blackout.currentAlpha > 0.001f || (camFade != null && camFade.currentAlpha > 0.001f))
						Fade(false);
				}
				catch (Exception e)
				{
					Plugin.Logger.LogWarning("[SleepSync] EndSoloSleepForRejoin: " + e.Message);
				}
				return;
			}
			_applying = true;
			try
			{
				var native = global::Sleep.instance;
				if (native != null)
				{
					native.StopAllCoroutines();
					GameState.eyesFullyClosed = true;
					native.WakeUp();
					native.StopAllCoroutines();
				}
				else
				{
					GameState.sleeping = false;
					GameState.eyesFullyClosed = false;
					GameState.sleepingInTavern = false;
					global::Sleep.timeskipSleep = false;
				}
				Fade(false);
				if (GameState.inBed == null)
				{
					_restoreLookAfterMenu = MenuTakesInput();
					MouseLook.ToggleMouseLook(!_restoreLookAfterMenu);
					var coop = CoopBehaviour.Instance;
					if (coop != null && coop.HostPause != null)
						coop.HostPause.RestoreControlWhenReady();
				}
				if (HostPauseHolds() || PauseHolds()) Refs.SetPlayerControl(false);
				Log("ended offline solo sleep for fast rejoin");
			}
			catch (Exception e)
			{
				Plugin.Logger.LogWarning("[SleepSync] EndSoloSleepForRejoin: " + e.Message);
			}
			finally
			{
				_applying = false;
			}
		}

		/// <summary>Restores the local sleeper; a server decision can additionally release their bed.</summary>
		private void EndEffects(bool leaveBed)
		{
			bool hadEffects = _personal;
			_applying = true;
			try
			{
				_personal = _recovery = false;
				global::Sleep.timeskipSleep = false;
				_presenceAt = PresencePeriod;

				if (hadEffects)
				{
					GameState.sleepingInTavern = false;
					var coop = Runtime.CoopBehaviour.Instance;
					if (coop != null && coop.Dedicated != null)
						coop.Dedicated.FlushCharacterState(force: true);
				}
				try
				{
					if (leaveBed && GameState.inBed != null && global::Sleep.instance != null)
						global::Sleep.instance.LeaveBed();
				}
				finally
				{
					if (hadEffects)
					{
						if (SleepFastForwardController.TryArmWakeBarrier())
							_deferredWakeFade = true;
						else
							Fade(false);
						if (GameState.inBed == null)
						{
							_restoreLookAfterMenu = MenuTakesInput();
							MouseLook.ToggleMouseLook(!_restoreLookAfterMenu);
						}
					}
					if (hadEffects && GameState.inBed == null)
					{
						var coopResume = CoopBehaviour.Instance;
						if (coopResume != null && coopResume.HostPause != null)
							coopResume.HostPause.RestoreControlWhenReady();
					}
					if (HostPauseHolds() || PauseHolds()) Refs.SetPlayerControl(false);
					if (hadEffects) SetNativeField("sleepCooldown", 6f);
				}
			}
			finally
			{
				_applying = false;
			}
		}

		public void Clear()
		{
			bool hadDeferredFade = _deferredWakeFade;
			_deferredWakeFade = false;
			SleepFastForwardController.ForceRestoreAll();
			EndEffects(false);
			if (hadDeferredFade && !GameState.recovering && !RecoveryPatches.PassingOutInPlace)
				Fade(false);
			foreach (var kv in _savedEntranceTexts)
				if (kv.Key != null && kv.Key.text != null && (kv.Key.cols == null || kv.Key.cols.activeSelf))
					kv.Key.text.text = kv.Value;
			_savedEntranceTexts.Clear();
			_entrances.Clear();
			_deferredEntrances.Clear();
			_appliedEntrances.Clear();
			_deferredEntranceRetryAt = 0f;
			_alarmAt.Clear();
			_groundingAlarms.Clear();
			_sailedAsleepAt = float.NegativeInfinity;
			_pendingEntrance = null;
			_nextRequest = 0;
			_sentPresence = -1;
			_sentTelemetryKey = 0u;
			_sentMaxRate = 0;
			_sentProxCap = 0;
			_sentHazardFlags = 0;
			_lastUrgentPresenceSentAt = float.NegativeInfinity;
			_deferredWakeFade = false;
			_secondsSinceLocalInput = 0f;
			_personalAge = 0f;
			_recoveryAge = 0f;
			_nextPointerScanAt = 0f;
			_cachedPointers = null;
		}

		private void UpdateLocalInputActivity(float dt)
		{
			bool active = false;
			try
			{
				if (Input.anyKey || Input.GetMouseButton(0) || Input.GetMouseButton(1) || Input.GetMouseButton(2))
				{
					active = true;
				}
				else
				{
					float mx = Mathf.Abs(Input.GetAxisRaw("Mouse X"));
					float my = Mathf.Abs(Input.GetAxisRaw("Mouse Y"));
					float moveX = Mathf.Abs(Input.GetAxisRaw("Horizontal"));
					float moveY = Mathf.Abs(Input.GetAxisRaw("Vertical"));
					float scroll = Mathf.Abs(Input.mouseScrollDelta.y);
					if (mx > 0.01f || my > 0.01f || moveX > 0.05f || moveY > 0.05f || scroll > 0.01f ||
					    OVRInput.Get(OVRInput.Button.PrimaryIndexTrigger) ||
					    OVRInput.Get(OVRInput.Button.SecondaryIndexTrigger) ||
					    OVRInput.Get(OVRInput.Button.PrimaryHandTrigger) ||
					    OVRInput.Get(OVRInput.Button.SecondaryHandTrigger) ||
					    OVRInput.Get(OVRInput.Axis2D.PrimaryThumbstick).sqrMagnitude > 0.01f ||
					    OVRInput.Get(OVRInput.Axis2D.SecondaryThumbstick).sqrMagnitude > 0.01f ||
					    HasActivePointerControl())
					{
						active = true;
					}
				}
			}
			catch { }
			_secondsSinceLocalInput = active ? 0f : Mathf.Min(86400f, _secondsSinceLocalInput + Math.Max(0f, dt));
		}

		private bool HasActivePointerControl()
		{
			float now = Time.unscaledTime;
			bool needScan = _cachedPointers == null || _cachedPointers.Length == 0;
			if (!needScan)
			{
				for (int i = 0; i < _cachedPointers.Length; i++)
				{
					if (_cachedPointers[i] == null) { needScan = true; break; }
				}
			}
			if (needScan && now >= _nextPointerScanAt)
			{
				_nextPointerScanAt = now + 2f;
				_cachedPointers = UnityEngine.Object.FindObjectsOfType<GoPointer>();
			}
			if (_cachedPointers == null) return false;
			for (int i = 0; i < _cachedPointers.Length; i++)
			{
				GoPointer p = _cachedPointers[i];
				if (p == null) continue;
				if (ItemComponents.Read<GoPointerButton>(p, "clickedButton") != null ||
				    ItemComponents.Read<GoPointerButton>(p, "stickyClickedButton") != null)
				{
					return true;
				}
			}
			return false;
		}

		private static bool PresentationReady()
			=> GameState.playing && !GameState.currentlyLoading && !GameState.justStarted;

		private bool Paused()
			=> PauseHolds() || HostPauseHolds() || GameMenuHolds();

		private void Fade(bool sleeping)
		{
			var behaviour = CoopBehaviour.Instance;
			if (behaviour == null) return;
			if (_fade != null) behaviour.StopCoroutine(_fade);
			_fade = behaviour.StartCoroutine(FadeScreen(sleeping ? 1f : 0f));
		}

		private static IEnumerator FadeScreen(float target)
		{
			var camera = Camera.main;
			var fade = camera == null ? null : camera.GetComponent<OVRScreenFade>();
			if (fade == null) yield break;
			float initial = fade.currentAlpha;
			for (float t = 0f; t < FadeSeconds && fade != null; t += Time.unscaledDeltaTime)
			{
				fade.SetFadeLevel(Mathf.Lerp(initial, target, t / FadeSeconds));
				Blackout.currentAlpha = fade.currentAlpha;
				yield return null;
			}
			if (fade == null) yield break;
			fade.SetFadeLevel(target);
			Blackout.currentAlpha = target;
		}

		private static bool PauseHolds()
		{
			var coop = CoopBehaviour.Instance;
			return coop != null && coop.Pause != null && coop.Pause.Active;
		}
		private static bool HostPauseHolds()
		{
			var coop = CoopBehaviour.Instance;
			return coop != null && coop.HostPause != null && coop.HostPause.Frozen;
		}
		private static bool GameMenuHolds()
			=> MenuTakesInput() && GameMenuPause.OwnsClock;

		private static bool MenuTakesInput()
		{
			var coop = CoopBehaviour.Instance;
			bool worldOpen = coop != null && coop.GameMenu != null && coop.GameMenu.WorldMenuOpen;
			bool coopMenuOpen = coop != null && coop.CoopMenuOpen;
			return worldOpen || (GameState.inCursorMenu && !coopMenuOpen);
		}

		private static bool CurrentBoatMoored() => Moored(GameState.currentBoat != null ? GameState.currentBoat.parent : null);

		private static bool CurrentBoatIsUnownedShowroom()
		{
			Transform body = GameState.currentBoat != null ? GameState.currentBoat.parent : null;
			Rigidbody rb = body != null ? body.GetComponent<Rigidbody>() : null;
			if (rb == null) return false;
			if (VesselBodyHoldTable.Instance.GetOwner(rb) == BodyHoldOwner.Showroom) return true;
			return ShowroomBoatGuard.IsUnownedShowroomBody(CoopBehaviour.Instance, body, rb, out _);
		}

		/// <param name="body">The boat's root, which carries its ropes and BoatDamage.</param>
		private static bool Moored(Transform body)
		{
			if (body == null) return false;
			BoatMooringRopes ropes = body.GetComponent<BoatMooringRopes>() ?? body.GetComponentInChildren<BoatMooringRopes>(true);
			if (ropes == null) return false;
			MooringSync.PopulateRopesFromMooringSet(ropes);
			return ropes.AnyRopeMoored();
		}

		private static void SetNativeField(string name, float value)
		{
			if (global::Sleep.instance == null) return;
			var field = typeof(global::Sleep).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
			if (field == null) throw new MissingFieldException(typeof(global::Sleep).Name, name);
			field.SetValue(global::Sleep.instance, value);
		}

		internal static SleepAddress AddressFor(Transform target, SleepSource source)
			=> new SleepAddress { Source = source, Path = PathFor(target) };

		private static string PathFor(Transform target)
		{
			string path = "";
			while (target != null)
			{
				if (target.parent == null) return target.gameObject.scene.name + "/" + target.name + path;
				path = "/" + target.name + "[" + target.GetSiblingIndex() + "]" + path;
				target = target.parent;
			}

			return path;
		}

		private static T Resolve<T>(string path) where T : Component
		{
			foreach (var component in Resources.FindObjectsOfTypeAll<T>())
				if (component != null && component.gameObject.scene.IsValid() && PathFor(component.transform) == path)
					return component;
			return null;
		}

		internal void MarkEntranceSignOpen(GPButtonOnsenEntrance entrance)
		{
			if (entrance == null || entrance.text == null) return;
			if (!_savedEntranceTexts.ContainsKey(entrance))
				_savedEntranceTexts[entrance] = entrance.text.text ?? "";
			entrance.text.text = "Open";
		}

		private void NotifyRemoteEntranceOpened(uint actorNetId, Vector3 worldPos, bool hasPos)
		{
			string actor = SessionGateway.GetPlayerName(actorNetId);
			var coop = CoopBehaviour.Instance;
			if (coop != null) coop.ShowToast(actor + " opened the hot springs");
			if (hasPos) PlayerActionAudioCatalog.PlayWorldGoldAt(worldPos, 25f);
		}

		private bool ApplyEntrance(SleepAddress address)
			=> ApplyEntrance(address, out _, out _);

		private bool ApplyEntrance(SleepAddress address, out Vector3 worldPos, out bool hasPos)
		{
			worldPos = Vector3.zero;
			hasPos = false;
			if (address == null || address.Source != SleepSource.Onsen) return false;
			var entrance = Resolve<GPButtonOnsenEntrance>(address.Path);
			if (entrance == null || entrance.cols == null) return false;
			entrance.cols.SetActive(false);
			MarkEntranceSignOpen(entrance);
			worldPos = entrance.transform.position;
			hasPos = true;
			return true;
		}
	}
}
