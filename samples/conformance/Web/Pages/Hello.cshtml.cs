using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace ConformanceWeb.Web.Pages;

/// <summary>GET renders a greeting; POST (antiforgery-validated by Razor Pages) echoes the bound form field.</summary>
public sealed class HelloModel : PageModel
{
    [BindProperty]
    public string? Name { get; set; }

    public string Message { get; private set; } = "";

    public void OnGet(string? who) => Message = $"hello {who ?? "anonymous"}";

    public void OnPost() => Message = $"posted {Name}";
}
