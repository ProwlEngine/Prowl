// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.NamingFixer;

/// <summary>Which symbols to rename by whether code outside their assembly can see them.</summary>
internal enum VisibilityScope
{
    /// <summary>Private, internal and protected symbols that aren't part of a public API, plus locals and parameters of such members.</summary>
    NonPublic,

    /// <summary>Symbols visible outside their assembly: public members of public types, and protected members of public types that can be inherited.</summary>
    Public,

    /// <summary>Both.</summary>
    All,
}

/// <summary>The settings for one run of the fixer, taken from the command line.</summary>
/// <param name="SolutionPath">The solution to load. Renames are applied across all of it.</param>
/// <param name="Projects">The projects whose declarations are checked. Empty means every project.</param>
/// <param name="Visibility">Which symbols to rename by visibility.</param>
/// <param name="Kinds">Which kinds of symbols to rename.</param>
/// <param name="Apply">True to write the changes to disk; otherwise the run only reports them.</param>
/// <param name="Limit">The most symbols to rename in this run, or null for no limit.</param>
/// <param name="Framework">A target framework to load multi-targeted projects with, or null to load them all.</param>
/// <param name="Verify">True to compile the changed projects and their dependents before writing anything.</param>
/// <param name="AllowErrors">True to write the changes even when verification finds new compile errors.</param>
/// <param name="IgnoreStringMatches">True to rename members and types even when their name appears in a string literal.</param>
internal sealed record FixerOptions(
    string SolutionPath,
    IReadOnlyList<string> Projects,
    VisibilityScope Visibility,
    IReadOnlySet<NamingKind> Kinds,
    bool Apply,
    int? Limit,
    string? Framework,
    bool Verify,
    bool AllowErrors,
    bool IgnoreStringMatches);
