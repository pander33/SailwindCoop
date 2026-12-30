using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace SailwindCoop.Sync
{
    internal static class AnchorShipyardBranch
    {
        internal const string ResetLog = "Anchor: shipyard resetting anchor";

        internal static List<CodeInstruction> AddGate(IEnumerable<CodeInstruction> source, FieldInfo yard,
            MethodInfo log, MethodInfo reset, MethodInfo allow)
        {
            var body = new List<CodeInstruction>(source);
            int start = -1;
            int resetCalls = 0;
            for (int i = 0; i < body.Count; i++)
            {
                if (Equals(body[i].operand, reset)) resetCalls++;
                if (body[i].opcode != OpCodes.Ldstr || !Equals(body[i].operand, ResetLog)) continue;
                if (start >= 0) throw Unverified();
                start = i;
            }

            // Virtual Crew 0.4.3's existing flotilla transpiler filters the shipyard through
            // HeldBy(Shipyard, Anchor) before Unity's truth test. Keep that pair intact: the
            // co-op reset gate must work in either Harmony ordering, not replace the filter.
            int yardOffset = 11;
            if (start >= 13 && yard != null && reset != null &&
                body[start - 13].opcode == OpCodes.Ldsfld && Equals(body[start - 13].operand, yard) &&
                body[start - 12].opcode == OpCodes.Ldarg_0 &&
                IsVirtualCrewYardFilter(body[start - 11], yard, reset) &&
                body[start - 12].labels.Count == 0 && body[start - 12].blocks.Count == 0 &&
                body[start - 11].labels.Count == 0 && body[start - 11].blocks.Count == 0)
                yardOffset = 13;

            // Both the currentShipyard and rope-limit tests skip the adjacent log and reset.
            // Harmony may assign different labels to branches with the same destination;
            // require both labels on the exact continuation, not equal label tokens.
            if (yard == null || log == null || reset == null || allow == null ||
                start < 11 || start + 4 >= body.Count || resetCalls != 1 ||
                body[start - yardOffset].opcode != OpCodes.Ldsfld || !Equals(body[start - yardOffset].operand, yard) ||
                !IsBranch(body[start - 9], OpCodes.Brfalse, OpCodes.Brfalse_S) ||
                body[start - 2].opcode != OpCodes.Ldc_R4 || !Equals(body[start - 2].operand, 0.01f) ||
                !IsBranch(body[start - 1], OpCodes.Ble_Un, OpCodes.Ble_Un_S) ||
                !(body[start - 1].operand is Label continuation) ||
                !(body[start - 9].operand is Label noYardContinuation) ||
                !body[start + 4].labels.Contains(noYardContinuation) ||
                !body[start + 4].labels.Contains(continuation) ||
                body[start + 1].opcode != OpCodes.Call || !Equals(body[start + 1].operand, log) ||
                body[start + 2].opcode != OpCodes.Ldarg_0 ||
                body[start + 3].opcode != OpCodes.Call || !Equals(body[start + 3].operand, reset))
                throw Unverified();

            for (int i = start; i < start + 4; i++)
                if (body[i].labels.Count != 0 || body[i].blocks.Count != 0)
                    throw Unverified();

            body.InsertRange(start, new[]
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Call, allow),
                new CodeInstruction(OpCodes.Brfalse, continuation)
            });
            return body;
        }

        private static bool IsVirtualCrewYardFilter(CodeInstruction instruction, FieldInfo yard, MethodInfo reset)
        {
            if (instruction.opcode != OpCodes.Call || !(instruction.operand is MethodInfo method) ||
                !method.IsStatic || method.IsGenericMethod || method.ReturnType != yard.FieldType ||
                method.Name != "HeldBy" || method.DeclaringType?.FullName != "SailwindVirtualCrew.LetShipsUnderOrdersLieAtAnchor" ||
                method.DeclaringType.Assembly.GetName().Name != "SailwindVirtualCrew") return false;
            var args = method.GetParameters();
            return args.Length == 2 && args[0].ParameterType == yard.FieldType &&
                args[1].ParameterType == reset.DeclaringType;
        }

        private static bool IsBranch(CodeInstruction instruction, OpCode longForm, OpCode shortForm)
            => instruction.opcode == longForm || instruction.opcode == shortForm;

        private static InvalidOperationException Unverified()
            => new InvalidOperationException("Unverified Anchor.ExtraFixedUpdate shipyard log/reset branch; keeping only the private reset guard.");
    }
}
