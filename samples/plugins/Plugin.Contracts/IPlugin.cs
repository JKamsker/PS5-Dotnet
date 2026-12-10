namespace Plugin.Contracts;

/// <summary>What a plugin offers to the app that loads it. The app finds implementations by reflection.</summary>
public interface IPlugin
{
    string Name { get; }

    /// <summary>Runs the plugin's main action on <paramref name="input"/> and returns its result as text.</summary>
    string Execute(string input);

    /// <summary>Same as <see cref="Execute"/>, but may hop threads inside the plugin.</summary>
    Task<string> ExecuteAsync(string input, CancellationToken cancellationToken);
}

/// <summary>Describes a plugin type; read by the app through reflection.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
public sealed class PluginInfoAttribute(string id, string description) : Attribute
{
    public string Id { get; } = id;
    public string Description { get; } = description;
}
