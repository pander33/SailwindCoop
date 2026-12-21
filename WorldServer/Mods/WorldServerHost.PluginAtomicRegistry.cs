using System;
using System.Collections.Generic;
using System.Text;
using SailwindCoop.Server.Contracts.Atomics;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private readonly struct SubmittedAtomicPackEntry
        {
            internal readonly string OwnerGuid, ProviderId;
            internal readonly AtomicProviderPack Pack;
            internal SubmittedAtomicPackEntry(string ownerGuid, string providerId, AtomicProviderPack pack)
            { OwnerGuid = ownerGuid; ProviderId = providerId; Pack = pack; }
        }

        private sealed class CompiledAtomicCatalogPublication
        {
            internal readonly object SourceGeneration;
            internal readonly AtomicCatalogManifestV1 Manifest;
            internal CompiledAtomicCatalogPublication(object sourceGeneration, AtomicCatalogManifestV1 manifest)
            { SourceGeneration = sourceGeneration; Manifest = manifest; }
        }

        // Retain the single v4 registry and its existing synchronization
        // boundary. A publication is tagged with its immutable raw generation;
        // it does not turn a later raw submission into compiled content.
        private readonly List<SubmittedAtomicPackEntry> _submittedAtomicPacks = new List<SubmittedAtomicPackEntry>();
        private object _rawAtomicCatalogGeneration = new object();
        private CompiledAtomicCatalogPublication _compiledAtomicCatalogPublication;

        internal AtomicCatalogManifestV1 CompiledPluginAtomicCatalog
        {
            get { lock (_submittedAtomicPacks) return _compiledAtomicCatalogPublication?.Manifest; }
        }

        public string PluginAtomicCatalogPin => CompiledPluginAtomicCatalog?.Pin ?? "";

        private AtomicProviderPack[] CopySubmittedAtomicPacksLocked()
        {
            var result = new AtomicProviderPack[_submittedAtomicPacks.Count];
            for (int i = 0; i < result.Length; i++)
                result[i] = _submittedAtomicPacks[i].Pack;
            return result;
        }

        public IReadOnlyList<AtomicProviderPack> GetSubmittedPluginAtomicPacks()
        {
            lock (_submittedAtomicPacks) return CopySubmittedAtomicPacksLocked();
        }

        internal sealed class PluginAtomicRegistrySnapshot
        {
            private readonly object _rawGeneration, _publication;
            internal readonly IReadOnlyList<AtomicProviderPack> Submitted;
            internal readonly AtomicCatalogManifestV1 Compiled;
            internal readonly bool CompilationMatchesSubmissions, HasUnqualifiedTradeValidator;

            internal PluginAtomicRegistrySnapshot(object rawGeneration, object publication, AtomicProviderPack[] submitted,
                AtomicCatalogManifestV1 compiled, object compiledFrom, bool hasValidator)
            {
                _rawGeneration = rawGeneration; _publication = publication;
                Submitted = Array.AsReadOnly(submitted); Compiled = compiled;
                CompilationMatchesSubmissions = compiled != null && ReferenceEquals(rawGeneration, compiledFrom);
                HasUnqualifiedTradeValidator = hasValidator;
            }

            internal bool Matches(object rawGeneration, object publication) =>
                ReferenceEquals(_rawGeneration, rawGeneration) && ReferenceEquals(_publication, publication);
        }

        internal enum PluginAtomicRegistryReadState { Current, Changed, UnqualifiedTradeValidator }

        internal PluginAtomicRegistrySnapshot CapturePluginAtomicRegistry()
        {
            lock (_submittedAtomicPacks)
            {
                var publication = _compiledAtomicCatalogPublication;
                return new PluginAtomicRegistrySnapshot(_rawAtomicCatalogGeneration, publication,
                    CopySubmittedAtomicPacksLocked(), publication?.Manifest, publication?.SourceGeneration,
                    PluginHost?.HasUnqualifiedAtomicTradeValidator != false);
            }
        }

        // Read-time consistency fence only. This snapshot is not a lease and
        // must never be treated as permission to execute a transaction later.
        internal PluginAtomicRegistryReadState RecheckPluginAtomicRegistry(PluginAtomicRegistrySnapshot seen)
        {
            lock (_submittedAtomicPacks)
            {
                if (seen == null || !seen.Matches(_rawAtomicCatalogGeneration, _compiledAtomicCatalogPublication))
                    return PluginAtomicRegistryReadState.Changed;
                return seen.HasUnqualifiedTradeValidator || PluginHost?.HasUnqualifiedAtomicTradeValidator != false
                    ? PluginAtomicRegistryReadState.UnqualifiedTradeValidator : PluginAtomicRegistryReadState.Current;
            }
        }

        internal sealed class PluginAtomicCatalogCandidate
        {
            private readonly object _rawGeneration, _publication;
            internal readonly AtomicCatalogManifestV1 Manifest;
            internal readonly int PackCount;

            internal PluginAtomicCatalogCandidate(object rawGeneration, object publication, AtomicCatalogManifestV1 manifest, int packCount)
            { _rawGeneration = rawGeneration; _publication = publication; Manifest = manifest; PackCount = packCount; }

            internal bool Matches(object rawGeneration, object publication) =>
                ReferenceEquals(_rawGeneration, rawGeneration) && ReferenceEquals(_publication, publication);
        }

        // Freeze the same compiler input as before, but without borrowing a
        // mutable entry outside the registry lock. No callbacks run under it.
        internal PluginAtomicCatalogCandidate CompilePluginAtomicCatalogCandidate(string gameBuild, int revision)
        {
            object generation, priorPublication;
            SubmittedAtomicPackEntry[] entries;
            lock (_submittedAtomicPacks)
            {
                generation = _rawAtomicCatalogGeneration;
                priorPublication = _compiledAtomicCatalogPublication;
                entries = _submittedAtomicPacks.ToArray();
            }

            if (entries.Length == 0) return new PluginAtomicCatalogCandidate(generation, priorPublication, null, 0);

            var expected = new AtomicProviderDependency[entries.Length];
            for (int i = 0; i < entries.Length; i++)
                expected[i] = new AtomicProviderDependency(entries[i].ProviderId, entries[i].Pack.Revision);

            var registry = new AtomicCatalogRegistryV1(gameBuild, revision, expected);
            foreach (var entry in entries)
            {
                string sourcePin = AtomicCatalogManifestV1.Hash(
                    Encoding.UTF8.GetBytes("plugin:" + entry.OwnerGuid + "|provider:" + entry.ProviderId + "|rev:" + entry.Pack.Revision));
                registry.ForProvider(entry.ProviderId, sourcePin).Submit(entry.Pack);
            }
            return new PluginAtomicCatalogCandidate(generation, priorPublication, registry.Freeze(), entries.Length);
        }

        internal bool TryPublishPluginAtomicCatalogCandidate(PluginAtomicCatalogCandidate candidate)
        {
            lock (_submittedAtomicPacks)
            {
                // Refuse a stale build on either a new submission or a newer
                // publication, even when provider or catalog revisions repeat.
                if (candidate == null || !candidate.Matches(_rawAtomicCatalogGeneration, _compiledAtomicCatalogPublication))
                    return false;
                _compiledAtomicCatalogPublication = candidate.Manifest == null ? null :
                    new CompiledAtomicCatalogPublication(_rawAtomicCatalogGeneration, candidate.Manifest);
                return true;
            }
        }

        // Previous v4 interface retained. A package's last successfully
        // compiled pin is kept on submission; a raced candidate is not shown.
        internal AtomicCatalogManifestV1 CompileSubmittedPluginAtomicCatalog(string gameBuild = "1.0.5", int revision = 1)
        {
            var candidate = CompilePluginAtomicCatalogCandidate(gameBuild, revision);
            if (!TryPublishPluginAtomicCatalogCandidate(candidate) || candidate.Manifest == null) return null;
            var manifest = candidate.Manifest;
            EmitLog("[AtomicCatalog] Compiled " + candidate.PackCount + " plugin atomic pack(s); pin=" +
                manifest.Pin.Substring(0, Math.Min(12, manifest.Pin.Length)));
            return manifest;
        }
    }
}
