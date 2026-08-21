using System.Security.Principal;
using Microsoft.AspNetCore.Authorization;

namespace Edict.Web.Security;

/// <summary>
/// Requires that the authenticated caller is the same Windows account Edict is
/// running as.
///
/// Edict does not impersonate (DECISIONS.md D4): every domain operation runs
/// under the process's own token. That makes the process identity the real
/// actor, so allowing anyone else to drive the UI would let them act as this
/// account while the AD audit log named someone else. This requirement keeps
/// "Edict acts only as me" enforced rather than assumed.
/// </summary>
public sealed class ProcessIdentityRequirement : IAuthorizationRequirement;

public sealed class ProcessIdentityHandler : AuthorizationHandler<ProcessIdentityRequirement>
{
    private readonly ILogger<ProcessIdentityHandler> _logger;

    public ProcessIdentityHandler(ILogger<ProcessIdentityHandler> logger)
    {
        _logger = logger;
        ProcessIdentity = WindowsIdentity.GetCurrent().Name;
    }

    /// <summary>The account Edict is running as, and therefore acting as.</summary>
    public string ProcessIdentity { get; }

    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        ProcessIdentityRequirement requirement)
    {
        var caller = context.User.Identity?.Name;

        if (!string.IsNullOrEmpty(caller)
            && string.Equals(caller, ProcessIdentity, StringComparison.OrdinalIgnoreCase))
        {
            context.Succeed(requirement);
            return Task.CompletedTask;
        }

        _logger.LogWarning(
            "Refused a request from '{Caller}'. Edict acts only as '{ProcessIdentity}'.",
            caller ?? "(anonymous)",
            ProcessIdentity);

        return Task.CompletedTask;
    }
}
