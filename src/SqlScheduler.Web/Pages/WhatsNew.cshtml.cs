using Microsoft.AspNetCore.Mvc.RazorPages;

namespace SqlScheduler.Web.Pages;

/// <summary>Shows the CHANGELOG.md shipped beside the program, as plain text.</summary>
public class WhatsNewModel : PageModel
{
    public string Text { get; private set; } = "";

    public void OnGet()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "CHANGELOG.md");
        Text = System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path) : "The list of changes is not included in this install.";
    }
}
