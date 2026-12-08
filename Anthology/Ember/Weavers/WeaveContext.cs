// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Prowl.Ember.Weavers;

/// <summary>
/// One weaver's view of the assembly. <see cref="Module"/> and <see cref="AssemblyPath"/> are the same assembly in two forms:
/// asking for one hands over whatever was done through the other, so keep neither across the switch.
/// </summary>
public sealed class WeaveContext
{
    private readonly WeaveState _state;
    private readonly string _weaver;

    internal WeaveContext(WeaveState state, string weaver)
    {
        _state = state;
        _weaver = weaver;
    }

    public WeaveTarget Target => _state.Target;

    /// <summary>The assembly in memory, read with its symbols. Every weaver that uses it shares one read and one write.</summary>
    public ModuleDefinition Module => _state.Module;

    /// <summary>The assembly as a file named after it, for tools that rewrite it in place.</summary>
    public string AssemblyPath => _state.AssemblyPath;

    /// <summary>A scratch folder for this weave, deleted afterwards.</summary>
    public string WorkFolder => _state.WorkFolder;

    /// <summary>True once an error has been reported. The weave fails when the weaver returns.</summary>
    public bool HasErrors => _state.Diagnostics.Any(d => d.IsError);

    public void ReportError(string message, IMemberDefinition? at = null) => Report(true, message, at);

    public void ReportWarning(string message, IMemberDefinition? at = null) => Report(false, message, at);

    /// <summary>A diagnostic at a known file position, for weavers that run tools reporting their own locations.</summary>
    public void Report(WeaveDiagnostic diagnostic) => _state.Diagnostics.Add(diagnostic);

    private void Report(bool error, string message, IMemberDefinition? at)
    {
        SequencePoint? point = at == null ? null : FirstPoint(at);
        _state.Diagnostics.Add(point == null
            ? new WeaveDiagnostic(error, $"{_weaver}: {message}")
            : new WeaveDiagnostic(error, $"{_weaver}: {message}", point.Document.Url, point.StartLine, point.StartColumn));
    }

    private static SequencePoint? FirstPoint(IMemberDefinition member) => member switch
    {
        MethodDefinition method => method.DebugInformation.HasSequencePoints
            ? method.DebugInformation.SequencePoints.FirstOrDefault(p => !p.IsHidden) : null,
        PropertyDefinition property => Points(property.GetMethod, property.SetMethod),
        EventDefinition e => Points(e.AddMethod, e.RemoveMethod),
        TypeDefinition type => Points([.. type.Methods]),
        FieldDefinition field => FirstPoint(field.DeclaringType),
        _ => null,
    };

    private static SequencePoint? Points(params MethodDefinition?[] methods)
        => methods.Where(m => m != null).Select(m => FirstPoint(m!)).FirstOrDefault(p => p != null);
}
