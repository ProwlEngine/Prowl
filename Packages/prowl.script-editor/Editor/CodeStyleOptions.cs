// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Formatting;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Options;

using Prowl.Editor.Projects.Settings;

namespace Prowl.Editor.GUI.ScriptEditor;

internal static class CodeStyleOptions
{
    /// <summary>The formatting part of these settings, as Roslyn options.</summary>
    public static OptionSet ApplyTo(this CodeStyleSettings style, OptionSet options) => options
        .WithChangedOption(FormattingOptions.UseTabs, LanguageNames.CSharp, style.IndentWithTabs)
        .WithChangedOption(FormattingOptions.IndentationSize, LanguageNames.CSharp, style.IndentSize)
        .WithChangedOption(FormattingOptions.TabSize, LanguageNames.CSharp, style.IndentSize)
        .WithChangedOption(CSharpFormattingOptions.NewLinesForBracesInTypes, style.BracesOnNewLine)
        .WithChangedOption(CSharpFormattingOptions.NewLinesForBracesInMethods, style.BracesOnNewLine)
        .WithChangedOption(CSharpFormattingOptions.NewLinesForBracesInProperties, style.BracesOnNewLine)
        .WithChangedOption(CSharpFormattingOptions.NewLinesForBracesInAccessors, style.BracesOnNewLine)
        .WithChangedOption(CSharpFormattingOptions.NewLinesForBracesInAnonymousMethods, style.BracesOnNewLine)
        .WithChangedOption(CSharpFormattingOptions.NewLinesForBracesInControlBlocks, style.BracesOnNewLine)
        .WithChangedOption(CSharpFormattingOptions.NewLinesForBracesInAnonymousTypes, style.BracesOnNewLine)
        .WithChangedOption(CSharpFormattingOptions.NewLinesForBracesInObjectCollectionArrayInitializers, style.BracesOnNewLine)
        .WithChangedOption(CSharpFormattingOptions.NewLinesForBracesInLambdaExpressionBody, style.BracesOnNewLine)
        .WithChangedOption(CSharpFormattingOptions.NewLineForElse, style.NewLineBeforeElse)
        .WithChangedOption(CSharpFormattingOptions.NewLineForCatch, style.NewLineBeforeCatch)
        .WithChangedOption(CSharpFormattingOptions.NewLineForFinally, style.NewLineBeforeFinally)
        .WithChangedOption(CSharpFormattingOptions.SpaceAfterCast, style.SpaceAfterCast)
        .WithChangedOption(CSharpFormattingOptions.SpaceAfterControlFlowStatementKeyword, style.SpaceAfterControlFlowKeyword);
}
