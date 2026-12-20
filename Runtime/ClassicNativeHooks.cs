using System;
using Mono.Cecil;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    internal static class ClassicNativeHooks
    {
        private static readonly Guid Released103 = new Guid("4faf6eb3-f8f7-4713-af9c-79463d20a494");
        private static readonly Guid Reviewed105 = new Guid("2327da23-1c21-44fb-81e4-e9fab92b4c69");
        internal static readonly bool Rope, Yard, KnownResetCallers, Released103Module;
        internal static readonly ClassicMooringSchema Schema;
        private static readonly string InspectionFault;

        static ClassicNativeHooks()
        {
            try
            {
                var loaded = typeof(StartMenu).Assembly;
                using (var disk = AssemblyDefinition.ReadAssembly(loaded.Location))
                {
                    var game = disk.MainModule;
                    if (game.Mvid != loaded.ManifestModule.ModuleVersionId)
                        throw new InvalidOperationException("The on-disk game assembly differs from the one already loaded. Restart the game.");
                    Rope = ClassicNativeContract.RopeThrow(game);
                    Yard = ClassicNativeContract.Shipyard(game);
                    Schema = ClassicNativeContract.SaveSchema(game);
                    Released103Module = game.Mvid == Released103;
                    // The release had an additional private ResetAnchor prefix. Its callers have
                    // been audited on these two exact builds only. On any other compatible build
                    // the call-site gate covers the yard without touching future reset callers.
                    KnownResetCallers = Released103Module || game.Mvid == Reviewed105;
                }
            }
            catch (Exception e) { InspectionFault = e.GetType().Name + ": " + e.Message; }
        }

        internal static void Complete(CoopNet net)
        {
            if (!ClassicGameCompatibility.InFamily(net.GameBuild))
                PatchHealth.Block("this Classic build supports Sailwind " + ClassicGameCompatibility.Family);
            else if (!Rope || !Yard || !ClassicGameCompatibility.Known(Schema) ||
                PatchHealth.StateOf("Mooring carry") != PatchHealthState.Ok || PatchHealth.StateOf("Mooring") != PatchHealthState.Ok ||
                PatchHealth.StateOf("Anchor") != PatchHealthState.Ok)
            {
                string reason = InspectionFault ?? (!Rope ? "mooring throw" : !Yard ? "shipyard anchor" :
                    !ClassicGameCompatibility.Known(Schema) ? "mooring save layout" : "mooring/anchor Harmony installation");
                PatchHealth.Block("native contract not verified: " + reason);
            }
            else
            {
                net.MooringLayoutProvider = ClassicDockRegistry.Capture;
                net.NativeMooringSchema = Schema;
                net.Released103Module = Released103Module;
            }
        }
    }
}
