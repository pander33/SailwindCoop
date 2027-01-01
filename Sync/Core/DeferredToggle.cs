using System;

namespace SailwindCoop.Sync
{
    /// <summary>Keep the latest authoritative target until the game's animation accepts it.</summary>
    internal sealed class DeferredToggle
    {
        public bool Target { get; set; }
        public bool HasInteraction { get; private set; }
        public void Receive(bool target, bool interaction)
        {
            Target = target;
            HasInteraction |= interaction;
        }
        public bool TryApply(Func<bool> read, Action activate, bool canActivate = true)
        {
            if (read() == Target) return true;
            if (!canActivate) return false;
            activate(); // Vanilla may ignore this while an earlier animation is running.
            return read() == Target;
        }
    }
}
