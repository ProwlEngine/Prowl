using System;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Prowl.Networking.Packing;

namespace Prowl.Networking.Codegen
{
    public static class GenerateIEquatableInterface
    {
        private static bool SameType(TypeReference a, TypeReference b)
        {
            if (a == null || b == null) return false;
            var ad = a.Resolve();
            var bd = b.Resolve();
            if (ad != null && bd != null)
                return ad.FullName == bd.FullName;
            return a.FullName == b.FullName;
        }

        private static TypeReference MakeSelfRef(TypeDefinition type)
        {
            if (!type.HasGenericParameters) return type;
            var gi = new GenericInstanceType(type);
            foreach (var gp in type.GenericParameters) gi.GenericArguments.Add(gp);
            return gi;
        }

        private static bool HasIEquatableT(TypeDefinition def)
        {
            var cur = def;
            var self = MakeSelfRef(def);

            while (cur != null)
            {
                foreach (var iface in cur.Interfaces)
                {
                    var ifaceType = iface.InterfaceType;
                    var ifaceDef = ifaceType.Resolve();
                    if (ifaceDef == null) continue;

                    if (ifaceDef.Namespace == "System" &&
                        ifaceDef.Name == "IEquatable`1" &&
                        ifaceType is GenericInstanceType git &&
                        git.GenericArguments.Count == 1)
                        if (SameType(git.GenericArguments[0], self))
                            return true;
                }

                cur = cur.BaseType?.Resolve();
            }

            return false;
        }

        private static bool HasINetworkEquatableT(TypeDefinition def)
        {
            var cur = def;
            var self = MakeSelfRef(def);

            while (cur != null)
            {
                foreach (var iface in cur.Interfaces)
                {
                    var ifaceType = iface.InterfaceType;
                    var ifaceDef = ifaceType.Resolve();
                    if (ifaceDef == null) continue;

                    if (ifaceDef.Namespace == "Prowl.Networking.Packing" &&
                        ifaceDef.Name == "INetworkEquatable`1" &&
                        ifaceType is GenericInstanceType git &&
                        git.GenericArguments.Count == 1)
                        if (SameType(git.GenericArguments[0], self))
                            return true;
                }

                cur = cur.BaseType?.Resolve();
            }

            return false;
        }

        static bool AlreadyHasNetworkEqualsFunction(TypeDefinition type)
        {
            foreach (var method in type.Methods)
            {
                if (method.Name != "NetworkEquals") continue;
                if (method.Parameters.Count != 1) continue;
                if (method.Parameters[0].ParameterType.FullName != type.FullName) continue;
                if (method.ReturnType != type.Module.TypeSystem.Boolean) continue;
                return true;
            }
            return false;
        }

        public static void HandleType(TypeDefinition type)
        {
            if (type == null) return;
            if (!(type.IsValueType || type.IsClass)) return;
            if (type.IsInterface) return;
            if (type.IsEnum) return;
            if (type.Module?.Assembly == null) return;
            if (type.Module.Assembly.MainModule != type.Module) return;
            if (HasIEquatableT(type)) return;
            if (HasINetworkEquatableT(type)) return;
            if (AlreadyHasNetworkEqualsFunction(type)) return;

            var module = type.Module;
            var iNetworkEquatableOpen = module.GetTypeDefinition(typeof(INetworkEquatable<>)).Import(module);
            var selfRef = MakeSelfRef(type);
            var importedSelfRef = selfRef?.Import(module);
            if (importedSelfRef == null) return;

            var iNetworkEquatableClosed = new GenericInstanceType(iNetworkEquatableOpen);
            iNetworkEquatableClosed.GenericArguments.Add(importedSelfRef);

            type.Interfaces.Add(new InterfaceImplementation(iNetworkEquatableClosed));

            var networkEquals = new MethodDefinition(
                "NetworkEquals",
                MethodAttributes.Public | MethodAttributes.Final |
                MethodAttributes.HideBySig | MethodAttributes.Virtual | MethodAttributes.NewSlot,
                module.TypeSystem.Boolean
            );

            networkEquals.Parameters.Add(new ParameterDefinition("other", ParameterAttributes.None, importedSelfRef));

            try
            {
                var il = networkEquals.Body.GetILProcessor();
                ImplementBody(type, networkEquals, il);
                type.Methods.Add(networkEquals);
            }
            catch (Exception e)
            {
                throw new Exception($"Failed INetworkEquatable.ImplementBody for {type.FullName}: {e.Message}", e);
            }
        }

        private static bool IsIntegerPrimitive(TypeReference type)
        {
            return type.MetadataType is MetadataType.SByte or MetadataType.Byte or MetadataType.Int16
                or MetadataType.UInt16 or MetadataType.Int32 or MetadataType.UInt32
                or MetadataType.Int64 or MetadataType.UInt64 or MetadataType.Char or MetadataType.Boolean;
        }

        private static void ImplementBody(TypeDefinition type, MethodDefinition method, ILProcessor il)
        {
            var returnTrue = Instruction.Create(OpCodes.Ldc_I4_1);
            var returnFalse = Instruction.Create(OpCodes.Ldc_I4_0);

            var networkEqualityType = type.Module.GetTypeDefinition(typeof(NetworkEquality<>)).Import(type.Module);
            var networkEqualityCheck = networkEqualityType.GetMethod("Equals").Import(type.Module);
            var packerType = type.Module.GetTypeDefinition(typeof(Packer)).Import(type.Module);
            var areEqualRef = packerType.GetMethod(nameof(Packer.AreEqualRef), true).Import(type.Module);
            var areEqualUnmanagedRef = packerType.GetMethod(nameof(Packer.AreEqualUnmanagedRef), true).Import(type.Module);

            if (!type.IsValueType && type.BaseType != null && type.BaseType.FullName != typeof(object).FullName)
            {
                var equalsMethod = GenerateSerializersProcessor.CreateGenericMethod(
                    networkEqualityType, type.BaseType, networkEqualityCheck, type.Module);

                il.Append(Instruction.Create(OpCodes.Ldarg_0));
                il.Append(Instruction.Create(OpCodes.Ldarg_1));

                il.Append(Instruction.Create(OpCodes.Call, equalsMethod));
                il.Append(Instruction.Create(OpCodes.Brfalse, returnFalse));
            }

            var otherParam = method.Parameters[0];

            foreach (var field in type.Fields)
            {
                if (field.IsStatic)
                    continue;

                var isDelegate = PostProcessor.InheritsFrom(field.FieldType.Resolve(), typeof(Delegate).FullName);

                if (isDelegate)
                    continue;

                var ignore = GenerateSerializersProcessor.ShouldIgnoreField(field);

                if (ignore)
                    continue;

                var fieldType = GenerateSerializersProcessor.ResolveGenericFieldType(field, type);

                FieldReference fieldRef;

                if (type.HasGenericParameters)
                {
                    // Link the field to the open generic instance
                    var resolvedParent = new GenericInstanceType(type);

                    // Populate the generic arguments
                    foreach (var genericArg in type.GenericParameters)
                    {
                        resolvedParent.GenericArguments.Add(genericArg);
                    }

                    // Create the FieldReference with the resolved generic parent
                    fieldRef = new FieldReference(field.Name, field.FieldType, resolvedParent);
                }
                else
                {
                    // Use the field directly if no generics are involved
                    fieldRef = field;
                }

                if (IsIntegerPrimitive(fieldType))
                {
                    il.Append(Instruction.Create(OpCodes.Ldarg_0));
                    il.Append(Instruction.Create(OpCodes.Ldfld, fieldRef));
                    il.Append(type.IsValueType
                        ? Instruction.Create(OpCodes.Ldarga_S, otherParam)
                        : Instruction.Create(OpCodes.Ldarg_1));
                    il.Append(Instruction.Create(OpCodes.Ldfld, fieldRef));
                    il.Append(Instruction.Create(OpCodes.Ceq));
                    il.Append(Instruction.Create(OpCodes.Brfalse, returnFalse));
                    continue;
                }

                var equalsMethod = new GenericInstanceMethod(
                    fieldType.IsKnownUnmanaged() ? areEqualUnmanagedRef : areEqualRef);
                equalsMethod.GenericArguments.Add(fieldType.Import(type.Module));

                il.Append(Instruction.Create(OpCodes.Ldarg_0));
                il.Append(Instruction.Create(OpCodes.Ldflda, fieldRef));
                il.Append(type.IsValueType
                    ? Instruction.Create(OpCodes.Ldarga_S, otherParam)
                    : Instruction.Create(OpCodes.Ldarg_1));
                il.Append(Instruction.Create(OpCodes.Ldflda, fieldRef));
                il.Append(Instruction.Create(OpCodes.Call, equalsMethod.Import(type.Module)));
                il.Append(Instruction.Create(OpCodes.Brfalse, returnFalse));
            }

            il.Append(Instruction.Create(OpCodes.Br, returnTrue));

            il.Append(returnFalse);
            il.Append(Instruction.Create(OpCodes.Ret));

            il.Append(returnTrue);
            il.Append(Instruction.Create(OpCodes.Ret));
        }
    }
}
