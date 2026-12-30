// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

using Prowl.Editor.Projects;
using Prowl.Rosetta;
using Prowl.Runtime;

namespace Prowl.Editor.Core;

/// <summary>The translations packages carry in Locale/&lt;lang&gt;.json, read again whenever scripts reload.</summary>
internal sealed class PackageLocales : ILocalizationProvider
{
    private const string Fallback = "en";

    public static PackageLocales Instance { get; } = new();

    private Dictionary<string, Dictionary<string, string>> _locales = [];
    private bool _loaded;

    // A package may not be translated, and Loc.TryGet does not use the fallback locale, so its English stands in.
    public bool SupportsLocale(string locale) => _locales.ContainsKey(locale) || _locales.ContainsKey(Fallback);

    public IReadOnlyDictionary<string, string> Load(string locale)
    {
        Dictionary<string, string> result = [];
        foreach (string source in (string[])[Fallback, locale])
            if (_locales.TryGetValue(source, out Dictionary<string, string>? entries))
                foreach ((string key, string value) in entries) result[key] = value;
        return result;
    }

    public void Clear() => _locales = [];

    public void Refresh()
    {
        Dictionary<string, Dictionary<string, string>> locales = [];
        foreach (string package in Project.Current?.PackageFolders() ?? [])
        {
            string folder = Path.Combine(package, "Locale");
            if (!Directory.Exists(folder)) continue;
            foreach (string file in Directory.EnumerateFiles(folder, "*.json"))
            {
                try
                {
                    string locale = Path.GetFileNameWithoutExtension(file);
                    if (!locales.TryGetValue(locale, out Dictionary<string, string>? entries)) locales[locale] = entries = [];
                    foreach ((string key, string value) in JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file)) ?? [])
                        entries[key] = value;
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[Editor] '{file}' could not be read: {ex.Message}");
                }
            }
        }

        _locales = locales;
        if (locales.Count > 0 || _loaded) Loc.Reload();
        _loaded = locales.Count > 0;
    }
}
