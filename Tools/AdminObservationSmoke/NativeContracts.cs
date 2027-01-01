using System;
using System.IO;
using System.Linq;
using Mono.Cecil;

internal static partial class Program
{
    private static void TestNativeSignatures(string managed)
    {
        using(var core=AssemblyDefinition.ReadAssembly(Path.Combine(managed,"Assembly-CSharp.dll")))
        using(var oculus=AssemblyDefinition.ReadAssembly(Path.Combine(managed,"Oculus.VR.dll")))
        {
            var input=oculus.MainModule.Types.Single(t=>t.Name=="GameInput");
            foreach(string method in new[]{"GetKey","GetKeyDown","GetKeyUp"})
                Assert(input.Methods.Any(m=>m.Name==method&&m.IsStatic&&m.Parameters.Count==1&&m.Parameters[0].ParameterType.Name=="InputName"&&m.ReturnType.MetadataType==MetadataType.Boolean));
            foreach(string method in new[]{"GetPrimaryVertical","GetPrimaryHorizontal","GetSecondaryVertical","GetSecondaryHorizontal","GetScrollAxis"})
                Assert(input.Methods.Any(m=>m.Name==method&&m.IsStatic&&m.Parameters.Count==0&&m.ReturnType.MetadataType==MetadataType.Single));
            var look=core.MainModule.Types.Single(t=>t.Name=="MouseLook");
            Assert(look.Methods.Any(m=>m.Name=="Update"&&m.Parameters.Count==0&&!m.IsStatic));
            var movement=oculus.MainModule.Types.Single(t=>t.Name=="OVRPlayerController");
            Assert(movement.Methods.Any(m=>m.Name=="UpdateMovement"&&m.Parameters.Count==0&&!m.IsStatic));
            Assert(movement.Fields.Any(f=>f.Name=="MoveThrottle"&&f.FieldType.FullName=="UnityEngine.Vector3"));
            var inputPointer=core.MainModule.Types.Single(t=>t.Name=="GoPointer");
            Assert(inputPointer.Methods.Any(m=>m.Name=="LateUpdate"&&m.Parameters.Count==0));
            Assert(inputPointer.Fields.Any(f=>f.Name=="clickedButton")&&inputPointer.Fields.Any(f=>f.Name=="stickyClickedButton"));
        }
    }
    // Do not require a second Sailwind process for this wiring contract. The
    // headless nonidentity dhow test exercises the corresponding numeric frame.
    private static void TestEditorDeckFrame(string dll)
    {
        using var plugin=AssemblyDefinition.ReadAssembly(dll);
        var menu=plugin.MainModule.Types.Single(t=>t.Name=="GameMenuUI");
        var pose=menu.Methods.Single(m=>m.Name=="EditorWorldPose");
        var surface=menu.Methods.Single(m=>m.Name=="TryEditorSurface");
        Mono.Cecil.Cil.Instruction Call(MethodDefinition m,string name)=>
            m.Body.Instructions.Single(i=>i.Operand is MethodReference r&&r.Name==name);
        // Trace the compiling C# body's receiver on these four transform calls;
        // merely containing a rigidbody comparison does not fix a hull-space ray.
        bool HasReceiver(Mono.Cecil.Cil.Instruction call,object expected)
        {
            for(var i=call.Previous;i!=null;i=i.Previous){
                if(i.Operand is MethodReference r&&r.DeclaringType.Name!="RaycastHit")break;
                if(i.Operand==expected)return true;
                if(i.OpCode.FlowControl!=Mono.Cecil.Cil.FlowControl.Next&&i.OpCode.FlowControl!=Mono.Cecil.Cil.FlowControl.Call)break;
            }
            return false;
        }
        var bodyOut=pose.Parameters.Single(p=>p.Name=="body"&&p.IsOut);
        Assert(Call(pose,"FindBody").Operand is MethodReference find&&find.DeclaringType.Name=="BoatSync");
        Assert(HasReceiver(Call(pose,"TransformPoint"),bodyOut)&&HasReceiver(Call(pose,"get_rotation"),bodyOut));
        var bodyLocal=Call(surface,"EditorWorldPose").Previous.Operand as Mono.Cecil.Cil.VariableDefinition;
        Assert(bodyLocal!=null&&HasReceiver(Call(surface,"InverseTransformPoint"),bodyLocal)&&
            HasReceiver(Call(surface,"InverseTransformDirection"),bodyLocal));
    }

    private static void TestPluginBoundaries(string dll)
    {
        using(var plugin=AssemblyDefinition.ReadAssembly(dll))
        {
            var types=plugin.MainModule.Types;
            var ctrl=types.Single(t=>t.FullName=="SailwindCoop.Runtime.AdminObservationController");
            var calls=ctrl.Methods.Where(m=>m.HasBody).SelectMany(m=>m.Body.Instructions).Select(i=>i.Operand).OfType<MethodReference>().ToArray();
            Assert(!calls.Any(m=>m.Name=="SetPlayerControl"||m.Name=="IgnoreLayerCollision"||m.Name=="set_isKinematic"||m.Name=="set_useGravity"||m.Name=="SetParent"||m.DeclaringType.FullName.StartsWith("SailwindCoop.WorldServer.")));
            Assert(calls.OfType<GenericInstanceMethod>().Any(m=>m.Name=="AddComponent"&&m.GenericArguments.Any(t=>t.FullName=="UnityEngine.Camera")));
            Assert(!calls.OfType<GenericInstanceMethod>().Any(m=>m.Name=="AddComponent"&&m.GenericArguments.Any(t=>t.Name=="AudioListener"||t.Name=="Rigidbody"||t.Name=="CharacterController")));
            var picker=ctrl.Methods.Single(m=>m.Name=="CaptureInspectionTarget").Body.Instructions;
            Assert(picker.Count(i=>i.Operand is MethodReference mr&&mr.DeclaringType.Name=="Physics"&&mr.Name=="Raycast")==1);
            Assert(!calls.Any(m=>m.DeclaringType.Name=="Physics"&&m.Name!="Raycast"||m.Name=="set_enabled"&&m.DeclaringType.Name=="Collider"));
            Assert(ctrl.Methods.Single(m=>m.Name=="TickInspection").Body.Instructions.Any(i=>i.Operand is FieldReference f&&f.Name=="_inspectPicking"));
            var tickCalls=ctrl.Methods.Single(m=>m.Name=="Tick").Body.Instructions.Select(i=>i.Operand).OfType<MethodReference>().ToArray();
            Assert(tickCalls.Any(m=>m.DeclaringType.Name=="AdminObservationBounds"&&m.Name=="StepSpeedMultiplier"));
            Assert(tickCalls.Any(m=>m.DeclaringType.Name=="AdminObservationBounds"&&m.Name=="ComputeFreeMoveSpeed"));
            Assert(!tickCalls.Any(m=>m.Name=="SetZoom"));
            // Protocol 152 panel evacuation suspends pose publication until the
            // destination scene has loaded. Observation cannot begin or remain
            // active on that stale scene cut or while the relocation runner owns it.
            var stable=ctrl.Methods.Single(m=>m.Name=="get_StableContext").Body.Instructions;
            Assert(stable.Any(i=>i.Operand is FieldReference f&&f.Name=="PendingPanelLanding"));
            Assert(stable.Any(i=>i.Operand is MethodReference mr&&mr.Name=="get_IsRelocating"&&mr.DeclaringType.Name=="VesselRelocationRunner"));
            // Camera validity depends on the render frame, not locomotion or focus.
            Assert(!stable.Any(i=>i.Operand is MethodReference r&&(r.Name=="get_Sitting"||
                r.Name=="get_enabled"||r.Name=="get_isFocused"||r.Name=="get_WorldGameplayPaused")));
            Assert(!calls.Any(m=>m.DeclaringType.Name=="PlayerSit"&&m.Name=="StandUp"));
            var tick=ctrl.Methods.Single(m=>m.Name=="Tick").Body.Instructions;
            int After(string method)=>tick.Last(i=>i.Operand is MethodReference r&&r.Name==method).Offset;
            Assert(After("RefreshCapabilities")<After("get_isFocused")&&After("get_isFocused")<After("GetAxisRaw"));
            var seat=types.Single(t=>t.Name=="PlayerSit").Methods.Single(m=>m.Name=="Tick").Body.Instructions;
            var gate=seat.Single(i=>i.Operand is MethodReference r&&r.Name=="get_AdminObservationInputBlocked");
            Assert(gate.Offset<seat.First(i=>i.Operand is MethodReference r&&r.Name=="GetKeyDown").Offset);
            var sync=types.Single(t=>t.FullName=="SailwindCoop.Sync.PlayerSync");
            var outgoing=sync.Methods.Single(m=>m.Name=="SendLocalPose").Body.Instructions;
            Assert(outgoing.Any(i=>i.Operand is FieldReference f&&f.Name=="PendingPanelLanding"));
            Assert(outgoing.Any(i=>i.Operand is MethodReference mr&&mr.Name=="StartPlayerOnlyRelocation"));
            foreach(string name in new[]{"TryGetLocalSpeakerOrigin","TryGetLocalListenerOrigin"})
                Assert(sync.Methods.Single(m=>m.Name==name).Body.Instructions.Any(i=>i.Operand is MethodReference mr&&mr.Name=="TryGetObservationBodyOrigin"));
            Assert(sync.Methods.Single(m=>m.Name=="UpdateLocalAvatar").Body.Instructions.Any(i=>i.Operand is MethodReference mr&&mr.Name=="get_RenderCamera"));
            Assert(sync.Methods.Single(m=>m.Name=="SendLocalPose").Body.Instructions.Any(i=>i.Operand is MethodReference mr&&mr.Name=="get_AdminObservationActive"));
        }
    }
}
