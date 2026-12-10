using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Plugin.Contracts;
using static Harness;

/// <summary>
/// Loads plugins that were built separately from this app (samples/plugins, published to plugins/ next to it) and
/// runs their code: the "host loads an ordinary assembly and runs it" scenario.
/// </summary>
static class PluginChecks
{
    sealed class PluginLoadContext(string mainAssemblyPath, bool collectible)
        : AssemblyLoadContext(Path.GetFileNameWithoutExtension(mainAssemblyPath), collectible)
    {
        readonly AssemblyDependencyResolver _resolver = new(mainAssemblyPath);

        protected override Assembly? Load(AssemblyName name)
        {
            // The contract must come from the default context, or the plugin's IPlugin would be a different type.
            if (name.Name == typeof(IPlugin).Assembly.GetName().Name)
                return null;
            string? path = _resolver.ResolveAssemblyToPath(name);
            return path != null ? LoadFromAssemblyPath(path) : null;
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            string? path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return path != null ? LoadUnmanagedDllFromPath(path) : IntPtr.Zero;
        }
    }

    static string PluginRoot()
    {
        string? fromEnv = Environment.GetEnvironmentVariable("CONFORMANCE_PLUGINS");
        return !string.IsNullOrEmpty(fromEnv) ? fromEnv : Path.Combine(AppContext.BaseDirectory, "plugins");
    }

    static string PluginPath(string folder, string assembly) => Path.Combine(PluginRoot(), folder, assembly + ".dll");

    static IPlugin CreatePlugin(Assembly assembly) =>
        assembly.GetTypes()
            .Where(t => typeof(IPlugin).IsAssignableFrom(t) && !t.IsAbstract)
            .Select(t => (IPlugin)Activator.CreateInstance(t)!)
            .Single();

    public static void Run()
    {
        Group("plugins");
        string greeterV1 = PluginPath("greeter-v1", "GreeterPlugin");
        string greeterV2 = PluginPath("greeter-v2", "GreeterPlugin");
        Check("plugin folder present", () => File.Exists(greeterV1) ? PluginRoot() : throw new FileNotFoundException(greeterV1));

        Check("AssemblyDependencyResolver", () =>
        {
            var resolver = new AssemblyDependencyResolver(greeterV1);
            string json = resolver.ResolveAssemblyToPath(new AssemblyName("Newtonsoft.Json")) ?? throw new Exception("Newtonsoft.Json not resolved");
            string text = resolver.ResolveAssemblyToPath(new AssemblyName("GreeterPlugin.Text")) ?? throw new Exception("GreeterPlugin.Text not resolved");
            string? contract = resolver.ResolveAssemblyToPath(new AssemblyName("Plugin.Contracts"));
            if (contract != null)
                throw new Exception("contract should not be part of the plugin: " + contract);
            string? de = resolver.ResolveAssemblyToPath(new AssemblyName("GreeterPlugin.resources, Culture=de"));
            return $"{Path.GetFileName(json)}, {Path.GetFileName(text)}, satellite {(de != null ? "de/" + Path.GetFileName(de) : "none")}";
        });

        Check("load + run (LoadFromAssemblyPath, own ALC)", () =>
        {
            var context = new PluginLoadContext(greeterV1, collectible: false);
            IPlugin plugin = CreatePlugin(context.LoadFromAssemblyPath(greeterV1));
            string result = plugin.Execute("PS5");
            // The greeting word follows the current culture (Hello / Hallo); the rest is fixed.
            return result.EndsWith(", PS5 (v1)", StringComparison.Ordinal) ? $"{plugin.Name}: {result}" : throw new Exception(result);
        });

        Check("contract type identity across ALCs", () =>
        {
            var context = new PluginLoadContext(greeterV1, collectible: true);
            try
            {
                Assembly asm = context.LoadFromAssemblyPath(greeterV1);
                Type iface = asm.GetType("GreeterPlugin.Greeter")!.GetInterfaces().Single(i => i.Name == nameof(IPlugin));
                if (iface != typeof(IPlugin))
                    throw new Exception("IPlugin was loaded twice");
                return $"plugin ALC '{AssemblyLoadContext.GetLoadContext(asm)!.Name}', contract ALC '{AssemblyLoadContext.GetLoadContext(iface.Assembly)!.Name}'";
            }
            finally { context.Unload(); }
        });

        Check("private + NuGet dependencies, reflection-heavy code", () =>
        {
            var context = new PluginLoadContext(greeterV1, collectible: true);
            try
            {
                Assembly asm = context.LoadFromAssemblyPath(greeterV1);
                object greeter = Activator.CreateInstance(asm.GetType("GreeterPlugin.Greeter")!)!;
                Type pointType = asm.GetType("GreeterPlugin.Point")!;
                object point = Activator.CreateInstance(pointType, 3, 4)!;
                string json = (string)greeter.GetType().GetMethod("ToJson")!.Invoke(greeter, [point])!;
                // Generic method over a plugin type, instantiated from the app.
                object roundTrip = greeter.GetType().GetMethod("RoundTrip")!.MakeGenericMethod(pointType).Invoke(greeter, [point])!;
                if (!roundTrip.Equals(point))
                    throw new Exception($"round trip {roundTrip} != {point}");
                Assembly newtonsoft = context.Assemblies.FirstOrDefault(a => a.GetName().Name == "Newtonsoft.Json")
                    ?? throw new Exception("Newtonsoft.Json was not loaded into the plugin's context");
                return $"{json} -> {roundTrip}, Newtonsoft.Json {newtonsoft.GetName().Version}";
            }
            finally { context.Unload(); }
        });

        Check("satellite resources (de)", () =>
        {
            var context = new PluginLoadContext(greeterV1, collectible: true);
            try
            {
                Type greeter = context.LoadFromAssemblyPath(greeterV1).GetType("GreeterPlugin.Greeter")!;
                MethodInfo localized = greeter.GetMethod("Localized")!;
                string de = (string)localized.Invoke(null, ["de-DE"])!, en = (string)localized.Invoke(null, ["en-US"])!;
                return de == "Hallo" && en == "Hello" ? $"de={de} en={en}" : throw new Exception($"de={de} en={en}");
            }
            finally { context.Unload(); }
        });

        Check("reflection: attributes, generics over plugin types", () =>
        {
            var context = new PluginLoadContext(greeterV1, collectible: true);
            try
            {
                Assembly asm = context.LoadFromAssemblyPath(greeterV1);
                Type greeter = asm.GetType("GreeterPlugin.Greeter")!;
                var info = greeter.GetCustomAttribute<PluginInfoAttribute>() ?? throw new Exception("no PluginInfo");
                Type pointType = asm.GetType("GreeterPlugin.Point")!;
                Type boxOpen = asm.GetType("GreeterPlugin.Box`1")!;
                object boxInt = Activator.CreateInstance(boxOpen.MakeGenericType(typeof(int)), 42)!;
                object boxPoint = Activator.CreateInstance(boxOpen.MakeGenericType(pointType), Activator.CreateInstance(pointType, 1, 2))!;
                var list = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(pointType))!;
                list.Add(Activator.CreateInstance(pointType, 5, 6));
                var dict = (System.Collections.IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(string), boxOpen.MakeGenericType(pointType)))!;
                dict["a"] = boxPoint;
                int members = asm.GetTypes().Sum(t => t.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).Length);
                return $"[{info.Id}] {boxInt} {boxPoint} List<Point>={list.Count} Dict={dict.Count} members={members}";
            }
            finally { context.Unload(); }
        });

        Check("async plugin code", async () =>
        {
            var context = new PluginLoadContext(greeterV1, collectible: true);
            try
            {
                IPlugin plugin = CreatePlugin(context.LoadFromAssemblyPath(greeterV1));
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                return (object?)await plugin.ExecuteAsync("async", cts.Token);
            }
            finally { context.Unload(); }
        });

        Check("collectible ALC unloads", () =>
        {
            (WeakReference weak, string result) = LoadRunAndUnload(greeterV1);
            int collections = WaitForUnload(weak);
            return collections >= 0 ? $"{result}; unloaded after {collections} GC(s)" : throw new Exception("context still alive after 20 GCs");
        });

        Check("swap code: unload v1, load v2 (app unchanged)", () =>
        {
            (WeakReference weak1, string r1) = LoadRunAndUnload(greeterV1);
            int collections = WaitForUnload(weak1);
            if (collections < 0)
                throw new Exception("v1 context still alive after 20 GCs");
            (WeakReference weak2, string r2) = LoadRunAndUnload(greeterV2);
            if (WaitForUnload(weak2) < 0)
                throw new Exception("v2 context still alive after 20 GCs");
            if (!r1.Contains("(v1)") || !r2.Contains("(V2)"))
                throw new Exception($"{r1} | {r2}");
            return $"v1: {r1} (unloaded after {collections} GC) -> v2: {r2}";
        });

        Check("v1 and v2 side by side", () =>
        {
            var c1 = new PluginLoadContext(greeterV1, collectible: true);
            var c2 = new PluginLoadContext(greeterV2, collectible: true);
            try
            {
                Assembly a1 = c1.LoadFromAssemblyPath(greeterV1), a2 = c2.LoadFromAssemblyPath(greeterV2);
                string r1 = CreatePlugin(a1).Execute("x"), r2 = CreatePlugin(a2).Execute("x");
                return a1.GetName().Version!.Major == 1 && a2.GetName().Version!.Major == 2 && r1 != r2
                    ? $"{a1.GetName().Version} '{r1}' / {a2.GetName().Version} '{r2}'"
                    : throw new Exception($"{r1} / {r2}");
            }
            finally { c1.Unload(); c2.Unload(); }
        });

        Check("LoadFromStream (assembly from bytes)", () =>
        {
            byte[] image = File.ReadAllBytes(PluginPath("text", "GreeterPlugin.Text"));
            var context = new AssemblyLoadContext("bytes", isCollectible: true);
            try
            {
                Assembly asm = context.LoadFromStream(new MemoryStream(image));
                int twice = (int)asm.GetType("GreeterPlugin.Text.Shout")!.GetMethod("Twice")!.Invoke(null, [21])!;
                return twice == 42 ? $"{image.Length} bytes, Location='{asm.Location}', Twice(21)={twice}" : throw new Exception($"Twice(21)={twice}");
            }
            finally { context.Unload(); }
        });

        Check("Roslyn: compile + run C# at run time (plugin)", () =>
        {
            string path = PluginPath("csharp", "ScriptPlugin");
            var context = new PluginLoadContext(path, collectible: true);
            try
            {
                IPlugin runner = CreatePlugin(context.LoadFromAssemblyPath(path));
                const string source = """
                    using System.Linq;
                    public static class Script
                    {
                        public static object Run()
                        {
                            var primes = Enumerable.Range(2, 200).Where(n => Enumerable.Range(2, n - 2).All(d => n % d != 0)).ToArray();
                            return $"{primes.Length} primes below 202, last {primes[^1]}, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}";
                        }
                    }
                    """;
                string result = runner.Execute(source);
                return result.StartsWith("46 primes below 202, last 199", StringComparison.Ordinal) ? result : throw new Exception(result);
            }
            finally { context.Unload(); }
        }, timeoutSeconds: 240);
    }

    // Kept out of line so no reference to the context survives on this frame.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static (WeakReference, string) LoadRunAndUnload(string path)
    {
        var context = new PluginLoadContext(path, collectible: true);
        IPlugin plugin = CreatePlugin(context.LoadFromAssemblyPath(path));
        string result = plugin.Execute("unload");
        context.Unload();
        // Tracks the plugin's assembly (long weak reference): it goes away only when the context is really unloaded,
        // not merely when the AssemblyLoadContext object becomes unreachable.
        return (new WeakReference(plugin.GetType().Assembly, trackResurrection: true), result);
    }

    static int WaitForUnload(WeakReference weak)
    {
        for (int i = 1; i <= 20; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            if (!weak.IsAlive)
                return i;
        }
        return -1;
    }
}
