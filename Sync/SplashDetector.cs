using System;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Detects when a player splashes into water after being airborne or dropping quickly.
    /// Pure C# state machine (no UnityEngine dependency) so RuntimeSmoke can test it standalone.
    /// </summary>
    public sealed class SplashDetector
    {
        private bool _initialized;
        private bool _wasInWater;
        private float _airSeconds;
        private float _cooldown;
        private float _minVelY;

        public bool Advance(bool inWater, StepGround ground, float velY, float dt, out float intensity)
        {
            intensity = 0f;
            if (!_initialized)
            {
                _wasInWater = inWater;
                _initialized = true;
                return false;
            }

            float safeDt = dt > 0f && !float.IsInfinity(dt) ? dt : 0f;
            float safeVelY = float.IsNaN(velY) || float.IsInfinity(velY) ? 0f : velY;

            _cooldown = Math.Max(0f, _cooldown - safeDt);

            if (!inWater)
            {
                if (ground == StepGround.None)
                {
                    _airSeconds += safeDt;
                    _minVelY = Math.Min(_minVelY, safeVelY);
                }
                else
                {
                    _airSeconds = 0f;
                    _minVelY = 0f;
                }
            }

            if (!_wasInWater && inWater)
            {
                float dropSpeed = Math.Max(0f, -Math.Min(safeVelY, _minVelY));
                if (_cooldown <= 0f && (_airSeconds >= 0.15f || dropSpeed >= 1.8f))
                {
                    float raw = dropSpeed > 0.01f ? dropSpeed / 7.5f : 0.45f;
                    intensity = Math.Min(1f, Math.Max(0.25f, raw));
                    _cooldown = 0.8f;
                    _airSeconds = 0f;
                    _minVelY = 0f;
                    _wasInWater = true;
                    return true;
                }
            }

            _wasInWater = inWater;
            if (inWater)
            {
                _airSeconds = 0f;
                _minVelY = 0f;
            }
            return false;
        }

        public void Reset()
        {
            _initialized = false;
            _wasInWater = false;
            _airSeconds = 0f;
            _cooldown = 0f;
            _minVelY = 0f;
        }
    }

    /// <summary>
    /// Tracks a brief wet period after leaving water so avatars drip and leave wet steps for a few
    /// seconds without carrying moisture forever.
    /// </summary>
    public sealed class WetExitTracker
    {
        public const float MinSubmergeSec = 0.35f;
        public const float DryDurationSec = 6.0f;

        private bool _wasInWater;
        private float _submergedSec;
        private float _wetRemaining;

        public bool IsWet => _wetRemaining > 0f;
        public float WetFactor => _wetRemaining > 0f ? Math.Min(1f, _wetRemaining / DryDurationSec) : 0f;

        public void Advance(bool inWater, float dt)
        {
            float safeDt = dt > 0f && !float.IsInfinity(dt) ? dt : 0f;
            if (inWater)
            {
                _submergedSec += safeDt;
                _wetRemaining = 0f;
                _wasInWater = true;
                return;
            }

            if (_wasInWater)
            {
                _wasInWater = false;
                if (_submergedSec >= MinSubmergeSec)
                    _wetRemaining = DryDurationSec;
                _submergedSec = 0f;
            }

            if (_wetRemaining > 0f)
                _wetRemaining = Math.Max(0f, _wetRemaining - safeDt);
        }

        public void Reset()
        {
            _wasInWater = false;
            _submergedSec = 0f;
            _wetRemaining = 0f;
        }
    }
}
