using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void VerifyModNetworkTime()
    {
        using var module = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var api = module.MainModule.GetType("SailwindCoop.ModApi.CoopModApi");
        var publicProbe = api.Methods.Single(m => m.Name == "TryGetNetworkTimeMs");
        Assert(publicProbe.IsPublic && publicProbe.IsStatic && publicProbe.ReturnType.Name == "Boolean" &&
            publicProbe.Parameters.Single().IsOut && publicProbe.Parameters.Single().ParameterType.FullName == "System.Int64&",
            "the public direct-DLL API adds a bool/out-long query without requiring a new interface");
        Assert(api.Methods.Any(m => m.Name == "TryGetNetworkRunTimeMs" && m.IsPublic &&
            m.Parameters.Count == 2 && m.Parameters[0].IsOut && m.Parameters[0].ParameterType.FullName == "System.Guid&" &&
            m.Parameters[1].IsOut && m.Parameters[1].ParameterType.FullName == "System.Int64&"),
            "persisted effects need a public clock paired to the current WorldServer run");
        var runtime = module.MainModule.GetType("SailwindCoop.ModApi.ModApiRuntime");
        string[] Calls(string method) => runtime.Methods.Single(m => m.Name == method).Body.Instructions
            .Select(i => i.Operand as MethodReference).Where(m => m != null).Select(m => m.Name).ToArray();
        var published = Calls("TryGetNetworkTimeMs");
        var probe = Calls("TryReadPublishedNetworkTime");
        var interp = Calls("CurrentInterpClockMs");
        Assert(published.Contains("get_SessionClock") && published.Contains("get_Dedicated") &&
            published.Contains("op_Equality") && published.Contains("TryReadPublishedNetworkTime") &&
            !published.Contains("get_Net"),
            "the public query uses the current Unity owner, its actual session and its composed clock");
        Assert(probe.Contains("get_HasSample") && probe.Contains("get_ServerTick") &&
            probe.Contains("get_HasPublishedWorldSession") && probe.Contains("get_IsConnected") &&
            !probe.Contains("get_Net") && !probe.Contains("NowMs") && !probe.Contains("CurrentInterpClockMs") &&
            interp.Contains("get_SessionClock") && interp.Contains("get_ServerTick"),
            "the query and interpolator read the same clock, without exposing the interpolator's no-context fallback");

        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            Type rootType = assembly.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            var ambient = rootType.GetProperty("Instance");
            object previous = ambient.GetValue(null);

            Type clockType = assembly.GetType("SailwindCoop.Net.NetClock", true);
            object clock = Activator.CreateInstance(clockType);

            Type ctx = assembly.GetType("SailwindCoop.Sync.CoopSessionContext", true);
            Type sessionType = assembly.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            object client = Activator.CreateInstance(sessionType, Activator.CreateInstance(ctx), null, null, clock);

            var state = sessionType.GetProperty("State");
            var peerField = sessionType.GetField("_serverPeer", hidden);
            object peer = FormatterServices.GetUninitializedObject(peerField.FieldType);
            Type conn = peerField.FieldType.GetProperty("ConnectionState").PropertyType;
            var peerState = peerField.FieldType.GetFields(hidden | BindingFlags.Public).Single(f => f.FieldType == conn);
            var scoped = sessionType.GetProperty("SupportsScopedAuthorityV1", hidden);
            void Phase(string name) => state.SetValue(client, Enum.Parse(state.PropertyType, name));
            void Flag(string name, bool on) => sessionType.GetField(name, hidden).SetValue(client, on);
            void Root(object value) => ambient.GetSetMethod(true).Invoke(null, new[] { value });
            var method = assembly.GetType("SailwindCoop.ModApi.CoopModApi", true).GetMethod("TryGetNetworkTimeMs");
            var read = assembly.GetType("SailwindCoop.ModApi.ModApiRuntime", true)
                .GetMethod("TryReadPublishedNetworkTime", BindingFlags.Static | BindingFlags.NonPublic);
            bool Time(out long tick)
            {
                object[] args = { client, clock, 999L };
                bool ok = (bool)read.Invoke(null, args);
                tick = (long)args[2];
                return ok;
            }
            void Refuse(string why) => Assert(!Time(out long tick) && tick == 0L, why);
            long ServerTick() => (long)clockType.GetProperty("ServerTick").GetValue(clock);
            try
            {
                Root(null);
                object[] absent = { 999L };
                Assert(!(bool)method.Invoke(null, absent) && (long)absent[0] == 0L,
                    "the actual public method safely refuses a missing or destroyed Unity owner");
                Refuse("Solo has no network time");
                peerState.SetValue(peer, Enum.Parse(conn, "Connected"));
                peerField.SetValue(client, peer);
                Phase("Playing");
                Flag("_joinCommitted", true);
                Refuse("an admitted session without a clock sample may not emit a local zero-offset or UTC stamp");

                clockType.GetMethod("OnReply", new[] { typeof(long), typeof(long), typeof(long) })
                    .Invoke(clock, new object[] { 10L, 123500L, 20L });
                scoped.SetValue(client, true);
                foreach (string phase in new[] { "CheckingMods", "WaitingCatchUp", "WaitingLiveGrant" })
                {
                    Phase(phase);
                    Refuse("a sampled clock is not sufficient during " + phase);
                }
                Phase("Playing");
                Refuse("scoped Playing without the current live grant is not published");
                Flag("_scopedLiveReceived", true);
                Flag("_projectingScopedJoin", true);
                Refuse("provisional scene projection is not a publish boundary");
                Flag("_projectingScopedJoin", false);

                long before = ServerTick();
                Assert(Time(out long sample) && sample >= before && sample <= ServerTick(),
                    "published WorldServer returns the exact composed sampled tick");


                var runProbe = assembly.GetType("SailwindCoop.ModApi.ModApiRuntime", true)
                    .GetMethod("TryReadPublishedNetworkRunTime", BindingFlags.Static | BindingFlags.NonPublic);
                bool ReadRun(out Guid id, out long ms)
                {
                    object[] args = { client, clock, Guid.NewGuid(), -1L };
                    bool ok = (bool)runProbe.Invoke(null, args);
                    id = (Guid)args[2]; ms = (long)args[3]; return ok;
                }
                Assert(!ReadRun(out Guid id, out long ms) && id == Guid.Empty && ms == 0,
                    "an unverified run is not an age epoch");
                var runId = Guid.NewGuid();
                var scopeField = sessionType.GetField("_scopedJoin", hidden);
                object scope = scopeField.FieldType.GetConstructors(hidden).Single().Invoke(
                    new object[] { runId, 17u, 3u, 4UL, 10L, 2UL, 1u });
                sessionType.GetProperty("WorldEpoch").SetValue(client, 4UL);
                sessionType.GetProperty("SessionId").SetValue(client, 17UL);
                scopeField.SetValue(client, scope);
                before = ServerTick();
                Assert(ReadRun(out id, out ms) && id == runId && ms >= before && ms <= ServerTick(),
                    "published scoped join returns its run paired to that session's sampled network tick");
                scoped.SetValue(client, false);
                Assert(!ReadRun(out id, out ms) && id == Guid.Empty && ms == 0, "unscoped fallback has no run");
                scoped.SetValue(client, true);
                sessionType.GetProperty("SessionId").SetValue(client, 18UL);
                Assert(!ReadRun(out id, out ms) && id == Guid.Empty && ms == 0, "stale session key is refused");

                peerField.SetValue(client, null);
                Refuse("a published flag retained after losing the socket may not expose stale network time");
                peerField.SetValue(client, peer);
                Phase("Failed");
                Refuse("failed/detached WorldServer keeps no usable network timestamp");
                Phase("Playing");
                scoped.SetValue(client, false);
                Flag("_scopedLiveReceived", false);
                Assert(Time(out _), "an admitted unscoped WorldServer connection also exposes its sampled clock");
                clockType.GetMethod("Reset").Invoke(clock, null);
                Refuse("an ended clock sample cannot leak into a later session");
            }
            finally { Root(previous); }
        });
    }
}
