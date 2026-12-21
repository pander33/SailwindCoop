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
	/// Sleep has two forms. A personal sleep belongs to one player: his screen goes dark, his sleep
	/// need recovers four times faster than it would by the clock and hunger and thirst stand
	/// still, while the world keeps its normal pace. It ends when he is rested or gets up; a rested
	/// player who stays in bed keeps his needs as they are. A shared sleep is the game's own sleep
	/// for everyone: the host warps time and every screen is dark. The host starts it when every
	/// loaded player lies down (in a bed, or asleep where he fell): whoever lies, sleeps. Nobody
	/// else can start or end it.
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
		private const float DeferredEntranceRetryPeriod = 1f;
		public const float AfkThresholdSeconds = 120f;
		/// <summary>The game's recovery takes a few seconds plus the loading of the port.</summary>
		private const float MaxRecoverySeconds = 120f;

		/// <summary>The local player's needs before the game's own PlayerNeeds.LateUpdate.</summary>
		internal struct NeedsSnapshot
		{
			internal bool Captured;
			internal float Sleep, Debt, Food, FoodDebt, Water, Protein, Vitamins;
		}

		// Compatibility only; the WorldServer composition never supplies a Classic transport.
		private readonly CoopNet _legacyNet;
		private static bool DedicatedSceneOrTransition =>
			CoopBehaviour.Instance?.HasDedicatedSceneOrTransition == true;
		private CoopNet ClassicTransport => DedicatedSceneOrTransition ? null : _legacyNet;
		private bool IsClassicHost => CoopNet.IsP2PHost(ClassicTransport);
		private bool IsClassicClient => ClassicTransport?.Role == Role.Client;
		private readonly SleepTransitionState _order = new SleepTransitionState();
		private readonly SharedSleepTiming _timing = new SharedSleepTiming();
		private readonly Dictionary<string, SleepAddress> _entrances = new Dictionary<string, SleepAddress>();
		private readonly Dictionary<string, SleepAddress> _deferredEntrances = new Dictionary<string, SleepAddress>();
		private readonly List<string> _appliedEntrances = new List<string>();
		private readonly Dictionary<GPButtonOnsenEntrance, string> _savedEntranceTexts = new Dictionary<GPButtonOnsenEntrance, string>();
		private readonly Dictionary<uint, byte> _presence = new Dictionary<uint, byte>();
		private readonly Dictionary<int, float> _alarmAt = new Dictionary<int, float>();
		private SleepAddress _address = new SleepAddress();
		private SleepRequestMsg _pendingEntrance;
		private uint _nextRequest;
		private float _entranceRetryAt, _entrancePendingAge, _deferredEntranceRetryAt;
		private float _presenceAt, _presenceResendAt, _personalAge, _recoveryAge;
		private int _sentPresence = -1;
		// _blackout: the shared sleep is shown here, and only then are the game's own sleep flags
		// set. _personal: the local player sleeps alone. GameState.sleeping stays false for him: on
		// the host that flag freezes the other players' boats and items and calms the waves.
		private bool _blackout, _personal, _applying, _worldWarp, _recovery;
		// The local player woke by himself (hunger, thirst) while the shared sleep is still the
		// host's last word: it must not be shown to him again.
		private bool _leftShared;
		private float _preWarpTimeScale, _normalTimeScale, _normalMaximumStep;
		private bool _repairClock, _restoreLookAfterMenu;
		private bool _presentationPending;
		private float _secondsSinceLocalInput;
		private float _nextPointerScanAt;
		private GoPointer[] _cachedPointers;
		private static bool DedicatedWarpActive => SessionGateway.IsDedicatedPlaying &&
			CoopBehaviour.Instance?.Env?.DedicatedWarpActive == true;
		private Coroutine _fade;
		public bool IsLocalAfk => _secondsSinceLocalInput >= AfkThresholdSeconds;
		public bool ClientAsleep => _blackout || _personal;
		/// <summary>Personal sleep and lying awake use local needs rules.</summary>
		internal bool AdjustsNeeds => !_blackout && (_personal || GameState.inBed != null);
		internal bool IsWarpingWorld => _worldWarp;
		internal uint SharedSleepCycle => _order.Active ? _order.CycleId : 0;
		/// <summary>Only SleepSync can release a bed during shared sleep so the host gets the wake.</summary>
		internal bool HoldsBed => _blackout;
		internal bool BlockBedInput => SharedSleepTiming.BlockBedInput(
			SessionGateway.IsDedicatedPlaying, _personal, GameState.recovering, _personalAge);
		/// <summary>Seconds since the shared sleep changed phase; for diagnostics.</summary>
		internal float PhaseAge => _timing.Age;
		internal bool Connected => SessionGateway.IsGameplayConnected() &&
			CoopBehaviour.Instance?.Dedicated?.HasPublishedWorldSession == true;
		internal bool OwnsSleep => _blackout || _personal || _order.Active;
		internal bool Applying => _applying;
		public string SleepText => _order.Active ? "shared " + _order.Phase : _personal ? "personal" : "awake";

		public SleepSync() : this(null) { }

		public SleepSync(CoopNet legacyNet)
		{
			_legacyNet = legacyNet;
			Instance = this;
		}

		private uint NextRequest()
		{
			if (++_nextRequest == 0) ++_nextRequest;
			return _nextRequest;
		}

		/// <summary>
		/// Replaces the game's FallAsleep (a bed, a tavern night, exhaustion): the player falls
		/// asleep alone. The world is not warped; the host turns it into a shared sleep if the
		/// whole crew lies down.
		/// </summary>
		internal void FallAsleep(SleepAddress input)
		{
			if (!Connected || _applying) return;
			if (_blackout || _personal) return;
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

		/// <summary>
		/// The game's own wake-up during a shared sleep. What the game's sleep loop decides (slept
		/// enough, slept long) is replaced by the host's rules in <see cref="Tick"/>. A warning of
		/// the player's own hunger or thirst wakes him alone: the others sleep on, each by himself.
		/// Anything else is an emergency on the host's simulation — a collision, running aground,
		/// water coming in — and wakes the crew.
		/// </summary>
		internal void Wake(bool fromSleepLoop, bool ownNeeds)
		{
			if (!Connected || _applying || fromSleepLoop) return;
			if (!_blackout || _order.Phase != SleepPhase.Sleeping) return;
			if (ownNeeds)
			{
				WakeLocal("own needs");
				return;
			}

			if (IsClassicHost) HostEnd(SleepPhase.Wake, "boat emergency");
		}

		internal void WakeFromClockAlarm(uint cycle, bool remote)
		{
			if (!Connected || _applying || GameState.sleepingInTavern || GameState.recovering) return;
			if (IsClassicHost && cycle != 0 && cycle == SharedSleepCycle)
				HostEnd(SleepPhase.Wake, "alarm clock");
			else if (_personal && (!remote || SessionGateway.IsDedicatedPlaying))
			{
				Log("personal sleep ends: alarm clock");
				EndEffects(SessionGateway.IsDedicatedPlaying);
			}
		}

		private void WakeLocal(string why)
		{
			Log("leaving the shared sleep: " + why);
			var coop = Runtime.CoopBehaviour.Instance;
			if (coop != null && coop.Dedicated != null)
				coop.Dedicated.FlushCharacterState(force: true);
			_leftShared = true;
			if (IsClassicHost) HostEnd(SleepPhase.Cancel, why);
			else
			{
				// Tell the host immediately, including when its world is paused.
				try { SendPresence(0); }
				finally { EndEffects(true); }
			}
		}

		internal bool WakeFromInput()
		{
			var coop = CoopBehaviour.Instance;
			if (!_blackout || !_timing.WakeDelayElapsed || MenuTakesInput() ||
			    (coop != null && coop.ManualWorldPaused)) return false;
			WakeLocal("wake input");
			return true;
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
		internal void BoatAlarm(Transform damaged)
		{
			var classic = ClassicTransport;
			bool worldServer = SessionGateway.IsDedicatedPlaying;
			bool canBroadcast = worldServer ? SessionGateway.IsBubbleLeader() : CoopNet.IsP2PHost(classic);
			if (!Connected || !canBroadcast || _order.Active || damaged == null) return;
			float now = Time.realtimeSinceStartup;
			int key = damaged.GetInstanceID();
			if (_alarmAt.TryGetValue(key, out float last) && now - last < AlarmPeriod) return;
			_alarmAt[key] = now;
			// Players are addressed by hull (BoatLocator), and a hull is a child of this transform.
			foreach (var hull in BoatLocator.FindBoats())
			{
				if (hull != null && hull.IsChildOf(damaged))
				{
					string detail = BoatLocator.IndexOf(hull).ToString();
					if (worldServer)
					{
						var notice = new GameplayNoticeMsg
						{
							Kind = GameplayNoticeKind.BoatAlarm,
							ActorNetId = 0u,
							Detail = detail,
						};
						SessionGateway.Send(notice, DeliveryMethod.ReliableOrdered);
						OnNotice(notice);
					}
					else
					{
						classic.BroadcastNotice(GameplayNoticeKind.BoatAlarm, 0, detail);
					}
				}
			}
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
			var classic = ClassicTransport;
			if (CoopNet.IsP2PHost(classic))
			{
				ProcessEntrance(request, classic.MyNetId, null, classic);
				return;
			}

			if (!string.IsNullOrEmpty(request.Address.Path))
				_entrances[request.Address.Path] = request.Address;
			SessionGateway.Send(request, DeliveryMethod.ReliableOrdered);
			_pendingEntrance = request;
			_order.BeginEntrance(request.RequestId);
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

		public void OnSleepRequest(SleepRequestMsg request, NetPeer peer)
		{
			var classic = ClassicTransport;
			if (!CoopNet.IsP2PHost(classic) || !Connected) return;
			uint actor = classic.PlayerNetIdForPeer(peer);
			if (actor == 0) return;
			if (request.Baseline)
			{
				SendBaseline(peer);
				return;
			}

			// Only the host moves the shared sleep; a client's request carries an onsen entrance.
			if (request.Phase == SleepPhase.Awake && request.Address.Source == SleepSource.Onsen)
				ProcessEntrance(request, actor, peer, classic);
		}

		private void ProcessEntrance(SleepRequestMsg request, uint actor, NetPeer peer, CoopNet classic)
		{
			if (request?.Address == null || request.Address.Source != SleepSource.Onsen ||
				string.IsNullOrEmpty(request.Address.Path))
				return;

			if (!_order.AcceptRequest(actor, request.RequestId))
			{
				if (peer != null && _entrances.ContainsKey(request.Address.Path))
					peer.Send(State(actor, request.RequestId, SleepReply.Applied, request.Address), DeliveryMethod.ReliableOrdered);
				return;
			}

			if (_entrances.ContainsKey(request.Address.Path))
			{
				if (peer != null)
					peer.Send(State(actor, request.RequestId, SleepReply.Applied, request.Address), DeliveryMethod.ReliableOrdered);
				return;
			}

			_entrances[request.Address.Path] = request.Address;
			if (!ApplyEntrance(request.Address, out Vector3 worldPos, out bool hasPos))
				_deferredEntrances[request.Address.Path] = request.Address;

			_order.Touch();
			classic.Broadcast(State(actor, request.RequestId, SleepReply.Applied, request.Address),
				DeliveryMethod.ReliableOrdered);

			if (actor != classic.MyNetId)
				NotifyRemoteEntranceOpened(actor, worldPos, hasPos);
		}

		public void OnSleepPresence(SleepPresenceMsg msg, NetPeer peer)
		{
			var classic = ClassicTransport;
			if (!CoopNet.IsP2PHost(classic) || !Connected) return;
			uint actor = classic.PlayerNetIdForPeer(peer);
			if (actor != 0) _presence[actor] = msg.Flags;
		}

		private SleepStateMsg State(uint actor = 0, uint request = 0, SleepReply reply = SleepReply.Applied,
			SleepAddress entrance = null)
			=> new SleepStateMsg
			{
				Revision = _order.Revision, CycleActor = _order.CycleActor, CycleId = _order.CycleId,
				Phase = _order.Phase, Address = _address, Requester = actor, RequestId = request, Reply = reply,
				EntranceCommitted = entrance != null, Entrance = entrance ?? new SleepAddress()
			};

		public void SendBaseline(NetPeer peer)
		{
			var classic = ClassicTransport;
			if (!CoopNet.IsP2PHost(classic)) return;
			uint actor = classic.PlayerNetIdForPeer(peer);
			if (actor == 0) return;
			ScanOpenEntrances();
			// A player who just loaded in is awake: end an active shared sleep cleanly instead of
			// handing him Sleeping only to cancel it on the next presence tick.
			bool cancelled = false;
			if (_order.Phase == SleepPhase.Sleeping && (!_presence.TryGetValue(actor, out byte flags) || !Ready(flags)))
			{
				HostEnd(SleepPhase.Cancel, "player joined awake");
				cancelled = true;
			}
			if (!cancelled) peer.Send(State(), DeliveryMethod.ReliableOrdered);
			foreach (var entrance in _entrances.Values)
				peer.Send(State(entrance: entrance), DeliveryMethod.ReliableOrdered);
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
			if (state == null) return;
			bool dedicated = DedicatedSceneOrTransition;
			uint myNetId;
			if (dedicated)
			{
				if (!TryGetWorldServerSleepActor(peer, out myNetId)) return;
			}
			else
			{
				var classic = ClassicTransport;
				if (classic?.Role != Role.Client || !classic.IsHostPeer(peer)) return;
				myNetId = classic.MyNetId;
			}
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
			bool entranceAck = _order.PendingEntrance != 0 && state.Requester == myNetId &&
			                   state.RequestId == _order.PendingEntrance;
			if (dedicated)
			{
				if (entranceAck)
				{
					_order.ReceiveEntrance(state.Requester, state.RequestId, myNetId);
					_pendingEntrance = null;
				}
				return;
			}
			bool fresh = _order.Receive(state.Revision, state.Requester, state.RequestId, myNetId, out _);
			if (entranceAck)
			{
				_order.ReceiveEntrance(state.Requester, state.RequestId, myNetId);
				_pendingEntrance = null;
			}

			if (!fresh) return;
			bool newCycle = !_order.Matches(state.CycleActor, state.CycleId);
			if (newCycle) _leftShared = false;
			bool changed = newCycle || _order.Phase != state.Phase;
			_order.Load(state.Revision, state.CycleActor, state.CycleId, state.Phase);
			_address = state.Address;
			if (changed) _timing.Reset();
			_presentationPending = true;
			if (!_order.Expired && PresentationReady())
			{
				ApplyPhase();
				_presentationPending = false;
			}
		}

		/// <summary>Host: the whole crew is in bed and someone wants to sleep.</summary>
		private void HostBegin(SleepAddress address)
		{
			var classic = ClassicTransport;
			if (!CoopNet.IsP2PHost(classic)) return;
			uint cycle = NextRequest();
			_order.Transition(classic.MyNetId, cycle, SleepPhase.Begin, 0, 0);
			_order.Transition(classic.MyNetId, cycle, SleepPhase.Sleeping, classic.MyNetId, cycle);
			_address = address;
			_timing.Reset();
			_preWarpTimeScale = Time.timeScale;
			Log("shared sleep starts: source=" + address.Source + " timeskip=" + address.Timeskip);
			ApplyPhase();
			classic.Broadcast(State(), DeliveryMethod.ReliableOrdered);
			classic.BroadcastNotice(GameplayNoticeKind.SleepStarted, 0);
		}

		/// <param name="phase">Wake: everyone gets up. Cancel: somebody is no longer asleep, so
		/// time stops running fast and the others sleep on, each by himself.</param>
		private void HostEnd(SleepPhase phase, string why)
		{
			var classic = ClassicTransport;
			if (!CoopNet.IsP2PHost(classic) || !_order.Active) return;
			Log("shared sleep ends: " + phase + ", " + why + ", slept=" + _timing.Hours.ToString("F2") + " real=" + _timing.Age.ToString("F1") + "s");
			_order.Transition(classic.MyNetId, NextRequest(), phase, _order.CycleActor, _order.CycleId);
			_timing.Reset();
			// Everyone is put out of bed; until the clients report that, their old "in bed" must
			// not start the next sleep.
			_presence.Clear();
			try { ApplyPhase(); }
			finally
			{
				classic.Broadcast(State(), DeliveryMethod.ReliableOrdered);
				if (phase != SleepPhase.Cancel) classic.BroadcastNotice(GameplayNoticeKind.SleepEnded, 0);
			}
		}

		private void ApplyPhase()
		{
			// On every machine, not only the host: the game's Sun runs nine times faster under this
			// flag, and every need is counted by the Sun's speed. Set on the host alone, it made the
			// host recover (and get hungry) nine times faster than the clients in a time skip.
			global::Sleep.timeskipSleep = _order.Phase == SleepPhase.Sleeping && _address.Timeskip && !_leftShared;
			if (!PresentationReady() && !_blackout)
			{
				_presentationPending = true;
				return;
			}

			if (_order.Phase != SleepPhase.Sleeping)
			{
				// Only the shared sleep ends here: a personal one is not the host's to end.
				if (_order.Active) return;
				if (_blackout)
				{
					Log("shared sleep over here: " + _order.Phase);
					if (_order.Phase == SleepPhase.Cancel && !_leftShared &&
					    (GameState.inBed != null || GameState.sleepingInTavern || PlayerNeeds.sleep < RestedSleep))
						SleepOnAlone();
					else EndEffects(true);
				}

				_leftShared = false;
				return;
			}

			if (_leftShared) return;
			// A late-joining client who never lay down must not be pulled into an active shared sleep.
			if (IsClassicClient && !_personal && !_blackout && GameState.inBed == null)
			{
				_leftShared = true;
				global::Sleep.timeskipSleep = false;
				try { SendPresence(0); } catch { }
				return;
			}
			bool startingPresentation = !_blackout, wasPersonal = _personal;
			_blackout = true;
			_personal = false;
			GameState.sleeping = true;
			if (startingPresentation)
			{
				SetNativeField("currentSleepDuration", 0f);
				if (!wasPersonal)
				{
					PlayerNeedsUI.instance.CloseNeedsUI();
					MouseLook.ToggleMouseLook(false);
					Fade(true);
				}
			}

			Refs.SetPlayerControl(false);
		}

		/// <summary>The shared sleep stopped because somebody is awake; this player was not woken
		/// and sleeps on by himself, without a break in the dark screen.</summary>
		private void SleepOnAlone()
		{
			StopWarp();
			GameState.sleeping = false;
			GameState.eyesFullyClosed = false;
			global::Sleep.timeskipSleep = false;
			_blackout = false;
			_personal = true;
			_recovery = false;
			_personalAge = 3f;
			_presenceAt = PresencePeriod;
		}

		private void StopWarp()
		{
			if (!_worldWarp)
			{
				// The world can stall during the fade before StartWarp takes over the clock.
				if (_preWarpTimeScale > 0f && Time.timeScale <= 0f && !PauseHolds() && !GameMenuHolds())
					Time.timeScale = _preWarpTimeScale;
				_preWarpTimeScale = 0f;
				return;
			}
			if (PauseHolds()) CoopBehaviour.Instance.Pause.SetResumeTimeScale(_normalTimeScale);
			else if (!GameMenuHolds() || Time.timeScale > 0f) Time.timeScale = _normalTimeScale;
			_repairClock = true;
			Time.maximumDeltaTime = _normalMaximumStep;
			_worldWarp = false;
		}

		private void StartWarp()
		{
			_preWarpTimeScale = 0f;
			_normalTimeScale = Time.timeScale;
			_normalMaximumStep = Time.maximumDeltaTime;
			// A 222 ms physics step can throw a boat against its mooring, cargo or the seabed.
			// Keep the regular step and cap how many steps Unity can catch up in one frame.
			Time.maximumDeltaTime = SharedSleepTiming.FrameBudget(Time.fixedDeltaTime, _normalMaximumStep);
			Time.timeScale = SharedSleepTiming.Warp;
			_worldWarp = true;
		}

		internal bool HasPendingCleanup => _repairClock || _restoreLookAfterMenu;

		internal void TickPendingCleanup()
		{
			RepairClock();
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
				if (_order.Active || _blackout || _personal) Clear();
				return;
			}

			if (_presentationPending && PresentationReady())
			{
				if (!_order.Expired) ApplyPhase();
				_presentationPending = false;
			}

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
			if (PresentationReady()) TickShared(dt);
			if (Paused() || !PresentationReady()) return;

			if (_pendingEntrance != null)
			{
				_entrancePendingAge += dt;
				_entranceRetryAt += dt;
				if (_entrancePendingAge >= EntranceTimeout)
				{
					_order.ExpireEntrance(_pendingEntrance.RequestId);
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

		private void TickShared(float dt)
		{
			if (!_order.Active || _order.Expired || _presentationPending) return;
			bool paused = PauseHolds() || HostPauseHolds() || GameMenuHolds();
			_timing.Advance(dt, paused);
			if (_blackout && !GameState.inCursorMenu &&
			    (GameInput.GetKeyDown(InputName.Activate) || GameInput.GetKeyDown(InputName.PickUp) ||
			     OVRInput.GetDown(OVRInput.Button.PrimaryIndexTrigger) ||
			     OVRInput.GetDown(OVRInput.Button.SecondaryIndexTrigger)) && WakeFromInput()) return;

			// Network liveness still matters when the last snapshot reported a pause.
			if (IsClassicClient && _timing.LostHostClock(CoopBehaviour.Instance.Env.SecondsSinceHostState))
			{
				Plugin.Logger.LogWarning("[SleepSync] Classic cycle=" + _order.CycleActor + "/" +
				                         _order.CycleId + " stopped receiving the host clock");
				_order.Expire();
				if (_blackout) WakeLocal("host clock snapshots timed out");
				return;
			}

			if (paused) return;
			if (_order.Phase != SleepPhase.Sleeping || _leftShared) return;
			// The game's own sleep for everyone: each player is asleep for his copy of the game.
			if (!GameState.sleeping) GameState.sleeping = true;

			if (_timing.Age < SharedSleepTiming.FadeInSeconds) return;
			GameState.eyesFullyClosed = true;
			// The game's warning wakes a hungry or thirsty sleeper only once in a few minutes. A
			// player who lay down again right after it would sleep until he passes out.
			if (TooWeakToSleep())
			{
				Wake(false, true);
				return;
			}

			if (!IsClassicHost) return;
			if (!_worldWarp && Time.timeScale > 0f)
			{
				StartWarp();
				return;
			}

			float hour = Sun.sun != null && Time.timeScale > 0f ? Sun.sun.globalTime : float.NaN;
			if (_timing.ObserveHostClock(dt, hour))
			{
				HostEnd(SleepPhase.Wake, "world clock stalled");
				return;
			}
			if (Sun.sun == null) return;
			bool tavern = _address.Source == SleepSource.Tavern;
			bool done = tavern
				? Sun.sun.localTime > 7f && Sun.sun.localTime < 10f && _timing.Hours > 3.3f
				: _timing.Hours > 4.5f;
			// Like the game: at sea nobody sleeps longer than needed.
			if (!done && !_address.Timeskip && CrewRested()) done = true;
			if (done) HostEnd(SleepPhase.Wake, tavern ? "morning" : _timing.Hours > 4.5f ? "slept long enough" : "crew rested");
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
			GameState.recovering = false;
			if (global::Sleep.instance != null && global::Sleep.instance.recoveryText != null)
				global::Sleep.instance.recoveryText.text = "";
			// The game would have given the screen and control back; a shared sleep keeps its own.
			if (_blackout) return;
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

		/// <summary>A client reports its presence to the host; the host decides on the shared sleep.</summary>
		private void TickPresence(float dt)
		{
			_presenceAt += dt;
			_presenceResendAt += dt;
			if (_presenceAt < PresencePeriod) return;
			_presenceAt = 0f;
			byte mine = LocalPresence();
			if (SessionGateway.IsDedicatedActive)
			{
				if (mine == _sentPresence && _presenceResendAt < PresenceResend) return;
				SendPresence(mine);
				return;
			}
			var classic = ClassicTransport;
			if (classic?.Role == Role.Client)
			{
				if (mine == _sentPresence && _presenceResendAt < PresenceResend) return;
				SendPresence(mine);
				return;
			}

			if (!CoopNet.IsP2PHost(classic) || _order.Phase == SleepPhase.Begin) return;
			bool allInBed = Ready(mine), allTimeskip = Has(mine, SleepPresenceMsg.Timeskip);
			bool allRested = Has(mine, SleepPresenceMsg.Rested), tavern = Has(mine, SleepPresenceMsg.Tavern);
			foreach (var member in classic.RosterRaw)
			{
				if (member.IsHost || member.State != MemberJoinState.Ready) continue;
				_presence.TryGetValue(member.NetId, out byte flags);
				allInBed &= Ready(flags);
				allTimeskip &= Has(flags, SleepPresenceMsg.Timeskip);
				allRested &= Has(flags, SleepPresenceMsg.Rested);
				tavern |= Has(flags, SleepPresenceMsg.Tavern);
			}

			if (_order.Active)
			{
				// Whoever lies, sleeps — and the other way round: with somebody up (woken by his own
				// thirst, or just loaded in) time no longer runs fast.
				if (!allInBed && _blackout) HostEnd(SleepPhase.Cancel, "a player is awake");
				return;
			}

			if (!allInBed) return;
			// A rested crew at sea has nothing to sleep for: that sleep would end as it starts.
			// Where time can be skipped it sleeps the night away.
			if (allRested && !allTimeskip) return;
			// A tavern night lasts until morning, as in the game — but only if no boat is left
			// sailing by itself meanwhile.
			HostBegin(new SleepAddress
			{
				Source = tavern && allTimeskip ? SleepSource.Tavern : SleepSource.Exhaustion,
				Timeskip = allTimeskip
			});
		}

		private void SendPresence(byte flags)
		{
			SessionGateway.Send(new SleepPresenceMsg { Flags = flags }, DeliveryMethod.ReliableOrdered);
			_sentPresence = flags;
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
				if (_personal || _blackout || (inBed && GameState.currentHouse != null)) flags |= SleepPresenceMsg.Wants;
			}
			float restedAt = DedicatedWarpActive ? RestedSleep : NeedsSleepBelow;
			if (PlayerNeeds.sleep >= restedAt) flags |= SleepPresenceMsg.Rested;
			// A house bed sleeps like a tavern night in the game (Sleep.Update: no waking when
			// rested, morning between 7 and 10); the flag only asks the host for that ending.
			if (GameState.sleepingInTavern || (inBed && GameState.currentHouse != null)) flags |= SleepPresenceMsg.Tavern;
			if (GameState.sleepingInTavern || GameState.currentBoat == null || CurrentBoatMoored())
				flags |= SleepPresenceMsg.Timeskip;
			if (Sun.sun != null && Sun.sun.localTime >= 7f && Sun.sun.localTime < 10f)
				flags |= SleepPresenceMsg.MorningWindow;
			if (SessionGateway.IsDedicatedActive && !ClientAsleep && !GameState.recovering && IsLocalAfk)
				flags |= SleepPresenceMsg.Afk;
			return flags;
		}

		/// <summary>Water and food debt: below these the game does not put a player in a bed to
		/// sleep. Vitamins and protein: a night's drain away from passing out. A tavern feeds.</summary>
		private static bool TooWeakToSleep()
			=> !GameState.sleepingInTavern && (PlayerNeeds.water <= 10f || PlayerNeeds.foodDebt <= 10f ||
			                                   PlayerNeeds.vitamins <= 5f || PlayerNeeds.protein <= 5f);

		private static bool Has(byte flags, byte flag) => (flags & flag) != 0;
		private static bool Ready(byte flags) => (flags & (SleepPresenceMsg.InBed | SleepPresenceMsg.Wants)) != 0;

		private bool CrewRested()
		{
			var classic = ClassicTransport;
			if (classic == null || !Has(LocalPresence(), SleepPresenceMsg.Rested)) return false;
			foreach (var member in classic.RosterRaw)
			{
				if (member.IsHost || member.State != MemberJoinState.Ready) continue;
				if (!_presence.TryGetValue(member.NetId, out byte flags) || !Has(flags, SleepPresenceMsg.Rested))
					return false;
			}

			return true;
		}

		/// <summary>Shared sleep uses the host's measured simulation rate for everyone's native needs.</summary>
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
				if (sleep == null || !sleep._blackout) return Time.deltaTime;
				if (sleep.IsClassicClient)
					return env != null && env.HasRecentHostState ? Time.unscaledDeltaTime * env.HostTimeScale : 0f;
				return Time.timeScale > 0f ? Time.deltaTime : 0f;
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

			float amount = Time.unscaledDeltaTime * Sun.sun.timescale * scale * 8f;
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

		internal void EndSoloSleepForRejoin()
		{
			if (!_order.Active)
			{
				_pendingEntrance = null;
				_entrancePendingAge = _entranceRetryAt = 0f;
			}
			if (GameState.recovering || _blackout || _personal) return;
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

		/// <summary>Ends whatever sleep is shown here. A shared sleep also puts the player out of
		/// bed, so the crew does not fall asleep again at once; a personal one leaves him lying.</summary>
		private void EndEffects(bool leaveBed)
		{
			bool wasShared = _blackout;
			bool hadEffects = wasShared || _personal;
			_applying = true;
			try
			{
				StopWarp();

				_blackout = _personal = _recovery = false;
				global::Sleep.timeskipSleep = false;
				_presenceAt = PresencePeriod;
				if (wasShared)
				{
					GameState.sleeping = false;
					GameState.eyesFullyClosed = false;
				}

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

		public void ClearRemoteActor(uint actor)
		{
			_presence.Remove(actor);
			_order.ForgetActor(actor);
		}

		public void Clear()
		{
			EndEffects(false);
			_order.Clear();
			_timing.Reset();
			foreach (var kv in _savedEntranceTexts)
				if (kv.Key != null && kv.Key.text != null && (kv.Key.cols == null || kv.Key.cols.activeSelf))
					kv.Key.text.text = kv.Value;
			_savedEntranceTexts.Clear();
			_entrances.Clear();
			_deferredEntrances.Clear();
			_appliedEntrances.Clear();
			_deferredEntranceRetryAt = 0f;
			_presence.Clear();
			_alarmAt.Clear();
			_leftShared = false;
			_pendingEntrance = null;
			_nextRequest = 0;
			_sentPresence = -1;
			_address = new SleepAddress();
			_presentationPending = false;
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
			=> PauseHolds() || HostPauseHolds() || (IsClassicHost && Time.timeScale <= 0f) ||
			   GameMenuHolds();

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

		private void RepairClock()
		{
			if (!_repairClock || _worldWarp || PauseHolds()) return;
			if (GameMenuHolds()) return;
			if (Time.timeScale == SharedSleepTiming.Warp) Time.timeScale = _normalTimeScale;
			_repairClock = false;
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

		private static bool CurrentBoatMoored()
		{
			Transform hull = GameState.currentBoat;
			if (hull == null || hull.parent == null) return false;
			BoatMooringRopes ropes = hull.parent.GetComponent<BoatMooringRopes>();
			return ropes != null && ropes.AnyRopeMoored();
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

		private void ScanOpenEntrances()
		{
			foreach (var entrance in Resources.FindObjectsOfTypeAll<GPButtonOnsenEntrance>())
			{
				if (entrance == null || !entrance.gameObject.scene.IsValid() || entrance.cols == null) continue;
				if (!entrance.cols.activeSelf)
				{
					var addr = AddressFor(entrance.transform, SleepSource.Onsen);
					_entrances[addr.Path] = addr;
					MarkEntranceSignOpen(entrance);
				}
			}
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
