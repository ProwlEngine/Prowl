// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Threading;

using Xunit;

namespace Prowl.Vector.Tests;

public class RNGTests
{
    [Fact]
    public void Shared_IsTheSameGeneratorWithinAThread()
    {
        Assert.Same(RNG.Shared, RNG.Shared);
    }

    [Fact]
    public void Shared_IsADifferentlySeededGeneratorOnEachThread()
    {
        // Verify that each thread gets a differently seeded generator.
        RNG? first = null, second = null;
        double firstValue = 0, secondValue = 0;
        using Barrier start = new(2);
        Thread a = new(() => { start.SignalAndWait(); first = RNG.Shared; firstValue = first.NextDouble(); });
        Thread b = new(() => { start.SignalAndWait(); second = RNG.Shared; secondValue = second.NextDouble(); });
        a.Start();
        b.Start();
        a.Join();
        b.Join();

        Assert.NotNull(first);
        Assert.NotSame(first, second);
        Assert.NotSame(first, RNG.Shared);
        Assert.NotEqual(firstValue, secondValue);
    }
}
