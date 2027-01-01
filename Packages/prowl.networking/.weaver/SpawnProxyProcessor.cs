using System;
using System.Collections.Generic;
using Mono.Cecil;
using Mono.Cecil.Cil;
namespace Prowl.Networking.Codegen
{
    public static class SpawnProxyProcessor
    {
        const string GameObjectFullName = "Prowl.Runtime.GameObject";
        const string EngineObjectFullName = "Prowl.Runtime.EngineObject";

        /// <summary>
        /// Points the type's calls of GameObject.Instantiate and EngineObject.Destroy at <see cref="SpawnProxy"/>,
        /// which spawns and despawns network prefabs through the network.
        /// </summary>
        public static void Process(TypeDefinition type, List<DiagnosticMessage> messages)
        {
            try
            {
                if (type.FullName == typeof(SpawnProxy).FullName)
                    return;

                var module = type.Module;
                TypeDefinition proxyType = null;

                foreach (var method in type.Methods)
                {
                    if (method.Body == null) continue;

                    for (var i = 0; i < method.Body.Instructions.Count; i++)
                    {
                        var instruction = method.Body.Instructions[i];

                        if (instruction.Operand is not MethodReference methodReference)
                            continue;

                        if (methodReference.DeclaringType == null)
                            continue;

                        var declaringTypeName = methodReference.DeclaringType.FullName;

                        bool isInstantiate = declaringTypeName == GameObjectFullName && methodReference.Name == "Instantiate";
                        bool isDestroy = declaringTypeName == EngineObjectFullName && methodReference.Name == "Destroy" &&
                                         methodReference.HasThis && methodReference.Parameters.Count == 0;

                        if (!isInstantiate && !isDestroy)
                            continue;

                        var resolved = methodReference.Resolve();

                        if (resolved == null)
                            continue;

                        proxyType ??= module.GetTypeReference(typeof(SpawnProxy)).Import(module).Resolve();

                        if (proxyType == null)
                            return;

                        var targetMethod = GetMatchingDefinition(resolved, proxyType, isDestroy);

                        if (targetMethod == null)
                            continue;

                        // Rewrite in place so branches that target this call keep pointing at it.
                        instruction.OpCode = OpCodes.Call;
                        instruction.Operand = module.ImportReference(targetMethod);
                    }
                }
            }
            catch (Exception e)
            {
                messages.Add(new DiagnosticMessage
                {
                    MessageData = $"Failed to process SpawnProxy: {e.Message} {e.StackTrace}",
                    DiagnosticType = DiagnosticType.Error
                });
            }
        }

        static MethodDefinition GetMatchingDefinition(
            MethodReference originalMethod,
            TypeDefinition proxyType,
            bool isInstanceToStatic)
        {
            int paramOffset = isInstanceToStatic ? 1 : 0;
            int expectedParamCount = originalMethod.Parameters.Count + paramOffset;

            foreach (var method in proxyType.Methods)
            {
                if (method.Name != originalMethod.Name)
                    continue;

                if (method.Parameters.Count != expectedParamCount)
                    continue;

                if (method.HasGenericParameters != originalMethod.HasGenericParameters)
                    continue;

                if (method.HasGenericParameters)
                {
                    if (method.GenericParameters.Count != originalMethod.GenericParameters.Count)
                        continue;

                    for (int i = 0; i < method.GenericParameters.Count; i++)
                    {
                        var originalParam = originalMethod.GenericParameters[i];
                        var candidateParam = method.GenericParameters[i];

                        if (originalParam.Name != candidateParam.Name)
                            goto NextMethod;

                        if (originalParam.Constraints.Count != candidateParam.Constraints.Count)
                            goto NextMethod;

                        for (int j = 0; j < originalParam.Constraints.Count; j++)
                        {
                            if (!TypesMatch(originalParam.Constraints[j].ConstraintType,
                                    candidateParam.Constraints[j].ConstraintType))
                                goto NextMethod;
                        }
                    }
                }

                if (isInstanceToStatic)
                {
                    if (!IsAssignableFrom(method.Parameters[0].ParameterType,
                            originalMethod.DeclaringType))
                        continue;
                }

                bool match = true;
                for (int i = 0; i < originalMethod.Parameters.Count; i++)
                {
                    var originalParamType = originalMethod.Parameters[i].ParameterType;
                    var candidateParamType = method.Parameters[i + paramOffset].ParameterType;

                    if (!TypesMatch(originalParamType, candidateParamType))
                    {
                        match = false;
                        break;
                    }
                }

                if (match)
                    return method;

                NextMethod:
                // ReSharper disable once RedundantJumpStatement
                continue;
            }

            return null;
        }

        static bool TypesMatch(TypeReference original, TypeReference candidate)
        {
            if (original.FullName != candidate.FullName)
                return false;

            if (original is GenericInstanceType originalGeneric && candidate is GenericInstanceType candidateGeneric)
            {
                if (originalGeneric.GenericArguments.Count != candidateGeneric.GenericArguments.Count)
                    return false;

                for (int i = 0; i < originalGeneric.GenericArguments.Count; i++)
                {
                    if (!TypesMatch(originalGeneric.GenericArguments[i], candidateGeneric.GenericArguments[i]))
                        return false;
                }
            }

            return true;
        }

        static bool IsOrDerivedFrom(TypeReference typeRef, string baseFullName)
        {
            var current = typeRef;
            while (current != null)
            {
                if (current.FullName == baseFullName)
                    return true;
                try
                {
                    var resolved = current.Resolve();
                    current = resolved?.BaseType;
                }
                catch
                {
                    break;
                }
            }

            return false;
        }

        static bool IsAssignableFrom(TypeReference paramType, TypeReference declaringType)
        {
            return IsOrDerivedFrom(declaringType, paramType.FullName);
        }
    }
}
