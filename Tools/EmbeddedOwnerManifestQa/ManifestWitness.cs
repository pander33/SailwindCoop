using BepInEx;

namespace SailwindCoop.EmbeddedOwnerManifestQa
{
    // BepInEx constructs an ordinary plugin. There are deliberately no Unity
    // callbacks, config entries, Harmony references, or mod API registrations.
    [BepInPlugin("com.sailwind.coop.qa.embedded-manifest-witness",
        "Sailwind Co-op Embedded Manifest QA Witness", "1.0.0")]
    public sealed class ManifestWitness : BaseUnityPlugin { }
}
