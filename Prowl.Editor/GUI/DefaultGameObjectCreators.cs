using System.Linq;

using Prowl.Editor.Core;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.GUI.SceneView;
using Prowl.Editor.Projects;
using Prowl.Editor.Theming;
using Prowl.Runtime;
using Prowl.Runtime.ParticleSystem;
using Prowl.Runtime.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Runtime.Terrain;
using Prowl.Vector;

namespace Prowl.Editor.GUI;

internal static class DefaultGameObjectCreators
{
    [MenuItem("GameObject/Empty Object", priority: 0, Icon = EditorIcons.Cube)]
    static void CreateEmpty()
    {
        HierarchyPanel.CreateGameObject("GameObject", MenuContext.ActiveGameObject);
    }

    [MenuItem("GameObject/Empty Child", priority: 1, Icon = EditorIcons.Sitemap)]
    static void CreateEmptyChild()
    {
        GameObject? parent = MenuContext.ActiveGameObject;
        if (parent.IsNotValid()) return;
        HierarchyPanel.CreateGameObject("GameObject", parent);
    }

    // Nothing to parent to from the scene-root menu, or with an empty selection.
    [MenuItem("GameObject/Empty Child", isValidate: true)]
    static bool ValidateCreateEmptyChild() => MenuContext.ActiveGameObject.IsValid();

    [MenuItem("GameObject/Empty Parent", priority: 2, Icon = EditorIcons.ObjectGroup, SelectionWide = true)]
    static void CreateEmptyParent() => HierarchyPanel.CreateEmptyParent();

    // Wrapping is defined by what's selected, not by where the menu was opened.
    [MenuItem("GameObject/Empty Parent", isValidate: true)]
    static bool ValidateCreateEmptyParent() => Selection.GetSelected<GameObject>().Any();

    [MenuItem("GameObject/3D Object/Cube", priority: 10, Icon = EditorIcons.Cube, Separator = true)]
    static void CreateCube() => CreatePrimitive("Cube", DefaultModel.Cube);

    [MenuItem("GameObject/3D Object/Sphere", priority: 11, Icon = EditorIcons.CircleDot)]
    static void CreateSphere() => CreatePrimitive("Sphere", DefaultModel.Sphere);

    [MenuItem("GameObject/3D Object/Capsule", priority: 12, Icon = EditorIcons.Capsules)]
    static void CreateCapsule() => CreatePrimitive("Capsule", DefaultModel.Capsule);

    [MenuItem("GameObject/3D Object/Cylinder", priority: 13, Icon = EditorIcons.Circle)]
    static void CreateCylinder() => CreatePrimitive("Cylinder", DefaultModel.Cylinder);

    [MenuItem("GameObject/3D Object/Cone", priority: 14, Icon = EditorIcons.CaretUp)]
    static void CreateCone() => CreatePrimitive("Cone", DefaultModel.Cone);

    [MenuItem("GameObject/3D Object/Plane", priority: 15, Icon = EditorIcons.Square)]
    static void CreatePlane() => CreatePrimitive("Plane", DefaultModel.Plane);

    [MenuItem("GameObject/3D Object/Text Mesh", priority: 20, Icon = EditorIcons.Font, Separator = true)]
    static void CreateTextMesh()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Text Mesh", MenuContext.ActiveGameObject);
        TextMeshComponent text = go.AddComponent<TextMeshComponent>();
        text.Text = "New Text";
    }

    [MenuItem("GameObject/3D Object/Line", priority: 21, Icon = EditorIcons.BezierCurve)]
    static void CreateLine()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Line", MenuContext.ActiveGameObject);
        LineRenderer line = go.AddComponent<LineRenderer>();
        line.Material = AssetDatabase.Get<Material>(BuiltInAssets.GuidFor(DefaultMaterial.Line));
        line.Points = [Float3.Zero, new Float3(0, 0, 1)];
    }

    [MenuItem("GameObject/3D Object/Terrain", priority: 25, Icon = EditorIcons.Mountain, Separator = true)]
    static void CreateTerrain()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Terrain", MenuContext.ActiveGameObject);
        TerrainComponent terrain = go.AddComponent<TerrainComponent>();
        go.AddComponent<TerrainCollider>();

        var terrainData = new TerrainData();
        terrain.Data = terrainData;

        EditorAssetBackend? db = EditorAssetBackend.Instance;
        if (db != null)
        {
            string name = AssetCreateMenu.FindUniqueName(Project.Current.AssetsPath, "New Terrain Data", ".terraindata");
            db.CreateAsset(terrainData, name);
        }
    }

    [MenuItem("GameObject/3D Object/Ocean", priority: 26, Icon = EditorIcons.Water)]
    static void CreateOcean()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Ocean", MenuContext.ActiveGameObject);
        go.AddComponent<Ocean>();
    }

    [MenuItem("GameObject/2D Object/Sprite", priority: 30, Icon = EditorIcons.Image)]
    static void CreateSprite()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Sprite", MenuContext.ActiveGameObject);
        go.AddComponent<SpriteRenderer>();
    }

    [MenuItem("GameObject/Light/Directional Light", priority: 35, Icon = EditorIcons.Sun)]
    static void CreateDirectionalLight() => CreateLight<DirectionalLight>("Directional Light", new Float3(50, 210, 0));

    [MenuItem("GameObject/Light/Point Light", priority: 36, Icon = EditorIcons.Lightbulb)]
    static void CreatePointLight() => CreateLight<PointLight>("Point Light", Float3.Zero);

    [MenuItem("GameObject/Light/Spot Light", priority: 37, Icon = EditorIcons.Bullseye)]
    static void CreateSpotLight() => CreateLight<SpotLight>("Spot Light", new Float3(90, 0, 0));

    [MenuItem("GameObject/Light/Rect Light", priority: 38, Icon = EditorIcons.Lightbulb)]
    static void CreateRectLight() => CreateLight<RectLight>("Rect Light", new Float3(90, 0, 0));

    [MenuItem("GameObject/Light/Disk Light", priority: 39, Icon = EditorIcons.Lightbulb)]
    static void CreateDiskLight() => CreateLight<DiskLight>("Disk Light", new Float3(90, 0, 0));

    [MenuItem("GameObject/Light/Tube Light", priority: 40, Icon = EditorIcons.Lightbulb)]
    static void CreateTubeLight() => CreateLight<TubeLight>("Tube Light", Float3.Zero);

    [MenuItem("GameObject/Light/Reflection Probe", priority: 45, Icon = EditorIcons.Globe, Separator = true)]
    static void CreateReflectionProbe()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Reflection Probe", MenuContext.ActiveGameObject);
        go.AddComponent<ReflectionProbe>();
    }

    [MenuItem("GameObject/Light/Light Probe Group", priority: 46, Icon = EditorIcons.Braille)]
    static void CreateLightProbeGroup()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Light Probe Group", MenuContext.ActiveGameObject);
        go.AddComponent<LightProbeGroup>();
    }

    [MenuItem("GameObject/Volume/Global Volume", priority: 50, Icon = EditorIcons.Globe)]
    static void CreateGlobalVolume() => CreateVolume("Global Volume", global: true);

    [MenuItem("GameObject/Volume/Box Volume", priority: 51, Icon = EditorIcons.Cube)]
    static void CreateBoxVolume() => CreateVolume("Box Volume", global: false);

    static void CreateVolume(string name, bool global)
    {
        GameObject go = HierarchyPanel.CreateGameObject(name, MenuContext.ActiveGameObject);
        Volume volume = go.AddComponent<Volume>();
        volume.IsGlobal = global;
        volume.SharedProfile = new VolumeProfile();
    }

    static void CreateLight<T>(string name, Float3 euler) where T : Light, new()
    {
        GameObject go = HierarchyPanel.CreateGameObject(name, MenuContext.ActiveGameObject);
        go.Transform.Rotation = Quaternion.FromEuler(euler);
        go.AddComponent<T>();
    }

    [MenuItem("GameObject/Volume/Fog/Global", priority: 55, Icon = EditorIcons.Cloud, Separator = true)]
    static void CreateGlobalFogVolume()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Global Fog Volume", MenuContext.ActiveGameObject);
        FogVolume v = go.AddComponent<FogVolume>();
        v.Shape = FogVolumeShape.Global;
    }

    [MenuItem("GameObject/Volume/Fog/Box", priority: 56, Icon = EditorIcons.Cube)]
    static void CreateBoxFogVolume()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Box Fog Volume", MenuContext.ActiveGameObject);
        go.Transform.LocalScale = new Float3(2, 2, 2);
        FogVolume v = go.AddComponent<FogVolume>();
        v.Shape = FogVolumeShape.Box;
    }

    [MenuItem("GameObject/Volume/Fog/Sphere", priority: 57, Icon = EditorIcons.CircleDot)]
    static void CreateSphereFogVolume()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Sphere Fog Volume", MenuContext.ActiveGameObject);
        go.Transform.LocalScale = new Float3(3, 3, 3);
        FogVolume v = go.AddComponent<FogVolume>();
        v.Shape = FogVolumeShape.Sphere;
    }

    [MenuItem("GameObject/Volume/Fog/Cylinder", priority: 58, Icon = EditorIcons.Circle)]
    static void CreateCylinderFogVolume()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Cylinder Fog Volume", MenuContext.ActiveGameObject);
        go.Transform.LocalScale = new Float3(2, 3, 2);
        FogVolume v = go.AddComponent<FogVolume>();
        v.Shape = FogVolumeShape.Cylinder;
    }

    [MenuItem("GameObject/Volume/Fog/Cone", priority: 59, Icon = EditorIcons.Bullseye)]
    static void CreateConeFogVolume()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Cone Fog Volume", MenuContext.ActiveGameObject);
        go.Transform.LocalScale = new Float3(1, 4, 1);
        FogVolume v = go.AddComponent<FogVolume>();
        v.Shape = FogVolumeShape.Cone;
    }

    [MenuItem("GameObject/Effects/Particle System", priority: 60, Icon = EditorIcons.SprayCanSparkles)]
    static void CreateParticleSystem()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Particle System", MenuContext.ActiveGameObject);
        ParticleSystemComponent ps = go.AddComponent<ParticleSystemComponent>();
        ps.Renderer.Material = AssetDatabase.Get<Material>(BuiltInAssets.GuidFor(DefaultMaterial.Particle));
        ps.Initial.StartLifetime = new MinMaxCurve(2f);
        ps.Initial.StartSpeed = new MinMaxCurve(3f);
        ps.Initial.StartSize = new MinMaxCurve(0.2f);
    }

    [MenuItem("GameObject/Effects/Decal", priority: 61, Icon = EditorIcons.Stamp)]
    static void CreateDecal()
    {
        // Forward up, the opposite of a downward spot light, so it lands on the ground.
        GameObject go = HierarchyPanel.CreateGameObject("Decal", MenuContext.ActiveGameObject);
        go.Transform.Rotation = Quaternion.FromEuler(new Float3(-90, 0, 0));
        go.AddComponent<Decal>();
    }

    [MenuItem("GameObject/Effects/Wind Zone", priority: 62, Icon = EditorIcons.Wind)]
    static void CreateWindZone()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Wind Zone", MenuContext.ActiveGameObject);
        go.AddComponent<WindZone>();
    }

    [MenuItem("GameObject/Physics/Character Controller", priority: 70, Icon = EditorIcons.PersonWalking)]
    static void CreateCharacterController()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Character", MenuContext.ActiveGameObject);
        go.AddComponent<CharacterController>();
    }

    [MenuItem("GameObject/Physics/Trigger Volume", priority: 71, Icon = EditorIcons.BorderNone)]
    static void CreateTriggerVolume()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Trigger Volume", MenuContext.ActiveGameObject);
        go.AddComponent<TriggerVolume>();
    }

    [MenuItem("GameObject/Physics/Wheel", priority: 72, Icon = EditorIcons.Dharmachakra)]
    static void CreateWheel()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Wheel", MenuContext.ActiveGameObject);
        go.AddComponent<WheelCollider>();
    }

    [MenuItem("GameObject/Navigation/NavMesh Surface", priority: 75, Icon = EditorIcons.Map)]
    static void CreateNavMeshSurface()
    {
        GameObject go = HierarchyPanel.CreateGameObject("NavMesh Surface", MenuContext.ActiveGameObject);
        go.AddComponent<NavMeshSurface>();
    }

    [MenuItem("GameObject/Navigation/NavMesh Link", priority: 76, Icon = EditorIcons.Link)]
    static void CreateNavMeshLink()
    {
        GameObject go = HierarchyPanel.CreateGameObject("NavMesh Link", MenuContext.ActiveGameObject);
        go.AddComponent<NavMeshLink>();
    }

    [MenuItem("GameObject/Navigation/NavMesh Modifier Volume", priority: 77, Icon = EditorIcons.Cube)]
    static void CreateNavMeshModifierVolume()
    {
        GameObject go = HierarchyPanel.CreateGameObject("NavMesh Modifier Volume", MenuContext.ActiveGameObject);
        go.AddComponent<NavMeshModifierVolume>();
    }

    [MenuItem("GameObject/Navigation/NavMesh Obstacle", priority: 78, Icon = EditorIcons.Ban)]
    static void CreateNavMeshObstacle()
    {
        GameObject go = HierarchyPanel.CreateGameObject("NavMesh Obstacle", MenuContext.ActiveGameObject);
        go.AddComponent<NavMeshObstacle>();
    }

    [MenuItem("GameObject/Audio/Audio Source", priority: 80, Icon = EditorIcons.VolumeHigh)]
    static void CreateAudioSource()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Audio Source", MenuContext.ActiveGameObject);
        go.AddComponent<AudioSource>();
    }

    [MenuItem("GameObject/Audio/Audio Listener", priority: 81, Icon = EditorIcons.Headphones)]
    static void CreateAudioListener()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Audio Listener", MenuContext.ActiveGameObject);
        go.AddComponent<AudioListener>();
    }

    [MenuItem("GameObject/Camera", priority: 130, Icon = EditorIcons.Camera, Separator = true)]
    static void CreateCamera()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Camera", MenuContext.ActiveGameObject);
        go.AddComponent<Camera>().Profile = VolumeProfile.CreateCameraDefault("Camera Profile");
    }

    private static void CreatePrimitive(string name, DefaultModel model)
    {
        GameObject go = HierarchyPanel.CreateGameObject(name, MenuContext.ActiveGameObject);
        MeshRenderer renderer = go.AddComponent<MeshRenderer>();
        renderer.Mesh = AssetDatabase.Get<Mesh>(BuiltInAssets.GuidForMesh(model));
        renderer.Material = AssetDatabase.Get<Material>(BuiltInAssets.GuidFor(DefaultMaterial.Standard));

        // Each collider's defaults match its primitive's size: radius 0.5, and 2 tall where it has a height.
        switch (model)
        {
            case DefaultModel.Cube: go.AddComponent<BoxCollider>(); break;
            case DefaultModel.Sphere: go.AddComponent<SphereCollider>(); break;
            case DefaultModel.Capsule: go.AddComponent<CapsuleCollider>(); break;
            case DefaultModel.Cylinder: go.AddComponent<CylinderCollider>(); break;
            // The cone shape sits on its centre of mass, a quarter of its height above the base.
            case DefaultModel.Cone: go.AddComponent<ConeCollider>().Center = new Float3(0, -0.5f, 0); break;
            case DefaultModel.Plane: go.AddComponent<MeshCollider>(); break;
        }
    }
}
