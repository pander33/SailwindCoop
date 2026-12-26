using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

// Inspect metadata; never execute archive assemblies or unpack files to a shared directory.
internal sealed record Artifact(int Schema, string File, string Role, int Protocol, string Commit,
    string AssemblySha256, string ArchiveSha256);

internal static class Program
{
    const int MaxDll = 64 * 1024 * 1024;
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    static int Main(string[] args)
    {
        try
        {
            if (args is ["preserve", var archive, var originalDllSha])
            {
                using var input = File.OpenRead(archive);
                byte[] dll = ReadDll(input, archive, "client");
                if (!Hash(dll).Equals(originalDllSha, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("repackaged plugin bytes differ from the published plugin");
                Console.WriteLine($"Historical packaging only: unchanged published DLL SHA256={Hash(dll)}");
                return 0;
            }
            if (args.Length != 5 || !int.TryParse(args[3], out int wire) || wire <= 0 ||
                !Regex.IsMatch(args[4], "^(?:[0-9a-f]{40}|[0-9a-f]{64})$"))
                throw new ArgumentException("Expected (inspect|record|verify) (client|server) ARCHIVE WIRE FULL_COMMIT, pair CLIENT SERVER WIRE FULL_COMMIT, or preserve CLIENT DLL_SHA256");
            if (args[0] == "pair")
            {
                Check("verify", "client", args[1], wire, args[4]);
                Check("verify", "server", args[2], wire, args[4]);
                Console.WriteLine($"Matched client/server: protocol {wire}, source {args[4]}");
            }
            else Check(args[0], args[1], args[2], wire, args[4]);
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("Release identity refused: " + e.Message);
            return 1;
        }
    }

    static void Check(string mode, string role, string archive, int wire, string commit)
    {
        if (role is not ("client" or "server") || mode is not ("inspect" or "verify" or "record"))
            throw new ArgumentException("Unknown release check or archive role");
        using var file = File.OpenRead(archive);
        string archiveHash = Convert.ToHexString(SHA256.HashData(file));
        file.Position = 0;
        byte[] dll = ReadDll(file, archive, role);
        using var pe = new PEReader(new MemoryStream(dll, false));
        var md = pe.GetMetadataReader();
        var assembly = md.GetAssemblyDefinition();
        string expectedName = role == "client" ? "SailwindCoop" : "SailwindCoop.Server";
        if (!md.StringComparer.Equals(assembly.Name, expectedName)) throw new InvalidDataException($"not {expectedName}");
        var type = md.TypeDefinitions.Select(md.GetTypeDefinition).Single(t =>
            md.StringComparer.Equals(t.Name, "Protocol") && md.StringComparer.Equals(t.Namespace, "SailwindCoop.Net"));
        var field = type.GetFields().Select(md.GetFieldDefinition).Single(f => md.StringComparer.Equals(f.Name, "Version"));
        var constant = md.GetConstant(field.GetDefaultValue());
        if (!field.Attributes.HasFlag(FieldAttributes.Literal) || constant.TypeCode != ConstantTypeCode.Int32)
            throw new InvalidDataException("Protocol.Version is not an Int32 constant");
        int foundWire = md.GetBlobReader(constant.Value).ReadInt32();

        var info = assembly.GetCustomAttributes().Select(md.GetCustomAttribute).Single(a => IsVersionAttribute(md, a));
        var value = md.GetBlobReader(info.Value);
        if (value.ReadUInt16() != 1) throw new InvalidDataException("invalid informational version");
        string version = value.ReadSerializedString() ?? "";
        var tail = Regex.Match(version, @"\+([0-9a-fA-F]{40}|[0-9a-fA-F]{64})$");
        if (!tail.Success) throw new InvalidDataException("assembly does not contain a full source commit");
        string foundCommit = tail.Groups[1].Value.ToLowerInvariant();
        if (foundWire != wire || foundCommit != commit)
            throw new InvalidDataException($"{Path.GetFileName(archive)}: actual Protocol={foundWire} commit={foundCommit}; expected {wire} {commit}");

        var actual = new Artifact(1, Path.GetFileName(archive), role, foundWire, foundCommit, Hash(dll), archiveHash);
        string sidecar = archive + ".identity.json";
        if (mode == "verify")
        {
            var pinned = JsonSerializer.Deserialize<Artifact>(File.ReadAllText(sidecar));
            if (pinned != actual) throw new InvalidDataException($"stale identity or SHA256 mismatch: {sidecar}");
        }
        if (mode == "record")
        {
            string pending = sidecar + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.WriteAllText(pending, JsonSerializer.Serialize(actual, Json) + "\n"); File.Move(pending, sidecar, true); }
            finally { File.Delete(pending); }
        }
        Console.WriteLine($"{actual.Role} {actual.File} protocol={foundWire} commit={foundCommit} DLL-SHA256={actual.AssemblySha256} archive-SHA256={archiveHash}");
    }

    static bool IsVersionAttribute(MetadataReader md, CustomAttribute a)
    {
        if (a.Constructor.Kind != HandleKind.MemberReference) return false;
        var member = md.GetMemberReference((MemberReferenceHandle)a.Constructor);
        if (member.Parent.Kind != HandleKind.TypeReference) return false;
        var t = md.GetTypeReference((TypeReferenceHandle)member.Parent);
        return md.StringComparer.Equals(t.Namespace, "System.Reflection") &&
            md.StringComparer.Equals(t.Name, "AssemblyInformationalVersionAttribute");
    }

    static byte[] ReadDll(Stream archive, string path, string role)
    {
        byte[]? found = null;
        string dll = role == "client" ? "SailwindCoop.dll" : "SailwindCoop.Server.dll";
        bool Matches(string name)
        {
            name = name.Replace('\\', '/');
            while (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
            // Detect shadow copies in an unexpected folder, not merely a matching filename somewhere.
            if (!name.Split('/')[^1].Equals(dll, StringComparison.OrdinalIgnoreCase)) return false;
            if (name != dll && !(role == "client" && name == "BepInEx/plugins/SailwindCoop/" + dll))
                throw new InvalidDataException("unexpected plugin/DLL path: " + name);
            if (found != null) throw new InvalidDataException("multiple matching DLLs in " + path);
            return true;
        }
        void Read(Stream input, long size)
        {
            if (size <= 0 || size > MaxDll) throw new InvalidDataException("invalid DLL entry length");
            found = new byte[(int)size];
            input.ReadExactly(found);
            if (input.ReadByte() != -1) throw new InvalidDataException("inconsistent DLL entry length");
        }
        if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = new ZipArchive(archive, ZipArchiveMode.Read, true);
            foreach (var e in zip.Entries)
                if (Matches(e.FullName)) { using var data = e.Open(); Read(data, e.Length); }
        }
        else if (path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            using var gz = new GZipStream(archive, CompressionMode.Decompress, true);
            using var tar = new TarReader(gz);
            TarEntry? e;
            while ((e = tar.GetNextEntry()) != null)
                if (Matches(e.Name))
                {
                    if (e.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || e.DataStream == null)
                        throw new InvalidDataException("DLL is not a regular file");
                    Read(e.DataStream, e.Length);
                }
        }
        else throw new InvalidDataException("expected a .zip or .tar.gz");
        return found ?? throw new InvalidDataException("missing " + dll);
    }

    static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
