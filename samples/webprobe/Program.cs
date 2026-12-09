using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection.Emit;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

// Runs the pieces ASP.NET Core needs on its first request, one at a time, so a hang shows which one it is.
var current = "startup";
var stepWatch = Stopwatch.StartNew();
var watchdog = new Thread(() =>
{
    while (true)
    {
        Thread.Sleep(5000);
        Console.WriteLine($"   ... still in '{current}' after {stepWatch.Elapsed.TotalSeconds:F0} s " +
            $"(pool threads={ThreadPool.ThreadCount} pending={ThreadPool.PendingWorkItemCount} completed={ThreadPool.CompletedWorkItemCount})");
    }
}) { IsBackground = true };
watchdog.Start();

void Step(string name, Func<object?> body)
{
    current = name;
    stepWatch.Restart();
    Console.WriteLine($"[ .. ] {name}");
    try
    {
        var result = body();
        Console.WriteLine($"[ ok ] {name}: {result} ({stepWatch.ElapsedMilliseconds} ms)");
    }
    catch (Exception e)
    {
        Console.WriteLine($"[FAIL] {name}: {e}");
    }
}

Step("Expression.Compile", () =>
{
    var x = Expression.Parameter(typeof(int), "x");
    var f = Expression.Lambda<Func<int, int>>(Expression.Multiply(x, Expression.Constant(3)), x).Compile();
    return f(14);
});
Step("Expression.Compile(preferInterpretation)", () =>
{
    var x = Expression.Parameter(typeof(int), "x");
    return Expression.Lambda<Func<int, int>>(Expression.Add(x, Expression.Constant(1)), x).Compile(true)(41);
});
Step("DynamicMethod", () =>
{
    var dm = new DynamicMethod("Add2", typeof(int), new[] { typeof(int) });
    var il = dm.GetILGenerator();
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldc_I4_2);
    il.Emit(OpCodes.Add);
    il.Emit(OpCodes.Ret);
    return ((Func<int, int>)dm.CreateDelegate(typeof(Func<int, int>)))(40);
});
Step("AssemblyBuilder (RefEmit type)", () =>
{
    var ab = AssemblyBuilder.DefineDynamicAssembly(new("Dyn"), AssemblyBuilderAccess.Run);
    var tb = ab.DefineDynamicModule("Dyn").DefineType("T", System.Reflection.TypeAttributes.Public);
    return tb.CreateType().FullName;
});
Step("System.Text.Json", () => JsonSerializer.Serialize(new { a = 1, b = "two", c = new[] { 3.0 } }));
Step("Regex", () => System.Text.RegularExpressions.Regex.IsMatch("ps5-dotnet", "^[a-z0-9-]+$"));
Step("Regex compiled", () => new System.Text.RegularExpressions.Regex("^[a-z]+[0-9]*$", System.Text.RegularExpressions.RegexOptions.Compiled).IsMatch("abc12"));
Step("RequestDelegateFactory string", () => RequestDelegateFactory.Create(() => "hi").RequestDelegate is not null);
Step("RequestDelegateFactory route int", () => RequestDelegateFactory.Create((int n) => n * 2).RequestDelegate is not null);

WebApplication? app = null;
Step("WebApplication build + start", () =>
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args });
    builder.WebHost.UseUrls("http://127.0.0.1:5001");
    builder.Logging.ClearProviders();
    app = builder.Build();
    // Runs before routing: if the request blocks a thread, interrupt it to get a stack trace of the wait.
    app.Use(async (ctx, next) =>
    {
        var thread = Thread.CurrentThread;
        var finished = 0;
        Console.WriteLine($"   middleware sees {ctx.Request.Path} on thread {thread.ManagedThreadId}");
        using var timer = new Timer(_ =>
        {
            if (Volatile.Read(ref finished) == 0)
            {
                Console.WriteLine($"   interrupting thread {thread.ManagedThreadId} (state {thread.ThreadState})");
                thread.Interrupt();
            }
        }, null, 4000, Timeout.Infinite);
        try
        {
            await next(ctx);
        }
        catch (Exception e)
        {
            Console.WriteLine($"   request failed: {e}");
            throw;
        }
        finally
        {
            Volatile.Write(ref finished, 1);
            Console.WriteLine($"   request {ctx.Request.Path} finished with {ctx.Response.StatusCode}");
        }
    });
    app.UseRouting();
    app.MapGet("/", () => "root");
    app.MapGet("/n/{n:int}", (int n) => n + 1);
    app.StartAsync().GetAwaiter().GetResult();
    return "started";
});
using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
Step("GET / (in-process)", () => http.GetStringAsync("http://127.0.0.1:5001/").GetAwaiter().GetResult());
Step("GET /n/41 (in-process)", () => http.GetStringAsync("http://127.0.0.1:5001/n/41").GetAwaiter().GetResult());
Step("stop", () => { app!.StopAsync().GetAwaiter().GetResult(); return "stopped"; });
Console.WriteLine("done");
return 0;
