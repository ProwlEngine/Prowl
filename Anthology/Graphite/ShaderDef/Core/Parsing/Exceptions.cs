using System;
using System.Collections.Generic;

using Prowl.Crumb;


namespace Prowl.Graphite.ShaderDef;


/// <summary>
/// Thrown on invalid syntax while parsing a shader definition document.
/// </summary>
/// <remarks>
/// Includes line and column.
/// </remarks>
public sealed class ParseException : Exception
{
    /// <summary>
    /// Line where the parser failed.
    /// </summary>
    public int Line { get; }

    /// <summary>
    /// Column where the parser failed.
    /// </summary>
    public int Column { get; }

    /// <summary>
    /// Makes a ParseException with message and source location.
    /// </summary>
    public ParseException(string message, int line, int column)
        : base($"{message} at line {line}, column {column}.")
    {
        Line = line;
        Column = column;
    }
}



internal static class Exceptions
{
    public static ParseException Expected(string expected, string found, Token<ShaderToken> at) =>
        new($"Expected '{expected}' but found '{found}'", at.Line, at.Column);


    public static ParseException ExpectedAny(IEnumerable<string> expected, string found, Token<ShaderToken> at) =>
        new($"Expected any of '{string.Join(", ", expected)}' but got '{found}'", at.Line, at.Column);


    public static ParseException MissingProgram(Token<ShaderToken> at) =>
        new("Each Pass must contain a GLSLPROGRAM block", at.Line, at.Column);


    public static ParseException UnterminatedProgram(Token<ShaderToken> at) =>
        new("Unterminated GLSLPROGRAM block: missing closing 'ENDGLSL'", at.Line, at.Column);


    public static ParseException InvalidNumber(string type, string found, Token<ShaderToken> at) =>
        new($"'{found}' is not a valid {type}", at.Line, at.Column);


    public static ParseException Duplicate(string what, string name, Token<ShaderToken> at) =>
        new($"Duplicate {what} '{name}'", at.Line, at.Column);


    public static ParseException UnknownCommand(string name, Token<ShaderToken> at) =>
        new($"Unknown command '{name}'", at.Line, at.Column);


    public static ParseException Misplaced(string expected, string found, string block, string layout, Token<ShaderToken> at) =>
        new($"Expected {expected} but found '{found}' (a {block} holds {layout})", at.Line, at.Column);


    public static ParseException QuotedCommand(string found, Token<ShaderToken> at) =>
        new($"Unexpected string {found} in Pass: Name, Tags and render commands are written without quotes", at.Line, at.Column);


    public static ParseException UnquotedTagKey(string found, Token<ShaderToken> at) =>
        new($"Tag key '{found}' must be quoted, as in \"{found}\" = \"Value\"", at.Line, at.Column);


    public static ParseException PropertyValue(string propertyType, string expected, string found, Token<ShaderToken> at) =>
        new($"{propertyType} property expects {expected}, but found '{found}'", at.Line, at.Column);


    public static ParseException NoPasses(Token<ShaderToken> at) =>
        new("Shader must contain at least one Pass", at.Line, at.Column);


    public static ParseException TrailingContent(string found, Token<ShaderToken> at) =>
        new($"Unexpected content '{found}' after shader", at.Line, at.Column);
}
