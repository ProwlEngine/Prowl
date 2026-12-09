// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.GUI.Panels;

using Xunit;

namespace Prowl.Editor.Test;

public class PackageFetchCacheTests
{
    [Fact]
    public async Task CanceledFetchIsStartedAgain()
    {
        var cache = new PackageManagerPanel.FetchCache<int>();
        int starts = 0;

        _ = cache.Get("a", () => { starts++; return Task.FromCanceled<int>(new CancellationToken(true)); });
        Task<int> second = cache.Get("a", () => { starts++; return Task.FromResult(7); });

        Assert.Equal(2, starts);
        Assert.Equal(7, await second);
    }

    [Fact]
    public void FinishedFetchIsKept()
    {
        var cache = new PackageManagerPanel.FetchCache<int>();
        int starts = 0;

        cache.Get("a", () => { starts++; return Task.FromResult(1); });
        cache.Get("a", () => { starts++; return Task.FromResult(2); });

        Assert.Equal(1, starts);
    }
}
