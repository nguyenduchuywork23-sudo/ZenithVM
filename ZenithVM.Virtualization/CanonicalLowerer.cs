using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using ZenithVM.Virtualization.AST;

namespace ZenithVM.Virtualization
{
    public static class CanonicalLowerer
    {
        private const string CanonicalLoweringAnchorName = "__zenith_anchor_canonical_lowering";
        private static readonly MethodInfo StringConcatObjectArrayMethod =
            typeof(string).GetMethod(nameof(string.Concat), new[] { typeof(object[]) })
            ?? throw new InvalidOperationException("Failed to resolve string.Concat(object[]).");

        private sealed class InterpolatedSegment
        {
            public List<Instruction> ValueInstructions { get; } = new List<Instruction>();
            public ITypeDefOrRef? BoxType { get; set; }
        }

        private sealed class InterpolatedHandlerMatch
        {
            public Local HandlerLocal { get; init; } = null!;
            public int StartIndex { get; init; }
            public int EndExclusive { get; init; }
            public List<InterpolatedSegment> Segments { get; } = new List<InterpolatedSegment>();
        }

        private sealed class CollectionExpressionMatch
        {
            public int StartIndex { get; init; }
            public int EndExclusive { get; init; }
            public ITypeDefOrRef ListType { get; init; } = null!;
            public TypeSig ElementType { get; init; } = null!;
            public List<List<Instruction>> ElementValueInstructions { get; } = new List<List<Instruction>>();
        }

        public static bool TryLower(
            MethodDef method,
            MethodFeatureScan scan,
            out ZenMethodNode methodIr,
            out List<string> reasons)
        {
            if (method == null)
                throw new ArgumentNullException(nameof(method));
            if (scan == null)
                throw new ArgumentNullException(nameof(scan));

            reasons = new List<string>();
            methodIr = new ZenMethodNode { MethodName = method.FullName };

            if (!method.HasBody)
            {
                reasons.Add("Method has no IL body.");
                return false;
            }

            if (scan.HasInitializeComponentPattern)
                reasons.Add("WPF initializer is excluded.");

            if (scan.HasUnsupportedMethodSignature)
                reasons.Add("Method has unsupported signature.");

            if (scan.HasUnsupportedCallSignature)
                reasons.Add("Call with unsupported signature.");

            CilBody? originalBody = null;
            if (scan.HasByRefLikeLocals)
            {
                originalBody = method.Body;
                CilBody loweredBody = CloneMethodBody(method.Body!, method);
                if (!TryRewriteCompilerGeneratedByRefLikePatterns(method, loweredBody, reasons))
                {
                    if (!reasons.Contains("ByRef-like locals are not supported yet."))
                        reasons.Add("ByRef-like locals are not supported yet.");
                    return false;
                }

                method.Body = loweredBody;
            }

            try
            {
                MethodFeatureScan loweredScan = FeatureScanner.Scan(method);
                if (HasLiveByRefLikeLocals(method.Body!))
                    reasons.Add("ByRef-like locals are not supported yet.");

                foreach (var opcode in loweredScan.UnsupportedOpcodes.Distinct())
                    reasons.Add($"Unsupported opcode: {opcode}");

                if (reasons.Count > 0)
                    return false;

                // ILAnalyzer already normalizes short/long instruction forms to canonical Zen opcodes.
                methodIr = ILAnalyzer.Analyze(method);
                return true;
            }
            catch (Exception ex)
            {
                reasons.Add($"Lowering failure: {TrimReason(ex.Message)}");
                return false;
            }
            finally
            {
                if (originalBody != null)
                    method.Body = originalBody;
            }
        }

        private static bool TryRewriteCompilerGeneratedByRefLikePatterns(
            MethodDef method,
            CilBody body,
            List<string> reasons)
        {
            if (method == null)
                throw new ArgumentNullException(nameof(method));
            if (body == null)
                throw new ArgumentNullException(nameof(body));

            body.SimplifyMacros(method.Parameters);

            bool changed = false;
            changed |= RewriteInterpolatedStringHandlers(method.Module, body);
            changed |= RewriteListCollectionExpressionSpans(method.Module, body);

            if (HasLiveByRefLikeLocals(body))
            {
                if (!changed)
                    reasons.Add("ByRef-like locals are not supported yet.");
                return false;
            }

            return changed;
        }

        private static bool RewriteInterpolatedStringHandlers(ModuleDef module, CilBody body)
        {
            bool changed = false;
            for (int i = 0; i < body.Instructions.Count; i++)
            {
                if (!TryMatchInterpolatedHandler(body.Instructions, i, out InterpolatedHandlerMatch? match))
                    continue;
                if (match == null)
                    continue;

                ReplaceInstructionRange(
                    body.Instructions,
                    match.StartIndex,
                    match.EndExclusive,
                    BuildInterpolatedConcatInstructions(module, match.Segments));

                changed = true;
                i = Math.Max(match.StartIndex - 1, -1);
            }

            return changed;
        }

        private static bool RewriteListCollectionExpressionSpans(ModuleDef module, CilBody body)
        {
            bool changed = false;
            for (int i = 0; i < body.Instructions.Count; i++)
            {
                if (!TryMatchListCollectionExpression(body.Instructions, i, out CollectionExpressionMatch? match))
                    continue;
                if (match == null)
                    continue;

                ReplaceInstructionRange(
                    body.Instructions,
                    match.StartIndex,
                    match.EndExclusive,
                    BuildListCollectionExpressionInstructions(module, match));

                changed = true;
                i = Math.Max(match.StartIndex - 1, -1);
            }

            return changed;
        }

        private static bool TryMatchInterpolatedHandler(
            IList<Instruction> instructions,
            int startIndex,
            out InterpolatedHandlerMatch? match)
        {
            match = null;
            if (startIndex + 3 >= instructions.Count)
                return false;

            if (!TryGetLocal(instructions[startIndex], Code.Ldloca, out Local? handlerLocal) || handlerLocal == null)
                return false;

            if (!IsDefaultInterpolatedStringHandlerLocal(handlerLocal))
                return false;

            if (!TryGetInt32Constant(instructions[startIndex + 1], out _))
                return false;

            if (!TryGetInt32Constant(instructions[startIndex + 2], out _))
                return false;

            if (!IsHandlerMethodCall(instructions[startIndex + 3], ".ctor"))
                return false;

            var segments = new List<InterpolatedSegment>();
            int cursor = startIndex + 4;
            while (cursor < instructions.Count)
            {
                if (!TryGetLocal(instructions[cursor], Code.Ldloca, out Local? segmentLocal) || segmentLocal != handlerLocal)
                    return false;

                if (cursor + 1 < instructions.Count && IsHandlerMethodCall(instructions[cursor + 1], "ToStringAndClear"))
                {
                    match = new InterpolatedHandlerMatch
                    {
                        HandlerLocal = handlerLocal,
                        StartIndex = startIndex,
                        EndExclusive = cursor + 2
                    };

                    foreach (InterpolatedSegment existingSegment in segments)
                        match.Segments.Add(existingSegment);

                    return true;
                }

                int appendCallIndex = -1;
                for (int i = cursor + 1; i < instructions.Count; i++)
                {
                    if (!IsHandlerAppendCall(instructions[i]))
                        continue;

                    appendCallIndex = i;
                    break;
                }

                if (appendCallIndex < 0)
                    return false;

                if (!TryCreateInterpolatedSegment(instructions, cursor + 1, appendCallIndex, out InterpolatedSegment? parsedSegment)
                    || parsedSegment == null)
                    return false;

                segments.Add(parsedSegment);
                cursor = appendCallIndex + 1;
            }

            return false;
        }

        private static bool TryCreateInterpolatedSegment(
            IList<Instruction> instructions,
            int valueStartIndex,
            int appendCallIndex,
            out InterpolatedSegment? segment)
        {
            segment = null;
            if (appendCallIndex <= valueStartIndex)
                return false;

            if (instructions[appendCallIndex].Operand is not IMethod appendMethod)
                return false;

            var candidate = new InterpolatedSegment();
            candidate.ValueInstructions.AddRange(CloneInstructionRange(instructions, valueStartIndex, appendCallIndex));

            if (string.Equals(appendMethod.Name, "AppendLiteral", StringComparison.Ordinal))
            {
                segment = candidate;
                return true;
            }

            if (!TryGetAppendFormattedBoxType(appendMethod, out ITypeDefOrRef? boxType))
                return false;

            candidate.BoxType = boxType;
            segment = candidate;
            return true;
        }

        private static bool TryMatchListCollectionExpression(
            IList<Instruction> instructions,
            int startIndex,
            out CollectionExpressionMatch? match)
        {
            match = null;
            if (startIndex < 1 || startIndex + 8 >= instructions.Count)
                return false;

            if (instructions[startIndex].OpCode.Code != Code.Dup)
                return false;

            if (instructions[startIndex - 1].Operand is not IMethod listCtor || !string.Equals(listCtor.Name, ".ctor", StringComparison.Ordinal))
                return false;

            if (instructions[startIndex + 2].Operand is not IMethod setCountMethod || !IsCollectionsMarshalMethod(setCountMethod, "SetCount"))
                return false;

            if (instructions[startIndex + 3].OpCode.Code != Code.Dup)
                return false;

            if (instructions[startIndex + 4].Operand is not IMethod asSpanMethod || !IsCollectionsMarshalMethod(asSpanMethod, "AsSpan"))
                return false;

            if (!TryGetLocal(instructions[startIndex + 5], Code.Stloc, out Local? spanLocal) || spanLocal == null)
                return false;

            if (!IsSpanLocal(spanLocal))
                return false;

            if (!TryGetInt32Constant(instructions[startIndex + 6], out int zero) || zero != 0)
                return false;

            if (!TryGetLocal(instructions[startIndex + 7], Code.Stloc, out Local? indexLocal))
                return false;

            if (!TryGetSpanElementType(spanLocal.Type, out TypeSig? spanElementType) || spanElementType == null)
                return false;

            if (!IsInt32LikeType(spanElementType))
                return false;

            var elementValueInstructions = new List<List<Instruction>>();
            int cursor = startIndex + 8;
            while (cursor + 4 < instructions.Count)
            {
                if (!TryGetLocal(instructions[cursor], Code.Ldloca, out Local? currentSpanLocal) || currentSpanLocal != spanLocal)
                    break;

                if (!TryGetLocal(instructions[cursor + 1], Code.Ldloc, out Local? currentIndexLocal) || currentIndexLocal != indexLocal)
                    return false;

                if (!IsSpanIndexerCall(instructions[cursor + 2], spanElementType))
                    return false;

                int stindIndex = FindNextInstruction(instructions, cursor + 3, IsInt32Stind);
                if (stindIndex < 0)
                    return false;

                List<Instruction> valueInstructions = CloneInstructionRange(instructions, cursor + 3, stindIndex);
                if (valueInstructions.Count == 0)
                    return false;

                elementValueInstructions.Add(valueInstructions);
                cursor = stindIndex + 1;

                if (cursor + 3 >= instructions.Count)
                    break;

                if (!TryGetLocal(instructions[cursor], Code.Ldloc, out Local? incLocal) || incLocal != indexLocal)
                    break;

                if (!TryGetInt32Constant(instructions[cursor + 1], out int one) || one != 1)
                    return false;

                if (instructions[cursor + 2].OpCode.Code != Code.Add)
                    return false;

                if (!TryGetLocal(instructions[cursor + 3], Code.Stloc, out Local? storeIndexLocal) || storeIndexLocal != indexLocal)
                    return false;

                cursor += 4;
            }

            if (elementValueInstructions.Count == 0)
                return false;

            if (listCtor.DeclaringType == null)
                return false;

            match = new CollectionExpressionMatch
            {
                StartIndex = startIndex,
                EndExclusive = cursor,
                ListType = listCtor.DeclaringType,
                ElementType = spanElementType
            };

            foreach (List<Instruction> valueInstructionSet in elementValueInstructions)
                match.ElementValueInstructions.Add(valueInstructionSet);

            return true;
        }

        private static IEnumerable<Instruction> BuildInterpolatedConcatInstructions(
            ModuleDef module,
            IReadOnlyList<InterpolatedSegment> segments)
        {
            ITypeDefOrRef objectType = GetStableSystemObjectType(module) ?? GetAnchoredObjectType(module) ?? module.Import(typeof(object));
            IMethod concatMethod = GetAnchoredConcatMethod(module) ?? module.Import(StringConcatObjectArrayMethod);

            var rewritten = new List<Instruction>
            {
                OpCodes.Ldc_I4.ToInstruction(segments.Count),
                OpCodes.Newarr.ToInstruction(objectType)
            };

            for (int i = 0; i < segments.Count; i++)
            {
                rewritten.Add(OpCodes.Dup.ToInstruction());
                rewritten.Add(OpCodes.Ldc_I4.ToInstruction(i));
                rewritten.AddRange(CloneInstructions(segments[i].ValueInstructions));
                if (segments[i].BoxType != null)
                    rewritten.Add(OpCodes.Box.ToInstruction(GetStableTypeReference(module, segments[i].BoxType) ?? segments[i].BoxType));
                rewritten.Add(OpCodes.Stelem_Ref.ToInstruction());
            }

            rewritten.Add(OpCodes.Call.ToInstruction(concatMethod));
            return rewritten;
        }

        private static IEnumerable<Instruction> BuildListCollectionExpressionInstructions(
            ModuleDef module,
            CollectionExpressionMatch match)
        {
            var rewritten = new List<Instruction>();
            IMethod addMethod = GetAnchoredListAddMethod(module) ?? new MemberRefUser(
                module,
                "Add",
                MethodSig.CreateInstance(module.CorLibTypes.Void, match.ElementType),
                match.ListType);

            foreach (List<Instruction> valueInstructions in match.ElementValueInstructions)
            {
                rewritten.Add(OpCodes.Dup.ToInstruction());
                rewritten.AddRange(CloneInstructions(valueInstructions));
                rewritten.Add(OpCodes.Callvirt.ToInstruction(addMethod));
            }

            return rewritten;
        }

        private static bool TryGetAppendFormattedBoxType(IMethod appendMethod, out ITypeDefOrRef? boxType)
        {
            boxType = null;
            TypeSig? valueType = null;

            if (appendMethod is MethodSpec methodSpec && methodSpec.GenericInstMethodSig != null && methodSpec.GenericInstMethodSig.GenericArguments.Count > 0)
                valueType = methodSpec.GenericInstMethodSig.GenericArguments[0];
            else if (appendMethod.MethodSig != null && appendMethod.MethodSig.Params.Count > 0)
                valueType = appendMethod.MethodSig.Params[0];

            if (valueType == null)
                return false;

            TypeSig normalized = valueType.RemovePinnedAndModifiers();
            ElementType elementType = normalized.GetElementType();
            if (elementType is ElementType.String or ElementType.Class or ElementType.Object or ElementType.Array or ElementType.SZArray)
                return true;

            boxType = normalized.ToTypeDefOrRef();
            return boxType != null;
        }

        private static ITypeDefOrRef? GetAnchoredObjectType(ModuleDef module)
        {
            return GetAnchorInstructionOperand<ITypeDefOrRef>(module, 0);
        }

        private static ITypeDefOrRef? GetStableSystemObjectType(ModuleDef module)
        {
            return module
                .GetTypeRefs()
                .FirstOrDefault(typeRef => string.Equals(typeRef.FullName, "System.Object", StringComparison.Ordinal));
        }

        private static ITypeDefOrRef? GetStableTypeReference(ModuleDef module, ITypeDefOrRef? candidate)
        {
            if (candidate == null)
                return null;

            TypeDef? typeDef = module
                .GetTypes()
                .FirstOrDefault(type => string.Equals(type.FullName, candidate.FullName, StringComparison.Ordinal));
            if (typeDef != null)
                return typeDef;

            TypeRef? typeRef = module
                .GetTypeRefs()
                .FirstOrDefault(type => string.Equals(type.FullName, candidate.FullName, StringComparison.Ordinal));
            if (typeRef != null)
                return typeRef;

            return null;
        }

        private static IMethod? GetAnchoredConcatMethod(ModuleDef module)
        {
            return GetAnchorInstructionOperand<IMethod>(module, 2);
        }

        private static IMethod? GetAnchoredListAddMethod(ModuleDef module)
        {
            return GetAnchorInstructionOperand<IMethod>(module, 4);
        }

        private static T? GetAnchorInstructionOperand<T>(ModuleDef module, int instructionIndex)
            where T : class
        {
            MethodDef? anchorMethod = module.GlobalType?.Methods.FirstOrDefault(m =>
                string.Equals(m.Name, CanonicalLoweringAnchorName, StringComparison.Ordinal));
            if (anchorMethod?.Body == null || instructionIndex < 0 || instructionIndex >= anchorMethod.Body.Instructions.Count)
                return null;

            return anchorMethod.Body.Instructions[instructionIndex].Operand as T;
        }

        private static bool HasLiveByRefLikeLocals(CilBody body)
        {
            var referencedLocals = new HashSet<Local>();
            foreach (Instruction instruction in body.Instructions)
            {
                if (instruction.Operand is Local local)
                    referencedLocals.Add(local);
            }

            foreach (Local local in body.Variables)
            {
                if (referencedLocals.Contains(local) && IsByRefLikeTypeSig(local.Type))
                    return true;
            }

            return false;
        }

        private static bool IsByRefLikeTypeSig(TypeSig? typeSig)
        {
            if (typeSig == null)
                return false;

            TypeSig normalized = typeSig.RemovePinnedAndModifiers();
            if (normalized.GetElementType() == ElementType.ByRef)
                return true;

            ITypeDefOrRef? typeRef = normalized.ToTypeDefOrRef();
            if (typeRef == null)
                return false;

            string fullName = typeRef.FullName ?? string.Empty;
            return fullName.StartsWith("System.Span`1", StringComparison.Ordinal)
                || fullName.StartsWith("System.ReadOnlySpan`1", StringComparison.Ordinal)
                || fullName.StartsWith("System.Runtime.CompilerServices.DefaultInterpolatedStringHandler", StringComparison.Ordinal);
        }

        private static bool IsDefaultInterpolatedStringHandlerLocal(Local local)
        {
            return local?.Type != null
                && local.Type.RemovePinnedAndModifiers().ToTypeDefOrRef()?.FullName?.StartsWith(
                    "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler",
                    StringComparison.Ordinal) == true;
        }

        private static bool IsSpanLocal(Local local)
        {
            return local?.Type != null
                && local.Type.RemovePinnedAndModifiers().ToTypeDefOrRef()?.FullName?.StartsWith(
                    "System.Span`1",
                    StringComparison.Ordinal) == true;
        }

        private static bool TryGetSpanElementType(TypeSig spanType, out TypeSig? elementType)
        {
            elementType = null;
            if (spanType.RemovePinnedAndModifiers() is not GenericInstSig genericInst || genericInst.GenericArguments.Count != 1)
                return false;

            elementType = genericInst.GenericArguments[0];
            return true;
        }

        private static bool IsInt32LikeType(TypeSig typeSig)
        {
            ElementType elementType = typeSig.RemovePinnedAndModifiers().GetElementType();
            return elementType is ElementType.I4 or ElementType.U4 or ElementType.I2 or ElementType.U2 or ElementType.I1 or ElementType.U1 or ElementType.Boolean;
        }

        private static bool IsInt32Stind(Instruction instruction)
        {
            return instruction.OpCode.Code == Code.Stind_I4;
        }

        private static bool IsSpanIndexerCall(Instruction instruction, TypeSig elementType)
        {
            if (instruction.OpCode.Code is not Code.Call and not Code.Callvirt)
                return false;

            if (instruction.Operand is not IMethod method || !string.Equals(method.Name, "get_Item", StringComparison.Ordinal))
                return false;

            string declaringTypeName = method.DeclaringType?.FullName ?? string.Empty;
            if (!declaringTypeName.StartsWith("System.Span`1", StringComparison.Ordinal))
                return false;

            TypeSig? retType = method.MethodSig?.RetType;
            if (retType == null)
                return false;

            if (retType is not ByRefSig byRefRet)
            {
                TypeSig normalized = retType.RemovePinnedAndModifiers();
                if (normalized is not ByRefSig normalizedByRef)
                    return false;

                byRefRet = normalizedByRef;
            }

            TypeSig returnedElementType = byRefRet.Next.RemovePinnedAndModifiers();
            if (returnedElementType is GenericVar or GenericMVar)
                return true;

            return string.Equals(
                returnedElementType.FullName,
                elementType.RemovePinnedAndModifiers().FullName,
                StringComparison.Ordinal);
        }

        private static bool IsCollectionsMarshalMethod(IMethod method, string methodName)
        {
            return string.Equals(method.Name, methodName, StringComparison.Ordinal)
                && string.Equals(
                    method.DeclaringType?.FullName,
                    "System.Runtime.InteropServices.CollectionsMarshal",
                    StringComparison.Ordinal);
        }

        private static bool IsHandlerMethodCall(Instruction instruction, string methodName)
        {
            if (instruction.OpCode.Code is not Code.Call and not Code.Callvirt)
                return false;

            if (instruction.Operand is not IMethod method || !string.Equals(method.Name, methodName, StringComparison.Ordinal))
                return false;

            string declaringTypeName = method.DeclaringType?.FullName ?? string.Empty;
            return declaringTypeName.StartsWith("System.Runtime.CompilerServices.DefaultInterpolatedStringHandler", StringComparison.Ordinal);
        }

        private static bool IsHandlerAppendCall(Instruction instruction)
        {
            if (instruction.Operand is not IMethod method)
                return false;

            return IsHandlerMethodCall(instruction, "AppendFormatted")
                || IsHandlerMethodCall(instruction, "AppendLiteral");
        }

        private static int FindNextInstruction(IList<Instruction> instructions, int startIndex, Func<Instruction, bool> predicate)
        {
            for (int i = startIndex; i < instructions.Count; i++)
            {
                if (predicate(instructions[i]))
                    return i;
            }

            return -1;
        }

        private static bool TryGetLocal(Instruction instruction, Code canonicalCode, out Local? local)
        {
            local = instruction.Operand as Local;
            if (local == null)
                return false;

            return canonicalCode switch
            {
                Code.Ldloc => instruction.OpCode.Code == Code.Ldloc,
                Code.Stloc => instruction.OpCode.Code == Code.Stloc,
                Code.Ldloca => instruction.OpCode.Code == Code.Ldloca,
                _ => false
            };
        }

        private static bool TryGetInt32Constant(Instruction instruction, out int value)
        {
            switch (instruction.OpCode.Code)
            {
                case Code.Ldc_I4:
                case Code.Ldc_I4_S:
                case Code.Ldc_I4_0:
                case Code.Ldc_I4_1:
                case Code.Ldc_I4_2:
                case Code.Ldc_I4_3:
                case Code.Ldc_I4_4:
                case Code.Ldc_I4_5:
                case Code.Ldc_I4_6:
                case Code.Ldc_I4_7:
                case Code.Ldc_I4_8:
                case Code.Ldc_I4_M1:
                    value = instruction.GetLdcI4Value();
                    return true;
                default:
                    value = 0;
                    return false;
            }
        }

        private static List<Instruction> CloneInstructionRange(IList<Instruction> instructions, int startInclusive, int endExclusive)
        {
            var cloned = new List<Instruction>(Math.Max(0, endExclusive - startInclusive));
            for (int i = startInclusive; i < endExclusive; i++)
                cloned.Add(CloneInstruction(instructions[i]));
            return cloned;
        }

        private static IEnumerable<Instruction> CloneInstructions(IEnumerable<Instruction> instructions)
        {
            foreach (Instruction instruction in instructions)
                yield return CloneInstruction(instruction);
        }

        private static Instruction CloneInstruction(Instruction source)
        {
            return new Instruction(source.OpCode, source.Operand);
        }

        private static void ReplaceInstructionRange(
            IList<Instruction> instructions,
            int startIndex,
            int endExclusive,
            IEnumerable<Instruction> replacement)
        {
            int count = endExclusive - startIndex;
            for (int i = 0; i < count; i++)
                instructions.RemoveAt(startIndex);

            int insertIndex = startIndex;
            foreach (Instruction instruction in replacement)
                instructions.Insert(insertIndex++, instruction);
        }

        private static CilBody CloneMethodBody(CilBody sourceBody, MethodDef targetMethod)
        {
            var clonedBody = new CilBody
            {
                InitLocals = sourceBody.InitLocals,
                MaxStack = sourceBody.MaxStack,
                KeepOldMaxStack = sourceBody.KeepOldMaxStack
            };

            var localMap = new Dictionary<Local, Local>();
            foreach (Local local in sourceBody.Variables)
            {
                var clonedLocal = new Local(local.Type);
                clonedBody.Variables.Add(clonedLocal);
                localMap[local] = clonedLocal;
            }

            var instructionMap = new Dictionary<Instruction, Instruction>();
            foreach (Instruction instruction in sourceBody.Instructions)
            {
                object? operand = instruction.Operand switch
                {
                    Local local => localMap[local],
                    Parameter parameter => targetMethod.Parameters[parameter.Index],
                    Instruction => null,
                    Instruction[] => null,
                    _ => instruction.Operand
                };

                var clonedInstruction = new Instruction(instruction.OpCode, operand);
                clonedBody.Instructions.Add(clonedInstruction);
                instructionMap[instruction] = clonedInstruction;
            }

            foreach (Instruction instruction in sourceBody.Instructions)
            {
                Instruction clonedInstruction = instructionMap[instruction];
                if (instruction.Operand is Instruction target)
                {
                    clonedInstruction.Operand = instructionMap[target];
                }
                else if (instruction.Operand is Instruction[] targets)
                {
                    var clonedTargets = new Instruction[targets.Length];
                    for (int i = 0; i < targets.Length; i++)
                        clonedTargets[i] = instructionMap[targets[i]];
                    clonedInstruction.Operand = clonedTargets;
                }
            }

            foreach (ExceptionHandler exceptionHandler in sourceBody.ExceptionHandlers)
            {
                var clonedEh = new ExceptionHandler(exceptionHandler.HandlerType)
                {
                    TryStart = instructionMap[exceptionHandler.TryStart],
                    TryEnd = exceptionHandler.TryEnd == null ? null : instructionMap[exceptionHandler.TryEnd],
                    HandlerStart = instructionMap[exceptionHandler.HandlerStart],
                    HandlerEnd = exceptionHandler.HandlerEnd == null ? null : instructionMap[exceptionHandler.HandlerEnd],
                    FilterStart = exceptionHandler.FilterStart == null ? null : instructionMap[exceptionHandler.FilterStart],
                    CatchType = exceptionHandler.CatchType
                };
                clonedBody.ExceptionHandlers.Add(clonedEh);
            }

            clonedBody.SimplifyMacros(targetMethod.Parameters);
            return clonedBody;
        }

        private static string TrimReason(string reason)
        {
            if (string.IsNullOrWhiteSpace(reason))
                return "unknown";

            const int maxLen = 200;
            return reason.Length <= maxLen ? reason : reason.Substring(0, maxLen) + "...";
        }
    }
}
