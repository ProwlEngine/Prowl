// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections;
using System.Collections.ObjectModel;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

using Xunit;

using static Prowl.Echo.Test.RoundtripTestHelpers;

namespace Prowl.Echo.Test;

// Subclasses of built-in collections whose own type parameters are not the element type, most often because they have none.
public class CollectionSubclass_Tests
{
    public class Names : List<string> { public string Label = ""; }
    public class Scores : List<int> { }
    public class Ids : HashSet<int> { }
    public class Tags : HashSet<string>
    {
        public Tags() { }
        public Tags(IEqualityComparer<string> comparer) : base(comparer) { }
    }
    public class IgnoreCaseTags : HashSet<string>
    {
        public IgnoreCaseTags() : base(StringComparer.OrdinalIgnoreCase) { }
    }
    public class WorkQueue : Queue<int> { }
    public class UndoStack : Stack<string> { }
    public class Chain : LinkedList<int> { }
    public class Ranked : SortedSet<int> { }
    public class Items : Collection<string> { }
    public class Watched : ObservableCollection<int> { }
    public record class KeyedItem
    {
        public string Id = "";
        public int Value;
        public KeyedItem() { }
        public KeyedItem(string id, int value) { Id = id; Value = value; }
    }
    public class KeyedItems : KeyedCollection<string, KeyedItem>
    {
        protected override string GetKeyForItem(KeyedItem item) => item.Id;
    }

    public class TaggedList<T> : List<string> { }
    public class SwappedList<TUnused, TItem> : List<TItem> { }
    public class SwappedQueue<TUnused, TItem> : Queue<TItem> { }
    public class SwappedStack<TUnused, TItem> : Stack<TItem> { }
    public class SwappedSet<TUnused, TItem> : HashSet<TItem> { }
    public class SwappedLinked<TUnused, TItem> : LinkedList<TItem> { }

    public class PrivateList : List<string>
    {
        private PrivateList() { }
        public static PrivateList Create() => new() { "a", "b" };
    }
    public class PrivateHashSet : HashSet<int>
    {
        private PrivateHashSet() { }
        public static PrivateHashSet Create() => new() { 1, 2 };
    }
    public class PrivateQueue : Queue<int>
    {
        private PrivateQueue() { }
        public static PrivateQueue Create()
        {
            var q = new PrivateQueue();
            q.Enqueue(1);
            q.Enqueue(2);
            return q;
        }
    }
    public class PrivateStack : Stack<string>
    {
        private PrivateStack() { }
        public static PrivateStack Create()
        {
            var s = new PrivateStack();
            s.Push("a");
            s.Push("b");
            return s;
        }
    }
    public class PrivateLinked : LinkedList<int>
    {
        private PrivateLinked() { }
        public static PrivateLinked Create()
        {
            var l = new PrivateLinked();
            l.AddLast(1);
            l.AddLast(2);
            return l;
        }
    }
    public class PrivateCollection : Collection<string>
    {
        private PrivateCollection() { }
        public static PrivateCollection Create() => new() { "a", "b" };
    }

    private static void AssertItemsSurvive<T, TItem>(T collection) where T : class, IEnumerable<TItem>
    {
        TItem[] expected = collection.ToArray();
        foreach (Func<T, T> roundtrip in new Func<T, T>[] { Roundtrip, RoundtripText, RoundtripJson, RoundtripBinary })
        {
            T back = roundtrip(collection);
            Assert.IsType<T>(back);
            Assert.Equal(expected, back.ToArray());
        }
    }

    [Fact]
    public void NonGenericSubclasses_KeepItems()
    {
        AssertItemsSurvive<Names, string>(new Names { "a", "b" });
        AssertItemsSurvive<Names, string>(new Names());
        AssertItemsSurvive<Scores, int>(new Scores { 1, 2, 3 });
        AssertItemsSurvive<Ids, int>(new Ids { 10, 20 });
        AssertItemsSurvive<Tags, string>(new Tags { "x", "y" });
        var q = new WorkQueue(); q.Enqueue(1); q.Enqueue(2);
        AssertItemsSurvive<WorkQueue, int>(q);
        var s = new UndoStack(); s.Push("first"); s.Push("second");
        AssertItemsSurvive<UndoStack, string>(s);
        var l = new Chain(); l.AddLast(3); l.AddLast(4);
        AssertItemsSurvive<Chain, int>(l);
        AssertItemsSurvive<Ranked, int>(new Ranked { 5, 1, 3 });
        AssertItemsSurvive<Items, string>(new Items { "one", "two" });
        AssertItemsSurvive<Watched, int>(new Watched { 7, 8 });
        AssertItemsSurvive<KeyedItems, KeyedItem>(new KeyedItems { new("k1", 1), new("k2", 2) });
    }

    [Fact]
    public void NonGenericSubclasses_WithPrivateConstructors_KeepItems()
    {
        AssertItemsSurvive<PrivateList, string>(PrivateList.Create());
        AssertItemsSurvive<PrivateHashSet, int>(PrivateHashSet.Create());
        AssertItemsSurvive<PrivateQueue, int>(PrivateQueue.Create());
        AssertItemsSurvive<PrivateStack, string>(PrivateStack.Create());
        AssertItemsSurvive<PrivateLinked, int>(PrivateLinked.Create());
        AssertItemsSurvive<PrivateCollection, string>(PrivateCollection.Create());
    }

    [Fact]
    public void GenericSubclasses_WithOtherTypeParameters_KeepItems()
    {
        AssertItemsSurvive<TaggedList<int>, string>(new TaggedList<int> { "a", "b" });
        AssertItemsSurvive<SwappedList<bool, int>, int>(new SwappedList<bool, int> { 1, 2 });
        var q = new SwappedQueue<bool, int>(); q.Enqueue(1); q.Enqueue(2);
        AssertItemsSurvive<SwappedQueue<bool, int>, int>(q);
        var s = new SwappedStack<bool, string>(); s.Push("a"); s.Push("b");
        AssertItemsSurvive<SwappedStack<bool, string>, string>(s);
        AssertItemsSurvive<SwappedSet<bool, int>, int>(new SwappedSet<bool, int> { 3, 4 });
        var l = new SwappedLinked<bool, int>(); l.AddLast(5); l.AddLast(6);
        AssertItemsSurvive<SwappedLinked<bool, int>, int>(l);
    }

    [Fact]
    public void HashSetSubclass_KeepsComparer()
    {
        var passedIn = new Tags(StringComparer.OrdinalIgnoreCase) { "Hello" };
        AssertItemsSurvive<Tags, string>(passedIn);
        Assert.Contains("HELLO", Roundtrip(passedIn));

        var builtIn = new IgnoreCaseTags { "Hello" };
        AssertItemsSurvive<IgnoreCaseTags, string>(builtIn);
        Assert.Contains("HELLO", Roundtrip(builtIn));
    }

    [Fact]
    public void BareList_HashSet_Loads()
    {
        EchoObject intList = EchoObject.ReadFromString("[ 1, 2, 3 ]");
        HashSet<int> ints = Serializer.Deserialize<HashSet<int>>(intList)!;
        Assert.Equal([1, 2, 3], ints.OrderBy(x => x));

        EchoObject strList = EchoObject.ReadFromString("[ \"a\", \"b\" ]");
        HashSet<string> strs = Serializer.Deserialize<HashSet<string>>(strList)!;
        Assert.Equal(["a", "b"], strs.OrderBy(x => x));

        Ids ids = Serializer.Deserialize<Ids>(intList)!;
        Assert.Equal([1, 2, 3], ids.OrderBy(x => x));
    }

    [Fact]
    public void NonGenericSubclass_InFields_KeepsTypeAndSharing()
    {
        var names = new Names { "a" };
        Holder back = Roundtrip(new Holder { Declared = names, AsBase = names });
        Assert.Equal(["a"], Assert.IsType<Names>(back.AsBase));
        Assert.Same(back.Declared, back.AsBase);
    }

    public class Holder { public Names? Declared; public List<string>? AsBase; }

    [Fact]
    public void NonGenericSubclass_SavedAsPlainObject_StillReadsFields()
    {
        EchoObject saved = EchoObject.ReadFromString("""{ "$id": 1, "Label": "old" }""");
        Names back = Serializer.Deserialize<Names>(saved)!;
        Assert.Empty(back);
        Assert.Equal("old", back.Label);
    }

    [Fact]
    public void NonGenericSubclass_FromPrimitiveData_ReadsAsNull()
    {
        Assert.Null(Serializer.Deserialize<Names>(new EchoObject(5)));
        Assert.Null(Serializer.Deserialize<Ids>(new EchoObject(5)));
        Assert.Null(Serializer.Deserialize<WorkQueue>(new EchoObject(5)));
        Assert.Null(Serializer.Deserialize<UndoStack>(new EchoObject(5)));
        Assert.Null(Serializer.Deserialize<Chain>(new EchoObject(5)));
        Assert.Null(Serializer.Deserialize<Items>(new EchoObject(5)));
    }

    [Fact]
    public void NonGenericSubclass_ThatCannotBeCreated_ReadsAsNullAndKeepsNeighbors()
    {
        var ctx = new SerializationContext();
        var list = new List<List<string>> { new() { "ok" }, new NoDefaultList(1) { "a" } };
        List<List<string>> back = Serializer.Deserialize<List<List<string>>>(Serializer.Serialize(list), ctx)!;

        Assert.Equal(["ok"], back[0]);
        Assert.Null(back[1]);
        Assert.Equal(SerializationErrorKind.Instance, Assert.Single(ctx.Errors).Kind);
    }

    public class NoDefaultList : List<string> { public NoDefaultList(int unused) { } }

    [Fact]
    public void NonGenericCollectionSubclass_ThatCannotBeCreated_ReadsAsNullAndKeepsNeighbors()
    {
        var ctx = new SerializationContext();
        var list = new List<Collection<string>> { new() { "ok" }, new NoDefaultCollection(1) { "a" } };
        List<Collection<string>> back = Serializer.Deserialize<List<Collection<string>>>(Serializer.Serialize(list), ctx)!;

        Assert.Equal(["ok"], back[0]);
        Assert.Null(back[1]);
        Assert.Equal(SerializationErrorKind.Instance, Assert.Single(ctx.Errors).Kind);
    }

    public class NoDefaultCollection : Collection<string> { public NoDefaultCollection(int unused) { } }

    [Fact]
    public void GenericSubclass_ThatCannotBeCreated_LeavesFieldAtDefault()
    {
        EchoObject saved = Serializer.Serialize(new DefaultHolder { Items = new NoDefaultTagged<int>(1) });
        Assert.NotNull(Serializer.Deserialize<DefaultHolder>(saved)!.Items);
    }

    public class NoDefaultTagged<T> : List<string> { public NoDefaultTagged(int unused) { } }
    public class DefaultHolder { public List<string> Items = []; }

    public class SelfWritingNames : List<string>, ISerializable
    {
        public void Serialize(ref EchoObject compound, SerializationContext ctx) => compound["count"] = new EchoObject(Count);
        public void Deserialize(EchoObject value, SerializationContext ctx) { for (int i = 0; i < value["count"].IntValue; i++) Add($"i{i}"); }
    }

    public class CallbackNames : List<string>, ISerializationCallbackReceiver
    {
        public string Joined = "";
        public void OnBeforeSerialize() => Joined = string.Join(",", this);
        public void OnAfterDeserialize() { if (Joined.Length > 0) AddRange(Joined.Split(',')); }
    }

    [FixedEchoStructure]
    public class FixedNames : List<string> { public int Number; }

    public class ReadOnlyNames : ReadOnlyCollection<string>
    {
        public ReadOnlyNames() : base(["a"]) { }
    }

    public class ReadOnlyByType<T>(IList<T> list) : ReadOnlyCollection<T>(list) { }
    public class IndirectReadOnlyNames() : ReadOnlyByType<string>(["a"]) { }

    public class UserList<T> : ICollection<T>
    {
        public List<T> Inner = [];
        public string Label = "";
        public int Count => Inner.Count;
        public bool IsReadOnly => false;
        public void Add(T item) => Inner.Add(item);
        public void Clear() => Inner.Clear();
        public bool Contains(T item) => Inner.Contains(item);
        public void CopyTo(T[] array, int arrayIndex) => Inner.CopyTo(array, arrayIndex);
        public bool Remove(T item) => Inner.Remove(item);
        public IEnumerator<T> GetEnumerator() => Inner.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public class UserNames : UserList<string> { }

    public class TwoCollections : Collection<string>, ICollection<int>
    {
        public string Label = "";
        int ICollection<int>.Count => 0;
        bool ICollection<int>.IsReadOnly => true;
        void ICollection<int>.Add(int item) { }
        void ICollection<int>.Clear() { }
        bool ICollection<int>.Contains(int item) => false;
        void ICollection<int>.CopyTo(int[] array, int arrayIndex) { }
        bool ICollection<int>.Remove(int item) => false;
        IEnumerator<int> IEnumerable<int>.GetEnumerator() { yield break; }
    }

    public class TwoListCollections : List<string>, ICollection<int>
    {
        public string Label = "";
        int ICollection<int>.Count => 0;
        bool ICollection<int>.IsReadOnly => true;
        void ICollection<int>.Add(int item) { }
        void ICollection<int>.Clear() { }
        bool ICollection<int>.Contains(int item) => false;
        void ICollection<int>.CopyTo(int[] array, int arrayIndex) { }
        bool ICollection<int>.Remove(int item) => false;
        IEnumerator<int> IEnumerable<int>.GetEnumerator() { yield break; }
    }

    public class SelfWritingItems : Collection<string>, ISerializable
    {
        public void Serialize(ref EchoObject compound, SerializationContext ctx) => compound["count"] = new EchoObject(Count);
        public void Deserialize(EchoObject value, SerializationContext ctx) { for (int i = 0; i < value["count"].IntValue; i++) Add($"c{i}"); }
    }

    public class SelfWritingStack<T> : Stack<T>, ISerializable
    {
        public string Note = "";
        public void Serialize(ref EchoObject compound, SerializationContext ctx) => compound["note"] = new EchoObject(Note);
        public void Deserialize(EchoObject value, SerializationContext ctx) => Note = value["note"].StringValue;
    }

    public class Jobs<T> : Queue<T> { public string Label = ""; }

    public class Bag<T>(IEnumerable<T> items) : List<T>(items) { }

    public class DefaultTags : List<string> { public DefaultTags() { Add("a"); } }
    public class DefaultSet : HashSet<string> { public DefaultSet() { Add("a"); } }
    public class DefaultQueue : Queue<int> { public DefaultQueue() { Enqueue(1); } }
    public class DefaultStack : Stack<string> { public DefaultStack() { Push("a"); } }
    public class DefaultChain : LinkedList<int> { public DefaultChain() { AddLast(1); } }
    public class DefaultItems : Collection<string> { public DefaultItems() { Add("a"); } }
    public class DefaultSortedSet : SortedSet<int> { public DefaultSortedSet() { Add(1); } }
    public class DefaultKeyedItems : KeyedCollection<string, KeyedItem>
    {
        public DefaultKeyedItems() { Add(new KeyedItem("init", 0)); }
        protected override string GetKeyForItem(KeyedItem item) => item.Id;
    }
    public class DefaultDict : Dictionary<string, int> { public DefaultDict() { Add("a", 1); } }

    public class AppendOnlyLog<T> : ICollection<T>
    {
        private readonly List<T> _items = [];
        public int Count => _items.Count;
        public bool IsReadOnly => false;
        public void Add(T item) => _items.Add(item);
        void ICollection<T>.Clear() => throw new NotSupportedException("Explicit Clear should not be called.");
        public bool Contains(T item) => _items.Contains(item);
        public void CopyTo(T[] array, int arrayIndex) => _items.CopyTo(array, arrayIndex);
        public bool Remove(T item) => _items.Remove(item);
        public IEnumerator<T> GetEnumerator() => _items.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public class DefaultExplicitClearTags<T> : ICollection<T>
    {
        private readonly List<T> _items = [default!];
        public int Count => _items.Count;
        public bool IsReadOnly => false;
        public void Add(T item) => _items.Add(item);
        void ICollection<T>.Clear() => _items.Clear();
        public bool Contains(T item) => _items.Contains(item);
        public void CopyTo(T[] array, int arrayIndex) => _items.CopyTo(array, arrayIndex);
        public bool Remove(T item) => _items.Remove(item);
        public IEnumerator<T> GetEnumerator() => _items.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void GenericCollection_WithExplicitClear_StillRoundtrips()
    {
        AppendOnlyLog<int> back = Roundtrip(new AppendOnlyLog<int> { 1, 2 });
        Assert.Equal([1, 2], back);

        var prepopulated = new DefaultExplicitClearTags<int>();
        prepopulated.Remove(0);
        prepopulated.Add(42);
        Assert.Equal(new[] { 42 }, Roundtrip(prepopulated).ToArray());
    }

    [Fact]
    public void GenericSubclass_WithItemsConstructorOnly_StillRoundtrips()
    {
        Bag<string> back = Roundtrip(new Bag<string>(["x", "y"]));
        Assert.Equal(["x", "y"], back);
    }

    [Fact]
    public void Subclasses_ThatPrepopulateInConstructor_DoNotDuplicateOrRestoreRemovedItems()
    {
        var list = Roundtrip(Roundtrip(new DefaultTags()));
        Assert.Equal(new[] { "a" }, list.ToArray());

        var set = new DefaultSet();
        set.Remove("a");
        Assert.Empty(Roundtrip(set));

        var queue = Roundtrip(Roundtrip(new DefaultQueue()));
        Assert.Equal(new[] { 1 }, queue.ToArray());

        var stack = Roundtrip(Roundtrip(new DefaultStack()));
        Assert.Equal(new[] { "a" }, stack.ToArray());

        var chain = Roundtrip(Roundtrip(new DefaultChain()));
        Assert.Equal(new[] { 1 }, chain.ToArray());

        var items = Roundtrip(Roundtrip(new DefaultItems()));
        Assert.Equal(new[] { "a" }, items.ToArray());

        var sorted = new DefaultSortedSet();
        sorted.Remove(1);
        Assert.Empty(Roundtrip(sorted));

        var keyed = Roundtrip(Roundtrip(new DefaultKeyedItems()));
        Assert.Single(keyed);
        Assert.Equal("init", keyed[0].Id);

        var dict = new DefaultDict();
        dict.Remove("a");
        Assert.Empty(Roundtrip(dict));
    }

    public class FailingQueue<T> : Queue<T>
    {
        [ThreadStatic] public static bool ThrowOnCtor;
        public FailingQueue() { if (ThrowOnCtor) throw new InvalidOperationException("Queue ctor failed"); }
    }

    public class FailingStack<T> : Stack<T>
    {
        [ThreadStatic] public static bool ThrowOnCtor;
        public FailingStack() { if (ThrowOnCtor) throw new InvalidOperationException("Stack ctor failed"); }
    }

    public class HiddenClearList : List<int>, IList
    {
        public HiddenClearList() => Add(1);
        void IList.Clear() { }
    }

    public class HiddenClearQueue : Queue<int>
    {
        public HiddenClearQueue() => Enqueue(1);
        public new void Clear() { }
    }

    public class HiddenClearStack : Stack<string>
    {
        public HiddenClearStack() => Push("a");
        public new void Clear() { }
    }

    public class HiddenClearSet : HashSet<string>
    {
        public HiddenClearSet() => Add("a");
        public new void Clear() { }
    }

    public class HiddenClearChain : LinkedList<int>
    {
        public HiddenClearChain() => AddLast(1);
        public new void Clear() { }
    }

    [Fact]
    public void GenericQueueAndStackSubclasses_ConstructorFailure_ReportsErrorAndReturnsNull()
    {
        var qList = new List<Queue<int>> { new([1]), new FailingQueue<int>() };
        EchoObject qSaved = Serializer.Serialize(qList);
        var qCtx = new SerializationContext();
        FailingQueue<int>.ThrowOnCtor = true;
        try
        {
            List<Queue<int>> qBack = Serializer.Deserialize<List<Queue<int>>>(qSaved, qCtx)!;
            Assert.Equal([1], qBack[0]);
            Assert.Null(qBack[1]);
            Assert.Equal(SerializationErrorKind.Instance, Assert.Single(qCtx.Errors).Kind);
        }
        finally { FailingQueue<int>.ThrowOnCtor = false; }

        var sList = new List<Stack<int>> { new([1]), new FailingStack<int>() };
        EchoObject sSaved = Serializer.Serialize(sList);
        var sCtx = new SerializationContext();
        FailingStack<int>.ThrowOnCtor = true;
        try
        {
            List<Stack<int>> sBack = Serializer.Deserialize<List<Stack<int>>>(sSaved, sCtx)!;
            Assert.Equal([1], sBack[0]);
            Assert.Null(sBack[1]);
            Assert.Equal(SerializationErrorKind.Instance, Assert.Single(sCtx.Errors).Kind);
        }
        finally { FailingStack<int>.ThrowOnCtor = false; }
    }

    [Fact]
    public void Subclasses_ThatHideClearWithNew_StillClearConstructorDefaults()
    {
        Assert.Equal(new[] { 1 }, Roundtrip(Roundtrip(new HiddenClearList())).ToArray());
        Assert.Equal(new[] { 1 }, Roundtrip(Roundtrip(new HiddenClearQueue())).ToArray());
        Assert.Equal(new[] { "a" }, Roundtrip(Roundtrip(new HiddenClearStack())).ToArray());

        var set = new HiddenClearSet();
        set.Remove("a");
        Assert.Empty(Roundtrip(set));

        Assert.Equal(new[] { 1 }, Roundtrip(Roundtrip(new HiddenClearChain())).ToArray());
    }

    [Fact]
    public void DeserializeInto_LegacyPlainObjectSave_RestoresSubclassFields()
    {
        EchoObject oldNames = EchoObject.ReadFromString("""{ "$id": 1, "Label": "old-list" }""");
        var names = new Names();
        Serializer.DeserializeInto(oldNames, names);
        Assert.Equal("old-list", names.Label);

        EchoObject oldQueue = EchoObject.ReadFromString("""{ "$id": 1, "Label": "old-queue" }""");
        var jobs = new Jobs<int>();
        Serializer.DeserializeInto(oldQueue, jobs);
        Assert.Equal("old-queue", jobs.Label);

        // New collection-format data must not be routed through AnyObjectFormat.DeserializeInto (which would register $id).
        EchoObject newNames = Serializer.Serialize(new Names { "a", "b" });
        var untouched = new Names { Label = "keep" };
        var ctx = new SerializationContext();
        Serializer.DeserializeInto(newNames, untouched, ctx);
        Assert.Equal("keep", untouched.Label);
        Assert.Empty(ctx.IdToObject);

        // Bare reference stubs must not mark $id fully defined before a later legacy definition is read.
        EchoObject stub = EchoObject.ReadFromString("""{ "$id": 1 }""");
        var stubCtx = new SerializationContext();
        Serializer.DeserializeInto(stub, new Names(), stubCtx);
        Assert.Empty(stubCtx.IdToObject);
        Names loaded = Serializer.Deserialize<Names>(oldNames, stubCtx)!;
        Assert.Equal("old-list", loaded.Label);
    }

    [Fact]
    public void GenericQueueAndStackSubclasses_KeepCustomSerializationAndOldSaves()
    {
        var stack = new SelfWritingStack<int> { Note = "kept" };
        stack.Push(1);
        Assert.Equal("kept", Roundtrip(stack).Note);

        EchoObject oldQueue = EchoObject.ReadFromString("""{ "$id": 1, "Label": "old" }""");
        Jobs<int> back = Serializer.Deserialize<Jobs<int>>(oldQueue)!;
        Assert.Empty(back);
        Assert.Equal("old", back.Label);
    }

    [Fact]
    public void NonGenericSubclasses_LeftToOtherFormats_StillRoundtrip()
    {
        Assert.Equal(["i0", "i1"], Roundtrip(new SelfWritingNames { "x", "y" }));
        Assert.Equal(["c0", "c1"], Roundtrip(new SelfWritingItems { "x", "y" }));

        EchoObject saved = Serializer.Serialize(new CallbackNames { "a", "b" });
        Assert.False(saved.Contains("$values"));
        Assert.Equal(["a", "b"], Serializer.Deserialize<CallbackNames>(saved)!);

        Assert.Equal(5, Roundtrip(new FixedNames { Number = 5 }).Number);
        Assert.False(Serializer.Serialize(new ReadOnlyNames()).Contains("$values"));
        Assert.Equal(["a"], Roundtrip(new ReadOnlyNames()));
        Assert.False(Serializer.Serialize(new IndirectReadOnlyNames()).Contains("$values"));
        Assert.Equal(["a"], Roundtrip(new IndirectReadOnlyNames()));

        UserNames userBack = Roundtrip(new UserNames { Label = "round", Inner = ["a"] });
        Assert.Equal("round", userBack.Label);
        Assert.Equal(["a"], userBack.Inner);

        TwoCollections twoBack = Roundtrip(new TwoCollections { Label = "two" });
        Assert.Equal("two", twoBack.Label);

        Assert.False(Serializer.Serialize(new TwoListCollections()).Contains("$values"));
        TwoListCollections twoListBack = Roundtrip(new TwoListCollections { Label = "two-list" });
        Assert.Equal("two-list", twoListBack.Label);
    }

    private class PrivateItem : IEquatable<PrivateItem>, IComparable<PrivateItem>
    {
        public int V;
        public PrivateItem() { }
        public PrivateItem(int v) => V = v;
        public bool Equals(PrivateItem? other) => other != null && V == other.V;
        public override bool Equals(object? obj) => obj is PrivateItem other && Equals(other);
        public override int GetHashCode() => V;
        public int CompareTo(PrivateItem? other) => other == null ? 1 : V.CompareTo(other.V);
    }

    private class PrivateItemQueue : Queue<PrivateItem> { }
    private class PrivateItemStack : Stack<PrivateItem> { }
    private class PrivateItemSet : HashSet<PrivateItem> { }
    private class PrivateItemCollection : Collection<PrivateItem> { }

    [Fact]
    public void NonPublicElementTypes_PlainAndSubclassCollections_Roundtrip()
    {
        var pq = new Queue<InternalItem>(); pq.Enqueue(new(1)); pq.Enqueue(new(2));
        AssertItemsSurvive<Queue<InternalItem>, InternalItem>(pq);
        var ps = new Stack<InternalItem>(); ps.Push(new(1)); ps.Push(new(2));
        AssertItemsSurvive<Stack<InternalItem>, InternalItem>(ps);
        AssertItemsSurvive<HashSet<InternalItem>, InternalItem>(new HashSet<InternalItem> { new(3), new(4) });
        AssertItemsSurvive<Collection<InternalItem>, InternalItem>(new Collection<InternalItem> { new(5), new(6) });
        AssertItemsSurvive<SortedSet<InternalItem>, InternalItem>(new SortedSet<InternalItem> { new(9), new(7) });
        AssertItemsSurvive<ObservableCollection<InternalItem>, InternalItem>(new ObservableCollection<InternalItem> { new(1), new(2) });
        var pl = new LinkedList<InternalItem>(); pl.AddLast(new InternalItem(3)); pl.AddLast(new InternalItem(4));
        AssertItemsSurvive<LinkedList<InternalItem>, InternalItem>(pl);
        AssertItemsSurvive<List<InternalItem>, InternalItem>(new List<InternalItem> { new(5), new(6) });

        var iq = new InternalItemQueue(); iq.Enqueue(new(1)); iq.Enqueue(new(2));
        AssertItemsSurvive<InternalItemQueue, InternalItem>(iq);
        AssertItemsSurvive<InternalItemQueue, InternalItem>(new InternalItemQueue());

        var nq = new Queue<InternalItem?>(); nq.Enqueue(new(1)); nq.Enqueue(null);
        AssertItemsSurvive<Queue<InternalItem?>, InternalItem?>(nq);

        var ist = new InternalItemStack(); ist.Push(new(1)); ist.Push(new(2));
        AssertItemsSurvive<InternalItemStack, InternalItem>(ist);
        AssertItemsSurvive<InternalItemStack, InternalItem>(new InternalItemStack());

        AssertItemsSurvive<InternalItemSet, InternalItem>(new InternalItemSet { new(3), new(4) });
        AssertItemsSurvive<InternalItemSet, InternalItem>(new InternalItemSet());
        AssertItemsSurvive<InternalItemCollection, InternalItem>(new InternalItemCollection { new(5), new(6) });
        AssertItemsSurvive<InternalItemCollection, InternalItem>(new InternalItemCollection());
        AssertItemsSurvive<InternalItemSortedSet, InternalItem>(new InternalItemSortedSet { new(9), new(7) });
        AssertItemsSurvive<InternalItemObservable, InternalItem>(new InternalItemObservable { new(1), new(2) });
        AssertItemsSurvive<InternalItemKeyed, InternalItem>(new InternalItemKeyed { new(1), new(2) });
        var il = new InternalItemLinked(); il.AddLast(new InternalItem(3)); il.AddLast(new InternalItem(4));
        AssertItemsSurvive<InternalItemLinked, InternalItem>(il);
        AssertItemsSurvive<InternalItemList, InternalItem>(new InternalItemList { new(5), new(6) });

        var privPlainQ = new Queue<PrivateItem>(); privPlainQ.Enqueue(new(1));
        AssertItemsSurvive<Queue<PrivateItem>, PrivateItem>(privPlainQ);
        var privQ = new PrivateItemQueue(); privQ.Enqueue(new(1)); privQ.Enqueue(new(2));
        AssertItemsSurvive<PrivateItemQueue, PrivateItem>(privQ);
        var privS = new PrivateItemStack(); privS.Push(new(1)); privS.Push(new(2));
        AssertItemsSurvive<PrivateItemStack, PrivateItem>(privS);
        AssertItemsSurvive<PrivateItemSet, PrivateItem>(new PrivateItemSet { new(3), new(4) });
        AssertItemsSurvive<PrivateItemCollection, PrivateItem>(new PrivateItemCollection { new(5), new(6) });

        var sq = new Queue<InternalVal>(); sq.Enqueue(new(7));
        AssertItemsSurvive<Queue<InternalVal>, InternalVal>(sq);
        var nsq = new Queue<InternalVal?>(); nsq.Enqueue(new InternalVal(1)); nsq.Enqueue(null);
        AssertItemsSurvive<Queue<InternalVal?>, InternalVal?>(nsq);
        AssertItemsSurvive<HashSet<InternalVal>, InternalVal>(new HashSet<InternalVal> { new(8) });
        AssertItemsSurvive<Collection<InternalVal>, InternalVal>(new Collection<InternalVal> { new(9) });

        var modSet = new HashSet<InternalItem>(new InternalItemMod10Comparer()) { new(1) };
        HashSet<InternalItem> modBack = Roundtrip(modSet);
        Assert.Contains(new InternalItem(11), modBack);
    }

    private class InternalItemMod10Comparer : IEqualityComparer<InternalItem>
    {
        public bool Equals(InternalItem? x, InternalItem? y) => x?.V % 10 == y?.V % 10;
        public int GetHashCode(InternalItem obj) => obj.V % 10;
    }

    private class ShadowEnqueueQueue : Queue<int>
    {
        public ShadowEnqueueQueue() => base.Enqueue(1);
        public new void Enqueue(int _) { }
        public void BaseEnqueue(int v) => base.Enqueue(v);
    }

    private class ShadowPushStack : Stack<int>
    {
        public ShadowPushStack() => base.Push(1);
        public new void Push(int _) { }
        public void BasePush(int v) => base.Push(v);
    }

    private class ShadowAddSet : HashSet<int>
    {
        public ShadowAddSet() => base.Add(1);
        public new bool Add(int _) => false;
        public void BaseAdd(int v) => base.Add(v);
    }

    private class ShadowAddLastLinked : LinkedList<int>
    {
        public ShadowAddLastLinked() => base.AddLast(1);
        public new LinkedListNode<int>? AddLast(int _) => null;
        public void BaseAddLast(int v) => base.AddLast(v);
    }

    private class ShadowAddCollection : Collection<int>
    {
        public ShadowAddCollection() => ((ICollection<int>)this).Add(1);
        public new void Add(int _) { }
    }

    [Fact]
    public void Subclasses_ThatShadowInsertMethods_StillRestoreItems()
    {
        var q = new ShadowEnqueueQueue(); q.BaseEnqueue(2);
        Assert.Equal([1, 2], Roundtrip(q).ToArray());

        var s = new ShadowPushStack(); s.BasePush(2);
        Assert.Equal([2, 1], Roundtrip(s).ToArray());

        var set = new ShadowAddSet(); set.BaseAdd(2);
        Assert.Equal([1, 2], Roundtrip(set).OrderBy(x => x).ToArray());

        var l = new ShadowAddLastLinked(); l.BaseAddLast(2);
        Assert.Equal([1, 2], Roundtrip(l).ToArray());

        var c = new ShadowAddCollection(); ((ICollection<int>)c).Add(2);
        Assert.Equal([1, 2], Roundtrip(c).ToArray());
    }

    [Fact]
    public void NonNullableValueTypeCollection_RejectsNullElement()
    {
        EchoObject data = EchoObject.ReadFromString("[ null ]");
        Assert.Throws<InvalidOperationException>(() => Serializer.Deserialize<Queue<InternalVal>>(data));
        Assert.Throws<InvalidOperationException>(() => Serializer.Deserialize<Stack<InternalVal>>(data));
        Assert.Throws<InvalidOperationException>(() => Serializer.Deserialize<HashSet<InternalVal>>(data));
        Assert.Throws<InvalidOperationException>(() => Serializer.Deserialize<LinkedList<InternalVal>>(data));
        Assert.Throws<InvalidOperationException>(() => Serializer.Deserialize<Collection<InternalVal>>(data));
    }

    private class ExplicitAddCollection<T> : ICollection<T>
    {
        private readonly List<T> _items = [];
        public int Count => _items.Count;
        public bool IsReadOnly => false;
        void ICollection<T>.Add(T item) => _items.Add(item);
        void ICollection<T>.Clear() => _items.Clear();
        public bool Contains(T item) => _items.Contains(item);
        public void CopyTo(T[] array, int arrayIndex) => _items.CopyTo(array, arrayIndex);
        public bool Remove(T item) => _items.Remove(item);
        public IEnumerator<T> GetEnumerator() => _items.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void ExplicitAdd_And_UnwrappedDuplicateKeyException()
    {
        var col = new ExplicitAddCollection<int>();
        ((ICollection<int>)col).Add(3);
        ((ICollection<int>)col).Add(7);
        Assert.Equal([3, 7], Roundtrip(col).ToArray());

        EchoObject dup = EchoObject.ReadFromString("[ { \"V\": 1 }, { \"V\": 1 } ]");
        Assert.Throws<ArgumentException>(() => Serializer.Deserialize<InternalItemKeyed>(dup));
    }
}

internal struct InternalVal : IEquatable<InternalVal>
{
    public int V;
    public InternalVal(int v) => V = v;
    public bool Equals(InternalVal other) => V == other.V;
    public override bool Equals(object? obj) => obj is InternalVal other && Equals(other);
    public override int GetHashCode() => V;
}

internal class InternalItem : IEquatable<InternalItem>, IComparable<InternalItem>
{
    public int V;
    public InternalItem() { }
    public InternalItem(int v) => V = v;
    public bool Equals(InternalItem? other) => other != null && V == other.V;
    public override bool Equals(object? obj) => obj is InternalItem other && Equals(other);
    public override int GetHashCode() => V;
    public int CompareTo(InternalItem? other) => other == null ? 1 : V.CompareTo(other.V);
}

internal class InternalItemQueue : Queue<InternalItem> { }
internal class InternalItemStack : Stack<InternalItem> { }
internal class InternalItemSet : HashSet<InternalItem> { }
internal class InternalItemCollection : Collection<InternalItem> { }
internal class InternalItemSortedSet : SortedSet<InternalItem> { }
internal class InternalItemObservable : ObservableCollection<InternalItem> { }
internal class InternalItemKeyed : KeyedCollection<int, InternalItem>
{
    protected override int GetKeyForItem(InternalItem item) => item.V;
}
internal class InternalItemLinked : LinkedList<InternalItem> { }
internal class InternalItemList : List<InternalItem> { }

// Runs alone so concurrent tests that scan loaded assemblies cannot hold onto collectible types past ClearCache.
[CollectionDefinition(nameof(CollectionSubclassCache_Tests), DisableParallelization = true)]
public class CollectionSubclassCacheCollection { }

[Collection(nameof(CollectionSubclassCache_Tests))]
public class CollectionSubclassCache_Tests
{
    [Fact]
    public void ClearCache_ReleasesCachedListSubclass()
    {
        WeakReference typeRef = UseCollectibleSubclass(typeof(List<string>), "EchoListCacheUnload", "DynamicNames", "Add", "hello");
        Assert.True(typeRef.IsAlive);

        Serializer.ClearCache();
        for (int i = 0; i < 10 && typeRef.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(typeRef.IsAlive);
    }

    [Fact]
    public void ClearCache_ReleasesCachedDictionarySubclass()
    {
        WeakReference typeRef = UseCollectibleSubclass(typeof(Dictionary<string, int>), "EchoDictCacheUnload", "DynamicMap", "Add", "k", 1);
        Assert.True(typeRef.IsAlive);

        Serializer.ClearCache();
        for (int i = 0; i < 10 && typeRef.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(typeRef.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference UseCollectibleSubclass(Type baseType, string asmName, string typeName, string addMethod, params object[] addArgs)
    {
        AssemblyBuilder asm = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(asmName), AssemblyBuilderAccess.RunAndCollect);
        ModuleBuilder mod = asm.DefineDynamicModule(asmName);
        TypeBuilder tb = mod.DefineType(typeName, TypeAttributes.Public | TypeAttributes.Sealed, baseType);
        Type subType = tb.CreateType()!;

        object instance = Activator.CreateInstance(subType)!;
        subType.GetMethod(addMethod)!.Invoke(instance, addArgs);
        EchoObject data = Serializer.Serialize(instance);
        object? back = Serializer.Deserialize(data, subType);
        Assert.NotNull(back);
        return new WeakReference(subType);
    }
}
