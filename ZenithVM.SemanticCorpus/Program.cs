using System.Text.Json;

namespace ZenithVM.SemanticCorpus;

internal sealed class Program
{
    private static int Main(string[] args)
    {
        string? outputPath = ParseOutputPath(args);
        CorpusResult result = CorpusRunner.RunAll();
        string json = JsonSerializer.Serialize(result, new JsonSerializerOptions
        {
            WriteIndented = true
        });

        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            string fullPath = Path.GetFullPath(outputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath) ?? ".");
            File.WriteAllText(fullPath, json);
            Console.WriteLine($"[corpus] wrote result: {fullPath}");
            return 0;
        }

        Console.WriteLine(json);
        return 0;
    }

    private static string? ParseOutputPath(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (!string.Equals(args[i], "--output", StringComparison.OrdinalIgnoreCase))
                continue;

            if (i + 1 >= args.Length)
                throw new ArgumentException("Missing value for --output");

            return args[i + 1];
        }

        return null;
    }
}

internal sealed class CorpusResult
{
    public string Runtime { get; set; } = Environment.Version.ToString();
    public List<CaseResult> Cases { get; } = new();
}

internal sealed class CaseResult
{
    public string Name { get; set; } = string.Empty;
    public bool Threw { get; set; }
    public string? ExceptionType { get; set; }
    public string? ExceptionMessage { get; set; }
    public string? ReturnValue { get; set; }
}

internal static class CorpusRunner
{
    private static int _staticCounter = 5;

    public static CorpusResult RunAll()
    {
        _staticCounter = 5;
        var output = new CorpusResult();

        Run(output, "arithmetic_branch", () => ArithmeticBranch(11, 6));
        Run(output, "locals_args", () => LocalsAndArgs(7, 3));
        Run(output, "field_static", FieldAndStatic);
        Run(output, "array_ops", ArrayOps);
        Run(output, "boxing_cast", BoxingAndCast);
        Run(output, "interface_virtual", () => InterfaceAndVirtual());
        Run(output, "ref_out", RefOutFlow);
        Run(output, "address_ops", AddressOps);
        Run(output, "exception_try_catch_finally", () => ExceptionFlow());
        Run(output, "generic_type_method", GenericFlow);
        Run(output, "generic_methodspec_static", GenericMethodSpecStaticFlow);
        Run(output, "generic_instance_methodspec", GenericInstanceMethodSpecFlow);
        Run(output, "generic_constructor", GenericConstructorFlow);
        Run(output, "generic_interface_dispatch", GenericInterfaceDispatchFlow);
        Run(output, "generic_virtual_dispatch", GenericVirtualDispatchFlow);
        Run(output, "generic_ldtoken_closed_type", GenericLdtokenClosedTypeFlow);
        Run(output, "generic_ldftn_closed_target", GenericLdftnClosedTargetFlow);
        Run(output, "generic_ldvirtftn_closed_target", GenericLdvirtftnClosedTargetFlow);
        Run(output, "constructors_cctors", () => ConstructorFlow());
        Run(output, "recursion", () => Factorial(6));
        Run(output, "delegates_lambdas", () => DelegateFlow());
        Run(output, "delegate_instance_method_group", () => DelegateInstanceMethodGroupFlow());
        Run(output, "delegate_closure_capture", () => DelegateClosureCaptureFlow());
        Run(output, "delegate_multicast", () => DelegateMulticastFlow());
        Run(output, "delegate_multicast_return", () => DelegateMulticastReturnFlow());
        Run(output, "delegate_remove", () => DelegateRemoveFlow());
        Run(output, "delegate_generic_target", () => DelegateGenericTargetFlow());
        Run(output, "delegate_generic_instance_target", () => DelegateGenericInstanceTargetFlow());
        Run(output, "delegate_virtual_interface_target", () => DelegateVirtualInterfaceFlow());
        Run(output, "delegate_open_instance_method_group", () => DelegateOpenInstanceMethodGroupFlow());
        Run(output, "delegate_open_virtual_method_group", () => DelegateOpenVirtualMethodGroupFlow());
        Run(output, "delegate_open_interface_method_group", () => DelegateOpenInterfaceMethodGroupFlow());
        Run(output, "delegate_local_function_capture", () => DelegateLocalFunctionFlow());
        Run(output, "native_int", NativeIntFlow);
        Run(output, "throw_surface", () => ThrowSurface());

        output.Cases.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return output;
    }

    private static void Run(CorpusResult output, string name, Func<object?> test)
    {
        var row = new CaseResult { Name = name };
        try
        {
            object? result = test();
            row.ReturnValue = SerializeValue(result);
        }
        catch (Exception ex)
        {
            Exception root = UnwrapInvocationException(ex);
            row.Threw = true;
            row.ExceptionType = root.GetType().FullName;
            row.ExceptionMessage = root.Message;
        }

        output.Cases.Add(row);
    }

    private static Exception UnwrapInvocationException(Exception ex)
    {
        Exception current = ex;
        while (current is System.Reflection.TargetInvocationException tie && tie.InnerException != null)
            current = tie.InnerException;
        return current;
    }

    private static int ArithmeticBranch(int a, int b)
    {
        int x = a * 2 + b;
        if (x > 20)
            x -= 3;
        else
            x += 9;
        return x ^ 0x2A;
    }

    private static int LocalsAndArgs(int left, int right)
    {
        int tmp = left;
        tmp += right;
        tmp *= 4;
        tmp /= 2;
        return tmp - left;
    }

    private sealed class Holder
    {
        public int Value;
        public static int Shared;
    }

    private static string FieldAndStatic()
    {
        var holder = new Holder { Value = 9 };
        Holder.Shared = holder.Value + _staticCounter;
        holder.Value = Holder.Shared - 2;
        return $"{holder.Value}:{Holder.Shared}";
    }

    private static string ArrayOps()
    {
        int[] arr = [3, 6, 9, 12];
        arr[1] += arr[0];
        arr[3] -= arr[2];
        return string.Join(",", arr);
    }

    private static string BoxingAndCast()
    {
        object boxed = 123;
        int unboxed = (int)boxed;
        object again = unboxed + 7;
        return $"{again.GetType().Name}:{(int)again}";
    }

    private interface IOp
    {
        int Eval(int x);
    }

    private delegate int ProbeOpenDelegate(DelegateProbe probe, int value);
    private delegate int OpOpenDelegate(OpImpl op, int value);
    private delegate int InterfaceOpenDelegate(IOp op, int value);

    private class OpImpl : IOp
    {
        public virtual int Eval(int x) => x + 4;
    }

    private sealed class OpOverride : OpImpl
    {
        public override int Eval(int x) => base.Eval(x) * 2;
    }

    private static int InterfaceAndVirtual()
    {
        IOp op = new OpOverride();
        return op.Eval(5);
    }

    private static string RefOutFlow()
    {
        int value = 10;
        RefMutate(ref value, out int extra);
        return $"{value}:{extra}";
    }

    private static void RefMutate(ref int value, out int extra)
    {
        value += 13;
        extra = value * 2;
    }

    private static string AddressOps()
    {
        var holder = new Holder { Value = 7 };
        int[] arr = [1, 5, 8];
        Bump(ref holder.Value);
        Bump(ref arr[1]);
        return $"{holder.Value}:{arr[1]}";
    }

    private static void Bump(ref int target) => target += 11;

    private static int ExceptionFlow()
    {
        int marker = 0;
        try
        {
            try
            {
                marker += 3;
                throw new InvalidOperationException("boom");
            }
            catch (InvalidOperationException)
            {
                marker += 10;
                throw;
            }
        }
        catch (Exception ex)
        {
            marker += ex.Message.Length;
        }
        finally
        {
            marker += 1;
        }

        return marker;
    }

    private static string GenericFlow()
    {
        List<int> values = [2, 4, 6];
        int one = Echo(values[1]);
        string two = Echo("ok");
        return $"{one}:{two}";
    }

    private static T Echo<T>(T value) => value;

    private static T PickGeneric<T>(T left, T right, bool takeLeft) => takeLeft ? left : right;

    private static string FormatGeneric<T>(T value) => typeof(T).Name + ":" + SerializeValue(value);

    private sealed class GenericMethodHost<T>
    {
        private readonly T _seed;

        public GenericMethodHost(T seed)
        {
            _seed = seed;
        }

        public string Pair<U>(U value) => SerializeValue(_seed) + ":" + SerializeValue(value);
    }

    private sealed class GenericCtorBox<T>
    {
        public GenericCtorBox(T value)
        {
            Value = value;
        }

        public T Value { get; }
    }

    private interface IGenericTransform<T>
    {
        string Apply(T value);
    }

    private sealed class IntTransform : IGenericTransform<int>
    {
        public string Apply(int value) => "iface:" + (value + 2);
    }

    private class GenericVirtualBase<T>
    {
        public virtual string Render(T value) => "base:" + SerializeValue(value);
    }

    private sealed class GenericVirtualDerived : GenericVirtualBase<int>
    {
        public override string Render(int value) => "virt:" + (value * 3);
    }

    private interface IGenericFormatter<T>
    {
        string Format(T value);
    }

    private sealed class IntFormatter : IGenericFormatter<int>
    {
        public string Format(int value) => "fmt:" + value;
    }

    private static string GenericMethodSpecStaticFlow()
    {
        int chosen = PickGeneric(4, 9, false);
        string formatted = FormatGeneric("token");
        return $"{chosen}:{formatted}";
    }

    private static string GenericInstanceMethodSpecFlow()
    {
        var host = new GenericMethodHost<int>(12);
        return host.Pair("ok");
    }

    private static string GenericConstructorFlow()
    {
        var box = new GenericCtorBox<string>("ctor");
        return box.Value + ":" + typeof(GenericCtorBox<int>).Name;
    }

    private static string GenericInterfaceDispatchFlow()
    {
        IGenericTransform<int> transform = new IntTransform();
        return transform.Apply(7);
    }

    private static string GenericVirtualDispatchFlow()
    {
        GenericVirtualBase<int> probe = new GenericVirtualDerived();
        return probe.Render(6);
    }

    private static string GenericLdtokenClosedTypeFlow()
    {
        Type target = typeof(Dictionary<string, int>);
        return $"{target.GetGenericArguments().Length}:{target.GetGenericTypeDefinition().Name}";
    }

    private static string GenericLdftnClosedTargetFlow()
    {
        Func<int, string> formatter = FormatGeneric<int>;
        return formatter(8);
    }

    private static string GenericLdvirtftnClosedTargetFlow()
    {
        IGenericFormatter<int> formatter = new IntFormatter();
        Func<int, string> bound = formatter.Format;
        return bound(11);
    }

    private sealed class CtorProbe
    {
        private static readonly int Seed;

        static CtorProbe()
        {
            Seed = 77;
        }

        public CtorProbe(int x)
        {
            Value = Seed + x;
        }

        public int Value { get; }
    }

    private static int ConstructorFlow()
    {
        var probe = new CtorProbe(5);
        return probe.Value;
    }

    private static int Factorial(int n) => n <= 1 ? 1 : n * Factorial(n - 1);

    private static int DelegateFlow()
    {
        Func<int, int> add = x => x + 5;
        Func<int, int> mul = x => x * 3;
        return mul(add(4));
    }

    private sealed class DelegateProbe
    {
        private readonly int _offset;

        public DelegateProbe(int offset)
        {
            _offset = offset;
        }

        public int AddOffset(int value) => value + _offset;
    }

    private sealed class GenericDelegateProbe<T>
    {
        private readonly T _prefix;

        public GenericDelegateProbe(T prefix)
        {
            _prefix = prefix;
        }

        public string Merge(T value) => SerializeValue(_prefix) + ":" + SerializeValue(value);
    }

    private static int DelegateInstanceMethodGroupFlow()
    {
        var probe = new DelegateProbe(4);
        Func<int, int> add = probe.AddOffset;
        return add(6);
    }

    private static int DelegateClosureCaptureFlow()
    {
        int seed = 7;
        Func<int, int> add = x => x + seed;
        seed = 11;
        return add(3);
    }

    private static int DelegateMulticastFlow()
    {
        int total = 0;
        Action<int> chain = x => total += x;
        chain += x => total = total * 2 + x;
        chain(5);
        return total;
    }

    private static int DelegateMulticastReturnFlow()
    {
        Func<int, int> chain = x => x + 1;
        chain += x => x * 4;
        return chain(3);
    }

    private static int DelegateRemoveFlow()
    {
        int total = 0;
        Action<int> first = x => total += x;
        Action<int> second = x => total += x * 10;
        Action<int>? chain = first + second;
        chain -= first;
        chain!(3);
        return total;
    }

    private static string DelegateGenericTargetFlow()
    {
        Func<int, int> echoInt = Echo;
        Func<string, string> echoString = Echo;
        return $"{echoInt(9)}:{echoString("generic")}";
    }

    private static string DelegateGenericInstanceTargetFlow()
    {
        var probe = new GenericDelegateProbe<string>("left");
        Func<string, string> merge = probe.Merge;
        return merge("right");
    }

    private static int DelegateVirtualInterfaceFlow()
    {
        OpImpl concrete = new OpOverride();
        IOp viaInterface = concrete;
        Func<int, int> direct = concrete.Eval;
        Func<int, int> indirect = viaInterface.Eval;
        return direct(3) + indirect(4);
    }

    private static int DelegateOpenInstanceMethodGroupFlow()
    {
        var method = typeof(DelegateProbe).GetMethod(nameof(DelegateProbe.AddOffset))
            ?? throw new InvalidOperationException("DelegateProbe.AddOffset not found.");
        ProbeOpenDelegate open = method.CreateDelegate<ProbeOpenDelegate>();
        return open(new DelegateProbe(8), 5);
    }

    private static int DelegateOpenVirtualMethodGroupFlow()
    {
        var method = typeof(OpImpl).GetMethod(nameof(OpImpl.Eval))
            ?? throw new InvalidOperationException("OpImpl.Eval not found.");
        OpOpenDelegate open = method.CreateDelegate<OpOpenDelegate>();
        return open(new OpOverride(), 5);
    }

    private static int DelegateOpenInterfaceMethodGroupFlow()
    {
        var method = typeof(IOp).GetMethod(nameof(IOp.Eval))
            ?? throw new InvalidOperationException("IOp.Eval not found.");
        InterfaceOpenDelegate open = method.CreateDelegate<InterfaceOpenDelegate>();
        return open(new OpOverride(), 4);
    }

    private static int DelegateLocalFunctionFlow()
    {
        int seed = 5;
        int Local(int x) => x + seed;
        Func<int, int> add = Local;
        seed = 9;
        return add(2);
    }

    private static string NativeIntFlow()
    {
        nint x = 9;
        nint y = x + 4;
        return y.ToString();
    }

    private static int ThrowSurface()
    {
        try
        {
            throw new ApplicationException("surface");
        }
        catch (ApplicationException ex)
        {
            return ex.Message.Length;
        }
    }

    private static string SerializeValue(object? value)
    {
        if (value == null)
            return "null";

        return value switch
        {
            string s => s,
            _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? value.ToString() ?? string.Empty
        };
    }
}
