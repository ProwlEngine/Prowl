// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;

namespace Prowl.Editor.Projects.Scripting;

/// <summary>
/// Keys for what a compile depends on that stay the same when a file is rewritten with the same content. A content key
/// is for code that runs (analyzers, weavers); an API key is for code only compiled against, and ignores method bodies.
/// </summary>
internal static class ReferenceKeys
{
    private static readonly ConcurrentDictionary<string, Lazy<string>> s_content = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<Guid, Lazy<string?>> s_api = new();
    // Raise when the API key covers something new, so keys cached by an older editor are not reused.
    private const int ApiVersion = 1;
    private static readonly string? s_runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location);

    /// <summary>Where API keys are kept by MVID, so each build of an assembly is read once rather than once per editor run.</summary>
    internal static string CacheDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Prowl", "ApiKeys");

    /// <summary>The file's MVID, or a hash of its bytes when it isn't a managed assembly.</summary>
    public static string Content(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return path;
        return s_content.GetOrAdd($"{path}|{info.LastWriteTimeUtc.Ticks}|{info.Length}", _ => new Lazy<string>(() =>
            Mvid(path) is { } mvid ? "mvid " + mvid.ToString("N") : "sha " + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))).Value;
    }

    /// <summary>What a compile against the file can see, or its content key when it isn't a managed assembly.</summary>
    public static string Api(string path)
    {
        string content = Content(path);
        // The shared framework is never rebuilt in place, so it isn't worth reading.
        if (Path.GetDirectoryName(path) == s_runtimeDir || !content.StartsWith("mvid ", StringComparison.Ordinal)) return content;
        return Api(Guid.ParseExact(content[5..], "N"), () => File.ReadAllBytes(path)) ?? content;
    }

    /// <summary>What a compile against the image can see, or null when it isn't a managed assembly.</summary>
    public static string? Api(byte[] image)
    {
        try
        {
            using var pe = new PEReader(ImmutableArray.Create(image));
            if (!pe.HasMetadata) return null;
            MetadataReader md = pe.GetMetadataReader();
            return md.IsAssembly ? Api(md.GetGuid(md.GetModuleDefinition().Mvid), () => image) : null;
        }
        catch (BadImageFormatException) { return null; }
    }

    private static string? Api(Guid mvid, Func<byte[]> image) => s_api.GetOrAdd(mvid, _ => new Lazy<string?>(() =>
    {
        string file = Path.Combine(CacheDirectory, $"{ApiVersion}-{mvid:N}");
        try { if (File.Exists(file)) return File.ReadAllText(file); }
        catch (IOException) { }

        string? key;
        try
        {
            using var pe = new PEReader(ImmutableArray.Create(image()));
            key = pe.HasMetadata && pe.GetMetadataReader().IsAssembly ? "api " + new ApiWriter(pe.GetMetadataReader()).Hash() : null;
        }
        catch (BadImageFormatException) { key = null; }
        if (key == null) return null;

        try
        {
            Directory.CreateDirectory(CacheDirectory);
            string temp = file + "." + Guid.NewGuid().ToString("N");
            File.WriteAllText(temp, key);
            File.Move(temp, file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return key;
    })).Value;

    // Reads only the headers and metadata, not the whole file.
    private static Guid? Mvid(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata) return null;
            MetadataReader md = pe.GetMetadataReader();
            return md.GetGuid(md.GetModuleDefinition().Mvid);
        }
        catch (BadImageFormatException) { return null; }
    }

    // Declarations by name, not token, as a body edit renumbers tokens. Private methods and generated types are left
    // out; fields are kept, since struct layout and weavers read them.
    private sealed class ApiWriter(MetadataReader md) : ISignatureTypeProvider<string, object?>
    {
        private readonly StringBuilder _text = new();

        public string Hash()
        {
            System.Reflection.Metadata.AssemblyDefinition assembly = md.GetAssemblyDefinition();
            Line($"assembly {md.GetString(assembly.Name)} {assembly.Version} {md.GetString(assembly.Culture)} {Blob(assembly.PublicKey)}");
            Attributes(assembly.GetCustomAttributes());
            Attributes(md.GetModuleDefinition().GetCustomAttributes());
            foreach (AssemblyReferenceHandle handle in md.AssemblyReferences)
            {
                AssemblyReference reference = md.GetAssemblyReference(handle);
                Line($"ref {md.GetString(reference.Name)} {reference.Version}");
            }
            foreach (ExportedTypeHandle handle in md.ExportedTypes)
            {
                ExportedType exported = md.GetExportedType(handle);
                Line($"exported {md.GetString(exported.Namespace)}.{md.GetString(exported.Name)}");
            }
            foreach (TypeDefinitionHandle handle in md.TypeDefinitions)
                Type(handle);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_text.ToString())));
        }

        private void Line(string line) => _text.Append(line).Append('\n');

        private string Blob(BlobHandle handle) => handle.IsNil ? "" : Convert.ToHexString(md.GetBlobBytes(handle));

        private bool Visible(TypeDefinition type)
        {
            if (md.GetString(type.Name).StartsWith('<')) return false;
            if (type.GetDeclaringType() is { IsNil: false } outer)
                return (type.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.NestedPrivate && Visible(md.GetTypeDefinition(outer));
            return true;
        }

        private void Type(TypeDefinitionHandle handle)
        {
            TypeDefinition type = md.GetTypeDefinition(handle);
            if (!Visible(type)) return;

            Line($"type {GetTypeFromDefinition(md, handle, 0)} {type.Attributes} : {(type.BaseType.IsNil ? "" : Entity(type.BaseType))}");
            TypeLayout layout = type.GetLayout();
            if (!layout.IsDefault) Line($" layout {layout.PackingSize} {layout.Size}");
            foreach (InterfaceImplementationHandle impl in type.GetInterfaceImplementations())
                Line(" implements " + Entity(md.GetInterfaceImplementation(impl).Interface));
            GenericParameters(type.GetGenericParameters());
            Attributes(type.GetCustomAttributes());

            foreach (FieldDefinitionHandle fieldHandle in type.GetFields())
            {
                FieldDefinition field = md.GetFieldDefinition(fieldHandle);
                Line($" field {md.GetString(field.Name)} {field.Attributes} {field.DecodeSignature(this, null)} {Constant(field.GetDefaultValue())} {field.GetOffset()}");
                Attributes(field.GetCustomAttributes());
            }

            foreach (MethodDefinitionHandle methodHandle in type.GetMethods())
            {
                MethodDefinition method = md.GetMethodDefinition(methodHandle);
                if ((method.Attributes & MethodAttributes.MemberAccessMask) is MethodAttributes.Private or MethodAttributes.PrivateScope) continue;
                MethodSignature<string> signature = method.DecodeSignature(this, null);
                Line($" method {md.GetString(method.Name)} {method.Attributes} {signature.Header} {signature.ReturnType}({string.Join(", ", signature.ParameterTypes)})");
                GenericParameters(method.GetGenericParameters());
                Attributes(method.GetCustomAttributes());
                foreach (ParameterHandle parameterHandle in method.GetParameters())
                {
                    Parameter parameter = md.GetParameter(parameterHandle);
                    Line($"  param {parameter.SequenceNumber} {md.GetString(parameter.Name)} {parameter.Attributes} {Constant(parameter.GetDefaultValue())}");
                    Attributes(parameter.GetCustomAttributes());
                }
            }

            foreach (PropertyDefinitionHandle propertyHandle in type.GetProperties())
            {
                PropertyDefinition property = md.GetPropertyDefinition(propertyHandle);
                PropertyAccessors accessors = property.GetAccessors();
                if (!Exposed(accessors.Getter) && !Exposed(accessors.Setter)) continue;
                MethodSignature<string> signature = property.DecodeSignature(this, null);
                Line($" property {md.GetString(property.Name)} {property.Attributes} {signature.ReturnType}[{string.Join(", ", signature.ParameterTypes)}] {Exposed(accessors.Getter)} {Exposed(accessors.Setter)}");
                Attributes(property.GetCustomAttributes());
            }

            foreach (EventDefinitionHandle eventHandle in type.GetEvents())
            {
                EventDefinition ev = md.GetEventDefinition(eventHandle);
                if (!Exposed(ev.GetAccessors().Adder)) continue;
                Line($" event {md.GetString(ev.Name)} {Entity(ev.Type)}");
                Attributes(ev.GetCustomAttributes());
            }
        }

        private bool Exposed(MethodDefinitionHandle handle)
            => !handle.IsNil && (md.GetMethodDefinition(handle).Attributes & MethodAttributes.MemberAccessMask) is not (MethodAttributes.Private or MethodAttributes.PrivateScope);

        private string Constant(ConstantHandle handle)
        {
            if (handle.IsNil) return "";
            Constant constant = md.GetConstant(handle);
            return $"= {constant.TypeCode} {Blob(constant.Value)}";
        }

        private void GenericParameters(GenericParameterHandleCollection parameters)
        {
            foreach (GenericParameterHandle handle in parameters)
            {
                GenericParameter parameter = md.GetGenericParameter(handle);
                Line($"  generic {parameter.Index} {md.GetString(parameter.Name)} {parameter.Attributes}");
                foreach (GenericParameterConstraintHandle constraint in parameter.GetConstraints())
                    Line("   where " + Entity(md.GetGenericParameterConstraint(constraint).Type));
                Attributes(parameter.GetCustomAttributes());
            }
        }

        // Which compiler-generated state machine a method uses depends on its position among its siblings.
        private static readonly HashSet<string> s_bodyAttributes =
        [
            "System.Runtime.CompilerServices.AsyncStateMachineAttribute",
            "System.Runtime.CompilerServices.IteratorStateMachineAttribute",
            "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute",
        ];

        private void Attributes(CustomAttributeHandleCollection attributes)
        {
            foreach (CustomAttributeHandle handle in attributes)
            {
                CustomAttribute attribute = md.GetCustomAttribute(handle);
                (string owner, string signature) = attribute.Constructor.Kind switch
                {
                    HandleKind.MethodDefinition => Constructor((MethodDefinitionHandle)attribute.Constructor),
                    HandleKind.MemberReference => Constructor((MemberReferenceHandle)attribute.Constructor),
                    _ => ("?", ""),
                };
                if (s_bodyAttributes.Contains(owner)) continue;
                Line($"  [{owner}({signature}) {Blob(attribute.Value)}]");
            }
        }

        private (string, string) Constructor(MethodDefinitionHandle handle)
        {
            MethodDefinition method = md.GetMethodDefinition(handle);
            return (GetTypeFromDefinition(md, method.GetDeclaringType(), 0), string.Join(", ", method.DecodeSignature(this, null).ParameterTypes));
        }

        private (string, string) Constructor(MemberReferenceHandle handle)
        {
            MemberReference member = md.GetMemberReference(handle);
            return (Entity(member.Parent), string.Join(", ", member.DecodeMethodSignature(this, null).ParameterTypes));
        }

        private string Entity(EntityHandle handle) => handle.Kind switch
        {
            HandleKind.TypeDefinition => GetTypeFromDefinition(md, (TypeDefinitionHandle)handle, 0),
            HandleKind.TypeReference => GetTypeFromReference(md, (TypeReferenceHandle)handle, 0),
            HandleKind.TypeSpecification => GetTypeFromSpecification(md, null, (TypeSpecificationHandle)handle, 0),
            _ => handle.Kind.ToString(),
        };

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            TypeDefinition type = reader.GetTypeDefinition(handle);
            string name = $"{reader.GetString(type.Namespace)}.{reader.GetString(type.Name)}";
            return type.GetDeclaringType() is { IsNil: false } outer ? GetTypeFromDefinition(reader, outer, 0) + "/" + name : name;
        }

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            TypeReference type = reader.GetTypeReference(handle);
            string name = $"{reader.GetString(type.Namespace)}.{reader.GetString(type.Name)}";
            return type.ResolutionScope.Kind switch
            {
                HandleKind.TypeReference => GetTypeFromReference(reader, (TypeReferenceHandle)type.ResolutionScope, 0) + "/" + name,
                HandleKind.AssemblyReference => $"[{reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name)}]{name}",
                _ => name,
            };
        }

        public string GetTypeFromSpecification(MetadataReader reader, object? context, TypeSpecificationHandle handle, byte rawTypeKind)
            => reader.GetTypeSpecification(handle).DecodeSignature(this, context);

        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetArrayType(string elementType, ArrayShape shape) => $"{elementType}[{shape.Rank}]";
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetPinnedType(string elementType) => elementType + " pinned";
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => $"{genericType}<{string.Join(", ", typeArguments)}>";
        public string GetGenericTypeParameter(object? context, int index) => "!" + index;
        public string GetGenericMethodParameter(object? context, int index) => "!!" + index;
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => $"{unmodifiedType} {(isRequired ? "modreq" : "modopt")}({modifier})";
        public string GetFunctionPointerType(MethodSignature<string> signature) => $"fnptr {signature.Header} {signature.ReturnType}({string.Join(", ", signature.ParameterTypes)})";
    }
}
