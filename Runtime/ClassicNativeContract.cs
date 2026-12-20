using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    // Read only the original game metadata and the few native branches on which the hooks depend.
    // No instruction offsets, generated iterator numbers, package versions or disk hashes select behaviour.
    internal static class ClassicNativeContract
    {
        private const string Rope = "PickupableBoatMooringRope", Dock = "GPButtonDockMooring", V3 = "UnityEngine.Vector3";
        private static MethodDefinition Method(TypeDefinition type, string name, string returns, params string[] args)
            => type?.Methods.SingleOrDefault(m => m.Name == name && !m.IsStatic && !m.HasGenericParameters &&
               m.ReturnType.FullName == returns && m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(args));
        private static bool Field(TypeDefinition type, string name, string kind)
            => type?.Fields.Any(f => !f.IsStatic && f.Name == name && f.FieldType.FullName == kind) == true;
        private static bool Is(Instruction i, Code code, string member = null)
            => i.OpCode.Code == code && (member == null || i.Operand is MemberReference r && r.FullName == member);
        private static bool Target(Instruction i, Instruction dest, Code wide, Code tiny)
            => (i.OpCode.Code == wide || i.OpCode.Code == tiny) && i.Operand == dest;
        private static int Unique(IList<Instruction> il, Func<Instruction, bool> predicate)
        {
            int found = -1;
            for (int i = 0; i < il.Count; i++)
                if (predicate(il[i])) { if (found >= 0) return -1; found = i; }
            return found;
        }

        internal static bool RopeThrow(ModuleDefinition m)
        {
            var rope = m.GetType(Rope);
            var factory = Method(rope, "ThrowRopeSequence", "System.Collections.IEnumerator", V3, Dock);
            var moor = Method(rope, "MoorTo", "System.Void", Dock);
            var start = Method(rope, "ThrowRopeTo", "System.Void", Dock);
            if (factory?.HasBody != true || moor?.HasBody != true || start?.HasBody != true ||
                !Field(rope, "justUnmoored", "System.Boolean") || !Field(rope, "throwing", "System.Boolean") ||
                !Field(rope, "lengthAdjuster", "MooringRopeLengthAdjuster") || !Field(rope, "mooredToSpring", "UnityEngine.SpringJoint") ||
                !Field(rope, "initialPos", V3) || !Field(rope, "initialRot", "UnityEngine.Quaternion") || !Field(rope, "initialParent", "UnityEngine.Transform") ||
                !Field(m.GetType("MooringRopeLengthAdjuster"), "pickedUpFromMooring", "System.Boolean") ||
                Method(rope, "ThrowRopeSequenceLocal", "System.Collections.IEnumerator", V3) == null ||
                Method(rope, "OnDrop", "System.Void") == null || Method(rope, "Unmoor", "System.Void") == null ||
                Method(rope, "ChangeRopeLength", "System.Boolean", "System.Single") == null ||
                Method(rope, "OnTriggerEnter", "System.Void", "UnityEngine.Collider") == null ||
                Unique(start.Body.Instructions, i => Is(i, Code.Call, factory.FullName)) < 0) return false;
            var make = factory.Body.Instructions;
            int ctor = Unique(make, i => i.OpCode.Code == Code.Newobj);
            if (ctor < 0 || !(make[ctor].Operand is MethodReference created)) return false;
            var state = rope.NestedTypes.SingleOrDefault(t => t.FullName == created.DeclaringType.FullName);
            var move = Method(state, "MoveNext", "System.Boolean");
            if (move?.HasBody != true) return false;
            int binding = Unique(make, i => i.OpCode.Code == Code.Stfld && i.Operand is FieldReference f &&
                f.DeclaringType.FullName == state.FullName && f.FieldType.FullName == Dock);
            if (binding < 1 || !Is(make[binding - 1], Code.Ldarg_2)) return false;
            string target = ((FieldReference)make[binding].Operand).FullName;
            var il = move.Body.Instructions;
            int d = Unique(il, i => i.Operand is MethodReference c && c.FullName == moor.FullName);
            return d >= 14 && d + 2 < il.Count && Is(il[d], Code.Call, moor.FullName) &&
                Is(il[d - 12], Code.Ldc_I4_1) && Is(il[d - 11], Code.Callvirt, "System.Void UnityEngine.Collider::set_enabled(System.Boolean)") &&
                Is(il[d - 10], Code.Ldloc_1) && Is(il[d - 9], Code.Ldc_I4_0) && Is(il[d - 8], Code.Stfld, "System.Boolean " + Rope + "::throwing") &&
                Is(il[d - 7], Code.Ldarg_0) && Is(il[d - 6], Code.Ldfld, target) &&
                Is(il[d - 5], Code.Call, "System.Boolean UnityEngine.Object::op_Implicit(UnityEngine.Object)") &&
                Target(il[d - 4], il[d + 1], Code.Brfalse, Code.Brfalse_S) && Is(il[d - 3], Code.Ldloc_1) &&
                Is(il[d - 2], Code.Ldarg_0) && Is(il[d - 1], Code.Ldfld, target) &&
                Is(il[d + 1], Code.Ldc_I4_0) && Is(il[d + 2], Code.Ret);
        }

        internal static bool Shipyard(ModuleDefinition m)
        {
            var anchor = m.GetType("Anchor");
            var reset = Method(anchor, "ResetAnchor", "System.Void");
            var step = Method(anchor, "ExtraFixedUpdate", "System.Void");
            if (reset?.IsPrivate != true || step?.HasBody != true) return false;
            var il = step.Body.Instructions;
            int d = Unique(il, i => i.Operand is MethodReference c && c.FullName == reset.FullName);
            if (d < 14 || d + 1 >= il.Count) return false;
            int s = d - 3;
            return Is(il[s - 11], Code.Ldsfld, "Shipyard GameState::currentShipyard") &&
                Is(il[s - 10], Code.Call, "System.Boolean UnityEngine.Object::op_Implicit(UnityEngine.Object)") &&
                Target(il[s - 9], il[d + 1], Code.Brfalse, Code.Brfalse_S) && Is(il[s - 8], Code.Ldarg_0) &&
                Is(il[s - 7], Code.Ldfld, "UnityEngine.ConfigurableJoint Anchor::joint") &&
                Is(il[s - 6], Code.Callvirt, "UnityEngine.SoftJointLimit UnityEngine.ConfigurableJoint::get_linearLimit()") &&
                Is(il[s - 5], Code.Stloc_0) && Is(il[s - 4], Code.Ldloca_S) &&
                Is(il[s - 3], Code.Call, "System.Single UnityEngine.SoftJointLimit::get_limit()") &&
                Is(il[s - 2], Code.Ldc_R4) && Equals(il[s - 2].Operand, 0.01f) &&
                Target(il[s - 1], il[d + 1], Code.Ble_Un, Code.Ble_Un_S) &&
                Is(il[s], Code.Ldstr) && Equals(il[s].Operand, SailwindCoop.Sync.AnchorShipyardBranch.ResetLog) &&
                Is(il[s + 1], Code.Call, "System.Void UnityEngine.Debug::Log(System.Object)") &&
                Is(il[s + 2], Code.Ldarg_0) && Is(il[d], Code.Call, reset.FullName);
        }

        internal static ClassicMooringSchema SaveSchema(ModuleDefinition m)
        {
            var load = Method(m.GetType("SaveableObject"), "Load", "System.Void", "SaveObjectData");
            var spring = m.GetType(Rope)?.Fields.SingleOrDefault(f => f.Name == "mooredToSpring");
            if (load?.HasBody != true || spring == null || !spring.IsPrivate || spring.IsStatic || spring.IsNotSerialized ||
                spring.FieldType.FullName != "UnityEngine.SpringJoint") return ClassicMooringSchema.None;
            bool serialized = spring.CustomAttributes.Any(a => a.AttributeType.FullName == "UnityEngine.SerializeField");
            var il = load.Body.Instructions;
            int d = Unique(il, i => Is(i, Code.Ldfld, Dock + "[] Moorings::moorings"));
            if (d < 6 || d + 6 >= il.Count || !Is(il[d-4], Code.Ldc_R4) || !Equals(il[d-4].Operand, 0f) ||
                !(il[d+6].Operand is Instruction done) || !Target(il[d+6], done, Code.Br, Code.Br_S) ||
                !Target(il[d-3], done, Code.Beq, Code.Beq_S) || !Is(il[d-2], Code.Ldloc_1) || !Is(il[d-1], Code.Ldsfld, "Moorings Moorings::instance") ||
                !Is(il[d+1], Code.Ldarg_1) || !Is(il[d+2], Code.Ldfld, "System.Single SaveObjectData::extraValue") ||
                !Is(il[d+3], Code.Conv_I4) || !Is(il[d+4], Code.Ldelem_Ref) ||
                !Is(il[d+5], Code.Callvirt, "System.Void " + Rope + "::MoorTo(" + Dock + ")")) return ClassicMooringSchema.None;
            if (serialized && Is(il[d-6], Code.Ldarg_1) && Is(il[d-5], Code.Ldfld, "System.Single SaveObjectData::extraValue"))
                return ClassicMooringSchema.SavedField;
            if (!serialized && Is(il[d-6], Code.Ldarg_0) && Is(il[d-5], Code.Ldfld, "System.Single SaveableObject::extraValue"))
                return ClassicMooringSchema.LiveField;
            return ClassicMooringSchema.None;
        }
    }
}
