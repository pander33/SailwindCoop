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
}
