// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Immutable;
using System.Text.RegularExpressions;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Rename;
using Microsoft.CodeAnalysis.Text;

namespace Prowl.NamingFixer;

/// <summary>A declaration that breaks a naming rule, and where to find it as the solution changes.</summary>
internal sealed class Candidate(DocumentId documentId, int position, string oldName, string newName, NamingKind kind, int nestingDepth, string location)
{
    /// <summary>Gets the document that holds the declaration's name.</summary>
    public DocumentId DocumentId { get; } = documentId;

    /// <summary>Gets or sets the start of the declaration's name in the current version of the document.</summary>
    public int Position { get; set; } = position;

    /// <summary>Gets the current name.</summary>
    public string OldName { get; } = oldName;

    /// <summary>Gets the name the naming rule asks for.</summary>
    public string NewName { get; } = newName;

    /// <summary>Gets the kind of symbol, as the naming rules see it.</summary>
    public NamingKind Kind { get; } = kind;

    /// <summary>Gets how many types the declaration is nested in, used to rename inner types first.</summary>
    public int NestingDepth { get; } = nestingDepth;

    /// <summary>Gets the original file and line, for the report.</summary>
    public string Location { get; } = location;

    /// <summary>Gets or sets whether an earlier edit changed the text around the name, so it can't be found reliably.</summary>
    public bool Lost { get; set; }

    /// <summary>Gets or sets whether this candidate has been dealt with.</summary>
    public bool Done { get; set; }

    /// <summary>Gets whether the candidate is a type declaration.</summary>
    public bool IsType => Kind is NamingKind.Class or NamingKind.Struct or NamingKind.Interface or NamingKind.Enum or NamingKind.Delegate;
}

/// <summary>Loads a solution, finds declarations that break the .editorconfig naming rules, and renames them.</summary>
internal sealed class NamingFixer(FixerOptions options, TextWriter output)
{
    private readonly FixerOptions _options = options;
    private readonly TextWriter _output = output;
    private readonly Dictionary<DocumentId, List<Candidate>> _pendingByDocument = [];
    private readonly Dictionary<string, int> _skipCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<NamingKind, int> _renameCounts = [];

    private string _solutionFolder = "";
    private EditorConfigOptions? _editorConfig;
    private SerializationGuards? _guards;
    private int _attributesAdded;

    /// <summary>Runs the fixer and returns the process exit code.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        string solutionPath = Path.GetFullPath(_options.SolutionPath);
        _solutionFolder = Path.GetDirectoryName(solutionPath)!;

        Dictionary<string, string> properties = [];
        if (_options.Framework != null)
            properties["TargetFramework"] = _options.Framework;

        using MSBuildWorkspace workspace = MSBuildWorkspace.Create(properties);
        int loadFailures = 0;
        workspace.RegisterWorkspaceFailedHandler(args =>
        {
            if (args.Diagnostic.Kind != WorkspaceDiagnosticKind.Failure)
                return;
            loadFailures++;
            _output.WriteLine($"  warning: {args.Diagnostic.Message}");
        });

        _output.WriteLine($"Loading {Path.GetFileName(solutionPath)}...");
        Solution original = await workspace.OpenSolutionAsync(solutionPath, cancellationToken: cancellationToken);
        _output.WriteLine($"Loaded {original.ProjectIds.Count} project instances{(loadFailures > 0 ? $" with {loadFailures} load warnings" : "")}.");

        List<Project> selected = SelectProjects(original);
        if (selected.Count == 0)
            return 2;

        List<Document> allDocuments = DistinctDocuments(original.Projects);
        List<Document> selectedDocuments = DistinctDocuments(selected);
        _editorConfig = EditorConfigOptions.Load(allDocuments.Select(document => document.FilePath!));

        _output.WriteLine($"Checking {selectedDocuments.Count} files in {string.Join(", ", selected.Select(p => p.Name).Distinct())}...");
        List<Candidate> candidates = await CollectCandidatesAsync(selectedDocuments, cancellationToken);
        if (candidates.Count == 0)
        {
            _output.WriteLine("Nothing to rename.");
            return 0;
        }

        _output.WriteLine($"Scanning {allDocuments.Count} files for string literals, nameof() and System.Text.Json usage...");
        _guards = await SerializationGuards.BuildAsync(allDocuments, cancellationToken);

        _output.WriteLine($"Renaming {candidates.Count} symbols{(_options.Limit is int limit ? $" (at most {limit})" : "")}...");
        Solution updated = await RenameAllAsync(original, candidates, cancellationToken);

        int renamed = _renameCounts.Values.Sum();
        if (renamed > 0 && _options.Verify)
        {
            _output.WriteLine("Compiling changed projects and their dependents to check for new errors...");
            bool clean = await VerifyAsync(original, updated, cancellationToken);
            if (!clean && _options.Apply && !_options.AllowErrors)
            {
                PrintSummary(candidates);
                _output.WriteLine("Nothing was written because the renames introduce compile errors. Fix the cause, narrow the run, or pass --allow-errors.");
                return 1;
            }
        }

        PrintSummary(candidates);
        if (renamed == 0)
            return 0;

        if (!_options.Apply)
        {
            _output.WriteLine("Dry run: no files were changed. Run again with --apply to write these changes.");
            return 0;
        }

        if (!workspace.TryApplyChanges(updated))
        {
            _output.WriteLine("error: the workspace refused to write the changes.");
            return 1;
        }
        int files = updated.GetChanges(original).GetProjectChanges().SelectMany(p => p.GetChangedDocuments(true)).Select(id => updated.GetDocument(id)?.FilePath).Distinct().Count();
        _output.WriteLine($"Wrote changes to {files} files.");
        return 0;
    }

    /// <summary>Picks the projects named on the command line, or all of them, reporting names that match nothing.</summary>
    private List<Project> SelectProjects(Solution solution)
    {
        if (_options.Projects.Count == 0)
            return [.. solution.Projects.Where(p => p.Language == LanguageNames.CSharp)];

        List<Project> selected = [];
        foreach (string name in _options.Projects)
        {
            List<Project> matches = [.. solution.Projects.Where(project => MatchesProject(project, name))];
            if (matches.Count == 0)
                _output.WriteLine($"error: no project in the solution matches '{name}'.");
            selected.AddRange(matches);
        }
        return _options.Projects.All(name => selected.Any(project => MatchesProject(project, name))) ? [.. selected.Distinct()] : [];
    }

    /// <summary>Matches a project by name (ignoring the "(net9.0)" suffix of multi-targeted projects), file name or path.</summary>
    private static bool MatchesProject(Project project, string name)
    {
        string projectName = project.Name;
        int paren = projectName.IndexOf('(');
        if (paren > 0)
            projectName = projectName[..paren];

        return projectName.Equals(name, StringComparison.OrdinalIgnoreCase)
            || (project.FilePath != null
                && (Path.GetFileNameWithoutExtension(project.FilePath).Equals(name, StringComparison.OrdinalIgnoreCase)
                    || Path.GetFullPath(project.FilePath).Equals(Path.GetFullPath(name), StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Lists each source file once, even when several target frameworks of a project include it.</summary>
    private static List<Document> DistinctDocuments(IEnumerable<Project> projects)
    {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        List<Document> documents = [];
        foreach (Project project in projects)
        {
            foreach (Document document in project.Documents)
            {
                if (document.FilePath != null && seen.Add(document.FilePath))
                    documents.Add(document);
            }
        }
        return documents;
    }

    /// <summary>Finds every in-scope declaration in the documents that breaks its naming rule.</summary>
    private async Task<List<Candidate>> CollectCandidatesAsync(List<Document> documents, CancellationToken cancellationToken)
    {
        List<Candidate> candidates = [];
        HashSet<string> seenSymbols = new(StringComparer.OrdinalIgnoreCase);
        int outOfScope = 0, suppressed = 0;

        foreach (Document document in documents)
        {
            SyntaxNode? root = await document.GetSyntaxRootAsync(cancellationToken);
            FileOptions fileOptions = _editorConfig!.For(document.FilePath!);
            if (root == null || fileOptions.NamingDisabled || fileOptions.Generated || IsGeneratedFile(document.FilePath!, root))
                continue;

            SemanticModel model = (await document.GetSemanticModelAsync(cancellationToken))!;
            foreach (SyntaxNode node in root.DescendantNodes())
            {
                if (!IsDeclaration(node) || model.GetDeclaredSymbol(node, cancellationToken) is not { } symbol)
                    continue;

                Location? location = symbol.Locations.FirstOrDefault(l => l.IsInSource);
                if (location?.SourceTree == null || !seenSymbols.Add(location.SourceTree.FilePath + ":" + location.SourceSpan.Start))
                    continue;

                // Partial declarations are handled from their first part, which may be in another file.
                Document? home = document.Project.GetDocument(location.SourceTree);
                if (home == null || IsGeneratedFile(location.SourceTree.FilePath, await location.SourceTree.GetRootAsync(cancellationToken)))
                    continue;

                if (SymbolClassifier.Classify(symbol) is not SymbolFacts facts)
                    continue;
                NamingRule? rule = _editorConfig.For(location.SourceTree.FilePath).Rules.FindRule(facts);
                if (rule == null || !rule.Enabled || rule.Style.IsCompliant(symbol.Name))
                    continue;

                if (SymbolClassifier.IsNamingSuppressed(symbol, location.SourceTree, location.SourceSpan.Start))
                {
                    suppressed++;
                    continue;
                }

                bool isPublic = SymbolClassifier.IsPublicApi(symbol);
                bool inScope = _options.Kinds.Contains(facts.Kind) && _options.Visibility switch
                {
                    VisibilityScope.NonPublic => !isPublic,
                    VisibilityScope.Public => isPublic,
                    _ => true,
                };
                if (!inScope)
                {
                    outOfScope++;
                    continue;
                }

                string where = Where(location);
                string? newName = rule.Style.MakeCompliant(symbol.Name);
                if (newName == null || !SyntaxFacts.IsValidIdentifier(newName) || SyntaxFacts.GetKeywordKind(newName) != SyntaxKind.None)
                {
                    string reason = newName == null ? $"can't build a name that follows rule '{rule.Name}'"
                        : SyntaxFacts.IsValidIdentifier(newName) ? $"'{newName}' is a C# keyword"
                        : $"'{newName}' isn't a valid identifier";
                    Report("skip", facts.Kind, where, symbol.Name, newName ?? "?", reason);
                    continue;
                }

                int depth = 0;
                for (INamedTypeSymbol? outer = symbol.ContainingType; outer != null; outer = outer.ContainingType)
                    depth++;
                candidates.Add(new Candidate(home.Id, location.SourceSpan.Start, symbol.Name, newName, facts.Kind, depth, where));
            }
        }

        _output.WriteLine($"Found {candidates.Count} names to fix ({outOfScope} more are outside the chosen kinds or visibility, {suppressed} are suppressed).");

        // Types go last, innermost first, so member and local lookups never depend on a type's new name.
        List<Candidate> ordered = [.. candidates.Where(c => !c.IsType), .. candidates.Where(c => c.IsType).OrderByDescending(c => c.NestingDepth)];
        foreach (Candidate candidate in ordered)
        {
            if (!_pendingByDocument.TryGetValue(candidate.DocumentId, out List<Candidate>? list))
                _pendingByDocument[candidate.DocumentId] = list = [];
            list.Add(candidate);
        }
        return ordered;
    }

    /// <summary>Renames the candidates one at a time, keeping their positions in step with each change.</summary>
    private async Task<Solution> RenameAllAsync(Solution solution, List<Candidate> candidates, CancellationToken cancellationToken)
    {
        int renamed = 0, attempted = 0;
        foreach (Candidate candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_options.Limit is int limit && renamed >= limit)
                break;

            attempted++;
            if (attempted % 100 == 0)
                _output.WriteLine($"  ... {attempted} of {candidates.Count} checked, {renamed} renamed");

            candidate.Done = true;
            if (candidate.Lost)
            {
                Report("skip", candidate, "an earlier edit changed the code around this declaration; run the tool again");
                continue;
            }

            Solution? next;
            try
            {
                next = await TryRenameAsync(solution, candidate, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Report("skip", candidate, $"rename failed: {exception.Message}");
                continue;
            }

            if (next == null)
                continue;
            await TrackPositionsAsync(solution, next, cancellationToken);
            solution = next;
            renamed++;
        }

        int notAttempted = candidates.Count(c => !c.Done);
        if (notAttempted > 0)
            _output.WriteLine($"  Stopped at the limit; {notAttempted} more names were not attempted.");
        return solution;
    }

    /// <summary>Checks one candidate and renames it, returning the new solution, or null when it was skipped.</summary>
    private async Task<Solution?> TryRenameAsync(Solution solution, Candidate candidate, CancellationToken cancellationToken)
    {
        Document document = solution.GetDocument(candidate.DocumentId)!;
        SyntaxNode root = (await document.GetSyntaxRootAsync(cancellationToken))!;
        SemanticModel model = (await document.GetSemanticModelAsync(cancellationToken))!;

        SyntaxToken token = root.FindToken(candidate.Position);
        if (token.SpanStart != candidate.Position || token.ValueText != candidate.OldName)
        {
            Report("skip", candidate, "the declaration changed during an earlier rename");
            return null;
        }

        ISymbol? symbol = DeclaredSymbolAt(model, token, cancellationToken);
        if (symbol == null)
        {
            Report("skip", candidate, "couldn't resolve the declared symbol");
            return null;
        }

        (string? reason, IReadOnlyList<string> formerNames) = await CheckSafetyAsync(solution, document, symbol, candidate, cancellationToken);
        reason ??= await FindConflictAsync(solution, document, model, symbol, token, candidate.NewName, cancellationToken);
        if (reason != null)
        {
            Report("skip", candidate, reason);
            return null;
        }

        Solution renamed = await Renamer.RenameSymbolAsync(solution, symbol, new SymbolRenameOptions(), candidate.NewName, cancellationToken);
        if (formerNames.Count > 0)
            renamed = await AddFormerNamesAsync(solution, renamed, candidate, formerNames, cancellationToken);

        string note = formerNames.Count > 0 ? $"  [+FormerlySerializedAs({string.Join(", ", formerNames.Select(n => $"\"{n}\""))})]" : "";
        Report("rename", candidate, null, note);
        _renameCounts[candidate.Kind] = _renameCounts.GetValueOrDefault(candidate.Kind) + 1;
        return renamed;
    }

    /// <summary>
    /// Checks whether renaming would break something the compiler can't see: P/Invoke entry points, generated
    /// code, reflection by name, System.Text.Json keys and Echo saved data. Returns a reason to skip, or the
    /// old names to record with [FormerlySerializedAs].
    /// </summary>
    private async Task<(string? Reason, IReadOnlyList<string> FormerNames)> CheckSafetyAsync(Solution solution, Document document, ISymbol symbol, Candidate candidate, CancellationToken cancellationToken)
    {
        string oldName = candidate.OldName;
        bool caseOnly = string.Equals(oldName, candidate.NewName, StringComparison.OrdinalIgnoreCase);

        if (symbol is IMethodSymbol method && IsNativeImport(method))
            return ("P/Invoke declarations keep the native function's name", []);

        if (symbol.Locations.Any(l => !l.IsInSource || IsGeneratedPath(l.SourceTree!.FilePath)))
            return ("part of the declaration is in generated code", []);

        if (!_options.IgnoreStringMatches
            && candidate.Kind is not (NamingKind.Local or NamingKind.Parameter or NamingKind.TypeParameter or NamingKind.LocalFunction)
            && await _guards!.FindReflectionUseAsync(oldName, cancellationToken) is { } literal)
            return ($"\"{oldName}\" is passed as a string at {Where(literal)}, so it may be looked up by reflection (--ignore-string-matches to rename anyway)", []);

        if (_guards!.IsJsonKeyed(symbol))
            return ($"System.Text.Json reads and writes '{symbol.ContainingType.Name}' by member name; add [JsonPropertyName(\"{oldName}\")] first", []);

        Compilation compilation = (await document.Project.GetCompilationAsync(cancellationToken))!;
        bool echoAvailable = compilation.GetTypeByMetadataName(EchoSerialization.FormerlySerializedAsType) != null;

        if (symbol is IFieldSymbol or IPropertySymbol)
        {
            if (_guards.IsUsedInNameof(oldName) && await IsNameofKeyInCustomSerializerAsync(solution, symbol, cancellationToken))
                return ("used in nameof() inside an Echo ISerializable type, where it is probably a saved key", []);

            if (!caseOnly && EchoSerialization.IsSavedByName(symbol))
            {
                if (symbol is IPropertySymbol)
                    return ("Echo saves this [DataMember] property by name, and [FormerlySerializedAs] can't be put on properties", []);
                if (symbol.DeclaringSyntaxReferences.Length != 1
                    || symbol.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is not VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Variables.Count: 1, Parent: FieldDeclarationSyntax } })
                    return ("Echo saves this field by name and it shares a declaration with other fields; split the declaration first", []);
                if (!echoAvailable)
                    return ($"Echo saves this field by name, but {document.Project.Name} doesn't reference Prowl.Echo for [FormerlySerializedAs]", []);
                return (null, [oldName]);
            }
        }

        if (symbol is INamedTypeSymbol type && (type.TypeKind == TypeKind.Enum || EchoSerialization.CanBeSaved(type)))
        {
            // Echo writes type names into saved data and mostly matches them case-sensitively.
            if (type.TypeKind == TypeKind.Enum)
                return ("Echo saves enum type names in data, and [FormerlySerializedAs] can't be put on enums", []);
            if (type.IsGenericType)
                return ("Echo saves generic type names in data and can't map an old generic type name", []);
            if (!echoAvailable)
                return ($"Echo may save this type's name, but {document.Project.Name} doesn't reference Prowl.Echo for [FormerlySerializedAs]", []);
            if (type.DeclaringSyntaxReferences.Length != 1)
                return ("Echo may save this type's name, and it is a partial type; add [FormerlySerializedAs] and rename it by hand", []);
            return (null, EchoSerialization.FormerTypeNames(type));
        }

        return (null, []);
    }

    /// <summary>
    /// Checks for an extern, [DllImport] or [LibraryImport] method. Without an EntryPoint they bind to the native
    /// function by their own name, and with one they still conventionally mirror the C name.
    /// </summary>
    private static bool IsNativeImport(IMethodSymbol method)
        => method.IsExtern || method.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString()
            is "System.Runtime.InteropServices.DllImportAttribute" or "System.Runtime.InteropServices.LibraryImportAttribute");

    /// <summary>Checks whether a field or property is named with nameof() inside a type that writes its own Echo data.</summary>
    private static async Task<bool> IsNameofKeyInCustomSerializerAsync(Solution solution, ISymbol symbol, CancellationToken cancellationToken)
    {
        foreach (ReferencedSymbol referenced in await SymbolFinder.FindReferencesAsync(symbol, solution, cancellationToken))
        {
            foreach (ReferenceLocation reference in referenced.Locations)
            {
                SyntaxNode root = (await reference.Location.SourceTree!.GetRootAsync(cancellationToken))!;
                SyntaxNode node = root.FindNode(reference.Location.SourceSpan);
                bool inNameof = node.Ancestors().OfType<InvocationExpressionSyntax>()
                    .Any(invocation => invocation.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" });
                if (!inNameof || node.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault() is not { } typeSyntax)
                    continue;

                SemanticModel model = (await reference.Document.GetSemanticModelAsync(cancellationToken))!;
                if (model.GetDeclaredSymbol(typeSyntax, cancellationToken) is { } type && EchoSerialization.ImplementsCustomSerialization(type))
                    return true;
            }
        }
        return false;
    }

    /// <summary>Looks for an existing symbol the new name would clash with, returning a reason to skip or null.</summary>
    private static async Task<string?> FindConflictAsync(Solution solution, Document document, SemanticModel model, ISymbol symbol, SyntaxToken token, string newName, CancellationToken cancellationToken)
    {
        int position = token.SpanStart;
        switch (symbol)
        {
            case ILocalSymbol or IParameterSymbol or ITypeParameterSymbol or IMethodSymbol { MethodKind: MethodKind.LocalFunction }:
            {
                if (model.LookupSymbols(position, name: newName).Any(other => !SymbolEqualityComparer.Default.Equals(other, symbol)))
                    return $"'{newName}' is already in scope here";
                if (symbol is ITypeParameterSymbol { ContainingSymbol: INamedTypeSymbol owner })
                    return owner.GetMembers(newName).Any() ? $"'{owner.Name}' already has a member named '{newName}'" : null;

                SyntaxNode? body = EnclosingBody(token);
                if (body != null && DeclaresName(body, newName))
                    return $"another declaration in the same member is already named '{newName}'";

                IEnumerable<ReferencedSymbol> references = await SymbolFinder.FindReferencesAsync(symbol, solution, ImmutableHashSet.Create(document), cancellationToken);
                foreach (ReferenceLocation reference in references.SelectMany(r => r.Locations))
                {
                    if (model.LookupSymbols(reference.Location.SourceSpan.Start, name: newName).Any(other => !SymbolEqualityComparer.Default.Equals(other, symbol)))
                        return $"'{newName}' would be hidden by another symbol at {reference.Location.GetLineSpan().StartLinePosition.Line + 1}";
                }
                return null;
            }

            case INamedTypeSymbol type:
            {
                INamespaceOrTypeSymbol container = (INamespaceOrTypeSymbol?)type.ContainingType ?? type.ContainingNamespace;
                if (container.GetMembers(newName).Any(other => other is not INamedTypeSymbol named || named.Arity == type.Arity))
                    return $"'{container.ToDisplayString()}' already contains '{newName}'";
                if (type.ContainingType?.Name == newName)
                    return "a nested type can't have the same name as the type that contains it";
                return null;
            }

            default:
            {
                INamedTypeSymbol owner = symbol.ContainingType;
                if (owner.Name == newName)
                    return "a member can't have the same name as its type";
                if (owner.GetMembers(newName).Any(other => !SymbolEqualityComparer.Default.Equals(other, symbol)) || owner.TypeParameters.Any(tp => tp.Name == newName))
                    return $"'{owner.Name}' already has a member named '{newName}'";
                if (model.LookupSymbols(position, container: owner, name: newName).Any(other => !SymbolEqualityComparer.Default.Equals(other, symbol)))
                    return $"'{owner.Name}' inherits a member named '{newName}'";

                if (symbol.DeclaredAccessibility != Accessibility.Private && !owner.IsSealed && owner.TypeKind is TypeKind.Class or TypeKind.Interface)
                {
                    IEnumerable<INamedTypeSymbol> derived = owner.TypeKind == TypeKind.Interface
                        ? await SymbolFinder.FindImplementationsAsync(owner, solution, transitive: true, cancellationToken: cancellationToken)
                        : await SymbolFinder.FindDerivedClassesAsync(owner, solution, transitive: true, cancellationToken: cancellationToken);
                    if (derived.FirstOrDefault(d => d.GetMembers(newName).Any()) is { } clash)
                        return $"derived type '{clash.Name}' already has a member named '{newName}'";
                }
                return null;
            }
        }
    }

    /// <summary>Finds the member (or top-level statements) whose body holds a local or parameter.</summary>
    private static SyntaxNode? EnclosingBody(SyntaxToken token)
    {
        foreach (SyntaxNode ancestor in token.Parent!.AncestorsAndSelf())
        {
            if (ancestor is GlobalStatementSyntax)
                return ancestor.SyntaxTree.GetRoot();
            if (ancestor is MemberDeclarationSyntax and not BaseTypeDeclarationSyntax and not BaseNamespaceDeclarationSyntax)
                return ancestor;
        }
        return null;
    }

    /// <summary>Checks whether any local, parameter or local function under a node is declared with the name.</summary>
    private static bool DeclaresName(SyntaxNode body, string name)
    {
        foreach (SyntaxToken token in body.DescendantTokens())
        {
            if (token.IsKind(SyntaxKind.IdentifierToken) && token.ValueText == name
                && token.Parent is VariableDeclaratorSyntax or ParameterSyntax or SingleVariableDesignationSyntax or ForEachStatementSyntax
                    or CatchDeclarationSyntax or LocalFunctionStatementSyntax or TypeParameterSyntax)
                return true;
        }
        return false;
    }

    /// <summary>Adds [FormerlySerializedAs] (and a using for Prowl.Echo when needed) to the renamed declaration.</summary>
    private async Task<Solution> AddFormerNamesAsync(Solution before, Solution renamed, Candidate candidate, IReadOnlyList<string> formerNames, CancellationToken cancellationToken)
    {
        Document oldDocument = before.GetDocument(candidate.DocumentId)!;
        Document document = renamed.GetDocument(candidate.DocumentId)!;
        List<TextChange> renameChanges = [.. await document.GetTextChangesAsync(oldDocument, cancellationToken)];
        SourceEdits.TryMapPosition(renameChanges, candidate.Position, out int position);

        SourceText text = await document.GetTextAsync(cancellationToken);
        SyntaxNode root = (await document.GetSyntaxRootAsync(cancellationToken))!;
        SyntaxToken token = root.FindToken(position);
        if (token.ValueText != candidate.NewName || token.Parent!.AncestorsAndSelf().OfType<MemberDeclarationSyntax>().FirstOrDefault() is not { } declaration)
            throw new InvalidOperationException("couldn't find the renamed declaration to add [FormerlySerializedAs]");

        string attribute = string.Join(", ", formerNames.Select(name => $"FormerlySerializedAs(\"{name}\")"));
        List<TextChange> edits = [SourceEdits.AddAttribute(text, declaration, attribute)];

        SemanticModel model = (await document.GetSemanticModelAsync(cancellationToken))!;
        bool attributeInScope = model.LookupNamespacesAndTypes(position, name: "FormerlySerializedAsAttribute")
            .Any(found => found.ToDisplayString() == EchoSerialization.FormerlySerializedAsType);
        if (!attributeInScope && root is CompilationUnitSyntax compilationUnit && SourceEdits.AddUsing(text, compilationUnit, EchoSerialization.Namespace) is { } usingEdit)
            edits.Add(usingEdit);

        SourceText newText = text.WithChanges(edits.OrderBy(edit => edit.Span.Start));
        _attributesAdded++;
        return WithText(renamed, candidate.DocumentId, newText);
    }

    /// <summary>Replaces a document's text, and the text of its linked copies in other target frameworks.</summary>
    private static Solution WithText(Solution solution, DocumentId documentId, SourceText text)
    {
        solution = solution.WithDocumentText(documentId, text);
        foreach (DocumentId linked in solution.GetDocument(documentId)!.GetLinkedDocumentIds())
            solution = solution.WithDocumentText(linked, text);
        return solution;
    }

    /// <summary>Moves the remaining candidates' positions past the edits between two solutions.</summary>
    private async Task TrackPositionsAsync(Solution before, Solution after, CancellationToken cancellationToken)
    {
        foreach (ProjectChanges projectChanges in after.GetChanges(before).GetProjectChanges())
        {
            foreach (DocumentId documentId in projectChanges.GetChangedDocuments(onlyGetDocumentsWithTextChanges: true))
            {
                if (!_pendingByDocument.TryGetValue(documentId, out List<Candidate>? candidates) || candidates.All(c => c.Done))
                    continue;

                Document newDocument = after.GetDocument(documentId)!;
                List<TextChange> changes = [.. await newDocument.GetTextChangesAsync(before.GetDocument(documentId)!, cancellationToken)];
                foreach (Candidate candidate in candidates)
                {
                    if (candidate.Done)
                        continue;
                    if (!SourceEdits.TryMapPosition(changes, candidate.Position, out int mapped))
                        candidate.Lost = true;
                    candidate.Position = mapped;
                }
            }
        }
    }

    /// <summary>Finds the symbol declared by the name token, walking up from the token to its declaration.</summary>
    private static ISymbol? DeclaredSymbolAt(SemanticModel model, SyntaxToken token, CancellationToken cancellationToken)
    {
        for (SyntaxNode? node = token.Parent; node != null; node = node.Parent)
        {
            ISymbol? symbol = model.GetDeclaredSymbol(node, cancellationToken);
            if (symbol != null)
                return symbol.Locations.Any(l => l.SourceTree == token.SyntaxTree && l.SourceSpan == token.Span) ? symbol : null;
            if (node is StatementSyntax or MemberDeclarationSyntax)
                break;
        }
        return null;
    }

    /// <summary>Compiles the changed projects and the projects that depend on them, and reports errors the renames added.</summary>
    private async Task<bool> VerifyAsync(Solution original, Solution updated, CancellationToken cancellationToken)
    {
        ProjectDependencyGraph graph = updated.GetProjectDependencyGraph();
        HashSet<ProjectId> projects = [];
        foreach (ProjectChanges changes in updated.GetChanges(original).GetProjectChanges())
        {
            projects.Add(changes.ProjectId);
            projects.UnionWith(graph.GetProjectsThatTransitivelyDependOnThisProject(changes.ProjectId));
        }

        List<Diagnostic> added = [];
        foreach (ProjectId projectId in projects)
        {
            Dictionary<(string, string), int> before = CountByIdAndFile(await ErrorsAsync(original.GetProject(projectId), cancellationToken));
            List<Diagnostic> after = await ErrorsAsync(updated.GetProject(projectId), cancellationToken);
            foreach (IGrouping<(string, string), Diagnostic> group in after.GroupBy(Key))
            {
                int extra = group.Count() - before.GetValueOrDefault(group.Key);
                if (extra > 0)
                    added.AddRange(group.Take(extra));
            }
        }

        if (added.Count == 0)
        {
            _output.WriteLine($"  No new compile errors in {projects.Count} project instances.");
            return true;
        }

        _output.WriteLine($"  The renames add {added.Count} compile errors:");
        foreach (Diagnostic diagnostic in added.DistinctBy(d => (d.Id, d.Location.SourceSpan, d.Location.SourceTree?.FilePath)).Take(30))
            _output.WriteLine($"    {Where(diagnostic.Location)}: {diagnostic.Id} {diagnostic.GetMessage()}");
        return false;

        static (string, string) Key(Diagnostic diagnostic) => (diagnostic.Id, diagnostic.Location.SourceTree?.FilePath ?? "");

        static Dictionary<(string, string), int> CountByIdAndFile(List<Diagnostic> diagnostics)
            => diagnostics.GroupBy(Key).ToDictionary(group => group.Key, group => group.Count());
    }

    private static async Task<List<Diagnostic>> ErrorsAsync(Project? project, CancellationToken cancellationToken)
    {
        if (project == null || await project.GetCompilationAsync(cancellationToken) is not { } compilation)
            return [];
        return [.. compilation.GetDiagnostics(cancellationToken).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)];
    }

    private static bool IsDeclaration(SyntaxNode node)
        => node is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax or MethodDeclarationSyntax or LocalFunctionStatementSyntax
            or PropertyDeclarationSyntax or EventDeclarationSyntax or VariableDeclaratorSyntax or ParameterSyntax or TypeParameterSyntax
            or SingleVariableDesignationSyntax or ForEachStatementSyntax or CatchDeclarationSyntax;

    /// <summary>Recognises generated files by location, name or an auto-generated header comment.</summary>
    private static bool IsGeneratedFile(string path, SyntaxNode root)
    {
        if (IsGeneratedPath(path))
            return true;
        SyntaxTriviaList header = root.GetLeadingTrivia();
        return header.Any(trivia => trivia.ToString().Contains("<auto-generated", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsGeneratedPath(string path)
    {
        string normalized = path.Replace('\\', '/');
        return normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(".designer.cs", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase);
    }

    private string Where(Location location)
    {
        FileLinePositionSpan span = location.GetLineSpan();
        string path = span.Path.Length > 0 ? Path.GetRelativePath(_solutionFolder, span.Path).Replace('\\', '/') : "?";
        return $"{path}:{span.StartLinePosition.Line + 1}";
    }

    private void Report(string action, Candidate candidate, string? reason, string note = "")
        => Report(action, candidate.Kind, candidate.Location, candidate.OldName, candidate.NewName, reason, note);

    /// <summary>Writes one line of the report, and counts skips by reason.</summary>
    private void Report(string action, NamingKind kind, string where, string oldName, string newName, string? reason, string note = "")
    {
        string line = $"  {action,-6} {NamingNames.ToConfigName(kind),-14} {where}  {oldName} -> {newName}{note}";
        if (reason != null)
        {
            line += $": {reason}";

            // Group skips by the wording of the reason, with names, locations and details taken out.
            string category = Regex.Replace(reason, "'[^']*'|\"[^\"]*\"|\\S+:\\d+|\\[[^\\]]*\\]", "<x>");
            category = category.Split([';', ',', '('], 2)[0].Trim();
            _skipCounts[category] = _skipCounts.GetValueOrDefault(category) + 1;
        }
        _output.WriteLine(line);
    }

    private void PrintSummary(List<Candidate> candidates)
    {
        int renamed = _renameCounts.Values.Sum();
        _output.WriteLine();
        _output.WriteLine($"Renamed {renamed} of {candidates.Count} names{(renamed > 0 ? ": " + string.Join(", ", _renameCounts.OrderBy(p => p.Key).Select(p => $"{p.Value} {NamingNames.ToConfigName(p.Key)}")) : "")}.");
        if (_attributesAdded > 0)
            _output.WriteLine($"Added [FormerlySerializedAs] to {_attributesAdded} declarations.");
        if (_skipCounts.Count > 0)
        {
            _output.WriteLine($"Skipped {_skipCounts.Values.Sum()}:");
            foreach ((string category, int count) in _skipCounts.OrderByDescending(p => p.Value))
                _output.WriteLine($"  {count,5}  {category}");
        }
    }
}
