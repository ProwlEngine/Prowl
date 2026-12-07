// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Immutable;

namespace Prowl.NamingFixer;

/// <summary>The symbol kinds a naming rule can apply to, as named by <c>applicable_kinds</c>.</summary>
internal enum NamingKind
{
    Namespace,
    Class,
    Struct,
    Interface,
    Enum,
    Delegate,
    Property,
    Method,
    Field,
    Event,
    Parameter,
    TypeParameter,
    Local,
    LocalFunction,
}

/// <summary>The accessibilities a naming rule can apply to, as named by <c>applicable_accessibilities</c>.</summary>
internal enum NamingAccessibility
{
    Public,
    Internal,
    Private,
    Protected,
    ProtectedInternal,
    PrivateProtected,
    Local,
}

/// <summary>The modifiers a naming rule can require, as named by <c>required_modifiers</c>.</summary>
[Flags]
internal enum NamingModifiers
{
    None = 0,
    Abstract = 1,
    Async = 2,
    Const = 4,
    ReadOnly = 8,
    Static = 16,
}

/// <summary>The <c>capitalization</c> values of a naming style.</summary>
internal enum Capitalization
{
    PascalCase,
    CamelCase,
    FirstWordUpper,
    AllUpper,
    AllLower,
}

/// <summary>What a naming rule needs to know about a symbol to decide whether it applies.</summary>
internal readonly record struct SymbolFacts(NamingKind Kind, NamingAccessibility Accessibility, NamingModifiers Modifiers);

/// <summary>The EditorConfig spellings of the naming enums.</summary>
internal static class NamingNames
{
    public static readonly IReadOnlyDictionary<string, NamingKind> Kinds = new Dictionary<string, NamingKind>(StringComparer.OrdinalIgnoreCase)
    {
        ["namespace"] = NamingKind.Namespace,
        ["class"] = NamingKind.Class,
        ["struct"] = NamingKind.Struct,
        ["interface"] = NamingKind.Interface,
        ["enum"] = NamingKind.Enum,
        ["delegate"] = NamingKind.Delegate,
        ["property"] = NamingKind.Property,
        ["method"] = NamingKind.Method,
        ["field"] = NamingKind.Field,
        ["event"] = NamingKind.Event,
        ["parameter"] = NamingKind.Parameter,
        ["type_parameter"] = NamingKind.TypeParameter,
        ["local"] = NamingKind.Local,
        ["local_function"] = NamingKind.LocalFunction,
    };

    public static readonly IReadOnlyDictionary<string, NamingAccessibility> Accessibilities = new Dictionary<string, NamingAccessibility>(StringComparer.OrdinalIgnoreCase)
    {
        ["public"] = NamingAccessibility.Public,
        ["internal"] = NamingAccessibility.Internal,
        ["friend"] = NamingAccessibility.Internal,
        ["private"] = NamingAccessibility.Private,
        ["protected"] = NamingAccessibility.Protected,
        ["protected_internal"] = NamingAccessibility.ProtectedInternal,
        ["protected_friend"] = NamingAccessibility.ProtectedInternal,
        ["private_protected"] = NamingAccessibility.PrivateProtected,
        ["local"] = NamingAccessibility.Local,
    };

    public static readonly IReadOnlyDictionary<string, NamingModifiers> Modifiers = new Dictionary<string, NamingModifiers>(StringComparer.OrdinalIgnoreCase)
    {
        ["abstract"] = NamingModifiers.Abstract,
        ["must_inherit"] = NamingModifiers.Abstract,
        ["async"] = NamingModifiers.Async,
        ["const"] = NamingModifiers.Const,
        ["readonly"] = NamingModifiers.ReadOnly,
        ["static"] = NamingModifiers.Static,
        ["shared"] = NamingModifiers.Static,
    };

    /// <summary>Gets the EditorConfig spelling of a symbol kind, such as <c>type_parameter</c>.</summary>
    public static string ToConfigName(NamingKind kind) => Kinds.First(pair => pair.Value == kind).Key;
}

/// <summary>A naming style: the prefix, suffix, word separator and capitalization a name must have.</summary>
internal sealed record NamingStyle(string Prefix, string Suffix, string WordSeparator, Capitalization Capitalization)
{
    /// <summary>Single letter prefixes from other conventions (<c>m_</c>, <c>s_</c>, <c>g_</c>, <c>t_</c>) that a fix removes.</summary>
    private const string ScopePrefixLetters = "msgt";

    private bool IsLetterPrefix => Prefix.Length > 0 && Prefix.All(char.IsLetter);

    /// <summary>Checks whether a name already follows this style.</summary>
    public bool IsCompliant(string name)
    {
        if (name.Length < Prefix.Length + Suffix.Length
            || !name.StartsWith(Prefix, StringComparison.Ordinal)
            || !name.EndsWith(Suffix, StringComparison.Ordinal))
            return false;

        string core = name.Substring(Prefix.Length, name.Length - Prefix.Length - Suffix.Length);
        string[] words = SplitWords(core);
        for (int i = 0; i < words.Length; i++)
        {
            if (!IsWordCompliant(words[i], i == 0))
                return false;
        }
        return true;
    }

    /// <summary>Builds the name this style expects for <paramref name="name"/>, or null when no compliant name can be made.</summary>
    public string? MakeCompliant(string name)
    {
        string core = name;
        if (Suffix.Length > 0 && core.EndsWith(Suffix, StringComparison.Ordinal))
            core = core[..^Suffix.Length];
        core = StripPrefixes(core);
        if (core.Length == 0)
            return null;

        string[] words = SplitWords(core);
        for (int i = 0; i < words.Length; i++)
            words[i] = FixWord(words[i], i == 0);

        string result = Prefix + string.Join(WordSeparator, words) + Suffix;
        return IsCompliant(result) ? result : null;
    }

    /// <summary>Removes this style's prefix, or a prefix from another convention, from the start of a name.</summary>
    private string StripPrefixes(string core)
    {
        if (Prefix.Length > 0 && core.Length > Prefix.Length)
        {
            // "IFoo" and "TKey" already carry the prefix; "Inventory" and "Tile" do not.
            if (core.StartsWith(Prefix, StringComparison.Ordinal) && !(IsLetterPrefix && char.IsLower(core[Prefix.Length])))
                core = core[Prefix.Length..];
            else if (IsLetterPrefix && core.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && char.IsUpper(core[Prefix.Length]))
                core = core[Prefix.Length..];
        }

        core = core.TrimStart('_');
        if (core.Length > 2 && core[1] == '_' && ScopePrefixLetters.Contains(char.ToLowerInvariant(core[0])))
            core = core[2..].TrimStart('_');
        return core;
    }

    private string[] SplitWords(string core) => WordSeparator.Length == 0 ? [core] : core.Split(WordSeparator);

    /// <summary>Checks one word of a name against the capitalization.</summary>
    private bool IsWordCompliant(string word, bool isFirst)
    {
        if (word.Length == 0)
            return true;

        // A leading underscore is never part of a cased word; it has to come from the prefix.
        char first = word[0];
        if (isFirst && first == '_' && Capitalization != Capitalization.AllUpper && Capitalization != Capitalization.AllLower)
            return false;

        return Capitalization switch
        {
            Capitalization.PascalCase => !char.IsLower(first),
            Capitalization.CamelCase => isFirst ? !char.IsUpper(first) : !char.IsLower(first),
            Capitalization.FirstWordUpper => isFirst ? !char.IsLower(first) : !char.IsUpper(first),
            Capitalization.AllUpper => !word.Any(char.IsLower),
            Capitalization.AllLower => !word.Any(char.IsUpper),
            _ => true,
        };
    }

    /// <summary>Changes the case of one word to match the capitalization.</summary>
    private string FixWord(string word, bool isFirst)
    {
        if (word.Length == 0)
            return word;

        return Capitalization switch
        {
            Capitalization.PascalCase => UpperFirst(word),
            Capitalization.CamelCase => isFirst ? LowerLeadingCapitals(word) : UpperFirst(word),
            Capitalization.FirstWordUpper => isFirst ? UpperFirst(word) : LowerFirst(word),
            Capitalization.AllUpper => word.ToUpperInvariant(),
            Capitalization.AllLower => word.ToLowerInvariant(),
            _ => word,
        };
    }

    private static string UpperFirst(string word) => char.ToUpperInvariant(word[0]) + word[1..];

    private static string LowerFirst(string word) => char.ToLowerInvariant(word[0]) + word[1..];

    /// <summary>Lowers a leading run of capitals as one word, so <c>ID</c> becomes <c>id</c> and <c>HTTPRequest</c> becomes <c>httpRequest</c>.</summary>
    private static string LowerLeadingCapitals(string word)
    {
        int run = 0;
        while (run < word.Length && char.IsUpper(word[run]))
            run++;

        if (run <= 1)
            return run == 0 ? word : LowerFirst(word);
        if (run == word.Length || word[run..] == "s")
            return word[..run].ToLowerInvariant() + word[run..];

        // The last capital of the run starts the next word when lowercase letters follow it.
        int lowerCount = char.IsLower(word[run]) ? run - 1 : run;
        return word[..lowerCount].ToLowerInvariant() + word[lowerCount..];
    }
}

/// <summary>The symbols a naming rule applies to.</summary>
internal sealed record SymbolSpec(IReadOnlySet<NamingKind> Kinds, IReadOnlySet<NamingAccessibility> Accessibilities, NamingModifiers Modifiers)
{
    /// <summary>Checks whether a symbol with these facts falls under this specification.</summary>
    public bool Matches(SymbolFacts facts)
        => Kinds.Contains(facts.Kind)
        && Accessibilities.Contains(facts.Accessibility)
        && (facts.Modifiers & Modifiers) == Modifiers;
}

/// <summary>One <c>dotnet_naming_rule</c>: which symbols it covers and the style they must follow.</summary>
internal sealed record NamingRule(string Name, SymbolSpec Symbols, NamingStyle Style, bool Enabled);

/// <summary>The naming rules that apply to one source file, in the order the IDE checks them.</summary>
internal sealed class NamingRuleSet
{
    private readonly ImmutableArray<NamingRule> _rules;

    private NamingRuleSet(ImmutableArray<NamingRule> rules) => _rules = rules;

    /// <summary>Gets the rules, most specific first.</summary>
    public ImmutableArray<NamingRule> Rules => _rules;

    /// <summary>Reads the naming rules out of a file's EditorConfig options.</summary>
    public static NamingRuleSet Parse(IReadOnlyDictionary<string, string> options)
    {
        Dictionary<string, Dictionary<string, string>> rules = GroupByName(options, "dotnet_naming_rule.");
        Dictionary<string, Dictionary<string, string>> symbols = GroupByName(options, "dotnet_naming_symbols.");
        Dictionary<string, Dictionary<string, string>> styles = GroupByName(options, "dotnet_naming_style.");

        List<NamingRule> parsed = [];
        foreach ((string ruleName, Dictionary<string, string> properties) in rules)
        {
            if (!properties.TryGetValue("symbols", out string? symbolsName)
                || !properties.TryGetValue("style", out string? styleName)
                || !properties.TryGetValue("severity", out string? severity)
                || !symbols.TryGetValue(symbolsName, out Dictionary<string, string>? symbolProperties)
                || !styles.TryGetValue(styleName, out Dictionary<string, string>? styleProperties))
                continue;

            SymbolSpec? spec = ParseSymbols(symbolProperties);
            NamingStyle? style = ParseStyle(styleProperties);
            if (spec == null || style == null)
                continue;

            bool enabled = !severity.Equals("none", StringComparison.OrdinalIgnoreCase);
            parsed.Add(new NamingRule(ruleName, spec, style, enabled));
        }

        // The IDE ignores rule order in the file and checks the most specific rules first: more required
        // modifiers, then fewer accessibilities, then fewer symbol kinds.
        ImmutableArray<NamingRule> ordered =
        [
            .. parsed
                .OrderByDescending(rule => CountBits((int)rule.Symbols.Modifiers))
                .ThenBy(rule => rule.Symbols.Accessibilities.Count)
                .ThenBy(rule => rule.Symbols.Kinds.Count)
                .ThenBy(rule => rule.Name, StringComparer.Ordinal),
        ];
        return new NamingRuleSet(ordered);
    }

    /// <summary>Finds the first rule that covers a symbol, or null when none does.</summary>
    public NamingRule? FindRule(SymbolFacts facts)
    {
        foreach (NamingRule rule in _rules)
        {
            if (rule.Symbols.Matches(facts))
                return rule;
        }
        return null;
    }

    /// <summary>Groups keys such as <c>prefix.name.property</c> into a property map per name.</summary>
    private static Dictionary<string, Dictionary<string, string>> GroupByName(IReadOnlyDictionary<string, string> options, string prefix)
    {
        Dictionary<string, Dictionary<string, string>> groups = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string key, string value) in options)
        {
            if (!key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            string rest = key[prefix.Length..];
            int dot = rest.LastIndexOf('.');
            if (dot <= 0)
                continue;

            string name = rest[..dot];
            if (!groups.TryGetValue(name, out Dictionary<string, string>? properties))
                groups[name] = properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            properties[rest[(dot + 1)..]] = value.Trim();
        }
        return groups;
    }

    /// <summary>Parses a <c>dotnet_naming_symbols</c> group, or returns null when it names no symbol kinds.</summary>
    private static SymbolSpec? ParseSymbols(Dictionary<string, string> properties)
    {
        HashSet<NamingKind> kinds = ParseList(properties.GetValueOrDefault("applicable_kinds", "*"), NamingNames.Kinds);
        HashSet<NamingAccessibility> accessibilities = ParseList(properties.GetValueOrDefault("applicable_accessibilities", "*"), NamingNames.Accessibilities);

        NamingModifiers modifiers = NamingModifiers.None;
        foreach (string token in SplitList(properties.GetValueOrDefault("required_modifiers", "")))
        {
            if (NamingNames.Modifiers.TryGetValue(token, out NamingModifiers modifier))
                modifiers |= modifier;
        }

        return kinds.Count == 0 || accessibilities.Count == 0 ? null : new SymbolSpec(kinds, accessibilities, modifiers);
    }

    /// <summary>Parses a <c>dotnet_naming_style</c> group, or returns null when its capitalization is missing or unknown.</summary>
    private static NamingStyle? ParseStyle(Dictionary<string, string> properties)
    {
        Capitalization? capitalization = properties.GetValueOrDefault("capitalization", "").ToLowerInvariant() switch
        {
            "pascal_case" => Capitalization.PascalCase,
            "camel_case" => Capitalization.CamelCase,
            "first_word_upper" => Capitalization.FirstWordUpper,
            "all_upper" => Capitalization.AllUpper,
            "all_lower" => Capitalization.AllLower,
            _ => null,
        };
        if (capitalization == null)
            return null;

        return new NamingStyle(
            properties.GetValueOrDefault("required_prefix", ""),
            properties.GetValueOrDefault("required_suffix", ""),
            properties.GetValueOrDefault("word_separator", ""),
            capitalization.Value);
    }

    /// <summary>Parses a comma separated list where <c>*</c> means every value.</summary>
    private static HashSet<T> ParseList<T>(string value, IReadOnlyDictionary<string, T> names)
    {
        HashSet<T> result = [];
        foreach (string token in SplitList(value))
        {
            if (token == "*")
                result.UnionWith(names.Values);
            else if (names.TryGetValue(token, out T? item))
                result.Add(item);
        }
        return result;
    }

    private static IEnumerable<string> SplitList(string value)
        => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static int CountBits(int value) => System.Numerics.BitOperations.PopCount((uint)value);
}
