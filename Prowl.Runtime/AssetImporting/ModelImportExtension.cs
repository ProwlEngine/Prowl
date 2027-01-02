// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;

using Prowl.Clay;

namespace Prowl.Runtime.AssetImporting;

/// <summary>
/// Adds to every model import, such as the rig and clips a package builds from the file. Register one with
/// <see cref="RuntimeImporters.AddModelExtension"/>.
/// </summary>
public interface IModelImportExtension
{
    /// <summary>Where this extension's settings live in a model's import settings, such as "animation".</summary>
    string Key { get; }

    /// <summary>The settings a model gets when it has none stored under <see cref="Key"/>.</summary>
    /// <remarks>The editor stores them with Echo, so the type needs a parameterless constructor.</remarks>
    object CreateSettings();

    /// <summary>Runs once the model's objects, meshes and materials are built.</summary>
    void OnImported(ModelImportContext context);
}

/// <summary>A sub asset an extension added to a model import.</summary>
/// <param name="Name">The name it is shown with.</param>
/// <param name="Asset">The asset itself.</param>
/// <param name="Key">What the editor tells it apart by when the model is imported again, or null to go by its order.</param>
public readonly record struct ModelSubAsset(string Name, Asset Asset, string? Key = null);

/// <summary>What a <see cref="IModelImportExtension"/> sees of one model import.</summary>
public sealed class ModelImportContext
{
    private readonly List<ModelSubAsset> _subAssets;

    internal ModelImportContext(Model model, GameObject[] nodes, GameObject root, string modelName,
        ModelImporterSettings importSettings, object settings, List<ModelSubAsset> subAssets)
    {
        Model = model;
        Nodes = nodes;
        Root = root;
        ModelName = modelName;
        ImportSettings = importSettings;
        Settings = settings;
        _subAssets = subAssets;
    }

    /// <summary>The model as Clay read it.</summary>
    public Model Model { get; }

    /// <summary>The object built for each node, at the node's index in <see cref="Model"/>.</summary>
    public IReadOnlyList<GameObject> Nodes { get; }

    /// <summary>The model's root object.</summary>
    public GameObject Root { get; }

    /// <summary>The model's name, from its file name.</summary>
    public string ModelName { get; }

    /// <summary>The settings of the whole import.</summary>
    public ModelImporterSettings ImportSettings { get; }

    /// <summary>This extension's settings, from <see cref="ModelImporterSettings.Extensions"/> or its defaults.</summary>
    public object Settings { get; }

    /// <summary>Hands an asset back with the model, after its meshes and materials.</summary>
    /// <param name="name">The name it is shown with.</param>
    /// <param name="asset">The asset to add.</param>
    /// <param name="key">
    /// Keeps references to the asset right in the editor when the model is imported again with others added or removed. It has
    /// to be different for each asset, so start it with the extension's own key. Without one, assets of a type are told apart
    /// by their order, along with the model's own.
    /// </param>
    public void AddSubAsset(string name, Asset asset, string? key = null) => _subAssets.Add(new ModelSubAsset(name, asset, key));
}
