using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    internal enum NativeMooringLayout { Unsupported, Legacy, SavedLength }

    // BepInEx already ships Cecil. Read metadata only; never load or invoke a game's methods.
    // Hash the adapter's own types, member signatures and normalized code, not numeric tokens,
    // MVID, build labels or unrelated classes. The assembly must still match the running module.
    internal static class NativeGameplayShape
    {
        // Select the native arithmetic, custody, persistence and input paths (including any
        // nested iterator implementations). Pure descriptions, liquid names, sounds and
        // unrelated gameplay handlers are not an ABI for a food or water transaction.
        internal const string Meals =
            "ShipItemFood:OnLoad,OnAltHeld,EatFood,GetEnergyPerBite,GetVitamins,GetProtein,GetActualAndPotentialEnergy " +
            "ShipItemBottle:OnLoad,OnAltActivate,OnAltHeld,TryDrinkBottle,Drink,EmptyBottle " +
            "ShipItemSoup:OnLoad,OnItemClick,OnAltActivate,OnAltHeld,DrinkOrSpill,GetCurrentCookedPercentage,GetCurrentWaterPercentage,GetSpoiledPercentage,InsertFood,FillWater,Cook,TryDrinkBottle,UpdateSpoiled,GetCapacity " +
            "ShipItemElixir:OnAltActivate ShipItemRandomElixir:OnAltActivate,PlayTribalDisco " +
            "FoodState:Awake,AddSmoked,Update,OnTriggerEnter,OnTriggerExit,GetRequiredSalt " +
            "CookableFood:Awake,InsertIntoCookTrigger,TakeOutOfCooker,Cook,CookInShop,SmokeInShop,GetCurrentHeat,SetHeat " +
            "PlayerNeeds:Start,PassOut,DrainEnergyFromMovement,LateUpdate PlayerTobacco:Awake,EatStrange,Update " +
            "Liquids:GetLiquidAlcohol,GetLiquidEnergy,GetLiquidHydration Rainbow:ForceShowRainbow " +
            "ShipItem:DestroyItem GoPointer:LateUpdate,DropItem";
        internal const string Water =
            "ShipItemBottle:OnLoad,AllowOnItemClick,OnItemClick,FillBottle,GetCapacity,GetRemainingCapacity,EmptyBottle " +
            "ShipItemKettle:OnLoad,AllowOnItemClick,OnItemClick,InsertDrink,FillWater,PourTea,GetCapacity,BrewTea " +
            "ShipItemSoup:OnLoad,AllowOnItemClick,OnItemClick,FillWater,InsertFood,GetCapacity";
        internal const string Charts = "MapChart:Awake,LateUpdate,OnActivate,UpdateTexture ChartLine MapTableCamera";
        // Both native controls spend from the held stack; unsold Alt delegates to the ordinary shop.
        internal const string Caulk = "HullDamageButton:Awake,OnItemClick ShipItemOakum:OnAltActivate BoatDamage:GetCaulkMult ShipItem:OnAltActivate";
        internal const string CaulkId = "e0410a7908640b8f4136cef2745a50ead7ddaef01069c0f39aff316be4b31799";
        internal const string Freight =
            "Port:RegisterDude,GetDude,GetDestinationPorts,GetMissions,GenerateMissions,GetMissionCount,SetMissonCount,DemandToGoodCount,GetTotalPrice,GetDueDay,ReduceDemand,IncreaseDemand,SpawnGoods,DoSpawnGoods,Start,ValidateDemand " +
            "PortDude:Awake,OnTriggerEnter,OnTriggerExit,GetPort " +
            "Mission:.ctor,RegisterGood,DeliverGood,GetDeliveryPrice,UseOceanMap,UseOceanMapFor,GetDeliveryRep,AbandonMission,GetDistance,EndMission,GetDeliveredCount,PrepareSaveData";
        internal const string MealsId = "412f2f11ebee485c0f2653084d0a2a5e8e43a3b2999b7f56d8b41242d90528a2";
        internal const string WaterId = "04c119bfe065416d2c3524b559af3c843eb890b2d3f0d65afae552784f7fcbc5";
        internal const string ChartsId = "c67fa8fb7d9e8faab5e6539c782ef60855f89dde07e246a242fb1b62d3554584";
        internal const string FreightId = "7ab04ff4e8f76e523c57ac3653acb468d160437c8b9444ea123e39253e2e8d01";

        // 27613042+ restores extraValue1 after MoorTo, and slot zero uses ForceMoorToClosest.
        // Include the registration and update paths that assign the slot and latch lengthKnown.
        private const string Mooring = "PickupableBoatMooringRope:MoorTo,LoadLength,ForceMoorToClosest,Update,ExtraLateUpdate Moorings:RegisterMoorings SaveableObject:Load";
        private const string Mooring106Id = "7c91fd62cb7c3491ad6b909f0837fa0c6c78e739a2f055afe6f02321a7bc03f2";

        // Native Solo copy writer/loader contract: SaveContainer DTOs, slot serializer/loader,
        // hull rig customization, and MooringSet dock-rope scene index assignment.
        internal const string SoloCopy =
            "SaveContainer:.ctor SaveObjectData SavePrefabData SaveMissionData " +
            "SaveBoatCustomizationData:.ctor SaveSailData " +
            "SaveLoadManager:SaveGame,DoSaveGame,LoadGame,LoadNeeds " +
            "SaveSlots:PushBackups,GetCurrentSavePath,GetSlotSavePath " +
            "SaveableObject:Load SaveableBoatCustomization:LoadData,GetData " +
            "MooringSet:Awake";
        internal const string SoloCopyId = "92293c8646c3de3cb6ca6db25c578eb3fcbb069aac1b6e49fd684cbb3ecb8fc3";

        internal static NativeMooringLayout MooringLayout(ModuleDefinition module, string label = null)
        {
            var rope = module.GetType("PickupableBoatMooringRope");
            if (rope == null) return NativeMooringLayout.Unsupported;
            if (!rope.Methods.Any(m => m.Name == "LoadLength") &&
                !rope.Fields.Any(f => f.Name == "lengthKnown")) return NativeMooringLayout.Legacy;
            return Digest(module, Mooring) == Mooring106Id ? NativeMooringLayout.SavedLength : NativeMooringLayout.Unsupported;
        }

        internal static SailwindBuildCapability Verify(Stream source, Guid runningModule, string label, out NativeMooringLayout mooring)
            => Verify(source, runningModule, out mooring, out _);

        internal static SailwindBuildCapability Verify(Stream source, Guid runningModule,
            out NativeMooringLayout mooring, out bool soloCopyCode)
        {
            mooring = NativeMooringLayout.Unsupported;
            soloCopyCode = false;
            using (var module = ModuleDefinition.ReadModule(source))
            {
                if (runningModule == Guid.Empty || module.Mvid != runningModule) return SailwindBuildCapability.None;
                mooring = MooringLayout(module);
                soloCopyCode = Digest(module, SoloCopy) == SoloCopyId;
                var flags = SailwindBuildCapability.None;
                if (Digest(module, Meals) == MealsId) flags |= SailwindBuildCapability.NativeConsumptionV1;
                if (Digest(module, Water) == WaterId) flags |= SailwindBuildCapability.NativeWater;
                if (Digest(module, Charts) == ChartsId) flags |= SailwindBuildCapability.DeckCharts;
                if (Digest(module, Caulk) == CaulkId) flags |= SailwindBuildCapability.NativeCaulk;
                if (Digest(module, Freight) == FreightId) flags |= SailwindBuildCapability.VanillaMissionScene;
                return flags;
            }
        }

        // Encoding is little-endian BinaryWriter with length-prefixed UTF-8 strings;
        // every variable-size sequence is counted, never concatenated without boundaries.
        internal static string Digest(ModuleDefinition module, string selection)
        {
            using (var buffer = new MemoryStream())
            using (var w = new BinaryWriter(buffer, Encoding.UTF8, true))
            using (var sha = SHA256.Create())
            {
                w.Write("sailwind.native-shape.v1"); w.Write(selection);
                foreach (var spec in selection.Split(' '))
                {
                    var pair = spec.Split(':');
                    var type = module.GetType(pair[0]);
                    if (type == null) return "";
                    var names = pair.Length == 1 ? null : pair[1].Split(',');
                    if (names != null && names.Any(x => !type.Methods.Any(m => m.Name == x))) return "";
                    Type(w, type, names);
                }
                w.Flush();
                return BitConverter.ToString(sha.ComputeHash(buffer.ToArray())).Replace("-", "").ToLowerInvariant();
            }
        }

        private static void Type(BinaryWriter w, TypeDefinition t, string[] methods)
        {
            w.Write(t.FullName); w.Write(t.BaseType?.FullName ?? ""); w.Write((int)t.Attributes);
            var body = t.Methods.Where(m => methods == null || methods.Contains(m.Name))
                .OrderBy(m => m.FullName, StringComparer.Ordinal).ToArray();
            var referenced = new HashSet<string>(body.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
                .Select(i => i.Operand as FieldReference).Where(f => f != null && f.DeclaringType.FullName == t.FullName)
                .Select(f => f.FullName), StringComparer.Ordinal);
            var fields = t.Fields.Where(f => t.IsValueType || t.IsExplicitLayout || t.IsSequentialLayout ||
                !f.IsPrivate || referenced.Contains(f.FullName) || Serialized(f) || AdapterField(t.Name, f.Name))
                .OrderBy(f => f.FullName, StringComparer.Ordinal).ToArray();
            w.Write(fields.Length);
            foreach (var f in fields)
            {
                w.Write(f.FullName); w.Write((int)f.Attributes); w.Write(Serialized(f));
                w.Write(Convert.ToString(f.Constant, CultureInfo.InvariantCulture) ?? "");
            }
            w.Write(body.Length);
            foreach (var m in body) Method(w, m);
            var nested = t.NestedTypes.Where(n => methods == null || methods.Any(m => n.Name.StartsWith("<" + m + ">", StringComparison.Ordinal))).OrderBy(n => n.FullName, StringComparer.Ordinal).ToArray();
            w.Write(nested.Length);
            foreach (var n in nested) Type(w, n, null);
        }

        private static bool Serialized(FieldDefinition f) =>
            f.CustomAttributes.Any(a => a.AttributeType.FullName == "UnityEngine.SerializeField" ||
                a.AttributeType.FullName == "UnityEngine.SerializeReference");

        // Also keep the private members accessed through the Co-op chart and custody adapters,
        // even when a native method selected above does not read them.
        private static bool AdapterField(string owner, string name) =>
            owner == "ShipItemFood" && name == "rawEnergyMult" ||
            owner == "MapTableCamera" && (name == "trackMouse" || name == "protActive") ||
            owner == "MapChart" && (name == "drawingLine" || name == "currentLine" || name == "originalParent" ||
                name == "originalLocalPos" || name == "originalLocalRot") ||
            owner == "GoPointer" && (name == "heldItem" || name == "currentThrowPower" || name == "throwDelay") ||
            owner == "PlayerTobacco" && (name == "queuedGreen" || name == "queuedBlack");

        private static void Method(BinaryWriter w, MethodDefinition m)
        {
            w.Write(m.FullName); w.Write((int)m.Attributes); w.Write((int)m.ImplAttributes); w.Write(m.HasBody);
            if (!m.HasBody) return;
            var b = m.Body;
            w.Write(b.InitLocals); w.Write(b.Variables.Count);
            foreach (var v in b.Variables) w.Write(v.VariableType.FullName);
            var targets = new Dictionary<Instruction, int>();
            for (int i = 0; i < b.Instructions.Count; i++) targets.Add(b.Instructions[i], i);
            int Index(Instruction i) => i == null ? -1 : targets[i];
            w.Write(b.Instructions.Count);
            foreach (var i in b.Instructions)
            {
                w.Write(i.OpCode.Value);
                switch (i.Operand)
                {
                    case null: break;
                    case Instruction branch: w.Write(Index(branch)); break;
                    case Instruction[] branches:
                        w.Write(branches.Length); foreach (var target in branches) w.Write(Index(target)); break;
                    case MemberReference member:
                        w.Write(member.FullName);
                        var owner = (member as TypeReference) ?? member.DeclaringType;
                        w.Write(owner?.Scope?.Name ?? "");
                        break;
                    case CallSite sig: w.Write(sig.FullName); break;
                    case VariableDefinition v: w.Write(v.Index); break;
                    case ParameterDefinition p: w.Write(p.Index); break;
                    case float f: w.Write(f); break;
                    case double d: w.Write(d); break;
                    case string s: w.Write(s); break;
                    case sbyte n: w.Write(n); break;
                    case byte n: w.Write(n); break;
                    case int n: w.Write(n); break;
                    case long n: w.Write(n); break;
                    default: throw new InvalidDataException("Unknown native instruction operand.");
                }
            }
            w.Write(b.ExceptionHandlers.Count);
            foreach (var h in b.ExceptionHandlers)
            {
                w.Write((int)h.HandlerType); w.Write(h.CatchType?.FullName ?? "");
                w.Write(Index(h.TryStart)); w.Write(Index(h.TryEnd)); w.Write(Index(h.HandlerStart));
                w.Write(Index(h.HandlerEnd)); w.Write(Index(h.FilterStart));
            }
        }
    }
}
