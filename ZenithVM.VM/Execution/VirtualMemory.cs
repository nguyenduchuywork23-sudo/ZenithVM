using System;
using ZenithVM.Shared;

namespace ZenithVM.VM.Execution
{
    /// <summary>
    /// Virtual memory backed by typed VM frame state.
    /// </summary>
    public class VirtualMemory
    {
        private VmFrame _frame;

        public int StackCount => _frame.Sp;
        public VmFrame Frame => _frame;

        public VirtualMemory(int stackSize = 1024, int localCount = 256)
        {
            _frame = new VmFrame(
                args: Array.Empty<VmCell>(),
                locals: new VmCell[Math.Max(1, localCount)],
                stackSize: stackSize);
            _frame.NormalizeCellArrays();
        }

        public void LoadFrame(VmFrame frame)
        {
            _frame = frame ?? throw new ArgumentNullException(nameof(frame));
            _frame.NormalizeCellArrays();
            _frame.Sp = 0;
            if (_frame.EvalStack == null || _frame.EvalStack.Length == 0)
                _frame.EvalStack = new VmValue[1024];
        }

        // --- Stack (compatibility object API) ---
        public void Push(object? value)
        {
            PushVmValue(VmValue.FromRuntime(value));
        }

        public object? Pop()
        {
            return PopVmValue().ToRuntimeObject();
        }

        public T? Pop<T>() => (T?)Pop();

        public void Dup()
        {
            if (_frame.Sp <= 0)
                throw new InvalidOperationException("VM stack underflow.");

            PushVmValue(_frame.EvalStack[_frame.Sp - 1]);
        }

        // --- Stack (typed API) ---
        public void PushVmValue(VmValue value)
        {
            EnsureStackCapacity(_frame.Sp + 1);
            _frame.EvalStack[_frame.Sp++] = value;
        }

        public VmValue PopVmValue()
        {
            if (_frame.Sp <= 0)
                throw new InvalidOperationException("VM stack underflow.");

            int top = --_frame.Sp;
            VmValue value = _frame.EvalStack[top];
            _frame.EvalStack[top] = VmValue.Null;
            return value;
        }

        // --- Locals (compatibility object API) ---
        public void SetLocal(int index, object? value)
        {
            SetLocalValue(index, VmValue.FromRuntime(value));
        }

        public object? GetLocal(int index)
        {
            return GetLocalValue(index).ToRuntimeObject();
        }

        public T? GetLocal<T>(int index) => (T?)GetLocal(index);

        // --- Locals (typed API) ---
        public void SetLocalValue(int index, VmValue value)
        {
            if (index < 0)
                throw new ArgumentOutOfRangeException(nameof(index), "Local index cannot be negative.");

            EnsureLocalCapacity(index + 1);
            _frame.Locals[index].Value = value;
        }

        public VmValue GetLocalValue(int index)
        {
            if (index < 0)
                throw new ArgumentOutOfRangeException(nameof(index), "Local index cannot be negative.");

            if (index >= _frame.Locals.Length)
                return VmValue.Null;

            return _frame.Locals[index].Value;
        }

        // --- Args (typed API) ---
        public VmCell[] GetArgCells() => _frame.Args;

        public void SetArgValue(int index, VmValue value)
        {
            if (index < 0)
                throw new ArgumentOutOfRangeException(nameof(index), "Argument index cannot be negative.");

            EnsureArgCapacity(index + 1);
            _frame.Args[index].Value = value;
        }

        public VmValue GetArgValue(int index)
        {
            if (index < 0)
                throw new ArgumentOutOfRangeException(nameof(index), "Argument index cannot be negative.");

            if (index >= _frame.Args.Length)
                return VmValue.Null;

            return _frame.Args[index].Value;
        }

        public void Clear()
        {
            Array.Clear(_frame.EvalStack, 0, _frame.EvalStack.Length);
            _frame.Sp = 0;
        }

        private void EnsureStackCapacity(int requiredSize)
        {
            if (requiredSize <= _frame.EvalStack.Length)
                return;

            int newSize = _frame.EvalStack.Length;
            while (newSize < requiredSize)
                newSize *= 2;

            VmValue[] stack = _frame.EvalStack;
            Array.Resize(ref stack, newSize);
            _frame.EvalStack = stack;
        }

        private void EnsureLocalCapacity(int requiredSize)
        {
            if (requiredSize <= _frame.Locals.Length)
                return;

            int oldSize = _frame.Locals.Length;
            int newSize = oldSize;
            while (newSize < requiredSize)
                newSize *= 2;

            VmCell[] locals = _frame.Locals;
            Array.Resize(ref locals, newSize);
            _frame.Locals = locals;
            for (int i = oldSize; i < _frame.Locals.Length; i++)
                _frame.Locals[i] = new VmCell();
        }

        private void EnsureArgCapacity(int requiredSize)
        {
            if (requiredSize <= _frame.Args.Length)
                return;

            int oldSize = _frame.Args.Length;
            int newSize = Math.Max(1, oldSize);
            while (newSize < requiredSize)
                newSize *= 2;

            VmCell[] args = _frame.Args;
            Array.Resize(ref args, newSize);
            _frame.Args = args;
            for (int i = oldSize; i < _frame.Args.Length; i++)
                _frame.Args[i] = new VmCell();
        }
    }
}
