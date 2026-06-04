using System;
using System.Collections.Generic;
using ZenithVM.Core.Crypto;
using ZenithVM.Shared;
using ZenithVM.Virtualization.AST;

namespace ZenithVM.Protector
{
    public class BytecodeEmitter
    {
        private const int BytecodeMagic = unchecked((int)0x32564D5A); // 'ZVM2'
        private const int BytecodeVersion = 2;
        private const int HeaderFixedSize = 20; // magic, version, codeOffset, codeLength, ehCount
        private const int EhEntrySize = 28; // 7 int32 fields

        public static byte[] Emit(ZenMethodNode method, uint seed)
        {
            var opcodes = (ZenOpcode[])Enum.GetValues(typeof(ZenOpcode));
            var rand = new Random((int)seed);
            var availableValues = new List<byte>(256);
            for (int i = 0; i < 256; i++) availableValues.Add((byte)i);
            
            var isaMap = new Dictionary<ZenOpcode, byte>();
            foreach (var op in opcodes)
            {
                int index = rand.Next(availableValues.Count);
                isaMap[op] = availableValues[index];
                availableValues.RemoveAt(index);
            }

            // --- Pass 1: Calculate Offsets ---
            var nodeToOffset = new Dictionary<ZenInstructionNode, int>();
            int ehCount = method.EhRegions.Count;
            int codeStartOffset = HeaderFixedSize + (ehCount * EhEntrySize);
            int currentOffset = codeStartOffset;

            foreach (var block in method.Blocks)
            {
                foreach (var node in block.Nodes)
                {
                    if (node is ZenInstructionNode instr)
                    {
                        nodeToOffset[instr] = currentOffset;
                        currentOffset += GetInstructionSize(instr);
                    }
                }
            }

            // --- Pass 2: Emit Bytecode ---
            List<byte> codeData = new List<byte>();

            foreach (var block in method.Blocks)
            {
                foreach (var node in block.Nodes)
                {
                    if (node is ZenInstructionNode instr)
                    {
                        codeData.Add(isaMap[instr.Opcode]);
                        EmitOperand(codeData, instr, nodeToOffset);
                    }
                }
            }

            int codeLength = codeData.Count;
            int codeEndOffset = codeStartOffset + codeLength;

            List<byte> rawData = new List<byte>(codeStartOffset + codeLength);
            rawData.AddRange(BitConverter.GetBytes(BytecodeMagic));
            rawData.AddRange(BitConverter.GetBytes(BytecodeVersion));
            rawData.AddRange(BitConverter.GetBytes(codeStartOffset));
            rawData.AddRange(BitConverter.GetBytes(codeLength));
            rawData.AddRange(BitConverter.GetBytes(ehCount));

            foreach (ZenEhRegionNode region in method.EhRegions)
            {
                int tryStart = ResolveNodeOffset(region.TryStart, nodeToOffset, codeStartOffset);
                int tryEnd = ResolveNodeOffset(region.TryEnd, nodeToOffset, codeEndOffset);
                int handlerStart = ResolveNodeOffset(region.HandlerStart, nodeToOffset, codeStartOffset);
                int handlerEnd = ResolveNodeOffset(region.HandlerEnd, nodeToOffset, codeEndOffset);
                int filterStart = ResolveNodeOffset(region.FilterStart, nodeToOffset, -1);
                int catchTypeToken = region.CatchTypeToken;

                rawData.AddRange(BitConverter.GetBytes((int)region.Kind));
                rawData.AddRange(BitConverter.GetBytes(tryStart));
                rawData.AddRange(BitConverter.GetBytes(tryEnd));
                rawData.AddRange(BitConverter.GetBytes(handlerStart));
                rawData.AddRange(BitConverter.GetBytes(handlerEnd));
                rawData.AddRange(BitConverter.GetBytes(filterStart));
                rawData.AddRange(BitConverter.GetBytes(catchTypeToken));
            }

            rawData.AddRange(codeData);
            return ZenithCrypto.Encrypt(rawData.ToArray(), seed);
        }

        private static int ResolveNodeOffset(
            ZenInstructionNode? node,
            Dictionary<ZenInstructionNode, int> nodeToOffset,
            int defaultOffset)
        {
            if (node == null)
                return defaultOffset;

            if (!nodeToOffset.TryGetValue(node, out int offset))
                return defaultOffset;

            return offset;
        }

        private static int GetInstructionSize(ZenInstructionNode instr)
        {
            int size = 1; // opcode

            if (IsBranchOpcode(instr.Opcode))
                return size + 4;

            if (instr.Opcode == ZenOpcode.LEAVE)
                return size + 8;

            if (instr.Opcode == ZenOpcode.SWITCH)
            {
                if (instr.Operand is not ZenInstructionNode[] targets)
                    throw new InvalidOperationException("SWITCH operand must be a target node array.");

                return size + 4 + (targets.Length * 4);
            }

            if (instr.Operand is int)
                return size + 4;

            if (instr.Operand is long)
                return size + 8;

            if (instr.Operand is string s)
                return size + 4 + System.Text.Encoding.UTF8.GetByteCount(s);

            if (instr.Operand == null)
                return size;

            throw new InvalidOperationException(
                $"Unsupported operand type '{instr.Operand.GetType().FullName}' for opcode {instr.Opcode}.");
        }

        private static void EmitOperand(List<byte> rawData, ZenInstructionNode instr, Dictionary<ZenInstructionNode, int> nodeToOffset)
        {
            if (IsBranchOpcode(instr.Opcode))
            {
                if (instr.Operand is not ZenInstructionNode targetNode)
                    throw new InvalidOperationException($"Branch operand is invalid for opcode {instr.Opcode}.");

                if (!nodeToOffset.TryGetValue(targetNode, out int targetOffset))
                    throw new InvalidOperationException($"Branch target offset not found for opcode {instr.Opcode}.");

                rawData.AddRange(BitConverter.GetBytes(targetOffset));
                return;
            }

            if (instr.Opcode == ZenOpcode.LEAVE)
            {
                if (instr.Operand is not ZenLeaveOperand leaveOperand)
                    throw new InvalidOperationException("LEAVE operand must be ZenLeaveOperand.");

                if (!nodeToOffset.TryGetValue(leaveOperand.LeaveTarget, out int leaveTargetOffset))
                    throw new InvalidOperationException("Branch target offset not found for LEAVE.");

                int finallyTargetOffset = -1;
                if (leaveOperand.FinallyTarget != null)
                {
                    if (!nodeToOffset.TryGetValue(leaveOperand.FinallyTarget, out finallyTargetOffset))
                        throw new InvalidOperationException("Branch target offset not found for LEAVE finally target.");
                }

                rawData.AddRange(BitConverter.GetBytes(leaveTargetOffset));
                rawData.AddRange(BitConverter.GetBytes(finallyTargetOffset));
                return;
            }

            if (instr.Opcode == ZenOpcode.SWITCH)
            {
                if (instr.Operand is not ZenInstructionNode[] targets)
                    throw new InvalidOperationException("SWITCH operand must be a target node array.");

                rawData.AddRange(BitConverter.GetBytes(targets.Length));
                foreach (var target in targets)
                {
                    if (!nodeToOffset.TryGetValue(target, out int targetOffset))
                        throw new InvalidOperationException("SWITCH target offset not found.");

                    rawData.AddRange(BitConverter.GetBytes(targetOffset));
                }

                return;
            }

            if (instr.Operand is int i)
            {
                rawData.AddRange(BitConverter.GetBytes(i));
                return;
            }

            if (instr.Operand is long l)
            {
                rawData.AddRange(BitConverter.GetBytes(l));
                return;
            }

            if (instr.Operand is string s)
            {
                byte[] strBytes = System.Text.Encoding.UTF8.GetBytes(s);
                rawData.AddRange(BitConverter.GetBytes(strBytes.Length));
                rawData.AddRange(strBytes);
                return;
            }

            if (instr.Operand != null)
            {
                throw new InvalidOperationException(
                    $"Unsupported operand type '{instr.Operand.GetType().FullName}' for opcode {instr.Opcode}.");
            }
        }

        private static bool IsBranchOpcode(ZenOpcode opcode)
        {
            return opcode == ZenOpcode.BR
                || opcode == ZenOpcode.BR_TRUE
                || opcode == ZenOpcode.BR_FALSE
                || opcode == ZenOpcode.BLT
                || opcode == ZenOpcode.BLT_UN
                || opcode == ZenOpcode.BLE
                || opcode == ZenOpcode.BLE_UN
                || opcode == ZenOpcode.BGT
                || opcode == ZenOpcode.BGT_UN
                || opcode == ZenOpcode.BGE
                || opcode == ZenOpcode.BGE_UN
                || opcode == ZenOpcode.BEQ
                || opcode == ZenOpcode.BNE_UN;
        }
    }
}
