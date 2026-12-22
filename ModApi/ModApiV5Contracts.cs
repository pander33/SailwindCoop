using System;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.ModApi
{
    /// <summary>Names one piece of shared state: the world, a vessel, an item, a player or a place.</summary>
    public readonly struct ModStateKeyRef : IEquatable<ModStateKeyRef>
    {
        private readonly string _sceneKey;

        private ModStateKeyRef(ModStateScope scope, ushort boatIndex = 0, uint itemId = 0u, Guid playerId = default, string sceneKey = null)
        {
            Scope = scope;
            BoatIndex = boatIndex;
            ItemId = itemId;
            PlayerId = playerId;
            _sceneKey = sceneKey;
        }

        public ModStateScope Scope { get; }
        public ushort BoatIndex { get; }
        public uint ItemId { get; }
        public Guid PlayerId { get; }
        public string SceneKey => _sceneKey ?? "";

        public static ModStateKeyRef Global() => new ModStateKeyRef(ModStateScope.Global);
        public static ModStateKeyRef Vessel(ushort boatIndex) => new ModStateKeyRef(ModStateScope.Vessel, boatIndex: boatIndex);
        public static ModStateKeyRef Item(uint itemId) => new ModStateKeyRef(ModStateScope.Item, itemId: itemId);
        public static ModStateKeyRef Player(Guid playerId) => new ModStateKeyRef(ModStateScope.Player, playerId: playerId);

        /// <summary>A place on the map under a name the mod chooses, for example an island farm.</summary>
        public static ModStateKeyRef Scene(string sceneKey)
        {
            string key = ModIdHasher.SanitizeSceneKey(sceneKey);
            if (key.Length == 0) throw new ArgumentException("A place needs a name.", nameof(sceneKey));
            return new ModStateKeyRef(ModStateScope.Scene, sceneKey: key);
        }

        public bool Equals(ModStateKeyRef other) => Scope == other.Scope && BoatIndex == other.BoatIndex &&
            ItemId == other.ItemId && PlayerId == other.PlayerId && string.Equals(SceneKey, other.SceneKey, StringComparison.Ordinal);

        public override bool Equals(object obj) => obj is ModStateKeyRef other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = (int)Scope * 397 ^ BoatIndex;
                hash = hash * 397 ^ (int)ItemId;
                hash = hash * 397 ^ PlayerId.GetHashCode();
                return hash * 397 ^ StringComparer.Ordinal.GetHashCode(SceneKey);
            }
        }

        public override string ToString()
        {
            switch (Scope)
            {
                case ModStateScope.Vessel: return "Vessel:" + BoatIndex;
                case ModStateScope.Item: return "Item:" + ItemId;
                case ModStateScope.Player: return "Player:" + PlayerId;
                case ModStateScope.Scene: return "Scene:" + SceneKey;
                default: return Scope.ToString();
            }
        }
    }

    /// <summary>
    /// Connects one kind of mod state to the world. The responsible player calls <see cref="IModStateClient.MarkChanged"/>;
    /// Sailwind Co-op captures the state, saves it on the server and applies it for everyone else, including players who
    /// join later. In Solo nothing is called: the mod keeps its own save.
    /// </summary>
    public sealed class ModStateBinding
    {
        // Only a calendar-ordered binding opts in. Existing Apply callbacks never wait for a future stamp.
        internal bool WaitForWriteClock { get; set; }

        /// <summary>Returns the complete state of the key, at most 8183 bytes. Null removes the entry.</summary>
        public Func<ModStateKeyRef, byte[]> Capture { get; set; }

        /// <summary>
        /// Shows a stored state: the data (null when it was removed) and the game hours since it was saved. It can run again
        /// for the same value, for example when an item is loaded again. MarkChanged has no effect inside it.
        /// </summary>
        public Action<ModStateKeyRef, byte[], double> Apply { get; set; }

        /// <summary>Optional: true when the state can be applied now. By default the item or vessel must be loaded.</summary>
        public Func<ModStateKeyRef, bool> CanApply { get; set; }

        /// <summary>Optional: forgets everything from the previous world, before joining and after leaving one.</summary>
        public Action Reset { get; set; }
    }

    /// <summary>
    /// Says which player simulates each part of the world. Players can be spread over the whole map, so there is no
    /// single world leader: ask for the exact state you are about to change. In Solo the answer is always yes; while
    /// joining or reconnecting it is always no. The server has the last word on every write.
    /// </summary>
    public interface IModScopeService
    {
        /// <summary>How this world treats the mod. The server decides.</summary>
        ModWorldStatus WorldStatus { get; }

        /// <summary>True when this player runs the simulation for the given state right now.</summary>
        bool IsAuthorityFor(ModStateKeyRef key);

        /// <summary>
        /// Offers this player to run the mod's world-wide simulation. The server keeps one ready player for each mod.
        /// Report ready only after the mod has loaded its world state. The answer is remembered across reconnects.
        /// </summary>
        void SetWorldExecutorReady(bool ready);

        /// <summary>
        /// Tells the server that this player uses a place. The leader of the nearest group becomes responsible for it.
        /// Dispose the result on leaving. One player can hold 64 places at a time.
        /// </summary>
        IDisposable AcquireScene(string sceneKey, Vector3 localPosition);

        /// <summary>True for the local player and the current members of their crew.</summary>
        bool IsCrewmate(Guid playerId);

        /// <summary>
        /// Raised from the mod tick when the answer of <see cref="IsAuthorityFor"/> changes, for the world, places,
        /// simulated vessels and every key the mod has asked about in this session.
        /// </summary>
        event Action<ModStateKeyRef, bool> AuthorityChanged;
    }
}
