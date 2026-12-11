// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Echo;

namespace Prowl.Runtime;

/// <summary>Reads values from a settings file, for <see cref="EngineModule.ApplySettings"/>.</summary>
public static class SettingsExtensions
{
    public static float Float(this EchoObject settings, string key, float fallback) => settings.TryGet(key, out EchoObject? value) ? value.FloatValue : fallback;
    public static int Int(this EchoObject settings, string key, int fallback) => settings.TryGet(key, out EchoObject? value) ? value.IntValue : fallback;
    public static bool Bool(this EchoObject settings, string key, bool fallback) => settings.TryGet(key, out EchoObject? value) ? value.BoolValue : fallback;
}
