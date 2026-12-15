using Matmon.Host.Services;
using Matmon.Host.Services.Api;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matmon.Host.Pages;

/// <summary>
/// <c>/account/apps/link?code=ABCD-EFGH</c> - where a signed-in user (any role) allows or denies an app's device sign-in
/// (<see cref="AppDeviceSignIns"/>). The app shows the code and opens this page; "Allow" lets the app's next poll fetch a
/// token for this user, "Deny" tells it no. Without a code (or a code that has run out) the page asks for one.
/// </summary>
public class AppLinkModel : PageModel
{
    private readonly AppDeviceSignIns _signIns;

    public AppLinkModel(AppDeviceSignIns signIns) => _signIns = signIns;

    [BindProperty(SupportsGet = true)] public string? Code { get; set; }

    /// <summary>The sign-in the code names, while it waits.</summary>
    public AppSignInRequest? Pending { get; private set; }

    /// <summary>"allowed" / "denied" after the user decided.</summary>
    public string? Outcome { get; private set; }

    public string? DeviceName { get; private set; }

    public string? ErrorMessage { get; private set; }

    public void OnGet()
    {
        if (string.IsNullOrWhiteSpace(Code))
        {
            return;
        }

        Pending = _signIns.Find(Code, DateTimeOffset.UtcNow);
        if (Pending is null)
        {
            ErrorMessage = "This code is not valid or has expired. Start the sign-in in the app again and enter the new code.";
        }
    }

    public IActionResult OnPostAllow() => Decide(allow: true);

    public IActionResult OnPostDeny() => Decide(allow: false);

    private IActionResult Decide(bool allow)
    {
        var now = DateTimeOffset.UtcNow;
        Pending = _signIns.Find(Code, now);
        if (Pending is null || !MatmonSecurity.TryGetCurrentUserId(User, out var userId))
        {
            ErrorMessage = "This code is not valid or has expired. Start the sign-in in the app again and enter the new code.";
            return Page();
        }

        var decided = allow ? _signIns.Approve(Code, userId, now) : _signIns.Deny(Code, now);
        if (!decided)
        {
            ErrorMessage = "This code is not valid or has expired. Start the sign-in in the app again and enter the new code.";
            Pending = null;
            return Page();
        }

        DeviceName = Pending.DeviceName;
        Outcome = allow ? "allowed" : "denied";
        Pending = null;
        return Page();
    }
}
