// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Runtime;
using Prowl.Runtime.Resources;

using System;

using Prowl.Vector;

using Prowl.Networking;
using Prowl.Networking.Packing;
using Prowl.Networking.Transports;

using Xunit;

namespace Prowl.Runtime.Test;

public class NetworkingTests : RuntimeTestBase
{
    public NetworkingTests() => EngineModules.Register(typeof(NetworkManager).Assembly);

    private (NetworkManager manager, NetworkPrefabs prefabs) CreateHost(Scene scene, NetworkPrefabs? prefabs = null)
    {
        var root = new GameObject("Network");
        var transport = root.AddComponent<LocalTransport>();
        var manager = root.AddComponent<NetworkManager>();
        manager.SetNetworkRules(new NetworkRules());
        manager.transport = transport;

        prefabs ??= new NetworkPrefabs();
        manager.SetPrefabProvider(prefabs);
        scene.Add(root);
        return (manager, prefabs);
    }

    [Fact]
    public void HostStartsServerAndClient()
    {
        Scene scene = Scene.Main;
        (NetworkManager manager, _) = CreateHost(scene);

        manager.StartHost();

        Assert.True(TickUntil(scene, () => manager.isHost) >= 0, $"server {manager.serverState}, client {manager.clientState}");
    }

    [Fact]
    public void InstantiatingANetworkPrefabSpawnsIt()
    {
        Scene scene = Scene.Main;
        (NetworkManager manager, NetworkPrefabs prefabs) = CreateHost(scene);

        var template = new GameObject("Player");
        template.AddComponent<NetworkIdentity>();
        prefabs.AddRuntimePrefab("player", template);

        manager.StartHost();
        Assert.True(TickUntil(scene, () => manager.isHost) >= 0);

        GameObject spawned = SpawnProxy.Instantiate(template);
        Tick(scene, 2);

        Assert.True(spawned.IsValid());
        Assert.True(spawned.GetComponent<NetworkIdentity>()!.isSpawned);
    }

    [Fact]
    public void ASecondPlaySessionSpawnsFromAFreshPool()
    {
        var prefabs = new NetworkPrefabs();
        var template = new GameObject("Player");
        template.AddComponent<NetworkIdentity>();
        prefabs.AddRuntimePrefab("player", template, pooled: true);

        Scene first = Scene.Main;
        (NetworkManager firstManager, _) = CreateHost(first, prefabs);
        firstManager.StartHost();
        Assert.True(TickUntil(first, () => firstManager.isHost) >= 0);
        Tick(first, 2);
        first.Dispose();

        Scene second = Scene.CreateScene("Second");
        second.Clock.Advance(FrameDelta);
        Bind(second);
        (NetworkManager secondManager, _) = CreateHost(second, prefabs);
        Assert.Same(secondManager, NetworkManager.main);
        secondManager.StartHost();
        Assert.True(TickUntil(second, () => secondManager.isHost) >= 0);

        GameObject spawned = SpawnProxy.Instantiate(template);
        Tick(second, 2);

        Assert.True(spawned.GetComponent<NetworkIdentity>()!.isSpawned);

        spawned.GetComponent<NetworkIdentity>()!.Despawn();
        Tick(second, 2);

        Assert.True(spawned.IsValid(), "despawned instance was destroyed");
        Assert.True(spawned.Transform.Parent?.GameObject.IsValid() == true, "pooled instance has no live pool root");
        Assert.Same(second, spawned.Scene);
    }

    [Fact]
    public void HalfValuesRoundTripThroughThePackers()
    {
        NetworkManager.CallAllRegisters();
        Half[] values = [(Half)0f, (Half)1.5f, (Half)(-2.25f), Half.MaxValue, Half.MinValue, Half.Epsilon, Half.PositiveInfinity];

        foreach (Half value in values)
        {
            using var packer = BitPackerPool.Get();
            Packer<Half>.Write(packer, value);
            Assert.Equal(16, packer.positionInBits);

            packer.ResetPositionAndMode(true);
            Half read = default;
            Packer<Half>.Read(packer, ref read);
            Assert.Equal(BitConverter.HalfToUInt16Bits(value), BitConverter.HalfToUInt16Bits(read));
        }

        using (var packer = BitPackerPool.Get())
        {
            Half old = (Half)1f;
            Half next = (Half)3.5f;
            DeltaPacker<Half>.Write(packer, old, next);
            packer.ResetPositionAndMode(true);
            Half read = default;
            DeltaPacker<Half>.Read(packer, old, ref read);
            Assert.Equal(next, read);
        }

        using (var packer = BitPackerPool.Get())
        {
            HalfVector3 vector = new Float3(1.5f, -0.25f, 1024f);
            Packer<HalfVector3>.Write(packer, vector);
            packer.ResetPositionAndMode(true);
            HalfVector3 read = default;
            Packer<HalfVector3>.Read(packer, ref read);
            Assert.Equal(new Float3(1.5f, -0.25f, 1024f), (Float3)read);
        }
    }
}
