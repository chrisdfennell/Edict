using Edict.Data;
using Edict.GroupPolicy;
using Edict.Web.Components;
using Edict.Web.Security;
using Edict.Web.Services;
using Edict.Web.Verification;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using MudBlazor.Services;

var builder = WebApplication.CreateBuilder(args);

// `verify` prints a report, so routine informational logging would only interleave
// with it. Warnings and errors still surface, which is what matters when a check
// fails.
var verifying = args.Length > 0 && args[0].Equals("verify", StringComparison.OrdinalIgnoreCase);

if (verifying)
{
    // Set it in configuration rather than via SetMinimumLevel: the logging
    // configuration section is bound at Build() and would otherwise win.
    builder.Configuration["Logging:LogLevel:Default"] = "Warning";
    builder.Configuration["Logging:LogLevel:Microsoft"] = "Warning";
}

// Edict runs as a Windows service under the administrator's own account, so the
// process token is that administrator's and every domain call is genuinely theirs
// (DECISIONS.md D12). UseWindowsService is a no-op when started from a console,
// so development is unaffected.
builder.Host.UseWindowsService(options => options.ServiceName = "Edict");

// Listening endpoints and the HTTPS certificate come from the Kestrel section of
// configuration, not from code. deploy/Install-Edict.ps1 writes the deployed one.
var httpsPort = builder.Configuration.GetValue<int?>("Edict:HttpsPort");

if (httpsPort is not null)
{
    builder.Services.AddHttpsRedirection(options => options.HttpsPort = httpsPort);
}

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddMudServices();
builder.Services.AddCascadingAuthenticationState();

builder.Services.AddGroupPolicyGateway(builder.Configuration);
builder.Services.AddSingleton<GpoInventoryStore>();
builder.Services.AddSingleton<ScopeOfManagementStore>();
builder.Services.AddPolicyCatalog(builder.Configuration);
builder.Services.AddSingleton<PolicyEditSession>();
builder.Services.AddSingleton<GpoSettingsReader>();
builder.Services.AddSingleton<GpoSettingsIndex>();
builder.Services.AddHostedService<CatalogWarmup>();
builder.Services.AddSingleton<WritePathVerifier>();

builder.Services.AddAuthentication(NegotiateDefaults.AuthenticationScheme).AddNegotiate();
builder.Services.AddSingleton<IAuthorizationHandler, ProcessIdentityHandler>();
builder.Services.AddAuthorization(options =>
{
    // Every endpoint, including the Blazor hub, requires the caller to be the
    // account Edict runs as. Now that Edict is reachable across the domain this
    // is the whole access control model, not a belt-and-braces check.
    // See DECISIONS.md D12.
    var policy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .AddRequirements(new ProcessIdentityRequirement())
        .Build();

    options.DefaultPolicy = policy;
    options.FallbackPolicy = policy;
});

var app = builder.Build();

// `Edict.Web.exe verify` exercises the real write path against throwaway GPOs and
// exits, rather than starting the web host. It ships in the same binary so it can
// be run on a domain controller that has no .NET SDK. See WritePathVerifier for
// the guards.
if (verifying)
{
    return await app.Services.GetRequiredService<WritePathVerifier>().RunAsync();
}

// Create the catalogue cache up front. A failure here is logged and the catalogue
// page reports it; it must not stop the read-only GPO inventory from working.
try
{
    await app.Services.GetRequiredService<PolicyCatalogStore>().InitializeAsync();
}
catch (Exception ex)
{
    app.Services.GetRequiredService<ILoggerFactory>()
        .CreateLogger("Edict.Startup")
        .LogError(ex, "Could not open the policy catalogue cache");
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/error", createScopeForErrors: true);
}

if (httpsPort is not null)
{
    app.UseHttpsRedirection();
}

app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();

return 0;
