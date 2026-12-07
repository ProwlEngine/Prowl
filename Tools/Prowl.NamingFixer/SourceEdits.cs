// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Prowl.NamingFixer;

/// <summary>Text edits the fixer makes besides the renames themselves.</summary>
internal static class SourceEdits
{
    /// <summary>
    /// Moves a position in the old text to the same place in the new text. Returns false when the position
    /// fell strictly inside a changed span, so the place it pointed at no longer exists as it was.
    /// </summary>
    public static bool TryMapPosition(IReadOnlyList<TextChange> changes, int position, out int mapped)
    {
        int delta = 0;
        foreach (TextChange change in changes)
        {
            if (change.Span.Start >= position)
                break;
            if (change.Span.End > position)
            {
                mapped = change.Span.Start + delta;
                return false;
            }
            delta += change.NewText!.Length - change.Span.Length;
        }
        mapped = position + delta;
        return true;
    }

    /// <summary>
    /// Builds the edit that adds an attribute to a member or type declaration. It goes on its own line above
    /// the declaration, or inline after the existing attributes when they share a line with the modifiers.
    /// </summary>
    public static TextChange AddAttribute(SourceText text, MemberDeclarationSyntax declaration, string attribute)
    {
        string newLine = DetectNewLine(text);
        if (declaration.AttributeLists.Count == 0)
        {
            int start = declaration.SpanStart;
            return new TextChange(new TextSpan(start, 0), $"[{attribute}]{newLine}{IndentationAt(text, start)}");
        }

        AttributeListSyntax last = declaration.AttributeLists[^1];
        SyntaxToken next = last.GetLastToken().GetNextToken();
        bool sameLine = text.Lines.GetLineFromPosition(last.Span.End).LineNumber == text.Lines.GetLineFromPosition(next.SpanStart).LineNumber;
        string insertion = sameLine ? $"[{attribute}] " : $"[{attribute}]{newLine}{IndentationAt(text, next.SpanStart)}";
        return new TextChange(new TextSpan(next.SpanStart, 0), insertion);
    }

    /// <summary>
    /// Builds the edit that adds <c>using <paramref name="namespaceName"/>;</c> to a file, sorted into the
    /// matching group of usings or as a new group after <c>System</c>, or null when the file already has it.
    /// </summary>
    public static TextChange? AddUsing(SourceText text, CompilationUnitSyntax root, string namespaceName)
    {
        string newLine = DetectNewLine(text);
        string directive = $"using {namespaceName};";

        SyntaxList<UsingDirectiveSyntax> usings = root.Usings.Count > 0
            ? root.Usings
            : root.Members.OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Usings ?? default;
        if (usings.Any(u => u.Alias == null && u.StaticKeyword == default && u.Name?.ToString() == namespaceName))
            return null;

        List<UsingDirectiveSyntax> plain = [.. usings.Where(u => u.Alias == null && u.StaticKeyword == default && u.GlobalKeyword == default && u.Name != null)];
        if (plain.Count == 0)
        {
            if (usings.Count > 0)
                return new TextChange(new TextSpan(usings[0].SpanStart, 0), directive + newLine);

            MemberDeclarationSyntax? firstMember = root.Members.FirstOrDefault();
            int position = firstMember?.SpanStart ?? root.EndOfFileToken.SpanStart;
            return new TextChange(new TextSpan(position, 0), directive + newLine + newLine);
        }

        string group = GroupOf(namespaceName);
        List<UsingDirectiveSyntax> sameGroup = [.. plain.Where(u => GroupOf(u.Name!.ToString()) == group)];
        if (sameGroup.Count > 0)
        {
            UsingDirectiveSyntax? before = sameGroup.FirstOrDefault(u => string.Compare(u.Name!.ToString(), namespaceName, StringComparison.OrdinalIgnoreCase) > 0);
            if (before != null)
                return new TextChange(new TextSpan(before.SpanStart, 0), directive + newLine + IndentationAt(text, before.SpanStart));

            UsingDirectiveSyntax after = sameGroup[^1];
            return new TextChange(new TextSpan(after.FullSpan.End, 0), IndentationAt(text, after.SpanStart) + directive + newLine);
        }

        // A new group goes before the first group that sorts after it, keeping System first.
        UsingDirectiveSyntax? nextGroup = plain.FirstOrDefault(u =>
        {
            string other = GroupOf(u.Name!.ToString());
            return other != "System" && string.Compare(other, group, StringComparison.OrdinalIgnoreCase) > 0;
        });
        if (nextGroup != null)
            return new TextChange(new TextSpan(nextGroup.SpanStart, 0), directive + newLine + newLine);

        UsingDirectiveSyntax lastUsing = plain[^1];
        return new TextChange(new TextSpan(lastUsing.FullSpan.End, 0), newLine + directive + newLine);
    }

    /// <summary>Returns the line ending the file mostly uses.</summary>
    public static string DetectNewLine(SourceText text)
    {
        string content = text.ToString();
        int crlf = 0, lf = 0;
        for (int i = 0; i < content.Length; i++)
        {
            if (content[i] != '\n')
                continue;
            if (i > 0 && content[i - 1] == '\r')
                crlf++;
            else
                lf++;
        }
        return crlf >= lf && crlf > 0 ? "\r\n" : "\n";
    }

    private static string GroupOf(string namespaceName)
    {
        int dot = namespaceName.IndexOf('.');
        return dot < 0 ? namespaceName : namespaceName[..dot];
    }

    /// <summary>Returns the whitespace between the start of the line and a position, or nothing if other text comes first.</summary>
    private static string IndentationAt(SourceText text, int position)
    {
        TextLine line = text.Lines.GetLineFromPosition(position);
        string prefix = text.ToString(TextSpan.FromBounds(line.Start, position));
        return prefix.All(char.IsWhiteSpace) ? prefix : "";
    }
}
