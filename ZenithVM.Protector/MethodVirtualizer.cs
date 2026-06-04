using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using ZenithVM.Protector.Pipeline;
using ZenithVM.Virtualization;
using ZenithVM.Virtualization.AST;
using ZenithVM.Virtualization.Passes;
using ZenithVM.VM;

namespace ZenithVM.Protector
{
    public enum MethodOutcome
    {
        PolicyExcluded = 0,
        StrictVirtualized = 1,
        FallbackWrapped = 2,
        Skipped = 3
    }

    public sealed class MethodFeatureProfile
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
        public List<string> UnsupportedOpcodes { get; } = new List<string>();
        public List<string> NotableOpcodes { get; } = new List<string>();
        public List<string> DelegateSignals { get; } = new List<string>();
        public List<string> NotableCallTargets { get; } = new List<string>();

        public string BuildFeatureFlags()
        {
            var flags = new List<string>();
            if (HasByRef)
                flags.Add("has_byref");
            if (HasExceptionHandlers)
                flags.Add("has_eh");
            if (HasGenericContext)
                flags.Add("has_generic_ctx");
            if (HasPointer)
                flags.Add("has_pointer");
            if (HasMethodSpec)
                flags.Add("has_methodspec");
            if (HasPrefixes)
                flags.Add("has_prefixes");
            if (HasAddressOps)
                flags.Add("has_address_ops");
            if (HasIndirectMemoryOps)
                flags.Add("has_indirect_mem_ops");
            if (HasByRefLikeLocals)
                flags.Add("has_byreflike_locals");
            if (HasUnsupportedMethodSignature)
                flags.Add("has_unsupported_method_sig");
            if (HasUnsupportedCallSignature)
                flags.Add("has_unsupported_call_sig");
            if (UnsupportedOpcodes.Count > 0)
                flags.Add("has_unsupported_opcode");
            if (DelegateSignals.Count > 0)
                flags.Add("has_delegate_patterns");
            if (HasInitializeComponentPattern)
                flags.Add("is_initializecomponent");

            return flags.Count == 0 ? "none" : string.Join(';', flags);
        }
    }

    public sealed class MethodVirtualizationRecord
    {
        public MethodVirtualizationRecord(string methodFullName)
        {
            MethodFullName = methodFullName;
        }

        public string MethodFullName { get; }
        public bool IsCandidate { get; set; }
        public MethodOutcome Outcome { get; set; }
        public string PolicyExclusionReason { get; set; } = string.Empty;
        public string FirstBlockingReason { get; set; } = string.Empty;
        public string LocalLayoutField { get; set; } = string.Empty;
        public List<string> BlockingReasons { get; } = new List<string>();
        public MethodFeatureProfile FeatureProfile { get; set; } = new MethodFeatureProfile();
    }

    internal sealed class LoweringPlan
    {
        private readonly List<string> _blockingReasons = new List<string>();

        public IReadOnlyList<string> BlockingReasons => _blockingReasons;
        public bool CanEmitStrictVm => _blockingReasons.Count == 0;
        public string FirstBlockingReason => _blockingReasons.Count == 0 ? string.Empty : _blockingReasons[0];

        public void AddBlockingReason(string reason)
        {
            if (string.IsNullOrWhiteSpace(reason))
                return;

            if (_blockingReasons.Contains(reason, StringComparer.Ordinal))
                return;

            _blockingReasons.Add(reason);
        }
    }

    public sealed class VirtualizationReport
    {
        public bool FallbackEnabled { get; set; }
        public int TotalMethodCount { get; set; }
        public int MethodsWithBodyCount { get; set; }
        public int PolicyExcludedCount { get; set; }
        public int CandidateCount { get; set; }
        public int StrictVmCount { get; set; }
        public int FallbackWrappedCount { get; set; }
        public int UniqueLocalLayoutCount { get; set; }
        public int SharedLocalLayoutMethodCount { get; set; }
        public int StrictWrapperShapeViolationCount { get; set; }
        public int ProtectedCount => StrictVmCount + FallbackWrappedCount;
        public Dictionary<string, int> PolicyExclusionCounts { get; } = new Dictionary<string, int>(StringComparer.Ordinal);
        public Dictionary<string, int> FeatureBlockerCounts { get; } = new Dictionary<string, int>(StringComparer.Ordinal);
        public List<string> SkippedMethods { get; } = new List<string>();
        public Dictionary<string, int> SkipReasonCounts { get; } = new Dictionary<string, int>(StringComparer.Ordinal);
        public List<string> StrictWrapperShapeViolations { get; } = new List<string>();
        public List<MethodVirtualizationRecord> MethodResults { get; } = new List<MethodVirtualizationRecord>();
        public int SkippedCount => SkippedMethods.Count;

        public void WriteMethodReportCsv(string outputPath)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? ".");
            using var writer = new StreamWriter(outputPath, false, new UTF8Encoding(false));
            writer.WriteLine("MethodFullName,Candidate,Outcome,PolicyExclusionReason,FirstBlockingReason,LocalLayoutField,FeatureFlags,HasByRef,HasEH,HasGenericCtx,HasPointer,HasMethodSpec,HasPrefixes,HasByRefLikeLocals,NotableOpcodes,DelegateSignals,NotableCallTargets,BlockingReasons");

            foreach (MethodVirtualizationRecord result in MethodResults)
            {
                MethodFeatureProfile profile = result.FeatureProfile ?? new MethodFeatureProfile();
                writer.WriteLine(string.Join(",",
                    Csv(result.MethodFullName),
                    result.IsCandidate ? "1" : "0",
                    Csv(ToOutcomeText(result.Outcome)),
                    Csv(result.PolicyExclusionReason),
                    Csv(result.FirstBlockingReason),
                    Csv(result.LocalLayoutField),
                    Csv(profile.BuildFeatureFlags()),
                    profile.HasByRef ? "1" : "0",
                    profile.HasExceptionHandlers ? "1" : "0",
                    profile.HasGenericContext ? "1" : "0",
                    profile.HasPointer ? "1" : "0",
                    profile.HasMethodSpec ? "1" : "0",
                    profile.HasPrefixes ? "1" : "0",
                    profile.HasByRefLikeLocals ? "1" : "0",
                    Csv(string.Join(';', profile.NotableOpcodes)),
                    Csv(string.Join(';', profile.DelegateSignals)),
                    Csv(string.Join(';', profile.NotableCallTargets)),
                    Csv(string.Join(" | ", result.BlockingReasons))));
            }
        }

        private static string ToOutcomeText(MethodOutcome outcome)
        {
            return outcome switch
            {
                MethodOutcome.PolicyExcluded => "policy-excluded",
                MethodOutcome.StrictVirtualized => "strict-virtualized",
                MethodOutcome.FallbackWrapped => "fallback-wrapped",
                MethodOutcome.Skipped => "skipped",
                _ => "unknown"
            };
        }

        private static string Csv(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;

            string escaped = value.Replace("\"", "\"\"", StringComparison.Ordinal);
            if (escaped.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
                return "\"" + escaped + "\"";

            return escaped;
        }

        public void WriteMethodReportJson(string outputPath)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? ".");
            object payload = BuildMethodReportPayload();
            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
            {
                WriteIndented = true
            });
            File.WriteAllText(outputPath, json, new UTF8Encoding(false));
        }

        public void WriteVmSummaryJson(string outputPath)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? ".");
            var payload = new
            {
                generatedUtc = DateTime.UtcNow,
                fallbackEnabled = FallbackEnabled,
                totalMethodCount = TotalMethodCount,
                methodsWithBodyCount = MethodsWithBodyCount,
                policyExcludedCount = PolicyExcludedCount,
                candidateCount = CandidateCount,
                strictVmCount = StrictVmCount,
                fallbackWrappedCount = FallbackWrappedCount,
                uniqueLocalLayoutCount = UniqueLocalLayoutCount,
                sharedLocalLayoutMethodCount = SharedLocalLayoutMethodCount,
                strictWrapperShapeViolationCount = StrictWrapperShapeViolationCount,
                skippedCount = SkippedCount,
                protectedCount = ProtectedCount,
                policyExclusionCounts = PolicyExclusionCounts,
                featureBlockerCounts = FeatureBlockerCounts,
                skipReasonCounts = SkipReasonCounts,
                strictWrapperShapeViolations = StrictWrapperShapeViolations
            };

            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
            {
                WriteIndented = true
            });
            File.WriteAllText(outputPath, json, new UTF8Encoding(false));
        }

        public void WriteSkippedMethodsJson(string outputPath)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? ".");
            var skippedMethods = MethodResults
                .Where(r => r.Outcome == MethodOutcome.Skipped)
                .Select(BuildMethodItemPayload)
                .ToList();

            var payload = new
            {
                generatedUtc = DateTime.UtcNow,
                count = skippedMethods.Count,
                methods = skippedMethods
            };

            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
            {
                WriteIndented = true
            });
            File.WriteAllText(outputPath, json, new UTF8Encoding(false));
        }

        public void WriteFallbackMethodsJson(string outputPath)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? ".");
            var fallbackMethods = MethodResults
                .Where(r => r.Outcome == MethodOutcome.FallbackWrapped)
                .Select(BuildMethodItemPayload)
                .ToList();

            var payload = new
            {
                generatedUtc = DateTime.UtcNow,
                count = fallbackMethods.Count,
                methods = fallbackMethods
            };

            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
            {
                WriteIndented = true
            });
            File.WriteAllText(outputPath, json, new UTF8Encoding(false));
        }

        private object BuildMethodReportPayload()
        {
            return new
            {
                generatedUtc = DateTime.UtcNow,
                fallbackEnabled = FallbackEnabled,
                totalMethodCount = TotalMethodCount,
                methodsWithBodyCount = MethodsWithBodyCount,
                policyExcludedCount = PolicyExcludedCount,
                candidateCount = CandidateCount,
                strictVmCount = StrictVmCount,
                fallbackWrappedCount = FallbackWrappedCount,
                uniqueLocalLayoutCount = UniqueLocalLayoutCount,
                sharedLocalLayoutMethodCount = SharedLocalLayoutMethodCount,
                strictWrapperShapeViolationCount = StrictWrapperShapeViolationCount,
                skippedCount = SkippedCount,
                protectedCount = ProtectedCount,
                policyExclusionCounts = PolicyExclusionCounts,
                featureBlockerCounts = FeatureBlockerCounts,
                skipReasonCounts = SkipReasonCounts,
                strictWrapperShapeViolations = StrictWrapperShapeViolations,
                methods = MethodResults.Select(BuildMethodItemPayload).ToList()
            };
        }

        private object BuildMethodItemPayload(MethodVirtualizationRecord result)
        {
            MethodFeatureProfile profile = result.FeatureProfile ?? new MethodFeatureProfile();
            return new
            {
                methodFullName = result.MethodFullName,
                candidate = result.IsCandidate,
                outcome = ToOutcomeText(result.Outcome),
                policyExclusionReason = result.PolicyExclusionReason,
                firstBlockingReason = result.FirstBlockingReason,
                localLayoutField = result.LocalLayoutField,
                blockingReasons = result.BlockingReasons,
                featureFlags = profile.BuildFeatureFlags(),
                hasByRef = profile.HasByRef,
                hasExceptionHandlers = profile.HasExceptionHandlers,
                hasGenericContext = profile.HasGenericContext,
                hasPointer = profile.HasPointer,
                hasMethodSpec = profile.HasMethodSpec,
                hasPrefixes = profile.HasPrefixes,
                hasAddressOps = profile.HasAddressOps,
                hasIndirectMemoryOps = profile.HasIndirectMemoryOps,
                hasByRefLikeLocals = profile.HasByRefLikeLocals,
                hasUnsupportedMethodSignature = profile.HasUnsupportedMethodSignature,
                hasUnsupportedCallSignature = profile.HasUnsupportedCallSignature,
                notableOpcodes = profile.NotableOpcodes,
                delegateSignals = profile.DelegateSignals,
                notableCallTargets = profile.NotableCallTargets,
                unsupportedOpcodes = profile.UnsupportedOpcodes
            };
        }
    }

    public class MethodVirtualizer
    {
        private const string BackupMethodPrefix = "__zenith_orig_";
        private const string LocalLayoutHolderTypeName = "__ZenithLocalLayouts";
        private const string LocalLayoutFieldPrefix = "__layout_";
        private const string BytecodeHolderTypeName = "__ZenithBytecodeManifest";
        private const string BytecodeFieldPrefix = "__bytecode_";
        private const string SeedFieldPrefix = "__seed_";
        private readonly ModuleDefMD _module;
        private readonly IMethod _invokeMethodWithLocalTypes;
        private readonly IMethod _getTypeFromHandleMethod;
        private readonly ITypeDefOrRef _intptrTypeRef;
        private readonly bool _enableFallback;
        private readonly Dictionary<string, LocalLayoutEntry> _localLayouts = new Dictionary<string, LocalLayoutEntry>(StringComparer.Ordinal);
        private readonly List<BytecodeEntry> _bytecodeEntries = new List<BytecodeEntry>();
        private TypeDef? _localLayoutHolderType;
        private MethodDef? _localLayoutHolderCctor;
        private TypeDef? _bytecodeHolderType;
        private MethodDef? _bytecodeHolderCctor;

        private sealed class LocalLayoutEntry
        {
            public LocalLayoutEntry(string key, FieldDef field, IReadOnlyList<TypeSig> types)
            {
                Key = key;
                Field = field;
                Types = types;
            }

            public string Key { get; }
            public FieldDef Field { get; }
            public IReadOnlyList<TypeSig> Types { get; }
            public int UsageCount { get; set; }
        }

        private sealed class BytecodeEntry
        {
            public BytecodeEntry(FieldDef bytecodeField, FieldDef seedField, byte[] bytecode, uint seed)
            {
                BytecodeField = bytecodeField;
                SeedField = seedField;
                Bytecode = bytecode;
                Seed = seed;
            }

            public FieldDef BytecodeField { get; }
            public FieldDef SeedField { get; }
            public byte[] Bytecode { get; }
            public uint Seed { get; }
        }

        private sealed class StrictWrapperValidationException : InvalidOperationException
        {
            public StrictWrapperValidationException(string message)
                : base(message)
            {
            }
        }

        public MethodVirtualizer(ModuleDefMD module, bool enableFallback = true)
        {
            _module = module;
            _enableFallback = enableFallback;

            EnsureCanonicalLoweringMetadataAnchors(module);
            _invokeMethodWithLocalTypes = BuildVmEntryInvokeWithLocalTypesRef(module);
            _getTypeFromHandleMethod = BuildTypeGetTypeFromHandleRef(module);
            _intptrTypeRef = module.CorLibTypes.IntPtr.TypeDefOrRef;
        }

        private static IMethod BuildVmEntryInvokeWithLocalTypesRef(ModuleDef module)
        {
            ITypeDefOrRef vmEntryType = module.Import(typeof(VMEntry));
            ITypeDefOrRef typeRef = module.CorLibTypes.GetTypeRef("System", "Type");
            var signature = MethodSig.CreateStatic(
                module.CorLibTypes.Object,
                new SZArraySig(module.CorLibTypes.Byte),
                module.CorLibTypes.UInt32,
                new SZArraySig(module.CorLibTypes.Object),
                new SZArraySig(new ClassSig(typeRef)));
            return new MemberRefUser(module, nameof(VMEntry.Invoke), signature, vmEntryType);
        }

        private static IMethod BuildTypeGetTypeFromHandleRef(ModuleDef module)
        {
            ITypeDefOrRef typeRef = module.CorLibTypes.GetTypeRef("System", "Type");
            ITypeDefOrRef runtimeTypeHandleRef = module.CorLibTypes.GetTypeRef("System", "RuntimeTypeHandle");
            var typeSig = new ClassSig(typeRef);
            var signature = MethodSig.CreateStatic(typeSig, new ValueTypeSig(runtimeTypeHandleRef));
            return new MemberRefUser(module, nameof(Type.GetTypeFromHandle), signature, typeRef);
        }

        private static void EnsureCanonicalLoweringMetadataAnchors(ModuleDef module)
        {
            if (module.GlobalType == null)
                throw new InvalidOperationException("Module has no global type for metadata anchors.");

            const string anchorName = "__zenith_anchor_canonical_lowering";
            if (module.GlobalType.Methods.Any(m => string.Equals(m.Name, anchorName, StringComparison.Ordinal)))
                return;

            var anchor = new MethodDefUser(
                anchorName,
                MethodSig.CreateStatic(module.CorLibTypes.Void),
                MethodImplAttributes.IL | MethodImplAttributes.Managed,
                MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig);

            anchor.Body = new CilBody { InitLocals = false };
            anchor.Body.Instructions.Add(OpCodes.Ldtoken.ToInstruction(module.Import(typeof(object))));
            anchor.Body.Instructions.Add(OpCodes.Pop.ToInstruction());

            var concatMethod = typeof(string).GetMethod(nameof(string.Concat), new[] { typeof(object[]) })
                ?? throw new InvalidOperationException("Failed to resolve string.Concat(object[]).");
            anchor.Body.Instructions.Add(OpCodes.Ldtoken.ToInstruction(module.Import(concatMethod)));
            anchor.Body.Instructions.Add(OpCodes.Pop.ToInstruction());

            var listAddMethod = typeof(List<int>).GetMethod(nameof(List<int>.Add), new[] { typeof(int) })
                ?? throw new InvalidOperationException("Failed to resolve List<int>.Add(int).");
            anchor.Body.Instructions.Add(OpCodes.Ldtoken.ToInstruction(module.Import(listAddMethod)));
            anchor.Body.Instructions.Add(OpCodes.Pop.ToInstruction());

            anchor.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
            anchor.Body.OptimizeMacros();

            module.GlobalType.Methods.Add(anchor);
            MetadataProtector.ObfuscateMetadata(anchor);
        }

        private TypeDef EnsureLocalLayoutHolderType()
        {
            if (_localLayoutHolderType != null)
                return _localLayoutHolderType;

            var holderType = new TypeDefUser(
                string.Empty,
                LocalLayoutHolderTypeName,
                _module.CorLibTypes.Object.TypeDefOrRef)
            {
                Attributes =
                    TypeAttributes.NotPublic |
                    TypeAttributes.AutoLayout |
                    TypeAttributes.AnsiClass |
                    TypeAttributes.Class |
                    TypeAttributes.Abstract |
                    TypeAttributes.Sealed
            };

            var cctor = new MethodDefUser(
                ".cctor",
                MethodSig.CreateStatic(_module.CorLibTypes.Void),
                MethodImplAttributes.IL | MethodImplAttributes.Managed,
                MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);

            cctor.Body = new CilBody { InitLocals = false };
            holderType.Methods.Add(cctor);
            _module.Types.Add(holderType);

            _localLayoutHolderType = holderType;
            _localLayoutHolderCctor = cctor;
            return holderType;
        }

        private TypeDef EnsureBytecodeHolderType()
        {
            if (_bytecodeHolderType != null)
                return _bytecodeHolderType;

            var holderType = new TypeDefUser(
                string.Empty,
                BytecodeHolderTypeName,
                _module.CorLibTypes.Object.TypeDefOrRef)
            {
                Attributes =
                    TypeAttributes.NotPublic |
                    TypeAttributes.AutoLayout |
                    TypeAttributes.AnsiClass |
                    TypeAttributes.Class |
                    TypeAttributes.Abstract |
                    TypeAttributes.Sealed
            };

            var cctor = new MethodDefUser(
                ".cctor",
                MethodSig.CreateStatic(_module.CorLibTypes.Void),
                MethodImplAttributes.IL | MethodImplAttributes.Managed,
                MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName);

            cctor.Body = new CilBody { InitLocals = false };
            holderType.Methods.Add(cctor);
            _module.Types.Add(holderType);

            _bytecodeHolderType = holderType;
            _bytecodeHolderCctor = cctor;
            return holderType;
        }

        private LocalLayoutEntry GetOrCreateLocalLayoutEntry(IReadOnlyList<TypeSig> localTypes)
        {
            string key = BuildLocalLayoutKey(localTypes);
            if (_localLayouts.TryGetValue(key, out LocalLayoutEntry? existing))
                return existing;

            TypeDef holderType = EnsureLocalLayoutHolderType();
            string fieldName = LocalLayoutFieldPrefix + _localLayouts.Count.ToString("D4");
            var field = new FieldDefUser(
                fieldName,
                new FieldSig(_module.ImportAsTypeSig(typeof(Type[]))),
                FieldAttributes.Assembly | FieldAttributes.Static | FieldAttributes.InitOnly);

            holderType.Fields.Add(field);

            var entry = new LocalLayoutEntry(
                key,
                field,
                localTypes.Select(t => t.RemovePinnedAndModifiers()).ToArray());

            _localLayouts[key] = entry;
            return entry;
        }

        private BytecodeEntry CreateBytecodeEntry(byte[] bytecode, uint seed)
        {
            TypeDef holderType = EnsureBytecodeHolderType();
            string suffix = _bytecodeEntries.Count.ToString("D4");

            var bytecodeField = new FieldDefUser(
                BytecodeFieldPrefix + suffix,
                new FieldSig(_module.ImportAsTypeSig(typeof(byte[]))),
                FieldAttributes.Assembly | FieldAttributes.Static | FieldAttributes.InitOnly);

            var seedField = new FieldDefUser(
                SeedFieldPrefix + suffix,
                new FieldSig(_module.CorLibTypes.UInt32),
                FieldAttributes.Assembly | FieldAttributes.Static | FieldAttributes.InitOnly);

            holderType.Fields.Add(bytecodeField);
            holderType.Fields.Add(seedField);

            var entry = new BytecodeEntry(bytecodeField, seedField, bytecode, seed);
            _bytecodeEntries.Add(entry);
            return entry;
        }

        private void FinalizeLocalLayoutHolder()
        {
            if (_localLayoutHolderType == null || _localLayoutHolderCctor == null)
                return;

            var body = new CilBody { InitLocals = false };
            foreach (LocalLayoutEntry entry in _localLayouts.Values.OrderBy(e => e.Field.Name.String, StringComparer.Ordinal))
            {
                body.Instructions.Add(OpCodes.Ldc_I4.ToInstruction(entry.Types.Count));
                body.Instructions.Add(OpCodes.Newarr.ToInstruction(_module.Import(typeof(Type))));

                for (int i = 0; i < entry.Types.Count; i++)
                {
                    body.Instructions.Add(OpCodes.Dup.ToInstruction());
                    body.Instructions.Add(OpCodes.Ldc_I4.ToInstruction(i));
                    body.Instructions.Add(OpCodes.Ldtoken.ToInstruction(BuildTypeOperand(entry.Types[i])));
                    body.Instructions.Add(OpCodes.Call.ToInstruction(_getTypeFromHandleMethod));
                    body.Instructions.Add(OpCodes.Stelem_Ref.ToInstruction());
                }

                body.Instructions.Add(OpCodes.Stsfld.ToInstruction(entry.Field));
            }

            body.Instructions.Add(OpCodes.Ret.ToInstruction());
            body.OptimizeMacros();
            _localLayoutHolderCctor.Body = body;

            MetadataProtector.ObfuscateMetadata(_localLayoutHolderCctor);
        }

        private void FinalizeBytecodeHolder()
        {
            if (_bytecodeHolderType == null || _bytecodeHolderCctor == null)
                return;

            var body = new CilBody { InitLocals = false };
            foreach (BytecodeEntry entry in _bytecodeEntries.OrderBy(e => e.BytecodeField.Name.String, StringComparer.Ordinal))
            {
                body.Instructions.Add(OpCodes.Ldc_I4.ToInstruction(entry.Bytecode.Length));
                body.Instructions.Add(OpCodes.Newarr.ToInstruction(_module.Import(typeof(byte))));

                for (int i = 0; i < entry.Bytecode.Length; i++)
                {
                    body.Instructions.Add(OpCodes.Dup.ToInstruction());
                    body.Instructions.Add(OpCodes.Ldc_I4.ToInstruction(i));
                    body.Instructions.Add(OpCodes.Ldc_I4.ToInstruction((int)entry.Bytecode[i]));
                    body.Instructions.Add(OpCodes.Stelem_I1.ToInstruction());
                }

                body.Instructions.Add(OpCodes.Stsfld.ToInstruction(entry.BytecodeField));
                body.Instructions.Add(OpCodes.Ldc_I4.ToInstruction(unchecked((int)entry.Seed)));
                body.Instructions.Add(OpCodes.Stsfld.ToInstruction(entry.SeedField));
            }

            body.Instructions.Add(OpCodes.Ret.ToInstruction());
            body.OptimizeMacros();
            _bytecodeHolderCctor.Body = body;

            MetadataProtector.ObfuscateMetadata(_bytecodeHolderCctor);
        }

        private static string BuildLocalLayoutKey(IReadOnlyList<TypeSig> localTypes)
        {
            if (localTypes.Count == 0)
                return "<empty>";

            return string.Join("|", localTypes.Select(static t => t.RemovePinnedAndModifiers().FullName));
        }

        private static bool IsSystemTypeOperand(object? operand)
        {
            return operand switch
            {
                ITypeDefOrRef typeRef => string.Equals(typeRef.FullName, "System.Type", StringComparison.Ordinal),
                TypeSig typeSig => string.Equals(typeSig.RemovePinnedAndModifiers().FullName, "System.Type", StringComparison.Ordinal),
                _ => false
            };
        }

        private static bool IsSystemByteOperand(object? operand)
        {
            return operand switch
            {
                ITypeDefOrRef typeRef => string.Equals(typeRef.FullName, "System.Byte", StringComparison.Ordinal),
                TypeSig typeSig => string.Equals(typeSig.RemovePinnedAndModifiers().FullName, "System.Byte", StringComparison.Ordinal),
                _ => false
            };
        }

        private static bool IsTypeGetTypeFromHandleCall(Instruction instruction)
        {
            if (instruction.OpCode.Code is not Code.Call and not Code.Callvirt)
                return false;

            if (instruction.Operand is not IMethod method)
                return false;

            return string.Equals(method.Name, nameof(Type.GetTypeFromHandle), StringComparison.Ordinal)
                && string.Equals(method.DeclaringType?.FullName, "System.Type", StringComparison.Ordinal);
        }

        private static void ValidateStrictWrapperShape(MethodDef method, CilBody wrapperBody, FieldDef localLayoutField, FieldDef bytecodeField, FieldDef seedField)
        {
            var violations = new List<string>();

            if (wrapperBody.Instructions.Any(instr => instr.OpCode.Code == Code.Newarr && IsSystemTypeOperand(instr.Operand)))
                violations.Add("wrapper still allocates Type[] inline");

            if (wrapperBody.Instructions.Any(IsTypeGetTypeFromHandleCall))
                violations.Add("wrapper still calls Type.GetTypeFromHandle");

            if (!wrapperBody.Instructions.Any(instr => instr.OpCode.Code == Code.Ldsfld && ReferenceEquals(instr.Operand, localLayoutField)))
                violations.Add("wrapper does not load shared local layout field");

            if (wrapperBody.Instructions.Any(instr => instr.OpCode.Code == Code.Newarr && IsSystemByteOperand(instr.Operand)))
                violations.Add("wrapper still allocates byte[] inline");

            if (wrapperBody.Instructions.Any(instr => instr.OpCode.Code == Code.Stelem_I1))
                violations.Add("wrapper still populates byte[] inline");

            if (!wrapperBody.Instructions.Any(instr => instr.OpCode.Code == Code.Ldsfld && ReferenceEquals(instr.Operand, bytecodeField)))
                violations.Add("wrapper does not load shared bytecode field");

            if (!wrapperBody.Instructions.Any(instr => instr.OpCode.Code == Code.Ldsfld && ReferenceEquals(instr.Operand, seedField)))
                violations.Add("wrapper does not load shared seed field");

            if (violations.Count > 0)
                throw new StrictWrapperValidationException($"{method.FullName}: {string.Join(" | ", violations)}");
        }

        public VirtualizationReport Run()
        {
            Console.WriteLine("[*] Bat dau qua trinh ao hoa GOLIATH...");

            var report = new VirtualizationReport { FallbackEnabled = _enableFallback };
            var methodSnapshot = _module.GetTypes()
                .Where(t => !t.IsGlobalModuleType)
                .SelectMany(t => t.Methods)
                .ToList();
            report.TotalMethodCount = methodSnapshot.Count;

            foreach (var method in methodSnapshot)
            {
                var methodRecord = new MethodVirtualizationRecord(method.FullName);

                if (!method.HasBody)
                {
                    const string reason = "No method body";
                    AddPolicyExclusion(report, reason);
                    methodRecord.IsCandidate = false;
                    methodRecord.Outcome = MethodOutcome.PolicyExcluded;
                    methodRecord.PolicyExclusionReason = reason;
                    report.MethodResults.Add(methodRecord);
                    continue;
                }

                report.MethodsWithBodyCount++;

                if (!IsStrictPolicyCandidate(method, out var policyReason))
                {
                    AddPolicyExclusion(report, policyReason);
                    methodRecord.IsCandidate = false;
                    methodRecord.Outcome = MethodOutcome.PolicyExcluded;
                    methodRecord.PolicyExclusionReason = policyReason;
                    report.MethodResults.Add(methodRecord);
                    continue;
                }

                report.CandidateCount++;
                methodRecord.IsCandidate = true;

                MethodFeatureScan scan = FeatureScanner.Scan(method);
                MethodFeatureProfile profile = ScanFeatures(method, scan);
                methodRecord.FeatureProfile = profile;

                LoweringPlan plan = BuildLoweringPlan(profile);

                ZenMethodNode? loweredIr = null;
                if (plan.CanEmitStrictVm)
                {
                    if (!CanonicalLowerer.TryLower(method, scan, out loweredIr, out List<string> loweringReasons))
                    {
                        foreach (string reason in loweringReasons)
                            plan.AddBlockingReason(reason);
                    }
                }

                if (plan.CanEmitStrictVm && loweredIr != null)
                {
                    if (!VmVerifier.Verify(loweredIr, out List<string> verifierReasons))
                    {
                        foreach (string reason in verifierReasons)
                            plan.AddBlockingReason($"Verifier: {reason}");
                    }
                }

                methodRecord.BlockingReasons.AddRange(plan.BlockingReasons);
                methodRecord.FirstBlockingReason = plan.FirstBlockingReason;

                if (!plan.CanEmitStrictVm)
                {
                    foreach (string blocker in plan.BlockingReasons)
                        AddFeatureBlocker(report, blocker);

                    if (_enableFallback)
                    {
                        try
                        {
                            ApplyFallbackWrapper(method);
                            report.FallbackWrappedCount++;
                            methodRecord.Outcome = MethodOutcome.FallbackWrapped;
                        }
                        catch (Exception ex)
                        {
                            string reason = $"Fallback failed ({plan.FirstBlockingReason}): {TrimReason(ex.Message)}";
                            AddSkip(report, method, reason);
                            AddRecordReason(methodRecord, reason);
                            methodRecord.Outcome = MethodOutcome.Skipped;
                            if (string.IsNullOrWhiteSpace(methodRecord.FirstBlockingReason))
                                methodRecord.FirstBlockingReason = reason;
                        }
                    }
                    else
                    {
                        string reason = string.IsNullOrWhiteSpace(plan.FirstBlockingReason) ? "No lowering plan available." : plan.FirstBlockingReason;
                        AddSkip(report, method, reason);
                        AddRecordReason(methodRecord, reason);
                        methodRecord.Outcome = MethodOutcome.Skipped;
                        if (string.IsNullOrWhiteSpace(methodRecord.FirstBlockingReason))
                            methodRecord.FirstBlockingReason = reason;
                    }

                    report.MethodResults.Add(methodRecord);
                    continue;
                }

                try
                {
                    LocalLayoutEntry localLayout = Virtualize(method, loweredIr);
                    report.StrictVmCount++;
                    methodRecord.LocalLayoutField = $"{localLayout.Field.DeclaringType?.FullName ?? LocalLayoutHolderTypeName}::{localLayout.Field.Name}";
                    methodRecord.Outcome = MethodOutcome.StrictVirtualized;
                }
                catch (Exception ex)
                {
                    string reason = $"VM pipeline failure: {TrimReason(ex.Message)}";
                    AddFeatureBlocker(report, reason);
                    AddRecordReason(methodRecord, reason);
                    if (string.IsNullOrWhiteSpace(methodRecord.FirstBlockingReason))
                        methodRecord.FirstBlockingReason = reason;

                    if (ex is StrictWrapperValidationException)
                    {
                        AddStrictWrapperShapeViolation(report, method, TrimReason(ex.Message));
                        AddSkip(report, method, TrimReason(ex.Message));
                        methodRecord.Outcome = MethodOutcome.Skipped;
                    }
                    else if (_enableFallback)
                    {
                        try
                        {
                            ApplyFallbackWrapper(method);
                            report.FallbackWrappedCount++;
                            methodRecord.Outcome = MethodOutcome.FallbackWrapped;
                        }
                        catch (Exception fallbackEx)
                        {
                            string combinedReason = $"VM failed ({TrimReason(ex.Message)}) + fallback failed ({TrimReason(fallbackEx.Message)})";
                            AddSkip(report, method, combinedReason);
                            AddRecordReason(methodRecord, combinedReason);
                            methodRecord.Outcome = MethodOutcome.Skipped;
                        }
                    }
                    else
                    {
                        string strictReason = TrimReason(ex.Message);
                        AddSkip(report, method, strictReason);
                        AddRecordReason(methodRecord, strictReason);
                        methodRecord.Outcome = MethodOutcome.Skipped;
                    }
                }

                report.MethodResults.Add(methodRecord);
            }

            FinalizeLocalLayoutHolder();
            FinalizeBytecodeHolder();
            report.UniqueLocalLayoutCount = _localLayouts.Count;
            report.SharedLocalLayoutMethodCount = _localLayouts.Values
                .Where(entry => entry.UsageCount > 1)
                .Sum(entry => entry.UsageCount);

            Console.WriteLine("\n[+] Ket qua bao ve GOLIATH:");
            Console.WriteLine($"    - Che do fallback:    {(report.FallbackEnabled ? "BAT" : "TAT (strict VM)") }");
            Console.WriteLine($"    - Tong method:        {report.TotalMethodCount}");
            Console.WriteLine($"    - Co method body:     {report.MethodsWithBodyCount}");
            Console.WriteLine($"    - Policy excluded:    {report.PolicyExcludedCount}");
            Console.WriteLine($"    - Ung vien strict:    {report.CandidateCount}");
            Console.WriteLine($"    - Strict VM:          {report.StrictVmCount}");
            Console.WriteLine($"    - Fallback wrapper:   {report.FallbackWrappedCount}");
            Console.WriteLine($"    - Bo qua:             {report.SkippedCount}");
            Console.WriteLine($"    - Bao ve tong (S+F):  {report.ProtectedCount}");
            Console.WriteLine($"    - Local layouts:      {report.UniqueLocalLayoutCount} unique, {report.SharedLocalLayoutMethodCount} strict method reuse");
            Console.WriteLine($"    - Wrapper shape err:  {report.StrictWrapperShapeViolationCount}");

            if (report.PolicyExclusionCounts.Count > 0)
            {
                Console.WriteLine("    - Top policy exclusions:");
                foreach (var kv in report.PolicyExclusionCounts.OrderByDescending(kv => kv.Value).Take(10))
                    Console.WriteLine($"      * {kv.Key}: {kv.Value}");
            }

            if (report.FeatureBlockerCounts.Count > 0)
            {
                Console.WriteLine("    - Top strict blockers:");
                foreach (var kv in report.FeatureBlockerCounts.OrderByDescending(kv => kv.Value).Take(10))
                    Console.WriteLine($"      * {kv.Key}: {kv.Value}");
            }

            if (report.SkippedCount > 0)
            {
                Console.WriteLine("    - Ly do bo qua:");
                foreach (var item in report.SkippedMethods.Take(20))
                    Console.WriteLine($"      * {item}");

                if (report.SkippedCount > 20)
                    Console.WriteLine($"      * ... va {report.SkippedCount - 20} method khac");

                Console.WriteLine("    - Top skip reasons:");
                foreach (var kv in report.SkipReasonCounts.OrderByDescending(kv => kv.Value).Take(10))
                    Console.WriteLine($"      * {kv.Key}: {kv.Value}");
            }

            if (report.StrictWrapperShapeViolationCount > 0)
            {
                Console.WriteLine("    - Strict wrapper shape violations:");
                foreach (string violation in report.StrictWrapperShapeViolations.Take(20))
                    Console.WriteLine($"      * {violation}");
            }

            return report;
        }

        private static bool IsStrictPolicyCandidate(MethodDef method, out string reason)
        {
            if (string.Equals(method.DeclaringType?.Name, LocalLayoutHolderTypeName, StringComparison.Ordinal)
                || string.Equals(method.DeclaringType?.Name, BytecodeHolderTypeName, StringComparison.Ordinal))
            {
                reason = "Generated support type";
                return false;
            }

            string methodName = method.Name?.String ?? string.Empty;
            if (methodName.StartsWith(BackupMethodPrefix, StringComparison.Ordinal))
            {
                reason = "Generated backup method";
                return false;
            }

            if (method.Module?.EntryPoint == method)
            {
                reason = "EntryPoint policy exclusion (stability).";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        private static MethodFeatureProfile ScanFeatures(MethodDef method, MethodFeatureScan scan)
        {
            var profile = new MethodFeatureProfile
            {
                HasByRef = scan.HasByRef,
                HasExceptionHandlers = scan.HasExceptionHandlers,
                HasGenericContext = scan.HasGenericContext,
                HasPointer = scan.HasPointer,
                HasMethodSpec = scan.HasMethodSpec,
                HasPrefixes = scan.HasPrefixes,
                HasAddressOps = scan.HasAddressOps,
                HasIndirectMemoryOps = scan.HasIndirectMemoryOps,
                HasByRefLikeLocals = scan.HasByRefLikeLocals,
                HasInitializeComponentPattern = scan.HasInitializeComponentPattern,
                HasUnsupportedMethodSignature = scan.HasUnsupportedMethodSignature,
                HasUnsupportedCallSignature = scan.HasUnsupportedCallSignature
            };

            profile.NotableOpcodes.AddRange(scan.NotableOpcodes.Select(c => c.ToString()));
            profile.DelegateSignals.AddRange(scan.DelegateSignals);
            profile.NotableCallTargets.AddRange(scan.NotableCallTargets);
            profile.UnsupportedOpcodes.AddRange(scan.UnsupportedOpcodes.Select(c => c.ToString()));
            return profile;
        }

        private static LoweringPlan BuildLoweringPlan(MethodFeatureProfile profile)
        {
            var plan = new LoweringPlan();

            if (profile.HasInitializeComponentPattern)
                plan.AddBlockingReason("WPF initializer is excluded.");

            if (profile.HasUnsupportedMethodSignature)
                plan.AddBlockingReason("Method has unsupported signature.");

            if (profile.HasUnsupportedCallSignature)
                plan.AddBlockingReason("Call with unsupported signature.");

            foreach (string opcodeName in profile.UnsupportedOpcodes)
                plan.AddBlockingReason($"Unsupported opcode: {opcodeName}");

            return plan;
        }

        private static string TrimReason(string reason)
        {
            if (string.IsNullOrWhiteSpace(reason))
                return "unknown";

            const int maxLen = 120;
            if (reason.Length <= maxLen)
                return reason;

            return reason.Substring(0, maxLen) + "...";
        }

        private static bool IsBranchOffsetEmissionFailure(Exception ex)
        {
            return ex is InvalidOperationException
                && ex.Message.IndexOf("Branch target offset not found", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void AddPolicyExclusion(VirtualizationReport report, string reason)
        {
            report.PolicyExcludedCount++;
            report.PolicyExclusionCounts[reason] = report.PolicyExclusionCounts.TryGetValue(reason, out int count) ? count + 1 : 1;
        }

        private static void AddFeatureBlocker(VirtualizationReport report, string reason)
        {
            report.FeatureBlockerCounts[reason] = report.FeatureBlockerCounts.TryGetValue(reason, out int count) ? count + 1 : 1;
        }

        /*
         * NOTE:
         * The current engine still executes a subset VM. Methods that fail feature scan
         * are strict blockers and require semantic work (ref/address/EH/generic context)
         * instead of ad-hoc opcode patching.
         */

        private static bool TryGetByRefElementType(TypeSig? typeSig, out TypeSig elementType)
        {
            elementType = null!;
            if (typeSig == null)
                return false;

            TypeSig normalized = typeSig.RemovePinnedAndModifiers();
            if (normalized.GetElementType() != ElementType.ByRef || normalized.Next == null)
                return false;

            elementType = normalized.Next.RemovePinnedAndModifiers();
            return true;
        }

        private static bool IsTopLevelPointerType(TypeSig? typeSig)
        {
            if (typeSig == null)
                return false;

            TypeSig normalized = typeSig.RemovePinnedAndModifiers();
            return normalized.ElementType == ElementType.Ptr;
        }

        private static bool IsGenericParameterType(TypeSig? typeSig)
        {
            if (typeSig == null)
                return false;

            TypeSig normalized = typeSig.RemovePinnedAndModifiers();
            return normalized.GetElementType() is ElementType.Var or ElementType.MVar;
        }

        private static ITypeDefOrRef BuildTypeOperand(TypeSig typeSig)
        {
            TypeSig normalized = typeSig.RemovePinnedAndModifiers();
            return normalized.ToTypeDefOrRef() ?? new TypeSpecUser(normalized);
        }

        private static void AddSkip(VirtualizationReport report, MethodDef method, string reason)
        {
            report.SkippedMethods.Add($"{method.FullName} -> {reason}");
            report.SkipReasonCounts[reason] = report.SkipReasonCounts.TryGetValue(reason, out int count) ? count + 1 : 1;
        }

        private static void AddRecordReason(MethodVirtualizationRecord methodRecord, string reason)
        {
            if (string.IsNullOrWhiteSpace(reason))
                return;

            if (methodRecord.BlockingReasons.Contains(reason, StringComparer.Ordinal))
                return;

            methodRecord.BlockingReasons.Add(reason);
        }

        private static void AddStrictWrapperShapeViolation(VirtualizationReport report, MethodDef method, string reason)
        {
            report.StrictWrapperShapeViolationCount++;
            report.StrictWrapperShapeViolations.Add($"{method.FullName} -> {reason}");
        }

        private LocalLayoutEntry Virtualize(MethodDef method, ZenMethodNode? loweredMethod = null)
        {
            uint seed = (uint)Random.Shared.Next(1, int.MaxValue);

            // Capture original local layout before rewriting method body.
            var originalLocals = method.Body.Variables.Select(v => v.Type).ToList();

            // 1. Analyze IL and build bytecode.
            ZenMethodNode methodNode = loweredMethod ?? ILAnalyzer.Analyze(method);
            byte[] bytecode;
            try
            {
                // 2. Run active protection pipeline.
                var pipeline = new ProtectionPipeline();
                pipeline.AddPass(new MutationPass());
                pipeline.Run(methodNode);

                bytecode = BytecodeEmitter.Emit(methodNode, seed);
            }
            catch (Exception ex) when (IsBranchOffsetEmissionFailure(ex))
            {
                // Keep strict VM coverage stable if mutation pass corrupts branch targets.
                ZenMethodNode stableNode = ILAnalyzer.Analyze(method);
                bytecode = BytecodeEmitter.Emit(stableNode, seed);
            }

            LocalLayoutEntry localLayoutEntry = GetOrCreateLocalLayoutEntry(originalLocals);
            BytecodeEntry bytecodeEntry = CreateBytecodeEntry(bytecode, seed);
            CilBody wrapperBody = BuildStrictWrapperBody(method, bytecodeEntry, localLayoutEntry);
            ValidateStrictWrapperShape(method, wrapperBody, localLayoutEntry.Field, bytecodeEntry.BytecodeField, bytecodeEntry.SeedField);

            method.Body = wrapperBody;
            MetadataProtector.ObfuscateMetadata(method);
            localLayoutEntry.UsageCount++;
            return localLayoutEntry;
        }

        private CilBody BuildStrictWrapperBody(MethodDef method, BytecodeEntry bytecodeEntry, LocalLayoutEntry localLayoutEntry)
        {
            var wrapperBody = new CilBody { InitLocals = true };
            var argsArray = new Local(method.Module.ImportAsTypeSig(typeof(object[])));
            wrapperBody.Variables.Add(argsArray);

            // Build args object[].
            wrapperBody.Instructions.Add(OpCodes.Ldc_I4.ToInstruction(method.Parameters.Count));
            wrapperBody.Instructions.Add(OpCodes.Newarr.ToInstruction(method.Module.Import(typeof(object))));
            wrapperBody.Instructions.Add(OpCodes.Stloc.ToInstruction(argsArray));

            for (int i = 0; i < method.Parameters.Count; i++)
            {
                TypeSig parameterType = method.Parameters[i].Type;
                wrapperBody.Instructions.Add(OpCodes.Ldloc.ToInstruction(argsArray));
                wrapperBody.Instructions.Add(OpCodes.Ldc_I4.ToInstruction(i));
                wrapperBody.Instructions.Add(OpCodes.Ldarg.ToInstruction(method.Parameters[i]));

                if (TryGetByRefElementType(parameterType, out TypeSig byRefElementType))
                {
                    if (IsTopLevelPointerType(byRefElementType))
                    {
                        wrapperBody.Instructions.Add(OpCodes.Ldind_I.ToInstruction());
                        wrapperBody.Instructions.Add(OpCodes.Conv_I.ToInstruction());
                        wrapperBody.Instructions.Add(OpCodes.Box.ToInstruction(_intptrTypeRef));
                    }
                    else
                    {
                        ITypeDefOrRef elementTypeRef = BuildTypeOperand(byRefElementType);

                        wrapperBody.Instructions.Add(OpCodes.Ldobj.ToInstruction(elementTypeRef));
                        if (byRefElementType.IsValueType || IsGenericParameterType(byRefElementType))
                            wrapperBody.Instructions.Add(OpCodes.Box.ToInstruction(elementTypeRef));
                    }
                }
                else if (IsTopLevelPointerType(parameterType))
                {
                    wrapperBody.Instructions.Add(OpCodes.Conv_I.ToInstruction());
                    wrapperBody.Instructions.Add(OpCodes.Box.ToInstruction(_intptrTypeRef));
                }
                else if (parameterType.IsValueType || IsGenericParameterType(parameterType))
                {
                    wrapperBody.Instructions.Add(OpCodes.Box.ToInstruction(BuildTypeOperand(parameterType)));
                }

                wrapperBody.Instructions.Add(OpCodes.Stelem_Ref.ToInstruction());
            }

            // Call VMEntry.Invoke(sharedBytecode, sharedSeed, args, sharedLocalLayout)
            wrapperBody.Instructions.Add(OpCodes.Ldsfld.ToInstruction(bytecodeEntry.BytecodeField));
            wrapperBody.Instructions.Add(OpCodes.Ldsfld.ToInstruction(bytecodeEntry.SeedField));
            wrapperBody.Instructions.Add(OpCodes.Ldloc.ToInstruction(argsArray));
            wrapperBody.Instructions.Add(OpCodes.Ldsfld.ToInstruction(localLayoutEntry.Field));
            wrapperBody.Instructions.Add(OpCodes.Call.ToInstruction(_invokeMethodWithLocalTypes));

            for (int i = 0; i < method.Parameters.Count; i++)
            {
                TypeSig parameterType = method.Parameters[i].Type;
                if (!TryGetByRefElementType(parameterType, out TypeSig byRefElementType))
                    continue;

                wrapperBody.Instructions.Add(OpCodes.Ldarg.ToInstruction(method.Parameters[i]));
                wrapperBody.Instructions.Add(OpCodes.Ldloc.ToInstruction(argsArray));
                wrapperBody.Instructions.Add(OpCodes.Ldc_I4.ToInstruction(i));
                wrapperBody.Instructions.Add(OpCodes.Ldelem_Ref.ToInstruction());
                if (IsTopLevelPointerType(byRefElementType))
                {
                    wrapperBody.Instructions.Add(OpCodes.Unbox_Any.ToInstruction(_intptrTypeRef));
                    wrapperBody.Instructions.Add(OpCodes.Conv_I.ToInstruction());
                    wrapperBody.Instructions.Add(OpCodes.Stind_I.ToInstruction());
                    continue;
                }

                ITypeDefOrRef elementTypeRef = BuildTypeOperand(byRefElementType);

                if (byRefElementType.IsValueType || IsGenericParameterType(byRefElementType))
                    wrapperBody.Instructions.Add(OpCodes.Unbox_Any.ToInstruction(elementTypeRef));
                else
                    wrapperBody.Instructions.Add(OpCodes.Castclass.ToInstruction(elementTypeRef));
                wrapperBody.Instructions.Add(OpCodes.Stobj.ToInstruction(elementTypeRef));
            }

            // Return conversion.
            if (method.ReturnType.GetElementType() == ElementType.Void)
            {
                wrapperBody.Instructions.Add(OpCodes.Pop.ToInstruction());
            }
            else if (IsTopLevelPointerType(method.ReturnType))
            {
                wrapperBody.Instructions.Add(OpCodes.Unbox_Any.ToInstruction(_intptrTypeRef));
                wrapperBody.Instructions.Add(OpCodes.Conv_I.ToInstruction());
            }
            else if (method.ReturnType.IsValueType || IsGenericParameterType(method.ReturnType))
            {
                wrapperBody.Instructions.Add(OpCodes.Unbox_Any.ToInstruction(BuildTypeOperand(method.ReturnType)));
            }
            else
            {
                wrapperBody.Instructions.Add(OpCodes.Castclass.ToInstruction(BuildTypeOperand(method.ReturnType)));
            }

            wrapperBody.Instructions.Add(OpCodes.Ret.ToInstruction());
            wrapperBody.OptimizeMacros();
            return wrapperBody;
        }

        private static void ApplyFallbackWrapper(MethodDef method)
        {
            if (method.DeclaringType == null)
                throw new InvalidOperationException("Method has no declaring type.");

            var backup = new MethodDefUser(
                BackupMethodPrefix + Guid.NewGuid().ToString("N"),
                method.MethodSig,
                method.ImplAttributes,
                BuildBackupAttributes(method.Attributes));

            CopyGenericParameters(method, backup);
            backup.Body = CloneMethodBody(method.Body, backup);

            method.DeclaringType.Methods.Add(backup);

            var wrapperBody = new CilBody { InitLocals = false };
            method.Body = wrapperBody;

            for (int i = 0; i < method.Parameters.Count; i++)
                method.Body.Instructions.Add(OpCodes.Ldarg.ToInstruction(method.Parameters[i]));

            IMethod callTarget = backup;
            if (backup.HasGenericParameters)
            {
                var genericArgs = new List<TypeSig>(backup.GenericParameters.Count);
                foreach (var gp in backup.GenericParameters)
                    genericArgs.Add(new GenericMVar(gp.Number));

                callTarget = new MethodSpecUser(backup, new GenericInstMethodSig(genericArgs.ToArray()));
            }

            method.Body.Instructions.Add(OpCodes.Call.ToInstruction(callTarget));
            method.Body.Instructions.Add(OpCodes.Ret.ToInstruction());
            method.Body.OptimizeMacros();

            MetadataProtector.ObfuscateMetadata(method);
            MetadataProtector.ObfuscateMetadata(backup);
        }

        private static MethodAttributes BuildBackupAttributes(MethodAttributes original)
        {
            MethodAttributes attrs = original;
            attrs &= ~MethodAttributes.MemberAccessMask;
            attrs |= MethodAttributes.Private;
            attrs &= ~MethodAttributes.Abstract;
            attrs &= ~MethodAttributes.Virtual;
            attrs &= ~MethodAttributes.NewSlot;
            return attrs;
        }

        private static void CopyGenericParameters(MethodDef source, MethodDef target)
        {
            foreach (var gp in source.GenericParameters)
            {
                var newGp = new GenericParamUser(gp.Number, gp.Flags, gp.Name);
                foreach (var c in gp.GenericParamConstraints)
                    newGp.GenericParamConstraints.Add(new GenericParamConstraintUser(c.Constraint));

                target.GenericParameters.Add(newGp);
            }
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
            foreach (var local in sourceBody.Variables)
            {
                var clonedLocal = new Local(local.Type);
                clonedBody.Variables.Add(clonedLocal);
                localMap[local] = clonedLocal;
            }

            var instructionMap = new Dictionary<Instruction, Instruction>();
            foreach (var instr in sourceBody.Instructions)
            {
                object? operand = instr.Operand switch
                {
                    Local l => localMap[l],
                    Parameter p => targetMethod.Parameters[p.Index],
                    Instruction => null,
                    Instruction[] => null,
                    _ => instr.Operand
                };

                var clonedInstr = new Instruction(instr.OpCode, operand);
                clonedBody.Instructions.Add(clonedInstr);
                instructionMap[instr] = clonedInstr;
            }

            foreach (var instr in sourceBody.Instructions)
            {
                var clonedInstr = instructionMap[instr];
                if (instr.Operand is Instruction target)
                {
                    clonedInstr.Operand = instructionMap[target];
                }
                else if (instr.Operand is Instruction[] targets)
                {
                    var clonedTargets = new Instruction[targets.Length];
                    for (int i = 0; i < targets.Length; i++)
                        clonedTargets[i] = instructionMap[targets[i]];
                    clonedInstr.Operand = clonedTargets;
                }
            }

            foreach (var eh in sourceBody.ExceptionHandlers)
            {
                var clonedEh = new ExceptionHandler(eh.HandlerType)
                {
                    TryStart = instructionMap[eh.TryStart],
                    TryEnd = eh.TryEnd == null ? null : instructionMap[eh.TryEnd],
                    HandlerStart = instructionMap[eh.HandlerStart],
                    HandlerEnd = eh.HandlerEnd == null ? null : instructionMap[eh.HandlerEnd],
                    FilterStart = eh.FilterStart == null ? null : instructionMap[eh.FilterStart],
                    CatchType = eh.CatchType
                };
                clonedBody.ExceptionHandlers.Add(clonedEh);
            }

            clonedBody.OptimizeMacros();
            return clonedBody;
        }

    }
}
