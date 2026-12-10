using System.Globalization;
using System.Resources;
using Newtonsoft.Json;
using Plugin.Contracts;

namespace GreeterPlugin;

[PluginInfo("greeter", "Greets in the current culture; uses a private dependency and Newtonsoft.Json")]
public sealed class Greeter : IPlugin
{
#if PLUGIN_V2
    public const int Version = 2;
#else
    public const int Version = 1;
#endif

    // Strings.resx / Strings.de.resx; the German strings ship as de/GreeterPlugin.resources.dll (a satellite assembly).
    static readonly ResourceManager s_strings = new("GreeterPlugin.Strings", typeof(Greeter).Assembly);

    public string Name => $"greeter v{Version}";

    public string Execute(string input)
    {
        string greeting = $"{s_strings.GetString("Hello")}, {input} (v{Version})";
        return Version == 2 ? Text.Shout.Loud(greeting) : greeting;
    }

    public async Task<string> ExecuteAsync(string input, CancellationToken cancellationToken)
    {
        int before = Environment.CurrentManagedThreadId;
        string result = await Task.Run(() => Execute(input), cancellationToken).ConfigureAwait(false);
        await Task.Delay(10, cancellationToken).ConfigureAwait(false);
        return $"{result} [threads {before}->{Environment.CurrentManagedThreadId}]";
    }

    /// <summary>Exercises the NuGet dependency (heavy on reflection).</summary>
    public string ToJson(object value) => JsonConvert.SerializeObject(value);

    public T RoundTrip<T>(T value) => JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject(value))!;

    public static string Localized(string cultureName)
    {
        return s_strings.GetString("Hello", CultureInfo.GetCultureInfo(cultureName))!;
    }
}

/// <summary>A generic type the app instantiates over its own and the plugin's types.</summary>
public sealed class Box<T>(T value)
{
    public T Value { get; } = value;
    public override string ToString() => $"Box<{typeof(T).Name}>({Value})";
}

public sealed record Point(int X, int Y);
