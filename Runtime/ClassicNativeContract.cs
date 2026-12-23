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

        // Match the native variable's role and type, not a local number chosen by the compiler.
        private static int Local(Instruction i, bool store = false)
        {
            switch (i.OpCode.Code)
            {
                case Code.Ldloc_0: return store ? -1 : 0;
                case Code.Ldloc_1: return store ? -1 : 1;
                case Code.Ldloc_2: return store ? -1 : 2;
                case Code.Ldloc_3: return store ? -1 : 3;
                case Code.Stloc_0: return store ? 0 : -1;
                case Code.Stloc_1: return store ? 1 : -1;
                case Code.Stloc_2: return store ? 2 : -1;
                case Code.Stloc_3: return store ? 3 : -1;
                case Code.Ldloc: case Code.Ldloc_S: return !store && i.Operand is VariableDefinition l ? l.Index : -1;
                case Code.Stloc: case Code.Stloc_S: return store && i.Operand is VariableDefinition s ? s.Index : -1;
                default: return -1;
            }
        }
        private static bool TypedLocal(MethodDefinition method, int index, string type)
            => index >= 0 && index < method.Body.Variables.Count && method.Body.Variables[index].VariableType.FullName == type;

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
            int capture = Unique(make, i => i.OpCode.Code == Code.Stfld && i.Operand is FieldReference f &&
                f.DeclaringType.FullName == state.FullName && f.FieldType.FullName == Rope);
            if (capture < 1 || !Is(make[capture - 1], Code.Ldarg_0) || binding < 1 || !Is(make[binding - 1], Code.Ldarg_2)) return false;
            string target = ((FieldReference)make[binding].Operand).FullName;
            var il = move.Body.Instructions;
            int d = Unique(il, i => i.Operand is MethodReference c && c.FullName == moor.FullName);
            int self = Unique(il, i => Is(i, Code.Ldfld, ((FieldReference)make[capture].Operand).FullName));
            if (d < 14 || d + 2 >= il.Count || self < 1 || self + 1 >= il.Count || !Is(il[self - 1], Code.Ldarg_0)) return false;
            int actor = Local(il[self + 1], store: true);
            return TypedLocal(move, actor, Rope) && Local(il[d - 14]) == actor &&
                Is(il[d - 13], Code.Call, "!!0 UnityEngine.Component::GetComponent<UnityEngine.Collider>()") &&
                Is(il[d], Code.Call, moor.FullName) && Is(il[d - 12], Code.Ldc_I4_1) && Is(il[d - 11], Code.Callvirt, "System.Void UnityEngine.Collider::set_enabled(System.Boolean)") &&
                Local(il[d - 10]) == actor && Is(il[d - 9], Code.Ldc_I4_0) && Is(il[d - 8], Code.Stfld, "System.Boolean " + Rope + "::throwing") &&
                Is(il[d - 7], Code.Ldarg_0) && Is(il[d - 6], Code.Ldfld, target) &&
                Is(il[d - 5], Code.Call, "System.Boolean UnityEngine.Object::op_Implicit(UnityEngine.Object)") &&
                Target(il[d - 4], il[d + 1], Code.Brfalse, Code.Brfalse_S) && Local(il[d - 3]) == actor &&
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
            int limit = Local(il[s - 5], store: true);
            return TypedLocal(step, limit, "UnityEngine.SoftJointLimit") && Is(il[s - 11], Code.Ldsfld, "Shipyard GameState::currentShipyard") &&
                Is(il[s - 10], Code.Call, "System.Boolean UnityEngine.Object::op_Implicit(UnityEngine.Object)") &&
                Target(il[s - 9], il[d + 1], Code.Brfalse, Code.Brfalse_S) && Is(il[s - 8], Code.Ldarg_0) &&
                Is(il[s - 7], Code.Ldfld, "UnityEngine.ConfigurableJoint Anchor::joint") &&
                Is(il[s - 6], Code.Callvirt, "UnityEngine.SoftJointLimit UnityEngine.ConfigurableJoint::get_linearLimit()") &&
                (Is(il[s - 4], Code.Ldloca) || Is(il[s - 4], Code.Ldloca_S)) &&
                il[s - 4].Operand is VariableDefinition loaded && loaded.Index == limit &&
                Is(il[s - 3], Code.Call, "System.Single UnityEngine.SoftJointLimit::get_limit()") &&
                Is(il[s - 2], Code.Ldc_R4) && Equals(il[s - 2].Operand, 0.01f) &&
                Target(il[s - 1], il[d + 1], Code.Ble_Un, Code.Ble_Un_S) &&
                Is(il[s], Code.Ldstr) && Equals(il[s].Operand, SailwindCoop.Sync.AnchorShipyardBranch.ResetLog) &&
                Is(il[s + 1], Code.Call, "System.Void UnityEngine.Debug::Log(System.Object)") &&
                Is(il[s + 2], Code.Ldarg_0) && Is(il[d], Code.Call, reset.FullName);
        }

        private static bool RegistersDockOrdinals(ModuleDefinition m)
        {
            var table = m.GetType("Moorings");
            var register = Method(table, "RegisterMoorings", "System.Void");
            var awake = Method(table, "Awake", "System.Void");
            if (register?.HasBody != true || awake?.HasBody != true ||
                Unique(awake.Body.Instructions, i => Is(i, Code.Call, register.FullName)) < 0) return false;
            var il = register.Body.Instructions;
            int write = Unique(il, i => Is(i, Code.Stfld, "System.Int32 GPButtonDockMooring::mooringIndex"));
            if (write < 5 || !Is(il[write-5], Code.Ldarg_0) || !Is(il[write-4], Code.Ldfld, Dock + "[] Moorings::moorings") ||
                !Is(il[write-2], Code.Ldelem_Ref)) return false;
            int index = Local(il[write-3]);
            return TypedLocal(register, index, "System.Int32") && Local(il[write-1]) == index;
        }

        // 1.0.6 restores the saved rope length after MoorTo and ties a rope saved on slot 0 to the
        // closest free dock. d is the load of the dock table.
        private static bool RestoresLength(ModuleDefinition m, IList<Instruction> il, int d)
        {
            const string length = "System.Single SaveObjectData::extraValue1";
            var rope = m.GetType(Rope);
            if (d + 17 >= il.Count || !(il[d+17].Operand is Instruction done) ||
                Method(rope, "LoadLength", "System.Void", "System.Single") == null ||
                Method(rope, "ForceMoorToClosest", "System.Void") == null) return false;
            int actor = Local(il[d-2]);
            return Target(il[d-3], il[d+15], Code.Beq, Code.Beq_S) &&
                Is(il[d+6], Code.Ldarg_1) && Is(il[d+7], Code.Ldfld, length) &&
                Is(il[d+8], Code.Ldc_R4) && Equals(il[d+8].Operand, 0f) && Target(il[d+9], done, Code.Ble_Un, Code.Ble_Un_S) &&
                Local(il[d+10]) == actor && Is(il[d+11], Code.Ldarg_1) && Is(il[d+12], Code.Ldfld, length) &&
                Is(il[d+13], Code.Callvirt, "System.Void " + Rope + "::LoadLength(System.Single)") &&
                Target(il[d+14], done, Code.Br, Code.Br_S) &&
                Local(il[d+15]) == actor && Is(il[d+16], Code.Callvirt, "System.Void " + Rope + "::ForceMoorToClosest()") &&
                Target(il[d+17], done, Code.Br, Code.Br_S);
        }

        internal static ClassicMooringSchema SaveSchema(ModuleDefinition m)
        {
            if (!RegistersDockOrdinals(m)) return ClassicMooringSchema.None;
            var load = Method(m.GetType("SaveableObject"), "Load", "System.Void", "SaveObjectData");
            var spring = m.GetType(Rope)?.Fields.SingleOrDefault(f => f.Name == "mooredToSpring");
            if (load?.HasBody != true || spring == null || !spring.IsPrivate || spring.IsStatic || spring.IsNotSerialized ||
                spring.FieldType.FullName != "UnityEngine.SpringJoint") return ClassicMooringSchema.None;
            bool serialized = spring.CustomAttributes.Any(a => a.AttributeType.FullName == "UnityEngine.SerializeField");
            var il = load.Body.Instructions;
            int d = Unique(il, i => Is(i, Code.Ldfld, Dock + "[] Moorings::moorings"));
            if (d < 6 || d + 6 >= il.Count || !Is(il[d-4], Code.Ldc_R4) || !Equals(il[d-4].Operand, 0f) ||
                !TypedLocal(load, Local(il[d-2]), Rope) || !Is(il[d-1], Code.Ldsfld, "Moorings Moorings::instance") ||
                !Is(il[d+1], Code.Ldarg_1) || !Is(il[d+2], Code.Ldfld, "System.Single SaveObjectData::extraValue") ||
                !Is(il[d+3], Code.Conv_I4) || !Is(il[d+4], Code.Ldelem_Ref) ||
                !Is(il[d+5], Code.Callvirt, "System.Void " + Rope + "::MoorTo(" + Dock + ")")) return ClassicMooringSchema.None;
            bool saved = serialized && Is(il[d-6], Code.Ldarg_1) && Is(il[d-5], Code.Ldfld, "System.Single SaveObjectData::extraValue");
            if (saved && RestoresLength(m, il, d)) return ClassicMooringSchema.SavedLength;
            if (!(il[d+6].Operand is Instruction done) || !Target(il[d+6], done, Code.Br, Code.Br_S) ||
                !Target(il[d-3], done, Code.Beq, Code.Beq_S)) return ClassicMooringSchema.None;
            if (saved) return ClassicMooringSchema.SavedField;
            if (!serialized && Is(il[d-6], Code.Ldarg_0) && Is(il[d-5], Code.Ldfld, "System.Single SaveableObject::extraValue"))
                return ClassicMooringSchema.LiveField;
            return ClassicMooringSchema.None;
        }
    }
}
