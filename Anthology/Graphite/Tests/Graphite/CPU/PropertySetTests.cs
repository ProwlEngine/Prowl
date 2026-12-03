using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Prowl.Vector;

using Xunit;

namespace Prowl.Graphite.Tests;

/// <summary>Tests for <see cref="PropertySet"/> entry pooling and merge isolation.</summary>
public class PropertySetTests
{
    private sealed class FakeSampler() : Sampler(SamplerDescription.Point)
    {
        private protected override void DisposeCore() { }
    }

    [Fact]
    public void ClearAndRefill_AllocatesNoEntries()
    {
        PropertySet properties = new();
        PropertyID a = "A";
        PropertyID b = "B";
        PropertyID c = "C";

        // Warm up dictionary capacity, pool, and JIT
        for (int i = 0; i < 3; i++)
        {
            properties.Clear();
            properties.SetFloat(a, i);
            properties.SetInt(b, i);
            properties.SetMatrix(c, Float4x4.Identity);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            properties.Clear();
            properties.SetFloat(a, i);
            properties.SetInt(b, i);
            properties.SetMatrix(c, Float4x4.Identity);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    [Fact]
    public void ClearAfterMerge_KeepsMergedEntryIntact_AndReleasesClearedReferences()
    {
        PropertyID key = "MainSampler";
        FakeSampler first = new();
        FakeSampler second = new();
        PropertySet source = new();
        PropertySet target = new();
        List<PropertyID> changed = [];
        HashSet<PropertyID> defaults = [];

        source.SetSampler(key, first);
        target.MergeFrom(source, changed, defaults);
        uint mergedVersion = target.Entries[key].Version;

        source.Clear();
        source.SetSampler(key, second);

        Assert.Same(first, target.Entries[key].Sampler);
        Assert.Equal(mergedVersion, target.Entries[key].Version);

        PropertySet retained = new();
        WeakReference weak = SetAndClear(retained, key);
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(weak.IsAlive);
        GC.KeepAlive(retained);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference SetAndClear(PropertySet set, PropertyID key)
    {
        FakeSampler temp = new();
        set.SetSampler(key, temp);
        WeakReference weak = new(temp);
        set.Clear();
        return weak;
    }
}
