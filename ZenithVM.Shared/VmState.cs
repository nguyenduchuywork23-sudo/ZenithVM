using System;
using System.Collections.Generic;

namespace ZenithVM.Shared
{
    public enum VmValueKind : byte
    {
        I4 = 0,
        I8 = 1,
        R4 = 2,
        R8 = 3,
        NativeInt = 4,
        Obj = 5,
        Ref = 6,
        Null = 7
    }

    public enum VmRefKind : byte
    {
        Arg = 0,
        Local = 1,
        Field = 2,
        StaticField = 3,
        ArrayElement = 4,
        Indirect = 5
    }

    public readonly struct VmRef
    {
        public VmRef(
            VmRefKind kind,
            object? owner,
            int index,
            nint addressOrOffset,
            RuntimeTypeHandle valueTypeHandle)
        {
            Kind = kind;
            Owner = owner;
            Index = index;
            AddressOrOffset = addressOrOffset;
            ValueTypeHandle = valueTypeHandle;
        }

        public VmRefKind Kind { get; }
        public object? Owner { get; }
        public int Index { get; }
        public nint AddressOrOffset { get; }
        public RuntimeTypeHandle ValueTypeHandle { get; }
    }

    public struct VmValue
    {
        public VmValueKind Kind;
        public long I64;
        public double R64;
        public object? Obj;
        public VmRef Ref;

        public static VmValue Null => new VmValue { Kind = VmValueKind.Null };

        public static VmValue FromRef(VmRef reference)
        {
            return new VmValue
            {
                Kind = VmValueKind.Ref,
                Ref = reference
            };
        }

        public static VmValue FromRuntime(object? value)
        {
            if (value == null)
                return Null;

            var vmValue = new VmValue
            {
                Obj = value
            };

            switch (value)
            {
                case bool b:
                    vmValue.Kind = VmValueKind.I4;
                    vmValue.I64 = b ? 1 : 0;
                    return vmValue;
                case sbyte sb:
                    vmValue.Kind = VmValueKind.I4;
                    vmValue.I64 = sb;
                    return vmValue;
                case byte by:
                    vmValue.Kind = VmValueKind.I4;
                    vmValue.I64 = by;
                    return vmValue;
                case short s:
                    vmValue.Kind = VmValueKind.I4;
                    vmValue.I64 = s;
                    return vmValue;
                case ushort us:
                    vmValue.Kind = VmValueKind.I4;
                    vmValue.I64 = us;
                    return vmValue;
                case int i:
                    vmValue.Kind = VmValueKind.I4;
                    vmValue.I64 = i;
                    return vmValue;
                case uint ui:
                    vmValue.Kind = VmValueKind.I4;
                    vmValue.I64 = unchecked((int)ui);
                    return vmValue;
                case long l:
                    vmValue.Kind = VmValueKind.I8;
                    vmValue.I64 = l;
                    return vmValue;
                case ulong ul:
                    vmValue.Kind = VmValueKind.I8;
                    vmValue.I64 = unchecked((long)ul);
                    return vmValue;
                case float f:
                    vmValue.Kind = VmValueKind.R4;
                    vmValue.R64 = f;
                    return vmValue;
                case double d:
                    vmValue.Kind = VmValueKind.R8;
                    vmValue.R64 = d;
                    return vmValue;
                case IntPtr native:
                    vmValue.Kind = VmValueKind.NativeInt;
                    vmValue.I64 = native.ToInt64();
                    return vmValue;
                case UIntPtr unative:
                    vmValue.Kind = VmValueKind.NativeInt;
                    vmValue.I64 = unchecked((long)unative.ToUInt64());
                    return vmValue;
                default:
                    vmValue.Kind = VmValueKind.Obj;
                    return vmValue;
            }
        }

        public object? ToRuntimeObject()
        {
            if (Kind == VmValueKind.Null)
                return null;

            if (Obj != null)
                return Obj;

            return Kind switch
            {
                VmValueKind.I4 => unchecked((int)I64),
                VmValueKind.I8 => I64,
                VmValueKind.R4 => (float)R64,
                VmValueKind.R8 => R64,
                VmValueKind.NativeInt => new IntPtr(I64),
                VmValueKind.Ref => Ref,
                _ => Obj
            };
        }
    }

    public sealed class VmCell
    {
        public VmCell()
        {
            Value = VmValue.Null;
        }

        public VmCell(VmValue value)
        {
            Value = value;
        }

        public VmValue Value;
    }

    public sealed class VmGenericContext
    {
        public Type[] TypeArguments { get; set; } = Array.Empty<Type>();
        public Type[] MethodArguments { get; set; } = Array.Empty<Type>();
    }

    public enum VmEhKind : byte
    {
        Catch = 0,
        Finally = 1,
        Fault = 2,
        Filter = 3
    }

    public sealed class VmEhRegion
    {
        public VmEhKind Kind { get; set; }
        public int TryStart { get; set; }
        public int TryEnd { get; set; }
        public int HandlerStart { get; set; }
        public int HandlerEnd { get; set; }
        public int FilterStart { get; set; } = -1;
        public int CatchTypeToken { get; set; }
    }

    public sealed class VmProtectedBlock
    {
        public VmEhKind Kind { get; set; }
        public int SourceIp { get; set; }
        public int PendingLeaveTarget { get; set; } = -1;
        public int CatchTarget { get; set; } = -1;
        public int[] FinallyHandlers { get; set; } = Array.Empty<int>();
        public int NextFinallyIndex { get; set; }
        public Exception? PendingException { get; set; }
        public bool IsExceptionDispatch { get; set; }
    }

    public sealed class VmEhState
    {
        public Stack<VmProtectedBlock> Blocks { get; } = new Stack<VmProtectedBlock>();
        public Exception? CurrentException { get; set; }
        public int PendingLeaveTarget { get; set; } = -1;

        public void Reset()
        {
            Blocks.Clear();
            CurrentException = null;
            PendingLeaveTarget = -1;
        }
    }

    public sealed class VmFrame
    {
        public VmFrame(VmCell[] args, VmCell[] locals, int stackSize = 1024)
        {
            Args = args ?? Array.Empty<VmCell>();
            Locals = locals ?? Array.Empty<VmCell>();
            EvalStack = new VmValue[Math.Max(1, stackSize)];
            Sp = 0;
            GenericContext = new VmGenericContext();
            EhState = new VmEhState();
            NormalizeCellArrays();
        }

        public VmCell[] Args { get; set; }
        public VmCell[] Locals { get; set; }
        public VmValue[] EvalStack { get; set; }
        public int Sp { get; set; }
        public VmGenericContext GenericContext { get; set; }
        public VmEhState EhState { get; set; }

        public static VmFrame FromRuntime(object?[] args, object?[] locals, int stackSize = 1024)
        {
            var argCells = new VmCell[args?.Length ?? 0];
            for (int i = 0; i < argCells.Length; i++)
                argCells[i] = new VmCell(VmValue.FromRuntime(args![i]));

            var localCells = new VmCell[locals?.Length ?? 0];
            for (int i = 0; i < localCells.Length; i++)
                localCells[i] = new VmCell(VmValue.FromRuntime(locals![i]));

            return new VmFrame(argCells, localCells, stackSize);
        }

        public static VmFrame FromRuntime(object?[] args, Type[] localTypes, int stackSize = 1024)
        {
            var argCells = new VmCell[args?.Length ?? 0];
            for (int i = 0; i < argCells.Length; i++)
                argCells[i] = new VmCell(VmValue.FromRuntime(args![i]));

            var localCells = new VmCell[localTypes?.Length ?? 0];
            for (int i = 0; i < localCells.Length; i++)
                localCells[i] = new VmCell(CreateDefaultLocalValue(localTypes![i]));

            return new VmFrame(argCells, localCells, stackSize);
        }

        public object?[] SnapshotArgs()
        {
            var snapshot = new object?[Args.Length];
            for (int i = 0; i < Args.Length; i++)
                snapshot[i] = Args[i].Value.ToRuntimeObject();
            return snapshot;
        }

        public object?[] SnapshotLocals()
        {
            var snapshot = new object?[Locals.Length];
            for (int i = 0; i < Locals.Length; i++)
                snapshot[i] = Locals[i].Value.ToRuntimeObject();
            return snapshot;
        }

        public void NormalizeCellArrays()
        {
            for (int i = 0; i < Args.Length; i++)
            {
                if (Args[i] == null)
                    Args[i] = new VmCell();
            }

            for (int i = 0; i < Locals.Length; i++)
            {
                if (Locals[i] == null)
                    Locals[i] = new VmCell();
            }
        }

        private static VmValue CreateDefaultLocalValue(Type? localType)
        {
            if (localType == null)
                return VmValue.Null;

            if (localType.IsByRef || localType == typeof(TypedReference) || IsByRefLikeType(localType))
                return VmValue.Null;

            if (localType.IsPointer)
                return VmValue.FromRuntime(IntPtr.Zero);

            if (!localType.IsValueType)
                return VmValue.Null;

            try
            {
                object? value = Activator.CreateInstance(localType);
                return VmValue.FromRuntime(value);
            }
            catch
            {
                return VmValue.Null;
            }
        }

        private static bool IsByRefLikeType(Type type)
        {
            foreach (object attribute in type.GetCustomAttributes(inherit: false))
            {
                Type attributeType = attribute.GetType();
                if (string.Equals(attributeType.FullName, "System.Runtime.CompilerServices.IsByRefLikeAttribute", StringComparison.Ordinal))
                    return true;
            }

            string fullName = type.FullName ?? type.ToString();
            return fullName.StartsWith("System.Span`1", StringComparison.Ordinal)
                || fullName.StartsWith("System.ReadOnlySpan`1", StringComparison.Ordinal)
                || fullName.StartsWith("System.Runtime.CompilerServices.DefaultInterpolatedStringHandler", StringComparison.Ordinal);
        }
    }
}
