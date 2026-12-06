using System.Text.Json.Serialization;
namespace Prowl.Clay.Formats.Gltf;

[JsonSerializable(typeof(GltfDom))]
[JsonSerializable(typeof(GltfPunctualLights))]
[JsonSerializable(typeof(GltfNodeLightRef))]
[JsonSerializable(typeof(Dictionary<string, string[]>), TypeInfoPropertyName = "MorphTargets")]
[JsonSerializable(typeof(Dictionary<string, float[]>), TypeInfoPropertyName = "KHRTextureTransform")]
[JsonSerializable(typeof(Dictionary<string, float>), TypeInfoPropertyName = "KHRMaterialsEmissiveStrength")]
internal partial class GltfJsonContext : JsonSerializerContext
{
}
