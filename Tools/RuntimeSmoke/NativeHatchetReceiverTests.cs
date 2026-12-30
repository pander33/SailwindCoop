using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using SailwindCoop.Net;
using SailwindCoop.Sync;

internal static class NativeHatchetReceiverTests
{
    internal static void Run(Action<string, Action> test)
    {
        test("native hatchet receiver stages every log before publishing or consuming", () => RunBatch("creation"));
        test("native hatchet receiver discards earlier products if a later creation throws", () => RunBatch("creation throw"));
        test("native hatchet receiver rolls back every staged log after native registration fails", () => RunBatch("registration"));
        test("native hatchet receiver rolls back state/placement faults without touching the source", () => RunBatch("placement"));
        test("native hatchet receiver rolls back if the last hook removes an earlier registration", () => RunBatch("late invalidation"));
        test("native hatchet receiver leaves the source intact if consumption is refused", () => RunBatch("consumption"));
        test("native hatchet receiver rolls back if retirement throws before source removal", () => RunBatch("consumption throw"));
        test("native hatchet receiver commits the exact complete set and replays the technical receipt", () => RunBatch("success"));
        test("native hatchet receiver runs before generic partial results and uses the installed wood recipe", VerifyEntry);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class Wood { internal int Id, Kind; }

    private static void RunBatch(string fault)
    {
        var local = new List<Wood>();
        var saved = new List<Wood>();
        int[] kinds = { 282, 283, 282 };
        bool sourcePresent = true;
        int consumes = 0, allocations = 0;
        var ledger = new OperationLedger<int[]>();
        int[] Replay(uint request, string problem)
        {
            if (!ledger.TryBegin(7, request, null, out var previous)) return previous;
            Func<int, Wood> create = i => {
                if (problem == "creation" && i == 1) return null;
                if (problem == "creation throw" && i == 1) throw new InvalidOperationException("clone could not be initialized");
                var w = new Wood { Id = ++allocations, Kind = kinds[i] };
                local.Add(w); return w;
            };
            Func<int, Wood, string> prepare = (i,w) => {
                if (problem == "placement" && i == 1) throw new InvalidOperationException("placement unavailable");
                saved.Add(w); // Hooks may fail after making native save membership visible.
                if (problem == "registration" && i == 1) throw new InvalidOperationException("registration interrupted");
                if (problem == "late invalidation" && i == kinds.Length - 1) saved.RemoveAt(0);
                return w.Id.ToString();
            };
            Func<bool> consume = () => {
                consumes++;
                Check(local.Count == kinds.Length && saved.Count == kinds.Length, "source consumed before all products existed");
                if (problem == "consumption") return false;
                if (problem == "consumption throw") throw new InvalidOperationException("native destruction refused before effect");
                sourcePresent = false; return true;
            };
            Action<Wood> discard = w => { local.Remove(w); saved.Remove(w); };
            var rows = NativeChopReplay.TryCommit<Wood, string>(kinds.Length, create, prepare,
                (wood, state) => saved.Contains(wood) && state == wood.Id.ToString(), consume, discard, _ => { });
            var receipt = rows?.Select(int.Parse).ToArray() ?? Array.Empty<int>();
            ledger.Replace(7, request, receipt);
            return receipt;
        }

        int[] first = Replay(31, fault); int attempts = allocations, retireAttempts = consumes;
        Check(ReferenceEquals(Replay(31, "success"), first) && allocations == attempts && consumes == retireAttempts,
            "a duplicate receipt re-ran the conversion");
        if (fault != "success")
        {
            Check(sourcePresent && first.Length == 0 && saved.Count == 0 && local.Count == 0,
                "refusal leaked provisional wood or consumed the owned source");
            Check(retireAttempts == (fault.StartsWith("consumption", StringComparison.Ordinal) ? 1 : 0), "source was touched before preparing the final row");
            first = Replay(32, "success");
        }
        Check(!sourcePresent && first.SequenceEqual(saved.Select(w => w.Id)) && first.Distinct().Count() == 3 &&
            local.Select(w => w.Kind).SequenceEqual(kinds), "success did not return precisely the native output order and IDs");
    }

    private static void VerifyEntry()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var sync = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
        var calls = sync.Methods.Single(m => m.Name == "ApplyOperation").Body.Instructions
            .Select(i => (i.Operand as MethodReference)?.Name).ToList();
        int commit = calls.IndexOf("CommitNativeChop");
        Check(commit >= 0 && commit < calls.IndexOf("CreateOperationItem"),
            "receiver still delegates native wood to the generic partial-effect loop");
        var settle = sync.Methods.Single(m => m.Name == "CommitNativeChop").Body.Instructions.ToList();
        int binding = settle.FindIndex(i => (i.Operand as MethodReference)?.Name == "get_NativeChopRemovalBound");
        Check(binding >= 0 && binding < settle.FindIndex(i => (i.Operand as MethodReference)?.Name == "TryCommit") &&
            settle[binding+1].OpCode.FlowControl == Mono.Cecil.Cil.FlowControl.Cond_Branch,
            "an uninstalled source removal interception could prepare or consume");
        using var game = AssemblyDefinition.ReadAssembly(System.IO.Path.Combine(
            ((AssemblyMetadataAttribute)Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(AssemblyMetadataAttribute), false)
                .First(v => ((AssemblyMetadataAttribute)v).Key == "GameDir")).Value, "Sailwind_Data", "Managed", "Assembly-CSharp.dll"));
        var chop = game.MainModule.GetType("ShipItemAxe").Methods.Single(m => m.Name == "ChopItem").Body.Instructions;
        int from = chop.ToList().FindIndex(i => Equals(i.Operand, 282));
        Check(from >= 0 && Equals(chop[from+1].Operand, 284) && (chop[from+2].Operand as MethodReference)?.Name == "Range" &&
            chop.Any(i => (i.Operand as FieldReference)?.Name == "firewoodAmount"), "installed stock recipe no longer matches receiver");
    }
}
