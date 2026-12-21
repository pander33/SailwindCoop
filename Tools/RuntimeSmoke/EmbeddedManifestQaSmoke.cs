using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Mono.Cecil;
using SailwindCoop.Net;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void VerifyEmbeddedManifestWitness(string root)
    {
        byte[] image = ReadConfiguredManifestWitness(out byte[] approvedDigest, out string pin);
        // Re-run the same snapshot reader against disposable input and replace
        // its source before validation. Only the snapshot may cross this cut.
        string source = Path.Combine(root, "source.dll");
        File.WriteAllBytes(source, image);
        byte[] replacementTestImage = ReadPinnedManifestWitness(source, pin, out byte[] replacementTestDigest);
        File.WriteAllBytes(source, new byte[] { 1, 2, 3 });
        Assert(ModCatalog.Equal(approvedDigest, replacementTestDigest) &&
               !ModCatalog.Equal(ModCatalog.HashFile(source), approvedDigest), "test must replace the approved source");
        VerifyEmbeddedManifestImage(root, replacementTestImage, approvedDigest);
    }

    private static byte[] ReadConfiguredManifestWitness(out byte[] digest, out string pin)
    {
        string dll = Environment.GetEnvironmentVariable("SAILWIND_MANIFEST_QA_DLL");
        pin = Environment.GetEnvironmentVariable("SAILWIND_MANIFEST_QA_SHA256");
        Assert(!string.IsNullOrEmpty(dll), "explicit QA artifact required");
        return ReadPinnedManifestWitness(dll, pin, out digest);
    }

    private static void VerifyEmbeddedManifestImage(string root, byte[] image, byte[] approvedDigest)
    {
        const string guid = "com.sailwind.coop.qa.embedded-manifest-witness";
        const string version = "1.0.0";
        const string folder = "EmbeddedOwnerManifestQa";
        const string dllName = "SailwindCoop.EmbeddedOwnerManifestQa.dll";
        string name;
        using (var stream = new MemoryStream(image, writable: false))
        using (var assembly = AssemblyDefinition.ReadAssembly(stream))
        {
            var plugin = assembly.MainModule.Types.Single(t => t.Name == "ManifestWitness");
            var attr = plugin.CustomAttributes.Single(a => a.AttributeType.FullName == "BepInEx.BepInPlugin");
            Assert(plugin.BaseType.FullName == "BepInEx.BaseUnityPlugin" &&
                plugin.Fields.Count == 0 && plugin.Methods.Count == 1 && plugin.CustomAttributes.Count == 1 &&
                plugin.Methods[0].IsConstructor && plugin.Methods[0].Body.Instructions.Count == 3 &&
                plugin.Methods[0].Body.Instructions.Any(i => i.Operand is MethodReference m &&
                    m.DeclaringType.FullName == "BepInEx.BaseUnityPlugin" && m.Name == ".ctor") &&
                (string)attr.ConstructorArguments[0].Value == guid &&
                (string)attr.ConstructorArguments[2].Value == version,
                "ordinary BepInEx metadata and inert constructor only");
            name = (string)attr.ConstructorArguments[1].Value;
        }

        // Offline comparison from real artifact metadata, not Chainloader or game evidence.
        LoadedPlugin WriteCopy(string plugins)
        {
            string path = Path.Combine(plugins, folder, dllName);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, image);
            return new LoadedPlugin { Guid = guid, Name = name, Version = version, Location = path };
        }

        string aRoot = Path.Combine(root, "A", "BepInEx", "plugins");
        string bRoot = Path.Combine(root, "B", "BepInEx", "plugins");
        var a = WriteCopy(aRoot);
        var b = WriteCopy(bRoot);
        var excluded = new[] { "com.sailwind.coop", "com.sailwind.coop.devconsole" };
        var entries = ModCatalog.Build(aRoot, new[] { a }, excluded, null);
        Assert(entries.Count == 1 && entries[0].Folder == folder &&
            entries[0].Plugins.Single().Guid == guid &&
            entries[0].Files.Single().Path == dllName &&
            ModCatalog.Equal(entries[0].Files.Single().Hash, approvedDigest),
            "ordinary catalog produces the one exact real file entry");
        var same = ModCatalog.Compare(entries, bRoot, new[] { b });
        Assert(same.Single().Kind == ModDiffKind.Same && ModCatalog.AreModListsIdentical(
            true, null, same, ModCatalog.LocalOnly(entries, new[] { b }, excluded)), "clean ordinary comparison");
        Assert(ModCatalog.Compare(entries, bRoot, new LoadedPlugin[0]).Single().Kind == ModDiffKind.Missing,
            "absence is not a match");
        b.Version = "2.0.0";
        Assert(ModCatalog.Compare(entries, bRoot, new[] { b }).Single().Kind == ModDiffKind.Different,
            "different loaded version is not a match");
        b.Version = version;
        using (var file = File.Open(b.Location, FileMode.Append, FileAccess.Write)) file.WriteByte(0);
        Assert(ModCatalog.Compare(entries, bRoot, new[] { b }).Single().Kind == ModDiffKind.Different,
            "different bytes at same version are not a match");
    }

    private static byte[] ReadPinnedManifestWitness(string path, string expected, out byte[] digest)
    {
        const int maxBytes = 1024 * 1024;
        byte[] image;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            long length = stream.Length;
            Assert(length > 0 && length <= maxBytes, "QA witness image size is out of bounds");
            image = new byte[(int)length];
            int read = 0;
            while (read < image.Length)
            {
                int count = stream.Read(image, read, image.Length - read);
                Assert(count != 0, "QA witness ended before its declared length");
                read += count;
            }
            Assert(stream.ReadByte() == -1, "QA witness grew during the read");
        }

        using (var sha = SHA256.Create()) digest = sha.ComputeHash(image);
        Assert(expected != null && expected.Length == 64 &&
               string.Equals(BitConverter.ToString(digest).Replace("-", ""), expected,
                   StringComparison.OrdinalIgnoreCase), "exact reviewed artifact digest required");
        return image;
    }
}
