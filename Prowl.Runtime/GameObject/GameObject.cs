// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using Prowl.Echo;
using Prowl.Ember;
using Prowl.Runtime.Resources;
using Prowl.Runtime.Tasks;
using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>
/// The Base Class for all Object/Entities in a Scene.
/// Holds a collection of Components that contain the logic for this Object/Entity
/// </summary>
public partial class GameObject : EngineObject, ISerializable
{
    #region Private Fields/Properties

    // The hot reload walk migrates this list in place; a removed-type component becomes null and is cleaned up
    // in OnHotReload.
    internal List<Component> _components = [];
    // Type-keyed lookup - skipped by the walk (its keys reference old types) and rebuilt in OnHotReload.
    [ReloadIgnore, NotHeld] private Dictionary<Type, List<Component>> _componentCache = [];

    private Guid _identifier = Guid.NewGuid();

    // The identifier stored in the data this object was last loaded from. A scene load restores it.
    internal Guid LoadedIdentifier { get; private set; }

    private bool _static = false;

    private bool _enabled = true;
    private bool _enabledInHierarchy = true;

    // We don't serialize parent, since if we want to serialize X object who is a child to Y object, we don't want to serialize Y object as well.
    // The parent is reconstructed when the object is deserialized for all children.
    private GameObject? _parent;

    [SerializeField]
    private Transform _transform = new();

    [SerializeIgnore]
    private WeakReference<Scene> _scene;

    // Bumped on this object and its ancestors whenever children, components, or sibling order change.
    private uint _subtreeVersion;

    /// <summary>Counter incremented on this object and its ancestors when the subtree structure changes.</summary>
    public uint SubtreeVersion => _subtreeVersion;

    internal void MarkSubtreeChanged()
    {
        for (GameObject? cur = this; cur.IsValid(); cur = cur._parent)
            cur._subtreeVersion++;
    }

    // Everything tying this object to a prefab, or null for the ordinary case. One reference rather
    // than a copy of each value on every GameObject in the scene.
    private PrefabLink? _prefabLink;

    #endregion

    #region Public Fields/Properties

    /// <summary> The Tag Index of this GameObject </summary>
    public int TagIndex;

    private int _layerIndex;

    /// <summary> The Layer Index of this GameObject </summary>
    public int LayerIndex
    {
        get => _layerIndex;
        set
        {
            if (_layerIndex == value) return;
            _layerIndex = value;

            // A rigidbody carries its layer into the physics world, so it has to pick the change up.
            if (TryGetComponent(out Rigidbody3D body)) body.QueueSync();
            WakeColliders();
            WakeRendering();
        }
    }

    /// <summary> The Hide Flags of this GameObject, Used to hide the GameObject from a variety of places like Serializing, Inspector or Hierarchy </summary>
    public HideFlags HideFlags
    {
        get => _hideFlags;
        set
        {
            if (value == _hideFlags) return;
            bool sceneViewChanged = ((value ^ _hideFlags) & HideFlags.HiddenInSceneView) != 0;
            _hideFlags = value;
            Camera.MainCameraChanged();
            // Renderers carry the scene view flag of every parent, so the whole subtree draws again.
            if (sceneViewChanged) WakeRenderingTree();
        }
    }

    private HideFlags _hideFlags = HideFlags.None;

    /// <summary>Whether this GameObject or one of its parents has any of <paramref name="flags"/>.</summary>
    public bool HasHideFlagsInHierarchy(HideFlags flags)
    {
        for (GameObject? go = this; go.IsValid(); go = go.Parent)
            if ((go._hideFlags & flags) != 0) return true;
        return false;
    }

    /// <summary>Whether the scene view leaves this object out: its section is hidden there, or it or a parent is.</summary>
    public bool IsHiddenInSceneView => Section is { HiddenInSceneView: true } || HasHideFlagsInHierarchy(HideFlags.HiddenInSceneView);

    /// <summary> Gets whether or not this gameobject is enabled explicitly </summary>
    public bool Enabled
    {
        get => _enabled;
        set { if (value != _enabled) { SetEnabled(value); } }
    }

    /// <summary> Gets whether this gameobject is enabled in the hierarchy, so if its parent is disabled this will return false </summary>
    public bool EnabledInHierarchy => _enabledInHierarchy;

    /// <summary> The Tag of this GameObject </summary>
    public string Tag
    {
        get => TagLayerManager.GetTag(TagIndex);
        set => TagIndex = TagLayerManager.GetTagIndex(value);
    }

    /// <summary> The Layer of this GameObject </summary>
    public string Layer
    {
        get => TagLayerManager.GetLayer(LayerIndex);
        set => LayerIndex = Math.Max(0, TagLayerManager.GetLayerIndex(value));
    }

    /// <summary>
    /// The Static flag of this GameObject, for static batching and baked lighting.
    /// </summary>
    public bool IsStatic
    {
        get => _static;
        set
        {
            if (_static == value) return;
            _static = value;
            WakeRendering();
        }
    }

    /// <summary>Syncs this object's renderers and lights again next frame.</summary>
    internal void WakeRendering()
    {
        Scene? scene = Scene;
        if (!scene.IsValid() || scene.IsDisposed) return;
        foreach (Component component in _components)
            if (component is Rendering.IRenderSync member) scene.Rendering.Refresh(member);
    }

    /// <summary>Syncs this object's and every descendant's renderers and lights again next frame.</summary>
    internal void WakeRenderingTree()
    {
        if (Scene.IsNotValid() || Scene.IsDisposed) return;
        WakeRendering();
        foreach (GameObject child in Children) child.WakeRenderingTree();
    }

    /// <summary>Has the physics world check this object's colliders before its next step.</summary>
    internal void WakeColliders()
    {
        foreach (Component component in _components)
            if (component is Collider collider) collider.QueueCheck();
    }

    /// <summary> The Identifier of this GameObject </summary>
    public Guid Identifier => _identifier;

    /// <summary>Set the identifier. Used by Scene to restore stable identities after deserialization.</summary>
    internal void SetIdentifier(Guid id)
    {
        _identifier = id;
        IndexIdentifier(this, id);
    }

    // The world whose section tree holds this object, whether it has joined that world yet or not
    private Scene? TreeWorld()
    {
        GameObject root = this;
        while (!ReferenceEquals(root._parent, null)) root = root._parent;
        return root._section?.Instance;
    }

    /// <summary>Lists this object's identifier or one of its components' in the index of the world its tree is in.</summary>
    internal void IndexIdentifier(EngineObject holder, Guid identifier)
    {
        Scene? world = TreeWorld();
        if (world.IsValid()) world!.IndexIdentifier(holder, identifier);
    }

    private void IndexTree()
    {
        Scene? world = TreeWorld();
        if (world.IsValid()) world!.IndexTree(this);
    }


    /// <summary> The Parent of this GameObject, Can be null </summary>
    public GameObject? Parent => _parent;

    private protected override bool DestroyQueuedByOwner => _parent.IsValid() && _parent.IsDestroyQueued;

    /// <summary> A List of all children of this GameObject </summary>
    public List<GameObject> Children = [];

    public int ChildCount => Children.Count;


    /// <summary>
    /// The GameObjects parent <see cref="Prowl.Runtime.Resources.Scene"/>. Each GameObject can belong to
    /// exactly one Scene, or no Scene at all. To add or remove GameObjects to / from a Scene, use the <see cref="Prowl.Runtime.Resources.Scene.Add(GameObject, SceneSection?)"/> and
    /// <see cref="Prowl.Runtime.Resources.Scene.Remove(GameObject)"/> methods.
    /// </summary>
    public Scene? Scene
    {
        get => _scene != null && _scene.TryGetTarget(out Scene? scene) ? scene : null;
        internal set => _scene = ReferenceEquals(value, null) ? null : value._self;
    }

    // The section a root is in while in a world. Children are in their root's.
    internal SceneSection? _section;

    // The component an owned helper root belongs to, whose section it follows.
    internal Component? _owner;

    /// <summary>Whether this object is in a world.</summary>
    public bool IsInWorld => Scene.IsValid();

    /// <summary>The section this object is in, its root's, or null when it is in no world.</summary>
    public SceneSection? Section
    {
        get
        {
            if (Scene.IsNotValid()) return null;
            GameObject root = this;
            while (root.Parent.IsValid()) root = root.Parent!;
            return root._section;
        }
    }

    /// <summary>
    /// Whether this root survives loads, in its world's persistent section. Setting it moves the root and its owned
    /// roots there, or back into the active section. Roots only, and only in a game world. Read on a child it answers
    /// for its root.
    /// </summary>
    public bool Persistent
    {
        get => Section is { IsPersistent: true };
        set
        {
            if (Parent.IsValid()) throw new InvalidOperationException($"'{Name}' is not a root, and only a whole tree can be persistent.");
            Scene world = Scene.IsValid() ? Scene! : throw new InvalidOperationException($"'{Name}' is in no world.");
            if (world.Mode != SceneMode.Game) throw new InvalidOperationException("Only a game world has persistent objects.");
            if (Persistent == value) return;
            MoveTo(value ? world.Persistent : world.ActiveSection);
        }
    }

    /// <summary>
    /// The index of this object among its siblings: its parent's children, or for a root its section's roots. Setting
    /// it moves the object there.
    /// </summary>
    public int SiblingIndex
    {
        get
        {
            if (Parent.IsValid()) return Parent!.Children.IndexOf(this);
            return Section is { } section ? section.LiveRoots.ToList().IndexOf(this) : -1;
        }
        set => SetSiblingIndex(value);
    }

    /// <summary>
    /// Moves this root, its children and its owned roots into another section of its world. An object whose identifier
    /// the section already holds gets a fresh one.
    /// </summary>
    public void MoveTo(SceneSection section)
    {
        MainThreadContext.AssertOwner(this);
        if (Parent.IsValid()) throw new InvalidOperationException($"'{Name}' is not a root. Move its root, or parent it into the section.");
        if (!section.IsLoaded) throw new InvalidOperationException($"'{section.Name}' has been unloaded.");
        if (section.IsPersistent && section.Instance.Mode != SceneMode.Game)
            throw new InvalidOperationException("Only a game world has persistent objects.");

        if (!ReferenceEquals(Scene, section.Instance))
        {
            MoveToWorld(section.Instance, section);
            return;
        }
        if (ReferenceEquals(_section, section)) return;

        SceneSection? previous = _section;
        GiveFreshIdentifiersAgainst(section);
        section.Instance.JoinSection(this, section);
        if (previous != null) NotifySectionChanged(previous);

        foreach (GameObject owned in OwnedRoots())
            owned.MoveTo(section);
    }

    /// <summary>Moves this root, its children and its owned roots into another world's active section, with the full lifecycle on the way.</summary>
    public void MoveTo(Scene world) => MoveTo(world.ActiveSection);

    private void MoveToWorld(Scene world, SceneSection section)
    {
        List<GameObject> owned = [.. OwnedRoots()];
        Scene? from = Scene;
        GiveFreshIdentifiersAgainst(section);
        if (from.IsValid()) from!.Remove(this);
        world.Add(this, section);
        foreach (GameObject root in owned)
            root.MoveTo(section);
    }

    // Tells every component of this tree that it now lives in another section of the same world.
    private void NotifySectionChanged(SceneSection previous)
    {
        using Scene.SceneScope active = Resources.Scene.Enter(Scene!);
        foreach (Component comp in GetComponentsInChildren<Component>(includeInactive: true).ToList())
        {
            if (comp.IsDisposed) continue;
            try { comp.OnSectionChanged(previous); }
            catch (Exception ex) { Debug.LogException($"[{comp.GameObject.Name}/{comp.GetType().Name}] OnSectionChanged() threw", ex); }
        }
    }

    // The helper roots owned by components of this tree, like a ragdoll's puppet. A list, so moving them is safe.
    internal List<GameObject> OwnedRoots()
    {
        List<GameObject> owned = [];
        Scene? world = Scene;
        if (world.IsNotValid()) return owned;
        foreach (GameObject root in world!.Roots)
            if (root._owner is { IsDisposed: false } owner && owner.GameObject.IsValid() && IsChildOrSameTransform(owner.GameObject, this) && !ReferenceEquals(root, this))
                owned.Add(root);
        return owned;
    }

    // Kept between calls, so joining a section makes no garbage however much the section holds.
    [ThreadStatic] private static HashSet<Guid>? s_arriving, s_taken;

    // A set that once held a very large tree is dropped: it would keep that memory, and clearing it costs its capacity.
    private const int MostIdentifiersKept = 1024;

    // An object moving into a section that already holds its identifier gets a fresh one, so identifiers stay unique per section.
    private void GiveFreshIdentifiersAgainst(SceneSection section)
    {
        // Taken out while in use, so a call from inside this one gets sets of its own.
        HashSet<Guid> arriving = s_arriving ?? [], taken = s_taken ?? [];
        s_arriving = s_taken = null;

        Gather(this);
        Scene.FindIdentifiersIn(section, arriving, taken);
        if (taken.Count > 0) Renew(this);

        if (arriving.Count > MostIdentifiersKept) return;
        arriving.Clear();
        taken.Clear();
        (s_arriving, s_taken) = (arriving, taken);

        void Gather(GameObject go)
        {
            arriving.Add(go.Identifier);
            foreach (Component component in go._components)
                arriving.Add(component.Identifier);
            foreach (GameObject child in go.Children)
                Gather(child);
        }

        void Renew(GameObject go)
        {
            if (taken.Contains(go.Identifier))
            {
                Debug.LogWarning($"[Scene] '{go.Name}' got a fresh identifier moving into '{section.Name}', which already holds {go.Identifier}.");
                go.SetIdentifier(Guid.NewGuid());
            }
            foreach (Component component in go._components)
                if (taken.Contains(component.Identifier))
                    component.Identifier = Guid.NewGuid();
            foreach (GameObject child in go.Children)
                Renew(child);
        }
    }

    /// <summary>
    /// What ties this object to a prefab, or null when it is not a prefab instance. Internal, along
    /// with everything below that writes to it: these values only mean anything as a set, and
    /// nothing here can check one against another. Read them through the properties below.
    /// </summary>
    internal PrefabLink? PrefabLink => _prefabLink;

    /// <summary>
    /// Whether this one object carries a link to a prefab. The weakest of the questions that can be
    /// asked, and the wrong one for anything that goes on to act on the instance as a whole: see the
    /// note above the queries in <c>PrefabUtility</c> for which to ask instead.
    /// </summary>
    public bool IsPrefabInstance => _prefabLink != null && _prefabLink.AssetId != Guid.Empty;

    /// <summary>Creates the prefab link if this object does not have one yet.</summary>
    internal PrefabLink EnsurePrefabLink() => _prefabLink ??= new PrefabLink();

    /// <summary>The prefab asset GUID, or Guid.Empty if not a prefab instance.</summary>
    public Guid PrefabAssetId
    {
        get => _prefabLink?.AssetId ?? Guid.Empty;
        internal set { if (value != Guid.Empty || _prefabLink != null) EnsurePrefabLink().AssetId = value; }
    }

    /// <summary>
    /// The identifier of the object in the prefab this one was built from. Empty when this is not a
    /// prefab instance.
    /// </summary>
    public Guid SourceIdentifier
    {
        get => _prefabLink?.SourceIdentifier ?? Guid.Empty;
        internal set { if (value != Guid.Empty || _prefabLink != null) EnsurePrefabLink().SourceIdentifier = value; }
    }

    /// <summary>
    /// Per-instance property overrides for this prefab instance. The list is handed out live, so this
    /// is internal in both directions; <c>PrefabUtility.GetPropertyModifications</c> is how anything
    /// else reads them.
    /// </summary>
    internal List<PropertyOverride> PrefabOverrides
    {
        get => EnsurePrefabLink().Overrides;
        set => EnsurePrefabLink().Overrides = value;
    }

    /// <summary>Overrides without creating a link for an object that has none.</summary>
    public bool HasPrefabOverrides => _prefabLink is { Overrides.Count: > 0 };

    /// <summary>Clear all prefab tracking data on this GameObject and its components.</summary>
    internal void ClearPrefabData()
    {
        _prefabLink = null;
        foreach (Component component in _components)
            if (component.IsValid())
                component.SourceIdentifier = Guid.Empty;
    }

    /// <summary>Clear all prefab data on this GameObject and all descendants.</summary>
    internal void ClearPrefabDataRecursive()
    {
        ClearPrefabData();
        foreach (GameObject child in Children)
            child.ClearPrefabDataRecursive();
    }

    #endregion

    public Transform Transform
    {
        get
        {
            _transform.GameObject = this; // ensure game object is this
            return _transform;
        }
    }

    /// <summary>
    /// Checks if this GameObject is a child or the same as the given parent transform.
    /// </summary>
    /// <param name="transform">The GameObject to check.</param>
    /// <param name="inParent">The potential parent GameObject.</param>
    /// <returns>True if this GameObject is a child or the same as the given parent, false otherwise.</returns>
    public static bool IsChildOrSameTransform(GameObject? transform, GameObject? inParent)
    {
        if (inParent.IsNotValid()) return false;
        GameObject child = transform;
        while (child.IsValid())
        {
            if (child == inParent)
                return true;
            child = child._parent;
        }
        return false;
    }


    /// <summary>
    /// Checks if this GameObject is a child of the given parent.
    /// </summary>
    /// <param name="parent">The potential parent GameObject.</param>
    /// <returns>True if this GameObject is a child of the given parent, false otherwise.</returns>
    public bool IsChildOf(GameObject? parent) => IsChildOrSameTransform(_parent, parent);

    /// <summary>
    /// Sets the parent of this GameObject.
    /// </summary>
    /// <param name="newParent">The new parent GameObject, or <c>null</c> to make this a root.</param>
    /// <param name="worldPositionStays">If true, the world position of the GameObject is maintained.</param>
    /// <returns>True if the parent was successfully set, false otherwise.</returns>
    public bool SetParent(GameObject? newParent, bool worldPositionStays = true)
    {
        MainThreadContext.AssertOwner(this);
        MainThreadContext.AssertOwner(newParent);
        if (newParent.IsNotValid()) newParent = null;
        if (newParent == _parent)
            return true;

        // Make sure that the new father is not a child of this transform.
        if (IsChildOrSameTransform(newParent, this))
            return false;

        Scene? world = Scene;
        if (world.IsValid() && newParent.IsValid() && !ReferenceEquals(newParent.Scene, world))
            throw new InvalidOperationException(newParent.Scene.IsValid()
                ? $"'{newParent.Name}' is in another world. Use MoveTo to move '{Name}' between worlds."
                : $"'{newParent.Name}' is in no world, so '{Name}' cannot be parented under it while it is in one.");

        Scene? newScene = newParent.IsValid() ? newParent.Scene : world;
        bool joinsScene = newScene.IsValid() && !ReferenceEquals(newScene, world);
		// Shouldnt be required? But if collisions occur then this needs to be brought back, issue is that its slow, and scales poorly
		//if (joinsScene && newParent!.Section is { } joining) GiveFreshIdentifiersAgainst(joining);

        // Section follows the root: becoming a child leaves the section's roots, becoming a root keeps the section it was in.
        SceneSection? oldSection = world.IsValid() ? Section : null;
        SceneSection? newSection = newParent.IsValid() ? newParent.Section : oldSection;
        List<GameObject>? owned = null;
        if (world.IsValid() && newSection != null && !ReferenceEquals(oldSection, newSection))
        {
            owned = [.. OwnedRoots()];
            if (oldSection is { IsPersistent: true } || newSection.IsPersistent)
                Debug.LogWarning($"[Scene] '{Name}' moved between '{oldSection?.Name}' and '{newSection.Name}' by being parented. A tree crossing into or out of the persistent section is almost always a mistake.");
            GiveFreshIdentifiersAgainst(newSection);
        }
        if (world.IsValid() && Parent.IsNotValid() && newParent.IsValid()) Resources.Scene.LeaveSection(this);

        // Save world-space transform before reparenting
        Float3 worldPosition = new();
        Quaternion worldRotation = new();
        Float3 worldLossyScale = new();

        if (worldPositionStays)
        {
            worldPosition = Transform.Position;
            worldRotation = Transform.Rotation;
            worldLossyScale = Transform.LossyScale;
        }

        if (newParent != _parent)
        {
            GameObject? oldParent = _parent;
            // If it already has an father, remove this from fathers children
            if (_parent.IsValid())
                _parent.Children.Remove(this);

            if (newParent.IsValid())
                newParent.Children.Add(this);

            _parent = newParent;
            if (oldParent.IsValid()) oldParent.MarkSubtreeChanged();
            if (newParent.IsValid()) newParent.MarkSubtreeChanged();
            if (newParent.IsValid()) IndexTree();
        }

        if (world.IsValid() && newParent.IsNotValid() && oldSection != null && !IsDisposed)
            world!.JoinSection(this, oldSection);

        if (worldPositionStays)
        {
            if (_parent.IsValid())
            {
                Transform.LocalPosition = _parent.Transform.InverseTransformPoint(worldPosition);
                Transform.LocalRotation = Quaternion.NormalizeSafe(Quaternion.Inverse(_parent.Transform.Rotation) * worldRotation);

                // Preserve world scale: localScale = worldScale / parentWorldScale (component-wise)
                Float3 parentScale = _parent.Transform.LossyScale;
                Transform.LocalScale = new Float3(
                    Maths.Abs(parentScale.X) > float.Epsilon ? worldLossyScale.X / parentScale.X : worldLossyScale.X,
                    Maths.Abs(parentScale.Y) > float.Epsilon ? worldLossyScale.Y / parentScale.Y : worldLossyScale.Y,
                    Maths.Abs(parentScale.Z) > float.Epsilon ? worldLossyScale.Z / parentScale.Z : worldLossyScale.Z);
            }
            else
            {
                Transform.LocalPosition = worldPosition;
                Transform.LocalRotation = Quaternion.NormalizeSafe(worldRotation);
                // No parent local scale = world scale
                Transform.LocalScale = worldLossyScale;
            }
        }

        // The local setters above skip equal values, and a new parent changes what this transform
        // depends on either way, so signal the change explicitly (world-space caches keyed on Version
        // and colliders that follow a body would otherwise go stale).
        Transform.MarkChanged();

        // Joining a scene last, so OnEnable sees the parent and the enabled state it has under it.
        HierarchyStateChanged();
        if (joinsScene) newScene!.Add(this);
        else if (owned != null) NotifySectionChanged(oldSection!);
        if (owned != null)
            foreach (GameObject root in owned)
                if (root.Parent.IsNotValid() && root.Section is { } section && !ReferenceEquals(section, newSection)) root.MoveTo(newSection!);

        return true;
    }

    #region Constructors

    /// <summary>Creates a new gameobject with the name 'New GameObject'.</summary>
    public GameObject() : base("New GameObject") { }

    /// <summary>Creates a new gameobject.</summary>
    /// <param name="name">The name of the gameobject.</param>
    public GameObject(string name = "New GameObject") : base(name) { }


    #endregion

    /// <summary> Recursive function to check if this GameObject is a parent of another GameObject </summary>
    public bool IsParentOf(GameObject? go)
    {
        if (go.IsNotValid()) return false;
        if (go.Parent.IsValid() && go.Parent.InstanceID == InstanceID)
            return true;

        foreach (GameObject child in Children)
            if (child.IsParentOf(go))
                return true;

        return false;
    }

    /// <summary>
    /// Checks if this GameObject's tag matches the given tag.
    /// This is preferred over manually checking the Tag/Layer indices.
    /// This takes into account if layers/tags are moved/changed
    /// </summary>
    /// <param name="otherTag">The tag to compare against.</param>
    /// <returns>True if the tags match, false otherwise.</returns>
    public bool CompareTag(string otherTag) => TagLayerManager.GetTag(TagIndex).Equals(otherTag, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Finds a GameObject by name in the same scene.
    /// </summary>
    /// <param name="otherName">The name of the GameObject to find.</param>
    /// <param name="ignoreCase">If true, the search is case-insensitive.</param>
    /// <returns>The first GameObject with the given name, or null if not found.</returns>
    public GameObject? Find(string otherName, bool ignoreCase = false) => Scene.IsValid() ? Scene.Objects.FirstOrDefault(gameObject => gameObject.Name.Equals(otherName, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) : null;

    /// <summary>
    /// Finds a GameObject with the specified tag in the same scene.
    /// </summary>
    /// <param name="otherTag">The tag to search for.</param>
    /// <returns>The first GameObject with the given tag, or null if not found.</returns>
    public GameObject? FindGameObjectWithTag(string otherTag) => Scene.IsValid() ? Scene.Objects.FirstOrDefault(gameObject => gameObject.CompareTag(otherTag)) : null;

    /// <summary>
    /// Finds all GameObjects with the specified tag in the same scene.
    /// </summary>
    /// <param name="otherTag">The tag to search for.</param>
    /// <returns>An array of GameObjects with the given tag.</returns>
    public GameObject[] FindGameObjectsWithTag(string otherTag) => Scene.IsValid() ? [.. Scene.Objects.Where(gameObject => gameObject.CompareTag(otherTag))] : [];


    /// <summary>
    /// Enumerates all GameObjects that are directly or indirectly parented to this object, i.e. its
    /// children, grandchildren, etc.
    /// </summary>
    public IEnumerable<GameObject> GetChildrenDeep()
    {
        if (Children == null) return [];

        int startCapacity = Maths.Max(Children.Count * 2, 8);
        List<GameObject> result = [with(startCapacity)];
        GetChildrenDeep(result);
        return result;
    }

    /// <summary>
    /// Gathers all GameObjects that are directly or indirectly parented to this object, i.e. its
    /// children, grandchildren, etc.
    /// </summary>
    public void GetChildrenDeep(List<GameObject> resultList)
    {
        if (Children == null) return;
        resultList.AddRange(Children);
        for (int i = 0; i < Children.Count; i++)
            Children[i].GetChildrenDeep(resultList);
    }

    public GameObject? GetChildAtIndexPath(IEnumerable<int> indexPath)
    {
        GameObject curObj = this;
        foreach (int i in indexPath)
        {
            if (i < 0) return null;
            if (curObj.Children == null) return null;
            if (i >= curObj.Children.Count) return null;
            curObj = curObj.Children[i];
        }
        return curObj;
    }

    /// <summary>
    /// Determines the index path from this GameObject to the specified child (or grandchild, etc.) of it.
    /// </summary>
    /// <param name="child">The child GameObject to lead to.</param>
    /// <returns>A <see cref="List{T}"/> of indices that lead from this GameObject to the specified child GameObject.</returns>
    /// <seealso cref="GetChildAtIndexPath"/>
    public List<int> GetIndexPathOfChild(GameObject child)
    {
        List<int> path = [];
        while (child.Parent.IsValid() && child != this)
        {
            path.Add(child.Parent.Children.IndexOf(child));
            child = child.Parent;
        }
        path.Reverse();
        return path;
    }

    /// <summary>
    /// Finds child a GameObject by its identifier.
    /// </summary>
    /// <param name="identifier"></param>
    /// <param name="deep"></param>
    public GameObject? FindChildByIdentifier(Guid identifier, bool deep = true)
    {
        if (_identifier == identifier)
            return this;

        foreach (GameObject child in Children)
        {
            if (child.Identifier == identifier)
                return child;
            if (deep)
            {
                GameObject? found = child.FindChildByIdentifier(identifier);
                if (found.IsValid())
                    return found;
            }
        }
        return null;
    }

    /// <summary>
    /// Gets the index of this GameObject in its parent's children list.
    /// </summary>
    /// <returns>The index of this GameObject in its parent's children list, or null if it has no parent.</returns>
    /// <exception cref="Exception">Thrown if the GameObject is not found in its parent's children list.</exception>
    public int? GetSiblingIndex()
    {
        if (Parent.IsNotValid()) return null;

        for (int i = 0; i < Parent.Children.Count; i++)
            if (Parent.Children[i] == this)
                return i;

        throw new Exception($"This gameobject appears to be in Limbo, This should never happen!, The gameobject believes its a child of {Parent.Name} but parent doesn't have it as a child!");
    }

    /// <summary>
    /// Sets the index of this GameObject in its parent's children list.
    /// </summary>
    /// <param name="index">The new index of this GameObject.</param>
    public void SetSiblingIndex(int index)
    {
        MainThreadContext.AssertOwner(this);
        if (Parent.IsNotValid())
        {
            if (_section is { } section && Scene.IsValid())
            {
                // The index counts live roots only, so roots disposed this frame do not shift it.
                List<GameObject> live = [.. section.LiveRoots.Where(root => !ReferenceEquals(root, this))];
                index = Maths.Max(0, Maths.Min(index, live.Count));
                section._rootsList.Remove(this);
                int at = index < live.Count ? section._rootsList.IndexOf(live[index]) : section._rootsList.Count;
                section._rootsList.Insert(at, this);
            }
            return;
        }

        // Remove this object from current position
        Parent.Children.Remove(this);

        // Ensure index is within bounds
        index = Maths.Max(0, Maths.Min(index, Parent.Children.Count));

        // Insert at new position
        Parent.Children.Insert(index, this);
        Parent.MarkSubtreeChanged();
    }

    /// <summary>
    /// Adds a component of type T to the GameObject.
    /// </summary>
    /// <typeparam name="T">The type of component to add.</typeparam>
    /// <returns>The newly added component of type T, or null if it could not be added (see <see cref="AddComponent(Type)"/>).</returns>
    public T AddComponent<T>() where T : Component, new() => AddComponent(typeof(T)) as T;

    /// <summary>
    /// Adds a component of the specified type to the GameObject.
    /// </summary>
    /// <param name="type">The type of component to add.</param>
    /// <returns>The newly added component, or null if the type cannot be constructed, a <see cref="DisallowMultipleComponentAttribute"/> refuses another, or it is already being added by one of its own requirements.</returns>
    public Component AddComponent([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type type)
        => AddComponent(type, null);

    /// <summary>
    /// Adds a component, carrying the set of types already part way through being added so that a
    /// requirement cycle stops rather than recursing. A component only reaches the object after its
    /// requirements are met, so nothing the walk can look at would ever break the cycle on its own.
    /// </summary>
    private Component AddComponent(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type type,
        HashSet<Type>? pending)
    {
        MainThreadContext.AssertOwner(this, nameof(AddComponent));
        if (!CanConstruct(type)) return null;

        if (RefusesWhileDisposed(type) || RefusesAnother(type)) return null;

        pending ??= [];
        if (!pending.Add(type)) return null;

        try
        {
            AddRequirements(type, pending);

            if (!TryConstruct(type, out Component? newComponent) || newComponent.IsNotValid())
                return null;

            newComponent.AttachToGameObject(this);
            AddLoadedComponent(newComponent);

            NotifyComponentAddedToScene(newComponent);

            return newComponent;
        }
        finally
        {
            pending.Remove(type);
        }
    }

    /// <summary>
    /// Constructs a component, containing anything its constructor throws. A field initializer is
    /// compiled into the constructor, so user code runs here and can fail for any reason at all;
    /// letting that escape would take down whichever menu, drop target or scene load asked for it.
    /// </summary>
    internal static bool TryConstruct(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type type,
        out Component? component)
    {
        component = null;
        try
        {
            component = Activator.CreateInstance(type) as Component;
            return component.IsValid();
        }
        catch (Exception e)
        {
            // Unwrap TargetInvocationException: Exception has been thrown by the target of an invocation.
            Exception cause = e is TargetInvocationException { InnerException: not null } wrapped ? wrapped.InnerException : e;

            Debug.LogException($"'{type.Name}' threw while being constructed, so it was not added. " +
                               $"A field initializer runs in the constructor, before the component is " +
                               $"attached and before any Start or OnEnable.", cause);
            return false;
        }
    }

    /// <summary>
    /// Whether this type is one <see cref="Activator"/> can make. Anything else is refused here, so
    /// that a script the editor offers but cannot instantiate reports nothing rather than throwing
    /// out of whichever menu or drop target reached it.
    /// </summary>
    private static bool CanConstruct(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type type)
        => type is not null
        && typeof(Component).IsAssignableFrom(type)
        && !type.IsAbstract
        && !type.ContainsGenericParameters
        && type.GetConstructor(Type.EmptyTypes) != null;

    /// <summary>Adds whatever a type's <see cref="RequireComponentAttribute"/> asks for and is missing.</summary>
    private void AddRequirements(Type type, HashSet<Type> pending)
    {
        foreach (Type requiredComponentType in type.GetCustomAttributes<RequireComponentAttribute>().SelectMany(a => a.Types))
        {
            if (!typeof(Component).IsAssignableFrom(requiredComponentType))
                continue;

            // If there is already a component on the object
            if (GetComponent(requiredComponentType).IsValid())
                continue;

            // Types referenced by [RequireComponent(typeof(...))] are preserved by the typeof() expression.
#pragma warning disable IL2072
            AddComponent(requiredComponentType, pending);
#pragma warning restore IL2072
        }
    }

    /// <summary>
    /// Adds an existing component to the GameObject.
    /// </summary>
    /// <param name="comp">The component to add.</param>
    /// <returns>False when a <see cref="DisallowMultipleComponentAttribute"/> refused it.</returns>
    public bool AddComponent(Component comp)
    {
        ArgumentNullException.ThrowIfNull(comp, nameof(comp));
        MainThreadContext.AssertOwner(this);
        MainThreadContext.AssertOwner(comp.GameObject);

        if (ReferenceEquals(comp.GameObject, this)) return true;
        if (RefusesWhileDisposed(comp.GetType()) || RefusesAnother(comp.GetType())) return false;

        // A component belongs to exactly one GameObject. Leaving it registered on its previous one
        // would have both report it from GetComponent, and would destroy it when that one is disposed.
        if (comp.GameObject.IsValid())
            comp.GameObject.DetachComponent(comp);

        // Seeded with the type being attached, so a component that requires its own type is
        // satisfied by this one rather than constructing a second alongside it.
        Type type = comp.GetType();
        AddRequirements(type, [type]);

        comp.AttachToGameObject(this);
        AddLoadedComponent(comp);

        NotifyComponentAddedToScene(comp);
        return true;
    }

    private bool RefusesWhileDisposed(Type type)
    {
        if (!IsDisposed) return false;
        Debug.LogWarning($"'{Name}' has been destroyed, so the {type.Name} was not added.");
        return true;
    }

    /// <summary>Whether the nearest <see cref="DisallowMultipleComponentAttribute"/> type in this type's ancestry already has a component here.</summary>
    private bool RefusesAnother(Type type)
    {
        for (Type? marked = type; marked != null && marked != typeof(Component); marked = marked.BaseType)
        {
            if (!marked.IsDefined(typeof(DisallowMultipleComponentAttribute), false)) continue;
            if (GetComponent(marked).IsNotValid()) return false;

            Debug.LogWarning($"'{Name}' already has a {marked.Name}, which allows only one per GameObject, so the {type.Name} was not added.");
            return true;
        }
        return false;
    }

    /// <summary>
    /// Post-hot-reload fixup, after the walk migrated the component references in place: drop any component
    /// whose type was removed (the walk left it null) and rebuild the type-keyed lookup against the new types.
    /// The lookup is keyed on the previous types, so it has to be rebuilt rather than repointed.
    /// </summary>
    internal void OnHotReload()
    {
        if (_components.RemoveAll(c => ReferenceEquals(c, null)) > 0) MarkSubtreeChanged();

        _componentCache = [];
        foreach (Component comp in _components)
            CacheComponent(comp);
    }

    /// <summary>
    /// When a component is added to a GameObject that already lives in a scene, it is entering that
    /// scene now: fire OnAddedToScene (mirroring Scene.AddObject), then OnEnable if the scene is
    /// active and the component is enabled.
    /// </summary>
    private void NotifyComponentAddedToScene(Component comp)
    {
        Scene? scene = Scene;
        if (!scene.IsValid()) return;
        using Scene.SceneScope active = Resources.Scene.Enter(scene);

        scene!.ComponentJoined(comp);
        try { comp.OnAddedToScene(); }
        catch (Exception ex) { Debug.LogException($"[{Name}/{comp.GetType().Name}] OnAddedToScene() threw", ex); }

        if (scene.ComponentsEnabled && comp.EnabledInHierarchy)
            comp.InternalOnEnable();
    }

    /// <summary>
    /// Removes all components of type T from the GameObject.
    /// </summary>
    /// <typeparam name="T">The type of components to remove.</typeparam>
    public void RemoveAll<T>() where T : Component
    {
        // Create a copy to avoid potential collection modification issues
        List<Component> componentList = [.. GetComponents(typeof(T))];
        if (componentList.Count == 0) return;

        // OnDisable is only called if OnEnable was previously called
        foreach (Component c in componentList)
            if (c.HasBeenEnabled && c.EnabledInHierarchy)
                c.InternalOnDisable();

        foreach (Component c in componentList)
        {
            c.Destroy(); // Will call Dispose at end of frame not immediately so the component technically is still usable
            c.DetachFromGameObject();
            _components.Remove(c);
            UncacheComponent(c);
        }
        MarkSubtreeChanged();
    }

    /// <summary>
    /// Removes a specific component from the GameObject.
    /// </summary>
    /// <typeparam name="T">The type of component to remove.</typeparam>
    /// <param name="component">The component instance to remove.</param>
    /// <inheritdoc cref="RemoveComponent(Component)"/>
    public bool RemoveComponent<T>(T component) where T : Component
    {
        ArgumentNullException.ThrowIfNull(component, nameof(component));
        return RemoveComponent((Component)component);
    }

    /// <summary>
    /// Removes a specific component from the GameObject.
    /// <para/>
    /// A component the prefab provides is not the instance's to remove while the editor is the thing
    /// holding it: nothing records that it went, so the next time the instance is brought back into
    /// line with its prefab it would simply reappear. The editor's own remove offers to break the
    /// connection first and then comes back here. In play mode and in a player nothing refreshes an
    /// instance, so nothing stands in the way there.
    /// </summary>
    /// <param name="component">The component instance to remove.</param>
    /// <returns>
    /// Whether it was removed. False means it is not on this GameObject, another component requires it, or the
    /// prefab provides it, where a caller that needs it gone has to break the link or change the prefab first.
    /// </returns>
    public bool RemoveComponent(Component component)
    {
        ArgumentNullException.ThrowIfNull(component, nameof(component));

        if (!(Scene.IsValid() ? Scene!.IsPlaying : Application.IsPlaying) && IsPrefabInstance && component.SourceIdentifier != Guid.Empty)
        {
            Debug.LogWarning($"[Prefab] '{component.GetType().Name}' on '{Name}' comes from a prefab, " +
                "so removing it means breaking the connection to that prefab first.");
            return false;
        }

        return RemoveComponentInternal(component);
    }

    /// <summary>
    /// Removes a component without asking where it came from. For teardown, and for the prefab
    /// machinery taking one away precisely because the prefab stopped providing it.
    /// </summary>
    internal bool RemoveComponentInternal(Component component)
    {
        ArgumentNullException.ThrowIfNull(component, nameof(component));
        MainThreadContext.AssertOwner(this, nameof(RemoveComponent));
        if (component.CanDestroy() == false) return false;
        if (!_components.Remove(component)) return false;

        UncacheComponent(component);
        MarkSubtreeChanged();

        // OnDisable only if OnEnable ran, but disposal is unconditional: a component can take
        // ownership of something from its constructor, long before it is ever enabled.
        if (component.HasBeenEnabled && component.EnabledInHierarchy)
            component.InternalOnDisable();

        component.Destroy(); // Will call Dispose at end of frame not immediately so the component technically is still usable
        component.DetachFromGameObject();
        return true;
    }

    /// <summary>
    /// Removes a component from this GameObject without destroying it, for a move to another one.
    /// </summary>
    internal void DetachComponent(Component component)
    {
        if (!_components.Remove(component)) return;

        UncacheComponent(component);
        MarkSubtreeChanged();

        if (component.HasBeenEnabled && component.EnabledInHierarchy)
            component.InternalOnDisable();

        component.DetachFromGameObject();
    }

    /// <summary>
    /// Removes a specific component from the GameObject By its Identifier.
    /// </summary>
    /// <param name="component">The component identifier to remove.</param>
    /// <inheritdoc cref="RemoveComponent(Component)"/>
    public bool RemoveComponent(Guid component)
    {
        Component? comp = GetComponentByIdentifier(component);
        return comp.IsValid() && RemoveComponent(comp!);
    }

    /// <summary>
    /// Gets the first component of type T attached to the GameObject.
    /// </summary>
    /// <typeparam name="T">The type of component to get.</typeparam>
    /// <returns>The component of type T, or null if not found.</returns>
    public T? GetComponent<T>() where T : Component => (T?)GetComponent(typeof(T));

    /// <summary>
    /// Gets the first component of the specified type attached to the GameObject.
    /// </summary>
    /// <param name="type">The type of component to get.</param>
    /// <returns>The component of the specified type, or null if not found.</returns>
    public Component? GetComponent(Type type)
    {
        if (type == null) return null;
        if (_componentCache.TryGetValue(type, out List<Component>? components))
            return components.FirstOrDefault();
        else
            foreach (Component comp in _components)
                if (comp.GetType().IsAssignableTo(type))
                    return comp;
        return null;
    }

    /// <summary>
    /// Gets the component with the specified identifier attached to the GameObject.
    /// </summary>
    /// <param name="identifier">The identifier of the component to get.</param>
    /// <returns>The component with the specified identifier, or null if not found.</returns>
    public Component? GetComponentByIdentifier(Guid identifier)
    {
        if (identifier == Guid.Empty) return null;
        foreach (Component component in _components)
            if (component.Identifier == identifier)
                return component;
        return null;
    }

    /// <summary>
    /// Gets all components attached to the GameObject.
    /// </summary>
    /// <returns>An IEnumerable of all components.</returns>
    public IEnumerable<Component> GetComponents() => _components;

    /// <summary>
    /// Tries to get the first component of type T attached to the GameObject.
    /// </summary>
    /// <typeparam name="T">The type of component to get.</typeparam>
    /// <param name="component">The output parameter to store the found component.</param>
    /// <returns>True if a component of type T was found, false otherwise.</returns>
    public bool TryGetComponent<T>(out T? component) where T : Component => (component = GetComponent<T>()).IsValid();

    /// <summary>
    /// Gets all components of type T attached to the GameObject.
    /// </summary>
    /// <typeparam name="T">The type of components to get.</typeparam>
    /// <returns>An IEnumerable of components of type T.</returns>
    public IEnumerable<T> GetComponents<T>() where T : Component => GetComponents(typeof(T)).Cast<T>();

    /// <summary>
    /// Gets all components of the specified type attached to the GameObject.
    /// </summary>
    /// <param name="type">The type of components to get.</param>
    /// <returns>An IEnumerable of components of the specified type.</returns>
    public IEnumerable<Component> GetComponents(Type type)
    {
        // Snapshotted rather than yielded off the live storage, so a caller (or a lifecycle callback
        // it triggers) can add or remove components while walking the result. Component counts are
        // small enough that the copy costs less than the crash it prevents.
        if (type == typeof(Component))
            return [.. _components];

        return [.. _components.Where(type.IsInstanceOfType)];
    }

    /// <summary>
    /// Gets the first component of type T in the GameObject or its parents.
    /// </summary>
    /// <typeparam name="T">The type of component to get.</typeparam>
    /// <param name="includeSelf">If true, includes the current GameObject in the search.</param>
    /// <param name="includeInactive">If true, includes inactive GameObjects in the search.</param>
    /// <returns>The component of type T, or null if not found.</returns>
    public T? GetComponentInParent<T>(bool includeSelf = true, bool includeInactive = false) where T : Component => (T?)GetComponentInParent(typeof(T), includeSelf, includeInactive);

    /// <summary>
    /// Gets the first component of the specified type in the GameObject or its parents.
    /// </summary>
    /// <param name="componentType">The type of component to get.</param>
    /// <param name="includeSelf">If true, includes the current GameObject in the search.</param>
    /// <param name="includeInactive">If true, includes inactive GameObjects in the search.</param>
    /// <returns>The component of the specified type, or null if not found.</returns>
    public Component? GetComponentInParent(Type componentType, bool includeSelf = true, bool includeInactive = false)
    {
        if (componentType == null) return null;
        // First check the current Object
        Component? component;
        if (includeSelf && (EnabledInHierarchy || includeInactive))
        {
            component = GetComponent(componentType);
            if (component.IsValid())
                return component;
        }
        // Now check all parents
        GameObject parent = this;
        while ((parent = parent.Parent).IsValid())
        {
            if (parent.EnabledInHierarchy || includeInactive)
            {
                component = parent.GetComponent(componentType);
                if (component.IsValid())
                    return component;
            }
        }
        return null;
    }

    /// <summary>
    /// Gets all components of type T in the GameObject and its parents.
    /// </summary>
    /// <typeparam name="T">The type of components to get.</typeparam>
    /// <param name="includeSelf">If true, includes the current GameObject in the search.</param>
    /// <param name="includeInactive">If true, includes inactive GameObjects in the search.</param>
    /// <returns>An IEnumerable of components of type T.</returns>
    public IEnumerable<T> GetComponentsInParent<T>(bool includeSelf = true, bool includeInactive = false) where T : Component => GetComponentsInParent(typeof(T), includeSelf, includeInactive).Cast<T>();

    /// <summary>
    /// Gets all components of the specified type in the GameObject and its parents.
    /// </summary>
    /// <param name="type">The type of components to get.</param>
    /// <param name="includeSelf">If true, includes the current GameObject in the search.</param>
    /// <param name="includeInactive">If true, includes inactive GameObjects in the search.</param>
    /// <returns>An IEnumerable of components of the specified type.</returns>
    public IEnumerable<Component> GetComponentsInParent(Type type, bool includeSelf = true, bool includeInactive = false)
    {
        // First check the current Object
        if (includeSelf && (EnabledInHierarchy || includeInactive))
            foreach (Component component in GetComponents(type))
                yield return component;
        // Now check all parents
        GameObject parent = this;
        while ((parent = parent.Parent).IsValid())
        {
            if (parent.EnabledInHierarchy || includeInactive)
                foreach (Component component in parent.GetComponents(type))
                    yield return component;
        }
    }

    /// <summary>
    /// Gets the first component of type T in the GameObject or its children.
    /// </summary>
    /// <typeparam name="T">The type of component to get.</typeparam>
    /// <param name="includeSelf">If true, includes the current GameObject in the search.</param>
    /// <param name="includeInactive">If true, includes inactive GameObjects in the search.</param>
    /// <returns>The component of type T, or null if not found.</returns>
    public T? GetComponentInChildren<T>(bool includeSelf = true, bool includeInactive = false) where T : Component => (T?)GetComponentInChildren(typeof(T), includeSelf, includeInactive);

    /// <summary>
    /// Gets the first component of the specified type in the GameObject or its children.
    /// </summary>
    /// <param name="componentType">The type of component to get.</param>
    /// <param name="includeSelf">If true, includes the current GameObject in the search.</param>
    /// <param name="includeInactive">If true, includes inactive GameObjects in the search.</param>
    /// <returns>The component of the specified type, or null if not found.</returns>
    public Component? GetComponentInChildren(Type componentType, bool includeSelf = true, bool includeInactive = false)
    {
        if (componentType == null) return null;
        // First check the current Object
        Component? component;
        if (includeSelf && (EnabledInHierarchy || includeInactive))
        {
            component = GetComponent(componentType);
            if (component.IsValid())
                return component;
        }
        // Now check all children
        foreach (GameObject child in Children)
        {
            // Skip inactive children unless includeInactive is true
            if (!child.EnabledInHierarchy && !includeInactive)
                continue;

            component = child.GetComponentInChildren(componentType, true, includeInactive);
            if (component.IsValid())
                return component;
        }
        return null;
    }

    public Component? GetComponentInChildrenByIdentifier(Guid identifier, bool includeSelf = true, bool includeInactive = false)
    {
        if (includeSelf && (EnabledInHierarchy || includeInactive))
        {
            Component? component = GetComponentByIdentifier(identifier);
            if (component.IsValid())
                return component;
        }

        foreach (GameObject child in Children)
        {
            // Skip inactive children unless includeInactive is true
            if (!child.EnabledInHierarchy && !includeInactive)
                continue;

            Component? component = child.GetComponentInChildrenByIdentifier(identifier, true, includeInactive);
            if (component.IsValid())
                return component;
        }
        return null;
    }

    /// <summary>
    /// Gets all components of type T in the GameObject and its children.
    /// </summary>
    /// <typeparam name="T">The type of components to get.</typeparam>
    /// <param name="includeSelf">If true, includes the current GameObject in the search.</param>
    /// <param name="includeInactive">If true, includes inactive GameObjects in the search.</param>
    /// <returns>An IEnumerable of components of type T.</returns>
    public IEnumerable<T> GetComponentsInChildren<T>(bool includeSelf = true, bool includeInactive = false) where T : Component
    {
        List<T> found = [];
        CollectInChildren(typeof(T), includeSelf, includeInactive, found);
        return found;
    }

    /// <summary>
    /// Gets all components of the specified type in the GameObject and its children.
    /// </summary>
    /// <param name="type">The type of components to get.</param>
    /// <param name="includeSelf">If true, includes the current GameObject in the search.</param>
    /// <param name="includeInactive">If true, includes inactive GameObjects in the search.</param>
    /// <returns>An IEnumerable of components of the specified type.</returns>
    public IEnumerable<Component> GetComponentsInChildren(Type type, bool includeSelf = true, bool includeInactive = false)
    {
        List<Component> found = [];
        CollectInChildren(type, includeSelf, includeInactive, found);
        return found;
    }

    private void CollectInChildren<T>(Type type, bool includeSelf, bool includeInactive, List<T> found) where T : Component
    {
        // First check the current Object
        if (includeSelf && (EnabledInHierarchy || includeInactive))
            foreach (Component component in _components)
                if (type.IsInstanceOfType(component))
                    found.Add((T)component);

        // Now check all children
        foreach (GameObject child in Children)
            if (child.EnabledInHierarchy || includeInactive)
                child.CollectInChildren(type, true, includeInactive, found);
    }

    /// <summary>
    /// Checks if a component is required by other components on the GameObject.
    /// </summary>
    /// <param name="requiredComponent">The component to check.</param>
    /// <param name="dependentType">The output parameter to store the type of the dependent component.</param>
    /// <returns>True if the component is required, false otherwise.</returns>
    internal bool IsComponentRequired(Component requiredComponent, [NotNullWhen(true)] out Type? dependentType)
    {
        foreach (Component component in _components)
        {
            if (ReferenceEquals(component, requiredComponent)) continue;

            foreach (Type type in component.GetType().GetCustomAttributes<RequireComponentAttribute>().SelectMany(a => a.Types))
            {
                // Nothing is lost while another component still meets the requirement.
                if (!type.IsInstanceOfType(requiredComponent)) continue;
                if (_components.Exists(other => !ReferenceEquals(other, requiredComponent) && type.IsInstanceOfType(other))) continue;

                dependentType = component.GetType();
                return true;
            }
        }
        dependentType = null;
        return false;
    }

    private protected override void AssertCanDispose() => MainThreadContext.AssertOwner(this, nameof(Dispose));

    /// <summary>
    /// Disposes of the GameObject and its components.
    /// </summary>
    protected override void OnDispose()
    {
        // Callbacks can take others out of either list, so the index is kept within what is left.
        for (int i = Children.Count - 1; i >= 0; i = Math.Min(i, Children.Count) - 1)
        {
            GameObject child = Children[i];
            try { child.Dispose(); }
            catch (Exception ex) { Debug.LogException($"[{child.Name}] Dispose threw, the rest of '{Name}' is still torn down", ex); }
        }

        for (int i = _components.Count - 1; i >= 0; i = Math.Min(i, _components.Count) - 1)
        {
            Component component = _components[i];
            if (component.IsDisposed) continue;

            // Only call OnDisable if OnEnable previously ran, the component is enabled in hierarchy
            // and the scene is active, so it is never delivered twice after a scene deactivation.
            Scene? scene = Scene;
            if (component.HasBeenEnabled && component.EnabledInHierarchy && scene.IsValid() && scene.ComponentsEnabled)
                component.InternalOnDisable();

            try { component.Dispose(); }
            catch (Exception ex) { Debug.LogException($"[{Name}/{component.GetType().Name}] OnDispose threw, the rest of '{Name}' is still torn down", ex); }
        }
        _components.Clear();

        // Sever every graph link so a disposed GameObject is a dead-end. Without this, anything
        // still holding a reference to this GameObject (an editor panel, a render cache, a stray
        // delegate) transitively keeps its components - and therefore their user-script types and
        // the collectible AssemblyLoadContext - alive, which blocks script hot-reload.
        _componentCache.Clear();
        Children.Clear();

        if (_parent.IsValid() && !_parent.IsDisposed)
            SetParent(null);
    }

    private protected override void OnDisposed()
    {
        Scene? scene = Scene;
        if (scene.IsValid()) scene.MarkObjectDisposed();
    }

    /// <summary>
    /// Sets the enabled state of the GameObject.
    /// </summary>
    /// <param name="state">The new enabled state.</param>
    private void SetEnabled(bool state)
    {
        SetEnabledWithoutRecompute(state);
        HierarchyStateChanged();
    }

    /// <summary>
    /// Updates the hierarchy state of the GameObject, its components and its children.
    /// </summary>
    private void HierarchyStateChanged()
    {
        if (IsDisposed) return;

        bool newState = _enabled && IsParentEnabled();
        // A component can be stale on an unchanged object too, as when a copy toggles it
        if (_enabledInHierarchy != newState || HasStaleComponent(newState))
        {
            _enabledInHierarchy = newState;
            foreach (Component component in GetComponents<Component>())
            {
                if (IsDisposed) return;
                if (component.IsValid() && _components.Contains(component)) component.HierarchyStateChanged();
            }
        }

        // Over a pooled snapshot, since an OnEnable this fires can change the child list; a child taken away is
        // skipped and one added already took its state from SetParent
        int count = Children.Count;
        if (count == 0) return;
        GameObject[] children = ArrayPool<GameObject>.Shared.Rent(count);
        try
        {
            Children.CopyTo(children);
            for (int i = 0; i < count; i++)
            {
                if (IsDisposed) break;
                if (children[i].IsValid() && ReferenceEquals(children[i]._parent, this))
                    children[i].HierarchyStateChanged();
            }
        }
        finally
        {
            ArrayPool<GameObject>.Shared.Return(children, clearArray: true);
        }
    }

    /// <summary>Writes Enabled without recomputing the hierarchy state, so the caller must recompute afterward.</summary>
    internal void SetEnabledWithoutRecompute(bool enabled)
    {
        MainThreadContext.AssertOwner(this, nameof(Enabled));
        _enabled = enabled;
    }

    // Checked over the live list first, so an unchanged object skips the snapshot GetComponents allocates
    private bool HasStaleComponent(bool enabledInHierarchy)
    {
        foreach (Component component in _components)
            if (component._enabledInHierarchy != (component._enabled && enabledInHierarchy)) return true;
        return false;
    }

    /// <summary>
    /// Checks if the parent of this GameObject is enabled.
    /// </summary>
    /// <returns>True if the parent is enabled or if there is no parent, false otherwise.</returns>
    private bool IsParentEnabled() => Parent.IsNotValid() || Parent.EnabledInHierarchy;

    /// <summary>
    /// Prints the GameObject hierarchy including all components and children to Debug.Log.
    /// Useful for debugging scene structure.
    /// </summary>
    public void Print()
    {
        System.Text.StringBuilder sb = new();
        sb.AppendLine("========================================");
        sb.AppendLine(CultureInfo.InvariantCulture, $"GameObject Hierarchy: {Name}");
        sb.AppendLine("========================================");
        PrintRecursive(this, sb, "", true);
        sb.AppendLine("========================================");
        Debug.Log(sb.ToString());
    }

    private static void PrintRecursive(GameObject obj, System.Text.StringBuilder sb, string indent, bool isRoot)
    {
        // Print GameObject info
        string enabledIndicator = obj.Enabled ? "" : " [DISABLED]";
        string staticIndicator = obj.IsStatic ? " [STATIC]" : "";
        sb.AppendLine(CultureInfo.InvariantCulture, $"{indent}{obj.Name}{enabledIndicator}{staticIndicator}");

        // Print additional info
        string detailIndent = indent + "  ";
        if (!string.IsNullOrEmpty(obj.Tag) && obj.Tag != "Untagged")
            sb.AppendLine(CultureInfo.InvariantCulture, $"{detailIndent}Tag: {obj.Tag}");
        if (!string.IsNullOrEmpty(obj.Layer) && obj.Layer != "Default")
            sb.AppendLine(CultureInfo.InvariantCulture, $"{detailIndent}Layer: {obj.Layer}");

        // Print Transform info
        Transform t = obj.Transform;
        sb.AppendLine(CultureInfo.InvariantCulture, $"{detailIndent}Position: {FormatVector(t.LocalPosition)} (World: {FormatVector(t.Position)})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"{detailIndent}Rotation: {FormatVector(t.LocalEulerAngles)} (World: {FormatVector(t.EulerAngles)})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"{detailIndent}Scale: {FormatVector(t.LocalScale)} (Lossy: {FormatVector(t.LossyScale)})");

        // Print Components
        var components = obj.GetComponents<Component>().ToList();
        if (components.Count > 0)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"{detailIndent}Components ({components.Count}):");
            foreach (Component? comp in components)
            {
                string compEnabled = comp.Enabled ? "" : " [DISABLED]";
                sb.AppendLine(CultureInfo.InvariantCulture, $"{detailIndent}  - {comp.GetType().Name}{compEnabled}");
            }
        }

        // Print Children
        if (obj.Children.Count > 0)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"{detailIndent}Children ({obj.Children.Count}):");
            for (int i = 0; i < obj.Children.Count; i++)
            {
                bool isLast = i == obj.Children.Count - 1;
                string childIndent = indent + (isRoot ? "  " : "  ");
                string connector = isLast ? "└─ " : "├─ ";
                string nextIndent = indent + (isRoot ? "  " : "  ") + (isLast ? "   " : "│  ");

                sb.Append(CultureInfo.InvariantCulture, $"{childIndent}{connector}");
                PrintRecursive(obj.Children[i], sb, nextIndent, false);
            }
        }
    }


    public override void OnValidate()
    {
        base.OnValidate();
        foreach (Component target in GetComponentsInChildren<Component>())
            target.OnValidate();
    }

    private static string FormatVector(Float3 v)
    {
        return $"({v.X:F2}, {v.Y:F2}, {v.Z:F2})";
    }

    /// <summary>
    /// Serializes the GameObject to a SerializedProperty.
    /// </summary>
    /// <param name="compoundTag"></param>
    /// <param name="ctx">The serialization context.</param>
    /// <returns>A SerializedProperty containing the GameObject's data.</returns>
    public void Serialize(ref EchoObject compoundTag, SerializationContext ctx)
    {
        SerializeHeader(compoundTag);

        compoundTag.Add("Identifier", new EchoObject(_identifier.ToString()));
        compoundTag.Add("Static", new EchoObject((byte)(_static ? 1 : 0)));

        compoundTag.Add("Enabled", new EchoObject((byte)(_enabled ? 1 : 0)));
        compoundTag.Add("EnabledInHierarchy", new EchoObject((byte)(_enabledInHierarchy ? 1 : 0)));

        compoundTag.Add("TagIndex", new EchoObject(TagIndex));
        compoundTag.Add("LayerIndex", new EchoObject(LayerIndex));

        compoundTag.Add("HideFlags", new EchoObject((int)HideFlags));

        compoundTag.Add("Transform", Serializer.Serialize(typeof(object), _transform, ctx));

        EchoObject components = EchoObject.NewList();
        foreach (Component comp in _components)
            components.ListAdd(Serializer.Serialize(typeof(Component), comp, ctx));
        compoundTag.Add("Components", components);

        EchoObject children = EchoObject.NewList();
        foreach (GameObject child in Children)
            children.ListAdd(Serializer.Serialize(typeof(GameObject), child, ctx));
        compoundTag.Add("Children", children);

        // One block, absent entirely for an ordinary GameObject, and a build can drop the editor-only
        // parts of it without hunting for keys scattered across the object.
        if (_prefabLink != null)
            compoundTag.Add("Prefab", Serializer.Serialize(typeof(PrefabLink), _prefabLink, ctx));
    }

    /// <summary>
    /// Deserializes the GameObject from a SerializedProperty.
    /// </summary>
    /// <param name="value">The SerializedProperty containing the GameObject's data.</param>
    /// <param name="ctx">The serialization context.</param>
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "Deserialization needs to map a serialized $type string back to a concrete component type. User game types must be preserved by the consuming application's trim configuration.")]
    public void Deserialize(EchoObject value, SerializationContext ctx)
    {
        DeserializeHeader(value);

        // Always a fresh identity - Scene restores the loaded one once the whole graph has loaded, and
        // a copy of an object must not come back wearing the original's identifier.
        // Unless the caller asked for the stored ones, which is how a load can be told which
        // serialized object each live one came from.
        LoadedIdentifier = Guid.TryParse(value["Identifier"]?.StringValue, out Guid storedId) ? storedId : Guid.Empty;
        _identifier = s_preservingIdentifiers && LoadedIdentifier != Guid.Empty ? storedId : Guid.NewGuid();
        _static = value["Static"]?.ByteValue == 1;
        _enabled = value["Enabled"]?.ByteValue == 1;
        // A live object keeps the state its world has registered, so whoever fills it in place recomputes from that
        bool inScene = Scene.IsValid();
        if (!inScene) _enabledInHierarchy = value["EnabledInHierarchy"]?.ByteValue == 1;
        TagIndex = value["TagIndex"]?.IntValue ?? 0;
        LayerIndex = value["LayerIndex"]?.IntValue ?? 0;
        HideFlags = (HideFlags)(value["HideFlags"]?.IntValue ?? 0);

        // Absent for an ordinary GameObject, which then allocates nothing for it.
        _prefabLink = value.TryGet("Prefab", out EchoObject? linkTag)
            ? Serializer.Deserialize<PrefabLink>(linkTag, ctx)
            : null;

        // A GameObject always needs a Transform. If the serialized one can't be restored (e.g. an
        // unresolved forward $id reference from a scene's flat-array + nested-children encoding), fall
        // back to a fresh Transform rather than NRE - a single bad object would otherwise throw out of
        // the serializeObj array and drop every object in the scene.
        _transform = Serializer.Deserialize<Transform>(value["Transform"], ctx) ?? new Transform();
        _transform.GameObject = this;

        // Read into an object that already has components and children, the ones the data was paired with are
        // filled in place and anything else it has is kept. A new object has none, so this is an ordinary load.
        int firstNewComponent = _components.Count;
        var existing = new HashSet<object>(_components, ReferenceEqualityComparer.Instance);
        existing.UnionWith(Children);

        EchoObject comps = value["Components"];
        // comps is null when this echo is a bare $id reference stub (an unresolved forward reference);
        // guard so such an object degrades to an empty GameObject instead of NREing out of the whole scene.
        foreach (EchoObject compTag in comps?.List ?? [])
        {
            EchoObject? typeProperty = compTag.Get("$type");
            if (typeProperty != null && !string.IsNullOrWhiteSpace(typeProperty.StringValue))
            {
                Type oType = RuntimeUtils.FindType(typeProperty.StringValue);

                if (oType == typeof(MissingComponent))
                {
                    HandleMissingComponent(compTag, ctx, existing);
                    continue;
                }

                // Deserialize against the resolved type, not the abstract Component, so a name that
                // binds to a non component type can't throw a bad cast out of the array. A user
                // constructor runs in here and can throw anything, which would otherwise drop every
                // remaining object in the scene rather than the one component that failed.
                Component? typedComponent = null;
                if (oType != null && typeof(Component).IsAssignableFrom(oType))
                {
                    try
                    {
                        typedComponent = Serializer.Deserialize(compTag, oType, ctx) as Component;
                    }
                    catch (Exception e)
                    {
                        Debug.LogException($"'{oType.Name}' on '{Name}' threw while being loaded, so it was " +
                                       $"kept as missing rather than dropping the rest of the scene.", e);
                    }
                }

                if (typedComponent.IsValid())
                {
                    if (existing.Add(typedComponent!)) AddLoadedComponent(typedComponent!);
                    continue;
                }

                // Keep the data as a MissingComponent so it survives a re-save, and back-patch any
                // object definitions Echo stored inline in it once the whole graph has loaded.
                Debug.LogWarning("Missing Component Type: " + typeProperty.StringValue + " On " + Name);
                EchoObject trapped = compTag;
                ctx.Defer(() => BackPatchTrappedDefinitions(DefinitionOf(trapped, ctx), ctx));
                // A copy onto an existing object fills the missing component it was paired with.
                MissingComponent missing = compTag.TryGet("$id", out EchoObject? missingId)
                    && ctx.IdToObject.TryGetValue(missingId!.IntValue, out object? paired) && paired is MissingComponent pairedMissing
                    ? pairedMissing
                    : new MissingComponent();
                Serializer.DeserializeInto(compTag, missing, ctx);
                if (existing.Add(missing)) AddLoadedComponent(missing);
                continue;
            }

            Component? component = Serializer.Deserialize<Component>(compTag, ctx);
            if (component.IsValid() && existing.Add(component!)) AddLoadedComponent(component!);
        }

        for (int i = firstNewComponent; i < _components.Count; i++)
        {
            _components[i].AttachToGameObject(this);
            if (!inScene) continue;
            // Joins disabled, since this object's own state is not settled yet, and the recompute enables it
            _components[i]._enabledInHierarchy = false;
            NotifyComponentAddedToScene(_components[i]);
        }

        // Children are deserialized AFTER components so the visit order matches serialization
        // (Serialize writes Components then Children). Echo's reference encoding is single-pass and
        // definition-first, so visiting out of order would turn intra-object references (e.g. a
        // component referencing another component, including across the parent/child boundary, or a
        // cyclic reference) into broken forward refs.
        EchoObject children = value["Children"];
        foreach (EchoObject childTag in children?.List ?? [])
        {
            GameObject? child;
            try
            {
                child = Serializer.Deserialize<GameObject>(childTag, ctx);
            }
            catch (Exception e)
            {
                Debug.LogException($"A child of '{Name}' threw while being loaded and was skipped.", e);
                continue;
            }
            if (child.IsNotValid() || !existing.Add(child!)) continue;
            child!._parent = this;
            Children.Add(child);
        }

        MarkSubtreeChanged();
        IndexTree();
    }

    private protected override Scene? OwningScene => Scene;

    private void CacheComponent(Component component)
    {
        Type type = component.GetType();
        if (!_componentCache.TryGetValue(type, out List<Component>? list))
            _componentCache[type] = list = [];
        list.Add(component);
    }

    private void UncacheComponent(Component component)
    {
        Type type = component.GetType();
        if (_componentCache.TryGetValue(type, out List<Component>? list) && list.Remove(component) && list.Count == 0)
            _componentCache.Remove(type);
    }

    private void AddLoadedComponent(Component component)
    {
        _components.Add(component);
        CacheComponent(component);
        IndexIdentifier(component, component.Identifier);
        MarkSubtreeChanged();
    }

    /// <summary>
    /// Attaches a component that was built and filled elsewhere at <paramref name="index"/>, then tells the scene.
    /// No requirements are added, since whatever restored it restores what it needs too.
    /// </summary>
    internal void AttachComponent(Component component, int index)
    {
        MainThreadContext.AssertOwner(this, nameof(AttachComponent));
        index = Math.Clamp(index, 0, _components.Count);
        _components.Insert(index, component);
        CacheComponent(component);
        IndexIdentifier(component, component.Identifier);
        MarkSubtreeChanged();
        component.AttachToGameObject(this);
        NotifyComponentAddedToScene(component);
    }

    /// <summary>Marks this tree and its components disabled in the hierarchy, so the next recompute sees every change.</summary>
    internal void ClearHierarchyState()
    {
        _enabledInHierarchy = false;
        foreach (Component component in _components)
            component._enabledInHierarchy = false;
        foreach (GameObject child in Children)
            child.ClearHierarchyState();
    }

    /// <summary>Recomputes enabled in hierarchy for this tree. Fires no callbacks while it is in no scene.</summary>
    internal void RecomputeHierarchyState() => HierarchyStateChanged();

    /// <summary>
    /// Attaches a bare component of the given type, for a copy to fill. Unlike <see cref="AddComponent(Type)"/> this
    /// does not pull in required components, since the object being copied already has whatever it needs. Null when
    /// the type's constructor throws, so one bad component is skipped rather than abandoning the whole copy. It joins
    /// the scene disabled, and the next recompute enables it once it holds its values.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2067:DynamicallyAccessedMembers",
        Justification = "Component types keep their parameterless constructor by contract.")]
    internal Component? AttachBareComponent(Type type)
    {
        if (!TryConstruct(type, out Component? component) || component.IsNotValid())
            return null;

        component.AttachToGameObject(this);
        component._enabledInHierarchy = false;
        AddLoadedComponent(component);
        NotifyComponentAddedToScene(component);
        return component;
    }

    // A bare reference means the definition was written inside a field that could not load it.
    private static EchoObject DefinitionOf(EchoObject data, SerializationContext ctx)
        => data.TryGet("$id", out EchoObject? id) && !HasBody(data)
           && ctx.UnresolvedDefinitions.TryGetValue(id!.IntValue, out EchoObject? definition)
            ? definition
            : data;

    private static bool HasBody(EchoObject node) => node.GetNames().Any(n => n != "$id" && n != "$type");

    /// <summary>
    /// Phase-2 recovery for objects whose definition was serialized inline inside a missing component. Runs
    /// after the whole graph is deserialized (via <see cref="SerializationContext.Defer"/>), so every
    /// reference placeholder already exists with its correct type. Walks the trapped data and, for any node
    /// that carries a body, populates the matching placeholder in place (so a $type-less object such as a
    /// GameObject - whose type came from the now-missing declared field - is still recovered), or materializes
    /// a self-describing definition that nothing else referenced. Best-effort; failures are swallowed.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "Recovery path: back-patches previously-serialized objects nested in a missing component's data. User game types must be preserved by the consuming application's trim configuration.")]
    private void BackPatchTrappedDefinitions(EchoObject? node, SerializationContext ctx)
    {
        if (node == null) return;

        if (node.TagType == EchoType.List)
        {
            foreach (EchoObject child in node.List)
                BackPatchTrappedDefinitions(child, ctx);
            return;
        }

        if (node.TagType != EchoType.Compound) return;

        if (node.TryGet("$id", out EchoObject? idTag) && HasBody(node))
        {
            int refId = idTag!.IntValue;
            // A placeholder for this id already exists (created by a typed reference elsewhere - the flat
            // scene array, a Children list, a typed field). Populate it in place; this is the only way to
            // recover a $type-less object whose body was trapped here. fullyDefinedIds guards double work.
            if (ctx.IdToObject.TryGetValue(refId, out object? placeholder) && ctx.FullyDefinedIds.Add(refId))
            {
                try { Serializer.DeserializeInto(node, placeholder, ctx); }
                catch (Exception ex) { Debug.LogWarning($"Failed to recover a reference trapped in a missing component on '{Name}': {ex.Message}"); }
                return; // DeserializeInto walked the body
            }

            // No placeholder anywhere, but self-describing (resolvable $type): materialize it standalone.
            EchoObject? typeTag = node.Get("$type");
            if (!ctx.IdToObject.ContainsKey(refId) && typeTag != null
                && !string.IsNullOrWhiteSpace(typeTag.StringValue) && RuntimeUtils.FindType(typeTag.StringValue) != null)
            {
                try { Serializer.Deserialize<object>(node, ctx); return; }
                catch (Exception ex) { Debug.LogWarning($"Failed to recover a reference trapped in a missing component on '{Name}': {ex.Message}"); }
            }
        }

        foreach (string n in node.GetNames())
        {
            if (n == "$id" || n == "$type") continue;
            BackPatchTrappedDefinitions(node[n], ctx);
        }
    }

    /// <summary>
    /// Handles a component saved in the older MissingComponent wrapper by attempting to recover it.
    /// Missing components are now saved in their original shape and never reach this.
    /// </summary>
    /// <param name="compTag">The SerializedProperty containing the component data.</param>
    /// <param name="ctx">The serialization context.</param>
    /// <param name="existing">Components already loaded onto this object, so the recovered one is not added twice.</param>
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "Recovery path: looks up a previously-missing component type by its serialized name. User game types must be preserved by the consuming application's trim configuration.")]
    private void HandleMissingComponent(EchoObject compTag, SerializationContext ctx, HashSet<object> existing)
    {
        MissingComponent? missing = Serializer.Deserialize<MissingComponent>(compTag, ctx);
        if (missing.IsNotValid()) return;

        // Recovered when its type exists again, otherwise it stays missing so the data survives another save.
        Component? component = missing!.ComponentData != null ? TryRecoverComponent(missing.ComponentData) : null;
        if (component.IsValid())
            component!._loadedIdentifier = missing._loadedIdentifier;
        else
            component = missing;

        if (existing.Add(component!)) AddLoadedComponent(component!);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "Recovery path: looks up a previously-missing component type by its serialized name. User game types must be preserved by the consuming application's trim configuration.")]
    private Component? TryRecoverComponent(EchoObject data)
    {
        string? typeName = data.Get("$type")?.StringValue;
        if (string.IsNullOrWhiteSpace(typeName)) return null;

        Type? oType = RuntimeUtils.FindType(typeName);
        if (oType == null || !typeof(Component).IsAssignableFrom(oType))
        {
            Debug.LogWarning("Missing Component Type: " + typeName + " On " + Name);
            return null;
        }

        try
        {
            return Serializer.Deserialize(data, oType) as Component;
        }
        catch (Exception e)
        {
            Debug.LogException($"'{oType.Name}' on '{Name}' threw while being recovered, so it was kept as missing.", e);
            return null;
        }
    }
}
