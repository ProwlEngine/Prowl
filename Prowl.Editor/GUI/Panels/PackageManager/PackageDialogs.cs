// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Editor.Packages;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Rosetta;
using Prowl.Scribe;

using Color = System.Drawing.Color;
using TextAlignment = Prowl.PaperUI.TextAlignment;

namespace Prowl.Editor.GUI.Panels;

/// <summary>The Package Manager's dialogs: confirmations for anything that loses work, and the forms that add packages.</summary>
internal static class PackageDialogs
{
    /// <summary>
    /// Asks before doing something. <paramref name="notes"/> are the side effects worth knowing (other packages it
    /// takes along or breaks), or with <paramref name="listNotes"/> just a list of what it acts on. <paramref name="alternative"/>
    /// offers another way out beside the action, never in its place: it is a change of its own, which the notes say
    /// more about. Enter accepts unless the action is dangerous or <paramref name="clickOnly"/> is set.
    /// </summary>
    public static DialogModal Confirm(string title, string body, IReadOnlyList<string> notes, string confirmLabel, bool danger, Action onConfirm,
        (string Label, Action Run)? alternative = null, Action? onCancel = null, string? cancelLabel = null, bool clickOnly = false,
        bool listNotes = false, IReadOnlyList<string>? info = null)
    {
        DialogModal? dialog = null;
        DialogEnter enter = new();

        void Accept()
        {
            Modal.Remove(dialog!);
            onConfirm();
        }

        dialog = Origami.Dialog(title, paper =>
        {
            Paragraph(paper, "pkd_c_body", body, EditorTheme.Ink500);
            // Consequences first, in amber; then what is only worth knowing, such as where a backup goes, in grey.
            for (int i = 0; i < notes.Count; i++)
            {
                if (listNotes) Note(paper, $"pkd_c_note{i}", EditorIcons.Cube, EditorTheme.Ink400, notes[i]);
                else Note(paper, $"pkd_c_note{i}", EditorIcons.TriangleExclamation, EditorTheme.Amber400, notes[i]);
            }
            for (int i = 0; i < (info?.Count ?? 0); i++)
                Note(paper, $"pkd_c_info{i}", EditorIcons.CircleInfo, EditorTheme.Ink400, info![i]);

            // Enter accepts a harmless confirmation; one that destroys work, or that can come up unasked, takes a click.
            // Keys only reach the dialog on top, so a dialog opened over this one never answers it.
            if (enter.Pressed(paper, dialog) && !danger && !clickOnly) Accept();
            // A caller waiting on the answer hears about Escape too.
            if (onCancel != null && Modal.IsTop(dialog!) && paper.IsKeyPressed(PaperKey.Escape)) Decline();
        }, 460);

        void Decline()
        {
            Modal.Remove(dialog!);
            onCancel?.Invoke();
        }

        if (alternative is { } other)
            dialog.Button(other.Label, () => { Modal.Remove(dialog); other.Run(); });
        dialog.Button(confirmLabel, Accept, danger ? OrigamiVariant.Danger : OrigamiVariant.Primary);
        dialog.Button(cancelLabel ?? Loc.Get("common.cancel"), Decline);
        dialog.LeadingFirstButton = alternative != null;
        dialog.CloseOnEscape = onCancel == null;
        // Closed by its title bar's X, it is declined, so a caller waiting on the answer hears about that as well.
        dialog.OnDismissed = _ => onCancel?.Invoke();
        if (danger) dialog.Icon = EditorIcons.TriangleExclamation_I;
        return dialog;
    }

    /// <summary>
    /// Unlocks <paramref name="package"/> by running <paramref name="unlock"/>. A GitHub package asks first, from
    /// wherever it is unlocked: the switch is the whole project's, but edits to its files stay on this computer, and
    /// a local copy is what keeps and shares them.
    /// </summary>
    public static void Unlock(PackageManager manager, InstalledPackage package, Action unlock)
    {
        if (package.Source != PackageSource.Remote)
        {
            unlock();
            return;
        }
        // The alternative is a change for the whole project, so the dialog says what it means, as everywhere it is offered.
        _ = Confirm(Loc.Get("pkg.unlock_github_title", new { name = package.Title }), Loc.Get("pkg.unlock_github_body"),
            [], Loc.Get("project.unlock"), danger: false, unlock,
            alternative: (Loc.Get("pkg.make_local_copy_instead"), () => manager.MakeLocalCopy(package.Name)),
            info: [Loc.Get("pkg.local_copy_alt_note")]);
    }

    // ================================================================
    //  Shared pieces
    // ================================================================

    internal static void Paragraph(Paper paper, string id, string text, Color color)
        => paper.Box(id).Height(UnitValue.Auto).IsNotInteractable()
            .Text(text, EditorTheme.DefaultFont!).TextColor(color).FontSize(EditorTheme.FontSize)
            .Wrap(TextWrapMode.Wrap).Alignment(TextAlignment.Left);

    internal static void Hint(Paper paper, string id, string text)
        => paper.Box(id).Height(UnitValue.Auto).IsNotInteractable()
            .Text(text, EditorTheme.DefaultFont!).TextColor(EditorTheme.Ink300).FontSize(EditorTheme.FontSizeSmall)
            .Wrap(TextWrapMode.Wrap).Alignment(TextAlignment.Left);

    internal static void Note(Paper paper, string id, string icon, Color color, string text)
    {
        using (paper.Row(id).Height(UnitValue.Auto).Padding(10, 10, 7, 7).Gap(8)
            .Rounded(Origami.Current.Metrics.SmallRounding).BackgroundColor(EditorTheme.WithAlpha(color, 22)).Enter())
        {
            paper.Box($"{id}_i").Width(14).Height(17).IsNotInteractable()
                .Text(icon, EditorTheme.DefaultFont!).TextColor(color).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter);
            paper.Box($"{id}_t").Width(UnitValue.StretchOne).Height(UnitValue.Auto).IsNotInteractable()
                .Text(text, EditorTheme.DefaultFont!).TextColor(EditorTheme.Ink500).FontSize(EditorTheme.FontSizeSmall)
                .Wrap(TextWrapMode.Wrap).Alignment(TextAlignment.MiddleLeft);
        }
    }

    internal static void FieldLabel(Paper paper, string id, string text)
        => paper.Box(id).Height(18).Margin(0, 0, 4, 0).IsNotInteractable()
            .Text(text, EditorTheme.FontSemiBold ?? EditorTheme.DefaultFont!).TextColor(EditorTheme.Ink400)
            .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.BottomLeft);

    /// <summary>A key/value line in a dialog's preview card.</summary>
    internal static void PreviewLine(Paper paper, string id, string key, string value, bool mono = false)
    {
        using (paper.Row(id).Height(UnitValue.Auto).MinHeight(20).Gap(10).Enter())
        {
            paper.Box($"{id}_k").Width(84).Height(20).IsNotInteractable()
                .Text(key, EditorTheme.DefaultFont!).TextColor(EditorTheme.Ink300).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft);
            paper.Box($"{id}_v").Width(UnitValue.StretchOne).Height(UnitValue.Auto).MinHeight(20).IsNotInteractable()
                .Text(value, mono ? EditorTheme.FontMono ?? EditorTheme.DefaultFont! : EditorTheme.DefaultFont!).TextColor(EditorTheme.Ink500)
                .FontSize(EditorTheme.FontSizeSmall).Wrap(TextWrapMode.Wrap).Alignment(TextAlignment.MiddleLeft);
        }
    }

    internal static IDisposable PreviewCard(Paper paper, string id)
        => paper.Column(id).Height(UnitValue.Auto).Padding(12, 12, 8, 8).Gap(2)
            .Rounded(Origami.Current.Metrics.SmallRounding).BackgroundColor(EditorTheme.Neutral300)
            .BorderColor(EditorTheme.BorderSoft).BorderWidth(1).Enter();
}

/// <summary>
/// Enter as a dialog's shortcut for its main button. It answers a frame late, so a footer button that has the
/// keyboard focus acts on the same press first, closing the dialog before this can also fire, and it ignores the
/// press that opened the dialog (the Enter that confirmed one dialog must not also accept the next).
/// </summary>
internal sealed class DialogEnter
{
    private readonly long _opened = Environment.TickCount64;
    private bool _pending;

    public bool Pressed(Paper paper, IModal? owner)
    {
        // Under another dialog, keys belong to that one.
        if (owner != null && !Modal.IsTop(owner))
        {
            _pending = false;
            return false;
        }
        if (_pending)
        {
            _pending = false;
            return true;
        }
        // An open dropdown in the dialog takes Enter to pick its item.
        bool popupOpen = owner != null ? Modal.HasOpenPopup(owner) : Origami.IsPopupOpen;
        if (Environment.TickCount64 - _opened >= 250 && (paper.IsKeyPressed(PaperKey.Enter) || paper.IsKeyPressed(PaperKey.KeypadEnter))
            && !popupOpen)
            _pending = true;
        return false;
    }
}

/// <summary>Add a package from a pasted address (a repository, a NuGet package, a folder or a zip): the address in, a preview of exactly what will be installed out.</summary>
internal static class AddFromAddressDialog
{
    private static readonly TimeSpan s_typingPause = TimeSpan.FromMilliseconds(400);

    /// <summary>
    /// The spec for what was pasted: an explicit scheme stays as it is, a github.com address or owner/repo gets
    /// <c>github:</c> while that source is on, and any other repository address gets <c>git:</c>.
    /// </summary>
    internal static string ToSpec(string text)
    {
        string trimmed = text.Trim();
        if (trimmed.Length == 0) return trimmed;
        if (PackageSources.SchemeOf(trimmed) is { } scheme && PackageSources.Find(scheme) != null) return trimmed;
        bool github = PackageSources.IsEnabled("github") && RepositoryLocator.TryParse(trimmed, out RepositoryLocator locator) && locator.IsGitHub;
        return (github ? "github:" : "git:") + trimmed;
    }

    /// <param name="switchTo">
    /// Moves a package the project already has from that source to the version typed, through the same checks as the
    /// version picker, so edits in it are asked about rather than refused after the download.
    /// </param>
    public static void Open(PackageManager manager, Action<PackageOperation> started, Action<InstalledPackage, string?> switchTo)
    {
        string text = "";
        bool attempted = false;
        DialogModal? dialog = null;
        DialogEnter enter = new();
        DateTime edited = DateTime.MinValue;
        var closing = new CancellationTokenSource();

        // What the pasted address means, or why it does not: a source that is off or an address it can't read says so.
        static (string Spec, string Normalized, string? Version, string? Identity, string? Error) Read(string text)
        {
            string spec = ToSpec(text);
            if (spec.Length == 0) return (spec, "", null, null, null);
            try
            {
                IPackageSource source = PackageSources.For(spec);
                return (spec, source.Normalize(spec), source.VersionIn(spec), source.Identity(spec), null);
            }
            catch (Exception ex) when (ex is PackageException or ArgumentException)
            {
                return (spec, "", null, null, ex.Message);
            }
        }

        // What the project already has of that package: installed, copied into the project, or left on this computer
        // after the manifest dropped it. Each has its own next step, rather than a download that then fails.
        (InstalledPackage? Installed, InstalledPackage? Copy, InstalledPackage? Unlisted) Existing(string identity)
        {
            InstalledPackage? installed = null, copy = null, unlisted = null;
            foreach (InstalledPackage p in manager.Packages)
            {
                if (p.Spec.Length > 0 && PackageManagerPanel.IdentityOf(p.Spec) == identity)
                {
                    if (p.State == FolderState.Unlisted) unlisted ??= p;
                    else installed ??= p;
                }
                else if (p.IsLocalCopy && p.Origin != null && PackageManagerPanel.IdentityOf(p.Origin) == identity) copy ??= p;
            }
            return (installed, copy, unlisted);
        }

        // For a package already there, what the version typed does: nothing at the tag or commit it is on, an update on
        // the branch it follows, a switch to anything else.
        static bool Pinned(string? version) => version != null && (RepositoryLocator.IsCommitHash(version) || PackageVersion.TryParse(version, out _));
        static string VersionLabel(string? version) => version == null ? Loc.Get("pkg.default_branch_plain")
            : RepositoryLocator.IsCommitHash(version) && version.Length > 7 ? version[..7] : version;

        bool Valid() => Read(text) is { Identity: not null };

        // The folders of a repository that hold a package, asked once per address once typing pauses, for a source that can
        // list them. A newer address stops the lookup of the one before.
        var folderFetches = new Dictionary<string, Task<IReadOnlyList<string>>>(StringComparer.OrdinalIgnoreCase);
        CancellationTokenSource? lookup = null;
        Task<IReadOnlyList<string>>? FoldersOf(string spec, string normalized, string? version)
        {
            if (normalized.Contains("?path=", StringComparison.Ordinal)) return null;
            string key = normalized + "#" + version;
            if (folderFetches.TryGetValue(key, out Task<IReadOnlyList<string>>? known) && !known.IsCanceled) return known;
            if (closing.IsCancellationRequested || DateTime.UtcNow - edited < s_typingPause) return null;
            try
            {
                if (PackageSources.For(spec) is not IRepositoryIndex index) return null;
                lookup?.Cancel();
                lookup?.Dispose();
                foreach (string stale in folderFetches.Where(f => !f.Value.IsCompleted || f.Value.IsCanceled).Select(f => f.Key).ToList())
                    folderFetches.Remove(stale);
                lookup = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
                return folderFetches[key] = PackageManagerPanel.Observed(index.FindPackageFoldersAsync(normalized, version, lookup.Token));
            }
            catch (PackageException) { return null; }
        }

        void StopLookups()
        {
            if (closing.IsCancellationRequested) return;
            closing.Cancel();
            lookup?.Dispose();
            closing.Dispose();
        }

        void Close()
        {
            StopLookups();
            Modal.Remove(dialog!);
        }

        // The address with the folder in it: before a #ref, or at the end.
        static string WithFolder(string address, string folder)
        {
            string trimmed = address.Trim();
            if (folder.Length == 0) return trimmed;
            int hash = trimmed.IndexOf('#');
            string path = "?path=" + string.Join('/', folder.Split('/').Select(Uri.EscapeDataString));
            return hash < 0 ? trimmed + path : trimmed[..hash] + path + trimmed[hash..];
        }

        void Submit()
        {
            attempted = true;
            (string spec, _, string? version, string? identity, _) = Read(text);
            if (identity == null) return;
            (InstalledPackage? installed, InstalledPackage? copy, _) = Existing(identity);
            Close();
            if (installed != null && string.Equals(version, installed.Pin, StringComparison.Ordinal) && Pinned(version)) PackageManagerPanel.Reveal(installed.Name);
            else if (installed != null) switchTo(installed, version);
            else if (copy != null) PackageManagerPanel.Reveal(copy.Name);
            else started(manager.Add(spec));
        }

        // The footer's main button says what it will do.
        void Action(string label)
        {
            if (dialog!.Buttons.Count > 0) dialog.Buttons[0] = (label, Submit, OrigamiVariant.Primary, Valid);
        }

        dialog = Origami.Dialog(Loc.Get("pkg.add_github_title"), paper =>
        {
            (string spec, string normalized, string? version, string? identity, string? error) = Read(text);
            bool valid = identity != null;
            string trimmed = text.Trim();
            bool clickOnly = false;
            // Calling "acm" a broken address helps nobody: the error waits until the text looks like one, or Add is pressed.
            bool judge = trimmed.Length > 0 && (attempted || trimmed.Contains('/') || trimmed.Contains(':'));

            PackageDialogs.FieldLabel(paper, "pkd_gh_l", Loc.Get("pkg.github_url_label"));
            Origami.TextField(paper, "pkd_gh_url", text, v => { text = v; edited = DateTime.UtcNow; })
                .Placeholder("https://host/owner/repo.git#v1.0.0").Mono().AutoFocus().ClearButton()
                .Width(UnitValue.Stretch())
                .Error(judge && !valid ? error : null)
                .HelperText(valid || judge || trimmed.Length == 0 ? null : Loc.Get("pkg.github_url_help")) // empty, the examples say it
                .Show();

            if (valid)
            {
                string scheme = PackageSources.SchemeOf(spec) ?? "";
                (InstalledPackage? installed, InstalledPackage? copy, InstalledPackage? unlisted) = Existing(identity!);
                using (PackageDialogs.PreviewCard(paper, "pkd_gh_prev"))
                {
                    PackageDialogs.PreviewLine(paper, "pkd_gh_p_src", Loc.Get("pkg.preview_source"), SchemeText(scheme));
                    PackageDialogs.PreviewLine(paper, "pkd_gh_p_repo", Loc.Get("pkg.preview_repository"), PackageSources.AddressOf(normalized), mono: true);
                    PackageDialogs.PreviewLine(paper, "pkd_gh_p_ref", Loc.Get("pkg.preview_version"),
                        version ?? Loc.Get("pkg.preview_default_branch"), mono: version != null);
                    if (installed == null && copy == null && unlisted == null)
                        PackageDialogs.PreviewLine(paper, "pkd_gh_p_into", Loc.Get("pkg.preview_into"), "Packages/...", mono: true);
                }

                if (installed == null && copy == null && FoldersOf(spec, normalized, version) is { } folderTask)
                {
                    if (!folderTask.IsCompleted) PackageDialogs.Hint(paper, "pkd_gh_folders_wait", Loc.Get("pkg.loading_folders"));
                    else if (folderTask.IsFaulted && folderTask.Exception?.GetBaseException() is PackageRateLimitException limited)
                        PackageDialogs.Hint(paper, "pkd_gh_folders_limit", limited.Message);
                    else if (folderTask.IsFaulted)
                        PackageDialogs.Hint(paper, "pkd_gh_folders_failed", Loc.Get("pkg.folders_failed", new { reason = folderTask.Exception?.GetBaseException().Message ?? "" }));
                    else if (folderTask.IsCompletedSuccessfully && folderTask.Result.Count > 1 || folderTask.IsCompletedSuccessfully && folderTask.Result.Count == 1 && folderTask.Result[0].Length > 0)
                    {
                        // A repository with several packages: pick the folder rather than typing ?path=.
                        List<string> folders = [.. folderTask.Result];
                        PackageDialogs.FieldLabel(paper, "pkd_gh_folder_l", Loc.Get("pkg.folder_in_repo"));
                        Origami.Dropdown(paper, "pkd_gh_folder", -1, i => text = WithFolder(text, folders[i]),
                            [.. folders.Select(f => f.Length == 0 ? Loc.Get("pkg.repo_root_choice") : f)])
                            .Placeholder(Loc.Get("pkg.pick_folder")).Show();
                    }
                }

                if (installed != null)
                {
                    // Says from where to where, so a pasted address without a version is seen to move a pinned package.
                    var names = new { name = installed.Title, current = VersionLabel(installed.Pin), target = VersionLabel(version) };
                    string note;
                    if (!string.Equals(version, installed.Pin, StringComparison.Ordinal))
                    {
                        note = Loc.Get("pkg.github_switch_note", names);
                        Action(Loc.Get("pkg.install_version"));
                        // Off a pinned version onto a moving branch takes a click, not a paste and Enter.
                        clickOnly = version == null && Pinned(installed.Pin);
                    }
                    else if (Pinned(installed.Pin))
                    {
                        note = Loc.Get("pkg.github_already_at", names);
                        Action(Loc.Get("pkg.show_package"));
                    }
                    else
                    {
                        note = Loc.Get("pkg.github_update_note", names);
                        Action(Loc.Get("pkg.update_button"));
                    }
                    PackageDialogs.Note(paper, "pkd_gh_dup", EditorIcons.CircleInfo, EditorTheme.AccentText, note);
                    if (clickOnly) PackageDialogs.Hint(paper, "pkd_gh_click", Loc.Get("pkg.github_click_to_switch"));
                }
                else if (copy != null)
                {
                    PackageDialogs.Note(paper, "pkd_gh_copy", EditorIcons.CodeFork, EditorTheme.Amber400,
                        Loc.Get("pkg.github_has_copy", new { name = copy.Title }));
                    Action(Loc.Get("pkg.show_copy"));
                }
                else
                {
                    if (unlisted != null)
                        PackageDialogs.Note(paper, "pkd_gh_orphan", EditorIcons.CircleInfo, EditorTheme.AccentText,
                            Loc.Get("pkg.github_orphan", new { name = unlisted.Title }));
                    Action(Loc.Get("pkg.add"));
                }

                // How signing in works depends on what fetches it: git signs in as it does for itself, GitHub's API takes a token.
                if (scheme.Equals("git", StringComparison.OrdinalIgnoreCase))
                    PackageDialogs.Hint(paper, "pkd_gh_git", Loc.Get("pkg.git_hint"));
                else if (scheme.Equals("github", StringComparison.OrdinalIgnoreCase) && GitHubClient.TokenFromEnvironment() == null)
                    PackageDialogs.Hint(paper, "pkd_gh_tok", Loc.Get("pkg.github_token_hint"));
            }
            else
            {
                Action(Loc.Get("pkg.add"));
                if (trimmed.Length == 0) PackageDialogs.Hint(paper, "pkd_gh_ex", Loc.Get("pkg.github_examples"));
            }

            if (enter.Pressed(paper, dialog) && !clickOnly) Submit();
        }, 500);

        dialog.Button(Loc.Get("pkg.add"), Submit, OrigamiVariant.Primary, enabled: Valid);
        dialog.Button(Loc.Get("common.cancel"), Close);
        dialog.OnDismissed = _ => StopLookups();
        dialog.CloseOnEscape = true;
        dialog.Icon = EditorIcons.CodeBranch_I;
    }

    private static string SchemeText(string scheme) => scheme.ToLowerInvariant() switch
    {
        "git" => Loc.Get("pkg.source_git"),
        "github" => Loc.Get("pkg.source_github"),
        "nuget" => Loc.Get("pkg.source_nuget"),
        "folder" => Loc.Get("pkg.source_folder"),
        "zip" => Loc.Get("pkg.source_zip"),
        _ => scheme,
    };
}

/// <summary>Start a new package in the project, with the files a package needs and, if wanted, its own assemblies.</summary>
internal static class CreatePackageDialog
{
    public static void Open(PackageManager manager, Action<PackageOperation> started)
    {
        string display = "", name = "", author = "", description = "";
        bool nameEdited = false, assemblies = true;
        DialogModal? dialog = null;
        DialogEnter enter = new();

        void Suggest()
        {
            if (nameEdited) return;
            string company = author.Trim().Length > 0 ? PackageDescriptor.ToValidName(author, "local") : "local";
            name = display.Trim().Length > 0 ? $"com.{company}.{PackageDescriptor.ToValidName(display)}" : "";
        }

        string? Problem()
        {
            if (name.Length == 0) return null;
            if (!PackageDescriptor.IsValidName(name, out string error)) return error;
            if (manager.Find(name) != null || PackageManagerPanel.Exists(Path.Combine(manager.Project!.PackagesPath, name)))
                return Loc.Get("pkg.name_taken", new { name });
            return null;
        }

        bool Valid() => name.Length > 0 && Problem() == null;

        void Submit()
        {
            if (!Valid()) return;
            Modal.Remove(dialog!);
            string title = display.Trim().Length > 0 ? display.Trim() : name;
            started(manager.CreateLocal(new NewPackageOptions(name, title, description.Trim(), author.Trim(), assemblies)));
        }

        dialog = Origami.Dialog(Loc.Get("pkg.create_title"), paper =>
        {
            string? problem = Problem();

            PackageDialogs.FieldLabel(paper, "pkd_np_dl", Loc.Get("pkg.display_name"));
            Origami.TextField(paper, "pkd_np_display", display, v => { display = v; Suggest(); })
                .Placeholder(Loc.Get("pkg.display_name_placeholder")).AutoFocus().Width(UnitValue.Stretch()).Show();

            PackageDialogs.FieldLabel(paper, "pkd_np_nl", Loc.Get("pkg.package_name"));
            Origami.TextField(paper, "pkd_np_name", name, v => { name = v.Trim(); nameEdited = name.Length > 0; })
                .Placeholder("com.studio.my-tool").Mono().Width(UnitValue.Stretch())
                .Error(problem).HelperText(problem == null ? Loc.Get("pkg.package_name_help") : null).Show();

            PackageDialogs.FieldLabel(paper, "pkd_np_al", Loc.Get("pkg.author"));
            Origami.TextField(paper, "pkd_np_author", author, v => { author = v; Suggest(); })
                .Placeholder(Loc.Get("pkg.author_placeholder")).Width(UnitValue.Stretch()).Show();

            // One line, as the package list shows it; that also leaves Enter free to create the package.
            PackageDialogs.FieldLabel(paper, "pkd_np_del", Loc.Get("pkg.description"));
            Origami.TextField(paper, "pkd_np_desc", description, v => description = v)
                .Placeholder(Loc.Get("pkg.description_placeholder")).Width(UnitValue.Stretch()).Show();

            Origami.Checkbox(paper, "pkd_np_asm", assemblies, v => assemblies = v)
                .LabelRight(Loc.Get("pkg.with_assemblies"))
                .Description(Loc.Get("pkg.with_assemblies_body"))
                .Show();

            if (name.Length > 0 && problem == null)
                using (PackageDialogs.PreviewCard(paper, "pkd_np_prev"))
                {
                    PackageDialogs.PreviewLine(paper, "pkd_np_p_folder", Loc.Get("pkg.preview_into"), $"Packages/{name}/", mono: true);
                    PackageDialogs.PreviewLine(paper, "pkd_np_p_files", Loc.Get("pkg.preview_files"),
                        assemblies ? "package.json, README.md, Runtime/, Editor/" : "package.json, README.md", mono: true);
                }

            if (enter.Pressed(paper, dialog)) Submit();
        }, 500);

        dialog.Button(Loc.Get("pkg.create"), Submit, OrigamiVariant.Primary, enabled: Valid);
        dialog.Button(Loc.Get("common.cancel"), () => Modal.Remove(dialog));
        dialog.CloseOnEscape = true;
        dialog.Icon = EditorIcons.FolderPlus_I;
    }
}

/// <summary>One line of text with validation, for small questions such as which branch to switch to.</summary>
internal static class TextPromptDialog
{
    public static void Open(string title, string label, string initial, string placeholder, Func<string, string?> validate,
        string confirmLabel, Action<string> onConfirm)
    {
        string text = initial;
        DialogModal? dialog = null;
        DialogEnter enter = new();

        bool Valid() => text.Trim().Length > 0 && validate(text) == null;

        void Submit()
        {
            if (!Valid()) return;
            Modal.Remove(dialog!);
            onConfirm(text);
        }

        dialog = Origami.Dialog(title, paper =>
        {
            string? problem = text.Trim().Length > 0 ? validate(text) : null;

            PackageDialogs.FieldLabel(paper, "pkd_tp_l", label);
            Origami.TextField(paper, "pkd_tp_v", text, v => text = v)
                .Placeholder(placeholder).Mono().AutoFocus().SelectAllOnFocus().Width(UnitValue.Stretch()).Error(problem).Show();

            if (enter.Pressed(paper, dialog)) Submit();
        }, 420);

        dialog.Button(confirmLabel, Submit, OrigamiVariant.Primary, enabled: Valid);
        dialog.Button(Loc.Get("common.cancel"), () => Modal.Remove(dialog));
        dialog.CloseOnEscape = true;
    }
}
