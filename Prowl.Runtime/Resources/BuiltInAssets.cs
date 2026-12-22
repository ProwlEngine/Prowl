using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

using Prowl.Echo;
using Prowl.Runtime.AssetImporting;
using Prowl.Runtime.Resources;

namespace Prowl.Runtime;

/// <summary>
/// Assets embedded in the runtime or a package's assembly, with deterministic GUIDs so they are referenced like any other asset.
/// The asset database asks here before its backend, and never unloads them.
/// </summary>
public static class BuiltInAssets
{
    public struct BuiltInEntry
    {
        public Guid Guid;
        public string Name;
        public string Path; // e.g. "$Default:Standard"
        public Type AssetType;
        public Func<Asset> Loader;
        internal Func<string>? _shaderSource;
    }

    // Copy on write, as loading threads read it while a module registers.
    private static volatile Dictionary<Guid, BuiltInEntry> s_entries = [];
    private static readonly object s_initLock = new();
    private static volatile bool s_initialized;

    public static IReadOnlyDictionary<Guid, BuiltInEntry> Entries
    {
        get
        {
            Initialize();
            return s_entries;
        }
    }

    /// <summary>
    /// Generate a deterministic GUID from a built-in asset path.
    /// Always produces the same GUID for the same path string.
    /// </summary>
    public static Guid DeterministicGuid(string path)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(path));
        // Set version bits to indicate this is a name-based UUID (version 5-like)
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16));
    }

    /// <summary>
    /// Initialize and register all built-in assets. Safe to call multiple times.
    /// </summary>
    public static void Initialize()
    {
        if (s_initialized) return;
        lock (s_initLock)
        {
            if (s_initialized) return;
            Dictionary<Guid, BuiltInEntry> entries = new(s_entries);
            RegisterAll(entries);
            s_entries = entries;
            s_initialized = true;
        }
    }

    /// <summary>
    /// Adds a default asset embedded in an assembly, at "$Default:kind/name", which its GUID comes from. Shaders, PNG
    /// textures and fonts load from their own formats, anything else from Echo text.
    /// </summary>
    public static void Register<T>(string kind, string name, Assembly assembly, string resource) where T : Asset
    {
        Initialize();
        lock (s_initLock)
        {
            Dictionary<Guid, BuiltInEntry> entries = new(s_entries);
            Register(entries, $"$Default:{kind}/{name}", name, typeof(T), () => Read<T>(assembly, resource, name),
                typeof(T) == typeof(Shader) ? () => EmbeddedResources.ReadAllText(resource, assembly) : null);
            s_entries = entries;
        }
    }

    private static Asset Read<T>(Assembly assembly, string resource, string name) where T : Asset
    {
        if (typeof(T) == typeof(Shader)) return Shader.FromSource(EmbeddedResources.ReadAllText(resource, assembly), resource);
        using Stream stream = EmbeddedResources.GetStream(resource, assembly);
        if (typeof(T) == typeof(Texture2D)) return Texture2D.FromStream(stream, true, true);
        if (typeof(T) == typeof(FontAsset))
        {
            using MemoryStream font = new();
            stream.CopyTo(font);
            return new FontAsset(name, font.ToArray());
        }
        using StreamReader reader = new(stream);
        return Serializer.Deserialize<T>(EchoObject.ReadFromString(reader.ReadToEnd()))!;
    }

    private static void RegisterAll(Dictionary<Guid, BuiltInEntry> entries)
    {
        // Shaders loader calls the raw parse so LoadDefault can route through the cache
        // without recursing through itself.
        foreach (DefaultShader s in Enum.GetValues<DefaultShader>())
        {
            DefaultShader shader = s;
            Register(entries, $"$Default:Shader/{shader}", shader.ToString(), typeof(Shader),
                () => Shader.ParseDefault(shader), () => Shader.GetDefaultSource(shader));
        }


        // Default models are generated, and each is a prefab drawing its mesh.
        foreach (DefaultModel m in Enum.GetValues<DefaultModel>())
        {
            DefaultModel model = m;
            Register(entries, $"$Default:Model/{model}", model.ToString(), typeof(PrefabAsset), () => DefaultModels.Load(model));
            Register(entries, $"$Default:Model/{model}/Mesh/0", model.ToString(), typeof(Mesh), () => DefaultModels.Generate(model));
        }

        // Materials register the raw parse so LoadDefault routes through this cache.
        foreach (DefaultMaterial m in Enum.GetValues<DefaultMaterial>())
        {
            DefaultMaterial mat = m;
            Register(entries, $"$Default:Material/{mat}", mat.ToString(), typeof(Material),
                () => Material.ParseDefault(mat));
        }

        // Textures same: raw load, shared instance.
        foreach (DefaultTexture t in Enum.GetValues<DefaultTexture>())
        {
            DefaultTexture tex = t;
            Register(entries, $"$Default:Texture/{tex}", tex.ToString(), typeof(Texture2D),
                () => Texture2D.ParseDefault(tex));
        }

        // Sprites: built from a default texture, shared instance.
        foreach (DefaultSprite sp in Enum.GetValues<DefaultSprite>())
        {
            DefaultSprite sprite = sp;
            Register(entries, $"$Default:Sprite/{sprite}", sprite.ToString(), typeof(Sprite),
                () => Sprite.ParseDefault(sprite));
        }

        // Fonts: raw load, shared instance (fallback for UI text with no font assigned).
        foreach (DefaultFont f in Enum.GetValues<DefaultFont>())
        {
            DefaultFont font = f;
            Register(entries, $"$Default:Font/{font}", font.ToString(), typeof(FontAsset),
                () => FontAsset.ParseDefault(font));
        }
    }

    private static void Register(Dictionary<Guid, BuiltInEntry> entries, string path, string name, Type type, Func<Asset> loader, Func<string>? shaderSource = null)
    {
        Guid guid = DeterministicGuid(path);
        entries[guid] = new BuiltInEntry
        {
            Guid = guid,
            Name = name,
            Path = path,
            AssetType = type,
            Loader = loader,
            _shaderSource = shaderSource,
        };
    }

    /// <summary>Builds a built-in asset into the staging copy the database fills its stable object from.</summary>
    internal static bool ReadContent(Guid guid, Asset staging)
    {
        if (!s_entries.TryGetValue(guid, out BuiltInEntry entry)) return false;

        try
        {
            Asset built = entry.Loader();
            if (built.GetType() != staging.GetType())
            {
                Debug.LogError($"Built-in asset '{entry.Path}' built a {built.GetType().Name}, not the {staging.GetType().Name} it is registered as.");
                return false;
            }
            AssetContent.Move(built, staging);
            AssetContent.Emptied(built);
            return true;
        }
        catch (Exception ex)
        {
            Debug.LogError($"Failed to load built-in asset '{entry.Path}': {ex.Message}");
            return false;
        }
    }

    /// <summary>The built-in asset with this GUID, loaded.</summary>
    public static T Load<T>(Guid guid) where T : Asset
        => AssetDatabase.Load<T>(guid) is { } asset && asset.IsValid()
            ? asset
            : throw new InvalidOperationException($"No built-in {typeof(T).Name} has the GUID {guid}.");

    /// <summary>
    /// Find all built-in assets assignable to the given type.
    /// </summary>
    public static IEnumerable<(Guid guid, string name, string path, Type type)> FindAllOfType(Type type)
    {
        foreach ((Guid guid, BuiltInEntry entry) in Entries)
        {
            if (type.IsAssignableFrom(entry.AssetType))
                yield return (guid, entry.Name, entry.Path, entry.AssetType);
        }
    }

    /// <summary>Check if a GUID corresponds to a built-in asset.</summary>
    public static bool IsBuiltIn(Guid guid) => Entries.ContainsKey(guid);

    // The GUIDs of one kind of default asset, made once, as code that runs every frame looks them up
    private sealed class DefaultGuids<T> where T : struct, Enum
    {
        private readonly string _kind;
        private readonly Dictionary<T, Guid> _guids = [];

        public DefaultGuids(string kind)
        {
            _kind = kind;
            foreach (T value in Enum.GetValues<T>()) _guids[value] = Make(value);
        }

        public Guid this[T value] => _guids.TryGetValue(value, out Guid guid) ? guid : Make(value);

        private Guid Make(T value) => DeterministicGuid($"$Default:{_kind}/{value}");
    }

    // Above s_placeholders, whose initializer reads them
    private static readonly DefaultGuids<DefaultShader> s_shaderGuids = new("Shader");
    private static readonly DefaultGuids<DefaultModel> s_modelGuids = new("Model");
    private static readonly DefaultGuids<DefaultMaterial> s_materialGuids = new("Material");
    private static readonly DefaultGuids<DefaultTexture> s_textureGuids = new("Texture");
    private static readonly DefaultGuids<DefaultSprite> s_spriteGuids = new("Sprite");
    private static readonly DefaultGuids<DefaultFont> s_fontGuids = new("Font");

    // The surface stand in is gone, but materials that still name it read the slot as empty
    private static readonly HashSet<Guid> s_placeholders =
        [GuidFor(DefaultTexture.White), GuidFor(DefaultTexture.Gray18), GuidFor(DefaultTexture.Normal), DeterministicGuid("$Default:Texture/Surface"), GuidFor(DefaultTexture.Emission)];

    /// <summary>Whether a texture is a built in stand in (white, gray, flat normal), which a material slot treats as empty.</summary>
    public static bool IsPlaceholderTexture(Guid guid) => s_placeholders.Contains(guid);

    /// <summary>
    /// Get the deterministic GUID for a specific default shader.
    /// </summary>
    public static Guid GuidFor(DefaultShader shader) => s_shaderGuids[shader];

    /// <summary>
    /// Get the deterministic GUID for a specific default model. Its mesh is a separate
    /// sub-asset - see <see cref="GuidForMesh"/>.
    /// </summary>
    public static Guid GuidFor(DefaultModel model) => s_modelGuids[model];

    /// <summary>
    /// Get the deterministic GUID for a specific default texture.
    /// </summary>
    public static Guid GuidFor(DefaultMaterial material) => s_materialGuids[material];

    public static Guid GuidFor(DefaultTexture tex) => s_textureGuids[tex];

    /// <summary>Get the deterministic GUID for a specific default sprite.</summary>
    public static Guid GuidFor(DefaultSprite sprite) => s_spriteGuids[sprite];

    /// <summary>Deterministic GUID for a built-in default font.</summary>
    public static Guid GuidFor(DefaultFont font) => s_fontGuids[font];

    /// <summary>
    /// Get the deterministic GUID for a default model's first mesh.
    /// </summary>
    public static Guid GuidForMesh(DefaultModel model, int meshIndex = 0) => DeterministicGuid($"$Default:Model/{model}/Mesh/{meshIndex}");
}
