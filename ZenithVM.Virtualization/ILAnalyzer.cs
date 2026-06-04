using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using ZenithVM.Shared;
using ZenithVM.Virtualization.AST;

namespace ZenithVM.Virtualization
{
    public class ILAnalyzer
    {
        public static ZenMethodNode Analyze(MethodDef method)
        {
            var methodNode = new ZenMethodNode { MethodName = method.FullName };
            var instructions = method.Body.Instructions;

            var branchTargets = new HashSet<Instruction>();
            foreach (var instr in instructions)
            {
                if (instr.Operand is Instruction target)
                    branchTargets.Add(target);
                else if (instr.Operand is Instruction[] targets)
                {
                    foreach (var t in targets)
                        branchTargets.Add(t);
                }
            }

            var blocks = new List<ZenBlockNode>();
            var currentBlock = new ZenBlockNode { BlockId = 0 };
            blocks.Add(currentBlock);

            var instrToZenNode = new Dictionary<Instruction, ZenInstructionNode>();
            var branchInstructions = new List<(ZenInstructionNode ZenInstr, Instruction Target)>();
            var leaveInstructions = new List<(ZenInstructionNode ZenInstr, Instruction LeaveTarget, Instruction? FinallyTarget)>();
            var switchInstructions = new List<(ZenInstructionNode ZenInstr, Instruction[] Targets)>();

            for (int i = 0; i < instructions.Count; i++)
            {
                var instr = instructions[i];

                if (branchTargets.Contains(instr) && currentBlock.Nodes.Count > 0)
                {
                    currentBlock = new ZenBlockNode { BlockId = (uint)blocks.Count };
                    blocks.Add(currentBlock);
                }

                if (!IsSupportedOpcode(instr.OpCode.Code))
                {
                    throw new NotSupportedException(
                        $"Unsupported IL opcode '{instr.OpCode.Code}' in method '{method.FullName}' at IL_{instr.Offset:X4}.");
                }

                var zenOpcode = MapToZenOpcode(instr.OpCode.Code);
                var zenNode = new ZenInstructionNode(zenOpcode);
                instrToZenNode[instr] = zenNode;

                if (instr.OpCode.Code is Code.Leave or Code.Leave_S)
                {
                    if (instr.Operand is not Instruction leaveTarget)
                        throw new InvalidOperationException($"LEAVE expects an instruction target in method '{method.FullName}'.");

                    Instruction? finallyTarget = ResolveLeaveFinallyTarget(method, instr);
                    leaveInstructions.Add((zenNode, leaveTarget, finallyTarget));
                }
                else if (instr.Operand is Instruction target)
                {
                    branchInstructions.Add((zenNode, target));
                }
                else if (instr.Operand is Instruction[] targets)
                {
                    switchInstructions.Add((zenNode, targets));
                }
                else
                {
                    zenNode.Operand = ExtractOperand(instr, zenOpcode);
                }

                currentBlock.Nodes.Add(zenNode);

                if (IsTerminator(instr.OpCode.Code) && i + 1 < instructions.Count)
                {
                    currentBlock = new ZenBlockNode { BlockId = (uint)blocks.Count };
                    blocks.Add(currentBlock);
                }
            }

            foreach (var item in branchInstructions)
            {
                if (!instrToZenNode.TryGetValue(item.Target, out var targetNode))
                    throw new InvalidOperationException($"Failed to resolve branch target in method '{method.FullName}'.");

                item.ZenInstr.Operand = targetNode;
            }

            foreach (var item in leaveInstructions)
            {
                if (!instrToZenNode.TryGetValue(item.LeaveTarget, out var leaveTargetNode))
                    throw new InvalidOperationException($"Failed to resolve leave target in method '{method.FullName}'.");

                ZenInstructionNode? finallyTargetNode = null;
                if (item.FinallyTarget != null)
                {
                    if (!instrToZenNode.TryGetValue(item.FinallyTarget, out finallyTargetNode))
                        throw new InvalidOperationException($"Failed to resolve leave/finally target in method '{method.FullName}'.");
                }

                item.ZenInstr.Operand = new ZenLeaveOperand(leaveTargetNode, finallyTargetNode);
            }

            foreach (var item in switchInstructions)
            {
                var resolvedTargets = new ZenInstructionNode[item.Targets.Length];
                for (int i = 0; i < item.Targets.Length; i++)
                {
                    if (!instrToZenNode.TryGetValue(item.Targets[i], out var targetNode))
                    {
                        throw new InvalidOperationException(
                            $"Failed to resolve switch target #{i} in method '{method.FullName}'.");
                    }

                    resolvedTargets[i] = targetNode;
                }

                item.ZenInstr.Operand = resolvedTargets;
            }

            foreach (var handler in method.Body.ExceptionHandlers)
            {
                var ehNode = new ZenEhRegionNode
                {
                    Kind = MapEhKind(handler.HandlerType),
                    TryStart = ResolveEhNode(instrToZenNode, handler.TryStart),
                    TryEnd = ResolveEhNode(instrToZenNode, handler.TryEnd),
                    HandlerStart = ResolveEhNode(instrToZenNode, handler.HandlerStart),
                    HandlerEnd = ResolveEhNode(instrToZenNode, handler.HandlerEnd),
                    FilterStart = ResolveEhNode(instrToZenNode, handler.FilterStart),
                    CatchTypeToken = handler.CatchType == null ? 0 : unchecked((int)handler.CatchType.MDToken.Raw)
                };

                methodNode.EhRegions.Add(ehNode);
            }

            methodNode.Blocks.AddRange(blocks.Where(b => b.Nodes.Count > 0));
            return methodNode;
        }

        private static ZenInstructionNode? ResolveEhNode(
            Dictionary<Instruction, ZenInstructionNode> instructionMap,
            Instruction? instruction)
        {
            if (instruction == null)
                return null;

            if (!instructionMap.TryGetValue(instruction, out ZenInstructionNode? node))
                return null;

            return node;
        }

        private static VmEhKind MapEhKind(ExceptionHandlerType handlerType)
        {
            return handlerType switch
            {
                ExceptionHandlerType.Catch => VmEhKind.Catch,
                ExceptionHandlerType.Finally => VmEhKind.Finally,
                ExceptionHandlerType.Fault => VmEhKind.Fault,
                ExceptionHandlerType.Filter => VmEhKind.Filter,
                _ => VmEhKind.Catch
            };
        }

        private static Instruction? ResolveLeaveFinallyTarget(MethodDef method, Instruction leaveInstruction)
        {
            ExceptionHandler? selected = null;
            uint selectedSpan = uint.MaxValue;

            foreach (var handler in method.Body.ExceptionHandlers)
            {
                if (handler.HandlerType != ExceptionHandlerType.Finally)
                    continue;

                if (!IsInstructionInRange(leaveInstruction, handler.TryStart, handler.TryEnd))
                    continue;

                uint span = GetRegionSpan(handler.TryStart, handler.TryEnd);
                if (selected == null || span < selectedSpan)
                {
                    selected = handler;
                    selectedSpan = span;
                }
            }

            return selected?.HandlerStart;
        }

        private static bool IsInstructionInRange(Instruction instruction, Instruction? start, Instruction? endExclusive)
        {
            if (start == null)
                return false;

            uint offset = instruction.Offset;
            uint startOffset = start.Offset;
            uint endOffset = endExclusive?.Offset ?? uint.MaxValue;
            return offset >= startOffset && offset < endOffset;
        }

        private static uint GetRegionSpan(Instruction? start, Instruction? endExclusive)
        {
            if (start == null || endExclusive == null)
                return uint.MaxValue;

            if (endExclusive.Offset <= start.Offset)
                return uint.MaxValue;

            return (uint)(endExclusive.Offset - start.Offset);
        }

        public static bool IsSupportedOpcode(Code code)
        {
            switch (code)
            {
                case Code.Nop:
                case Code.Pop:
                case Code.Dup:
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
                case Code.Ldc_I8:
                case Code.Ldc_R4:
                case Code.Ldc_R8:
                case Code.Ldstr:
                case Code.Ldnull:
                case Code.Ldarg:
                case Code.Ldarg_S:
                case Code.Ldarg_0:
                case Code.Ldarg_1:
                case Code.Ldarg_2:
                case Code.Ldarg_3:
                case Code.Ldarga:
                case Code.Ldarga_S:
                case Code.Starg:
                case Code.Starg_S:
                case Code.Ldloc:
                case Code.Ldloc_S:
                case Code.Ldloc_0:
                case Code.Ldloc_1:
                case Code.Ldloc_2:
                case Code.Ldloc_3:
                case Code.Ldloca:
                case Code.Ldloca_S:
                case Code.Stloc:
                case Code.Stloc_S:
                case Code.Stloc_0:
                case Code.Stloc_1:
                case Code.Stloc_2:
                case Code.Stloc_3:
                case Code.Add:
                case Code.Sub:
                case Code.Mul:
                case Code.Div:
                case Code.Div_Un:
                case Code.Rem:
                case Code.Rem_Un:
                case Code.Neg:
                case Code.And:
                case Code.Or:
                case Code.Xor:
                case Code.Not:
                case Code.Shl:
                case Code.Shr:
                case Code.Shr_Un:
                case Code.Conv_I4:
                case Code.Conv_I:
                case Code.Conv_I1:
                case Code.Conv_I2:
                case Code.Conv_U4:
                case Code.Conv_U2:
                case Code.Conv_U1:
                case Code.Conv_I8:
                case Code.Conv_U8:
                case Code.Conv_U:
                case Code.Conv_R4:
                case Code.Conv_R8:
                case Code.Conv_R_Un:
                case Code.Ldlen:
                case Code.Ldelem_U1:
                case Code.Ldelem_U4:
                case Code.Ldelem_I4:
                case Code.Ldelem_I:
                case Code.Ldelem_Ref:
                case Code.Ldelem:
                case Code.Ldelema:
                case Code.Ldflda:
                case Code.Ldobj:
                case Code.Ldind_I:
                case Code.Ldind_I4:
                case Code.Ldind_U1:
                case Code.Ldind_U2:
                case Code.Ldind_U4:
                case Code.Ldind_I8:
                case Code.Stind_I:
                case Code.Stind_I1:
                case Code.Stind_I2:
                case Code.Stind_I4:
                case Code.Stind_I8:
                case Code.Stobj:
                case Code.Initobj:
                case Code.Stelem_I1:
                case Code.Stelem_I4:
                case Code.Stelem_Ref:
                case Code.Stelem:
                case Code.Ldtoken:
                case Code.Box:
                case Code.Castclass:
                case Code.Isinst:
                case Code.Unbox_Any:
                case Code.Newarr:
                case Code.Ldfld:
                case Code.Stfld:
                case Code.Ldsfld:
                case Code.Stsfld:
                case Code.Ceq:
                case Code.Cgt:
                case Code.Cgt_Un:
                case Code.Clt:
                case Code.Clt_Un:
                case Code.Br:
                case Code.Br_S:
                case Code.Brtrue:
                case Code.Brtrue_S:
                case Code.Brfalse:
                case Code.Brfalse_S:
                case Code.Blt:
                case Code.Blt_S:
                case Code.Blt_Un:
                case Code.Blt_Un_S:
                case Code.Ble:
                case Code.Ble_S:
                case Code.Ble_Un:
                case Code.Ble_Un_S:
                case Code.Bgt:
                case Code.Bgt_S:
                case Code.Bgt_Un:
                case Code.Bgt_Un_S:
                case Code.Bge:
                case Code.Bge_S:
                case Code.Bge_Un:
                case Code.Bge_Un_S:
                case Code.Beq:
                case Code.Beq_S:
                case Code.Bne_Un:
                case Code.Bne_Un_S:
                case Code.Switch:
                case Code.Call:
                case Code.Callvirt:
                case Code.Newobj:
                case Code.Constrained:
                case Code.Mkrefany:
                case Code.Refanytype:
                case Code.Sizeof:
                case Code.Ldftn:
                case Code.Ldvirtftn:
                case Code.Throw:
                case Code.Leave:
                case Code.Leave_S:
                case Code.Endfinally:
                case Code.Rethrow:
                case Code.Ret:
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsTerminator(Code code)
        {
            switch (code)
            {
                case Code.Br:
                case Code.Br_S:
                case Code.Brtrue:
                case Code.Brtrue_S:
                case Code.Brfalse:
                case Code.Brfalse_S:
                case Code.Blt:
                case Code.Blt_S:
                case Code.Blt_Un:
                case Code.Blt_Un_S:
                case Code.Ble:
                case Code.Ble_S:
                case Code.Ble_Un:
                case Code.Ble_Un_S:
                case Code.Bgt:
                case Code.Bgt_S:
                case Code.Bgt_Un:
                case Code.Bgt_Un_S:
                case Code.Bge:
                case Code.Bge_S:
                case Code.Bge_Un:
                case Code.Bge_Un_S:
                case Code.Beq:
                case Code.Beq_S:
                case Code.Bne_Un:
                case Code.Bne_Un_S:
                case Code.Switch:
                case Code.Leave:
                case Code.Leave_S:
                case Code.Ret:
                case Code.Throw:
                case Code.Rethrow:
                    return true;
                default:
                    return false;
            }
        }

        private static object? ExtractOperand(Instruction instr, ZenOpcode zenOpcode)
        {
            switch (zenOpcode)
            {
                case ZenOpcode.LDC_I4:
                    return instr.GetLdcI4Value();
                case ZenOpcode.LDC_I8:
                    if (instr.Operand is long longValue)
                        return longValue;
                    throw new InvalidOperationException("LDC_I8 expects Int64 operand.");
                case ZenOpcode.LDC_R4:
                    if (instr.Operand is float f)
                        return BitConverter.ToInt32(BitConverter.GetBytes(f), 0);
                    throw new InvalidOperationException("LDC_R4 expects Single operand.");
                case ZenOpcode.LDC_R8:
                    if (instr.Operand is double d)
                        return BitConverter.ToInt64(BitConverter.GetBytes(d), 0);
                    throw new InvalidOperationException("LDC_R8 expects Double operand.");
                case ZenOpcode.LDSTR:
                    return instr.Operand as string ?? string.Empty;
                case ZenOpcode.LDARG:
                case ZenOpcode.LDARGA:
                case ZenOpcode.STARG:
                    if (instr.Operand is Parameter parameter)
                        return parameter.Index;
                    if (instr.OpCode.Code == Code.Ldarg_0)
                        return 0;
                    if (instr.OpCode.Code == Code.Ldarg_1)
                        return 1;
                    if (instr.OpCode.Code == Code.Ldarg_2)
                        return 2;
                    if (instr.OpCode.Code == Code.Ldarg_3)
                        return 3;
                    return 0;
                case ZenOpcode.LDLOC:
                case ZenOpcode.LDLOCA:
                case ZenOpcode.STLOC:
                    if (instr.Operand is Local local)
                        return local.Index;
                    if (instr.OpCode.Code == Code.Ldloc_0 || instr.OpCode.Code == Code.Stloc_0)
                        return 0;
                    if (instr.OpCode.Code == Code.Ldloc_1 || instr.OpCode.Code == Code.Stloc_1)
                        return 1;
                    if (instr.OpCode.Code == Code.Ldloc_2 || instr.OpCode.Code == Code.Stloc_2)
                        return 2;
                    if (instr.OpCode.Code == Code.Ldloc_3 || instr.OpCode.Code == Code.Stloc_3)
                        return 3;
                    return 0;
                case ZenOpcode.CALL:
                case ZenOpcode.CALLVIRT:
                case ZenOpcode.NEWOBJ:
                case ZenOpcode.NEWARR:
                case ZenOpcode.LDFLD:
                case ZenOpcode.STFLD:
                case ZenOpcode.LDSFLD:
                case ZenOpcode.STSFLD:
                case ZenOpcode.LDTOKEN:
                case ZenOpcode.LDFTN:
                case ZenOpcode.LDVIRTFTN:
                case ZenOpcode.BOX:
                case ZenOpcode.CASTCLASS:
                case ZenOpcode.ISINST:
                case ZenOpcode.UNBOX_ANY:
                case ZenOpcode.LDELEM:
                case ZenOpcode.LDFLDA:
                case ZenOpcode.LDELEMA:
                case ZenOpcode.LDOBJ:
                case ZenOpcode.STOBJ:
                case ZenOpcode.STELEM:
                case ZenOpcode.MKREFANY:
                case ZenOpcode.INITOBJ:
                case ZenOpcode.SIZEOF:
                    return GetMetadataToken(instr);
                default:
                    return null;
            }
        }

        private static int GetMetadataToken(Instruction instr)
        {
            if (instr.Operand is IMDTokenProvider tokenProvider)
                return unchecked((int)tokenProvider.MDToken.Raw);

            throw new NotSupportedException(
                $"Opcode '{instr.OpCode.Code}' uses unsupported operand type '{instr.Operand?.GetType().FullName ?? "null"}'.");
        }

        private static ZenOpcode MapToZenOpcode(Code code)
        {
            switch (code)
            {
                case Code.Nop:
                    return ZenOpcode.NOP;
                case Code.Pop:
                    return ZenOpcode.POP;
                case Code.Dup:
                    return ZenOpcode.DUP;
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
                    return ZenOpcode.LDC_I4;
                case Code.Ldc_I8:
                    return ZenOpcode.LDC_I8;
                case Code.Ldc_R4:
                    return ZenOpcode.LDC_R4;
                case Code.Ldc_R8:
                    return ZenOpcode.LDC_R8;
                case Code.Ldstr:
                    return ZenOpcode.LDSTR;
                case Code.Ldnull:
                    return ZenOpcode.LDNULL;
                case Code.Ldarg:
                case Code.Ldarg_S:
                case Code.Ldarg_0:
                case Code.Ldarg_1:
                case Code.Ldarg_2:
                case Code.Ldarg_3:
                    return ZenOpcode.LDARG;
                case Code.Ldarga:
                case Code.Ldarga_S:
                    return ZenOpcode.LDARGA;
                case Code.Starg:
                case Code.Starg_S:
                    return ZenOpcode.STARG;
                case Code.Ldloc:
                case Code.Ldloc_S:
                case Code.Ldloc_0:
                case Code.Ldloc_1:
                case Code.Ldloc_2:
                case Code.Ldloc_3:
                    return ZenOpcode.LDLOC;
                case Code.Ldloca:
                case Code.Ldloca_S:
                    return ZenOpcode.LDLOCA;
                case Code.Stloc:
                case Code.Stloc_S:
                case Code.Stloc_0:
                case Code.Stloc_1:
                case Code.Stloc_2:
                case Code.Stloc_3:
                    return ZenOpcode.STLOC;
                case Code.Add:
                    return ZenOpcode.ADD;
                case Code.Sub:
                    return ZenOpcode.SUB;
                case Code.Mul:
                    return ZenOpcode.MUL;
                case Code.Div:
                    return ZenOpcode.DIV;
                case Code.Div_Un:
                    return ZenOpcode.DIV_UN;
                case Code.Rem:
                    return ZenOpcode.REM;
                case Code.Rem_Un:
                    return ZenOpcode.REM_UN;
                case Code.Neg:
                    return ZenOpcode.NEG;
                case Code.And:
                    return ZenOpcode.AND;
                case Code.Or:
                    return ZenOpcode.OR;
                case Code.Xor:
                    return ZenOpcode.XOR;
                case Code.Not:
                    return ZenOpcode.NOT;
                case Code.Shl:
                    return ZenOpcode.SHL;
                case Code.Shr:
                    return ZenOpcode.SHR;
                case Code.Shr_Un:
                    return ZenOpcode.SHR_UN;
                case Code.Conv_I4:
                    return ZenOpcode.CONV_I4;
                case Code.Conv_I:
                    return ZenOpcode.CONV_I;
                case Code.Conv_I1:
                    return ZenOpcode.CONV_I1;
                case Code.Conv_I2:
                    return ZenOpcode.CONV_I2;
                case Code.Conv_U4:
                    return ZenOpcode.CONV_U4;
                case Code.Conv_U2:
                    return ZenOpcode.CONV_U2;
                case Code.Conv_U1:
                    return ZenOpcode.CONV_U1;
                case Code.Conv_I8:
                    return ZenOpcode.CONV_I8;
                case Code.Conv_U8:
                    return ZenOpcode.CONV_U8;
                case Code.Conv_U:
                    return ZenOpcode.CONV_U;
                case Code.Conv_R4:
                    return ZenOpcode.CONV_R4;
                case Code.Conv_R8:
                    return ZenOpcode.CONV_R8;
                case Code.Conv_R_Un:
                    return ZenOpcode.CONV_R_UN;
                case Code.Ldlen:
                    return ZenOpcode.LDLEN;
                case Code.Ldelem_U1:
                    return ZenOpcode.LDELEM_U1;
                case Code.Ldelem_U4:
                    return ZenOpcode.LDELEM_U4;
                case Code.Ldelem_I4:
                    return ZenOpcode.LDELEM_I4;
                case Code.Ldelem_I:
                    return ZenOpcode.LDELEM_I;
                case Code.Ldelem_Ref:
                    return ZenOpcode.LDELEM_REF;
                case Code.Ldelem:
                    return ZenOpcode.LDELEM;
                case Code.Ldelema:
                    return ZenOpcode.LDELEMA;
                case Code.Ldflda:
                    return ZenOpcode.LDFLDA;
                case Code.Ldobj:
                    return ZenOpcode.LDOBJ;
                case Code.Ldind_I:
                    return ZenOpcode.LDIND_I;
                case Code.Ldind_I4:
                    return ZenOpcode.LDIND_I4;
                case Code.Ldind_U1:
                    return ZenOpcode.LDIND_U1;
                case Code.Ldind_U2:
                    return ZenOpcode.LDIND_U2;
                case Code.Ldind_U4:
                    return ZenOpcode.LDIND_U4;
                case Code.Ldind_I8:
                    return ZenOpcode.LDIND_I8;
                case Code.Stind_I:
                    return ZenOpcode.STIND_I;
                case Code.Stind_I1:
                    return ZenOpcode.STIND_I1;
                case Code.Stind_I2:
                    return ZenOpcode.STIND_I2;
                case Code.Stind_I4:
                    return ZenOpcode.STIND_I4;
                case Code.Stind_I8:
                    return ZenOpcode.STIND_I8;
                case Code.Stobj:
                    return ZenOpcode.STOBJ;
                case Code.Initobj:
                    return ZenOpcode.INITOBJ;
                case Code.Stelem_I1:
                    return ZenOpcode.STELEM_I1;
                case Code.Stelem_I4:
                    return ZenOpcode.STELEM_I4;
                case Code.Stelem_Ref:
                    return ZenOpcode.STELEM_REF;
                case Code.Stelem:
                    return ZenOpcode.STELEM;
                case Code.Ldtoken:
                    return ZenOpcode.LDTOKEN;
                case Code.Box:
                    return ZenOpcode.BOX;
                case Code.Castclass:
                    return ZenOpcode.CASTCLASS;
                case Code.Isinst:
                    return ZenOpcode.ISINST;
                case Code.Unbox_Any:
                    return ZenOpcode.UNBOX_ANY;
                case Code.Newarr:
                    return ZenOpcode.NEWARR;
                case Code.Ldfld:
                    return ZenOpcode.LDFLD;
                case Code.Stfld:
                    return ZenOpcode.STFLD;
                case Code.Ldsfld:
                    return ZenOpcode.LDSFLD;
                case Code.Stsfld:
                    return ZenOpcode.STSFLD;
                case Code.Ceq:
                    return ZenOpcode.CEQ;
                case Code.Cgt:
                    return ZenOpcode.CGT;
                case Code.Cgt_Un:
                    return ZenOpcode.CGT_UN;
                case Code.Clt:
                    return ZenOpcode.CLT;
                case Code.Clt_Un:
                    return ZenOpcode.CLT_UN;
                case Code.Br:
                case Code.Br_S:
                    return ZenOpcode.BR;
                case Code.Brtrue:
                case Code.Brtrue_S:
                    return ZenOpcode.BR_TRUE;
                case Code.Brfalse:
                case Code.Brfalse_S:
                    return ZenOpcode.BR_FALSE;
                case Code.Blt:
                case Code.Blt_S:
                    return ZenOpcode.BLT;
                case Code.Blt_Un:
                case Code.Blt_Un_S:
                    return ZenOpcode.BLT_UN;
                case Code.Ble:
                case Code.Ble_S:
                    return ZenOpcode.BLE;
                case Code.Ble_Un:
                case Code.Ble_Un_S:
                    return ZenOpcode.BLE_UN;
                case Code.Bgt:
                case Code.Bgt_S:
                    return ZenOpcode.BGT;
                case Code.Bgt_Un:
                case Code.Bgt_Un_S:
                    return ZenOpcode.BGT_UN;
                case Code.Bge:
                case Code.Bge_S:
                    return ZenOpcode.BGE;
                case Code.Bge_Un:
                case Code.Bge_Un_S:
                    return ZenOpcode.BGE_UN;
                case Code.Beq:
                case Code.Beq_S:
                    return ZenOpcode.BEQ;
                case Code.Bne_Un:
                case Code.Bne_Un_S:
                    return ZenOpcode.BNE_UN;
                case Code.Switch:
                    return ZenOpcode.SWITCH;
                case Code.Call:
                    return ZenOpcode.CALL;
                case Code.Callvirt:
                    return ZenOpcode.CALLVIRT;
                case Code.Newobj:
                    return ZenOpcode.NEWOBJ;
                case Code.Constrained:
                    return ZenOpcode.NOP;
                case Code.Mkrefany:
                    return ZenOpcode.MKREFANY;
                case Code.Refanytype:
                    return ZenOpcode.REFANYTYPE;
                case Code.Sizeof:
                    return ZenOpcode.SIZEOF;
                case Code.Ldftn:
                    return ZenOpcode.LDFTN;
                case Code.Ldvirtftn:
                    return ZenOpcode.LDVIRTFTN;
                case Code.Throw:
                    return ZenOpcode.THROW;
                case Code.Leave:
                case Code.Leave_S:
                    return ZenOpcode.LEAVE;
                case Code.Endfinally:
                    return ZenOpcode.ENDFINALLY;
                case Code.Rethrow:
                    return ZenOpcode.RETHROW;
                case Code.Ret:
                    return ZenOpcode.RET;
                default:
                    throw new NotSupportedException($"Unsupported opcode mapping requested for '{code}'.");
            }
        }
    }
}
