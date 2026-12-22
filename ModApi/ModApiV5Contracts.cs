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
