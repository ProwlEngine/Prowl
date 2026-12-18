// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Runtime.CompilerServices;

using Prowl.Runtime.Resources;

using Xunit;

namespace Prowl.Runtime.Test;

/// <summary>A world's identifier index lets go of what was destroyed, and answers lookups as it did around that.</summary>
public class IdentifierIndexTests : RuntimeTestBase
{
    [Fact]
    public void ADestroyedObject_IsNotKeptAliveByItsWorld()
    {
        Scene world = CreateScene();
        (WeakReference go, WeakReference component) = Spawn();
        world.Flush();

        CollectGarbage();

        Assert.False(go.IsAlive);
        Assert.False(component.IsAlive);
        GC.KeepAlive(world);

        // Apart, so no local of this method keeps either alive.
        [MethodImpl(MethodImplOptions.NoInlining)]
        (WeakReference, WeakReference) Spawn()
        {
            GameObject spawned = world.Create("Spawned");
            PlainComponent plain = spawned.AddComponent<PlainComponent>();
            spawned.Dispose();
            return (new WeakReference(spawned), new WeakReference(plain));
        }
    }

    [Fact]
    public void AComponentDisposedOnItsOwn_IsNotKeptAliveByItsWorld()
    {
        Scene world = CreateScene();
        WeakReference component = Spawn();
        world.Flush();

        CollectGarbage();

        Assert.False(component.IsAlive);
        GC.KeepAlive(world);

        // The second to join with an identifier, looked up within its section, is cached apart from the world wide index.
        [MethodImpl(MethodImplOptions.NoInlining)]
        WeakReference Spawn()
        {
            GameObject first = new("First"), second = new("Second");
            PlainComponent twin = second.AddComponent<PlainComponent>();
            twin.Identifier = first.AddComponent<PlainComponent>().Identifier;
            world.Add(first);
            world.Add(second, world.CreateSection("Other"));
            Assert.Same(twin, world.FindObject(second.Section!, twin.Identifier));
            twin.Dispose();
            return new WeakReference(twin);
        }
    }

    [Fact]
    public void ARemovedComponent_IsStillFound_UntilItIsDisposed()
    {
        Scene world = CreateScene();
        GameObject go = world.Create("Go");
        PlainComponent removed = go.AddComponent<PlainComponent>();

        go.RemoveComponent(removed);
        Assert.False(removed.IsDisposed);
        Assert.Same(removed, world.FindObject(removed.Identifier));

        removed.Dispose();
        Assert.Null(world.FindObject(removed.Identifier));
    }

    [Fact]
    public void WithTheFirstHolderDestroyed_ALookupAnswersWithTheNextOne_AndAnotherJoinerDoesNotTakeItsPlace()
    {
        Scene world = CreateScene();
        SceneSection other = world.CreateSection("Other");
        GameObject first = world.Create(other, "First");
        var second = new GameObject("Second");
        second.SetIdentifier(first.Identifier);
        world.Add(second);
        Guid shared = first.Identifier;
        Assert.Same(first, world.FindObject(shared));

        first.Dispose();
        Assert.Same(second, world.FindObject(shared));
        world.Flush();
        Assert.Same(second, world.FindObject(shared));

        var third = new GameObject("Third");
        third.SetIdentifier(shared);
        world.Add(third, other);
        Assert.Same(third, world.FindObject(shared));
        Assert.Same(second, world.FindObject(world.ActiveSection, shared));
    }

    [Fact]
    public void MovingIntoASection_CostsTheSameHoweverMuchItHolds()
    {
        double small = MoveCost(1_000), large = MoveCost(64_000);
        Assert.True(large < small * 4, $"Moving an object in took {small:F1} us beside 1k roots and {large:F1} us beside 64k");

        double MoveCost(int existing)
        {
            Scene world = CreateScene();
            for (int i = 0; i < existing; i++) world.Create("Fill").AddComponent<PlainComponent>();
            const int Moved = 2_000;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < Moved; i++) new GameObject("Moved").MoveTo(world);
            double perObject = watch.Elapsed.TotalMilliseconds * 1000 / Moved;
            world.Dispose();
            return perObject;
        }
    }

    [Fact]
    public void AnIdentifierChangedInTheWorld_StillClashesWithAnArrival()
    {
        Scene world = CreateScene();
        GameObject here = world.Create("Here");
        PlainComponent component = here.AddComponent<PlainComponent>();
        Guid objectId = Guid.NewGuid(), componentId = Guid.NewGuid();
        here.SetIdentifier(objectId);
        component.Identifier = componentId;

        var arrival = new GameObject("Arrival");
        arrival.SetIdentifier(objectId);
        PlainComponent arriving = arrival.AddComponent<PlainComponent>();
        arriving.Identifier = componentId;
        arrival.MoveTo(world);

        Assert.NotEqual(objectId, arrival.Identifier);
        Assert.NotEqual(componentId, arriving.Identifier);
        Assert.Same(here, world.FindObject(objectId));
        Assert.Same(component, world.FindObject(componentId));
    }

    [Fact]
    public void AnIdentifierChangedAway_NoLongerClashes()
    {
        Scene world = CreateScene();
        GameObject here = world.Create("Here");
        PlainComponent component = here.AddComponent<PlainComponent>();
        Guid objectId = here.Identifier, componentId = component.Identifier;
        here.SetIdentifier(Guid.NewGuid());
        component.Identifier = Guid.NewGuid();

        var arrival = new GameObject("Arrival");
        arrival.SetIdentifier(objectId);
        PlainComponent arriving = arrival.AddComponent<PlainComponent>();
        arriving.Identifier = componentId;
        arrival.MoveTo(world);

        Assert.Equal(objectId, arrival.Identifier);
        Assert.Equal(componentId, arriving.Identifier);
        Assert.Same(arrival, world.FindObject(objectId));
        Assert.Same(arriving, world.FindObject(componentId));
    }

    [Fact]
    public void AnObjectThatLeftTheWorld_NoLongerClashes()
    {
        Scene world = CreateScene(), elsewhere = CreateScene();
        GameObject left = world.Create("Left");
        Guid id = left.Identifier;
        left.MoveTo(elsewhere);

        var arrival = new GameObject("Arrival");
        arrival.SetIdentifier(id);
        arrival.MoveTo(world);

        Assert.Equal(id, arrival.Identifier);
        Assert.Same(arrival, world.FindObject(id));
    }

    [Fact]
    public void AClashInAnotherSection_IsNotAClash()
    {
        Scene world = CreateScene();
        SceneSection other = world.CreateSection("Other");
        GameObject there = world.Create(other, "There");

        var arrival = new GameObject("Arrival");
        arrival.SetIdentifier(there.Identifier);
        arrival.MoveTo(world);

        Assert.Equal(there.Identifier, arrival.Identifier);
        Assert.Same(arrival, world.FindObject(world.ActiveSection, there.Identifier));
        Assert.Same(there, world.FindObject(other, there.Identifier));
    }
}
