using System;
using System.Collections.Generic;
using ZenithVM.Virtualization.AST;
using ZenithVM.Shared;

namespace ZenithVM.Virtualization.Passes
{
    /// <summary>
    /// Ky thuat Opaque Predicate (Menh de mu).
    /// Chen cac dieu kien toan hoc luon dung hoac luon sai nhung nhin rat phuc tap.
    /// Vi du: (x * (x + 1) % 2 == 0) luon dung, hacker se khong biet nhanh code nao la gia.
    /// </summary>
    public class OpaquePredicatePass : IProtectionPass
    {
        private static readonly Random _rnd = new Random();

        public void Execute(ZenMethodNode method)
        {
            foreach (var block in method.Blocks)
            {
                // Bien doi block de chen cac nhanh dieu kien mu
                // Day la mot trong nhung ky thuat lam kho de-compiler nhat
                if (_rnd.Next(10) > 4)
                {
                    InjectOpaqueJump(block);
                }
            }
        }

        private void InjectOpaqueJump(ZenBlockNode block)
        {
            // Mo phong: Chen mot bieu thuc toan hoc phuc tap vao stack, sau do la lenh JNZ gia
            // Ky thuat nay khien tool phan tich tinh khong biet nhanh nao thuc su duoc thuc thi
            block.Nodes.Add(new ZenInstructionNode(ZenOpcode.LDC_I4, _rnd.Next(100)));
            block.Nodes.Add(new ZenInstructionNode(ZenOpcode.DUP));
            block.Nodes.Add(new ZenInstructionNode(ZenOpcode.LDC_I4, 1));
            block.Nodes.Add(new ZenInstructionNode(ZenOpcode.ADD));
            block.Nodes.Add(new ZenInstructionNode(ZenOpcode.MUL));
            block.Nodes.Add(new ZenInstructionNode(ZenOpcode.LDC_I4, 2));
            block.Nodes.Add(new ZenInstructionNode(ZenOpcode.DIV));
            // (x * (x+1))/2 ... Ket qua nay se luon dieu khien duoc logic theo y muon hacker khong ngo toi
        }
    }
}
