using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

// Local package gate. Never loads or executes the candidate assembly.
public static class ThunderstoreMetadataGuard
{
    private const string Marker = "RestartRequired";
    private const string SteamNamespace = "SailwindCoop.Net";
    private static readonly string[] Forbidden = {
        "Download", "Upload", "ModFile", "ModTransfer", "ShareMods", "InstalledNames",
        "ModSessionFilter", "SessionFilter"
    };

    public static void Validate(string path)
    {
        byte[] image = File.ReadAllBytes(path);
        string raw = Encoding.ASCII.GetString(image);
        foreach (string word in Forbidden)
            if (raw.IndexOf(word, StringComparison.Ordinal) >= 0)
                throw Invalid(word);

        using (var stream = new MemoryStream(image, writable: false))
        using (var pe = new PEReader(stream))
        {
            if (!pe.HasMetadata) throw new InvalidDataException("Expected a managed Thunderstore assembly.");
            MetadataReader md = pe.GetMetadataReader(MetadataReaderOptions.None);
            if (!md.IsAssembly) throw new InvalidDataException("Expected a Thunderstore assembly manifest.");
            var guard = new NameGuard(md, checked(pe.PEHeaders.MetadataStartOffset +
                md.GetHeapMetadataOffset(HeapIndex.String)));
            guard.ValidateNames();
            // The broad raw check still rejects markers anywhere outside the exact
            // approved #Strings positions. Owner checks above handle name aliases:
            // a compiler can reuse the same heap offset for unrelated members.
            for (int p = raw.IndexOf(Marker, StringComparison.Ordinal); p >= 0;
                 p = raw.IndexOf(Marker, p + Marker.Length, StringComparison.Ordinal))
                if (!guard.AllowedOffsets.Contains(p)) throw Invalid(Marker + " outside an approved metadata name");
        }
    }

    private static InvalidDataException Invalid(string name) =>
        new InvalidDataException("The Thunderstore assembly contains restricted metadata: " + name);

    private sealed class NameGuard
    {
        private readonly MetadataReader _md;
        private readonly int _strings;
        internal readonly HashSet<int> AllowedOffsets = new HashSet<int>();

        internal NameGuard(MetadataReader md, int strings) { _md = md; _strings = strings; }

        private string Name(StringHandle handle) => _md.GetString(handle);
        private void Check(StringHandle handle, string owner, bool exactSteamName = false)
        {
            string value = Name(handle);
            int marker = value.IndexOf(Marker, StringComparison.Ordinal);
            if (marker < 0) return;
            if (!exactSteamName) throw Invalid(owner + ": " + value);
            AllowedOffsets.Add(checked(_strings + MetadataTokens.GetHeapOffset(handle) + marker));
        }

        internal void ValidateNames()
        {
            var a = _md.GetAssemblyDefinition();
            Check(a.Name, "assembly");
            Check(a.Culture, "assembly culture");
            Check(_md.GetModuleDefinition().Name, "module");
            foreach (var h in _md.AssemblyReferences)
            {
                var ar = _md.GetAssemblyReference(h);
                Check(ar.Name, "assembly reference");
                Check(ar.Culture, "assembly reference culture");
            }
            bool sawSteamException = false, sawSteamStateField = false;
            foreach (var h in _md.TypeDefinitions)
            {
                var type = _md.GetTypeDefinition(h);
                string owner = Name(type.Name);
                bool steamException = !sawSteamException && IsInternalSealed(type) && Name(type.Namespace) == SteamNamespace &&
                    owner == "SteamClientRestartRequiredException" && BaseIs(type, "InvalidOperationException");
                Check(type.Name, "type", steamException);
                sawSteamException |= steamException;
                Check(type.Namespace, owner + " namespace");
            }
            // Iterate the whole tables, not only lists reachable from valid owners:
            // a malformed/unowned record may otherwise share an allowed heap entry.
            foreach (var h in _md.PropertyDefinitions) Check(_md.GetPropertyDefinition(h).Name, "property");
            foreach (var h in _md.MethodDefinitions) Check(_md.GetMethodDefinition(h).Name, "method");
            foreach (var h in _md.EventDefinitions) Check(_md.GetEventDefinition(h).Name, "event");
            foreach (var h in _md.FieldDefinitions)
            {
                var field = _md.GetFieldDefinition(h);
                var declaring = field.GetDeclaringType();
                bool permitted = !sawSteamStateField && !declaring.IsNil && IsSteamState(_md.GetTypeDefinition(declaring)) &&
                    Name(field.Name) == Marker && (field.Attributes & (FieldAttributes.Static | FieldAttributes.Literal)) ==
                        (FieldAttributes.Static | FieldAttributes.Literal);
                Check(field.Name, "field", permitted);
                sawSteamStateField |= permitted;
            }
            foreach (var h in _md.TypeReferences)
            {
                var type = _md.GetTypeReference(h);
                Check(type.Name, "type reference");
                Check(type.Namespace, "type reference namespace");
            }
            foreach (var h in _md.MemberReferences) Check(_md.GetMemberReference(h).Name, "member reference");
            foreach (var h in _md.ExportedTypes)
            {
                var type = _md.GetExportedType(h);
                Check(type.Name, "exported type");
                Check(type.Namespace, "exported type namespace");
            }
            foreach (var h in _md.AssemblyFiles) Check(_md.GetAssemblyFile(h).Name, "manifest file");
            foreach (var h in _md.ManifestResources) Check(_md.GetManifestResource(h).Name, "manifest resource");
            for (int i = 1; i <= _md.GetTableRowCount(TableIndex.Param); i++)
                Check(_md.GetParameter(MetadataTokens.ParameterHandle(i)).Name, "parameter");
            for (int i = 1; i <= _md.GetTableRowCount(TableIndex.GenericParam); i++)
                Check(_md.GetGenericParameter(MetadataTokens.GenericParameterHandle(i)).Name, "generic parameter");
            for (int i = 1; i <= _md.GetTableRowCount(TableIndex.ModuleRef); i++)
                Check(_md.GetModuleReference(MetadataTokens.ModuleReferenceHandle(i)).Name, "module reference");
            int inspectedImports = 0;
            foreach (var h in _md.MethodDefinitions)
            {
                var method = _md.GetMethodDefinition(h);
                if ((method.Attributes & MethodAttributes.PinvokeImpl) == 0) continue;
                var import = method.GetImport();
                if (import.Module.IsNil || import.Name.IsNil)
                    throw Invalid("incomplete native import");
                Check(import.Name, "native import");
                inspectedImports++;
            }
            // MetadataReader exposes method imports, not arbitrary ImplMap rows.
            // A field-forwarded, orphaned or duplicate row must not hide a second
            // reference to an otherwise approved #Strings offset.
            if (inspectedImports != _md.GetTableRowCount(TableIndex.ImplMap))
                throw Invalid("unaccounted native import metadata");
            foreach (var h in _md.LocalVariables) Check(_md.GetLocalVariable(h).Name, "debug local");
            foreach (var h in _md.LocalConstants) Check(_md.GetLocalConstant(h).Name, "debug constant");
        }

        private bool IsSteamState(TypeDefinition type)
        {
            if (Name(type.Name) != "State" || (type.Attributes & TypeAttributes.VisibilityMask) !=
                TypeAttributes.NestedPrivate || (type.Attributes & TypeAttributes.Sealed) == 0 || !BaseIs(type, "Enum")) return false;
            var outer = _md.GetTypeDefinition(type.GetDeclaringType());
            return IsInternalSealed(outer) && Name(outer.Namespace) == SteamNamespace &&
                Name(outer.Name) == "SteamClientInitLease" && BaseIs(outer, "ValueType");
        }

        private static bool IsInternalSealed(TypeDefinition type) =>
            !type.IsNested && (type.Attributes & TypeAttributes.VisibilityMask) == TypeAttributes.NotPublic &&
            (type.Attributes & (TypeAttributes.Sealed | TypeAttributes.Interface | TypeAttributes.Abstract)) ==
                TypeAttributes.Sealed;

        private bool BaseIs(TypeDefinition type, string name)
        {
            if (type.BaseType.Kind != HandleKind.TypeReference) return false;
            var parent = _md.GetTypeReference((TypeReferenceHandle)type.BaseType);
            if (Name(parent.Namespace) != "System" || Name(parent.Name) != name ||
                parent.ResolutionScope.Kind != HandleKind.AssemblyReference) return false;
            var framework = _md.GetAssemblyReference((AssemblyReferenceHandle)parent.ResolutionScope);
            if ((framework.Flags & AssemblyFlags.PublicKey) != 0) return false;
            string token = BitConverter.ToString(_md.GetBlobBytes(framework.PublicKeyOrToken));
            string scope = Name(framework.Name);
            return (scope == "mscorlib" && token == "B7-7A-5C-56-19-34-E0-89") ||
                (scope == "System.Runtime" && token == "B0-3F-5F-7F-11-D5-0A-3A");
        }
    }
}
