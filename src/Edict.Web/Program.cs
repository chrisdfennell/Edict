using Edict.GroupPolicy;
using Edict.Web.Components;
using Edict.Web.Security;
using Edict.Web.Services;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using MudBlazor.Services;

var builder = WebApplication.CreateBuilder(args);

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
