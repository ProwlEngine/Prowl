// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.CommandLine;

namespace Prowl.NamingFixer;

/// <summary>Command line entry point. See README.md for usage.</summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Option<FileInfo> solution = new("--solution", "-s")
        {
            Description = "The solution to load (.sln or .slnx). Renames are applied across every project in it.",
            Required = true,
        };
        Option<string[]> projects = new("--project", "-p")
        {
            Description = "A project whose declarations to fix, by name, file name or path. Repeat for more. Default: every project.",
        };
        Option<VisibilityScope> visibility = new("--visibility", "-v")
        {
            Description = "NonPublic: private, internal and protected symbols that aren't public API. Public: symbols visible outside their assembly. All: both.",
            DefaultValueFactory = _ => VisibilityScope.NonPublic,
        };
        Option<string[]> kinds = new("--kinds", "-k")
        {
            Description = "Comma separated symbol kinds to rename, as named in .editorconfig: class, struct, interface, enum, delegate, property, method, field, event, parameter, type_parameter, local, local_function. Default: all of them.",
        };
        Option<bool> apply = new("--apply")
        {
            Description = "Write the changes. Without this the tool only reports what it would rename.",
        };
        Option<int?> limit = new("--limit", "-n")
        {
            Description = "Rename at most this many symbols.",
        };
        Option<string?> framework = new("--framework", "-f")
        {
            Description = "Load multi-targeted projects for this target framework only, such as net11.0. Faster, but code under #if for other frameworks is not renamed.",
        };
        Option<bool> noVerify = new("--no-verify")
        {
            Description = "Skip compiling the changed projects to check for new errors.",
        };
        Option<bool> allowErrors = new("--allow-errors")
        {
            Description = "Write the changes even when verification finds new compile errors.",
        };
        Option<bool> ignoreStrings = new("--ignore-string-matches")
        {
            Description = "Rename members and types even when their name appears in a string literal somewhere in the solution.",
        };

        RootCommand root = new("Renames symbols to follow the naming rules in .editorconfig, keeping Echo saved data loadable.")
        {
            solution, projects, visibility, kinds, apply, limit, framework, noVerify, allowErrors, ignoreStrings,
        };

        root.SetAction(async (ParseResult result, CancellationToken cancellationToken) =>
        {
            HashSet<NamingKind>? selectedKinds = ParseKinds(result.GetValue(kinds) ?? []);
            if (selectedKinds == null)
                return 2;

            FixerOptions options = new(
                result.GetValue(solution)!.FullName,
                result.GetValue(projects) ?? [],
                result.GetValue(visibility),
                selectedKinds,
                result.GetValue(apply),
                result.GetValue(limit),
                result.GetValue(framework),
                !result.GetValue(noVerify),
                result.GetValue(allowErrors),
                result.GetValue(ignoreStrings));

            return await new NamingFixer(options, Console.Out).RunAsync(cancellationToken);
        });

        return await root.Parse(args).InvokeAsync();
    }

    /// <summary>Parses the --kinds values, or prints an error and returns null for an unknown or unsupported kind.</summary>
    private static HashSet<NamingKind>? ParseKinds(string[] values)
    {
        IEnumerable<string> tokens = values.SelectMany(value => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        HashSet<NamingKind> kinds = [];
        foreach (string token in tokens)
        {
            if (!NamingNames.Kinds.TryGetValue(token, out NamingKind kind))
            {
                Console.Error.WriteLine($"error: unknown symbol kind '{token}'.");
                return null;
            }
            if (kind == NamingKind.Namespace)
            {
                Console.Error.WriteLine("error: namespaces can't be renamed by this tool.");
                return null;
            }
            kinds.Add(kind);
        }

        if (kinds.Count == 0)
            kinds.UnionWith(Enum.GetValues<NamingKind>().Where(kind => kind != NamingKind.Namespace));
        return kinds;
    }
}
