using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Where Postal Expansion keeps its registered and anonymous letters. Up to 1.1.5 each kind has its own
    /// definition class and registry; 1.1.9 has one definition class and one table with a list per kind.
    /// </summary>
    internal sealed class PostalLetterLayout
    {
        private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        internal Type RegisteredDefinition { get; private set; }
        internal Type AnonymousDefinition { get; private set; }
        private PropertyInfo _registered, _anonymous;

        /// <summary>Returns null and names what is absent when neither layout is complete.</summary>
        internal static PostalLetterLayout Resolve(Func<string, Type> find, ICollection<string> missing)
        {
            Type registry = find("RegisteredLetterMissionRegistry");
            if (registry != null)
                return Create(find, missing, "RegisteredLetterMissionDefinition", "AnonymousLetterMissionDefinition",
                    "RegisteredLetterMissionRegistry", "All", "AnonymousLetterMissionRegistry", "All");
            return Create(find, missing, "LetterMissionDefinition", "LetterMissionDefinition",
                "LetterMissionDefinitions", "Registered", "LetterMissionDefinitions", "Anonymous");
        }

        private static PostalLetterLayout Create(Func<string, Type> find, ICollection<string> missing,
            string registeredType, string anonymousType, string registeredOwner, string registeredList,
            string anonymousOwner, string anonymousList)
        {
            int before = missing.Count;
            Type Need(string name)
            {
                var type = find(name);
                if (type == null) missing.Add(name);
                return type;
            }
            PropertyInfo List(string owner, string name)
            {
                var property = find(owner)?.GetProperty(name, Static);
                if (property == null || !typeof(IEnumerable).IsAssignableFrom(property.PropertyType))
                {
                    missing.Add(owner + "." + name);
                    return null;
                }
                return property;
            }
            var layout = new PostalLetterLayout
            {
                RegisteredDefinition = Need(registeredType),
                AnonymousDefinition = Need(anonymousType),
                _registered = List(registeredOwner, registeredList),
                _anonymous = List(anonymousOwner, anonymousList),
            };
            return missing.Count == before ? layout : null;
        }

        internal object Find(bool anonymous, string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (!((anonymous ? _anonymous : _registered).GetValue(null, null) is IEnumerable list)) return null;
            foreach (var definition in list)
                if (definition != null && IdOf(definition) == id) return definition;
            return null;
        }

        internal static string IdOf(object definition) =>
            definition?.GetType().GetProperty("Id", Instance)?.GetValue(definition, null) as string ?? "";
    }

    /// <summary>
    /// The region picked on this player's own board also filters the lists the mod builds for anyone else.
    /// Lift it while building a crewmate's board or looking up the offer they took, then put it back.
    /// </summary>
    internal sealed class PostalRegionChoice
    {
        private const int EveryRegion = -1;
        private readonly FieldInfo _region;
        private readonly MethodInfo _changed;

        private PostalRegionChoice(FieldInfo region, MethodInfo changed)
        {
            _region = region;
            _changed = changed;
        }

        /// <summary>Returns null when the mod has no such filter. <paramref name="changed"/> drops lists it cached.</summary>
        internal static PostalRegionChoice Create(Type owner, string region, string changed = null)
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var field = owner?.GetField(region, flags);
            var method = changed != null ? owner?.GetMethod(changed, flags, null, Type.EmptyTypes, null) : null;
            return field?.FieldType != typeof(int) || (changed != null && method == null)
                ? null : new PostalRegionChoice(field, method);
        }

        internal static T Lifted<T>(IList<PostalRegionChoice> choices, Func<T> build)
        {
            var before = new int[choices.Count];
            for (int i = 0; i < before.Length; i++) before[i] = (int)choices[i]._region.GetValue(null);
            try
            {
                for (int i = 0; i < before.Length; i++) choices[i].Set(before[i], EveryRegion);
                return build();
            }
            finally
            {
                for (int i = 0; i < before.Length; i++) choices[i].Set(EveryRegion, before[i]);
            }
        }

        private void Set(int from, int to)
        {
            if (from == to) return;
            _region.SetValue(null, to);
            _changed?.Invoke(null, null);
        }
    }
}
