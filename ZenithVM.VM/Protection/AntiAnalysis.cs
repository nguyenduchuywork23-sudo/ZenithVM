using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ZenithVM.VM.Protection
{
    public class AntiAnalysis
    {
        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsDebuggerPresent();

        public static void DetectAndDie()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && IsDebuggerPresent())
            {
                Environment.FailFast("ZenithVM: Debugger Detected!");
            }

            if (Debugger.IsAttached)
            {
                Environment.FailFast("ZenithVM: Debugger Attached!");
            }
        }
    }
}
