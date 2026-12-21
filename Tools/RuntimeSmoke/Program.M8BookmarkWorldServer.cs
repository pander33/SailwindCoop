using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private const string M8Runtime = "SailwindCoop.Runtime.";

    // Limit the proof to the selected saved-row action, not an inventory of
    // carrier, protocol or compatibility references anywhere in the assembly.
    private static Instruction[] M8Reachable(MethodDefinition method)
    {
        Assert(method?.HasBody == true && method.Body.Instructions.Count > 0, "missing route body");
        var seen = new HashSet<Instruction>();
        var next = new Stack<Instruction>();
        next.Push(method.Body.Instructions[0]);
        // A handler may run on a fault. Include it conservatively.
        foreach (var handler in method.Body.ExceptionHandlers)
        {
            next.Push(handler.HandlerStart);
            if (handler.FilterStart != null) next.Push(handler.FilterStart);
        }
        while (next.Count > 0)
        {
            var current = next.Pop();
            if (current == null || !seen.Add(current)) continue;
            if (current.Operand is Instruction target) next.Push(target);
            else if (current.Operand is Instruction[] targets)
                foreach (var branch in targets) next.Push(branch);
            switch (current.OpCode.FlowControl)
            {
                case FlowControl.Branch:
                case FlowControl.Return:
                case FlowControl.Throw:
                    break;
                default:
                    next.Push(current.Next);
                    break;
            }
        }
        return method.Body.Instructions.Where(seen.Contains).ToArray();
    }

    private static MethodDefinition M8Method(ModuleDefinition module, string type, string name) =>
        module.GetType(type).Methods.Single(m => m.Name == name);

    private static bool M8Call(Instruction instruction, string type, string name) =>
        (instruction.OpCode == OpCodes.Call || instruction.OpCode == OpCodes.Callvirt) &&
        instruction.Operand is MethodReference called && called.DeclaringType.FullName == type && called.Name == name;

    private static void M8RequireCall(MethodDefinition source, string type, string name) =>
        Assert(M8Reachable(source).Any(i => M8Call(i, type, name)), source.FullName + " cannot reach " + type + "::" + name);

    private static void M8RefuseRetiredStarts(params MethodDefinition[] methods)
    {
        foreach (var method in methods)
        {
            foreach (var called in M8Reachable(method).Select(i => i.Operand).OfType<MethodReference>())
            {
                string type = called.DeclaringType.FullName;
                string name = called.Name;
                bool retired = type == "SailwindCoop.Net.CoopNet" &&
                                   (name == ".ctor" || name.StartsWith("Start", StringComparison.Ordinal) ||
                                    name.StartsWith("Connect", StringComparison.Ordinal)) ||
                    type == M8Runtime + "CoopBehaviour" &&
                        (name == "StartClientSession" || name == "StartHostSession" || name == "StartSteamClientSession") ||
                    type == M8Runtime + "DedicatedClientSession" && name == "ConnectSteam" ||
                    type == "SailwindCoop.Net.SteamLink" && (name == "OpenClient" || name == "OpenHost");
                Assert(!retired, method.FullName + " reaches retired session start " + called.FullName);
            }
        }
    }

    private static void VerifyM8BookmarkUdpBoundary()
    {
        using var assembly = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        M8CheckBookmarkUdpBoundary(assembly.MainModule);
    }

    private static void M8CheckBookmarkUdpBoundary(ModuleDefinition module)
    {
        string menu = M8Runtime + "CoopMenuUI", ui = M8Runtime + "GameMenuUI";
        string root = M8Runtime + "CoopBehaviour", client = M8Runtime + "DedicatedClientSession";
        var rows = M8Method(module, ui, "CollectAvailableServers");
        var savedAction = M8Reachable(rows).Where(i => i.OpCode == OpCodes.Ldftn)
            .Select(i => ((MethodReference)i.Operand).Resolve()).Where(m => m?.HasBody == true)
            .Single(m => M8Reachable(m).Any(i => M8Call(i, menu, "JoinBookmark")));
        M8RequireCall(rows, M8Runtime + "HostBookmarks", "DedicatedWithoutLiveStatus");
        M8RequireCall(M8Method(module, menu, "DrawBookmarks"), menu, "JoinBookmark");

        var bookmark = M8Method(module, menu, "JoinBookmark");
        var address = M8Method(module, menu, "JoinUniversal");
        var entry = M8Method(module, root, "StartDedicatedClientSession");
        var start = M8Method(module, root, "StartDedicatedClientSessionCore");
        var dial = M8Method(module, client, "Connect");
        var udp = M8Method(module, client, "ConnectCore");
        M8RequireCall(bookmark, menu, "JoinUniversal");
        M8RequireCall(address, root, "StartDedicatedClientSession");
        M8RequireCall(entry, root, "StartDedicatedClientSessionCore");
        M8RequireCall(start, client, "Connect");
        M8RequireCall(dial, client, "ConnectCore");
        var dialSites = M8Reachable(udp).Where(i => M8Call(i, "LiteNetLib.NetManager", "Connect")).ToArray();
        const string serverKey = "sailwind_coop";
        Assert((string)module.GetType("SailwindCoop.WorldServer.LiteNetLibWorldTransport")
                .Fields.Single(f => f.Name == "ConnectionKey").Constant == serverKey &&
            dialSites.Length > 0 && dialSites.All(i => i.Previous?.OpCode == OpCodes.Ldstr && Equals(i.Previous.Operand, serverKey)),
            "the reachable dial sites must pass the WorldServer UDP key, not the Classic connect key");
        M8RefuseRetiredStarts(savedAction, bookmark, address, entry, start, dial, udp);
    }

    private static void VerifyM8BookmarkGuardNegativeControls()
    {
        using var assembly = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var module = assembly.MainModule;
        var click = M8Method(module, M8Runtime + "CoopMenuUI", "JoinBookmark");
        var stale = M8Method(module, M8Runtime + "CoopBehaviour", "StartSteamClientSession");
        var editor = click.Body.GetILProcessor();
        var originalEntry = click.Body.Instructions[0];
        var skipDebt = Instruction.Create(OpCodes.Br, originalEntry);
        var dead = Instruction.Create(OpCodes.Ldnull);
        foreach (var instruction in new[]
        {
            skipDebt, dead, Instruction.Create(OpCodes.Ldc_I8, 0L), Instruction.Create(OpCodes.Call, stale),
        })
            editor.InsertBefore(originalEntry, instruction);

        // These are in-memory metadata-only negative controls, never loaded.
        // An unreachable legacy method reference is not a reachable route.
        M8CheckBookmarkUdpBoundary(module);
        skipDebt.Operand = dead;
        string Fail(string expected)
        {
            try { M8CheckBookmarkUdpBoundary(module); }
            catch (Exception e) when (e.Message.Contains(expected)) { return e.Message; }
            throw new Exception("M8 accepted or misclassified a deliberately changed route: " + expected);
        }
        Assert(Fail("reaches retired session start").Contains("StartSteamClientSession"),
            "making the same Classic target reachable must be refused");
        skipDebt.Operand = originalEntry;

        var udp = M8Method(module, M8Runtime + "DedicatedClientSession", "ConnectCore");
        var key = M8Reachable(udp).First(i => M8Call(i, "LiteNetLib.NetManager", "Connect")).Previous;
        key.Operand = "fixture-wrong-connection-lane";
        Fail("WorldServer UDP key");
    }

    // Before allowing the fixture to execute, close the parser call graph over
    // pure BCL parsing and these exact managed address types.
    private static void M8CheckBookmarkParsing(ModuleDefinition module)
    {
        var pureTypes = new HashSet<string>
        {
            M8Runtime + "JoinPreferences", M8Runtime + "JoinTarget", "SailwindCoop.Net.SteamJoinLink", "SailwindCoop.Net.JoinLinkTarget",
        };
        var scalarTypes = new HashSet<string>
        {
            "System.String", "System.Char", "System.Int32", "System.UInt64", "System.Object",
            "System.Globalization.CultureInfo", "System.Net.IPAddress", "System.Uri",
        };
        var parsed = new HashSet<MethodDefinition>();
        void Visit(MethodDefinition method)
        {
            if (!parsed.Add(method)) return;
            Assert(!method.DeclaringType.Methods.Any(m => m.IsConstructor && m.IsStatic),
                "the executed parser must not initialize a runtime service");
            foreach (var instruction in M8Reachable(method))
            {
                Assert(instruction.OpCode != OpCodes.Calli && instruction.OpCode != OpCodes.Jmp &&
                    instruction.OpCode != OpCodes.Ldsfld && instruction.OpCode != OpCodes.Stsfld,
                    "an address parser must not invoke a hidden callback or access ambient data");
                if (!(instruction.Operand is MethodReference call)) continue;
                string type = call.DeclaringType.FullName;
                if (pureTypes.Contains(type)) Visit(call.Resolve());
                else Assert(scalarTypes.Contains(type) || type == "System.Runtime.CompilerServices.RuntimeHelpers" &&
                    call.Name == "InitializeArray", "unreviewed address-parser dependency " + call.FullName);
            }
        }

        string parser = M8Runtime + "JoinPreferences";
        foreach (string method in new[] { "TryParseUniversal", "StripQuotesAndLineBreaks", "FormatEndpoint" })
            Visit(M8Method(module, parser, method));
    }

    private static void VerifyM8BookmarkClicksWithoutTransport()
    {
        string artifact = ItemReliabilityTests.PluginPath();
        string repo = FindRepoRoot();
        string gameRefs = ResolveGameRootDir(repo);
        using var resolver = new DefaultAssemblyResolver();
        foreach (string referenceDirectory in new[] { Path.GetDirectoryName(artifact), Path.Combine(repo, "libs"),
            Path.Combine(gameRefs, "Sailwind_Data", "Managed"), Path.Combine(gameRefs, "BepInEx", "core") })
            resolver.AddSearchDirectory(referenceDirectory);
        using var assembly = AssemblyDefinition.ReadAssembly(artifact, new ReaderParameters { AssemblyResolver = resolver });
        var module = assembly.MainModule;
        M8CheckBookmarkUdpBoundary(module);
        M8CheckBookmarkParsing(module);
        string menu = M8Runtime + "CoopMenuUI", preferences = M8Runtime + "JoinPreferences";
        var click = M8Method(module, menu, "JoinBookmark");
        var address = M8Method(module, menu, "JoinUniversal");
        Assert(!click.DeclaringType.Methods.Any(m => m.IsConstructor && m.IsStatic) &&
            !module.Types.Single(t => t.Name == "<Module>").Methods.Any(m => m.IsConstructor && m.IsStatic),
            "the managed menu fixture cannot trigger Unity or Steam initialization");
        void Wire(Instruction instruction, string callback)
        {
            instruction.OpCode = OpCodes.Call;
            instruction.Operand = module.ImportReference(typeof(M8BookmarkRouteProbe).GetMethod(callback));
        }

        // Instrument the artifact only in memory. The actual row guard, join
        // parser, and menu control flow remain untouched in the executed slice.
        void RefuseDynamicEntry(Instruction instruction) =>
            Assert(instruction.OpCode != OpCodes.Calli && instruction.OpCode != OpCodes.Jmp &&
                instruction.OpCode != OpCodes.Ldsfld && instruction.OpCode != OpCodes.Stsfld,
                "the executed menu slice cannot dispatch indirectly or access ambient data without a reviewed boundary");

        foreach (var instruction in M8Reachable(click))
        {
            RefuseDynamicEntry(instruction);
            if (instruction.Operand is MethodReference call)
                Assert(M8Call(instruction, preferences, "FormatEndpoint") || M8Call(instruction, menu, "JoinUniversal"),
                    "unreviewed saved-row dependency " + call.FullName);
        }

        int dispatch = 0, profile = 0, slot = 0;
        MethodDefinition refuse = null;
        foreach (var instruction in M8Reachable(address))
        {
            RefuseDynamicEntry(instruction);
            if (!(instruction.Operand is MethodReference call)) continue;
            if (M8Call(instruction, M8Runtime + "CoopBehaviour", "StartDedicatedClientSession"))
            {
                Wire(instruction, nameof(M8BookmarkRouteProbe.DialWorldServer));
                dispatch++;
            }
            else if (M8Call(instruction, menu, "ApplyPlayerName"))
            {
                Wire(instruction, nameof(M8BookmarkRouteProbe.StagePlayerName));
                profile++;
            }
            else if (M8Call(instruction, M8Runtime + "LocalInstanceSlot", "get_CurrentSlot"))
            {
                Wire(instruction, nameof(M8BookmarkRouteProbe.ReadNonPrimarySlot));
                slot++;
            }
            else if (M8Call(instruction, "SailwindCoop.Plugin", "get_Cfg"))
            {
                // Unexpected configuration access must fail, not reach BepInEx.
                if (refuse == null)
                {
                    refuse = new MethodDefinition("M8SmokeNoConfiguration", Mono.Cecil.MethodAttributes.Private |
                        Mono.Cecil.MethodAttributes.Static, call.ReturnType);
                    click.DeclaringType.Methods.Add(refuse);
                    var body = refuse.Body.GetILProcessor();
                    body.Emit(OpCodes.Ldstr, "A non-primary managed bookmark click tried to edit configuration.");
                    body.Emit(OpCodes.Newobj, module.ImportReference(typeof(InvalidOperationException).GetConstructor(new[] { typeof(string) })));
                    body.Emit(OpCodes.Throw);
                }
                instruction.OpCode = OpCodes.Call;
                instruction.Operand = refuse;
            }
            else
            {
                string type = call.DeclaringType.GetElementType().FullName;
                Assert(type == preferences &&
                    (call.Name == "StripQuotesAndLineBreaks" || call.Name == "TryParseUniversal" || call.Name == "FormatEndpoint") ||
                    type == "System.Int32" && call.Name == "TryParse" ||
                    type == "System.String" && call.Name == "Concat" ||
                    type == "BepInEx.Configuration.ConfigEntry`1" && call.Name == "set_Value",
                    "unreviewed Join by address dependency " + call.FullName);
            }
        }
        Assert(dispatch == 1 && profile == 1 && slot == 1,
            "fixture must intercept exactly one intended join, one name operation and one slot query");

        using var bytes = new MemoryStream();
        assembly.Write(bytes);
        WithRuntimeAssembly(_ =>
        {
            var fixture = Assembly.Load(bytes.ToArray());
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            var menuType = fixture.GetType(menu, true);
            var menuObject = FormatterServices.GetUninitializedObject(menuType);
            menuType.GetField("_playerName", hidden).SetValue(menuObject, "Fixture navigator");
            menuType.GetField("_port", hidden).SetValue(menuObject, "7777");
            var bookmarkType = fixture.GetType(M8Runtime + "SavedHostEntry", true);
            var action = menuType.GetMethod("JoinBookmark", hidden);
            object Bookmark(string transport, bool dedicated, string endpoint, int port)
            {
                object row = FormatterServices.GetUninitializedObject(bookmarkType);
                var route = bookmarkType.GetField("Transport");
                route.SetValue(row, Enum.Parse(route.FieldType, transport));
                bookmarkType.GetField("IsDedicated").SetValue(row, dedicated);
                bookmarkType.GetField("Address").SetValue(row, endpoint);
                bookmarkType.GetField("Port").SetValue(row, port);
                return row;
            }

            try
            {
                foreach (var bad in new[]
                {
                    null, Bookmark("Lan", false, "127.0.0.1", 7777), Bookmark("Steam", false, "76561198000000000", 7777),
                    Bookmark("Steam", true, "vps.example.test", 7777), Bookmark("Lan", true, "", 7777),
                    Bookmark("Lan", true, "not a host", 7777), Bookmark("Lan", true, "vps.example.test", 0),
                })
                {
                    M8BookmarkRouteProbe.Reset();
                    action.Invoke(menuObject, new[] { bad });
                    Assert(M8BookmarkRouteProbe.Dials == 0 && M8BookmarkRouteProbe.Names == 0,
                        "an old, missing or unusable bookmark must not reach connection or profile work");
                }

                foreach (string host in new[] { "vps.example.test", "2001:db8::24" })
                {
                    M8BookmarkRouteProbe.Reset();
                    action.Invoke(menuObject, new[] { Bookmark("Lan", true, host, 29711) });
                    Assert(M8BookmarkRouteProbe.Dials == 1 && M8BookmarkRouteProbe.LastHost == host &&
                        M8BookmarkRouteProbe.LastPort == 29711 && M8BookmarkRouteProbe.LastPasscode == "" &&
                        M8BookmarkRouteProbe.Names == 1 && M8BookmarkRouteProbe.LastName == "Fixture navigator",
                        "the actual bookmark action must hand the exact address and custom port to WorldServer once");
                }
            }
            finally { M8BookmarkRouteProbe.Reset(); }
        });
    }
}

// Public only to let the in-memory smoke assembly bind these managed call sites.
// No production assembly is modified on disk or shipped with these callbacks.
public static class M8BookmarkRouteProbe
{
    internal static int Dials, Names, LastPort;
    internal static string LastHost, LastPasscode, LastName;
    public static void DialWorldServer(object ignored, string host, int port, string passcode)
    {
        Dials++;
        LastHost = host;
        LastPort = port;
        LastPasscode = passcode;
    }
    public static void StagePlayerName(object ignored, string name, bool forcePersist) { Names++; LastName = name; }
    public static int ReadNonPrimarySlot() => 3;
    internal static void Reset() { Dials = Names = LastPort = 0; LastHost = LastPasscode = LastName = null; }
}
