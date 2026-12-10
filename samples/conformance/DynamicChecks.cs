using System.Dynamic;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using static Harness;

/// <summary>Code generated and run at run time: expression trees, IL emit, emitted assemblies, the dynamic binder.</summary>
static class DynamicChecks
{
    public static void Run()
    {
        Group("dynamic");

        Check("Expression.Compile (JIT)", () =>
        {
            ParameterExpression x = Expression.Parameter(typeof(int), "x");
            if (!RuntimeFeature.IsDynamicCodeCompiled)
                throw new Exception("RuntimeFeature.IsDynamicCodeCompiled is false: expression trees would be interpreted");
            var square = Expression.Lambda<Func<int, int>>(Expression.Add(Expression.Multiply(x, x), Expression.Constant(1)), x).Compile();
            return square(12) == 145 ? "x*x+1 at 12 = 145 (compiled)" : throw new Exception(square(12).ToString());
        });

        Check("Expression.Compile (interpreter) + closure", () =>
        {
            int offset = 7;
            Expression<Func<int, int>> e = v => v + offset;
            Func<int, int> f = e.Compile(preferInterpretation: true);
            return f(35) == 42 ? "v+offset = 42" : throw new Exception(f(35).ToString());
        });

        Check("DynamicMethod + ILGenerator", () =>
        {
            var method = new DynamicMethod("Mul", typeof(long), [typeof(long), typeof(long)], typeof(DynamicChecks).Module);
            ILGenerator il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Ret);
            var mul = method.CreateDelegate<Func<long, long, long>>();
            return mul(6, 7) == 42 ? "6*7 = 42" : throw new Exception(mul(6, 7).ToString());
        });

        Check("AssemblyBuilder (Run): new type + virtual call", () => EmitGreeter(AssemblyBuilderAccess.Run, "emit-run"));

        Check("AssemblyBuilder (RunAndCollect) is collected", () =>
        {
            WeakReference weak = EmitCollectible();
            for (int i = 1; i <= 20; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                if (!weak.IsAlive)
                    return $"collected after {i} GC(s)";
            }
            throw new Exception("emitted type still alive after 20 GCs");
        });

        Check("PersistedAssemblyBuilder -> bytes -> load + run", () =>
        {
            var builder = new PersistedAssemblyBuilder(new AssemblyName("Persisted"), typeof(object).Assembly);
            ModuleBuilder module = builder.DefineDynamicModule("Persisted");
            TypeBuilder type = module.DefineType("Calc", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            MethodBuilder fib = type.DefineMethod("Fib", MethodAttributes.Public | MethodAttributes.Static, typeof(int), [typeof(int)]);
            ILGenerator il = fib.GetILGenerator();
            Label recurse = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Bge_S, recurse);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(recurse);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Call, fib);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Call, fib);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ret);
            type.CreateType();
            using var image = new MemoryStream();
            builder.Save(image);
            image.Position = 0;
            var context = new AssemblyLoadContext("persisted", isCollectible: true);
            try
            {
                int result = (int)context.LoadFromStream(image).GetType("Calc")!.GetMethod("Fib")!.Invoke(null, [20])!;
                return result == 6765 ? $"{image.Length} byte assembly, Fib(20) = {result}" : throw new Exception(result.ToString());
            }
            finally { context.Unload(); }
        });

        Check("dynamic binder (ExpandoObject, late-bound calls)", () =>
        {
            dynamic bag = new ExpandoObject();
            bag.Count = 40;
            bag.Count += 2;
            dynamic text = "conformance";
            int length = text.Length;
            dynamic list = new List<int> { 1, 2, 3 };
            list.Add(4);
            return bag.Count == 42 && length == 11 && list.Count == 4 ? $"Count={bag.Count} Length={length} list={list.Count}" : throw new Exception("wrong values");
        });

        Check("Activator / generic instantiation at run time", () =>
        {
            Type closed = typeof(Dictionary<,>).MakeGenericType(typeof(Guid), typeof(List<DateTimeOffset>));
            var dict = (System.Collections.IDictionary)Activator.CreateInstance(closed)!;
            dict[Guid.Empty] = new List<DateTimeOffset> { DateTimeOffset.UnixEpoch };
            MethodInfo empty = typeof(Array).GetMethod(nameof(Array.Empty))!.MakeGenericMethod(typeof(ValueTuple<int, string>));
            return $"{closed.Name} count={dict.Count}, {((Array)empty.Invoke(null, null)!).GetType().Name}";
        });
    }

    static string EmitGreeter(AssemblyBuilderAccess access, string name)
    {
        AssemblyBuilder asm = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(name), access);
        ModuleBuilder module = asm.DefineDynamicModule(name);
        TypeBuilder type = module.DefineType("Emitted.Greeter", TypeAttributes.Public, typeof(object));
        FieldBuilder field = type.DefineField("_name", typeof(string), FieldAttributes.Private);
        ConstructorBuilder ctor = type.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, [typeof(string)]);
        ILGenerator il = ctor.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, field);
        il.Emit(OpCodes.Ret);
        MethodBuilder toString = type.DefineMethod("ToString", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig, typeof(string), Type.EmptyTypes);
        il = toString.GetILGenerator();
        il.Emit(OpCodes.Ldstr, "emitted greeter for ");
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, field);
        il.Emit(OpCodes.Call, typeof(string).GetMethod(nameof(string.Concat), [typeof(string), typeof(string)])!);
        il.Emit(OpCodes.Ret);
        type.DefineMethodOverride(toString, typeof(object).GetMethod(nameof(ToString))!);
        Type created = type.CreateType();
        object instance = Activator.CreateInstance(created, "PS5")!;
        string text = instance.ToString()!; // virtual call into emitted code
        return text == "emitted greeter for PS5" ? text : throw new Exception(text);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference EmitCollectible()
    {
        AssemblyBuilder asm = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("emit-collect"), AssemblyBuilderAccess.RunAndCollect);
        TypeBuilder type = asm.DefineDynamicModule("m").DefineType("T", TypeAttributes.Public);
        MethodBuilder m = type.DefineMethod("Answer", MethodAttributes.Public | MethodAttributes.Static, typeof(int), Type.EmptyTypes);
        ILGenerator il = m.GetILGenerator();
        il.Emit(OpCodes.Ldc_I4, 42);
        il.Emit(OpCodes.Ret);
        Type created = type.CreateType();
        int answer = (int)created.GetMethod("Answer")!.Invoke(null, null)!;
        if (answer != 42)
            throw new Exception(answer.ToString());
        return new WeakReference(created, trackResurrection: true);
    }
}
