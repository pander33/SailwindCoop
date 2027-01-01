using System;
using BepInEx;
using SailwindCoop.ModBridge;
using UnityEngine;

namespace LanternCrate
{
    // Dedicated-only reference mod. No hard link to SailwindCoop or custom server assembly.
    [BepInPlugin(ModGuid, "Lantern Crate", "1.0.0")]
    [BepInDependency("com.sailwind.coop", BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class LanternPlugin : BaseUnityPlugin
    {
        public const string ModGuid = "examples.sailwind.lanterncrate";
        internal const int Box = 24570, Unit = 24571, Capacity = 8;
        private const string Offer = "lantern-crate-gold-rock";
        private static readonly Vector3 Merchant = new Vector3(-43645.439f, 2.797f, -44054.786f);
        internal static LanternPlugin Instance;
        private CoopModBridge _bridge;
        private GameObject[] _templates;
        private PrefabsDirectory _bound;
        private bool _pending, _uncertain;
        private float _confirmUntil;
        private int _lastAction = -1;

        private void Awake()
        {
            // The server checks both offer terms (including price) and box layout
            // against these fingerprints before enabling this package. See README.
            CoopModBridge.SessionCapabilities status;
            if (!CoopModBridge.TryCreate(ModGuid, "Lantern Crate", "1.0.0", out _bridge, out status,
                1, CoopModBridge.PolicyWorldCritical, 0xebd35d16u) ||
                !_bridge.DeclareWorldContent(0xa699734bu, new[] { "lantern-crate" },
                    new[] { Box }, new[] { Unit }, new[] { Capacity }))
            {
                Logger.LogWarning("Lantern Crate requires the world content API. Status: " + status.Status);
                enabled = false;
                return;
            }

            var root = new GameObject("Lantern Crate templates");
            root.SetActive(false); // Suppress Awake on templates; clones outside this root are active.
            root.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(root);
            _templates = new[] { Build(root.transform, Box), Build(root.transform, Unit) };
            Instance = this;
            _bridge.SessionEnded += Reset;
            BindDirectory();
        }

        private void OnDestroy()
        {
            if (_bridge != null) _bridge.SessionEnded -= Reset;
            if (Instance == this) Instance = null;
            if (_bridge != null) _bridge.Dispose();
        }

        private void Reset(string reason)
        {
            _pending = _uncertain = false;
            _confirmUntil = 0;
            _lastAction = -1;
        }

        private void BindDirectory()
        {
            var dir = PrefabsDirectory.instance;
            if (!dir || dir == _bound || dir.directory == null || dir.shipItems == null) return;
            if (!_bridge.RegisterConsumables(_templates))
            {
                Logger.LogError("Cannot bind lantern slots. Check for an item ID conflict.");
                enabled = false;
                return;
            }
            _bound = dir;
        }

        // Two presses to confirm an in-game purchase. No Shopkeeper call or local debit.
        private void Update()
        {
            BindDirectory();
            if (!Input.GetKeyDown(KeyCode.F6) || !Ready()) return;
            var hand = FindObjectOfType<GoPointer>();
            if (!hand || hand.GetHeldItem() ||
                (CoopModBridge.ToRealPos(hand.transform.position) - Merchant).sqrMagnitude > 12f * 12f)
            {
                _confirmUntil = 0;
                _bridge.ShowToast("Stand by the Gold Rock merchant with an empty hand.");
                return;
            }
            if (_confirmUntil <= Time.realtimeSinceStartup)
            {
                _confirmUntil = Time.realtimeSinceStartup + 4f;
                _bridge.ShowToast("Buy eight lanterns for 80 (local currency)? Press F6 again to confirm.", 4f);
                return;
            }
            Submit(1, hand, 0, Box, Capacity, Offer);
        }

        internal void Activate(LanternItem item, GoPointer hand)
        {
            if (!hand || !item || !item.sold || !Ready()) return;
            int prefab = item.GetComponent<SaveablePrefab>().prefabIndex;
            bool box = prefab == Box;
            if (box ? item.held || hand.GetHeldItem() || item.amount <= 0 : hand.GetHeldItem() != item) return;
            uint id;
            if (!_bridge.TryGetItemId(item, out id) || id == 0) return;
            Submit(box ? (byte)2 : (byte)3, hand, id, prefab, (int)item.amount, "");
        }

        private bool Ready()
        {
            if (!enabled || !_bound || _pending || _lastAction == Time.frameCount ||
                !GameState.playing || GameState.currentlyLoading || _bridge.GetExternalUiBlocks() != 0) return false;
            if (_uncertain) { Reconnect(); return false; }
            var status = _bridge.GetSessionCapabilities();
            if (status.WorldContentReady) return true;
            _bridge.ShowToast("Lanterns unavailable: " + status.Status + " (" + status.Reason + ").");
            return false;
        }

        private void Submit(byte op, GoPointer hand, uint source, int prefab, int amount, string offer)
        {
            _pending = true;
            _lastAction = Time.frameCount;
            _confirmUntil = 0;
            bool queued = _bridge.RequestConsumable(Guid.NewGuid().ToString("N"), op, source, prefab, amount, offer,
                delegate(bool success, uint grant, int remaining, string reason)
                {
                    _pending = false;
                    if (!this || !CoopModBridge.IsInSession) return;
                    if (!success)
                    {
                        if (string.IsNullOrEmpty(reason) || reason.IndexOf("unknown", StringComparison.OrdinalIgnoreCase) >= 0)
                            Reconnect();
                        else _bridge.ShowToast(reason);
                        return;
                    }
                    // ItemSync already applied the authoritative count/removal. Never subtract twice.
                    if (!_bridge.ConsumablesReady || !hand) { Reconnect(); return; }
                    if (op == 3) { Glow(hand); return; }
                    _uncertain = true;
                    if (Project(hand, grant, op == 1 ? Box : Unit)) _uncertain = false;
                    else Reconnect();
                });
            if (!queued) { _pending = false; _bridge.ShowToast("Lantern request not sent."); }
        }

        private bool Project(GoPointer hand, uint id, int prefab)
        {
            if (!FloatingOriginManager.instance || id == 0) return false;
            GameObject go;
            if (!_bridge.TryGetItem(id, out go) || !go)
            {
                go = Instantiate(_templates[prefab == Box ? 0 : 1],
                    hand.transform.position + hand.transform.forward * .6f, Quaternion.identity);
                go.transform.SetParent(FloatingOriginManager.instance.transform, true);
                if (!_bridge.BindConsumable(id, go)) { Destroy(go); return false; }
                go.GetComponent<SaveablePrefab>().RegisterToSave();
            }
            var item = go.GetComponent<LanternItem>();
            if (!item || !item.sold || item.GetComponent<SaveablePrefab>().prefabIndex != prefab) return false;
            if (!hand.GetHeldItem() && !item.held) hand.PickUpItem(item);
            return hand.GetHeldItem() == item;
        }

        private void Reconnect()
        {
            _uncertain = true;
            _bridge.ShowToast("Reconnect to refresh your lanterns. Do not retry this purchase.");
        }

        private static GameObject Build(Transform parent, int prefab)
        {
            bool box = prefab == Box;
            var go = new GameObject(box ? "Lantern crate" : "Pocket lantern");
            go.transform.SetParent(parent, false);
            var shape = GameObject.CreatePrimitive(PrimitiveType.Cube);
            shape.transform.SetParent(go.transform, false);
            shape.transform.localScale = box ? new Vector3(.3f, .18f, .2f) : new Vector3(.08f, .15f, .08f);
            shape.GetComponent<Renderer>().material.color = box ? new Color(.45f, .24f, .1f) : Color.yellow;
            Destroy(shape.GetComponent<Collider>());
            go.AddComponent<BoxCollider>().size = shape.transform.localScale;
            go.AddComponent<Rigidbody>().isKinematic = true;
            var item = go.AddComponent<LanternItem>();
            go.AddComponent<SaveablePrefab>().prefabIndex = prefab;
            item.name = go.name;
            item.description = box ? "Set down and activate to take a lantern." : "Hold and activate for light.";
            item.category = TransactionCategory.toolsAndSupplies;
            item.sold = true;
            item.amount = box ? Capacity : 1;
            item.health = 1;
            item.mass = box ? 1.5f : .15f;
            item.value = 0;
            item.holdDistance = .7f;
            item.inventoryScale = .6f;
            return go;
        }

        private static void Glow(GoPointer hand)
        {
            // Cosmetic only, local to the buyer. Shared state is the confirmed consumption.
            var lamp = new GameObject("Lantern glow");
            lamp.transform.SetParent(hand.transform, false);
            lamp.transform.localPosition = Vector3.forward * .6f;
            var light = lamp.AddComponent<Light>();
            light.color = new Color(1f, .75f, .4f);
            light.range = 8f;
            light.intensity = 2f;
            Destroy(lamp, 15f);
        }
    }

    public sealed class LanternItem : ShipItem
    {
        public override void OnAltActivate() { }
        public override void OnAltActivate(GoPointer pointer)
        {
            if (LanternPlugin.Instance) LanternPlugin.Instance.Activate(this, pointer);
        }

        public override void UpdateLookText()
        {
            bool box = GetComponent<SaveablePrefab>().prefabIndex == LanternPlugin.Box;
            lookText = box ? name + " (" + (int)amount + "/8)\nSet down and activate to take one"
                           : name + "\nHold and activate for light";
        }

        private int _shown = -1;
        private void LateUpdate()
        {
            if (_shown == (int)amount) return;
            _shown = (int)amount;
            UpdateLookText();
        }
    }
}
