using System;
using System.Collections.Generic;
using ZenithVM.Shared;

namespace ZenithVM.Virtualization.AST
{
    /// <summary>
    /// Lớp cơ sở cho mọi Node trong cây cú pháp của ZenithVM.
    /// </summary>
    public abstract class ZenASTNode { }

    /// <summary>
    /// Đại diện cho một lệnh thực thi cơ bản.
    /// </summary>
    public class ZenInstructionNode : ZenASTNode
    {
        public ZenOpcode Opcode { get; set; }
        public object? Operand { get; set; }

        public ZenInstructionNode(ZenOpcode op, object? operand = null)
        {
            Opcode = op;
            Operand = operand;
        }
    }

    public sealed class ZenLeaveOperand
    {
        public ZenInstructionNode LeaveTarget { get; }
        public ZenInstructionNode? FinallyTarget { get; }

        public ZenLeaveOperand(ZenInstructionNode leaveTarget, ZenInstructionNode? finallyTarget)
        {
            LeaveTarget = leaveTarget;
            FinallyTarget = finallyTarget;
        }
    }

    public sealed class ZenEhRegionNode
    {
        public VmEhKind Kind { get; set; }
        public ZenInstructionNode? TryStart { get; set; }
        public ZenInstructionNode? TryEnd { get; set; }
        public ZenInstructionNode? HandlerStart { get; set; }
        public ZenInstructionNode? HandlerEnd { get; set; }
        public ZenInstructionNode? FilterStart { get; set; }
        public int CatchTypeToken { get; set; }
    }

    /// <summary>
    /// Đại diện cho một khối mã (Basic Block).
    /// </summary>
    public class ZenBlockNode : ZenASTNode
    {
        public List<ZenASTNode> Nodes { get; } = new List<ZenASTNode>();
        public uint BlockId { get; set; }
    }

    /// <summary>
    /// Đại diện cho toàn bộ phương thức đã được ảo hóa.
    /// </summary>
    public class ZenMethodNode : ZenASTNode
    {
        public string MethodName { get; set; } = string.Empty;
        public List<ZenBlockNode> Blocks { get; } = new List<ZenBlockNode>();
        public List<ZenEhRegionNode> EhRegions { get; } = new List<ZenEhRegionNode>();
        public Dictionary<ZenOpcode, byte>? CustomISA { get; set; }
    }
}
