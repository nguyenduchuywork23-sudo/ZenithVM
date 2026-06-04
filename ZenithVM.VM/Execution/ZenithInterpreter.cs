using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.ExceptionServices;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using ZenithVM.Shared;
using ZenithVM.VM.Protection;

namespace ZenithVM.VM.Execution
{
    public class ZenithInterpreter
    {
        private delegate void OpcodeHandler();
        private readonly Dictionary<byte, OpcodeHandler> _dispatchTable = new Dictionary<byte, OpcodeHandler>();
        private const int BytecodeMagic = unchecked((int)0x32564D5A); // 'ZVM2'
        private const int BytecodeVersion = 2;

        private readonly VirtualMemory _memory;
        private readonly byte[] _bytecode;
        private readonly uint _seed;
        private readonly Module _hostModule;
        private readonly Dictionary<byte, ZenOpcode> _decodedOpcodeMap = new Dictionary<byte, ZenOpcode>();
        private readonly Dictionary<Type, int> _sizeofCache = new Dictionary<Type, int>();
        private readonly Dictionary<MethodInfo, Func<object, object?[]?, object?>> _nonVirtualInvokerCache =
            new Dictionary<MethodInfo, Func<object, object?[]?, object?>>();
        private readonly Dictionary<VmReference, ulong> _referenceAddresses = new Dictionary<VmReference, ulong>();
        private readonly Dictionary<ulong, VmReference> _addressReferences = new Dictionary<ulong, VmReference>();
        private readonly Dictionary<object, Dictionary<int, VmTypedReference>> _typedReferenceBindings =
            new Dictionary<object, Dictionary<int, VmTypedReference>>(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<(long First, long Second), VmTypedReference> _typedReferencePayloadMap =
            new Dictionary<(long First, long Second), VmTypedReference>();
        private readonly List<VmEhRegion> _ehRegions = new List<VmEhRegion>();
        private readonly Queue<string> _executionTrace = new Queue<string>();
        private int _ip;
        private int _codeStart;
        private int _codeEnd;
        private int _currentOpcodeIp;
        private bool _isRunning;
        private uint _rollingKey;
        private ulong _nextSyntheticAddress = 1;
        private long _nextTypedReferencePayloadId = 1;
        private Exception? _lastThrownException;
        private VmCell[] _args;
        private VmFrame? _currentFrame;
        private readonly MethodBase? _callerMethod;
        private readonly VmTokenResolver _resolver;

        private abstract class VmReference
        {
            protected VmReference(Type? valueType)
            {
                ValueType = valueType;
            }

            public Type? ValueType { get; }
            public abstract object? GetValue();
            public abstract void SetValue(object? value);
        }

        private sealed class DelegateReference : VmReference
        {
            private readonly Func<object?> _getter;
            private readonly Action<object?> _setter;

            public DelegateReference(Type? valueType, Func<object?> getter, Action<object?> setter)
                : base(valueType)
            {
                _getter = getter;
                _setter = setter;
            }

            public override object? GetValue() => _getter();
            public override void SetValue(object? value) => _setter(value);
        }

        private readonly struct ByRefBinding
        {
            public ByRefBinding(int index, VmReference reference, Type elementType)
            {
                Index = index;
                Reference = reference;
                ElementType = elementType;
            }

            public int Index { get; }
            public VmReference Reference { get; }
            public Type ElementType { get; }
        }

        private sealed class VmTypedReference
        {
            public VmTypedReference(VmReference reference, Type referencedType)
            {
                Reference = reference;
                ReferencedType = referencedType;
            }

            public VmReference Reference { get; }
            public Type ReferencedType { get; }
        }

        private sealed class ReferenceEqualityComparer : IEqualityComparer<object>
        {
            public static readonly ReferenceEqualityComparer Instance = new ReferenceEqualityComparer();
            public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }

        public ZenithInterpreter(byte[] encryptedBytecode, uint seed, Module hostModule, MethodBase? callerMethod = null)
        {
            _bytecode = encryptedBytecode;
            _seed = seed;
            _hostModule = hostModule ?? typeof(ZenithInterpreter).Module;
            _callerMethod = callerMethod;
            _resolver = new VmTokenResolver(_hostModule);
            _rollingKey = seed;
            _memory = new VirtualMemory();
            _args = Array.Empty<VmCell>();
            _ip = 0;
            _isRunning = true;
            InitializeDispatchTable();
        }

        private void InitializeDispatchTable()
        {
            var opcodes = (ZenOpcode[])Enum.GetValues(typeof(ZenOpcode));
            var rand = new Random((int)_seed);
            var availableValues = new List<byte>(256);
            for (int i = 0; i < 256; i++)
                availableValues.Add((byte)i);

            var isaMap = new Dictionary<ZenOpcode, byte>();
            foreach (var op in opcodes)
            {
                int index = rand.Next(availableValues.Count);
                isaMap[op] = availableValues[index];
                availableValues.RemoveAt(index);
            }

            _decodedOpcodeMap.Clear();
            foreach (var kv in isaMap)
                _decodedOpcodeMap[kv.Value] = kv.Key;

            _dispatchTable[isaMap[ZenOpcode.NOP]] = () => { };
            _dispatchTable[isaMap[ZenOpcode.POP]] = () => _memory.Pop();
            _dispatchTable[isaMap[ZenOpcode.DUP]] = () =>
            {
                var val = _memory.Pop();
                _memory.Push(val);
                _memory.Push(val);
            };

            _dispatchTable[isaMap[ZenOpcode.LDC_I4]] = () => _memory.Push(ReadInt());
            _dispatchTable[isaMap[ZenOpcode.LDC_I8]] = () => _memory.Push(ReadLong());
            _dispatchTable[isaMap[ZenOpcode.LDC_R4]] = () =>
            {
                int bits = ReadInt();
                _memory.Push(BitConverter.ToSingle(BitConverter.GetBytes(bits), 0));
            };
            _dispatchTable[isaMap[ZenOpcode.LDC_R8]] = () =>
            {
                long bits = ReadLong();
                _memory.Push(BitConverter.ToDouble(BitConverter.GetBytes(bits), 0));
            };
            _dispatchTable[isaMap[ZenOpcode.LDSTR]] = () => _memory.Push(ReadString());
            _dispatchTable[isaMap[ZenOpcode.LDNULL]] = () => _memory.Push(null);

            _dispatchTable[isaMap[ZenOpcode.LDARG]] = () =>
            {
                int index = ReadInt();
                if (index < 0 || index >= _args.Length)
                    throw new IndexOutOfRangeException($"LDARG index {index} is out of range.");

                if (TryGetByRefArgumentElementType(index, out Type byRefElementType))
                {
                    _memory.Push(CreateArgumentReference(index, byRefElementType));
                    return;
                }

                Type? argumentType = GetArgumentValueType(index);
                if (argumentType != null && argumentType.IsPointer)
                {
                    _memory.Push(ConvertRuntimeValueToVm(GetArgumentValue(index), argumentType, $"LDARG[{index}]"));
                    return;
                }

                _memory.Push(GetArgumentValue(index));
            };
            _dispatchTable[isaMap[ZenOpcode.STARG]] = () =>
            {
                int index = ReadInt();
                if (index < 0 || index >= _args.Length)
                    throw new IndexOutOfRangeException($"STARG index {index} is out of range.");

                object? rawValue = _memory.Pop();
                if (TryGetByRefArgumentElementType(index, out Type byRefElementType))
                {
                    if (rawValue is VmReference referenceValue)
                        SetArgumentValue(index, CoerceValue(referenceValue.GetValue(), byRefElementType, $"STARG[{index}]"));
                    else
                        SetArgumentValue(index, CoerceValue(rawValue, byRefElementType, $"STARG[{index}]"));
                }
                else
                {
                    Type? declaredType = GetArgumentValueType(index);
                    if (declaredType == null)
                    {
                        SetArgumentValue(index, rawValue);
                    }
                    else if (declaredType.IsPointer)
                    {
                        SetArgumentValue(index, ConvertRuntimeValueToVm(rawValue, declaredType, $"STARG[{index}]"));
                    }
                    else
                    {
                        SetArgumentValue(index, CoerceValue(rawValue, declaredType, $"STARG[{index}]"));
                    }
                }
            };
            _dispatchTable[isaMap[ZenOpcode.LDLOC]] = () => _memory.Push(_memory.GetLocal(ReadInt()));
            _dispatchTable[isaMap[ZenOpcode.STLOC]] = () => _memory.SetLocal(ReadInt(), _memory.Pop());
            _dispatchTable[isaMap[ZenOpcode.LDARGA]] = () =>
            {
                int index = ReadInt();
                if (index < 0 || index >= _args.Length)
                    throw new IndexOutOfRangeException($"LDARGA index {index} is out of range.");

                _memory.Push(CreateArgumentReference(index, GetArgumentValueType(index)));
            };
            _dispatchTable[isaMap[ZenOpcode.LDLOCA]] = () =>
            {
                int index = ReadInt();
                _memory.Push(CreateLocalReference(index));
            };

            _dispatchTable[isaMap[ZenOpcode.ADD]] = () =>
            {
                object right = PopRequired("ADD");
                object left = PopRequired("ADD");
                _memory.Push(AddValues(left, right));
            };
            _dispatchTable[isaMap[ZenOpcode.SUB]] = () =>
            {
                object right = PopRequired("SUB");
                object left = PopRequired("SUB");
                _memory.Push(SubtractValues(left, right));
            };
            _dispatchTable[isaMap[ZenOpcode.MUL]] = () =>
            {
                dynamic b = PopRequired("MUL");
                dynamic a = PopRequired("MUL");
                _memory.Push(a * b);
            };
            _dispatchTable[isaMap[ZenOpcode.DIV]] = () =>
            {
                dynamic b = PopRequired("DIV");
                dynamic a = PopRequired("DIV");
                _memory.Push(a / b);
            };
            _dispatchTable[isaMap[ZenOpcode.DIV_UN]] = () =>
            {
                object right = PopRequired("DIV_UN");
                object left = PopRequired("DIV_UN");
                _memory.Push(DivUnsigned(left, right));
            };
            _dispatchTable[isaMap[ZenOpcode.REM]] = () =>
            {
                dynamic b = PopRequired("REM");
                dynamic a = PopRequired("REM");
                _memory.Push(a % b);
            };
            _dispatchTable[isaMap[ZenOpcode.REM_UN]] = () =>
            {
                object right = PopRequired("REM_UN");
                object left = PopRequired("REM_UN");
                _memory.Push(RemainderUnsigned(left, right));
            };
            _dispatchTable[isaMap[ZenOpcode.NEG]] = () =>
            {
                dynamic a = PopRequired("NEG");
                _memory.Push(-a);
            };
            _dispatchTable[isaMap[ZenOpcode.AND]] = () =>
            {
                dynamic b = PopRequired("AND");
                dynamic a = PopRequired("AND");
                _memory.Push(a & b);
            };
            _dispatchTable[isaMap[ZenOpcode.OR]] = () =>
            {
                dynamic b = PopRequired("OR");
                dynamic a = PopRequired("OR");
                _memory.Push(a | b);
            };
            _dispatchTable[isaMap[ZenOpcode.XOR]] = () =>
            {
                dynamic b = PopRequired("XOR");
                dynamic a = PopRequired("XOR");
                _memory.Push(a ^ b);
            };
            _dispatchTable[isaMap[ZenOpcode.NOT]] = () =>
            {
                dynamic a = PopRequired("NOT");
                _memory.Push(~a);
            };
            _dispatchTable[isaMap[ZenOpcode.SHL]] = () =>
            {
                dynamic b = PopRequired("SHL");
                dynamic a = PopRequired("SHL");
                _memory.Push(a << b);
            };
            _dispatchTable[isaMap[ZenOpcode.SHR]] = () =>
            {
                dynamic b = PopRequired("SHR");
                dynamic a = PopRequired("SHR");
                _memory.Push(a >> b);
            };
            _dispatchTable[isaMap[ZenOpcode.SHR_UN]] = () =>
            {
                int shift = ConvertToInt32Unchecked(PopRequired("SHR_UN"));
                object value = PopRequired("SHR_UN");

                if (value is uint u32)
                    _memory.Push(u32 >> shift);
                else if (value is ulong u64)
                    _memory.Push(u64 >> shift);
                else if (value is int i32)
                    _memory.Push(unchecked((uint)i32) >> shift);
                else if (value is long i64)
                    _memory.Push(unchecked((ulong)i64) >> shift);
                else
                    _memory.Push(ToUInt64Bits(value) >> shift);
            };

            _dispatchTable[isaMap[ZenOpcode.CONV_I4]] = () =>
            {
                object value = PopRequired("CONV_I4");
                _memory.Push(ConvertToInt32Unchecked(value));
            };
            _dispatchTable[isaMap[ZenOpcode.CONV_I]] = () =>
            {
                object value = PopRequired("CONV_I");
                if (IntPtr.Size == 4)
                    _memory.Push(new IntPtr(ConvertToInt32Unchecked(value)));
                else
                    _memory.Push(new IntPtr(ConvertToInt64Unchecked(value)));
            };
            _dispatchTable[isaMap[ZenOpcode.CONV_I1]] = () =>
            {
                object value = PopRequired("CONV_I1");
                _memory.Push((int)(sbyte)ConvertToInt32Unchecked(value));
            };
            _dispatchTable[isaMap[ZenOpcode.CONV_I2]] = () =>
            {
                object value = PopRequired("CONV_I2");
                _memory.Push((int)(short)ConvertToInt32Unchecked(value));
            };
            _dispatchTable[isaMap[ZenOpcode.CONV_U4]] = () =>
            {
                object value = PopRequired("CONV_U4");
                _memory.Push(ToUInt32Bits(value));
            };
            _dispatchTable[isaMap[ZenOpcode.CONV_U2]] = () =>
            {
                object value = PopRequired("CONV_U2");
                _memory.Push((int)(ToUInt32Bits(value) & 0xFFFF));
            };
            _dispatchTable[isaMap[ZenOpcode.CONV_U1]] = () =>
            {
                object value = PopRequired("CONV_U1");
                _memory.Push((int)(ToUInt32Bits(value) & 0xFF));
            };
            _dispatchTable[isaMap[ZenOpcode.CONV_I8]] = () =>
            {
                object value = PopRequired("CONV_I8");
                _memory.Push(ConvertToInt64Unchecked(value));
            };
            _dispatchTable[isaMap[ZenOpcode.CONV_U8]] = () =>
            {
                object value = PopRequired("CONV_U8");
                _memory.Push(ToUInt64Bits(value));
            };
            _dispatchTable[isaMap[ZenOpcode.CONV_U]] = () =>
            {
                object? value = _memory.Pop();
                if (value == null)
                {
                    _memory.Push(UIntPtr.Zero);
                    return;
                }

                if (value is VmReference reference)
                {
                    _memory.Push(GetSyntheticPointer(reference));
                    return;
                }

                if (UIntPtr.Size == 4)
                    _memory.Push(new UIntPtr(ToUInt32Bits(value)));
                else
                    _memory.Push(new UIntPtr(ToUInt64Bits(value)));
            };
            _dispatchTable[isaMap[ZenOpcode.CONV_R4]] = () =>
            {
                object value = PopRequired("CONV_R4");
                _memory.Push(Convert.ToSingle(value, CultureInfo.InvariantCulture));
            };
            _dispatchTable[isaMap[ZenOpcode.CONV_R8]] = () =>
            {
                object value = PopRequired("CONV_R8");
                _memory.Push(Convert.ToDouble(value, CultureInfo.InvariantCulture));
            };
            _dispatchTable[isaMap[ZenOpcode.CONV_R_UN]] = () =>
            {
                object value = PopRequired("CONV_R_UN");
                if (Uses64BitComparison(value, value))
                    _memory.Push((double)ToUInt64Bits(value));
                else
                    _memory.Push((double)ToUInt32Bits(value));
            };

            _dispatchTable[isaMap[ZenOpcode.LDLEN]] = () =>
            {
                object arrValue = PopRequired("LDLEN");
                if (arrValue is Array arr)
                    _memory.Push(arr.Length);
                else
                    throw new InvalidOperationException("LDLEN expects an array instance.");
            };
            _dispatchTable[isaMap[ZenOpcode.LDELEM_U1]] = () =>
            {
                int index = ConvertToInt32Unchecked(PopRequired("LDELEM_U1"));
                object arrayValue = PopRequired("LDELEM_U1");

                if (arrayValue is byte[] bytes)
                {
                    _memory.Push((int)bytes[index]);
                    return;
                }

                if (arrayValue is bool[] booleans)
                {
                    _memory.Push(booleans[index] ? 1 : 0);
                    return;
                }

                if (arrayValue is Array arr)
                {
                    object? value = arr.GetValue(index);
                    _memory.Push(value == null ? 0 : Convert.ToInt32(Convert.ToByte(value, CultureInfo.InvariantCulture)));
                    return;
                }

                throw new InvalidOperationException("LDELEM_U1 expects an array instance.");
            };
            _dispatchTable[isaMap[ZenOpcode.LDELEM_U4]] = () =>
            {
                int index = ConvertToInt32Unchecked(PopRequired("LDELEM_U4"));
                object arrayValue = PopRequired("LDELEM_U4");

                if (arrayValue is uint[] uints)
                {
                    _memory.Push(uints[index]);
                    return;
                }

                if (arrayValue is int[] ints)
                {
                    _memory.Push(unchecked((uint)ints[index]));
                    return;
                }

                if (arrayValue is Array arr)
                {
                    object? value = arr.GetValue(index);
                    _memory.Push(value == null ? 0u : ToUInt32Bits(value));
                    return;
                }

                throw new InvalidOperationException("LDELEM_U4 expects an array instance.");
            };
            _dispatchTable[isaMap[ZenOpcode.LDELEM_I4]] = () =>
            {
                int index = ConvertToInt32Unchecked(PopRequired("LDELEM_I4"));
                object arrayValue = PopRequired("LDELEM_I4");

                if (arrayValue is int[] ints)
                {
                    _memory.Push(ints[index]);
                    return;
                }

                if (arrayValue is uint[] uints)
                {
                    _memory.Push(unchecked((int)uints[index]));
                    return;
                }

                if (arrayValue is Array arr)
                {
                    object? value = arr.GetValue(index);
                    _memory.Push(value == null ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture));
                    return;
                }

                throw new InvalidOperationException("LDELEM_I4 expects an array instance.");
            };
            _dispatchTable[isaMap[ZenOpcode.LDELEM_I]] = () =>
            {
                int index = ConvertToInt32Unchecked(PopRequired("LDELEM_I"));
                object arrayValue = PopRequired("LDELEM_I");

                if (arrayValue is Array arr)
                {
                    object? value = arr.GetValue(index);
                    if (value == null)
                    {
                        _memory.Push(IntPtr.Zero);
                        return;
                    }

                    _memory.Push(ToIntPtr(value, "LDELEM_I"));
                    return;
                }

                throw new InvalidOperationException("LDELEM_I expects an array instance.");
            };
            _dispatchTable[isaMap[ZenOpcode.LDELEM_REF]] = () =>
            {
                int index = ConvertToInt32Unchecked(PopRequired("LDELEM_REF"));
                object arrayValue = PopRequired("LDELEM_REF");

                if (arrayValue is object?[] objectArray)
                {
                    _memory.Push(objectArray[index]);
                    return;
                }

                if (arrayValue is Array arr)
                {
                    _memory.Push(arr.GetValue(index));
                    return;
                }

                throw new InvalidOperationException("LDELEM_REF expects an array instance.");
            };
            _dispatchTable[isaMap[ZenOpcode.LDELEM]] = () =>
            {
                int typeToken = ReadInt();
                int index = ConvertToInt32Unchecked(PopRequired("LDELEM"));
                object arrayValue = PopRequired("LDELEM");

                if (arrayValue is not Array arr)
                    throw new InvalidOperationException("LDELEM expects an array instance.");

                Type elementType;
                try
                {
                    elementType = ResolveType(typeToken);
                }
                catch
                {
                    elementType = arr.GetType().GetElementType() ?? typeof(object);
                }

                object? value = arr.GetValue(index);
                if (elementType.IsPointer)
                {
                    _memory.Push(ConvertRuntimeValueToVm(value, elementType, $"LDELEM element={elementType.FullName}"));
                    return;
                }

                _memory.Push(elementType.IsValueType
                    ? CoerceValue(value, elementType, $"LDELEM element={elementType.FullName}")
                    : value);
            };
            _dispatchTable[isaMap[ZenOpcode.LDTOKEN]] = () =>
            {
                int metadataToken = ReadInt();
                _memory.Push(ResolveTokenHandle(metadataToken));
            };
            _dispatchTable[isaMap[ZenOpcode.LDFTN]] = () =>
            {
                int metadataToken = ReadInt();
                MethodBase method = ResolveMethod(metadataToken);
                _memory.Push(method.MethodHandle.GetFunctionPointer());
            };
            _dispatchTable[isaMap[ZenOpcode.LDVIRTFTN]] = () =>
            {
                int metadataToken = ReadInt();
                MethodBase methodBase = ResolveMethod(metadataToken);
                if (methodBase is not MethodInfo method)
                    throw new InvalidOperationException($"Resolved token 0x{metadataToken:X8} is not a method.");

                object instance = PopRequired("LDVIRTFTN");
                if (instance is VmReference referenceInstance)
                    instance = referenceInstance.GetValue()!;

                if (instance == null)
                    throw new NullReferenceException("LDVIRTFTN target instance is null.");

                MethodInfo targetMethod = ResolveVirtualMethodTarget(instance, method, "LDVIRTFTN");
                _memory.Push(targetMethod.MethodHandle.GetFunctionPointer());
            };
            _dispatchTable[isaMap[ZenOpcode.MKREFANY]] = () =>
            {
                int typeToken = ReadInt();
                Type referencedType = ResolveType(typeToken);
                VmReference reference = RequireReference(_memory.Pop(), "MKREFANY");
                _memory.Push(new VmTypedReference(reference, referencedType));
            };
            _dispatchTable[isaMap[ZenOpcode.REFANYTYPE]] = () =>
            {
                object? typedRef = _memory.Pop();
                if (typedRef is not VmTypedReference vmTypedRef)
                    throw new InvalidOperationException("REFANYTYPE expects a typed-reference operand.");

                _memory.Push(vmTypedRef.ReferencedType.TypeHandle);
            };
            _dispatchTable[isaMap[ZenOpcode.SIZEOF]] = () =>
            {
                int typeToken = ReadInt();
                Type targetType = ResolveType(typeToken);
                _memory.Push(GetTypeSize(targetType));
            };
            _dispatchTable[isaMap[ZenOpcode.BOX]] = () =>
            {
                int typeToken = ReadInt();
                Type valueType = ResolveType(typeToken);
                object? rawValue = _memory.Pop();

                if (rawValue == null)
                {
                    _memory.Push(null);
                    return;
                }

                if (valueType.IsValueType && !valueType.IsInstanceOfType(rawValue))
                    rawValue = CoerceValue(rawValue, valueType, $"BOX type={valueType.FullName}");

                _memory.Push(rawValue);
            };
            _dispatchTable[isaMap[ZenOpcode.CASTCLASS]] = () =>
            {
                int typeToken = ReadInt();
                Type targetType = ResolveType(typeToken);
                object? value = _memory.Pop();

                if (value == null)
                {
                    _memory.Push(null);
                    return;
                }

                if (!targetType.IsInstanceOfType(value))
                    throw new InvalidCastException($"CASTCLASS failed: {value.GetType().FullName} -> {targetType.FullName}.");

                _memory.Push(value);
            };
            _dispatchTable[isaMap[ZenOpcode.ISINST]] = () =>
            {
                int typeToken = ReadInt();
                Type targetType = ResolveType(typeToken);
                object? value = _memory.Pop();
                _memory.Push(value != null && targetType.IsInstanceOfType(value) ? value : null);
            };
            _dispatchTable[isaMap[ZenOpcode.UNBOX_ANY]] = () =>
            {
                int typeToken = ReadInt();
                Type targetType = ResolveType(typeToken);
                object? value = _memory.Pop();
                _memory.Push(CoerceValue(value, targetType, $"UNBOX_ANY type={targetType.FullName}"));
            };
            _dispatchTable[isaMap[ZenOpcode.NEWARR]] = () =>
            {
                int typeToken = ReadInt();
                int length = ConvertToInt32Unchecked(PopRequired("NEWARR"));
                Type elementType = ResolveType(typeToken);
                _memory.Push(Array.CreateInstance(elementType, length));
            };

            _dispatchTable[isaMap[ZenOpcode.LDFLD]] = () => LoadField(ReadInt(), isStatic: false);
            _dispatchTable[isaMap[ZenOpcode.STFLD]] = () => StoreField(ReadInt(), isStatic: false);
            _dispatchTable[isaMap[ZenOpcode.LDSFLD]] = () => LoadField(ReadInt(), isStatic: true);
            _dispatchTable[isaMap[ZenOpcode.STSFLD]] = () => StoreField(ReadInt(), isStatic: true);
            _dispatchTable[isaMap[ZenOpcode.LDFLDA]] = () =>
            {
                int metadataToken = ReadInt();
                FieldInfo field = ResolveField(metadataToken);
                if (field.IsStatic)
                {
                    _memory.Push(GetFieldRef(instanceSource: null, field, isStatic: true));
                    return;
                }

                object? instanceSource = _memory.Pop();
                _memory.Push(GetFieldRef(instanceSource, field, isStatic: false));
            };
            _dispatchTable[isaMap[ZenOpcode.LDELEMA]] = () =>
            {
                int typeToken = ReadInt();
                int index = ConvertToInt32Unchecked(PopRequired("LDELEMA"));
                object arrayValue = PopRequired("LDELEMA");

                if (arrayValue is not Array arr)
                    throw new InvalidOperationException("LDELEMA expects an array instance.");

                Type elementType;
                try
                {
                    elementType = ResolveType(typeToken);
                }
                catch
                {
                    elementType = arr.GetType().GetElementType() ?? typeof(object);
                }

                _memory.Push(GetArrayElementRef(arr, index, elementType));
            };
            _dispatchTable[isaMap[ZenOpcode.LDOBJ]] = () =>
            {
                int typeToken = ReadInt();
                Type objectType = ResolveType(typeToken);
                VmReference reference = RequireReference(_memory.Pop(), "LDOBJ");
                object? value = LoadIndirect(reference);
                if (objectType == typeof(TypedReference))
                {
                    if (!TryResolveTypedReference(value, out VmTypedReference? typedReference))
                        throw new InvalidOperationException("LDOBJ type=TypedReference expects a typed-reference payload.");

                    _memory.Push(typedReference);
                    return;
                }

                if (objectType.IsPointer)
                    _memory.Push(ConvertRuntimeValueToVm(value, objectType, $"LDOBJ type={objectType.FullName}"));
                else
                    _memory.Push(CoerceValue(value, objectType, $"LDOBJ type={objectType.FullName}"));
            };
            _dispatchTable[isaMap[ZenOpcode.LDIND_I4]] = () =>
            {
                VmReference reference = RequireReference(_memory.Pop(), "LDIND_I4");
                object? value = LoadIndirect(reference);
                _memory.Push(value == null ? 0 : ConvertToInt32Unchecked(value));
            };
            _dispatchTable[isaMap[ZenOpcode.LDIND_U1]] = () =>
            {
                VmReference reference = RequireReference(_memory.Pop(), "LDIND_U1");
                object? value = LoadIndirect(reference);
                uint raw = value == null ? 0u : (uint)Convert.ToByte(value, CultureInfo.InvariantCulture);
                _memory.Push((int)raw);
            };
            _dispatchTable[isaMap[ZenOpcode.LDIND_U2]] = () =>
            {
                VmReference reference = RequireReference(_memory.Pop(), "LDIND_U2");
                object? value = LoadIndirect(reference);
                uint raw = value == null ? 0u : (uint)Convert.ToUInt16(value, CultureInfo.InvariantCulture);
                _memory.Push((int)raw);
            };
            _dispatchTable[isaMap[ZenOpcode.LDIND_U4]] = () =>
            {
                VmReference reference = RequireReference(_memory.Pop(), "LDIND_U4");
                object? value = LoadIndirect(reference);
                _memory.Push(value == null ? 0u : ToUInt32Bits(value));
            };
            _dispatchTable[isaMap[ZenOpcode.LDIND_I8]] = () =>
            {
                VmReference reference = RequireReference(_memory.Pop(), "LDIND_I8");
                object? value = LoadIndirect(reference);
                _memory.Push(value == null ? 0L : ConvertToInt64Unchecked(value));
            };
            _dispatchTable[isaMap[ZenOpcode.LDIND_I]] = () =>
            {
                VmReference reference = RequireReference(_memory.Pop(), "LDIND_I");
                object? value = LoadIndirect(reference);
                if (value == null)
                {
                    _memory.Push(IntPtr.Zero);
                    return;
                }

                if (value is IntPtr native)
                {
                    _memory.Push(native);
                    return;
                }

                if (value is UIntPtr unative)
                {
                    _memory.Push(UIntPtr.Size == 4
                        ? new IntPtr(unchecked((int)unative.ToUInt64()))
                        : new IntPtr(unchecked((long)unative.ToUInt64())));
                    return;
                }

                if (IntPtr.Size == 4)
                    _memory.Push(new IntPtr(ConvertToInt32Unchecked(value)));
                else
                    _memory.Push(new IntPtr(ConvertToInt64Unchecked(value)));
            };
            _dispatchTable[isaMap[ZenOpcode.STIND_I4]] = () =>
            {
                object? rawValue = _memory.Pop();
                VmReference reference = RequireReference(_memory.Pop(), "STIND_I4");
                int value = rawValue == null ? 0 : ConvertToInt32Unchecked(rawValue);
                StoreIndirect(reference, value);
            };
            _dispatchTable[isaMap[ZenOpcode.STIND_I8]] = () =>
            {
                object? rawValue = _memory.Pop();
                VmReference reference = RequireReference(_memory.Pop(), "STIND_I8");
                long value = rawValue == null ? 0L : ConvertToInt64Unchecked(rawValue);
                StoreIndirect(reference, value);
            };
            _dispatchTable[isaMap[ZenOpcode.STIND_I1]] = () =>
            {
                object? rawValue = _memory.Pop();
                VmReference reference = RequireReference(_memory.Pop(), "STIND_I1");
                int value = rawValue == null ? 0 : ConvertToInt32Unchecked(rawValue);
                StoreIndirect(reference, (byte)(value & 0xFF));
            };
            _dispatchTable[isaMap[ZenOpcode.STIND_I2]] = () =>
            {
                object? rawValue = _memory.Pop();
                VmReference reference = RequireReference(_memory.Pop(), "STIND_I2");
                int value = rawValue == null ? 0 : ConvertToInt32Unchecked(rawValue);
                StoreIndirect(reference, (short)(value & 0xFFFF));
            };
            _dispatchTable[isaMap[ZenOpcode.STIND_I]] = () =>
            {
                object? rawValue = _memory.Pop();
                VmReference reference = RequireReference(_memory.Pop(), "STIND_I");
                if (rawValue == null)
                {
                    StoreIndirect(reference, IntPtr.Zero);
                    return;
                }

                if (rawValue is IntPtr || rawValue is UIntPtr)
                {
                    StoreIndirect(reference, rawValue);
                    return;
                }

                if (IntPtr.Size == 4)
                    StoreIndirect(reference, new IntPtr(ConvertToInt32Unchecked(rawValue)));
                else
                    StoreIndirect(reference, new IntPtr(ConvertToInt64Unchecked(rawValue)));
            };
            _dispatchTable[isaMap[ZenOpcode.STOBJ]] = () =>
            {
                int typeToken = ReadInt();
                Type objectType = ResolveType(typeToken);
                object? rawValue = _memory.Pop();
                VmReference reference = RequireReference(_memory.Pop(), "STOBJ");
                if (objectType == typeof(TypedReference))
                {
                    if (!TryResolveTypedReference(rawValue, out VmTypedReference? typedReference))
                        throw new InvalidOperationException("STOBJ type=TypedReference expects a typed-reference operand.");

                    StoreIndirect(reference, typedReference);
                    return;
                }

                if (objectType.IsPointer)
                    StoreIndirect(reference, ConvertRuntimeValueToVm(rawValue, objectType, $"STOBJ type={objectType.FullName}"));
                else
                    StoreIndirect(reference, CoerceValue(rawValue, objectType, $"STOBJ type={objectType.FullName}"));
            };
            _dispatchTable[isaMap[ZenOpcode.INITOBJ]] = () =>
            {
                int typeToken = ReadInt();
                Type initType = ResolveType(typeToken);
                VmReference reference = RequireReference(_memory.Pop(), "INITOBJ");
                object? defaultValue = initType.IsValueType ? Activator.CreateInstance(initType) : null;
                StoreIndirect(reference, defaultValue);
            };
            _dispatchTable[isaMap[ZenOpcode.STELEM_REF]] = () =>
            {
                object? value = _memory.Pop();
                int index = ConvertToInt32Unchecked(PopRequired("STELEM_REF"));
                object arrayValue = PopRequired("STELEM_REF");

                if (arrayValue is object?[] objectArray)
                {
                    objectArray[index] = value;
                    return;
                }

                if (arrayValue is Array arr)
                {
                    Type elementType = arr.GetType().GetElementType() ?? typeof(object);
                    arr.SetValue(CoerceValue(value, elementType, $"STELEM_REF element={elementType.FullName}"), index);
                    return;
                }

                throw new InvalidOperationException("STELEM_REF expects an array instance.");
            };
            _dispatchTable[isaMap[ZenOpcode.STELEM_I1]] = () =>
            {
                object? rawValue = _memory.Pop();
                int index = ConvertToInt32Unchecked(PopRequired("STELEM_I1"));
                object arrayValue = PopRequired("STELEM_I1");
                int value = rawValue == null ? 0 : Convert.ToInt32(Convert.ToByte(rawValue, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

                if (arrayValue is byte[] bytes)
                {
                    bytes[index] = (byte)value;
                    return;
                }

                if (arrayValue is sbyte[] sbytes)
                {
                    sbytes[index] = unchecked((sbyte)value);
                    return;
                }

                if (arrayValue is bool[] bools)
                {
                    bools[index] = value != 0;
                    return;
                }

                if (arrayValue is Array arr)
                {
                    Type elementType = arr.GetType().GetElementType() ?? typeof(byte);
                    arr.SetValue(CoerceValue((byte)value, elementType, $"STELEM_I1 element={elementType.FullName}"), index);
                    return;
                }

                throw new InvalidOperationException("STELEM_I1 expects an array instance.");
            };
            _dispatchTable[isaMap[ZenOpcode.STELEM_I4]] = () =>
            {
                object? rawValue = _memory.Pop();
                int index = ConvertToInt32Unchecked(PopRequired("STELEM_I4"));
                object arrayValue = PopRequired("STELEM_I4");
                int value = rawValue == null ? 0 : Convert.ToInt32(rawValue, CultureInfo.InvariantCulture);

                if (arrayValue is int[] ints)
                {
                    ints[index] = value;
                    return;
                }

                if (arrayValue is uint[] uints)
                {
                    uints[index] = unchecked((uint)value);
                    return;
                }

                if (arrayValue is Array arr)
                {
                    Type elementType = arr.GetType().GetElementType() ?? typeof(int);
                    arr.SetValue(CoerceValue(value, elementType, $"STELEM_I4 element={elementType.FullName}"), index);
                    return;
                }

                throw new InvalidOperationException("STELEM_I4 expects an array instance.");
            };
            _dispatchTable[isaMap[ZenOpcode.STELEM]] = () =>
            {
                int typeToken = ReadInt();
                object? rawValue = _memory.Pop();
                int index = ConvertToInt32Unchecked(PopRequired("STELEM"));
                object arrayValue = PopRequired("STELEM");

                if (arrayValue is not Array arr)
                    throw new InvalidOperationException("STELEM expects an array instance.");

                Type elementType;
                try
                {
                    elementType = ResolveType(typeToken);
                }
                catch
                {
                    elementType = arr.GetType().GetElementType() ?? typeof(object);
                }

                if (elementType.IsPointer)
                    arr.SetValue(ConvertVmValueToRuntime(rawValue, elementType, $"STELEM element={elementType.FullName}"), index);
                else
                    arr.SetValue(CoerceValue(rawValue, elementType, $"STELEM element={elementType.FullName}"), index);
            };

            _dispatchTable[isaMap[ZenOpcode.CEQ]] = () =>
            {
                var b = _memory.Pop();
                var a = _memory.Pop();
                _memory.Push(Equals(a, b) ? 1 : 0);
            };
            _dispatchTable[isaMap[ZenOpcode.CGT]] = () =>
            {
                dynamic b = PopRequired("CGT");
                dynamic a = PopRequired("CGT");
                _memory.Push(a > b ? 1 : 0);
            };
            _dispatchTable[isaMap[ZenOpcode.CGT_UN]] = () =>
            {
                object right = PopRequired("CGT_UN");
                object left = PopRequired("CGT_UN");

                if (IsFloatLike(left) || IsFloatLike(right))
                {
                    double lhs = Convert.ToDouble(left, CultureInfo.InvariantCulture);
                    double rhs = Convert.ToDouble(right, CultureInfo.InvariantCulture);
                    _memory.Push(double.IsNaN(lhs) || double.IsNaN(rhs) || lhs > rhs ? 1 : 0);
                    return;
                }

                _memory.Push(CompareUnsigned(left, right) > 0 ? 1 : 0);
            };
            _dispatchTable[isaMap[ZenOpcode.CLT]] = () =>
            {
                dynamic b = PopRequired("CLT");
                dynamic a = PopRequired("CLT");
                _memory.Push(a < b ? 1 : 0);
            };
            _dispatchTable[isaMap[ZenOpcode.CLT_UN]] = () =>
            {
                object right = PopRequired("CLT_UN");
                object left = PopRequired("CLT_UN");

                if (IsFloatLike(left) || IsFloatLike(right))
                {
                    double lhs = Convert.ToDouble(left, CultureInfo.InvariantCulture);
                    double rhs = Convert.ToDouble(right, CultureInfo.InvariantCulture);
                    _memory.Push(double.IsNaN(lhs) || double.IsNaN(rhs) || lhs < rhs ? 1 : 0);
                    return;
                }

                _memory.Push(CompareUnsigned(left, right) < 0 ? 1 : 0);
            };

            _dispatchTable[isaMap[ZenOpcode.BR]] = () =>
            {
                int target = ReadInt();
                JumpTo(target);
            };
            _dispatchTable[isaMap[ZenOpcode.BR_TRUE]] = () =>
            {
                int target = ReadInt();
                object? cond = _memory.Pop();
                if (IsBranchConditionTrue(cond))
                    JumpTo(target);
            };
            _dispatchTable[isaMap[ZenOpcode.BR_FALSE]] = () =>
            {
                int target = ReadInt();
                object? cond = _memory.Pop();
                if (!IsBranchConditionTrue(cond))
                    JumpTo(target);
            };
            _dispatchTable[isaMap[ZenOpcode.BLT]] = () =>
            {
                int target = ReadInt();
                object right = PopRequired("BLT");
                object left = PopRequired("BLT");
                if (CompareSigned(left, right) < 0)
                    JumpTo(target);
            };
            _dispatchTable[isaMap[ZenOpcode.BLT_UN]] = () =>
            {
                int target = ReadInt();
                object right = PopRequired("BLT_UN");
                object left = PopRequired("BLT_UN");
                if (CompareUnsigned(left, right) < 0)
                    JumpTo(target);
            };
            _dispatchTable[isaMap[ZenOpcode.BLE]] = () =>
            {
                int target = ReadInt();
                object right = PopRequired("BLE");
                object left = PopRequired("BLE");
                if (CompareSigned(left, right) <= 0)
                    JumpTo(target);
            };
            _dispatchTable[isaMap[ZenOpcode.BLE_UN]] = () =>
            {
                int target = ReadInt();
                object right = PopRequired("BLE_UN");
                object left = PopRequired("BLE_UN");
                if (CompareUnsigned(left, right) <= 0)
                    JumpTo(target);
            };
            _dispatchTable[isaMap[ZenOpcode.BGT]] = () =>
            {
                int target = ReadInt();
                object right = PopRequired("BGT");
                object left = PopRequired("BGT");
                if (CompareSigned(left, right) > 0)
                    JumpTo(target);
            };
            _dispatchTable[isaMap[ZenOpcode.BGT_UN]] = () =>
            {
                int target = ReadInt();
                object right = PopRequired("BGT_UN");
                object left = PopRequired("BGT_UN");
                if (CompareUnsigned(left, right) > 0)
                    JumpTo(target);
            };
            _dispatchTable[isaMap[ZenOpcode.BGE]] = () =>
            {
                int target = ReadInt();
                object right = PopRequired("BGE");
                object left = PopRequired("BGE");
                if (CompareSigned(left, right) >= 0)
                    JumpTo(target);
            };
            _dispatchTable[isaMap[ZenOpcode.BGE_UN]] = () =>
            {
                int target = ReadInt();
                object right = PopRequired("BGE_UN");
                object left = PopRequired("BGE_UN");
                if (CompareUnsigned(left, right) >= 0)
                    JumpTo(target);
            };
            _dispatchTable[isaMap[ZenOpcode.BEQ]] = () =>
            {
                int target = ReadInt();
                object right = PopRequired("BEQ");
                object left = PopRequired("BEQ");
                if (ValuesEqualSignedAware(left, right))
                    JumpTo(target);
            };
            _dispatchTable[isaMap[ZenOpcode.BNE_UN]] = () =>
            {
                int target = ReadInt();
                object right = PopRequired("BNE_UN");
                object left = PopRequired("BNE_UN");
                if (!ValuesEqualUnsignedAware(left, right))
                    JumpTo(target);
            };
            _dispatchTable[isaMap[ZenOpcode.SWITCH]] = () =>
            {
                int caseCount = ReadInt();
                int index = ConvertToInt32Unchecked(PopRequired("SWITCH"));
                int selectedTarget = -1;

                for (int i = 0; i < caseCount; i++)
                {
                    int target = ReadInt();
                    if (i == index)
                        selectedTarget = target;
                }

                if (selectedTarget >= 0)
                    JumpTo(selectedTarget);
            };

            _dispatchTable[isaMap[ZenOpcode.CALL]] = () => InvokeMethod(ReadInt(), isVirtualCall: false);
            _dispatchTable[isaMap[ZenOpcode.CALLVIRT]] = () => InvokeMethod(ReadInt(), isVirtualCall: true);
            _dispatchTable[isaMap[ZenOpcode.NEWOBJ]] = () => InvokeConstructor(ReadInt());

            _dispatchTable[isaMap[ZenOpcode.THROW]] = () =>
            {
                object? thrown = _memory.Pop();
                if (thrown is Exception exception)
                {
                    _lastThrownException = exception;
                    ExceptionDispatchInfo.Capture(exception).Throw();
                }

                if (thrown == null)
                    throw new NullReferenceException("THROW operand is null.");

                throw new InvalidOperationException(thrown.ToString());
            };
            _dispatchTable[isaMap[ZenOpcode.LEAVE]] = () =>
            {
                int target = ReadInt();
                _ = ReadInt(); // legacy encoded finally target; EH metadata drives unwind.
                BeginLeave(_currentOpcodeIp, target);
            };
            _dispatchTable[isaMap[ZenOpcode.ENDFINALLY]] = () =>
            {
                CompleteFinally();
            };
            _dispatchTable[isaMap[ZenOpcode.RETHROW]] = () =>
            {
                Exception? currentException = _currentFrame?.EhState.CurrentException ?? _lastThrownException;
                if (currentException != null)
                    ExceptionDispatchInfo.Capture(currentException).Throw();

                throw new InvalidOperationException("RETHROW executed without an active exception.");
            };
            _dispatchTable[isaMap[ZenOpcode.RET]] = () => _isRunning = false;
            _dispatchTable[isaMap[ZenOpcode.EXIT]] = () => _isRunning = false;
        }

        public object? Run(object?[] args, object?[] locals)
        {
            VmFrame frame = VmFrame.FromRuntime(args, locals);
            return Run(frame);
        }

        public object? Run(VmFrame frame)
        {
            _currentFrame = frame ?? throw new ArgumentNullException(nameof(frame));
            _isRunning = true;
            _memory.LoadFrame(_currentFrame);
            _memory.Clear();
            _args = _currentFrame.Args;
            _lastThrownException = null;
            _currentFrame.EhState.Reset();
            _currentFrame.GenericContext.TypeArguments = ResolveCurrentTypeArguments();
            _currentFrame.GenericContext.MethodArguments = ResolveCurrentMethodArguments();

            InitializeMethodLayout();

            while (_isRunning && _ip < _codeEnd)
            {
                if (_ip % 20 == 0)
                    AntiAnalysis.DetectAndDie();

                int opIp = _ip;
                _currentOpcodeIp = opIp;
                byte decodedOp = ReadByte();
                if (_dispatchTable.TryGetValue(decodedOp, out var handler))
                {
                    int stackBefore = _memory.StackCount;
                    try
                    {
                        handler();
                        RecordTrace(opIp, decodedOp, stackBefore, _memory.StackCount);
                    }
                    catch (Exception ex)
                    {
                        if (TryHandleVmException(opIp, ex))
                            continue;

                        string opcodeName = _decodedOpcodeMap.TryGetValue(decodedOp, out var zenOp)
                            ? zenOp.ToString()
                            : "<unknown>";
                        string trace = string.Join(" | ", _executionTrace);
                        throw new InvalidOperationException(
                            $"VM execution error at IP={opIp}, opcode=0x{decodedOp:X2}({opcodeName}), stack={_memory.StackCount}: {ex.Message}. Trace={trace}",
                            ex);
                    }
                }
                else
                {
                    throw new InvalidOperationException($"Unknown VM opcode: 0x{decodedOp:X2} at IP={_ip - 1}.");
                }
            }

            return _memory.StackCount > 0 ? _memory.Pop() : null;
        }

        private void InitializeMethodLayout()
        {
            _ehRegions.Clear();
            _ip = 0;
            _rollingKey = _seed;
            _codeStart = 0;
            _codeEnd = _bytecode.Length;

            if (_bytecode.Length < 4)
                return;

            try
            {
                int magic = ReadInt();
                if (magic != BytecodeMagic)
                {
                    _ip = 0;
                    _rollingKey = _seed;
                    return;
                }

                if (_bytecode.Length < 20)
                {
                    _ip = 0;
                    _rollingKey = _seed;
                    _ehRegions.Clear();
                    return;
                }

                int version = ReadInt();
                if (version != BytecodeVersion)
                {
                    _ip = 0;
                    _rollingKey = _seed;
                    _ehRegions.Clear();
                    return;
                }

                int codeOffset = ReadInt();
                int codeLength = ReadInt();
                int ehCount = ReadInt();

                if (codeOffset < 0 || codeLength < 0 || ehCount < 0)
                    throw new InvalidDataException("Invalid VM method header.");

                _codeStart = codeOffset;
                _codeEnd = checked(codeOffset + codeLength);
                if (_codeStart > _bytecode.Length || _codeEnd > _bytecode.Length)
                    throw new InvalidDataException("VM method header points outside bytecode bounds.");

                for (int i = 0; i < ehCount; i++)
                {
                    var region = new VmEhRegion
                    {
                        Kind = (VmEhKind)ReadInt(),
                        TryStart = ReadInt(),
                        TryEnd = ReadInt(),
                        HandlerStart = ReadInt(),
                        HandlerEnd = ReadInt(),
                        FilterStart = ReadInt(),
                        CatchTypeToken = ReadInt()
                    };

                    if (region.TryEnd <= region.TryStart || region.HandlerEnd <= region.HandlerStart)
                        continue;

                    _ehRegions.Add(region);
                }

                if (_ip != _codeStart)
                {
                    _ip = _codeStart;
                    SyncRollingKey(_codeStart);
                }
            }
            catch (EndOfStreamException)
            {
                _ehRegions.Clear();
                _ip = 0;
                _rollingKey = _seed;
                _codeStart = 0;
                _codeEnd = _bytecode.Length;
            }
        }

        private static int RegionSpan(VmEhRegion region)
        {
            return region.TryEnd - region.TryStart;
        }

        private VmEhRegion? FindBestCatchRegion(int faultIp, Exception ex)
        {
            VmEhRegion? selected = null;
            int selectedSpan = int.MaxValue;

            for (int i = 0; i < _ehRegions.Count; i++)
            {
                VmEhRegion region = _ehRegions[i];
                if (region.Kind != VmEhKind.Catch)
                    continue;

                if (faultIp < region.TryStart || faultIp >= region.TryEnd)
                    continue;

                if (!DoesCatchRegionMatch(region, ex))
                    continue;

                int span = RegionSpan(region);
                if (selected == null || span < selectedSpan)
                {
                    selected = region;
                    selectedSpan = span;
                }
            }

            return selected;
        }

        private bool DoesCatchRegionMatch(VmEhRegion region, Exception ex)
        {
            if (region.CatchTypeToken == 0)
                return true;

            Type catchType = ResolveType(region.CatchTypeToken);
            return catchType.IsInstanceOfType(ex);
        }

        private int[] BuildFinallyPath(int sourceIp, int targetIp)
        {
            var handlers = new List<(int Span, int Start)>();

            for (int i = 0; i < _ehRegions.Count; i++)
            {
                VmEhRegion region = _ehRegions[i];
                if (region.Kind != VmEhKind.Finally)
                    continue;

                if (sourceIp < region.TryStart || sourceIp >= region.TryEnd)
                    continue;

                bool targetOutsideTry = targetIp < 0 || targetIp < region.TryStart || targetIp >= region.TryEnd;
                if (!targetOutsideTry)
                    continue;

                handlers.Add((RegionSpan(region), region.HandlerStart));
            }

            return handlers
                .OrderBy(item => item.Span)
                .Select(item => item.Start)
                .Distinct()
                .ToArray();
        }

        private void BeginLeave(int sourceIp, int targetIp)
        {
            VmEhState ehState = _currentFrame?.EhState ?? throw new InvalidOperationException("EH state is not initialized.");
            int[] finallyPath = BuildFinallyPath(sourceIp, targetIp);
            if (finallyPath.Length == 0)
            {
                JumpTo(targetIp);
                return;
            }

            var block = new VmProtectedBlock
            {
                Kind = VmEhKind.Finally,
                SourceIp = sourceIp,
                PendingLeaveTarget = targetIp,
                FinallyHandlers = finallyPath,
                NextFinallyIndex = 1,
                IsExceptionDispatch = false
            };

            ehState.PendingLeaveTarget = targetIp;
            ehState.Blocks.Push(block);
            JumpTo(finallyPath[0]);
        }

        private void CompleteFinally()
        {
            VmEhState ehState = _currentFrame?.EhState ?? throw new InvalidOperationException("EH state is not initialized.");
            if (ehState.Blocks.Count == 0)
                return;

            VmProtectedBlock block = ehState.Blocks.Peek();
            if (block.NextFinallyIndex < block.FinallyHandlers.Length)
            {
                int nextHandler = block.FinallyHandlers[block.NextFinallyIndex];
                block.NextFinallyIndex++;
                JumpTo(nextHandler);
                return;
            }

            ehState.Blocks.Pop();
            if (block.IsExceptionDispatch)
            {
                Exception? pendingException = block.PendingException ?? ehState.CurrentException;
                if (block.CatchTarget >= 0)
                {
                    if (pendingException != null)
                    {
                        _lastThrownException = pendingException;
                        ehState.CurrentException = pendingException;
                        _memory.Push(pendingException);
                    }

                    JumpTo(block.CatchTarget);
                    return;
                }

                ehState.CurrentException = pendingException;
                if (pendingException != null)
                    ExceptionDispatchInfo.Capture(pendingException).Throw();

                return;
            }

            if (block.PendingLeaveTarget >= 0)
            {
                ehState.PendingLeaveTarget = -1;
                JumpTo(block.PendingLeaveTarget);
            }
        }

        private bool TryHandleVmException(int faultIp, Exception ex)
        {
            if (_currentFrame == null)
                return false;

            VmEhState ehState = _currentFrame.EhState;
            VmEhRegion? catchRegion = FindBestCatchRegion(faultIp, ex);
            int catchTarget = catchRegion?.HandlerStart ?? -1;
            int[] finallyPath = BuildFinallyPath(faultIp, catchTarget);

            _lastThrownException = ex;
            ehState.CurrentException = ex;
            if (finallyPath.Length > 0)
            {
                var block = new VmProtectedBlock
                {
                    Kind = VmEhKind.Finally,
                    SourceIp = faultIp,
                    CatchTarget = catchTarget,
                    FinallyHandlers = finallyPath,
                    NextFinallyIndex = 1,
                    IsExceptionDispatch = true,
                    PendingException = ex
                };

                ehState.Blocks.Push(block);
                JumpTo(finallyPath[0]);
                return true;
            }

            if (catchRegion != null)
            {
                _memory.Push(ex);
                JumpTo(catchRegion.HandlerStart);
                return true;
            }

            return false;
        }

        private Type[] ResolveCurrentTypeArguments()
        {
            Type? declaringType = _callerMethod?.DeclaringType;
            if (declaringType == null)
                return Array.Empty<Type>();

            if (_callerMethod is { IsStatic: false } && declaringType.ContainsGenericParameters && _args.Length > 0)
            {
                object? instance = GetArgumentValue(0);
                if (instance != null)
                {
                    Type runtimeType = instance.GetType();
                    Type declaringGenericType = declaringType.IsGenericType
                        ? declaringType.GetGenericTypeDefinition()
                        : declaringType;

                    if (runtimeType.IsGenericType && runtimeType.GetGenericTypeDefinition() == declaringGenericType)
                    {
                        Type[] runtimeArgs = runtimeType.GetGenericArguments();
                        if (runtimeArgs.Length > 0)
                            return runtimeArgs;
                    }
                }
            }

            Type[] args = declaringType.GetGenericArguments();
            if (args.Length == 0)
                return Array.Empty<Type>();

            return TryInferGenericArguments(args, resolveMethodArguments: false) ?? args;
        }

        private Type[] ResolveCurrentMethodArguments()
        {
            if (_callerMethod == null || !_callerMethod.IsGenericMethod)
                return Array.Empty<Type>();

            Type[] args = _callerMethod.GetGenericArguments();
            if (args.Length == 0)
                return Array.Empty<Type>();

            return TryInferGenericArguments(args, resolveMethodArguments: true) ?? args;
        }

        private Type[]? TryInferGenericArguments(Type[] rawArguments, bool resolveMethodArguments)
        {
            if (rawArguments.Length == 0)
                return Array.Empty<Type>();

            bool needsInference = false;
            for (int i = 0; i < rawArguments.Length; i++)
            {
                if (rawArguments[i].ContainsGenericParameters)
                {
                    needsInference = true;
                    break;
                }
            }

            if (!needsInference)
                return rawArguments;

            Type? declaringType = _callerMethod?.DeclaringType;
            Type?[] inferredTypeArguments = declaringType == null
                ? Array.Empty<Type?>()
                : new Type?[declaringType.GetGenericArguments().Length];
            Type?[] inferredMethodArguments = _callerMethod == null || !_callerMethod.IsGenericMethod
                ? Array.Empty<Type?>()
                : new Type?[_callerMethod.GetGenericArguments().Length];

            PopulateGenericArgumentInferences(inferredTypeArguments, inferredMethodArguments);

            Type[] resolvedArguments = new Type[rawArguments.Length];
            bool changed = false;
            for (int i = 0; i < rawArguments.Length; i++)
            {
                Type resolved = rawArguments[i];
                Type? inferred = resolveMethodArguments
                    ? (i < inferredMethodArguments.Length ? inferredMethodArguments[i] : null)
                    : (i < inferredTypeArguments.Length ? inferredTypeArguments[i] : null);
                if (inferred != null)
                {
                    resolved = inferred;
                    changed = true;
                }

                resolvedArguments[i] = resolved;
            }

            return changed ? resolvedArguments : rawArguments;
        }

        private void PopulateGenericArgumentInferences(Type?[] inferredTypeArguments, Type?[] inferredMethodArguments)
        {
            if (_callerMethod == null)
                return;

            if (!_callerMethod.IsStatic && _args.Length > 0 && _callerMethod.DeclaringType != null)
            {
                object? instance = GetArgumentValue(0);
                if (instance != null)
                    InferGenericArguments(_callerMethod.DeclaringType, instance.GetType(), inferredTypeArguments, inferredMethodArguments);
            }

            ParameterInfo[] parameters = _callerMethod.GetParameters();
            int argOffset = _callerMethod.IsStatic ? 0 : 1;
            for (int i = 0; i < parameters.Length; i++)
            {
                int argIndex = i + argOffset;
                if (argIndex < 0 || argIndex >= _args.Length)
                    continue;

                object? actualValue = GetArgumentValue(argIndex);
                if (actualValue == null)
                    continue;

                Type parameterType = parameters[i].ParameterType;
                if (parameterType.IsByRef)
                    parameterType = parameterType.GetElementType() ?? parameterType;

                InferGenericArguments(parameterType, actualValue.GetType(), inferredTypeArguments, inferredMethodArguments);
            }
        }

        private static void InferGenericArguments(
            Type formalType,
            Type actualType,
            Type?[] inferredTypeArguments,
            Type?[] inferredMethodArguments)
        {
            if (formalType.IsGenericParameter)
            {
                AssignGenericArgument(formalType, actualType, inferredTypeArguments, inferredMethodArguments);
                return;
            }

            if (formalType.IsByRef || formalType.IsPointer)
            {
                Type? formalElement = formalType.GetElementType();
                Type? actualElement = actualType.IsByRef || actualType.IsPointer ? actualType.GetElementType() : actualType;
                if (formalElement != null && actualElement != null)
                    InferGenericArguments(formalElement, actualElement, inferredTypeArguments, inferredMethodArguments);
                return;
            }

            if (formalType.IsArray)
            {
                if (!actualType.IsArray || actualType.GetArrayRank() != formalType.GetArrayRank())
                    return;

                Type? formalElement = formalType.GetElementType();
                Type? actualElement = actualType.GetElementType();
                if (formalElement != null && actualElement != null)
                    InferGenericArguments(formalElement, actualElement, inferredTypeArguments, inferredMethodArguments);
                return;
            }

            if (!formalType.IsGenericType)
                return;

            Type formalDefinition = formalType.GetGenericTypeDefinition();
            Type? actualMatch = FindMatchingGenericShape(actualType, formalDefinition);
            if (actualMatch == null)
                return;

            Type[] formalArguments = formalType.GetGenericArguments();
            Type[] actualArguments = actualMatch.GetGenericArguments();
            int count = Math.Min(formalArguments.Length, actualArguments.Length);
            for (int i = 0; i < count; i++)
                InferGenericArguments(formalArguments[i], actualArguments[i], inferredTypeArguments, inferredMethodArguments);
        }

        private static Type? FindMatchingGenericShape(Type actualType, Type openGenericType)
        {
            if (actualType.IsGenericType && actualType.GetGenericTypeDefinition() == openGenericType)
                return actualType;

            if (openGenericType.IsInterface)
            {
                foreach (Type candidate in actualType.GetInterfaces())
                {
                    if (candidate.IsGenericType && candidate.GetGenericTypeDefinition() == openGenericType)
                        return candidate;
                }
            }

            for (Type? current = actualType; current != null; current = current.BaseType)
            {
                if (current.IsGenericType && current.GetGenericTypeDefinition() == openGenericType)
                    return current;
            }

            return null;
        }

        private static void AssignGenericArgument(
            Type genericParameter,
            Type actualType,
            Type?[] inferredTypeArguments,
            Type?[] inferredMethodArguments)
        {
            if (actualType.ContainsGenericParameters)
                return;

            int position = genericParameter.GenericParameterPosition;
            if (position < 0)
                return;

            if (genericParameter.DeclaringMethod != null)
            {
                if (position < inferredMethodArguments.Length && inferredMethodArguments[position] == null)
                    inferredMethodArguments[position] = actualType;
                return;
            }

            if (position < inferredTypeArguments.Length && inferredTypeArguments[position] == null)
                inferredTypeArguments[position] = actualType;
        }

        private byte ReadByte()
        {
            if (_ip < 0 || _ip >= _bytecode.Length)
                throw new EndOfStreamException($"Bytecode read out of bounds at IP={_ip}.");

            byte raw = _bytecode[_ip++];
            byte transform = (byte)((_rollingKey >> 16) ^ (_rollingKey >> 8) ^ _rollingKey);
            byte decoded = (byte)(raw ^ transform);
            UpdateRollingKey();
            return decoded;
        }

        private void UpdateRollingKey()
        {
            _rollingKey = (_rollingKey * 1103515245 + 12345) & 0x7fffffff;
        }

        private void SyncRollingKey(int targetIp)
        {
            if (targetIp < 0 || targetIp > _bytecode.Length)
                throw new InvalidOperationException($"Invalid jump target {targetIp}.");

            _rollingKey = _seed;
            for (int i = 0; i < targetIp; i++)
                _rollingKey = (_rollingKey * 1103515245 + 12345) & 0x7fffffff;
        }

        private int ReadInt()
        {
            byte b1 = ReadByte();
            byte b2 = ReadByte();
            byte b3 = ReadByte();
            byte b4 = ReadByte();
            return BitConverter.ToInt32(new[] { b1, b2, b3, b4 }, 0);
        }

        private long ReadLong()
        {
            byte b1 = ReadByte();
            byte b2 = ReadByte();
            byte b3 = ReadByte();
            byte b4 = ReadByte();
            byte b5 = ReadByte();
            byte b6 = ReadByte();
            byte b7 = ReadByte();
            byte b8 = ReadByte();
            return BitConverter.ToInt64(new[] { b1, b2, b3, b4, b5, b6, b7, b8 }, 0);
        }

        private string ReadString()
        {
            int len = ReadInt();
            if (len < 0 || _ip + len > _bytecode.Length)
                throw new InvalidDataException($"Invalid string length {len} at IP={_ip}.");

            byte[] bytes = new byte[len];
            for (int i = 0; i < len; i++)
                bytes[i] = ReadByte();

            return System.Text.Encoding.UTF8.GetString(bytes);
        }

        private object PopRequired(string opcodeName)
        {
            var value = _memory.Pop();
            if (value == null)
                throw new InvalidOperationException($"{opcodeName} encountered null operand.");

            return value;
        }

        private void InvokeMethod(int metadataToken, bool isVirtualCall)
        {
            MethodBase methodBase = ResolveMethod(metadataToken);
            if (methodBase is ConstructorInfo ctor)
            {
                InvokeConstructor(ctor);
                return;
            }

            if (methodBase is not MethodInfo method)
                throw new InvalidOperationException($"Resolved token 0x{metadataToken:X8} is not a method.");

            string callContext = $"CALL token=0x{metadataToken:X8} method={method.DeclaringType?.FullName}::{method.Name}";
            ParameterInfo[] parameters = method.GetParameters();
            int requiredStack = parameters.Length + (method.IsStatic ? 0 : 1);
            if (_memory.StackCount < requiredStack)
                throw new InvalidOperationException($"{callContext} stack depth invariant failed: have {_memory.StackCount}, need {requiredStack}.");

            object?[] callArgs = PopArguments(parameters, callContext, out List<ByRefBinding> byRefBindings);
            object? instance = null;
            VmReference? instanceReference = null;

            if (!method.IsStatic)
            {
                try
                {
                    instance = _memory.Pop();
                }
                catch (InvalidOperationException ex)
                {
                    throw new InvalidOperationException($"{callContext} instance stack underflow.", ex);
                }

                if (isVirtualCall && instance == null)
                    throw new NullReferenceException("CALLVIRT target instance is null.");

                if (instance is VmReference referenceInstance)
                {
                    instanceReference = referenceInstance;
                    instance = referenceInstance.GetValue();
                }

                if (instance != null && method.DeclaringType != null && !method.DeclaringType.IsInstanceOfType(instance))
                {
                    instance = CoerceValue(instance, method.DeclaringType, $"{callContext} instance");
                }
            }

            object? result;
            if (TryInvokeVmEntryCompatibility(method, callArgs, out result))
            {
                // Compatibility path handled the invoke.
            }
            else if (HasTypedReferenceParameter(parameters))
            {
                if (!TryInvokeTypedReferenceIntrinsic(method, instance, callArgs, out result))
                    throw new NotSupportedException($"TypedReference call is not supported: {method.DeclaringType?.FullName}::{method.Name}.");
            }
            else
            {
                if (!isVirtualCall
                    && instance != null
                    && method.IsVirtual
                    && !method.ContainsGenericParameters
                    && parameters.All(p => !p.ParameterType.IsByRef && !p.ParameterType.IsPointer && p.ParameterType != typeof(TypedReference)))
                {
                    result = InvokeNonVirtual(method, instance, callArgs);
                }
                else
                {
                    result = method.Invoke(instance, callArgs);
                }
            }

            CommitByRefBindings(byRefBindings, callArgs, callContext);
            if (instanceReference != null && method.DeclaringType != null && method.DeclaringType.IsValueType && instance != null)
            {
                object? normalizedInstance = CoerceValue(instance, method.DeclaringType, $"{callContext} instance writeback");
                instanceReference.SetValue(normalizedInstance);
            }

            if (method.ReturnType != typeof(void))
            {
                if (method.ReturnType.IsPointer)
                    result = ConvertRuntimeValueToVm(result, method.ReturnType, $"{callContext} return");
                _memory.Push(result);
            }
        }

        private static MethodInfo ResolveVirtualMethodTarget(object instance, MethodInfo method, string context)
        {
            Type runtimeType = instance.GetType();
            Type? declaringType = method.DeclaringType;
            if (declaringType == null)
                return method;

            if (declaringType.IsInterface)
            {
                InterfaceMapping interfaceMap = runtimeType.GetInterfaceMap(declaringType);
                for (int i = 0; i < interfaceMap.InterfaceMethods.Length; i++)
                {
                    if (MethodsMatch(interfaceMap.InterfaceMethods[i], method))
                        return RebindGenericMethodTarget(method, interfaceMap.TargetMethods[i], context);
                }

                throw new InvalidOperationException(
                    $"{context} failed to resolve interface target '{method.Name}' on '{runtimeType.FullName}'.");
            }

            if (!method.IsVirtual || method.IsFinal)
                return method;

            MethodInfo baseDefinition = method.IsGenericMethod
                ? method.GetGenericMethodDefinition().GetBaseDefinition()
                : method.GetBaseDefinition();
            MethodInfo? overrideMethod = runtimeType
                .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(candidate =>
                {
                    if (!MethodSignatureMatches(candidate, method))
                        return false;

                    MethodInfo candidateBase = candidate.IsGenericMethod
                        ? candidate.GetGenericMethodDefinition().GetBaseDefinition()
                        : candidate.GetBaseDefinition();

                    return MethodsMatch(candidateBase, baseDefinition);
                });

            return RebindGenericMethodTarget(method, overrideMethod ?? method, context);
        }

        private static bool MethodsMatch(MethodInfo left, MethodInfo right)
        {
            if (ReferenceEquals(left, right))
                return true;

            if (left.Module == right.Module && left.MetadataToken == right.MetadataToken)
                return true;

            MethodInfo leftDef = left.IsGenericMethod ? left.GetGenericMethodDefinition() : left;
            MethodInfo rightDef = right.IsGenericMethod ? right.GetGenericMethodDefinition() : right;
            return leftDef.Module == rightDef.Module
                && leftDef.MetadataToken == rightDef.MetadataToken;
        }

        private static MethodInfo RebindGenericMethodTarget(MethodInfo template, MethodInfo target, string context)
        {
            if (!template.IsGenericMethod)
                return target;

            Type[] genericArgs = template.GetGenericArguments();
            if (genericArgs.Length == 0 || template.ContainsGenericParameters)
                return target;

            if (target.IsGenericMethodDefinition)
                return target.MakeGenericMethod(genericArgs);

            if (target.IsGenericMethod)
                return target;

            throw new InvalidOperationException(
                $"{context} resolved non-generic target '{target.DeclaringType?.FullName}::{target.Name}' for generic method '{template.Name}'.");
        }

        private static bool MethodSignatureMatches(MethodInfo candidate, MethodInfo method)
        {
            MethodInfo candidateSignature = candidate.IsGenericMethod ? candidate.GetGenericMethodDefinition() : candidate;
            MethodInfo methodSignature = method.IsGenericMethod ? method.GetGenericMethodDefinition() : method;

            if (!string.Equals(candidateSignature.Name, methodSignature.Name, StringComparison.Ordinal))
                return false;

            if (candidateSignature.GetGenericArguments().Length != methodSignature.GetGenericArguments().Length)
                return false;

            if (!TypeSignatureMatches(candidateSignature.ReturnType, methodSignature.ReturnType))
                return false;

            ParameterInfo[] candidateParameters = candidateSignature.GetParameters();
            ParameterInfo[] methodParameters = methodSignature.GetParameters();
            if (candidateParameters.Length != methodParameters.Length)
                return false;

            for (int i = 0; i < candidateParameters.Length; i++)
            {
                if (!TypeSignatureMatches(candidateParameters[i].ParameterType, methodParameters[i].ParameterType))
                    return false;
            }

            return true;
        }

        private static bool TypeSignatureMatches(Type left, Type right)
        {
            if (left == right)
                return true;

            if (left.IsGenericParameter || right.IsGenericParameter)
            {
                return left.IsGenericParameter
                    && right.IsGenericParameter
                    && left.GenericParameterPosition == right.GenericParameterPosition
                    && (left.DeclaringMethod != null) == (right.DeclaringMethod != null);
            }

            if (left.IsByRef || right.IsByRef)
            {
                return left.IsByRef
                    && right.IsByRef
                    && TypeSignatureMatches(left.GetElementType()!, right.GetElementType()!);
            }

            if (left.IsPointer || right.IsPointer)
            {
                return left.IsPointer
                    && right.IsPointer
                    && TypeSignatureMatches(left.GetElementType()!, right.GetElementType()!);
            }

            if (left.IsArray || right.IsArray)
            {
                return left.IsArray
                    && right.IsArray
                    && left.GetArrayRank() == right.GetArrayRank()
                    && TypeSignatureMatches(left.GetElementType()!, right.GetElementType()!);
            }

            if (left.IsGenericType || right.IsGenericType)
            {
                if (!left.IsGenericType || !right.IsGenericType)
                    return false;

                if (left.GetGenericTypeDefinition() != right.GetGenericTypeDefinition())
                    return false;

                Type[] leftArgs = left.GetGenericArguments();
                Type[] rightArgs = right.GetGenericArguments();
                if (leftArgs.Length != rightArgs.Length)
                    return false;

                for (int i = 0; i < leftArgs.Length; i++)
                {
                    if (!TypeSignatureMatches(leftArgs[i], rightArgs[i]))
                        return false;
                }

                return true;
            }

            return left == right;
        }

        private bool TryInvokeVmEntryCompatibility(MethodInfo method, object?[] callArgs, out object? result)
        {
            result = null;
            if (method.DeclaringType != typeof(VMEntry)
                || !string.Equals(method.Name, nameof(VMEntry.Invoke), StringComparison.Ordinal))
            {
                return false;
            }

            if (method.GetParameters().Length != 4 || callArgs.Length != 4)
                return false;

            if (callArgs[0] is not byte[] bytecode)
            {
                return false;
            }

            uint seed = unchecked((uint)ConvertToInt64Unchecked(callArgs[1] ?? 0));
            if (callArgs[2] is object?[] argsArray && callArgs[3] is object?[] localsArray)
            {
                result = VMEntry.InvokeWithCaller(bytecode, seed, argsArray, localsArray, _callerMethod);
                return true;
            }

            if (callArgs[2] is object?[] argValues && callArgs[3] is Type[] localTypes)
            {
                result = VMEntry.InvokeWithCaller(bytecode, seed, argValues, localTypes, _callerMethod);
                return true;
            }

            if (callArgs[2] is VmCell[] argCells && callArgs[3] is VmCell[] localCells)
            {
                result = VMEntry.InvokeWithCaller(bytecode, seed, argCells, localCells, _callerMethod);
                return true;
            }

            if (callArgs[2] is VmFrame frame && callArgs[3] == null)
            {
                result = VMEntry.InvokeWithCaller(bytecode, seed, frame, _callerMethod);
                return true;
            }

            return false;
        }

        private static bool HasTypedReferenceParameter(ParameterInfo[] parameters)
        {
            for (int i = 0; i < parameters.Length; i++)
            {
                if (parameters[i].ParameterType == typeof(TypedReference))
                    return true;
            }

            return false;
        }

        private bool TryInvokeTypedReferenceIntrinsic(MethodInfo method, object? instance, object?[] callArgs, out object? result)
        {
            result = null;
            Type? declaringType = method.DeclaringType;

            if (declaringType == typeof(TypedReference) && method.IsStatic)
            {
                if (string.Equals(method.Name, nameof(TypedReference.ToObject), StringComparison.Ordinal)
                    && callArgs.Length == 1
                    && TryResolveTypedReference(callArgs[0], out VmTypedReference typedReference))
                {
                    result = typedReference.Reference.GetValue();
                    return true;
                }

                if (string.Equals(method.Name, nameof(TypedReference.GetTargetType), StringComparison.Ordinal)
                    && callArgs.Length == 1
                    && TryResolveTypedReference(callArgs[0], out typedReference))
                {
                    result = typedReference.ReferencedType;
                    return true;
                }

                return false;
            }

            if (declaringType == typeof(FieldInfo) && instance is FieldInfo fieldInfo)
            {
                if (string.Equals(method.Name, nameof(FieldInfo.SetValueDirect), StringComparison.Ordinal)
                    && callArgs.Length == 2
                    && TryResolveTypedReference(callArgs[0], out VmTypedReference targetReference))
                {
                    object? target = targetReference.Reference.GetValue();
                    object? assignedValue = fieldInfo.FieldType.IsPointer
                        ? ConvertVmValueToRuntime(callArgs[1], fieldInfo.FieldType, $"TypedReference SetValueDirect field={fieldInfo.Name}")
                        : CoerceValue(callArgs[1], fieldInfo.FieldType, $"TypedReference SetValueDirect field={fieldInfo.Name}");

                    if (fieldInfo.IsStatic)
                    {
                        fieldInfo.SetValue(null, assignedValue);
                        return true;
                    }

                    if (target == null)
                        throw new NullReferenceException($"TypedReference SetValueDirect target for field '{fieldInfo.Name}' is null.");

                    if (fieldInfo.DeclaringType != null && !fieldInfo.DeclaringType.IsInstanceOfType(target))
                        target = CoerceValue(target, fieldInfo.DeclaringType, $"TypedReference SetValueDirect owner field={fieldInfo.Name}");

                    fieldInfo.SetValue(target, assignedValue);
                    if (target != null && target.GetType().IsValueType)
                        targetReference.Reference.SetValue(target);

                    return true;
                }

                if (string.Equals(method.Name, nameof(FieldInfo.GetValueDirect), StringComparison.Ordinal)
                    && callArgs.Length == 1
                    && TryResolveTypedReference(callArgs[0], out targetReference))
                {
                    object? target = targetReference.Reference.GetValue();
                    if (!fieldInfo.IsStatic)
                    {
                        if (target == null)
                            throw new NullReferenceException($"TypedReference GetValueDirect target for field '{fieldInfo.Name}' is null.");

                        if (fieldInfo.DeclaringType != null && !fieldInfo.DeclaringType.IsInstanceOfType(target))
                            target = CoerceValue(target, fieldInfo.DeclaringType, $"TypedReference GetValueDirect owner field={fieldInfo.Name}");
                    }

                    object? fieldValue = fieldInfo.GetValue(fieldInfo.IsStatic ? null : target);
                    result = fieldInfo.FieldType.IsPointer
                        ? ConvertRuntimeValueToVm(fieldValue, fieldInfo.FieldType, $"TypedReference GetValueDirect field={fieldInfo.Name}")
                        : fieldValue;
                    return true;
                }
            }

            return false;
        }

        private bool TryInvokeTypedReferenceConstructorIntrinsic(ConstructorInfo ctor, object?[] args, out object? instance)
        {
            instance = null;
            ParameterInfo[] parameters = ctor.GetParameters();
            if (parameters.Length != 1
                || args.Length != 1
                || parameters[0].ParameterType != typeof(TypedReference)
                || ctor.DeclaringType == null)
            {
                return false;
            }

            if (!TryResolveTypedReference(args[0], out VmTypedReference typedReference))
                return false;

#if NET9_0_OR_GREATER
            instance = RuntimeHelpers.GetUninitializedObject(ctor.DeclaringType);
#else
            instance = FormatterServices.GetUninitializedObject(ctor.DeclaringType);
#endif
            BindTypedReference(instance, typedReference);
            PrimeTypedReferencePayload(instance, typedReference);
            return true;
        }

        private void BindTypedReference(object owner, VmTypedReference typedReference)
        {
            if (!_typedReferenceBindings.TryGetValue(owner, out Dictionary<int, VmTypedReference>? slots))
            {
                slots = new Dictionary<int, VmTypedReference>();
                _typedReferenceBindings[owner] = slots;
            }

            slots[0] = typedReference;
        }

        private bool TryResolveTypedReference(object? value, out VmTypedReference typedReference)
        {
            if (value is VmTypedReference direct)
            {
                typedReference = direct;
                return true;
            }

            if (value is VmReference reference)
            {
                typedReference = new VmTypedReference(reference, reference.ValueType ?? typeof(object));
                return true;
            }

            if (value != null
                && _typedReferenceBindings.TryGetValue(value, out Dictionary<int, VmTypedReference>? slots)
                && slots.TryGetValue(0, out VmTypedReference? bound)
                && bound != null)
            {
                typedReference = bound;
                return true;
            }

            if (value != null
                && TryGetTypedReferencePayloadKey(value, out (long First, long Second) key)
                && _typedReferencePayloadMap.TryGetValue(key, out VmTypedReference? payloadTypedReference)
                && payloadTypedReference != null)
            {
                typedReference = payloadTypedReference;
                return true;
            }

            if (TryResolveSyntheticReference(value, out VmReference? syntheticReference))
            {
                typedReference = new VmTypedReference(syntheticReference, syntheticReference.ValueType ?? typeof(object));
                return true;
            }

            typedReference = null!;
            return false;
        }

        private void PrimeTypedReferencePayload(object owner, VmTypedReference typedReference)
        {
            FieldInfo[] fields = owner.GetType()
                .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

            for (int i = 0; i < fields.Length; i++)
            {
                FieldInfo field = fields[i];
                if (!TryCreateTypedReferencePayload(field.FieldType, typedReference, out object? payload))
                    continue;

                try
                {
                    field.SetValue(owner, payload);
                }
                catch
                {
                    // Skip if metadata protection makes this field unavailable for reflection write.
                }

                break;
            }
        }

        private bool TryCreateTypedReferencePayload(Type payloadType, VmTypedReference typedReference, out object? payload)
        {
            payload = null;
            if (!payloadType.IsValueType)
                return false;

            FieldInfo[] pointerFields = payloadType
                .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(f => f.FieldType == typeof(IntPtr) || f.FieldType == typeof(UIntPtr))
                .Take(2)
                .ToArray();

            if (pointerFields.Length < 2)
                return false;

            object boxedPayload = Activator.CreateInstance(payloadType)!;
            long firstId = _nextTypedReferencePayloadId++;
            long secondId = unchecked(~firstId);
            SetPointerFieldValue(pointerFields[0], boxedPayload, firstId);
            SetPointerFieldValue(pointerFields[1], boxedPayload, secondId);

            _typedReferencePayloadMap[(firstId, secondId)] = typedReference;
            payload = boxedPayload;
            return true;
        }

        private static void SetPointerFieldValue(FieldInfo field, object boxedOwner, long value)
        {
            if (field.FieldType == typeof(IntPtr))
            {
                field.SetValue(boxedOwner, new IntPtr(value));
                return;
            }

            field.SetValue(boxedOwner, new UIntPtr(unchecked((ulong)value)));
        }

        private static bool TryGetTypedReferencePayloadKey(object candidate, out (long First, long Second) key)
        {
            key = default;
            Type candidateType = candidate.GetType();
            if (!candidateType.IsValueType)
                return false;

            FieldInfo[] pointerFields = candidateType
                .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(f => f.FieldType == typeof(IntPtr) || f.FieldType == typeof(UIntPtr))
                .Take(2)
                .ToArray();

            if (pointerFields.Length < 2)
                return false;

            object? firstValue = pointerFields[0].GetValue(candidate);
            object? secondValue = pointerFields[1].GetValue(candidate);
            if (firstValue == null || secondValue == null)
                return false;

            key = (PointerToInt64(firstValue), PointerToInt64(secondValue));
            return true;
        }

        private void InvokeConstructor(int metadataToken)
        {
            MethodBase methodBase = ResolveMethod(metadataToken);
            if (methodBase is not ConstructorInfo ctor)
                throw new InvalidOperationException($"Resolved token 0x{metadataToken:X8} is not a constructor.");

            InvokeConstructor(ctor);
        }

        private void InvokeConstructor(ConstructorInfo ctor)
        {
            string ctorContext = $"NEWOBJ ctor={ctor.DeclaringType?.FullName}::{ctor.Name}";
            object?[] args = PopArguments(ctor.GetParameters(), ctorContext, out List<ByRefBinding> byRefBindings);
            object? instance;
            if (HasTypedReferenceParameter(ctor.GetParameters()))
            {
                if (!TryInvokeTypedReferenceConstructorIntrinsic(ctor, args, out instance))
                    throw new NotSupportedException($"TypedReference constructor is not supported: {ctor.DeclaringType?.FullName}::{ctor.Name}.");
            }
            else
            {
                instance = ctor.Invoke(args);
            }

            CommitByRefBindings(byRefBindings, args, ctorContext);
            _memory.Push(instance);
        }

        private object?[] PopArguments(ParameterInfo[] parameters, string callContext, out List<ByRefBinding> byRefBindings)
        {
            byRefBindings = new List<ByRefBinding>();
            var args = new object?[parameters.Length];
            for (int i = parameters.Length - 1; i >= 0; i--)
            {
                Type parameterType = parameters[i].ParameterType;

                object? rawArg;
                try
                {
                    rawArg = _memory.Pop();
                }
                catch (InvalidOperationException ex)
                {
                    throw new InvalidOperationException($"{callContext} arg[{i}] stack underflow.", ex);
                }

                if (parameterType.IsByRef)
                {
                    Type elementType = parameterType.GetElementType() ?? typeof(object);
                    VmReference reference = RequireReference(rawArg, $"{callContext} arg[{i}]");
                    if (elementType.IsPointer)
                        args[i] = ConvertVmValueToRuntime(reference.GetValue(), elementType, $"{callContext} arg[{i}]={elementType.FullName}");
                    else
                        args[i] = CoerceValue(reference.GetValue(), elementType, $"{callContext} arg[{i}]={elementType.FullName}");
                    byRefBindings.Add(new ByRefBinding(i, reference, elementType));
                    continue;
                }

                if (parameterType == typeof(TypedReference))
                {
                    args[i] = rawArg;
                    continue;
                }

                if (parameterType.IsPointer)
                {
                    args[i] = ConvertVmValueToRuntime(rawArg, parameterType, $"{callContext} arg[{i}]={parameterType.FullName}");
                    continue;
                }

                args[i] = CoerceValue(rawArg, parameterType, $"{callContext} arg[{i}]={parameterType.FullName}");
            }

            return args;
        }

        private static void CommitByRefBindings(List<ByRefBinding> byRefBindings, object?[] callArgs, string callContext)
        {
            foreach (var binding in byRefBindings)
            {
                object? updatedValue = binding.Index < callArgs.Length ? callArgs[binding.Index] : null;
                if (binding.ElementType.IsPointer)
                {
                    binding.Reference.SetValue(
                        ConvertRuntimeValueToVm(updatedValue, binding.ElementType, $"{callContext} ref arg[{binding.Index}]={binding.ElementType.FullName}"));
                }
                else
                {
                    binding.Reference.SetValue(
                        CoerceValue(updatedValue, binding.ElementType, $"{callContext} ref arg[{binding.Index}]={binding.ElementType.FullName}"));
                }
            }
        }

        private VmReference CreateArgumentReference(int index, Type? valueType)
        {
            if (index < 0 || index >= _args.Length)
                throw new IndexOutOfRangeException($"Argument reference index {index} is out of range.");

            return new DelegateReference(
                valueType,
                getter: () =>
                {
                    if (valueType != null && valueType.IsPointer)
                        return ConvertRuntimeValueToVm(GetArgumentValue(index), valueType, $"arg[{index}] ref read");
                    return GetArgumentValue(index);
                },
                setter: value =>
                {
                    if (valueType == null)
                    {
                        SetArgumentValue(index, value);
                        return;
                    }

                    if (valueType.IsPointer)
                        SetArgumentValue(index, ConvertRuntimeValueToVm(value, valueType, $"arg[{index}] ref write"));
                    else
                        SetArgumentValue(index, CoerceValue(value, valueType, $"arg[{index}] ref write"));
                });
        }

        private object? GetArgumentValue(int index)
        {
            if (index < 0 || index >= _args.Length)
                throw new IndexOutOfRangeException($"Argument index {index} is out of range.");

            return _args[index].Value.ToRuntimeObject();
        }

        private void SetArgumentValue(int index, object? value)
        {
            if (index < 0 || index >= _args.Length)
                throw new IndexOutOfRangeException($"Argument index {index} is out of range.");

            _args[index].Value = VmValue.FromRuntime(value);
        }

        private VmReference CreateLocalReference(int index)
        {
            return new DelegateReference(
                valueType: null,
                getter: () => _memory.GetLocal(index),
                setter: value => _memory.SetLocal(index, value));
        }

        private VmReference CreateArrayElementReference(Array array, int index, Type? elementType)
        {
            return new DelegateReference(
                elementType,
                getter: () =>
                {
                    object? current = array.GetValue(index);
                    if (elementType != null && elementType.IsPointer)
                        return ConvertRuntimeValueToVm(current, elementType, $"array[{index}] ref read");
                    return current;
                },
                setter: value =>
                {
                    if (elementType == null)
                    {
                        array.SetValue(value, index);
                        return;
                    }

                    if (elementType.IsPointer)
                        array.SetValue(ConvertVmValueToRuntime(value, elementType, $"array[{index}] ref write"), index);
                    else
                        array.SetValue(CoerceValue(value, elementType, $"array[{index}] ref write"), index);
                });
        }

        private static object? LoadIndirect(VmReference reference)
        {
            return reference.GetValue();
        }

        private static void StoreIndirect(VmReference reference, object? value)
        {
            reference.SetValue(value);
        }

        private VmReference GetFieldRef(object? instanceSource, FieldInfo field, bool isStatic)
        {
            return CreateFieldReference(field, instanceSource, isStatic);
        }

        private VmReference GetArrayElementRef(Array array, int index, Type? elementType)
        {
            return CreateArrayElementReference(array, index, elementType);
        }

        private VmReference CreateFieldReference(FieldInfo field, object? instanceSource, bool isStatic)
        {
            if (isStatic)
            {
                return new DelegateReference(
                    field.FieldType,
                    getter: () =>
                    {
                        object? value = field.GetValue(null);
                        return field.FieldType.IsPointer
                            ? ConvertRuntimeValueToVm(value, field.FieldType, $"field {field.Name} static read")
                            : value;
                    },
                    setter: value => field.SetValue(
                        null,
                        field.FieldType.IsPointer
                            ? ConvertVmValueToRuntime(value, field.FieldType, $"field {field.Name} static write")
                            : CoerceValue(value, field.FieldType, $"field {field.Name} static write")));
            }

            if (instanceSource == null)
                throw new NullReferenceException($"Field '{field.Name}' target instance is null.");

            if (instanceSource is VmReference ownerReference)
            {
                return new DelegateReference(
                    field.FieldType,
                    getter: () =>
                    {
                        object? owner = ownerReference.GetValue();
                        if (owner == null)
                            throw new NullReferenceException($"Field '{field.Name}' target instance is null.");

                        if (field.DeclaringType != null && !field.DeclaringType.IsInstanceOfType(owner))
                            owner = CoerceValue(owner, field.DeclaringType, $"LDFLD {field.Name} owner");

                        object? value = field.GetValue(owner);
                        return field.FieldType.IsPointer
                            ? ConvertRuntimeValueToVm(value, field.FieldType, $"LDFLD {field.Name}")
                            : value;
                    },
                    setter: value =>
                    {
                        object? owner = ownerReference.GetValue();
                        if (owner == null)
                            throw new NullReferenceException($"Field '{field.Name}' target instance is null.");

                        if (field.DeclaringType != null && !field.DeclaringType.IsInstanceOfType(owner))
                            owner = CoerceValue(owner, field.DeclaringType, $"STFLD {field.Name} owner");

                        if (owner == null)
                            throw new NullReferenceException($"Field '{field.Name}' target instance is null.");

                        object? coercedValue = field.FieldType.IsPointer
                            ? ConvertVmValueToRuntime(value, field.FieldType, $"STFLD {field.Name}")
                            : CoerceValue(value, field.FieldType, $"STFLD {field.Name}");
                        field.SetValue(owner, coercedValue);

                        Type ownerType = owner.GetType();
                        if (ownerType.IsValueType || (field.DeclaringType?.IsValueType ?? false))
                            ownerReference.SetValue(owner);
                    });
            }

            object? instance = instanceSource;
            if (field.DeclaringType != null && !field.DeclaringType.IsInstanceOfType(instance))
                instance = CoerceValue(instance, field.DeclaringType, $"field {field.Name} owner");

            if (instance == null)
                throw new NullReferenceException($"Field '{field.Name}' target instance is null.");

            return new DelegateReference(
                field.FieldType,
                getter: () =>
                {
                    object? value = field.GetValue(instance);
                    return field.FieldType.IsPointer
                        ? ConvertRuntimeValueToVm(value, field.FieldType, $"LDFLD {field.Name}")
                        : value;
                },
                setter: value => field.SetValue(
                    instance,
                    field.FieldType.IsPointer
                        ? ConvertVmValueToRuntime(value, field.FieldType, $"STFLD {field.Name}")
                        : CoerceValue(value, field.FieldType, $"STFLD {field.Name}")));
        }

        private VmReference RequireReference(object? value, string context)
        {
            if (value is VmReference reference)
                return reference;

            if (TryResolveSyntheticReference(value, out VmReference? syntheticReference))
                return syntheticReference;

            throw new InvalidOperationException($"{context} expects a managed reference operand.");
        }

        private bool TryResolveSyntheticReference(object? pointerValue, out VmReference reference)
        {
            reference = null!;
            if (!TryGetSyntheticAddress(pointerValue, out ulong address) || address == 0)
                return false;

            return _addressReferences.TryGetValue(address, out reference!);
        }

        private bool TryGetArgumentType(int index, out Type argumentType)
        {
            argumentType = typeof(object);
            if (_callerMethod == null)
                return false;

            int paramOffset = 0;
            if (!_callerMethod.IsStatic)
            {
                if (index == 0)
                {
                    argumentType = _callerMethod.DeclaringType ?? typeof(object);
                    return true;
                }

                paramOffset = 1;
            }

            ParameterInfo[] parameters = _callerMethod.GetParameters();
            int parameterIndex = index - paramOffset;
            if (parameterIndex < 0 || parameterIndex >= parameters.Length)
                return false;

            argumentType = parameters[parameterIndex].ParameterType;
            return true;
        }

        private Type[]? GetGenericTypeContext()
        {
            Type[]? typeArgs = _currentFrame?.GenericContext.TypeArguments;
            if (typeArgs == null || typeArgs.Length == 0)
                return null;

            return typeArgs;
        }

        private Type[]? GetGenericMethodContext()
        {
            Type[]? methodArgs = _currentFrame?.GenericContext.MethodArguments;
            if (methodArgs == null || methodArgs.Length == 0)
                return null;

            return methodArgs;
        }

        private bool TryGetByRefArgumentElementType(int index, out Type elementType)
        {
            elementType = typeof(object);
            if (!TryGetArgumentType(index, out Type argumentType) || !argumentType.IsByRef)
                return false;

            elementType = argumentType.GetElementType() ?? typeof(object);
            return true;
        }

        private Type? GetArgumentValueType(int index)
        {
            if (!TryGetArgumentType(index, out Type argumentType))
                return null;

            return argumentType.IsByRef ? argumentType.GetElementType() : argumentType;
        }

        private UIntPtr GetSyntheticPointer(VmReference reference)
        {
            if (!_referenceAddresses.TryGetValue(reference, out ulong address))
            {
                address = _nextSyntheticAddress++;
                _referenceAddresses[reference] = address;
                _addressReferences[address] = reference;
            }

            return UIntPtr.Size == 4
                ? new UIntPtr(unchecked((uint)address))
                : new UIntPtr(address);
        }

        private static bool TryGetSyntheticAddress(object? value, out ulong address)
        {
            switch (value)
            {
                case UIntPtr up:
                    address = up.ToUInt64();
                    return true;
                case IntPtr ip:
                    address = unchecked((ulong)ip.ToInt64());
                    return true;
                case ulong ul:
                    address = ul;
                    return true;
                case long l:
                    address = unchecked((ulong)l);
                    return true;
                case uint u:
                    address = u;
                    return true;
                case int i:
                    address = unchecked((ulong)i);
                    return true;
                default:
                    address = 0;
                    return false;
            }
        }

        private void LoadField(int metadataToken, bool isStatic)
        {
            FieldInfo field = ResolveField(metadataToken);
            object? instanceSource = isStatic ? null : _memory.Pop();
            VmReference fieldReference = GetFieldRef(instanceSource, field, isStatic);
            _memory.Push(LoadIndirect(fieldReference));
        }

        private void StoreField(int metadataToken, bool isStatic)
        {
            FieldInfo field = ResolveField(metadataToken);
            object? rawValue = _memory.Pop();
            object? instanceSource = isStatic ? null : _memory.Pop();
            VmReference fieldReference = GetFieldRef(instanceSource, field, isStatic);
            StoreIndirect(fieldReference, rawValue);
        }

        private MethodBase ResolveMethod(int metadataToken)
        {
            return _resolver.ResolveMethod(metadataToken, GetGenericTypeContext(), GetGenericMethodContext());
        }

        private FieldInfo ResolveField(int metadataToken)
        {
            return _resolver.ResolveField(metadataToken, GetGenericTypeContext(), GetGenericMethodContext());
        }

        private Type ResolveType(int metadataToken)
        {
            return _resolver.ResolveType(metadataToken, GetGenericTypeContext(), GetGenericMethodContext());
        }

        private object ResolveTokenHandle(int metadataToken)
        {
            return _resolver.ResolveTokenHandle(metadataToken, GetGenericTypeContext(), GetGenericMethodContext());
        }

        private static bool IsBranchConditionTrue(object? value)
        {
            if (value == null)
                return false;

            return value switch
            {
                bool b => b,
                sbyte sb => sb != 0,
                byte by => by != 0,
                short s => s != 0,
                ushort us => us != 0,
                int i => i != 0,
                uint ui => ui != 0,
                long l => l != 0,
                ulong ul => ul != 0,
                float f => f != 0f,
                double d => d != 0d,
                IntPtr ip => ip != IntPtr.Zero,
                UIntPtr up => up != UIntPtr.Zero,
                _ => true
            };
        }

        private int GetTypeSize(Type targetType)
        {
            if (_sizeofCache.TryGetValue(targetType, out int cached))
                return cached;

            int size;
            try
            {
                size = EvaluateSizeOfWithDynamicMethod(targetType);
            }
            catch
            {
                size = EvaluateSizeOfFallback(targetType);
            }

            _sizeofCache[targetType] = size;
            return size;
        }

        private static int EvaluateSizeOfWithDynamicMethod(Type targetType)
        {
            var method = new DynamicMethod(
                name: "zenith_sizeof",
                returnType: typeof(int),
                parameterTypes: Type.EmptyTypes,
                m: typeof(ZenithInterpreter).Module,
                skipVisibility: true);

            ILGenerator il = method.GetILGenerator();
            il.Emit(OpCodes.Sizeof, targetType);
            il.Emit(OpCodes.Ret);

            var invoker = (Func<int>)method.CreateDelegate(typeof(Func<int>));
            return invoker();
        }

        private static int EvaluateSizeOfFallback(Type targetType)
        {
            if (!targetType.IsValueType || targetType.IsPointer)
                return IntPtr.Size;

            if (targetType.IsEnum)
                return EvaluateSizeOfFallback(Enum.GetUnderlyingType(targetType));

            if (targetType == typeof(bool) || targetType == typeof(byte) || targetType == typeof(sbyte))
                return 1;

            if (targetType == typeof(char) || targetType == typeof(short) || targetType == typeof(ushort))
                return 2;

            if (targetType == typeof(int) || targetType == typeof(uint) || targetType == typeof(float))
                return 4;

            if (targetType == typeof(long) || targetType == typeof(ulong) || targetType == typeof(double))
                return 8;

            if (targetType == typeof(IntPtr) || targetType == typeof(UIntPtr))
                return IntPtr.Size;

            if (targetType == typeof(TypedReference))
                return IntPtr.Size * 2;

            try
            {
                return Marshal.SizeOf(targetType);
            }
            catch
            {
                return IntPtr.Size;
            }
        }

        private void JumpTo(int target)
        {
            _ip = target;
            SyncRollingKey(target);
        }

        private object? InvokeNonVirtual(MethodInfo method, object instance, object?[] args)
        {
            Func<object, object?[]?, object?> invoker = GetOrCreateNonVirtualInvoker(method);
            return invoker(instance, args);
        }

        private Func<object, object?[]?, object?> GetOrCreateNonVirtualInvoker(MethodInfo method)
        {
            if (_nonVirtualInvokerCache.TryGetValue(method, out Func<object, object?[]?, object?>? invoker))
                return invoker;

            Func<object, object?[]?, object?> created = CreateNonVirtualInvoker(method);
            _nonVirtualInvokerCache[method] = created;
            return created;
        }

        private static Func<object, object?[]?, object?> CreateNonVirtualInvoker(MethodInfo method)
        {
            Type? declaringType = method.DeclaringType;
            if (declaringType == null)
                throw new InvalidOperationException("Cannot build non-virtual invoker for method without declaring type.");

            ParameterInfo[] parameters = method.GetParameters();
            var dynamicMethod = new DynamicMethod(
                $"zenith_nonvirt_{method.MetadataToken:X8}",
                typeof(object),
                new[] { typeof(object), typeof(object[]) },
                typeof(ZenithInterpreter).Module,
                true);

            ILGenerator il = dynamicMethod.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            if (declaringType.IsValueType)
                il.Emit(OpCodes.Unbox, declaringType);
            else
                il.Emit(OpCodes.Castclass, declaringType);

            for (int i = 0; i < parameters.Length; i++)
            {
                Type parameterType = parameters[i].ParameterType;
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldc_I4, i);
                il.Emit(OpCodes.Ldelem_Ref);

                if (parameterType.IsValueType)
                    il.Emit(OpCodes.Unbox_Any, parameterType);
                else
                    il.Emit(OpCodes.Castclass, parameterType);
            }

            il.Emit(OpCodes.Call, method);

            if (method.ReturnType == typeof(void))
            {
                il.Emit(OpCodes.Ldnull);
            }
            else if (method.ReturnType.IsValueType)
            {
                il.Emit(OpCodes.Box, method.ReturnType);
            }

            il.Emit(OpCodes.Ret);
            return (Func<object, object?[]?, object?>)dynamicMethod.CreateDelegate(typeof(Func<object, object?[]?, object?>));
        }

        private static object? ConvertVmValueToRuntime(object? value, Type targetType, string context)
        {
            if (!targetType.IsPointer)
                return CoerceValue(value, targetType, context);

            return BoxPointer(targetType, value, context);
        }

        private static object? ConvertRuntimeValueToVm(object? value, Type sourceType, string context)
        {
            if (!sourceType.IsPointer)
                return value;

            if (value == null)
                return IntPtr.Zero;

            return PointerToIntPtr(value, context);
        }

        private static unsafe object BoxPointer(Type pointerType, object? value, string context)
        {
            IntPtr address = ToIntPtr(value, context);
            void* ptr = (void*)address;
            return Pointer.Box(ptr, pointerType);
        }

        private static unsafe IntPtr PointerToIntPtr(object value, string context)
        {
            if (value is IntPtr native)
                return native;

            if (value is UIntPtr unative)
            {
                return IntPtr.Size == 4
                    ? new IntPtr(unchecked((int)unative.ToUInt64()))
                    : new IntPtr(unchecked((long)unative.ToUInt64()));
            }

            if (value is Pointer pointer)
                return (IntPtr)Pointer.Unbox(pointer);

            if (value is string or bool or char)
                throw new InvalidCastException($"{context}: cannot convert '{value.GetType().FullName}' to pointer.");

            if (IsNumeric(value))
                return ToIntPtr(value, context);

            throw new InvalidCastException($"{context}: unsupported pointer value type '{value.GetType().FullName}'.");
        }

        private static long PointerToInt64(object pointerValue)
        {
            return pointerValue switch
            {
                IntPtr native => native.ToInt64(),
                UIntPtr unative => unchecked((long)unative.ToUInt64()),
                _ => throw new InvalidCastException($"Cannot read pointer payload from '{pointerValue.GetType().FullName}'.")
            };
        }

        private static IntPtr ToIntPtr(object? value, string context)
        {
            if (value == null)
                return IntPtr.Zero;

            if (value is IntPtr native)
                return native;

            if (value is UIntPtr unative)
            {
                return IntPtr.Size == 4
                    ? new IntPtr(unchecked((int)unative.ToUInt64()))
                    : new IntPtr(unchecked((long)unative.ToUInt64()));
            }

            if (value is Pointer pointer)
                return PointerToIntPtr(pointer, context);

            if (value is string or bool or char)
                throw new InvalidCastException($"{context}: cannot convert '{value.GetType().FullName}' to pointer.");

            if (!IsNumeric(value))
                throw new InvalidCastException($"{context}: cannot convert '{value.GetType().FullName}' to pointer.");

            return IntPtr.Size == 4
                ? new IntPtr(ConvertToInt32Unchecked(value))
                : new IntPtr(ConvertToInt64Unchecked(value));
        }

        private static object? CoerceValue(object? value, Type targetType, string? context = null)
        {
            try
            {
                return CoerceValueCore(value, targetType);
            }
            catch (Exception ex) when (context != null && (ex is InvalidCastException || ex is FormatException || ex is OverflowException))
            {
                throw new InvalidCastException($"{context}: {ex.Message}", ex);
            }
        }

        private static object? CoerceValueCore(object? value, Type targetType)
        {
            Type type = targetType.IsByRef ? targetType.GetElementType() ?? targetType : targetType;
            Type? nullableType = Nullable.GetUnderlyingType(type);
            Type effectiveType = nullableType ?? type;

            if (value == null)
            {
                if (!effectiveType.IsValueType || nullableType != null)
                    return null;

                return Activator.CreateInstance(effectiveType);
            }

            if (effectiveType.IsInstanceOfType(value))
                return value;

            if (effectiveType.IsEnum)
            {
                Type enumBase = Enum.GetUnderlyingType(effectiveType);
                object numeric = Convert.ChangeType(value, enumBase, CultureInfo.InvariantCulture);
                return Enum.ToObject(effectiveType, numeric);
            }

            if (!effectiveType.IsValueType)
            {
                if (effectiveType.IsAssignableFrom(value.GetType()))
                    return value;

                throw new InvalidCastException(
                    $"Cannot coerce value of type '{value.GetType().FullName}' to '{effectiveType.FullName}'.");
            }

            if (effectiveType == typeof(IntPtr))
                return new IntPtr(ConvertToInt64Unchecked(value));

            if (effectiveType == typeof(UIntPtr))
                return new UIntPtr(ToUInt64Bits(value));

            return Convert.ChangeType(value, effectiveType, CultureInfo.InvariantCulture);
        }

        private static object AddValues(object left, object right)
        {
            if (TryComputeNativeIntArithmetic(left, right, isSubtraction: false, out object result))
                return result;

            dynamic lhs = left;
            dynamic rhs = right;
            return lhs + rhs;
        }

        private static object SubtractValues(object left, object right)
        {
            if (TryComputeNativeIntArithmetic(left, right, isSubtraction: true, out object result))
                return result;

            dynamic lhs = left;
            dynamic rhs = right;
            return lhs - rhs;
        }

        private static bool TryComputeNativeIntArithmetic(object left, object right, bool isSubtraction, out object result)
        {
            if (left is not IntPtr and not UIntPtr && right is not IntPtr and not UIntPtr)
            {
                result = 0;
                return false;
            }

            if (IntPtr.Size == 4)
            {
                uint lhs = ToUInt32Bits(left);
                uint rhs = ToUInt32Bits(right);
                uint value = isSubtraction ? unchecked(lhs - rhs) : unchecked(lhs + rhs);
                result = new IntPtr(unchecked((int)value));
                return true;
            }

            ulong lhs64 = ToUInt64Bits(left);
            ulong rhs64 = ToUInt64Bits(right);
            ulong value64 = isSubtraction ? unchecked(lhs64 - rhs64) : unchecked(lhs64 + rhs64);
            result = new IntPtr(unchecked((long)value64));
            return true;
        }

        private static object DivUnsigned(object left, object right)
        {
            if (Is32BitIntegral(left) && Is32BitIntegral(right))
            {
                uint denominator = ToUInt32Bits(right);
                uint numerator = ToUInt32Bits(left);
                return numerator / denominator;
            }

            ulong denominator64 = ToUInt64Bits(right);
            ulong numerator64 = ToUInt64Bits(left);
            return numerator64 / denominator64;
        }

        private static object RemainderUnsigned(object left, object right)
        {
            if (Is32BitIntegral(left) && Is32BitIntegral(right))
            {
                uint denominator = ToUInt32Bits(right);
                uint numerator = ToUInt32Bits(left);
                return numerator % denominator;
            }

            ulong denominator64 = ToUInt64Bits(right);
            ulong numerator64 = ToUInt64Bits(left);
            return numerator64 % denominator64;
        }

        private static int CompareSigned(object left, object right)
        {
            if (IsFloatLike(left) || IsFloatLike(right))
            {
                double lhs = Convert.ToDouble(left, CultureInfo.InvariantCulture);
                double rhs = Convert.ToDouble(right, CultureInfo.InvariantCulture);
                return lhs.CompareTo(rhs);
            }

            if (Uses64BitComparison(left, right))
            {
                long lhs = ConvertToInt64Unchecked(left);
                long rhs = ConvertToInt64Unchecked(right);
                return lhs.CompareTo(rhs);
            }

            int lhs32 = ConvertToInt32Unchecked(left);
            int rhs32 = ConvertToInt32Unchecked(right);
            return lhs32.CompareTo(rhs32);
        }

        private static int CompareUnsigned(object left, object right)
        {
            if (!Uses64BitComparison(left, right))
            {
                uint lhs = ToUInt32Bits(left);
                uint rhs = ToUInt32Bits(right);
                return lhs.CompareTo(rhs);
            }

            ulong lhs64 = ToUInt64Bits(left);
            ulong rhs64 = ToUInt64Bits(right);
            return lhs64.CompareTo(rhs64);
        }

        private static bool ValuesEqualSignedAware(object left, object right)
        {
            if (IsFloatLike(left) || IsFloatLike(right))
            {
                double lhs = Convert.ToDouble(left, CultureInfo.InvariantCulture);
                double rhs = Convert.ToDouble(right, CultureInfo.InvariantCulture);
                if (double.IsNaN(lhs) || double.IsNaN(rhs))
                    return false;

                return lhs == rhs;
            }

            if (left is bool || right is bool || left is char || right is char || left is string || right is string)
                return Equals(left, right);

            if (IsNumeric(left) && IsNumeric(right))
                return CompareSigned(left, right) == 0;

            return Equals(left, right);
        }

        private static bool ValuesEqualUnsignedAware(object left, object right)
        {
            if (IsFloatLike(left) || IsFloatLike(right))
            {
                double lhs = Convert.ToDouble(left, CultureInfo.InvariantCulture);
                double rhs = Convert.ToDouble(right, CultureInfo.InvariantCulture);
                if (double.IsNaN(lhs) || double.IsNaN(rhs))
                    return false;

                return lhs == rhs;
            }

            if (left is bool || right is bool || left is char || right is char || left is string || right is string)
                return Equals(left, right);

            if (IsNumeric(left) && IsNumeric(right))
                return CompareUnsigned(left, right) == 0;

            return Equals(left, right);
        }

        private static bool Is32BitIntegral(object value)
        {
            return value is sbyte
                || value is byte
                || value is short
                || value is ushort
                || value is int
                || value is uint
                || value is char
                || value is bool;
        }

        private static bool Uses64BitComparison(object left, object right)
        {
            return left is long
                || left is ulong
                || left is IntPtr
                || left is UIntPtr
                || right is long
                || right is ulong
                || right is IntPtr
                || right is UIntPtr;
        }

        private static bool IsFloatLike(object value)
        {
            return value is float || value is double || value is decimal;
        }

        private static bool IsNumeric(object value)
        {
            return value is sbyte
                || value is byte
                || value is short
                || value is ushort
                || value is int
                || value is uint
                || value is long
                || value is ulong
                || value is float
                || value is double
                || value is decimal
                || value is IntPtr
                || value is UIntPtr;
        }

        private static int ConvertToInt32Unchecked(object value)
        {
            switch (value)
            {
                case int i:
                    return i;
                case uint u:
                    return unchecked((int)u);
                case long l:
                    return unchecked((int)l);
                case ulong ul:
                    return unchecked((int)ul);
                case short s:
                    return s;
                case ushort us:
                    return us;
                case byte b:
                    return b;
                case sbyte sb:
                    return sb;
                case bool boolean:
                    return boolean ? 1 : 0;
                case char c:
                    return c;
                case float f:
                    return unchecked((int)f);
                case double d:
                    return unchecked((int)d);
                case decimal m:
                    return unchecked((int)m);
                case IntPtr p:
                    return p.ToInt32();
                case UIntPtr up:
                    return unchecked((int)up.ToUInt64());
                default:
                    return Convert.ToInt32(value, CultureInfo.InvariantCulture);
            }
        }

        private static long ConvertToInt64Unchecked(object value)
        {
            switch (value)
            {
                case long l:
                    return l;
                case ulong ul:
                    return unchecked((long)ul);
                case int i:
                    return i;
                case uint u:
                    return u;
                case short s:
                    return s;
                case ushort us:
                    return us;
                case byte b:
                    return b;
                case sbyte sb:
                    return sb;
                case bool boolean:
                    return boolean ? 1L : 0L;
                case char c:
                    return c;
                case float f:
                    return unchecked((long)f);
                case double d:
                    return unchecked((long)d);
                case decimal m:
                    return unchecked((long)m);
                case IntPtr p:
                    return p.ToInt64();
                case UIntPtr up:
                    return unchecked((long)up.ToUInt64());
                default:
                    return Convert.ToInt64(value, CultureInfo.InvariantCulture);
            }
        }

        private static uint ToUInt32Bits(object value)
        {
            switch (value)
            {
                case uint u:
                    return u;
                case int i:
                    return unchecked((uint)i);
                case ulong ul:
                    return unchecked((uint)ul);
                case long l:
                    return unchecked((uint)l);
                case ushort us:
                    return us;
                case short s:
                    return unchecked((uint)s);
                case byte b:
                    return b;
                case sbyte sb:
                    return unchecked((uint)sb);
                case bool boolean:
                    return boolean ? 1u : 0u;
                case char c:
                    return c;
                case IntPtr p:
                    return unchecked((uint)p.ToInt64());
                case UIntPtr up:
                    return unchecked((uint)up.ToUInt64());
                default:
                    return Convert.ToUInt32(value, CultureInfo.InvariantCulture);
            }
        }

        private static ulong ToUInt64Bits(object value)
        {
            switch (value)
            {
                case ulong ul:
                    return ul;
                case long l:
                    return unchecked((ulong)l);
                case uint u:
                    return u;
                case int i:
                    return unchecked((ulong)i);
                case ushort us:
                    return us;
                case short s:
                    return unchecked((ulong)s);
                case byte b:
                    return b;
                case sbyte sb:
                    return unchecked((ulong)sb);
                case bool boolean:
                    return boolean ? 1UL : 0UL;
                case char c:
                    return c;
                case IntPtr p:
                    return unchecked((ulong)p.ToInt64());
                case UIntPtr up:
                    return up.ToUInt64();
                default:
                    return Convert.ToUInt64(value, CultureInfo.InvariantCulture);
            }
        }

        private void RecordTrace(int ip, byte opcode, int stackBefore, int stackAfter)
        {
            string opcodeName = _decodedOpcodeMap.TryGetValue(opcode, out var zenOp)
                ? zenOp.ToString()
                : "<unknown>";

            _executionTrace.Enqueue($"{ip}:{opcodeName}[{stackBefore}->{stackAfter}]");
            while (_executionTrace.Count > 16)
                _executionTrace.Dequeue();
        }
    }
}
