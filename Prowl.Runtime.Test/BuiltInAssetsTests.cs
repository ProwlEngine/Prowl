// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Runtime.Resources;

using Xunit;

namespace Prowl.Runtime.Test;

/// <summary>Default asset GUIDs stay the ones their paths give, and looking them up makes no garbage.</summary>
public class BuiltInAssetsTests
{
    // Projects save these GUIDs, so each has to stay the one its path gives
    [Fact]
    public void GuidFor_MatchesTheGuidOfTheAssetsPath()
    {
        AssertMatches<DefaultShader>("Shader", BuiltInAssets.GuidFor);
        AssertMatches<DefaultModel>("Model", BuiltInAssets.GuidFor);
        AssertMatches<DefaultMaterial>("Material", BuiltInAssets.GuidFor);
        AssertMatches<DefaultTexture>("Texture", BuiltInAssets.GuidFor);
        AssertMatches<DefaultSprite>("Sprite", BuiltInAssets.GuidFor);
        AssertMatches<DefaultFont>("Font", BuiltInAssets.GuidFor);
    }

    private static void AssertMatches<T>(string kind, Func<T, Guid> guidFor) where T : struct, Enum
    {
        foreach (T value in Enum.GetValues<T>())
        {
            Guid guid = guidFor(value);
            Assert.Equal(BuiltInAssets.DeterministicGuid($"$Default:{kind}/{value}"), guid);
            Assert.True(BuiltInAssets.IsBuiltIn(guid), $"No built in asset is registered for {kind} {value}.");
        }

        T undefined = (T)Enum.ToObject(typeof(T), 9999);
        Assert.Equal(BuiltInAssets.DeterministicGuid($"$Default:{kind}/9999"), guidFor(undefined));
    }

    [Fact]
    public void GuidFor_DoesNotAllocate()
    {
        // Several windows, so a one-off runtime allocation such as tiered JIT does not flake it
        long minAllocated = long.MaxValue;
        for (int window = 0; window < 5 && minAllocated > 0; window++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
            {
                BuiltInAssets.GuidFor(DefaultShader.Lit);
                BuiltInAssets.GuidFor(DefaultModel.Cube);
                BuiltInAssets.GuidFor(DefaultMaterial.Standard);
                BuiltInAssets.GuidFor(DefaultTexture.White);
                BuiltInAssets.GuidFor(DefaultSprite.UIPanel);
                BuiltInAssets.GuidFor(DefaultFont.Default);
            }
            minAllocated = Math.Min(minAllocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0L, minAllocated);
    }
}
