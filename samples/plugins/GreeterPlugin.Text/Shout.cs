namespace GreeterPlugin.Text;

public static class Shout
{
    public static string Loud(string text) => text.ToUpperInvariant() + "!";

    /// <summary>Called through reflection after loading this assembly from a byte array.</summary>
    public static int Twice(int value) => value * 2;
}
