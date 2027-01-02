using System;
using System.Collections.Generic;
using System.Reflection;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Pure, Unity-free state tracker for per-patch observation of <c>PrefabsDirectory</c> writes.
    /// Tracks nested patch execution frames so outer patches do not overwrite slots claimed by
    /// inner patches, rejects null baselines when the directory was unavailable on entry, and
    /// demotes shared patch methods registered by multiple distinct owners to ambiguous.
    /// </summary>
    internal sealed class PrefabPatchObserverState<TMethod, TTemplate>
        where TMethod : class
        where TTemplate : class
    {
        internal sealed class Frame
        {
            internal readonly Dictionary<int, TTemplate> Baseline;
            internal readonly object Directory;
            internal bool Ambiguous;

            internal Frame(Dictionary<int, TTemplate> baseline, object directory)
            {
                Baseline = baseline;
                Directory = directory;
            }
        }

        private sealed class ObservedSlotOwner
        {
            internal string OwnerGuid;
            internal TTemplate Template;
        }

        private readonly Func<TTemplate, bool> _isAlive;
        private readonly Func<TTemplate, TTemplate, bool> _sameTemplate;
        private readonly Dictionary<int, ObservedSlotOwner> _observedSlotOwners =
            new Dictionary<int, ObservedSlotOwner>();
        private readonly Dictionary<TMethod, string> _methodOwners =
            new Dictionary<TMethod, string>();
        private readonly List<Frame> _activeFrames = new List<Frame>();

        internal PrefabPatchObserverState(
            Func<TTemplate, bool> isAlive,
            Func<TTemplate, TTemplate, bool> sameTemplate)
        {
            _isAlive = isAlive ?? (t => t != null);
            _sameTemplate = sameTemplate ?? ReferenceEquals;
        }

        /// <summary>
        /// Registers or updates the owner of a patch method.
        /// If the same method is registered under two different owners, its owner is cleared
        /// to <c>""</c> (ambiguous) so writes through that shared method are not misattributed.
        /// Returns <c>true</c> if this method was newly added to the registry.
        /// </summary>
        internal bool RegisterMethodOwner(TMethod method, string ownerGuid)
        {
            if (method == null) return false;
            string trimmed = ownerGuid?.Trim() ?? "";
            if (_methodOwners.TryGetValue(method, out string existing))
            {
                if (!string.IsNullOrEmpty(existing) &&
                    !string.Equals(existing, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    _methodOwners[method] = "";
                }
                return false;
            }
            _methodOwners[method] = trimmed;
            return true;
        }

        internal string MethodOwner(TMethod method) =>
            method != null && _methodOwners.TryGetValue(method, out string owner) ? owner : null;

        // null = no observation for this template; "" = an observed write with no reliable owner.
        internal string ObservedOwner(int id, TTemplate template)
        {
            if (!_isAlive(template)) return null;
            return _observedSlotOwners.TryGetValue(id, out var row) &&
                   _isAlive(row.Template) &&
                   _sameTemplate(row.Template, template)
                ? row.OwnerGuid
                : null;
        }

        internal void SetObservedOwner(int id, TTemplate template, string ownerGuid)
        {
            if (id <= 0 || id > ushort.MaxValue || !_isAlive(template) || ownerGuid == null)
                return;
            _observedSlotOwners[id] = new ObservedSlotOwner
            {
                OwnerGuid = ownerGuid.Trim(),
                Template = template,
            };
        }

        // A runtime value in an object/state parameter is not evidence of a directory argument.
        internal static TDirectory ResolveDirectory<TDirectory>(MethodBase method, object[] args,
            TDirectory singleton, Func<TDirectory, bool> isCurrent) where TDirectory : class
        {
            var parameters = method.GetParameters();
            for (int i = 0; i < parameters.Length; i++)
            {
                var type = parameters[i].ParameterType;
                if ((type.IsByRef ? type.GetElementType() : type) != typeof(TDirectory)) continue;
                return !parameters[i].IsOut && args != null && i < args.Length ? args[i] as TDirectory : null;
            }
            return isCurrent(singleton) ? singleton : null;
        }

        internal void MarkActiveFramesAmbiguous()
        {
            foreach (var active in _activeFrames) active.Ambiguous = true;
        }

        /// <summary>
        /// Captures the pre-patch non-vanilla slot baseline and pushes an active frame.
        /// When <paramref name="directoryPresent"/> is <c>false</c>, returns <c>null</c> without
        /// pushing a frame so <see cref="EndFrame"/> will not assume an empty baseline.
        /// </summary>
        internal Frame BeginFrame(TTemplate[] directory, bool directoryPresent, Func<int, bool> isVanilla,
            object instance = null)
        {
            if (!directoryPresent) return null;
            var baseline = new Dictionary<int, TTemplate>();
            if (directory != null)
            {
                for (int i = 1; i < directory.Length && i <= ushort.MaxValue; i++)
                {
                    if (isVanilla != null && isVanilla(i)) continue;
                    var template = directory[i];
                    if (_isAlive(template)) baseline[i] = template;
                }
            }
            var frame = new Frame(baseline, instance);
            _activeFrames.Add(frame);
            return frame;
        }

        internal void EndFrame(Frame frame, TMethod method, TTemplate[] directory, Func<int, bool> isVanilla)
        {
            if (frame == null) return;
            try
            {
                if (directory == null)
                {
                    MarkActiveFramesAmbiguous();
                    return;
                }
                string ownerGuid = frame.Ambiguous ? "" : MethodOwner(method) ?? "";
                for (int i = 1; i < directory.Length && i <= ushort.MaxValue; i++)
                {
                    if (isVanilla != null && isVanilla(i)) continue;
                    var template = directory[i];
                    if (!_isAlive(template)) continue;
                    if (frame.Baseline.TryGetValue(i, out var prev) &&
                        _isAlive(prev) &&
                        _sameTemplate(prev, template))
                        continue;

                    SetObservedOwner(i, template, ownerGuid);

                    for (int f = 0; f < _activeFrames.Count; f++)
                    {
                        var active = _activeFrames[f];
                        if (!ReferenceEquals(active, frame) && ReferenceEquals(active.Directory, frame.Directory))
                            active.Baseline[i] = template;
                    }
                }
            }
            catch
            {
                MarkActiveFramesAmbiguous();
                throw;
            }
            finally
            {
                for (int i = _activeFrames.Count - 1; i >= 0; i--)
                {
                    if (ReferenceEquals(_activeFrames[i], frame))
                    {
                        _activeFrames.RemoveAt(i);
                        break;
                    }
                }
            }
        }
    }
}
