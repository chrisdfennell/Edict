# Edict

A Group Policy authoring tool for a single domain administrator. Finds settings,
shows what a GPO actually does, and applies repeatable configuration — the parts
of GPMC that are hostile to use.

**This build is Slice 1: read-only inventory. There is no write path.**
`IGroupPolicyGateway` exposes no method that changes anything.

## Requirements

- Windows, joined to the domain you want to manage
- .NET 10 SDK
- Group Policy management tools (RSAT). Elevated:

  ```powershell
  Add-WindowsCapability -Online -Name Rsat.GroupPolicy.Management.Tools~~~~0.0.1.0
  ```

  Edict tells you if this is missing rather than failing obscurely.
- Windows PowerShell 5.1, which ships with Windows. The GroupPolicy module is a
  .NET Framework binary module and cannot load in .NET 10, so Edict shells out
  to `powershell.exe`. See `DECISIONS.md` D6.

## Running it

```powershell
dotnet run --project src/Edict.Web
```

Then open <http://localhost:5187>.

### Who Edict acts as

Edict runs **as** the signed-in administrator and never impersonates. Every
LDAP and SYSVOL operation happens under the process's own token, which is what
makes the AD audit log name the right person. See `DECISIONS.md` D4 for why
impersonation was rejected.

Because the process identity *is* the actor, Edict rejects any authenticated
caller who is not the account it runs as. Run it under your own admin account.

### Configuration

`src/Edict.Web/appsettings.json`:

| Key | Meaning |
| --- | --- |
| `Edict:Port` | Listening port. Default 5187. |
| `Edict:AdditionalHostname` | An extra hostname to bind alongside localhost. Empty by default — localhost only. |
| `GroupPolicy:Domain` | Domain to manage. Empty means the machine's own domain. |
| `GroupPolicy:TimeoutSeconds` | How long a single PowerShell call may run. |

There is no HTTPS binding and no public exposure is assumed.

## Deploying it

Edict is launched, not installed. Because it runs as the administrator who
started it (see above), it exists only while that person is signed in — there is
no service, no IIS site, no container, and no always-on URL.

Build a self-contained copy:

```powershell
.\publish.ps1
```

That produces a single executable plus `appsettings.json` and `wwwroot` in
`artifacts/publish`, with no .NET runtime required on the target. Copy that
folder to any domain member machine that has the Group Policy management tools,
sign in as the administrator whose rights Edict should use, run
`Edict.Web.exe`, and browse to <http://localhost:5187>.

**Not the domain controller.** Any domain member works, and a DC should not also
be running a web listener. **Not a container** either: Linux containers cannot
run `powershell.exe` or the GroupPolicy module, and a Windows container would
have to act through a gMSA — a service account, which is exactly what the
identity model exists to avoid.

## What Slice 1 shows

A searchable list of every GPO in the domain — name, GUID, created and modified
times, which halves are enabled, where it is linked, what it applies to, and its
WMI filter — plus a detail view of each.

Two things GPMC does not surface, both of which matter before a write path
exists:

- **Directory/SYSVOL version mismatch.** The two halves of a GPO disagreeing is
  a sign of interrupted replication or an interrupted write.
- **GPOs that apply to nothing.** Either unlinked, or with no principal holding
  Apply.

Problems encountered while reading — a container that could not be searched, an
unparsable `gPLink`, a link pointing at a GPO that no longer exists — are shown
as warnings rather than silently dropped.

## Tests

```powershell
dotnet test
```

Unit tests cover the `gPLink` parser and the inventory mapper against fixture
JSON, with no domain, no RSAT and no PowerShell process required.
`IGroupPolicyGateway` exists so the domain can be faked.

### Integration tests

There are none yet. When they arrive they will be guarded three ways, because
the domain in use here is **both the lab and production** (`DECISIONS.md` D9):

- `EDICT_INTEGRATION_ENABLE=1` must be set explicitly.
- Every GPO touched must match the reserved `EDICT-TEST-` name prefix, asserted
  in code before any call.
- Tests may not create links. An unlinked GPO applies to nothing.

## Layout

| Path | What it is |
| --- | --- |
| `src/Edict.GroupPolicy` | The gateway. The only project that knows PowerShell exists. |
| `src/Edict.GroupPolicy/PowerShell/Scripts` | Every line of PowerShell in the product. |
| `src/Edict.Web` | Blazor Server UI. |
| `tests/Edict.GroupPolicy.Tests` | Parser and mapper tests. |
| `DECISIONS.md` | Why things are the way they are. Read D1–D3 before touching the write path. |

Projects are added as slices need them rather than scaffolded up front.
