# Decisions

Non-obvious choices and why. Newest at the bottom. Anything marked **UNVERIFIED**
is an assumption we have not yet proven against a real domain and must not be
relied on until it is.

---

## D1 — The only write primitive is: emit a backup folder, then `Import-GPO`

Edict never writes into SYSVOL and never touches `gPCMachineExtensionNames` or
`gPCUserExtensionNames` directly.

Every "write" is:

1. `Backup-GPO` the target's current state, commit to the backup repo.
2. Build the desired end state as an in-memory policy model.
3. Emit that model as a GPO backup folder.
4. Render a diff of (2) against (1) and require explicit confirmation.
5. `Import-GPO -BackupId <guid> -Path <path> -TargetName <name> [-CreateIfNeeded]`.
6. Read the result back through the gateway and compare against the intended
   model. A mismatch is a hard failure, not a warning.

**Why:** `Set-GPRegistryValue` only covers Administrative Templates. Security
settings live in `GptTmpl.inf`, Group Policy Preferences are XML under
`Preferences\`, and both require the correct Client Side Extension GUIDs to be
appended to the GPO's AD object. Get those wrong and the policy applies to
nothing, with no error and no event. `Import-GPO` does CSE registration, GPC/GPT
version synchronisation, and migration tables correctly. We are not
reimplementing it.

## D2 — Import replaces; it does not merge. Emitted backups are seeded from the pre-write backup.

Importing a backup into an existing GPO is documented to erase that GPO's
settings and replace them with the backup's contents. So "change one setting in
an existing GPO" is really "reconstruct the GPO's entire contents, change one
thing, emit all of it."

If our emitter only understands `registry.pol` and we import into a GPO that
also carries security settings or preferences, we would **delete them**.

Therefore: the backup folder we emit is seeded by copying the mandatory
pre-write `Backup-GPO` output. We mutate only the files our model actually
understands and pass every other CSE payload through byte-identical. We refuse
to import when the destination carries a CSE we neither understand nor passed
through verbatim.

This makes the mandatory pre-write backup do double duty: restore point and
base layer.

**UNVERIFIED.** The replace-vs-merge behaviour, and whether `Import-GPO` prunes
extension GUIDs for CSEs absent from the backup, are to be confirmed empirically
in a lab GPO during Slice 3 before we depend on either.

## D3 — Import does not carry GPO-object-level state

Links, security filtering, WMI filter assignment and delegation are not part of
the import path. They need separate calls: `New-GPLink` / `Set-GPLink`,
`Set-GPPermission`, and — for WMI filters — a direct write to the `gPCWQLFilter`
attribute, because the GroupPolicy module has no cmdlet that assigns one.

Consequence for Slice 4: what looks like one screen is two write paths with two
different failure modes and two different rollback stories.

## D4 — Identity: the app runs as the admin. No impersonation.

Windows Authentication over Negotiate yields an *impersonation-level* token.
Every operation Edict performs is an outbound hop — LDAP to the DC, SMB to
SYSVOL — and under an impersonation-level token those hop as `ANONYMOUS` and
fail. Shelling out makes it worse: `CreateProcessAsUser` needs a *primary*
token, which a Negotiate token is not.

Rather than configure Kerberos delegation against a domain controller, or hold
the admin's password in process memory, Edict runs **as** the signed-in admin,
bound to localhost. The AD audit log tells the truth because the actor genuinely
is that account.

Negotiate authentication is still required, and the authenticated principal must
equal `WindowsIdentity.GetCurrent()`. Anyone reaching the app over the hostname
binding who is not the account the process runs as is rejected. This keeps the
"Edict acts only as me" invariant enforced rather than assumed.

## D5 — Target framework is `net10.0`

The brief said .NET 8. The dev machine carries only the .NET 10 SDK and has no
ASP.NET Core 8 runtime, so .NET 8 would mean installing an SDK and runtime on
every machine involved for no benefit. Blazor Server, EF Core and MudBlazor are
all fine on 10.

## D6 — The gateway shells out to `powershell.exe`, and it is the only place PowerShell exists

The GroupPolicy module is a Windows PowerShell 5.1 binary module and cannot load
in-process under .NET 10. Of the two options in the brief we chose shelling out
over `Import-Module -UseWindowsPowerShell`, because the latter requires taking a
dependency on `Microsoft.PowerShell.SDK`, deserialises to `PSObject` anyway so
buys no type fidelity, and runs in a child process whose identity is harder to
reason about.

Mechanics: scripts are embedded resources in `Edict.GroupPolicy`, passed via
`-EncodedCommand` (no temp files, and not subject to script execution policy),
with parameters injected as a quoted prelude. Every script returns a single JSON
envelope — `{"ok":true,"data":…}` or `{"ok":false,"error":{"category":…}}` — so
failures arrive as typed exceptions rather than scraped text.

## D7 — PowerShell fetches; C# interprets

Scripts return raw values and do no parsing, formatting or business logic. All
interpretation happens in C# where it can be unit tested without a domain.
`gPLink` strings, for example, are returned verbatim and parsed by
`GpLinkParser`.

## D8 — Links are read from `gPLink` via ADSI, not from `Get-GPOReport`

One `DirectorySearcher` query over the domain naming context (plus one over
`CN=Sites,<config NC>`) returns every scope of management that has a link,
rather than N per-GPO XML reports. It also avoids depending on our recollection
of the `gpreport` XML schema, and yields link order, enabled and enforced flags
plus `gPOptions` (block inheritance) as a side effect.

**UNVERIFIED — link order.** `gPLink` is understood to list links in reverse
precedence order, so the *last* entry is GPMC link order 1 and wins. `GpLinkParser`
implements that. It must be eyeballed against GPMC's displayed link order before
Slice 4, because presenting precedence backwards would actively mislead.

## D9 — Integration test guard: the domain is production

`contoso.com` is both the lab and the production domain, so keying the
guard off a domain name would be theatre. Three layers, all of which must hold:

- `EDICT_INTEGRATION_ENABLE=1` must be set explicitly.
- Every GPO the tests touch must match the reserved `EDICT-TEST-` name prefix,
  asserted in code before any call is made, not merely by convention.
- Tests may not create links. An unlinked GPO applies to nothing regardless of
  how wrong its contents are.

Written before any write code exists.

## D10 — Two repositories, and the backup repo stays local

The source repository is this folder. The *backup* repository is a separate
local folder holding `Backup-GPO` output, committed on every write, and browsed
as a timeline in Slice 6.

It contains real domain policy — security settings, script paths, potentially
credentials in legacy GPP items. It gets no remote by default. Publishing the
source is fine; publishing the backup repo would publish the domain's
configuration.

## D11 — Edict is an interactive application, not a service

A consequence of D4 that is worth stating outright, because it shapes
deployment and is not what people expect from something with a web UI.

Edict runs under the token of the administrator who launched it. It therefore
lives only for the duration of that person's logon session. There is no service
install, no IIS hosting, no container, and no always-on URL.

Deployment is: copy a self-contained build to any domain member machine, sign in
as the administrator whose rights should be used, run the executable, and browse
to localhost. `publish.ps1` produces that build.

The domain controller is explicitly not a target. Any domain member with the
Group Policy management tools works, and a DC should not also be a web host.

Containers are ruled out on both counts: Linux containers cannot run
`powershell.exe` or the GroupPolicy module at all, and a Windows container would
have to act through a gMSA — a service account, which is the thing D4 exists to
avoid.

If Edict ever needs to be always-on and reachable from another machine, that is
not a packaging change. It requires the credential-prompt identity model, and
D4 has to be reopened and rewritten first.
