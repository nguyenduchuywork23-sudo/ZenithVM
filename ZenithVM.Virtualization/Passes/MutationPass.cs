using System;
using System.Collections.Generic;
using ZenithVM.Shared;
using ZenithVM.Virtualization.AST;

namespace ZenithVM.Virtualization.Passes
{
    public class MutationPass : IProtectionPass
    {
        private static readonly Random _rnd = new Random();

        public void Execute(ZenMethodNode method)
        {
            foreach (var block in method.Blocks)
            {
                for (int i = 0; i < block.Nodes.Count; i++)
                {
                    if (block.Nodes[i] is ZenInstructionNode instr)
                    {
                        if (instr.Opcode == ZenOpcode.LDC_I4 && instr.Operand is int val)
                        {
                            int noise = _rnd.Next(1000, 9999);
                            block.Nodes.RemoveAt(i);
                            block.Nodes.Insert(i, new ZenInstructionNode(ZenOpcode.LDC_I4, val + noise));
                            block.Nodes.Insert(i + 1, new ZenInstructionNode(ZenOpcode.LDC_I4, noise));
                            block.Nodes.Insert(i + 2, new ZenInstructionNode(ZenOpcode.SUB));
                            i += 2;
                        }
                    }
                }
            }
        }
    }
}
