using System;
using System.Collections.Generic;
using System.Linq;
using ZenithVM.Shared;
using ZenithVM.Virtualization.AST;

namespace ZenithVM.Virtualization
{
    public static class VmVerifier
    {
        public static bool Verify(ZenMethodNode methodIr, out List<string> reasons)
        {
            reasons = new List<string>();
            if (methodIr == null)
            {
                reasons.Add("Method IR is null.");
                return false;
            }

            if (methodIr.Blocks.Count == 0)
                reasons.Add("Method IR has no blocks.");

            var instructions = methodIr.Blocks
                .SelectMany(b => b.Nodes)
                .OfType<ZenInstructionNode>()
                .ToList();

            if (instructions.Count == 0)
                reasons.Add("Method IR has no instructions.");

            var nodeSet = new HashSet<ZenInstructionNode>(instructions);
            foreach (ZenInstructionNode instr in instructions)
            {
                if (IsBranchOpcode(instr.Opcode))
                {
                    if (instr.Operand is not ZenInstructionNode target || !nodeSet.Contains(target))
                        reasons.Add($"Invalid branch target for opcode {instr.Opcode}.");
                }

                if (instr.Opcode == ZenOpcode.LEAVE)
                {
                    if (instr.Operand is not ZenLeaveOperand leave
                        || !nodeSet.Contains(leave.LeaveTarget)
                        || (leave.FinallyTarget != null && !nodeSet.Contains(leave.FinallyTarget)))
                    {
                        reasons.Add("Invalid LEAVE operand graph.");
                    }
                }

                if (instr.Opcode == ZenOpcode.SWITCH)
                {
                    if (instr.Operand is not ZenInstructionNode[] targets || targets.Any(t => !nodeSet.Contains(t)))
                        reasons.Add("Invalid SWITCH operand graph.");
                }
            }

            foreach (ZenEhRegionNode region in methodIr.EhRegions)
            {
                if (region.TryStart == null || region.HandlerStart == null)
                    reasons.Add("EH region has null start nodes.");

                if (region.Kind == VmEhKind.Catch && region.CatchTypeToken < 0)
                    reasons.Add("EH catch region has invalid catch token.");
            }

            return reasons.Count == 0;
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
