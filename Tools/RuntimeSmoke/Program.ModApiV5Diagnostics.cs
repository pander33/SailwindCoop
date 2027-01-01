using System;
using System.Text;

internal static partial class Program
{
    private static void VerifyModApiV5DiagnosticOwnership() => WithRuntimeAssembly(asm =>
    {
        Type runtime = asm.GetType("SailwindCoop.ModApi.ModApiRuntime", true);
        Type policy = asm.GetType("SailwindCoop.WorldServer.ModWorldPolicy", true);
        Type scopeWire = asm.GetType("SailwindCoop.Net.ModScopeWire", true);
        Type entryType = asm.GetType("SailwindCoop.Net.NegotiatedModApiEntry", true);
        uint inactive = (uint)policy.GetField("InactiveFlag", V5Static).GetRawConstantValue(),
            required = (uint)policy.GetField("RequiredFlag", V5Static).GetRawConstantValue(),
            scoped = (uint)scopeWire.GetField("ScopesNegotiated", V5Static).GetRawConstantValue();
        object self = V5Register(asm, "com.smoke.diag-self"), adapter = V5Register(asm, "com.smoke.diag-adapter", self: false);
        string view = (string)runtime.GetMethod("DescribeSession", V5Static).Invoke(null, null);
        const string pending = " schema 1 (SessionSymmetric): Pending / AwaitSessionStart | World policy: not joined | Sync declared: ";
        Assert(view.Contains("com.smoke.diag-self" + pending + "self-managed"),
            "F8 shows the registration's actual self-sync owner without implying that a bare test runtime is Solo or joined");
        Assert(view.Contains("com.smoke.diag-adapter" + pending + "adapter if installed"),
            "F8 does not claim that every mod uses an installed built-in adapter");
        Assert(view.Contains("State bindings: none"), "F8 distinguishes no state bindings from cached keys");
        Assert(view.Contains("Owned scopes: none"), "F8 reports owned scopes summary");

        object endpoints = runtime.GetField("Endpoints", V5Static).GetValue(null);
        void ApplyAck(params object[] entries) => V5Call(endpoints, "ResetForDedicatedHandshake",
            V5Array(entryType, entries), 3u, Guid.Empty);
        object Entry(object mod, uint flags) => V5New(entryType, "ModId",
            mod.GetType().GetProperty("ModId").GetValue(mod), "SchemaVersion", (ushort)1, "NegotiatedFlags", flags);
        string Format(object mod)
        {
            var text = new StringBuilder();
            runtime.GetMethod("AppendModSynchronization", V5Static).Invoke(null, new object[] { text, mod, true });
            return text.ToString();
        }

        // Real endpoint ACK registry; intentionally no status list from the adapter lane.
        ApplyAck(Entry(self, inactive), Entry(adapter, scoped));
        Assert(Format(self).Contains("World policy: Inactive | Sync: inactive"),
            "a known inactive ACK must not appear optional when the separate list has no row");
        Assert(Format(adapter).Contains("World policy: Optional | Sync declared: adapter if installed"),
            "a scoped ACK without Required or Inactive reports Optional");
        ApplyAck(Entry(self, required), Entry(adapter, 1u));
        Assert(Format(self).Contains("World policy: Required | Sync declared: self-managed") &&
               Format(adapter).Contains("World policy: not reported by server | Sync declared: adapter if installed"),
            "honor a required ACK and do not infer Optional from an older endpoint-only ACK");
        ApplyAck(Entry(adapter, inactive));
        Assert(Format(self).Contains("World policy: not negotiated | Sync declared: self-managed") &&
               Format(adapter).Contains("World policy: Inactive | Sync: inactive"),
            "absence of an ACK is not a live sync decision, and inactive supersedes either declaration");
    });

    private static void VerifyModApiV5DiagnosticBindings() => WithRuntimeAssembly(asm =>
    {
        const string privatePlace = "private-diag-place";
        const uint itemId = 4182712;
        Guid request = Guid.NewGuid(), player = Guid.NewGuid();
        int portCalls = 0, modCallbacks = 0;
        var runtime = asm.GetType("SailwindCoop.ModApi.ModApiRuntime", true);
        Type portType = asm.GetType("SailwindCoop.ModApi.IModStateBindingPort", true);
        Type coreType = asm.GetType("SailwindCoop.ModApi.ModStateBindingCore", true);
        Type scopeType = asm.GetType("SailwindCoop.Net.ModStateScope", true);
        object Answer(string method, object[] args)
        {
            portCalls++;
            switch (method)
            {
                case "IsAuthorityFor":
                case "IsLoaded":
                    return true;
                case "Submit":
                    return request;
                case "Warn":
                    return null;
                default:
                    throw new Exception("Unexpected binding port call " + method);
            }
        }
        var core = Activator.CreateInstance(coreType, V5Instance, null,
            new[] { new V5Port(portType, Answer).GetTransparentProxy() }, null);
        object binding = V5Binding(asm, key => { modCallbacks++; return new byte[] { 70, 89 }; },
            (key, bytes, hours) => modCallbacks++, reset: () => modCallbacks++);
        void Bind(string scope, ushort keyId, object value) => V5Call(core, "Bind", Enum.Parse(scopeType, scope), keyId, value);
        Bind("Global", 1, binding);
        Bind("Vessel", 1, binding);
        Bind("Item", 1, binding);
        Bind("Item", 2, binding);
        Bind("Player", 1, binding);
        Bind("Scene", 1, binding);
        object place = V5Key(asm, "Scene", privatePlace);
        object item = V5Key(asm, "Item", itemId);
        V5Call(core, "OnStored", V5Key(asm, "Player", player), (ushort)1, V5Stored(0.0, 2), 1u, false);
        Assert((bool)V5Call(core, "MarkChanged", place, (ushort)1) && (bool)V5Call(core, "MarkChanged", item, (ushort)2),
            "real binding queue contains two changes");

        string Format()
        {
            int beforePort = portCalls, beforeCallbacks = modCallbacks;
            var text = new StringBuilder();
            runtime.GetMethod("AppendModBindingDiagnostics", V5Static).Invoke(null,
                new[] { text, V5Call(core, "ReadDiagnostics") });
            string line = text.ToString();
            Assert(portCalls == beforePort && modCallbacks == beforeCallbacks && !line.Contains(privatePlace) &&
                !line.Contains(itemId.ToString()) && !line.Contains(player.ToString()) && !line.Contains(request.ToString()),
                "reading F8 details invokes neither port nor mod callbacks and exposes no entity/receipt ids");
            return line;
        }
        Assert(Format().Contains("State bindings: world=1, vessel=1, item=2, player=1, place=1 | Queued changes: 2 | Awaiting receipts: 0"),
            "actual registered categories and queued keys are read without applying stored data");
        V5Call(core, "Tick", 12d, 3f);
        Assert(Format().Contains("Queued changes: 0 | Awaiting receipts: 1"),
            "one in-flight batch is not counted as two more queued changes");
        Bind("Item", 2, null);
        Assert(Format().Contains("item=1") && Format().Contains("Awaiting receipts: 1"),
            "unbinding removes the category count, not the already-sent receipt");
        V5Call(core, "EndSession");
        Assert(Format().Contains("State bindings: world=1, vessel=1, item=1, player=1, place=1 | Queued changes: 0 | Awaiting receipts: 0"),
            "world teardown clears this queue without losing next-world registrations");
        // Oversized payload must record LastRefusalReason and clear on EndSession.
        object hugeBinding = V5Binding(asm, key => new byte[8184], (key, bytes, hours) => { });
        Bind("Global", 9, hugeBinding);
        Assert((bool)V5Call(core, "MarkChanged", V5Key(asm, "Global"), (ushort)9), "oversized binding marks changed");
        V5Call(core, "Tick", 13d, 10f);
        string refReason = (string)coreType.GetProperty("LastRefusalReason", V5Instance).GetValue(core);
        Assert(!string.IsNullOrEmpty(refReason) && refReason.Contains("8183"),
            "oversized payload records refusal reason for F8 diagnostics: " + refReason);
        V5Call(core, "EndSession");
        Assert(string.IsNullOrEmpty((string)coreType.GetProperty("LastRefusalReason", V5Instance).GetValue(core)),
            "EndSession clears LastRefusalReason");
    });

    private static void VerifyModApiV5DiagnosticPrivacy() => WithRuntimeAssembly(asm =>
    {
        const string privateReason = "SECRET client-identity /private/key <color=red>hidden</color>\nexample";
        Type runtime = asm.GetType("SailwindCoop.ModApi.ModApiRuntime", true);
        object handle = V5Register(asm, "com.smoke.diag-privacy");
        var issues = handle.GetType().GetField("DiagnosticHistory", V5Instance).GetValue(handle);
        var probe = new WorldOperationProbe(asm, issues);
        string History()
        {
            var text = new StringBuilder();
            V5Call(issues, "AppendTo", text);
            return text.ToString();
        }
        void Refuse(string status, string reason, bool durable)
        {
            Guid id = Guid.NewGuid();
            Assert(probe.Charge(id) && probe.ReplyWithEvidence(id, status, probe.Route, durable, error: reason),
                "matching operation and reply " + status);
            probe.Tick();
        }
        // Real Offer/Observe/Collect. The mod can still see its real callback result; F8 cannot leak its raw text.
        Refuse("Rejected", privateReason, true);
        Assert(History().Contains("operation declined (recorded)") && !History().Contains("SECRET") &&
            !History().Contains("color") && !History().Contains("client-identity"), "never retain free-form error details");
        Refuse("Conflict", "The player's area has changed.", false);
        Refuse("Rejected", "Not enough money.", true);
        V5Call(issues, "OversizedBinding");
        Refuse("Conflict", "Mod state has changed.", true);
        Refuse("Rejected", "The item is reserved by another operation.", false);
        string events = History();
        Assert(!events.Contains("operation declined") &&
            events.IndexOf("item reserved (no durable receipt)", StringComparison.Ordinal) <
            events.IndexOf("mod state changed (recorded)", StringComparison.Ordinal) &&
            events.Contains("8183") && events.Contains("insufficient funds (recorded)") &&
            events.EndsWith("player area changed (no durable receipt)", StringComparison.Ordinal),
            "five interleaved local/server issues, most recent first, distinguish transient from recorded");

        object route = probe.Route;
        var viewType = asm.GetType("SailwindCoop.ModApi.ModSessionCapabilities", true);
        object view = Activator.CreateInstance(viewType, true);
        var topo = viewType.GetProperty("Topology", V5Instance);
        topo.SetValue(view, Enum.Parse(topo.PropertyType, "Dedicated"));
        viewType.GetProperty("Status", V5Instance).SetValue(view, "Ready");
        viewType.GetProperty("Reason", V5Instance).SetValue(view, "Connected");
        foreach (string flag in new[] { "HasCompatiblePeer", "HasServerEndpoint", "ConsumablesReady", "WorldContentReady" })
            viewType.GetProperty(flag, V5Instance).SetValue(view, true);
        var publish = runtime.GetMethod("PublishDiagnosticAdmission", V5Static);
        publish.Invoke(null, new object[] { route, probe.Actor, probe.Player, probe.World });
        var entryType = asm.GetType("SailwindCoop.Net.NegotiatedModApiEntry", true);
        uint scopeFlag = (uint)asm.GetType("SailwindCoop.Net.ModScopeWire", true).GetField("ScopesNegotiated", V5Static).GetRawConstantValue();
        object entry = V5New(entryType, "ModId", handle.GetType().GetProperty("ModId").GetValue(handle),
            "SchemaVersion", (ushort)1, "NegotiatedFlags", scopeFlag);
        V5Call(runtime.GetField("Endpoints", V5Static).GetValue(null), "ResetForDedicatedHandshake",
            V5Array(entryType, entry), probe.Actor, probe.Player);
        string DisplayAt(object observed)
        {
            var text = new StringBuilder();
            runtime.GetMethod("AppendDiagnosticModRow", V5Static).Invoke(null, new[] { text, handle, view, observed });
            return text.ToString();
        }
        string Display() => DisplayAt(probe.Route);
        Assert(Display().Contains("Owned scopes: own player") && Display().Contains("Recent issues") &&
            !Display().Contains(probe.World) && !Display().Contains(probe.Player.ToString()),
            "current admitted F8 scope shows no player or world identifiers");
        probe.Ticket++; Assert(!Display().Contains("Recent issues"), "replacement join is not its predecessor"); probe.Ticket--;
        probe.Actor++; Assert(!Display().Contains("Recent issues"), "different actor is not the previous observer"); probe.Actor--;
        probe.Epoch++; Assert(!Display().Contains("own player"), "different world epoch"); probe.Epoch--;
        probe.Session++; Assert(!Display().Contains("Recent issues"), "different server session"); probe.Session--;
        probe.Profile++;
        string retired = Display();
        Assert(retired.Contains("Pending / AwaitPublishedSession | World policy: not joined") &&
            !retired.Contains("Ready / Connected") && !retired.Contains(" | server") && !retired.Contains(" | peer") &&
            !retired.Contains(" | consumables") && !retired.Contains(" | world content") &&
            !retired.Contains("Recent issues"), "losing the local slot masks every session-derived field, not just scopes");
        probe.Profile--;
        string noLease = DisplayAt(Activator.CreateInstance(probe.Route.GetType()));
        Assert(noLease.Contains("Pending / AwaitPublishedSession") && !noLease.Contains("Connected") &&
            !noLease.Contains(" | server") && !noLease.Contains("Recent issues"),
            "losing the lease completely must hide the previous endpoint snapshot");
        Assert(Display().Contains("Ready / Connected") && Display().Contains(" | peer | server | consumables | world content"),
            "current admission still sees the real snapshot; F8 did not modify public capabilities");
        string world = probe.World; probe.World = "other-world"; Assert(!Display().Contains("Recent issues"), "foreign world"); probe.World = world;
        Guid player = probe.Player; probe.Player = Guid.NewGuid(); Assert(!Display().Contains("Recent issues"), "foreign player"); probe.Player = player;
        string noGame = (string)runtime.GetMethod("DescribeSession", V5Static).Invoke(null, null);
        Assert(!noGame.Contains("Recent issues") && !noGame.Contains("own player"),
            "actual F8 entry does not publish an active cut when there is no live Unity client");

        // A still-unsettled operation can be recovered by its original world/player after rejoin.
        Guid pending = Guid.NewGuid();
        Assert(probe.Charge(pending), "one pending write");
        int[] Counts()
        {
            object[] args = { probe.Route, 0, 0 };
            V5Call(probe.Client, "ReadDiagnosticCounts", args);
            return new[] { (int)args[1], (int)args[2] };
        }
        int[] before = Counts();
        Assert(before[0] == 1 && before[1] > 0, "current pending and unresolved");
        probe.Profile++; Assert(Counts()[0] == 0 && Counts()[1] == 0, "no other profile's work"); probe.Profile--;
        probe.Player = Guid.NewGuid(); Assert(Counts()[0] == 0 && Counts()[1] == 0, "no other player's work"); probe.Player = player;
        probe.World = "other-world"; Assert(Counts()[0] == 0 && Counts()[1] == 0, "no other world's work"); probe.World = world;
        probe.Ticket++; Assert(Counts()[0] == 0 && Counts()[1] == before[1], "recovery, not the old in-flight attempt");
        runtime.GetMethod("OnDedicatedHandshakeAck", V5Static).Invoke(null, new object[] { null, probe.Actor, player });
        Assert(History().Length == 0, "the admitted handshake clears history regardless of the previous cut");
        probe.Tick();
        Assert(History().Length == 0 && Counts()[1] == before[1], "late old timeout cannot populate this join's history or clear recovery");
        publish.Invoke(null, new object[] { probe.Route, probe.Actor, probe.Player, probe.World });
        Refuse("Rejected", "Not enough money.", true);
        probe.Session++;
        publish.Invoke(null, new object[] { probe.Route, probe.Actor, probe.Player, probe.World });
        Assert(History().Length == 0, "direct replacement of an admission cannot adopt its predecessor's history");
    });

    private static void VerifyModApiV5DiagnosticItemSample() => WithRuntimeAssembly(asm =>
    {
        bool ownsFirst = true;
        int portCalls = 0;
        var portType = asm.GetType("SailwindCoop.ModApi.IModScopePort", true);
        object Answer(string method, object[] args)
        {
            portCalls++;
            switch (method)
            {
                case "get_IsSolo": return false;
                case "get_IsReady":
                case "get_HasPublishedWorldSession":
                case "ItemExists": return true;
                case "ControlsItem": return ownsFirst && (uint)args[0] == 17;
                case "get_SimulatedBoats": return Array.Empty<ushort>();
                case "Post": return null;
                default: throw new Exception("unexpected diagnostic port call " + method);
            }
        }
        object service = Activator.CreateInstance(asm.GetType("SailwindCoop.ModApi.ModScopeService", true),
            V5Instance, null, new object[] { 9u, "com.smoke.diag-scope", new V5Port(portType, Answer).GetTransparentProxy() }, null);
        int[] Sample()
        {
            object[] args = { false, 0, 0, 0 };
            int reads = portCalls;
            V5Call(service, "ReadOwnedScopeCounts", args);
            Assert(portCalls == reads, "reading F8 must never renew item interest or query the world");
            return new[] { (int)args[2], (int)args[3] };
        }
        Assert(Sample()[0] == -1, "not sampled is not zero");
        V5Call(service, "IsAuthorityFor", V5Key(asm, "Item", 17u)); V5Call(service, "IsAuthorityFor", V5Key(asm, "Item", 18u));
        V5Call(service, "Tick", 1f); Assert(Sample()[0] == 2 && Sample()[1] == 1, "one owned among two actually observed");
        ownsFirst = false; V5Call(service, "Tick", 1f); Assert(Sample()[1] == 0, "authority withdrawal updates on regular tick");
        V5Call(service, "Reset"); Assert(Sample()[0] == -1, "a new world cannot inherit the last sample");
    });
}
