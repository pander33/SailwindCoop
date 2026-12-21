using System;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Broadcasts local player action sounds, polls held pipe audio edges, and relays remote sound events (F3).
    /// </summary>
    public sealed class PlayerActionSoundSync
    {
        private const float OneShotMinIntervalSec = 0.18f;
        private const float PipePollIntervalSec = 0.1f;
        private const float LoopKeepaliveSec = 3.5f;

        public static PlayerActionSoundSync Instance { get; private set; }

        private readonly CoopNet _classic;
        private readonly float[] _lastSentAt = new float[32];
        private bool _wasPipeInhaling;
        private bool _wasPipeSparking;
        private float _pipeCheckAt;
        private float _nextPipeKeepaliveAt;
        private bool _wasRodReeling;
        private bool _wasRodThrowing;
        private float _nextRodKeepaliveAt;
        private bool _wasInBed;
        private float _nextSnoreAt;
        private float _nextAwakeYawnAt;
        private float _nextHungerGrowlAt;
        private bool _pipePollWarned;
        private ShipItem _lastHeldItem;
        private float _lastHeldItemAt = -999f;

        internal bool WasRecentlyHeldLocally(ShipItem item, float maxAgeSec = 5f)
            => item != null && ReferenceEquals(item, _lastHeldItem) && Time.unscaledTime - _lastHeldItemAt <= maxAgeSec;

        public PlayerActionSoundSync() : this(null) { }

        internal PlayerActionSoundSync(CoopNet classic)
        {
            _classic = classic;
            Instance = this;
            ResetCooldowns();
        }

        public void NotifyLocal(PlayerSoundKind kind, byte flags = 0, byte param = 0)
        {
            if (kind == PlayerSoundKind.None) return;
            var coop = CoopBehaviour.Instance;
            coop?.Players?.NotifyLocalActionVisual(kind, flags, param);
            if (!TryGetLocalNetworkActor(coop, out uint actor)) return;

            int idx = (int)kind;
            if ((uint)idx >= (uint)_lastSentAt.Length) return;

            bool isLoop = IsLoop(kind);
            bool bypassDebounce = kind == PlayerSoundKind.HammerTap && param != 0;
            float now = Time.unscaledTime;
            if (!isLoop && !bypassDebounce && _lastSentAt[idx] >= 0f && now - _lastSentAt[idx] < OneShotMinIntervalSec)
                return;

            _lastSentAt[idx] = now;
            var msg = new PlayerSoundMsg
            {
                ActorNetId = actor,
                Kind = kind,
                Flags = flags,
                Param = param,
            };
            SessionGateway.Send(msg, isLoop ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
        }

        private static bool TryGetLocalNetworkActor(CoopBehaviour coop, out uint actor)
        {
            actor = 0u;
            if (!SessionGateway.IsGameplayConnected() || coop?.PlayingCoop != true) return false;
            actor = SessionGateway.LocalNetId();
            return actor != 0u;
        }

        private bool TryPrepareIncoming(PlayerSoundMsg msg, NetPeer fromPeer)
        {
            if (msg == null) return false;

            var classic = _classic;
            if (CoopNet.IsP2PHost(classic))
            {
                uint actor = classic.PlayerNetIdForPeer(fromPeer);
                if (actor == 0) return false;
                msg.ActorNetId = actor;
                DeliveryMethod method = IsLoop(msg.Kind) ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable;
                classic.RelayExcept(msg, fromPeer, method);
            }
            else if (!SessionGateway.IsGameplayConnected() || !SessionGateway.IsFromServer(fromPeer))
            {
                return false;
            }

            return msg.ActorNetId != 0u && msg.ActorNetId != SessionGateway.LocalNetId();
        }

        public void OnMessage(PlayerSoundMsg msg, NetPeer fromPeer)
        {
            if (TryPrepareIncoming(msg, fromPeer))
                CoopBehaviour.Instance?.Players?.PlayRemoteActionSound(msg);
        }

        public void Tick()
        {
            try
            {
                if (CoopBehaviour.Instance?.PlayingCoop != true &&
                    CoopBehaviour.Instance?.Players?.LocalAvatarObject() == null)
                {
                    if (_wasPipeInhaling)
                        CoopBehaviour.Instance?.Players?.NotifyLocalActionVisual(PlayerSoundKind.PipeInhale, 0);
                    if (_wasRodReeling)
                        CoopBehaviour.Instance?.Players?.NotifyLocalActionVisual(PlayerSoundKind.RodReel, 0);
                    _wasPipeInhaling = false;
                    _wasPipeSparking = false;
                    _wasRodReeling = false;
                    _wasRodThrowing = false;
                    _wasInBed = false;
                    _nextPipeKeepaliveAt = 0f;
                    _nextRodKeepaliveAt = 0f;
                    _nextSnoreAt = 0f;
                    _nextAwakeYawnAt = 0f;
                    _nextHungerGrowlAt = 0f;
                    _lastHeldItem = null;
                    _lastHeldItemAt = -999f;
                    return;
                }

                float now = Time.unscaledTime;
                var curHeld = ItemSync.Instance?.LocalHeldItem;
                if (curHeld != null)
                {
                    _lastHeldItem = curHeld;
                    _lastHeldItemAt = now;
                }

                if (now < _pipeCheckAt) return;
                _pipeCheckAt = now + PipePollIntervalSec;

                var held = curHeld;
                var pipe = held as ShipItemPipe;
                if (pipe == null)
                {
                    if (_wasPipeInhaling)
                    {
                        _wasPipeInhaling = false;
                        _nextPipeKeepaliveAt = 0f;
                        NotifyLocal(PlayerSoundKind.PipeInhale, 0);
                    }
                    _wasPipeSparking = false;
                }
                else
                {
                    PlayerActionAudioCatalog.CachePipeClips(pipe);
                    if (PlayerActionAudioCatalog.ReadPipeAudioState(pipe, out bool inhaling, out bool sparking))
                    {
                        if (!inhaling)
                        {
                            _nextPipeKeepaliveAt = 0f;
                            if (_wasPipeInhaling)
                            {
                                _wasPipeInhaling = false;
                                NotifyLocal(PlayerSoundKind.PipeInhale, 0);
                            }
                        }
                        else if (!_wasPipeInhaling || now >= _nextPipeKeepaliveAt)
                        {
                            _wasPipeInhaling = true;
                            _nextPipeKeepaliveAt = now + LoopKeepaliveSec;
                            NotifyLocal(PlayerSoundKind.PipeInhale, 1);
                        }

                        if (sparking != _wasPipeSparking)
                        {
                            _wasPipeSparking = sparking;
                            if (sparking) NotifyLocal(PlayerSoundKind.PipeSpark);
                        }
                    }
                }

                var rod = held as ShipItemFishingRod;
                if (rod == null)
                {
                    if (_wasRodReeling)
                    {
                        _wasRodReeling = false;
                        _nextRodKeepaliveAt = 0f;
                        NotifyLocal(PlayerSoundKind.RodReel, 0);
                    }
                    _wasRodThrowing = false;
                }
                else
                {
                    PlayerActionAudioCatalog.CacheRodClip(rod);
                    if (PlayerActionAudioCatalog.ReadRodAudioState(rod, out bool throwing, out bool reeling))
                    {
                        if (throwing && !_wasRodThrowing)
                            NotifyLocal(PlayerSoundKind.RodCast);
                        _wasRodThrowing = throwing;

                        if (!reeling)
                        {
                            _nextRodKeepaliveAt = 0f;
                            if (_wasRodReeling)
                            {
                                _wasRodReeling = false;
                                NotifyLocal(PlayerSoundKind.RodReel, 0);
                            }
                        }
                        else if (!_wasRodReeling || now >= _nextRodKeepaliveAt)
                        {
                            _wasRodReeling = true;
                            _nextRodKeepaliveAt = now + LoopKeepaliveSec;
                            NotifyLocal(PlayerSoundKind.RodReel, 1);
                        }
                    }
                }

                bool down = CoopBehaviour.Instance?.Knockdown?.Down == true;
                bool paused = CoopBehaviour.Instance?.WorldGameplayPaused == true;
                bool inBed = !down && GameState.inBed != null;
                bool asleep = !down && !paused && (GameState.sleeping || SleepSync.Instance?.ClientAsleep == true);
                if (inBed)
                {
                    if (!_wasInBed)
                    {
                        _wasInBed = true;
                        if (PlayerNeeds.sleep < 90f)
                            NotifyLocal(PlayerSoundKind.SleepBreath, 0, 0);
                        _nextSnoreAt = now + UnityEngine.Random.Range(6f, 9f);
                    }
                }
                else
                {
                    _wasInBed = false;
                }

                if (asleep)
                {
                    if (_nextSnoreAt <= 0f)
                        _nextSnoreAt = now + UnityEngine.Random.Range(6f, 9f);
                    else if (now >= _nextSnoreAt)
                    {
                        _nextSnoreAt = now + UnityEngine.Random.Range(8.5f, 12.5f);
                        NotifyLocal(PlayerSoundKind.SleepBreath, 0, 1);
                    }
                }
                else if (!inBed)
                {
                    _nextSnoreAt = 0f;
                }

                bool needsReady = GameState.playing && !GameState.currentlyLoading && PlayerNeeds.instance != null;
                if (needsReady && !down && !paused && !inBed && !asleep && PlayerNeeds.sleep < 12f)
                {
                    if (_nextAwakeYawnAt <= 0f)
                        _nextAwakeYawnAt = now + UnityEngine.Random.Range(12f, 24f);
                    else if (now >= _nextAwakeYawnAt)
                    {
                        _nextAwakeYawnAt = now + UnityEngine.Random.Range(42f, 75f);
                        NotifyLocal(PlayerSoundKind.SleepBreath, 0, 0);
                    }
                }
                else
                {
                    _nextAwakeYawnAt = 0f;
                }

                if (needsReady && !down && !paused && !asleep && PlayerNeeds.food < 12f)
                {
                    if (_nextHungerGrowlAt <= 0f)
                        _nextHungerGrowlAt = now + UnityEngine.Random.Range(10f, 20f);
                    else if (now >= _nextHungerGrowlAt)
                    {
                        _nextHungerGrowlAt = now + UnityEngine.Random.Range(35f, 65f);
                        NotifyLocal(PlayerSoundKind.StomachGrowl);
                    }
                }
                else
                {
                    _nextHungerGrowlAt = 0f;
                }
            }
            catch (Exception error)
            {
                if (!_pipePollWarned)
                {
                    _pipePollWarned = true;
                    Plugin.Logger?.LogWarning("[PlayerActionSoundSync] Tick failed: " + error.Message);
                }
            }
        }

        public void Clear()
        {
            _wasPipeInhaling = false;
            _wasPipeSparking = false;
            _pipeCheckAt = 0f;
            _nextPipeKeepaliveAt = 0f;
            _wasRodReeling = false;
            _wasRodThrowing = false;
            _nextRodKeepaliveAt = 0f;
            _wasInBed = false;
            _nextSnoreAt = 0f;
            _nextAwakeYawnAt = 0f;
            _nextHungerGrowlAt = 0f;
            _pipePollWarned = false;
            _lastHeldItem = null;
            _lastHeldItemAt = -999f;
            ResetCooldowns();
            PlayerSoundPatches.Reset();
        }

        private void ResetCooldowns()
        {
            for (int i = 0; i < _lastSentAt.Length; i++)
                _lastSentAt[i] = -1f;
        }

        private static bool IsLoop(PlayerSoundKind kind)
            => kind == PlayerSoundKind.EatLoop || kind == PlayerSoundKind.PipeInhale || kind == PlayerSoundKind.RodReel;
    }
}
