// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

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
        if (package.Source != PackageSource.GitHub)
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
        if (Environment.TickCount64 - _opened >= 250 && (paper.IsKeyPressed(PaperKey.Enter) || paper.IsKeyPressed(PaperKey.KeypadEnter)))
            _pending = true;
        return false;
    }
}

/// <summary>Add a package from a git repository (GitHub or any other): a URL in, a preview of exactly what will be installed out.</summary>
internal static class AddFromGitHubDialog
{
    /// <param name="switchTo">
    /// Moves a package the project already has from that repository to the ref typed, through the same checks as the
    /// version picker, so edits in it are asked about rather than refused after the download.
    /// </param>
    public static void Open(PackageManager manager, Action<PackageOperation> started, Action<InstalledPackage, string?> switchTo)
    {
        string text = "";
        bool attempted = false;
        DialogModal? dialog = null;
        DialogEnter enter = new();

        // What the project already has of that repository: installed, copied into the project, or left on this
        // computer after the manifest dropped it. Each has its own next step, rather than a download that then fails.
        (InstalledPackage? Installed, InstalledPackage? Copy, InstalledPackage? Orphan) Existing(GitHubLocator locator)
        {
            InstalledPackage? installed = null, copy = null, orphan = null;
            foreach (InstalledPackage p in manager.Packages)
            {
                if (p.Source == PackageSource.GitHub && p.GitHub is { } g && g.SamePackageAs(locator)) installed ??= p;
                else if (p.IsLocalCopy && GitHubLocator.TryParse(p.Origin, out GitHubLocator from) && from.SamePackageAs(locator)) copy ??= p;
                else if (p.Orphaned && GitHubLocator.TryParse(p.Spec, out GitHubLocator was) && was.SamePackageAs(locator)) orphan ??= p;
            }
            return (installed, copy, orphan);
        }

        // For a package already there, what the ref typed does: nothing at the tag or commit it is on, an update on the
        // branch it follows, a switch to anything else.
        static bool Pinned(string? reference) => reference != null && (GitHubLocator.IsCommitHash(reference) || PackageVersion.TryParse(reference, out _));
        static bool SameRef(InstalledPackage installed, GitHubLocator locator) => string.Equals(locator.Ref, installed.GitHub!.Value.Ref, StringComparison.Ordinal);
        static string RefLabel(string? reference) => reference == null ? Loc.Get("pkg.default_branch_plain")
            : GitHubLocator.IsCommitHash(reference) && reference.Length > 7 ? reference[..7] : reference;

        // Already there at the tag or commit typed: the main button shows it, rather than standing disabled.
        static bool AlreadyAt(InstalledPackage installed, GitHubLocator locator) => SameRef(installed, locator) && Pinned(locator.Ref);

        bool Valid() => GitHubLocator.TryParse(text, out _, out _);

        void Submit()
        {
            attempted = true;
            if (!Valid()) return;
            GitHubLocator.TryParse(text, out GitHubLocator locator, out _);
            (InstalledPackage? installed, InstalledPackage? copy, InstalledPackage? orphan) = Existing(locator);
            Modal.Remove(dialog!);
            if (installed != null && AlreadyAt(installed, locator)) PackageManagerPanel.Reveal(installed.Name);
            else if (installed != null) switchTo(installed, locator.Ref);
            else if (copy != null) PackageManagerPanel.Reveal(copy.Name);
            else if (orphan != null) started(manager.AddBack(orphan.Name));
            else started(manager.AddFromGitHub(text.Trim()));
        }

        // The footer's main button says what it will do.
        void Action(string label)
        {
            if (dialog!.Buttons.Count > 0) dialog.Buttons[0] = (label, Submit, OrigamiVariant.Primary, Valid);
        }

        dialog = Origami.Dialog(Loc.Get("pkg.add_github_title"), paper =>
        {
            bool valid = GitHubLocator.TryParse(text, out GitHubLocator locator, out string error);
            string trimmed = text.Trim();
            bool clickOnly = false;
            // Calling "acm" a broken address helps nobody: the error waits until the text looks like one, or Add is pressed.
            bool judge = trimmed.Length > 0 && (attempted || trimmed.Contains('/') || trimmed.Contains(':'));

            PackageDialogs.FieldLabel(paper, "pkd_gh_l", Loc.Get("pkg.github_url_label"));
            Origami.TextField(paper, "pkd_gh_url", text, v => text = v)
                .Placeholder("https://host/owner/repo.git#v1.0.0").Mono().AutoFocus().ClearButton()
                .Width(UnitValue.Stretch())
                .Error(judge && !valid ? error : null)
                .HelperText(valid || judge || trimmed.Length == 0 ? null : Loc.Get("pkg.github_url_help")) // empty, the examples say it
                .Show();

            if (valid)
            {
                using (PackageDialogs.PreviewCard(paper, "pkd_gh_prev"))
                {
                    PackageDialogs.PreviewLine(paper, "pkd_gh_p_repo", Loc.Get("pkg.preview_repository"), locator.Slug, mono: true);
                    PackageDialogs.PreviewLine(paper, "pkd_gh_p_ref", Loc.Get("pkg.preview_version"),
                        locator.Ref ?? Loc.Get("pkg.preview_default_branch"), mono: locator.Ref != null);
                    PackageDialogs.PreviewLine(paper, "pkd_gh_p_path", Loc.Get("pkg.preview_folder"),
                        locator.SubPath ?? Loc.Get("pkg.preview_repo_root"), mono: locator.SubPath != null);
                    if (Existing(locator) is (null, null, null))
                        PackageDialogs.PreviewLine(paper, "pkd_gh_p_into", Loc.Get("pkg.preview_into"), $"{PackageManager.InstallFolderName}/…", mono: true);
                }

                (InstalledPackage? installed, InstalledPackage? copy, InstalledPackage? orphan) = Existing(locator);
                if (installed != null)
                {
                    // Says from where to where, so a pasted address without a ref is seen to move a pinned package.
                    string? current = installed.GitHub!.Value.Ref;
                    var names = new { name = installed.Title, current = RefLabel(current), target = RefLabel(locator.Ref) };
                    string note;
                    if (!SameRef(installed, locator))
                    {
                        note = Loc.Get("pkg.github_switch_note", names);
                        Action(Loc.Get("pkg.install_version"));
                        // Off a pinned version onto a moving branch takes a click, not a paste and Enter.
                        clickOnly = locator.Ref == null && Pinned(current);
                    }
                    else if (Pinned(current))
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
                else if (orphan != null)
                {
                    PackageDialogs.Note(paper, "pkd_gh_orphan", EditorIcons.CircleInfo, EditorTheme.AccentText,
                        Loc.Get("pkg.github_orphan", new { name = orphan.Title }));
                    Action(Loc.Get("pkg.add_back"));
                }
                else Action(Loc.Get("pkg.add"));
            }
            else
            {
                Action(Loc.Get("pkg.add"));
                if (trimmed.Length == 0) PackageDialogs.Hint(paper, "pkd_gh_ex", Loc.Get("pkg.github_examples"));
            }

            // How signing in works depends on what fetches it: git signs in as it does for itself (github.com's too, once
            // git is installed), GitHub's API takes a token.
            if (valid && !locator.IsGitHub)
                PackageDialogs.Hint(paper, "pkd_gh_git", Loc.Get("pkg.git_hint"));
            else if (manager.GitHubThroughGit)
                PackageDialogs.Hint(paper, "pkd_gh_git", Loc.Get("pkg.github_git_hint"));
            else if (GitHubClient.TokenFromEnvironment() == null)
                PackageDialogs.Hint(paper, "pkd_gh_tok", Loc.Get("pkg.github_token_hint"));

            if (enter.Pressed(paper, dialog) && !clickOnly) Submit();
        }, 500);

        dialog.Button(Loc.Get("pkg.add"), Submit, OrigamiVariant.Primary, enabled: Valid);
        dialog.Button(Loc.Get("common.cancel"), () => Modal.Remove(dialog));
        dialog.CloseOnEscape = true;
        dialog.Icon = EditorIcons.CodeBranch_I;
    }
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
            if (manager.Find(name) is { IsSourcePackage: true } || Directory.Exists(Path.Combine(manager.InstallRoot, name)))
                return Loc.Get("pkg.name_taken", new { name });
            return null;
        }

        bool Valid() => name.Length > 0 && Problem() == null;

        void Submit()
        {
            if (!Valid()) return;
            Modal.Remove(dialog!);
            string title = display.Trim().Length > 0 ? display.Trim() : name;
            started(manager.CreateLocal(new PackageManager.NewPackageOptions(name, title, description.Trim(), author.Trim(), assemblies)));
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

            string assembly = name.Length > 0 && problem == null ? PackageManager.AssemblyNameFor(name) : "My.Tool";
            Origami.Checkbox(paper, "pkd_np_asm", assemblies, v => assemblies = v)
                .LabelRight(Loc.Get("pkg.with_assemblies"))
                .Description(Loc.Get("pkg.with_assemblies_body", new { runtime = assembly, editor = assembly + ".Editor" }))
                .Show();

            if (name.Length > 0 && problem == null)
                using (PackageDialogs.PreviewCard(paper, "pkd_np_prev"))
                {
                    PackageDialogs.PreviewLine(paper, "pkd_np_p_folder", Loc.Get("pkg.preview_into"), $"{PackageManager.InstallFolderName}/{name}/", mono: true);
                    PackageDialogs.PreviewLine(paper, "pkd_np_p_files", Loc.Get("pkg.preview_files"),
                        assemblies ? $"package.json, README.md, Runtime/{assembly}.asmdef, Editor/{assembly}.Editor.asmdef" : "package.json, README.md", mono: true);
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
