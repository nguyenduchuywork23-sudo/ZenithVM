using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using ZenithVM.Shared;
using ZenithVM.VM.Execution;
using ZenithVM.VM.Protection;

namespace ZenithVM.VM
{
    public static class VMEntry
    {
        private static bool _antiTamperInitialized;
        private static readonly object _initLock = new object();

        /// <summary>
        /// Entry point for virtualized methods.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object? Invoke(byte[] bytecode, uint seed, object?[] args, object?[] locals)
        {
            VmFrame frame = VmFrame.FromRuntime(args, locals);
            try
            {
                return InvokeWithCaller(bytecode, seed, frame, ResolveCallerMethod());
            }
            finally
            {
                FlushFrameToRuntime(frame, args, locals);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object? Invoke(byte[] bytecode, uint seed, object?[] args, Type[] localTypes)
        {
            VmFrame frame = VmFrame.FromRuntime(args, localTypes);
            try
            {
                return InvokeWithCaller(bytecode, seed, frame, ResolveCallerMethod());
            }
            finally
            {
                FlushArgsToRuntime(frame, args);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object? Invoke(byte[] bytecode, uint seed, VmCell[] args, VmCell[] locals)
        {
            var frame = new VmFrame(args, locals);
            return InvokeWithCaller(bytecode, seed, frame, ResolveCallerMethod());
        }

        internal static object? InvokeWithCaller(
            byte[] bytecode,
            uint seed,
            object?[] args,
            object?[] locals,
            MethodBase? callerMethod)
        {
            VmFrame frame = VmFrame.FromRuntime(args, locals);
            try
            {
                return InvokeWithCaller(bytecode, seed, frame, callerMethod);
            }
            finally
            {
                FlushFrameToRuntime(frame, args, locals);
            }
        }

        internal static object? InvokeWithCaller(
            byte[] bytecode,
            uint seed,
            object?[] args,
            Type[] localTypes,
            MethodBase? callerMethod)
        {
            VmFrame frame = VmFrame.FromRuntime(args, localTypes);
            try
            {
                return InvokeWithCaller(bytecode, seed, frame, callerMethod);
            }
            finally
            {
                FlushArgsToRuntime(frame, args);
            }
        }

        internal static object? InvokeWithCaller(
            byte[] bytecode,
            uint seed,
            VmCell[] args,
            VmCell[] locals,
            MethodBase? callerMethod)
        {
            var frame = new VmFrame(args, locals);
            return InvokeWithCaller(bytecode, seed, frame, callerMethod);
        }

        internal static object? InvokeWithCaller(
            byte[] bytecode,
            uint seed,
            VmFrame frame,
            MethodBase? callerMethod)
        {
            EnsureAntiTamper();
            var callerModule = callerMethod?.Module ?? typeof(VMEntry).Module;
            var interpreter = new ZenithInterpreter(bytecode, seed, callerModule, callerMethod);
            try
            {
                return interpreter.Run(frame);
            }
            catch (Exception ex)
            {
                string methodName = callerMethod?.DeclaringType != null
                    ? $"{callerMethod.DeclaringType.FullName}::{callerMethod.Name}"
                    : callerMethod?.Name ?? "<unknown>";
                throw new InvalidOperationException($"VM invoke failed in {methodName}: {ex.Message}", ex);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static MethodBase? ResolveCallerMethod()
        {
            var vmAssembly = typeof(VMEntry).Assembly;
            var stack = new StackTrace(1, false);
            var frames = stack.GetFrames();
            if (frames != null)
            {
                foreach (var frame in frames)
                {
                    var method = frame.GetMethod();
                    var module = method?.Module;
                    if (module != null && module.Assembly != vmAssembly)
                        return method;
                }
            }

            return null;
        }

        private static void EnsureAntiTamper()
        {
            string vmAssemblyPath = typeof(VMEntry).Assembly.Location;
            if (string.IsNullOrEmpty(vmAssemblyPath))
                return;

            if (!_antiTamperInitialized)
            {
                lock (_initLock)
                {
                    if (!_antiTamperInitialized)
                    {
                        AntiTamper.Initialize(vmAssemblyPath);
                        _antiTamperInitialized = true;
                    }
                }
            }

            AntiTamper.CheckIntegrity(vmAssemblyPath);
        }

        private static void FlushFrameToRuntime(VmFrame frame, object?[] args, object?[] locals)
        {
            FlushArgsToRuntime(frame, args);

            int localCount = Math.Min(locals.Length, frame.Locals.Length);
            for (int i = 0; i < localCount; i++)
                locals[i] = frame.Locals[i].Value.ToRuntimeObject();
        }

        private static void FlushArgsToRuntime(VmFrame frame, object?[] args)
        {
            int argCount = Math.Min(args.Length, frame.Args.Length);
            for (int i = 0; i < argCount; i++)
                args[i] = frame.Args[i].Value.ToRuntimeObject();
        }
    }
}
