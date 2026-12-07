// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Prowl.NamingFixer;

/// <summary>The EditorConfig settings the fixer needs for one source file.</summary>
/// <param name="Rules">The naming rules that apply to the file.</param>
/// <param name="NamingDisabled">True when <c>dotnet_diagnostic.IDE1006.severity</c> is <c>none</c> for the file.</param>
/// <param name="Generated">True when the file is marked <c>generated_code = true</c>.</param>
internal sealed record FileOptions(NamingRuleSet Rules, bool NamingDisabled, bool Generated);

/// <summary>Reads the .editorconfig files that apply to a set of source files.</summary>
internal sealed class EditorConfigOptions
{
    private const string NamingDiagnosticId = "IDE1006";

    private readonly AnalyzerConfigSet _set;
    private readonly Dictionary<string, FileOptions> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, NamingRuleSet> _ruleSetsByFingerprint = new(StringComparer.Ordinal);

    private EditorConfigOptions(AnalyzerConfigSet set) => _set = set;

    /// <summary>Finds and parses every .editorconfig file in the folders of the given source files and their parents.</summary>
    public static EditorConfigOptions Load(IEnumerable<string> sourcePaths)
    {
        Dictionary<string, AnalyzerConfig> configs = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> visitedFolders = new(StringComparer.OrdinalIgnoreCase);

        foreach (string sourcePath in sourcePaths)
        {
            for (string? folder = Path.GetDirectoryName(sourcePath); folder != null; folder = Path.GetDirectoryName(folder))
            {
                if (!visitedFolders.Add(folder))
                    break;

                string configPath = Path.Combine(folder, ".editorconfig");
                if (!File.Exists(configPath))
                    continue;

                string content = File.ReadAllText(configPath);
                configs[configPath] = AnalyzerConfig.Parse(SourceText.From(content), configPath);
                if (IsRoot(content))
                    break;
            }
        }

        return new EditorConfigOptions(AnalyzerConfigSet.Create(configs.Values.ToList()));
    }

    /// <summary>Checks for <c>root = true</c> before the first section, which stops the search for parent configs.</summary>
    private static bool IsRoot(string content)
    {
        foreach (string rawLine in content.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.StartsWith('['))
                return false;
            int equals = line.IndexOf('=');
            if (equals > 0 && line[..equals].Trim().Equals("root", StringComparison.OrdinalIgnoreCase))
                return line[(equals + 1)..].Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    /// <summary>Gets the settings for one source file.</summary>
    public FileOptions For(string sourcePath)
    {
        if (_byPath.TryGetValue(sourcePath, out FileOptions? cached))
            return cached;

        AnalyzerConfigOptionsResult result = _set.GetOptionsForSourcePath(sourcePath);

        // Most files share the same naming settings, so parse each distinct set once.
        string fingerprint = string.Join('\n', result.AnalyzerOptions
            .Where(pair => pair.Key.StartsWith("dotnet_naming_", StringComparison.OrdinalIgnoreCase))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Key + "=" + pair.Value));
        if (!_ruleSetsByFingerprint.TryGetValue(fingerprint, out NamingRuleSet? rules))
            _ruleSetsByFingerprint[fingerprint] = rules = NamingRuleSet.Parse(result.AnalyzerOptions);

        bool disabled = result.TreeOptions.TryGetValue(NamingDiagnosticId, out ReportDiagnostic severity) && severity == ReportDiagnostic.Suppress;
        bool generated = result.AnalyzerOptions.TryGetValue("generated_code", out string? generatedValue)
            && generatedValue.Equals("true", StringComparison.OrdinalIgnoreCase);

        FileOptions options = new(rules, disabled, generated);
        _byPath[sourcePath] = options;
        return options;
    }
}
