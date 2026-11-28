// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Reflection;

using Prowl.Echo;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

namespace Prowl.Editor.Prefabs;

/// <summary>
/// Addressing and writing the values a prefab instance overrides.
/// <para/>
/// An override path names the object by the identifier of the prefab object it came from, then the
/// component the same way, then the member. Both an instance and the prefab source resolve the same
/// path, because both record where each of their objects came from.
/// </summary>
public static partial class PrefabUtility
{
    private const char PathSeparator = '/';
    private const string GameObjectMarker = "$";

    private const BindingFlags InstanceMembers = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    /// <summary>
    /// A field or property addressed by an override path. GameObject-level overrides name properties
    /// (Enabled) while component overrides name fields, and writing through a property setter is what
    /// keeps side effects like enable/disable propagation working.
    /// </summary>
    private readonly struct Member
    {
        private readonly FieldInfo? _field;
        private readonly PropertyInfo? _property;

        private Member(FieldInfo field) { _field = field; _property = null; }
        private Member(PropertyInfo property) { _field = null; _property = property; }

        public bool IsValid => _field != null || _property != null;
        public Type MemberType => _field?.FieldType ?? _property!.PropertyType;
        public object? GetValue(object target) => _field != null ? _field.GetValue(target) : _property!.GetValue(target);

        public void SetValue(object target, object? value)
        {
            if (_field != null) _field.SetValue(target, value);
            else if (_property!.CanWrite) _property.SetValue(target, value);
            else throw new InvalidOperationException($"Property '{_property.Name}' is read-only and cannot be overridden.");
        }

        public static Member Find(object target, string name)
        {
            FieldInfo? field = target.GetType().GetField(name, InstanceMembers);
            if (field != null) return new Member(field);

            PropertyInfo? property = target.GetType().GetProperty(name, InstanceMembers);
            return property != null ? new Member(property) : default;
        }
    }

    private static bool TraverseToParent(object target, string[] parts, out object parent)
    {
        parent = target;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            var member = Member.Find(parent, parts[i]);
            if (!member.IsValid) return false;

            object? next = member.GetValue(parent);
            if (next == null) return false;

            parent = next;
        }
        return true;
    }

    private static Member GetMemberByPath(object target, string memberPath)
    {
        string[] parts = memberPath.Split('.');
        if (!TraverseToParent(target, parts, out object? parent)) return default;
        return Member.Find(parent, parts[^1]);
    }

    /// <summary>
    /// Resolve a path against a tree, giving the object holding the member and the remaining member
    /// path.
    /// </summary>
    private static void ParseOverridePath(GameObject root, string path, out object? target, out string memberPath)
    {
        target = null;
        memberPath = "";

        string[] parts = path.Split(PathSeparator, 3);
        if (parts.Length != 3) return;
        if (!Guid.TryParse(parts[0], out Guid goSourceId)) return;

        GameObject? go = FindBySourceIdentifier(root, goSourceId, root.PrefabAssetId);
        if (go.IsNotValid()) return;

        memberPath = parts[2];

        if (parts[1] == GameObjectMarker)
        {
            target = go;
            return;
        }

        if (!Guid.TryParse(parts[1], out Guid componentSourceId)) return;

        foreach (Component component in go.GetComponents<Component>())
        {
            if (component.SourceIdentifier != componentSourceId) continue;

            target = component;
            return;
        }
    }

    /// <summary>
    /// The object within one prefab instance that came from a given source object. The search stops at
    /// nested instances of other prefabs, which own their objects and their own overrides.
    /// </summary>
    private static GameObject? FindBySourceIdentifier(GameObject root, Guid sourceId, Guid boundaryPrefabId)
    {
        if (root.SourceIdentifier == sourceId) return root;

        foreach (GameObject child in root.Children)
        {
            if (IsSeparateInstance(child, boundaryPrefabId)) continue;

            GameObject? found = FindBySourceIdentifier(child, sourceId, boundaryPrefabId);
            if (found.IsValid()) return found;
        }

        return null;
    }

    /// <summary>Writes one override value, leaving the enabled state it may change for the caller to recompute.</summary>
    private static void ApplyFieldValue(object target, string memberPath, EchoObject value, Scene? resolveIn)
    {
        string[] parts = memberPath.Split('.');
        if (!TraverseToParent(target, parts, out object? parent)) return;

        var member = Member.Find(parent, parts[^1]);
        if (!member.IsValid) return;

        // An override value is serialized detached from any scene graph, so Echo cannot tell a reference
        // to another scene object from content to copy. Keyed by identifier, it re-links to the live
        // object, in the scene the instance belongs to rather than whichever happens to be open.
        object? deserialized = Serializer.Deserialize(value, member.MemberType,
            resolveIn.IsNotValid() && s_refreshingContent != null
                ? SceneReferenceResolver.ContextForLinking(s_refreshingContent)
                : SceneReferenceResolver.ContextForLinking(resolveIn));

        // Null is a valid override for a reference field. Only skip it where the member cannot hold
        // null, which means deserialization failed rather than the value being null.
        bool allowsNull = !member.MemberType.IsValueType || Nullable.GetUnderlyingType(member.MemberType) != null;
        if (deserialized == null && !allowsNull) return;

        if (parent is GameObject go && parts[^1] == nameof(GameObject.Enabled) && deserialized is bool enabled)
            go.SetEnabledWithoutRecompute(enabled);
        else member.SetValue(parent, deserialized);
    }

    /// <summary>Write a set of overrides onto an instance tree, leaving its enabled state for the caller to recompute once they all have landed.</summary>
    private static void ApplyPropertyOverridesToInstance(GameObject root, List<PropertyOverride> overrides)
    {
        // Collected rather than validated per member, so a component with several overridden members
        // rebuilds its derived state once, after all of them have been written.
        var touched = new HashSet<Component>();

        // Not Scene.Current: a build brings a scene it read off disk up to date, and that is not the
        // scene that happens to be open.
        Scene? resolveIn = root.Scene;

        foreach (PropertyOverride ov in overrides)
        {
            try
            {
                ParseOverridePath(root, ov.Path, out object? target, out string memberPath);
                if (target == null || string.IsNullOrEmpty(memberPath))
                {
                    // Once per path: every instance of the prefab reports the same broken path.
                    Runtime.Debug.LogWarningOnce($"prefab.path.{ov.Path}",
                        $"[Prefab] Override path '{ov.Path}' no longer resolves on the instance; skipping.");
                    continue;
                }

                // Checked before writing, so a path that now points at a different component type does
                // not silently land on the wrong member.
                if (!GetMemberByPath(target, memberPath).IsValid)
                {
                    Runtime.Debug.LogWarningOnce($"prefab.member.{ov.Path}",
                        $"[Prefab] Override '{ov.Path}' has no matching field on the current instance; skipping.");
                    continue;
                }

                ApplyFieldValue(target, memberPath, ov.Value, resolveIn);
                if (target is Component behaviour)
                    touched.Add(behaviour);
            }
            catch (Exception ex)
            {
                Runtime.Debug.LogWarning($"[Prefab] Failed to apply override '{ov.Path}': {ex.Message}");
            }
        }

        // An override writes fields directly, so components deriving state from them would otherwise
        // keep whatever the prefab source had until something else happened to touch them.
        foreach (Component behaviour in touched)
        {
            try
            {
                behaviour.OnValidate();
            }
            catch (Exception ex)
            {
                Runtime.Debug.LogWarning($"[Prefab] OnValidate threw on {behaviour.GetType().Name}: {ex.Message}");
            }
        }
    }
}
