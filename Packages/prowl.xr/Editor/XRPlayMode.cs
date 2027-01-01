using Prowl.Editor.Core;
using Prowl.Editor.Projects.Settings;
using Prowl.Runtime;

namespace Prowl.Editor.XREditor;

internal static class XRPlayMode
{
    [InitializeOnLoad]
    private static void Register()
    {
        EditorApplication.EnteringPlayMode += Enter;
        EditorApplication.ExitingPlayMode += Exit;
    }

    private static void Enter()
    {
        XRSettings settings = EditorRegistries.GetSettings<XRSettings>();
        settings.Apply();
        if (settings.StartInPlayMode) XR.Start(settings.TrackingOrigin);
    }

    // The session and handlers a game added belong to play mode, and would otherwise reach into the next.
    private static void Exit()
    {
        XR.Stop();
        XR.ForgetHandlers();
    }
}
