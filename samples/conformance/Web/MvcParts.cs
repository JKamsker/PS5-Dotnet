using System.ComponentModel.DataAnnotations;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Razor.TagHelpers;
using Microsoft.AspNetCore.SignalR;

namespace ConformanceWeb;

public sealed record ItemDto(int Id, string Name, string Source);
public sealed record FormResult(string Name, int Age, string? FileName, long FileLength);
public sealed record HomeViewModel(string Name, string Runtime, IReadOnlyList<string> Items);

public sealed class CreateItem
{
    [Required, StringLength(20, MinimumLength = 2)]
    public string Name { get; set; } = "";

    [Range(1, 100)]
    public int Quantity { get; set; }
}

public sealed class FormInput
{
    [Required]
    public string Name { get; set; } = "";

    [Range(0, 150)]
    public int Age { get; set; }
}

/// <summary>API controller: route, query, JSON body and form binding; [ApiController] turns invalid models into 400 ProblemDetails.</summary>
[ApiController]
[Route("mvc/api")]
public sealed class ModelBindingController : ControllerBase
{
    [HttpGet("items/{id:int}")]
    public ActionResult<ItemDto> Get(int id, [FromQuery] string? tag) => new ItemDto(id, tag ?? "", "route+query");

    [HttpPost("items")]
    public ActionResult<ItemDto> Create([FromBody] CreateItem item) =>
        CreatedAtAction(nameof(Get), new { id = 42 }, new ItemDto(42, item.Name, $"json x{item.Quantity}"));

    [HttpPost("form")]
    [Consumes("application/x-www-form-urlencoded", "multipart/form-data")]
    public ActionResult<FormResult> Form([FromForm] FormInput input, IFormFile? file) =>
        new FormResult(input.Name, input.Age, file?.FileName, file?.Length ?? -1);
}

/// <summary>Razor view controller: view lookup in Web/Views, layout, tag helpers, partial, view component.</summary>
[Route("mvc")]
public sealed class HomeController : Controller
{
    [HttpGet("view/{name?}")]
    public IActionResult Index(string? name) =>
        View(new HomeViewModel(name ?? "ps5", RuntimeInformation.FrameworkDescription, ["alpha", "beta", "gamma"]));
}

public sealed class GreetingViewComponent : ViewComponent
{
    public IViewComponentResult Invoke(string who) => View("Default", who);
}

/// <summary>&lt;shout text="x"&gt; renders &lt;strong class="shout"&gt;X!&lt;/strong&gt;.</summary>
[HtmlTargetElement("shout")]
public sealed class ShoutTagHelper : TagHelper
{
    public string Text { get; set; } = "";

    public override void Process(TagHelperContext context, TagHelperOutput output)
    {
        output.TagName = "strong";
        output.TagMode = TagMode.StartTagAndEndTag;
        output.Attributes.SetAttribute("class", "shout");
        output.Content.SetContent(Text.ToUpperInvariant() + "!");
    }
}

/// <summary>SignalR hub: invocation, server-to-client and client-to-server streaming, client callbacks.</summary>
public sealed class TestHub : Hub
{
    public string Echo(string text) => text;

    public int Add(int a, int b) => a + b;

    public string Transport() => Context.Features.Get<IHttpTransportFeature>()?.TransportType.ToString() ?? "unknown";

    public async IAsyncEnumerable<int> Counter(int count, int delayMs, [EnumeratorCancellation] CancellationToken ct)
    {
        for (int i = 0; i < count; i++)
        {
            yield return i;
            await Task.Delay(delayMs, ct);
        }
    }

    public async Task<long> Sum(IAsyncEnumerable<int> values)
    {
        long sum = 0;
        await foreach (int v in values)
            sum += v;
        return sum;
    }

    public Task Notify(string text) => Clients.Caller.SendAsync("notify", text.ToUpperInvariant());
}
