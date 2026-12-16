using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void VerifyNativeEmbeddedDiceSaveGuard()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var save = plugin.MainModule.Types.Single(type => type.FullName == "SailwindCoop.Sync.SavePatches");
            MethodDefinition Find(string name) => save.Methods.Single(method => method.Name == name);
            bool Calls(Instruction instruction, string name) =>
                (instruction.OpCode == OpCodes.Call || instruction.OpCode == OpCodes.Callvirt) &&
                instruction.Operand is MethodReference method && method.Name == name;

            var prefix = Find("PreSaveGame").Body.Instructions.ToList();
            int ownHost = prefix.FindIndex(i => Calls(i, "get_IsInOwnHostedBubbleWorld"));
            int prepare = prefix.FindIndex(i => Calls(i, "PrepareEmbeddedBubbleWorldForVanillaSave"));
            int guest = prefix.FindIndex(i => Calls(i, "GuestConnected"));
            Assert(ownHost >= 0 && ownHost < prepare && prepare < guest,
                "The finance guard applies to the actual hosted native prefix and not the guest path");

            var embedded = Find("PrepareEmbeddedBubbleWorldForVanillaSave");
            var il = embedded.Body.Instructions.ToList();
            int firstCheck = il.FindIndex(i => Calls(i, "ReadDiceSaveRevision"));
            int checkpoint = il.FindIndex(i => Calls(i, "FlushNetworkAndWriteCheckpoint"));
            int afterFlush = il.FindLastIndex(i => Calls(i, "ReadDiceSaveRevision"));
            int export = il.FindIndex(i => Calls(i, "SyncWorldToSave"));
            Assert(firstCheck >= 0 && firstCheck < checkpoint && checkpoint < afterFlush && afterFlush < export &&
                il.Skip(afterFlush + 1).Take(export - afterFlush - 1).Any(i => Calls(i, "Notice")) &&
                il.Skip(afterFlush + 1).Take(export - afterFlush - 1).Any(i => Calls(i, "CanWriteNativeDiceSnapshot")),
                "Hosted checkpoint flush precedes policy recheck and no unsafe fallback bypasses it");

            var handler = embedded.Body.ExceptionHandlers.Single(h => h.HandlerType == ExceptionHandlerType.Catch);
            int handlerStart = il.IndexOf(handler.HandlerStart), handlerEnd = il.IndexOf(handler.HandlerEnd);
            Assert(il.IndexOf(handler.TryStart) < export && export < il.IndexOf(handler.TryEnd) &&
                il.Skip(handlerStart).Take(handlerEnd - handlerStart).Any(i => Calls(i, "Notice")) &&
                !il.Skip(handlerStart).Any(i => i.OpCode == OpCodes.Ldc_I4_1),
                "Embedded fallback exceptions must be handled locally and cannot resume vanilla SaveGame");

            var write = Find("WriteWorld").Body.Instructions.ToList();
            int writeCheck = write.FindIndex(i => Calls(i, "IsNativeDiceRevisionCurrent"));
            int cancel = write.FindIndex(i => i.OpCode == OpCodes.Throw);
            int target = write.FindIndex(i => Calls(i, "ResolveSlotSavePath"));
            Assert(writeCheck >= 0 && writeCheck < cancel && cancel < target &&
                write.Take(cancel).Any(i => i.OpCode == OpCodes.Newobj &&
                    i.Operand is MethodReference ctor && ctor.DeclaringType.Name == "EmbeddedHostedOnlySaveException"),
                "Native save coroutine rechecks escrow before opening or rotating the vanilla slot");
            var boundary = Find("IsNativeDiceRevisionCurrent").Body.Instructions.ToList();
            int latest = boundary.FindIndex(i => Calls(i, "ReadDiceSaveRevision"));
            int compare = boundary.FindIndex(i => Calls(i, "CanWriteNativeDiceSnapshot"));
            Assert(latest >= 0 && compare > latest &&
                Find("BindSaveIterator").Body.Instructions.Any(i => Calls(i, "Add")) &&
                Find("BeginSaveStep").Body.Instructions.Any(i => Calls(i, "TryGetValue")),
                "Writer compares actual authoritative revision against a permit bound to this save iterator");
            var finalizer = Find("FinishSave").Body.Instructions;
            Assert(finalizer.Any(i => i.OpCode == OpCodes.Isinst && i.Operand is TypeReference type &&
                type.Name == "EmbeddedHostedOnlySaveException") && finalizer.Any(i => Calls(i, "SetValue")) &&
                finalizer.Any(i => Calls(i, "Notice")),
                "Intentional late refusal must reset the busy flag and report hosted-only save");
        }
    }
}
