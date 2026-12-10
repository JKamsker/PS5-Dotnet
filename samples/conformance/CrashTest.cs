using System.Runtime.InteropServices;

/// <summary>
/// Opt-in check of ps5host's fatal-signal report: env.CONFORMANCE_CRASH=native makes the app fault in native code
/// (libc strlen on a null pointer), which the runtime does not turn into a managed exception. The host should log
/// "ps5host: fatal signal 11 (SIGSEGV) ..." and exit with 139.
/// </summary>
internal static partial class CrashTest
{
    [LibraryImport("libc", EntryPoint = "strlen")]
    private static partial nuint Strlen(nint text);

    public static void RunIfRequested()
    {
        if (Environment.GetEnvironmentVariable("CONFORMANCE_CRASH") != "native")
            return;
        Console.WriteLine("crash test: calling strlen(NULL) in libc");
        Console.WriteLine($"crash test: strlen returned {Strlen(0)} (no fault?)");
        Environment.Exit(3);
    }
}
