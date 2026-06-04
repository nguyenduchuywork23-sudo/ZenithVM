using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace ZenithVM.Virtualization
{
    public sealed class MethodFeatureScan
    {
        public bool HasByRef { get; set; }
        public bool HasExceptionHandlers { get; set; }
        public bool HasGenericContext { get; set; }
        public bool HasPointer { get; set; }
        public bool HasMethodSpec { get; set; }
        public bool HasPrefixes { get; set; }
        public bool HasAddressOps { get; set; }
        public bool HasIndirectMemoryOps { get; set; }
        public bool HasByRefLikeLocals { get; set; }
        public bool HasInitializeComponentPattern { get; set; }
        public bool HasUnsupportedMethodSignature { get; set; }
        public bool HasUnsupportedCallSignature { get; set; }
        public List<Code> UnsupportedOpcodes { get; } = new List<Code>();
        public List<Code> NotableOpcodes { get; } = new List<Code>();
        public List<string> DelegateSignals { get; } = new List<string>();
        public List<string> NotableCallTargets { get; } = new List<string>();
    }

    public static class FeatureScanner
    {
        public static MethodFeatureScan Scan(MethodDef method)
        {
            if (method == null)
                throw new ArgumentNullException(nameof(method));

            var scan = new MethodFeatureScan
            {
                HasExceptionHandlers = method.Body?.HasExceptionHandlers ?? false,
                HasGenericContext = method.HasGenericParameters || method.DeclaringType.HasGenericParameters,
                HasInitializeComponentPattern = method.FullName.Contains("InitializeComponent", StringComparison.Ordinal),
                HasByRef = method.Parameters.Any(p => p.Type != null && IsByRefTypeSig(p.Type)) || IsByRefTypeSig(method.ReturnType),
                HasPointer = method.Parameters.Any(p => p.Type != null && IsPointerLikeTypeSig(p.Type)) || IsPointerLikeTypeSig(method.ReturnType),
                HasUnsupportedMethodSignature =
                    method.Parameters.Any(p => p.Type != null && IsUnsupportedMethodSignatureTypeSig(p.Type))
                    || IsUnsupportedMethodSignatureTypeSig(method.ReturnType)
            };

            if (!method.HasBody)
                return scan;

            scan.HasByRefLikeLocals = method.Body!.Variables.Any(v => v.Type != null && IsByRefLikeTypeSig(v.Type));

            var notableOpcodes = new SortedSet<Code>();
            var unsupportedOpcodes = new SortedSet<Code>();
            var delegateSignals = new SortedSet<string>(StringComparer.Ordinal);
            var notableCallTargets = new SortedSet<string>(StringComparer.Ordinal);
            foreach (Instruction instr in method.Body!.Instructions)
            {
                Code code = instr.OpCode.Code;

                if (instr.OpCode.OpCodeType == OpCodeType.Prefix)
                {
                    scan.HasPrefixes = true;
                    notableOpcodes.Add(code);
                }

                if (IsAddressOpcode(code))
                {
                    scan.HasAddressOps = true;
                    notableOpcodes.Add(code);
                }

                if (IsIndirectMemoryOpcode(code))
                {
                    scan.HasIndirectMemoryOps = true;
                    notableOpcodes.Add(code);
                }

                if (IsNotableOpcode(code))
                    notableOpcodes.Add(code);

                if (code is Code.Call or Code.Callvirt or Code.Newobj)
                {
                    if (instr.Operand is MethodSpec)
                    {
                        scan.HasMethodSpec = true;
                        scan.HasGenericContext = true;
                    }

                    if (instr.Operand is IMethod calledMethod && calledMethod.MethodSig != null)
                    {
                        AddDelegateSignals(code, calledMethod, delegateSignals, notableCallTargets);

                        if (calledMethod.MethodSig.Params.Any(IsByRefTypeSig) || IsByRefTypeSig(calledMethod.MethodSig.RetType))
                            scan.HasByRef = true;

                        if (calledMethod.MethodSig.Params.Any(IsPointerLikeTypeSig) || IsPointerLikeTypeSig(calledMethod.MethodSig.RetType))
                            scan.HasPointer = true;

                        if (calledMethod.MethodSig.Params.Any(IsUnsupportedCallParameterTypeSig) || IsUnsupportedCallReturnTypeSig(calledMethod.MethodSig.RetType))
                            scan.HasUnsupportedCallSignature = true;
                    }
                }

                if (!ILAnalyzer.IsSupportedOpcode(code))
                    unsupportedOpcodes.Add(code);
            }

            scan.NotableOpcodes.AddRange(notableOpcodes);
            scan.UnsupportedOpcodes.AddRange(unsupportedOpcodes);
            scan.DelegateSignals.AddRange(delegateSignals);
            scan.NotableCallTargets.AddRange(notableCallTargets);
            return scan;
        }

        private static void AddDelegateSignals(Code code, IMethod calledMethod, ISet<string> delegateSignals, ISet<string> notableCallTargets)
        {
            string declaringTypeName = calledMethod.DeclaringType?.FullName ?? string.Empty;
            string methodName = calledMethod.Name.String;
            string callTarget = BuildCallTargetName(calledMethod);

            if (string.Equals(declaringTypeName, "System.Delegate", StringComparison.Ordinal))
            {
                switch (methodName)
                {
                    case "Combine":
                        delegateSignals.Add("delegate_combine");
                        notableCallTargets.Add(callTarget);
                        break;
                    case "Remove":
                        delegateSignals.Add("delegate_remove");
                        notableCallTargets.Add(callTarget);
                        break;
                    case "CreateDelegate":
                        delegateSignals.Add("delegate_create");
                        notableCallTargets.Add(callTarget);
                        break;
                }
            }

            if (string.Equals(methodName, "CreateDelegate", StringComparison.Ordinal)
                && (string.Equals(declaringTypeName, "System.Reflection.MethodInfo", StringComparison.Ordinal)
                    || string.Equals(declaringTypeName, "System.Reflection.MethodBase", StringComparison.Ordinal)))
            {
                delegateSignals.Add("methodinfo_create_delegate");
                notableCallTargets.Add(callTarget);
            }

            if (calledMethod is MemberRef memberRef
                && memberRef.DeclaringType?.FullName is string ownerName
                && (ownerName.Contains("<>c", StringComparison.Ordinal)
                    || ownerName.Contains("<>c__DisplayClass", StringComparison.Ordinal)
                    || ownerName.Contains("DisplayClass", StringComparison.Ordinal)))
            {
                delegateSignals.Add("compiler_generated_owner");
                notableCallTargets.Add(callTarget);
            }
        }

        private static string BuildCallTargetName(IMethod calledMethod)
        {
            string declaringTypeName = calledMethod.DeclaringType?.FullName ?? "<global>";
            return declaringTypeName + "::" + calledMethod.Name.String;
        }

        private static bool IsUnsupportedMethodSignatureTypeSig(TypeSig? typeSig)
        {
            if (typeSig == null)
                return false;

            ElementType elementType = typeSig.RemovePinnedAndModifiers().GetElementType();
            return elementType is ElementType.FnPtr;
        }

        private static bool IsUnsupportedCallParameterTypeSig(TypeSig? typeSig)
        {
            if (typeSig == null)
                return false;

            ElementType elementType = typeSig.RemovePinnedAndModifiers().GetElementType();
            return elementType is ElementType.FnPtr;
        }

        private static bool IsUnsupportedCallReturnTypeSig(TypeSig? typeSig)
        {
            if (typeSig == null)
                return false;

            ElementType elementType = typeSig.RemovePinnedAndModifiers().GetElementType();
            return elementType is ElementType.FnPtr;
        }

        private static bool IsByRefTypeSig(TypeSig? typeSig)
        {
            if (typeSig == null)
                return false;

            return typeSig.RemovePinnedAndModifiers().GetElementType() == ElementType.ByRef;
        }

        private static bool IsPointerLikeTypeSig(TypeSig? typeSig)
        {
            if (typeSig == null)
                return false;

            ElementType elementType = typeSig.RemovePinnedAndModifiers().GetElementType();
            return elementType is ElementType.Ptr or ElementType.FnPtr or ElementType.TypedByRef;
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

            TypeDef? resolved = typeRef.ResolveTypeDef();
            if (resolved != null)
            {
                foreach (var attr in resolved.CustomAttributes)
                {
                    string? fullName = attr.AttributeType?.FullName;
                    if (string.Equals(fullName, "System.Runtime.CompilerServices.IsByRefLikeAttribute", StringComparison.Ordinal))
                        return true;
                }
            }

            string fullNameCandidate = typeRef.FullName ?? string.Empty;
            if (fullNameCandidate.StartsWith("System.Span`1", StringComparison.Ordinal)
                || fullNameCandidate.StartsWith("System.ReadOnlySpan`1", StringComparison.Ordinal)
                || fullNameCandidate.StartsWith("System.Runtime.CompilerServices.DefaultInterpolatedStringHandler", StringComparison.Ordinal))
            {
                return true;
            }

            return false;
        }

        private static bool IsAddressOpcode(Code code)
        {
            return code is Code.Ldarga or Code.Ldarga_S or Code.Ldloca or Code.Ldloca_S or Code.Ldflda or Code.Ldelema;
        }

        private static bool IsIndirectMemoryOpcode(Code code)
        {
            return code is
                Code.Ldind_I or Code.Ldind_I4 or Code.Ldind_U1 or Code.Ldind_U2 or Code.Ldind_U4 or Code.Ldind_I8
                or Code.Stind_I or Code.Stind_I1 or Code.Stind_I2 or Code.Stind_I4 or Code.Stind_I8
                or Code.Ldobj or Code.Stobj or Code.Initobj;
        }

        private static bool IsNotableOpcode(Code code)
        {
            return code is
                Code.Call or Code.Callvirt or Code.Newobj
                or Code.Throw or Code.Rethrow or Code.Leave or Code.Leave_S or Code.Endfinally
                or Code.Switch or Code.Constrained or Code.Sizeof or Code.Ldftn or Code.Ldvirtftn
                or Code.Ldfld or Code.Stfld or Code.Ldsfld or Code.Stsfld
                or Code.Ldelem or Code.Ldelem_Ref or Code.Ldelema or Code.Stelem or Code.Stelem_Ref
                or Code.Box or Code.Unbox_Any or Code.Castclass or Code.Isinst;
        }
    }
}
