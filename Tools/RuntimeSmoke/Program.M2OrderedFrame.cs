using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void VerifyM2OrderedFrameWithoutClassic()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = plugin.MainModule;
        var root = module.GetType("SailwindCoop.Runtime.CoopBehaviour");
        var awake = root.Methods.Single(m => m.Name == "Awake");
        var register = awake.Body.Instructions.Single(i => i.Operand is MethodReference call && call.Name == "BuildSteps");
        Assert(register.Previous.OpCode.Code == Code.Ldc_I4_1, "production must register its real optional mod capabilities");
        var steam = root.Methods.Single(m => m.Name == "TickSteamJoin");
        Assert(steam.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == "get_BlocksDedicatedSteamJoinWhileHosting"),
            "the real Steam dispatch must use the no-transport hosting gate");
        WithRuntimeAssembly(assembly =>
        {
            const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
            const BindingFlags staticFields = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type Runtime(string name) => assembly.GetType("SailwindCoop.Runtime." + name, throwOnError: true);
            Type Sync(string name) => assembly.GetType("SailwindCoop.Sync." + name, throwOnError: true);

            var coopType = Runtime("CoopBehaviour");
            var coop = FormatterServices.GetUninitializedObject(coopType);
            var active = coopType.GetProperty("Instance");
            var previousCoop = active.GetValue(null);
            var game = Type.GetType("GameState, Assembly-CSharp", throwOnError: true);
            var playing = game.GetField("playing", staticFields);
            var loading = game.GetField("currentlyLoading", staticFields);
            var wasPlaying = playing.GetValue(null);
            var wasLoading = loading.GetValue(null);
            var transfer = Activator.CreateInstance(Sync("SaveTransferSync"), nonPublic: true);
            var mods = Activator.CreateInstance(Sync("ModSync"), nonPublic: true);
            var dedicatedType = Runtime("DedicatedClientSession");
            var dedicated = FormatterServices.GetUninitializedObject(dedicatedType);
            var state = dedicatedType.GetProperty("State");

            void Set(string name, object value) => coopType.GetProperty(name).SetValue(coop, value);
            void Flag(string name, bool value) => coopType.GetField(name, privateInstance).SetValue(coop, value);
            bool Get(string name) => (bool)(coopType.GetProperty(name, privateInstance) ??
                throw new MissingMemberException(coopType.FullName, name)).GetValue(coop);
            void Phase(string name) => state.SetValue(dedicated, Enum.Parse(state.PropertyType, name));

            try
            {
                active.SetValue(null, coop);
                Set("SaveTransfer", transfer);
                Set("Mods", mods);
                Set("Dedicated", dedicated);

                // Link the actual core delegates. An ordinary CLR cannot run
                // optional mod probes that initialize Unity-native types.
                coopType.GetMethod("BuildSteps", privateInstance).Invoke(coop, new object[] { false });
                var steps = (Array)coopType.GetField("_steps", privateInstance).GetValue(coop);
                var names = new List<string>();
                var runs = new Dictionary<string, Action>(StringComparer.Ordinal);
                foreach (object step in steps)
                {
                    var type = step.GetType();
                    string name = (string)type.GetField("Name").GetValue(step);
                    names.Add(name);
                    runs.Add(name, (Action)type.GetField("Run").GetValue(step));
                }

                bool Calls(string name, string owner, string method)
                {
                    var production = (MethodDefinition)module.LookupToken(runs[name].Method.MetadataToken);
                    return production.Body.Instructions.Any(i => i.Operand is MethodReference call &&
                        call.DeclaringType.Name == owner && call.Name == method);
                }

                // Pin gameplay ordering and behavior, not incidental positions of optional mods.
                // A step with its old display name but a no-op/wrong target must fail too.
                string[] requiredOrder = {
                    "Mods.Tick", "Pause.Tick", "HostPause.Tick", "Shipyard.Tick",
                    "Boats.Tick", "Boats.ApplyRemote", "NpcBoats.TickHost", "NpcBoats.ApplyRemote",
                    "Env.Tick", "CrestWater.TickHost", "Storms.Tick", "Sleep.Tick", "Missions.Tick",
                    "Controls.Tick", "Controls.ApplyClient", "Players.ApplyRemotes", "Anchor.Tick",
                    "Mooring.Tick", "Damage.Tick", "Items.Tick", "Items.ApplyRemote",
                    "Items.ApplyRemoteInstruments", "Teleport.Tick", "Knockdown.Tick", "Sit.Tick",
                    "PlayerSounds.Tick", "Belts.Tick", "Dice.Tick",
                };
                var requiredNames = new HashSet<string>(requiredOrder, StringComparer.Ordinal);
                Assert(names.Where(requiredNames.Contains).SequenceEqual(requiredOrder),
                    "the actual registry must settle pause/boat/world before player and item poses");
                Assert(!names.Contains("SaveTransfer.TickSend") &&
                    Calls("Mods.Tick", "ModSync", "Tick") &&
                    Calls("HostPause.Tick", "HostPauseSync", "Tick") &&
                    Calls("Boats.ApplyRemote", "BoatSync", "ApplyRemote") &&
                    Calls("Players.ApplyRemotes", "PlayerSync", "ApplyRemotes") &&
                    Calls("Items.ApplyRemote", "ItemSync", "ApplyRemote") &&
                    Calls("Belts.Tick", "PlayerBelt", "Tick") &&
                    Calls("CrestWater.TickHost", "CoopBehaviour", "WavePhasePublisher") &&
                    Calls("CrestWater.TickHost", "DedicatedClientSession", "Send") &&
                    !Calls("CrestWater.TickHost", "CoopBehaviour", "get_Net") &&
                    !Calls("CrestWater.TickHost", "CoopNet", "Broadcast") &&
                    Calls("CrestWater.TickHost", "CrestWaterSync", "TickHost"),
                    "the compiled delegates still call the real ordered subsystems");

                void RunSafeSteps(bool solo, string context)
                {
                    Assert(Get("CanTickSoloScene") == solo && Get("CanUseSoloWorldFiles") == solo &&
                        coopType.GetProperty("CanSaveDetachedClassicProfile", privateInstance) == null && !Get("BlocksDedicatedSteamJoinWhileHosting") &&
                        coopType.GetProperty("Net").GetValue(coop) == null,
                        context + ": real Solo/Steam gates and detached profile ownership with no Classic transport");
                    runs["Mods.Tick"]();
                    runs["CrestWater.TickHost"](); // no assigned local authority means no Unity sampling
                }

                playing.SetValue(null, true);
                loading.SetValue(null, false);
                Phase("Idle");
                RunSafeSteps(solo: true, "stable Solo");
                Phase("CheckingMods");
                RunSafeSteps(solo: false, "Dedicated before scene publication");
                Phase("Playing");
                RunSafeSteps(solo: false, "current Dedicated session, no local bubble assignment");
                Phase("Failed");
                Flag("_inHostWorldCopy", true);
                Flag("_loadedDedicatedWorldCopy", true); // ID may be invalidated at failure.
                RunSafeSteps(solo: false, "retained Dedicated copy after failed join");
                Flag("_loadedDedicatedWorldCopy", false);
                Flag("_inHostWorldCopy", false);
                loading.SetValue(null, true);
                RunSafeSteps(solo: false, "native unload still in progress");
                loading.SetValue(null, false);
                RunSafeSteps(solo: true, "return to stable Solo");
            }
            finally
            {
                active.SetValue(null, previousCoop);
                playing.SetValue(null, wasPlaying);
                loading.SetValue(null, wasLoading);
            }
        });
    }
}
