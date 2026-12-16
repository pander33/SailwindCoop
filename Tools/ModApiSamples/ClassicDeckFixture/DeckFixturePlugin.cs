using System;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using SailwindCoop.ModBridge;
using UnityEngine;

namespace SailwindClassicDeckFixture
{
    // A disposable test only. Does not create items or load an external asset.
    [BepInPlugin(GuidText, "Classic Deck Fixture", "1.0.0")]
    [BepInDependency("com.sailwind.coop", BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class DeckFixturePlugin : BaseUnityPlugin
    {
        private const string GuidText = "examples.sailwind.classicfixture";
        private const ushort Request = 1, Reply = 2;
        private const byte Read = 1, Change = 2;
        private CoopModBridge _bridge;
        private ConfigEntry<int> _item;
        private ConfigEntry<KeyCode> _key;
        private Guid _pending, _ticket;
        private float _deadline, _promptUntil;
        private int _selectedItem;
        private bool _desired;
        private byte _pendingOp;

        private void Awake()
        {
            int prefab = Config.Bind("Test", "PrefabIndex", 0,
                "Known eligible vanilla deck item prefab, same on every participant. 0 disables the sample.").Value;
            _item = Config.Bind("Test", "SharedItemId", 0,
                "Shared SaveablePrefab instance ID on the disposable host world. 0 disables local input.");
            _key = Config.Bind("Test", "FixtureKey", KeyCode.F7, "Read first; press again to confirm.");
            if (prefab <= 0 || prefab > short.MaxValue) { enabled = false; return; }
            var compatibility = unchecked(0xd3c00000u + (uint)prefab);
            CoopModBridge.SessionCapabilities status;
            if (!CoopModBridge.TryCreate(GuidText, "Classic Deck Fixture", "1.0.0", out _bridge, out status, 1,
                CoopModBridge.PolicyWorldCritical, 0x46495831u) ||
                !_bridge.DeclareClassicItemFixtures(compatibility, new[] { prefab }) ||
                !_bridge.RegisterPacketHandler(Request, true, OnRequest) ||
                !_bridge.RegisterPacketHandler(Reply, true, OnReply))
            {
                Logger.LogWarning("Classic fixture API unavailable. No item changes are enabled.");
                enabled = false;
                return;
            }
            _bridge.SessionEnded += Reset;
        }

        private void OnDestroy()
        {
            if (_bridge != null) _bridge.SessionEnded -= Reset;
        }

        private void Reset(string reason) { _pending = _ticket = Guid.Empty; }

        private static bool IsClassic()
        {
            return CoopModBridge.IsInSession && CoopModBridge.Topology == CoopModBridge.TopologyLegacyP2P;
        }

        private void Update()
        {
            if (!IsClassic() || !GameState.playing || GameState.currentlyLoading) return;
            float now = Time.realtimeSinceStartup;
            if (_pending != Guid.Empty && now >= _deadline)
            {
                Reset("");
                _bridge.ShowToast("No host reply. Check the item before trying again.");
            }
            if (_item.Value <= 0 || !Input.GetKeyDown(_key.Value) || _pending != Guid.Empty ||
                _bridge.GetExternalUiBlocks() != CoopModBridge.UiBlockNone) return;
            uint id = (uint)_item.Value;
            GameObject go;
            if (!_bridge.TryGetItem(id, out go) || !go)
            {
                _bridge.ShowToast("This shared deck item is not loaded.");
                return;
            }
            byte op = _ticket != Guid.Empty && _selectedItem == _item.Value && now < _promptUntil ? Change : Read;
            _pending = Guid.NewGuid();
            _pendingOp = op;
            _deadline = now + 4f;
            byte[] data = Encode(delegate(BinaryWriter writer)
            {
                writer.Write(op);
                writer.Write(_pending.ToByteArray());
                if (op == Read) writer.Write(id);
                else { writer.Write(_ticket.ToByteArray()); writer.Write(_desired); }
            });
            _ticket = Guid.Empty;
            _selectedItem = _item.Value;
            _bridge.SendPacket(CoopModBridge.RouteToBubbleLeader, Request, data);
        }

        private void OnRequest(uint sender, ushort message, bool reliable, byte[] payload)
        {
            if (!IsClassic() || _bridge.GetLocalNetId() != 1 || !reliable || payload == null ||
                (payload.Length != 21 && payload.Length != 34)) return;
            byte[] response;
            using (var reader = new BinaryReader(new MemoryStream(payload, false)))
            {
                byte op = reader.ReadByte();
                Guid requestId = new Guid(reader.ReadBytes(16));
                Guid ticket = Guid.Empty;
                uint revision;
                bool nailed = false, ok;
                if (op == Read && payload.Length == 21)
                    ok = _bridge.TryOpenClassicItemFixture(sender, reader.ReadUInt32(), out ticket, out revision, out nailed);
                else if (op == Change && payload.Length == 34)
                    ok = _bridge.TryApplyClassicItemFixture(sender, new Guid(reader.ReadBytes(16)), reader.ReadBoolean(), out revision);
                else return;
                response = Encode(delegate(BinaryWriter writer)
                {
                    writer.Write(op); writer.Write(requestId.ToByteArray()); writer.Write(ok);
                    writer.Write(ticket.ToByteArray()); writer.Write(revision); writer.Write(nailed);
                });
            }
            if (sender == 1) OnReply(1, Reply, true, response);
            else _bridge.SendPacket(CoopModBridge.RouteToSpecificPlayer, Reply, response, targetNetId: sender);
        }

        private void OnReply(uint sender, ushort message, bool reliable, byte[] payload)
        {
            if (!IsClassic() || sender != 1 || !reliable || _pending == Guid.Empty || payload == null ||
                payload.Length != 39) return;
            using (var reader = new BinaryReader(new MemoryStream(payload, false)))
            {
                byte op = reader.ReadByte();
                if (op != _pendingOp || new Guid(reader.ReadBytes(16)) != _pending) return;
                _pending = Guid.Empty;
                if (!reader.ReadBoolean()) { _bridge.ShowToast("Item unavailable or changed. Read it again."); return; }
                if (op == Change) { _bridge.ShowToast("Deck item updated by the host."); return; }
                _ticket = new Guid(reader.ReadBytes(16));
                uint revision = reader.ReadUInt32();
                _desired = !reader.ReadBoolean();
                _promptUntil = Time.realtimeSinceStartup + 4f;
                _bridge.ShowToast((_desired ? "Fasten" : "Release") + " this deck item (rev " + revision +
                    ")? Press " + _key.Value + " again to confirm.", 4f);
            }
        }

        private static byte[] Encode(Action<BinaryWriter> write)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                write(writer);
                return stream.ToArray();
            }
        }
    }
}
