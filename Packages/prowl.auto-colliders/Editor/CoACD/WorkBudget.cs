// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Threading;

namespace Prowl.Editor.Colliders;

/// <summary>
/// Adds up the work done by several threads. Whether it all fits doesn't depend on their order, as long as the only thing
/// done with a result from after it was spent is to throw it away.
/// </summary>
internal sealed class WorkBudget(long limit)
{
    private long _spent;

    public bool IsSpent => Volatile.Read(ref _spent) > limit;

    public void Spend(long amount) => Interlocked.Add(ref _spent, amount);
}
