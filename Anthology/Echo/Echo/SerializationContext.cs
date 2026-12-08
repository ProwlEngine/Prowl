// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Echo;

public enum TypeMode
{
    /// <summary> Always include type information. </summary>
    Aggressive,
    /// <summary> Include type information only when necessary (When the type is not the expected type) </summary>
    Auto,
    /// <summary> Never include type information. (This may cause deserialization to fail if the type is not the expected type) </summary>
    None
}

/// <summary>
/// Called during serialization to optionally override how an object is serialized.
/// Return a non-null EchoObject to use that instead of normal serialization.
/// Return null to proceed with normal serialization.
/// </summary>
public delegate EchoObject? SerializeOverride(object value, SerializationContext context);

/// <summary>
/// Called during deserialization to optionally override how an EchoObject is deserialized.
/// Return (true, result) to use the result instead of normal deserialization.
/// Return (false, null) to proceed with normal deserialization.
/// </summary>
public delegate (bool handled, object? result) DeserializeOverride(EchoObject data, Type targetType, SerializationContext context);

/// <summary>
/// Holds the state of one serialize or deserialize operation: reference ids, deferred actions and override hooks.
/// </summary>
/// <remarks>
/// Not thread-safe. Use each context on one thread at a time, and give concurrent operations their own context.
/// </remarks>
public class SerializationContext
{
    internal TypeMode _typeMode = TypeMode.Auto;

    public Dictionary<object, int> ObjectToId { get; } = [with(ReferenceEqualityComparer.Instance)];
    public Dictionary<int, object> IdToObject { get; } = [];
    public int NextId { get; set; } = 1;

    /// <summary>
    /// Reads the definition with this reference id into <paramref name="target"/> instead of a new object, and
    /// resolves every reference to that id to it. Call before deserializing, with ids taken from the write's
    /// <see cref="ObjectToId"/>, to copy a graph onto objects that already exist.
    /// </summary>
    public void ReadInto(int id, object target) => IdToObject[id] = target;

    /// <summary>
    /// Reference ids whose full definition has already been deserialized. Lets the deserializer tell a
    /// forward-reference placeholder (still awaiting its definition) apart from an already-populated
    /// instance, and detect a duplicate definition for the same id.
    /// </summary>
    public HashSet<int> FullyDefinedIds { get; } = [];

    /// <summary>
    /// Definitions whose <c>$type</c> could not be resolved, by reference id. Lets a caller that can
    /// stand in for a missing type recover the data when only a reference to it reached that caller.
    /// </summary>
    public Dictionary<int, EchoObject> UnresolvedDefinitions { get; } = [];

    private List<Action>? _deferredActions;
    private int _deserializeDepth;
    private int _serializeDepth;
    private bool _runningDeferred;

    /// <summary>The value given to the outermost Serialize call, which the reference rule always writes in full.</summary>
    public object? Root { get; private set; }

    /// <summary>Writes every reference by value, for exports that must not depend on the reference rule's store.</summary>
    public bool IgnoreReferenceRule { get; set; }

    /// <summary>Asks the reference rule about the root too, for writing a single value that is a reference, not an object being saved.</summary>
    public bool RootByReference { get; set; }

    internal bool IsOutermostSerialize => _serializeDepth == 1;

    internal void EnterSerialize(object value)
    {
        if (_serializeDepth++ == 0) Root = value;
    }

    internal void ExitSerialize()
    {
        if (--_serializeDepth == 0) Root = null;
    }

    /// <summary>
    /// Queues work to run after the whole object graph has finished deserializing (once every reference
    /// placeholder exists with its correct type). Used to recover data whose definition was serialized
    /// inline somewhere that couldn't be deserialized in the normal pass (e.g. inside a missing component).
    /// Runs automatically before the root object's OnAfterDeserialize, or when the outermost
    /// Deserialize/DeserializeInto call using this context returns.
    /// </summary>
    public void Defer(Action action) => (_deferredActions ??= []).Add(action);

    // Called by the deserializer around every call so deferred actions can fire once the OUTERMOST call
    // (whichever overload, whatever context) unwinds - not per nested field, and not re-entrantly while
    // deferred actions are themselves deserializing.
    internal bool IsOutermostDeserialize => _deserializeDepth == 1;
    internal void EnterDeserialize() => _deserializeDepth++;
    internal void ExitDeserialize()
    {
        if (--_deserializeDepth == 0)
            RunDeferredActions();
    }

    /// <summary>Runs (and drains) all deferred actions, including any queued while running earlier ones.</summary>
    public void RunDeferredActions()
    {
        if (_runningDeferred) return;
        _runningDeferred = true;
        try
        {
            while (_deferredActions is { Count: > 0 })
            {
                List<Action> batch = _deferredActions;
                _deferredActions = null;
                foreach (Action action in batch)
                    action();
            }
        }
        finally { _runningDeferred = false; }
    }

    /// <summary>
    /// Optional override for serialization. When set, this is called before normal serialization.
    /// If it returns a non-null EchoObject, that is used as the serialized data (type wrapping still applies).
    /// If it returns null, normal serialization proceeds.
    /// </summary>
    public SerializeOverride? OnSerialize { get; set; }

    /// <summary>
    /// Optional override for deserialization. When set, this is called before normal deserialization.
    /// If it returns (true, result), the result is used directly.
    /// If it returns (false, null), normal deserialization proceeds.
    /// </summary>
    public DeserializeOverride? OnDeserialize { get; set; }

    /// <summary>
    /// Optional resolver for references that point outside the graph being serialized. When set, Echo
    /// links to those objects by a stable key instead of inlining them. See <see cref="IExternalReferenceResolver"/>.
    /// </summary>
    public IExternalReferenceResolver? ExternalReferences { get; set; }

    public SerializationContext(TypeMode typeMode = TypeMode.Auto)
    {
        // Ids start at 1; id 0 is left free so external/hand-authored data using a 0-based id scheme
        // resolves normally instead of colliding with a reserved sentinel.
        _typeMode = typeMode;
        NextId = 1;
    }
}
