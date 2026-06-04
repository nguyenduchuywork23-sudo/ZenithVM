using System.Collections.Generic;
using ZenithVM.Virtualization.AST;
using ZenithVM.Virtualization.Passes;

namespace ZenithVM.Protector.Pipeline
{
    public class ProtectionPipeline
    {
        private readonly List<IProtectionPass> _passes = new List<IProtectionPass>();

        public void AddPass(IProtectionPass pass) => _passes.Add(pass);

        public void Run(ZenMethodNode method)
        {
            Console.WriteLine($"[PIPELINE] Bat dau bao ve phuong thuc: {method.MethodName}");
            foreach (var pass in _passes)
            {
                pass.Execute(method);
            }
            Console.WriteLine("[PIPELINE] Hoan tat chuoi bao ve.");
        }
    }

    public class ConstantObfuscationPass : IProtectionPass
    {
        public void Execute(ZenMethodNode method) { }
    }

    public class ControlFlowPass : IProtectionPass
    {
        public void Execute(ZenMethodNode method) => ZenithVM.Virtualization.Passes.ControlFlowFlattening.Apply(method);
    }
}
