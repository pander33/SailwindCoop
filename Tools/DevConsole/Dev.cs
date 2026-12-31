using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace SailwindCoop.DevConsole
{
    /// <summary>
    /// Helpers available to every snippet as <c>Dev.*</c>. Reflection reaches private members, so a
    /// snippet can read what the decompile shows without a rebuild.
    /// </summary>
    public static class Dev
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public |
                                         BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;

        /// <summary>Values kept between snippets (each snippet is its own assembly). Cleared by POST /reset.</summary>
        public static readonly Dictionary<string, object> Vars = new Dictionary<string, object>();

        /// <summary>Adds a line to the "out" field of the response.</summary>
        public static void Print(object value) => SnippetOutput.Write(value == null ? "null" : value.ToString());

        public static T One<T>() where T : UnityEngine.Object => UnityEngine.Object.FindObjectOfType<T>();
        public static T[] All<T>() where T : UnityEngine.Object => UnityEngine.Object.FindObjectsOfType<T>();
        /// <summary>Like <see cref="All{T}"/> but also inactive objects (and prefabs/assets).</summary>
        public static T[] AllLoaded<T>() where T : UnityEngine.Object => Resources.FindObjectsOfTypeAll<T>();

        /// <summary>Finds a type by short or full name in every loaded assembly.</summary>
        public static Type Type(string name)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = assembly.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types; }
                foreach (var type in types)
                    if (type != null && (type.FullName == name || type.Name == name)) return type;
            }
            return null;
        }

        private static BindingFlags MemberFlags(object target) =>
            ((target is Type) ? BindingFlags.Static : (BindingFlags.Instance | BindingFlags.Static)) |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static PropertyInfo FindProperty(Type type, string name, BindingFlags flags)
        {
            foreach (var p in type.GetProperties(flags))
                if (p.Name == name && p.GetIndexParameters().Length == 0)
                    return p;
            return null;
        }

        /// <summary>Reads a field or property by name, private or not. Pass a <see cref="System.Type"/>
        /// as <paramref name="target"/> for a static member.</summary>
        public static object Get(object target, string name)
        {
            BindingFlags flags = MemberFlags(target);
            for (Type type = TypeOf(target); type != null; type = type.BaseType)
            {
                var field = type.GetField(name, flags);
                if (field != null) return field.GetValue(field.IsStatic ? null : target);
                var property = FindProperty(type, name, flags);
                var getter = property?.GetGetMethod(true);
                if (getter != null)
                    return property.GetValue(getter.IsStatic ? null : target, null);
            }
            throw new MissingMemberException(TypeOf(target).Name, name);
        }

        /// <summary>Typed wrapper around <see cref="Get(object, string)"/>.</summary>
        public static T Get<T>(object target, string name) => (T)Get(target, name);

        /// <summary>Attempts to read a field or readable property by name without throwing when missing.</summary>
        public static bool TryGet(object target, string name, out object value)
        {
            if (target == null) { value = null; return false; }
            BindingFlags flags = MemberFlags(target);
            for (Type type = TypeOf(target); type != null; type = type.BaseType)
            {
                var field = type.GetField(name, flags);
                if (field != null) { value = field.GetValue(field.IsStatic ? null : target); return true; }
                var property = FindProperty(type, name, flags);
                var getter = property?.GetGetMethod(true);
                if (getter != null)
                {
                    value = property.GetValue(getter.IsStatic ? null : target, null);
                    return true;
                }
            }
            value = null;
            return false;
        }

        public static void Set(object target, string name, object value)
        {
            BindingFlags flags = MemberFlags(target);
            for (Type type = TypeOf(target); type != null; type = type.BaseType)
            {
                var field = type.GetField(name, flags);
                if (field != null) { field.SetValue(field.IsStatic ? null : target, value); return; }
                var property = FindProperty(type, name, flags);
                var setter = property?.GetSetMethod(true);
                if (setter != null)
                { property.SetValue(setter.IsStatic ? null : target, value, null); return; }
            }
            throw new MissingMemberException(TypeOf(target).Name, name);
        }

        /// <summary>Calls a method by name. Optional parameters may be left out; an exact match goes first.</summary>
        public static object Call(object target, string name, params object[] args)
        {
            BindingFlags flags = MemberFlags(target);
            int given = args?.Length ?? 0;
            MethodInfo best = null;
            for (Type type = TypeOf(target); type != null; type = type.BaseType)
                foreach (var method in type.GetMethods(flags))
                {
                    if (method.Name != name) continue;
                    var parameters = method.GetParameters();
                    if (parameters.Length == given) return method.Invoke(method.IsStatic ? null : target, args);
                    if (best == null && parameters.Length > given && parameters[given].IsOptional) best = method;
                }
            if (best == null) throw new MissingMethodException(TypeOf(target).Name, name);
            var all = best.GetParameters();
            var full = new object[all.Length];
            for (int i = 0; i < all.Length; i++) full[i] = i < given ? args[i] : all[i].DefaultValue;
            object result = best.Invoke(best.IsStatic ? null : target, full);
            if (given > 0) Array.Copy(full, args, given); // ref and out values, as in the exact match
            return result;
        }

        /// <summary>Every instance field of the object, inherited private ones included.</summary>
        public static Dictionary<string, object> Dump(object target)
        {
            var fields = new Dictionary<string, object>();
            for (Type type = target.GetType(); type != null && type != typeof(object); type = type.BaseType)
                foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public |
                                                     BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (fields.ContainsKey(field.Name)) continue;
                    try { fields[field.Name] = field.GetValue(target); }
                    catch (Exception e) { fields[field.Name] = "<" + e.Message + ">"; }
                }
            return fields;
        }

        public static string Path(Component component) => component != null ? Path(component.transform) : null;
        public static string Path(GameObject gameObject) => gameObject != null ? Path(gameObject.transform) : null;
        public static string Path(Transform transform)
        {
            if (transform == null) return null;
            string path = transform.name;
            for (var parent = transform.parent; parent != null; parent = parent.parent) path = parent.name + "/" + path;
            return path;
        }

        /// <summary>Reads the local player's needs and sets any supplied bar values (0–100).</summary>
        public static Dictionary<string, float> Needs(float? food = null, float? sleep = null, float? water = null)
        {
            if (!GameState.playing || PlayerNeeds.instance == null)
                throw new InvalidOperationException("Load a game before reading or changing player needs.");

            ValidateNeed(food, nameof(food));
            ValidateNeed(sleep, nameof(sleep));
            ValidateNeed(water, nameof(water));

            if (food.HasValue) PlayerNeeds.food = food.Value;
            if (sleep.HasValue) PlayerNeeds.sleep = sleep.Value;
            if (water.HasValue) PlayerNeeds.water = water.Value;

            return new Dictionary<string, float>
            {
                { "food", PlayerNeeds.food },
                { "sleep", PlayerNeeds.sleep },
                { "water", PlayerNeeds.water },
            };
        }

        private static void ValidateNeed(float? value, string name)
        {
            if (value.HasValue && !(value.Value >= 0f && value.Value <= 100f))
                throw new ArgumentOutOfRangeException(name, value.Value, "Use a value from 0 to 100.");
        }

        /// <summary>One row per ShipItem with a save identity: what the save and the item caches see.</summary>
        public static List<Dictionary<string, object>> Items()
        {
            var rows = new List<Dictionary<string, object>>();
            foreach (var item in All<ShipItem>())
            {
                var saveable = item.GetComponent<SaveablePrefab>();
                if (saveable == null) continue;
                var collider = item.GetComponent<Collider>();
                rows.Add(new Dictionary<string, object>
                {
                    { "name", item.name },
                    { "instanceId", saveable.instanceId },
                    { "prefabIndex", saveable.prefabIndex },
                    { "parentObject", saveable.GetParentObject() },
                    { "parent", item.transform.parent != null ? item.transform.parent.name : null },
                    { "sold", item.sold },
                    { "held", item.held != null },
                    { "collider", collider != null && collider.enabled },
                    { "position", item.transform.position },
                });
            }
            return rows;
        }

        private static Type TypeOf(object target)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));
            return target as Type ?? target.GetType();
        }

        internal static string Describe(object value)
        {
            if (value is UnityEngine.Object unityObject)
            {
                if (unityObject == null) return "<destroyed " + value.GetType().Name + ">";
                var transform = value is Component c ? c.transform : value is GameObject g ? g.transform : null;
                return value.GetType().Name + " '" + unityObject.name + "'" + (transform != null ? " " + Path(transform) : "");
            }
            if (value is Vector3 v3) return "(" + v3.x.ToString("F3") + ", " + v3.y.ToString("F3") + ", " + v3.z.ToString("F3") + ")";
            if (value is Vector2 v2) return "(" + v2.x.ToString("F3") + ", " + v2.y.ToString("F3") + ")";
            if (value is Quaternion q) return "euler" + Describe(q.eulerAngles);
            return null;
        }
    }
}
