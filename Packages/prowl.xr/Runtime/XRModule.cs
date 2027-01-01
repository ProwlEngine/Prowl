// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Graphite;
using Prowl.Graphite.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Vector;

[assembly: Prowl.Runtime.EngineModule(typeof(Prowl.Runtime.XRModule))]

namespace Prowl.Runtime;

internal sealed class XRModule : EngineModule
{
    private const string SettingsFile = "XRSettings";

    public override void ConfigureGraphics(ref GraphicsDeviceOptions options, ref VulkanDeviceOptions vulkan)
    {
        if (PlayerSettingsLoader.Read(SettingsFile) is { } settings)
        {
            XR.RenderScale = settings.GetValue<float>("RenderScale", XR.RenderScale);
            if (settings.GetValue<bool>("StartInPlayer", false)) XR.InitializeOnStartup = true;
        }
        XR.ConfigureGraphics(ref vulkan);
    }

    public override void Initialize()
    {
        Camera.OutputProvider = new HeadsetOutput();
        Application.FramePacer = PacesFrames;
        // Ends the frame even when the frame loop threw before it did, since a waited frame left open stalls the runtime
        Graphics.BeforeSubmit += XR.EndFrame;
        XRInputSource.Register();

        if (PlayerSettingsLoader.Read(SettingsFile) is { } settings && settings.GetValue<bool>("StartInPlayer", false))
            XR.Start((XRTrackingOrigin)settings.GetValue<int>("TrackingOrigin", (int)XRTrackingOrigin.Floor));
    }

    public override void BeginFrame() => XR.BeginFrame();

    public override void EndFrame()
    {
        XR.RenderMissedEyes(Scene.HasMain ? Scene.Main : null);
        XR.EndFrame();
    }

    public override void Closing() => XR.Stop();

    public override void Shutdown()
    {
        XR.Suspend();
        XRInputSource.Unregister();
        Graphics.BeforeSubmit -= XR.EndFrame;
        Application.FramePacer = null;
        Camera.OutputProvider = null;
    }

    private static bool PacesFrames() => XR.IsPacingFrames;

    private sealed class HeadsetOutput : ICameraOutputProvider
    {
        public bool TryGetTarget(Camera camera, out Framebuffer? target)
        {
            target = null;
            if (!XR.ShouldRenderStereo(camera)) return false;
            if (XR.ClaimEyes(camera, out Framebuffer eyes)) target = eyes;
            return true;
        }

        public void Present(Camera camera, Framebuffer screen) => XR.MirrorEyes(camera, screen);

        public void ScreenViewAdded(Framebuffer screen, Float4 viewport) => XR.CoverMirror(screen, viewport);

        // The camera is the head, and the eye is placed relative to it
        public ViewLayer GetLayer(Camera camera, int layer)
        {
            XRView eye = XR.GetEyeView(XR.EyeDrawnInLayer(camera, layer));
            Float3 position = camera.Transform.TransformPoint(eye.Position);
            Quaternion rotation = camera.Transform.Rotation * eye.Rotation;
            float width = eye.TanRight - eye.TanLeft, height = eye.TanUp - eye.TanDown;
            return new ViewLayer
            {
                View = Float4x4.CreateLookTo(Float3.Zero, Quaternion.Forward(rotation), Quaternion.Up(rotation)),
                Projection = new Float4x4(
                    new Float4(2f / width, 0, 0, 0),
                    new Float4(0, 2f / height, 0, 0),
                    new Float4(-(eye.TanRight + eye.TanLeft) / width, -(eye.TanUp + eye.TanDown) / height, 0, 1),
                    new Float4(0, 0, Maths.Max(camera.NearClipPlane, 0.0001f), 0)),
                Position = new Double3(position.X, position.Y, position.Z),
            };
        }
    }
}
