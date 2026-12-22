using System;
using System.Collections;
using System.Linq;
using System.Reflection;

internal static partial class Program
{
    private static void RunModApiV5Tests()
    {
        Test("Mod API v5: the Embedded host's own mods become the world's requirements", VerifyModApiV5HostRequirements);
    }

    private const BindingFlags V5Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags V5Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static object V5New(Type type, params object[] fields)
    {
        object value = Activator.CreateInstance(type);
        for (int i = 0; i < fields.Length; i += 2) // name, value
        {
            FieldInfo target = type.GetField((string)fields[i], V5Instance);
            target.SetValue(value, target.FieldType.IsEnum ? Enum.ToObject(target.FieldType, fields[i + 1]) : fields[i + 1]);
        }
        return value;
    }

    private static Array V5Array(Type type, params object[] values)
    {
        Array array = Array.CreateInstance(type, values.Length);
        values.CopyTo(array, 0);
        return array;
    }

    private static void VerifyModApiV5HostRequirements() => WithRuntimeAssembly(asm =>
    {
        Type capType = asm.GetType("SailwindCoop.Net.ModCapabilityEntry", true);
        Type regType = asm.GetType("SailwindCoop.Net.ModRegistrationRecord", true);
        MethodInfo build = asm.GetType("SailwindCoop.Runtime.EmbeddedHostController", true).GetMethod("BuildHostRequiredMods", V5Static);
        Assert(build != null, "BuildHostRequiredMods is missing");
        object Cap(string guid, string version) => V5New(capType, "Guid", guid, "Version", version);
        object Reg(string guid, byte policy, string version = "9.9.9") =>
            V5New(regType, "ModGuid", guid, "ModVersion", version, "Requirement", policy);

        string[] result = ((IEnumerable)build.Invoke(null, new object[]
        {
            V5Array(capType, Cap("com.smoke.symmetric", "1.2.0"), Cap("com.smoke.optional", "1.0.0"), Cap("com.smoke.critical", "2.0.0"),
                Cap("com.raddude.climate", "3.0.0"), Cap("com.skeptic043.sailwind.voyagerecorder", "1.0.0"), Cap("com.smoke.unregistered", "1.0.0")),
            V5Array(regType, Reg("com.smoke.symmetric", 1), Reg("com.smoke.optional", 0), Reg("com.smoke.critical", 2),
                Reg("com.raddude.climate", 2), Reg("com.skeptic043.sailwind.voyagerecorder", 2), Reg("com.smoke.other-guid", 2)),
        })).Cast<string>().ToArray();

        Assert(result.Contains("com.smoke.symmetric@1.2.0") && result.Contains("com.smoke.critical@2.0.0"),
            "Registered shared mods are required with the plugin version: " + string.Join(", ", result));
        Assert(result.Count(r => r.StartsWith("com.raddude.climate")) == 1, "A mod known both ways is listed once");
        Assert(result.Contains("com.smoke.other-guid@9.9.9"), "A registration that differs from the plugin GUID keeps its own version");
        Assert(!result.Any(r => r.Contains("optional") || r.Contains("voyagerecorder") || r.Contains("unregistered")),
            "Optional, purely local and unregistered mods are not required: " + string.Join(", ", result));
    });
}
