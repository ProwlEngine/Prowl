// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;

using Xunit;

using static Prowl.Echo.Test.RoundtripTestHelpers;

namespace Prowl.Echo.Test;

// Subclasses of dictionaries whose own type parameters are not the key and value types, most often because they have none.
public class DictionarySubclass_Tests
{
    public class Tags : Dictionary<string, int> { }
    public class Slots : Dictionary<int, string> { public string Name = ""; public List<int> entries = []; }
    public class SortedTags : SortedDictionary<string, int> { }
    public class ConcurrentTags : ConcurrentDictionary<string, int> { }
    public class ByName<T> : Dictionary<string, T> { }
    public class Table<TKey, TValue, TOther> : Hashtable { }
    public class Swapped<TValue, TKey> : Dictionary<TKey, TValue> where TKey : notnull { }

    public class ComparerTags : Dictionary<string, int>
    {
        public ComparerTags() { }
        public ComparerTags(IEqualityComparer<string> comparer) : base(comparer) { }
    }

    public class IgnoreCaseTags : Dictionary<string, int>
    {
        public IgnoreCaseTags() : base(StringComparer.OrdinalIgnoreCase) { }
    }

    public class PrivateConstructorTags : Dictionary<string, int>
    {
        private PrivateConstructorTags() { }
        public static PrivateConstructorTags Create() => new() { ["a"] = 1 };
    }

    private static void AssertEntriesSurvive<T>(T dictionary) where T : class, IDictionary
    {
        foreach (Func<T, T> roundtrip in new Func<T, T>[] { Roundtrip, RoundtripText, RoundtripJson, RoundtripBinary })
        {
            T back = roundtrip(dictionary);
            Assert.IsType<T>(back);
            Assert.Equal(dictionary.Count, back.Count);
            foreach (DictionaryEntry entry in dictionary)
                Assert.Equal(entry.Value, back[entry.Key]);
        }
    }

    [Fact]
    public void NonGenericSubclass_KeepsEntries()
    {
        AssertEntriesSurvive(new Tags { ["a"] = 1, ["$id"] = 2, [""] = 3 });
        AssertEntriesSurvive(new Slots { [1] = "one", [2] = "two" });
        AssertEntriesSurvive(new SortedTags { ["b"] = 2, ["a"] = 1 });
        AssertEntriesSurvive(new ConcurrentTags { ["a"] = 1 });
        AssertEntriesSurvive(new Tags());
    }

    [Fact]
    public void NonGenericSubclass_WithPrivateConstructor_KeepsEntries() => AssertEntriesSurvive(PrivateConstructorTags.Create());

    [Fact]
    public void GenericSubclass_WithOtherTypeParameters_KeepsEntries()
    {
        AssertEntriesSurvive(new ByName<int> { ["a"] = 1 });
        AssertEntriesSurvive(new Swapped<int, string> { ["a"] = 1 });
        AssertEntriesSurvive(new Table<string, int, bool> { ["a"] = 1 });
    }

    [Fact]
    public void NonGenericSubclass_KeepsComparer()
    {
        var passedIn = new ComparerTags(StringComparer.OrdinalIgnoreCase) { ["Hello"] = 1 };
        AssertEntriesSurvive(passedIn);
        Assert.Equal(1, Roundtrip(passedIn)["HELLO"]);

        // Has no constructor taking a comparer, so its own constructor has to supply it.
        var builtIn = new IgnoreCaseTags { ["Hello"] = 1 };
        AssertEntriesSurvive(builtIn);
        Assert.Equal(1, Roundtrip(builtIn)["HELLO"]);
    }

    [Fact]
    public void NonGenericSubclass_InFields_KeepsTypeAndSharing()
    {
        var tags = new Tags { ["a"] = 1 };
        Holder back = Roundtrip(new Holder { Declared = tags, AsBase = tags });
        Assert.Equal(1, Assert.IsType<Tags>(back.AsBase)["a"]);
        Assert.Same(back.Declared, back.AsBase);
    }

    public class Holder { public Tags? Declared; public Dictionary<string, int>? AsBase; }

    public class RawEntriesSlots : Dictionary<int, string> { public string Name = ""; public EchoObject? entries; }

    [Fact]
    public void NonGenericSubclass_SavedAsPlainObject_StillReadsItsFields()
    {
        // A list field is stored as a compound, so one called "entries" is not taken for the dictionary's own entries.
        EchoObject saved = EchoObject.ReadFromString("""{ "$id": 1, "Name": "x", "entries": { "$id": 2, "$values": [ 5 ] } }""");

        Slots back = Serializer.Deserialize<Slots>(saved)!;
        Assert.Empty(back);
        Assert.Equal("x", back.Name);
        Assert.Equal([5], back.entries);

        // An EchoObject field holding a list is written bare (not wrapped in "$values"), so legacy saves must still fall back.
        EchoObject rawWithName = EchoObject.ReadFromString("""{ "$id": 1, "Name": "x", "entries": [ 5 ] }""");
        RawEntriesSlots rawBack = Serializer.Deserialize<RawEntriesSlots>(rawWithName)!;
        Assert.Empty(rawBack);
        Assert.Equal("x", rawBack.Name);
        Assert.Equal(5, Assert.Single(rawBack.entries!.List).IntValue);

        EchoObject rawEmptyWithName = EchoObject.ReadFromString("""{ "$id": 1, "Name": "x", "entries": [] }""");
        RawEntriesSlots rawEmptyBack = Serializer.Deserialize<RawEntriesSlots>(rawEmptyWithName)!;
        Assert.Empty(rawEmptyBack);
        Assert.Equal("x", rawEmptyBack.Name);
        Assert.Empty(rawEmptyBack.entries!.List);

        EchoObject rawOnly = EchoObject.ReadFromString("""{ "$id": 1, "entries": [ 5 ] }""");
        RawEntriesSlots rawOnlyBack = Serializer.Deserialize<RawEntriesSlots>(rawOnly)!;
        Assert.Empty(rawOnlyBack);
        Assert.Equal(5, Assert.Single(rawOnlyBack.entries!.List).IntValue);

        // DeserializeInto preserves legacy field loading on existing non-generic dictionary instances.
        var target = new RawEntriesSlots();
        Serializer.DeserializeInto(rawWithName, target);
        Assert.Equal("x", target.Name);
        Assert.Equal(5, Assert.Single(target.entries!.List).IntValue);
    }

    [Fact]
    public void NonGenericSubclass_ThatCannotBeCreated_ReadsAsNullAndKeepsItsNeighbors()
    {
        var ctx = new SerializationContext();
        var list = new List<Dictionary<string, int>> { new() { ["ok"] = 1 }, new NoDefaultConstructorTags(1) { ["a"] = 1 } };
        List<Dictionary<string, int>> back = Serializer.Deserialize<List<Dictionary<string, int>>>(Serializer.Serialize(list), ctx)!;

        Assert.Equal(1, back[0]["ok"]);
        Assert.Null(back[1]);
        Assert.Equal(SerializationErrorKind.Instance, Assert.Single(ctx.Errors).Kind);
    }

    public class NoDefaultConstructorTags : Dictionary<string, int> { public NoDefaultConstructorTags(int unused) { } }

    [Fact]
    public void GenericSubclass_ThatCannotBeCreated_LeavesFieldAtItsDefault()
    {
        EchoObject saved = Serializer.Serialize(new DefaultHolder { Map = new NoDefaultConstructorByName<int>(1) });
        Assert.NotNull(Serializer.Deserialize<DefaultHolder>(saved)!.Map);
    }

    public class NoDefaultConstructorByName<T> : Dictionary<string, T> { public NoDefaultConstructorByName(int unused) { } }
    public class DefaultHolder { public Dictionary<string, int> Map = []; }

    public class AppendOnlyMap<TKey, TValue> : Dictionary<TKey, TValue>, IDictionary where TKey : notnull
    {
        void IDictionary.Clear() => throw new NotSupportedException();
    }

    [Fact]
    public void GenericSubclass_WithThrowingClear_WhenEmpty_StillRoundtrips()
        => Assert.Equal(1, Roundtrip(new AppendOnlyMap<string, int> { ["a"] = 1 })["a"]);

    [Fact]
    public void NonGenericSubclass_FromDataThatIsNotACompound_ReadsAsNull()
        => Assert.Null(Serializer.Deserialize<Tags>(new EchoObject(5)));

    public class SelfWritingTags : Dictionary<string, int>, ISerializable
    {
        public void Serialize(ref EchoObject compound, SerializationContext ctx) => compound["count"] = new EchoObject(Count);
        public void Deserialize(EchoObject value, SerializationContext ctx) => this["count"] = value["count"].IntValue;
    }

    public class CallbackTags : Dictionary<string, int>, ISerializationCallbackReceiver
    {
        public List<string> SavedKeys = [];
        public void OnBeforeSerialize() => SavedKeys = [.. Keys];
        public void OnAfterDeserialize() { foreach (string key in SavedKeys) Add(key, key.Length); }
    }

    [Fact]
    public void NonGenericSubclass_LeftToOtherFormats_StillRoundtrips()
    {
        Assert.Equal(2, Roundtrip(new SelfWritingTags { ["a"] = 1, ["b"] = 2 })["count"]);

        EchoObject saved = Serializer.Serialize(new CallbackTags { ["abc"] = 3 });
        Assert.False(saved.Contains("entries"));
        Assert.Equal(3, Assert.Single(Serializer.Deserialize<CallbackTags>(saved)!).Value);

        Assert.Equal(5, Roundtrip(new FixedTags { Number = 5 }).Number);
        Assert.Equal(1, Roundtrip(new ReadOnlyTags())["a"]);
        Assert.Equal(1, Roundtrip(new IndirectReadOnlyTags())["a"]);

        UserScores scoresBack = Roundtrip(new UserScores { Label = "round", ["a"] = 1 });
        Assert.Equal("round", scoresBack.Label);
        Assert.Equal(1, scoresBack["a"]);
    }

    public class UserMap<TKey, TValue> : IDictionary<TKey, TValue>, IDictionary where TKey : notnull
    {
        public Dictionary<TKey, TValue> Inner = [];
        public string Label = "";

        public TValue this[TKey key] { get => Inner[key]; set => Inner[key] = value; }
        object? IDictionary.this[object key] { get => ((IDictionary)Inner)[key]; set => ((IDictionary)Inner)[key] = value; }
        public ICollection<TKey> Keys => Inner.Keys;
        public ICollection<TValue> Values => Inner.Values;
        ICollection IDictionary.Keys => ((IDictionary)Inner).Keys;
        ICollection IDictionary.Values => ((IDictionary)Inner).Values;
        public int Count => Inner.Count;
        public bool IsReadOnly => false;
        bool IDictionary.IsFixedSize => false;
        bool ICollection.IsSynchronized => false;
        object ICollection.SyncRoot => ((ICollection)Inner).SyncRoot;
        public void Add(TKey key, TValue value) => Inner.Add(key, value);
        public void Add(KeyValuePair<TKey, TValue> item) => ((ICollection<KeyValuePair<TKey, TValue>>)Inner).Add(item);
        void IDictionary.Add(object key, object? value) => ((IDictionary)Inner).Add(key, value);
        public void Clear() => Inner.Clear();
        public bool Contains(KeyValuePair<TKey, TValue> item) => ((ICollection<KeyValuePair<TKey, TValue>>)Inner).Contains(item);
        public bool ContainsKey(TKey key) => Inner.ContainsKey(key);
        bool IDictionary.Contains(object key) => ((IDictionary)Inner).Contains(key);
        public void CopyTo(KeyValuePair<TKey, TValue>[] array, int arrayIndex) => ((ICollection<KeyValuePair<TKey, TValue>>)Inner).CopyTo(array, arrayIndex);
        void ICollection.CopyTo(Array array, int index) => ((ICollection)Inner).CopyTo(array, index);
        public bool Remove(TKey key) => Inner.Remove(key);
        public bool Remove(KeyValuePair<TKey, TValue> item) => ((ICollection<KeyValuePair<TKey, TValue>>)Inner).Remove(item);
        void IDictionary.Remove(object key) => ((IDictionary)Inner).Remove(key);
        public bool TryGetValue(TKey key, out TValue value) => Inner.TryGetValue(key, out value);
        public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator() => Inner.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => Inner.GetEnumerator();
        IDictionaryEnumerator IDictionary.GetEnumerator() => ((IDictionary)Inner).GetEnumerator();
    }

    public class UserScores : UserMap<string, int> { }

    [FixedEchoStructure]
    public class FixedTags : Dictionary<string, int> { public int Number; }

    public class ReadOnlyTags : ReadOnlyDictionary<string, int>
    {
        public ReadOnlyTags() : base(new Dictionary<string, int> { ["a"] = 1 }) { }
    }

    public class ReadOnlyByName<T>(T value) : ReadOnlyDictionary<string, T>(new Dictionary<string, T> { ["a"] = value }) { }
    public class IndirectReadOnlyTags() : ReadOnlyByName<int>(1) { }

    [Fact]
    public void DictionaryWithoutOneKeyAndValueType_IsNotTreatedAsOne()
    {
        Assert.False(Serializer.Serialize(new Hashtable { ["a"] = 1 }).Contains("entries"));

        var twoMaps = new TwoMaps { ["a"] = 1 };
        twoMaps.Name = "x";
        Assert.False(Serializer.Serialize(twoMaps).Contains("entries"));
        Assert.Equal("x", Roundtrip(twoMaps).Name);
    }

    // A dictionary of string to int that also claims to be one of int to string.
    public class TwoMaps : Dictionary<string, int>, IDictionary<int, string>
    {
        public string Name = "";

        string IDictionary<int, string>.this[int key] { get => ""; set { } }
        ICollection<int> IDictionary<int, string>.Keys => [];
        ICollection<string> IDictionary<int, string>.Values => [];
        int ICollection<KeyValuePair<int, string>>.Count => 0;
        bool ICollection<KeyValuePair<int, string>>.IsReadOnly => true;
        void IDictionary<int, string>.Add(int key, string value) { }
        bool IDictionary<int, string>.ContainsKey(int key) => false;
        bool IDictionary<int, string>.Remove(int key) => false;
        bool IDictionary<int, string>.TryGetValue(int key, out string value) { value = ""; return false; }
        void ICollection<KeyValuePair<int, string>>.Add(KeyValuePair<int, string> item) { }
        void ICollection<KeyValuePair<int, string>>.Clear() { }
        bool ICollection<KeyValuePair<int, string>>.Contains(KeyValuePair<int, string> item) => false;
        void ICollection<KeyValuePair<int, string>>.CopyTo(KeyValuePair<int, string>[] array, int arrayIndex) { }
        bool ICollection<KeyValuePair<int, string>>.Remove(KeyValuePair<int, string> item) => false;
        IEnumerator<KeyValuePair<int, string>> IEnumerable<KeyValuePair<int, string>>.GetEnumerator() { yield break; }
    }
}
