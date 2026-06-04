namespace ZenithVM.Virtualization.Passes
{
    public interface IProtectionPass
    {
        void Execute(ZenithVM.Virtualization.AST.ZenMethodNode method);
    }
}
