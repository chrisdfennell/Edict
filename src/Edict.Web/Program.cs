using Edict.GroupPolicy;
using Edict.Web.Components;
using Edict.Web.Security;
using Edict.Web.Services;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using MudBlazor.Services;

var builder = WebApplication.CreateBuilder(args);

ConfigureBindings(builder);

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
    // account Edict runs as. See DECISIONS.md D4.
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

app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();

// Localhost always; an additional hostname only when one is configured
// explicitly. Edict assumes no public exposure.
static void ConfigureBindings(WebApplicationBuilder builder)
{
    var port = builder.Configuration.GetValue("Edict:Port", 5187);
    var hostname = builder.Configuration["Edict:AdditionalHostname"];

    var urls = new List<string> { $"http://localhost:{port}" };

    if (!string.IsNullOrWhiteSpace(hostname))
    {
        urls.Add($"http://{hostname}:{port}");
    }

    builder.WebHost.UseUrls([.. urls]);
}
