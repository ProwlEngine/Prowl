// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Build;
using Prowl.Editor.Importers;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>
/// The Resources map the editor and a build publish covers sub assets, answers to the path the project
/// panel copies, and never reaches outside a Resources folder.
/// </summary>
public class GameResourcesMapTests : EditorTestHarness
{
    private (Guid Texture, Guid Sprite, string SpriteName) ImportSpriteTexture(string relativePath)
    {
        string abs = AssetAbsolutePath(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
        TestImages.WriteSolidPng(abs, 4, 10, 200, 90, 255);

        Guid texture = Assets.ImportFile(relativePath);
        Assert.NotEqual(Guid.Empty, texture);

        TextureSpriteMeta.Save(texture, new SpriteImportSettings { Mode = SpriteMode.Single });
        SubAssetEntry[] subs = Assets.GetSubAssets(texture);
        Assert.True(subs.Length > 0, "Expected a Sprite sub asset after enabling Sprite mode.");
        return (texture, subs[0].Guid, subs[0].Name);
    }

    [Fact]
    public void EditorMap_ResolvesAssetsAndSubAssetsInsideResources()
    {
        EditorRegistries.Initialize();
        EditorRegistries.OnProjectOpened();

        (Guid texture, Guid sprite, string? spriteName) = ImportSpriteTexture("Art/Resources/Icons/Heart.png");
        Assets.RefreshResourcesMap();

        Assert.Equal(texture, AssetDatabase.FindResourceGuid<Asset>("Icons/Heart"));
        Assert.Equal(sprite, AssetDatabase.FindResourceGuid<Asset>($"Icons/Heart#{spriteName}"));

        // Exactly what "Copy Path" puts on the clipboard for the asset and its sub asset.
        Assert.Equal(texture, AssetDatabase.FindResourceGuid<Asset>("Art/Resources/Icons/Heart.png"));
        Assert.Equal(sprite, AssetDatabase.FindResourceGuid<Asset>($"Art/Resources/Icons/Heart.png#{spriteName}"));
    }

    [Fact]
    public void EditorMap_FollowsAnAssetMovedOutOfResources()
    {
        EditorRegistries.Initialize();
        EditorRegistries.OnProjectOpened();

        (Guid texture, Guid _, string _) = ImportSpriteTexture("Art/Resources/Icons/Heart.png");
        Assert.Equal(texture, AssetDatabase.FindResourceGuid<Asset>("Icons/Heart"));

        Directory.CreateDirectory(AssetAbsolutePath("Art/Icons"));
        Assert.True(Assets.MoveAsset("Art/Resources/Icons/Heart.png", "Art/Icons/Heart.png"));

        Assert.Equal(Guid.Empty, AssetDatabase.FindResourceGuid<Asset>("Icons/Heart"));
    }

    [Fact]
    public void EditorMap_IgnoresAssetsOutsideResources()
    {
        EditorRegistries.Initialize();
        EditorRegistries.OnProjectOpened();

        (Guid _, Guid _, string? spriteName) = ImportSpriteTexture("Art/Icons/Heart.png");
        Assets.RefreshResourcesMap();

        Assert.Equal(Guid.Empty, AssetDatabase.FindResourceGuid<Asset>("Art/Icons/Heart.png"));
        Assert.Equal(Guid.Empty, AssetDatabase.FindResourceGuid<Asset>($"Art/Icons/Heart.png#{spriteName}"));
        Assert.Equal(Guid.Empty, AssetDatabase.FindResourceGuid<Asset>("Art/Icons/Heart"));
        Assert.Equal(Guid.Empty, AssetDatabase.FindResourceGuid<Asset>("Icons/Heart"));
    }

    [Fact]
    public void BuildMap_IncludesSubAssetsOfResources()
    {
        EditorRegistries.Initialize();
        EditorRegistries.OnProjectOpened();

        (Guid texture, Guid sprite, string? spriteName) = ImportSpriteTexture("Resources/Icons/Heart.png");
        ImportSpriteTexture("Art/Icons/Other.png");

        AssetCollector.CollectionResult collected = AssetCollector.Collect(Assets, Prowl.Editor.Packages.EditorOnlyPackages.None, [], dependenciesOnly: true);

        Assert.Contains(collected.ResourcesMap, r => r.LoadPath == "Icons/Heart" && r.Guid == texture);
        Assert.Contains(collected.ResourcesMap, r => r.LoadPath == $"Icons/Heart#{spriteName}" && r.Guid == sprite);
        Assert.Contains(sprite, collected.AllAssets);
        Assert.DoesNotContain(collected.ResourcesMap, r => r.LoadPath.StartsWith("Art/", StringComparison.OrdinalIgnoreCase) || r.LoadPath.Contains("Other"));
    }

    [Fact]
    public void Maps_RecordTheAssetType()
    {
        EditorRegistries.Initialize();
        EditorRegistries.OnProjectOpened();

        (Guid texture, Guid sprite, string? spriteName) = ImportSpriteTexture("Resources/Icons/Heart.png");
        Assets.RefreshResourcesMap();

        Assert.Equal(texture, AssetDatabase.FindResourceGuid<Texture2D>("Icons/Heart"));
        Assert.Equal(sprite, AssetDatabase.FindResourceGuid<Sprite>($"Icons/Heart#{spriteName}"));
        Assert.Equal(Guid.Empty, AssetDatabase.FindResourceGuid<Sprite>("Icons/Heart"));

        AssetCollector.CollectionResult collected = AssetCollector.Collect(Assets, Prowl.Editor.Packages.EditorOnlyPackages.None, [], dependenciesOnly: true);
        Assert.Contains(collected.ResourcesMap, r => r.Guid == sprite && RuntimeUtils.ResolveType(r.TypeName) == typeof(Sprite));
    }

    [Fact]
    public void SharedLoadPath_ResolvesToTheFirstAssetPath()
    {
        EditorRegistries.Initialize();
        EditorRegistries.OnProjectOpened();

        (Guid second, Guid _, string _) = ImportSpriteTexture("B/Resources/Icons/Heart.png");
        (Guid first, Guid _, string _) = ImportSpriteTexture("A/Resources/Icons/Heart.png");
        Assets.RefreshResourcesMap();

        Assert.Equal(first, AssetDatabase.FindResourceGuid<Texture2D>("Icons/Heart"));
        Assert.Equal(first, AssetDatabase.FindResourceGuid<Texture2D>("B/Resources/Icons/Heart.png"));

        AssetCollector.CollectionResult collected = AssetCollector.Collect(Assets, Prowl.Editor.Packages.EditorOnlyPackages.None, [], dependenciesOnly: true);
        var hearts = collected.ResourcesMap.Where(r => r.LoadPath == "Icons/Heart").Select(r => r.Guid).ToList();
        Assert.Equal([first, second], hearts);
    }
}
