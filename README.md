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

Edict runs **as** a named administrator and never impersonates. Every LDAP and
SYSVOL operation happens under that account's own token, which is what makes the
AD audit log name the right person. See `DECISIONS.md` D4 and D12.

Because the process identity *is* the actor, Edict refuses any authenticated
caller who is not the account it runs as, and logs the refusal by name. That is
the entire access control model — there are no roles and no second user.

### Configuration

`appsettings.json` for development, `appsettings.Production.json` for a deployed
install. `Install-Edict.ps1` writes the latter.

| Key | Meaning |
| --- | --- |
| `Kestrel:Endpoints` | Listening addresses and the HTTPS certificate. Standard ASP.NET Core Kestrel configuration. |
| `Edict:HttpsPort` | Enables HTTP-to-HTTPS redirection and names the port to redirect to. Omit for plain HTTP. |
| `GroupPolicy:Domain` | Domain to manage. Empty means the machine's own domain. |
| `GroupPolicy:TimeoutSeconds` | How long a single PowerShell call may run. |

Development defaults to `http://localhost:5187` with no HTTPS.

## Deploying it

Edict installs as a Windows service running under your own administrator
account, reachable over HTTPS from anywhere on the domain.

**Run the installer on the machine that will host Edict.** It installs locally —
local files, local service, local certificate, local firewall rule — so running
it from your workstation installs Edict onto your workstation. Copy the
published build and the `deploy` folder to the host first.

Build, then install:

```powershell
.\publish.ps1

# copy artifacts\publish and deploy\ to the host machine, then there:
cd deploy
.\Install-Edict.ps1 -Hostname ad.contoso.com `
                    -ServiceAccount CONTOSO\gpo-admin -WhatIf
```

`-WhatIf` prints everything the script would do and changes nothing. Drop it to
run for real. The script is idempotent — run it again to upgrade an install.

It prompts once for the account's password, which Windows stores as an LSA
secret. Edict never sees or stores it.

What it does, each step skippable:

1. Copies the published build to `C:\Program Files\Edict`.
2. Finds or creates an HTTPS certificate for the hostname, and grants the
   service account read access to its private key.
3. Adds a DNS record, targeting the logon server unless you pass
   `-DnsServer`. A failure here warns and continues — DNS is a convenience,
   not a prerequisite. `-SkipDns`
4. Registers `HTTP/<hostname>` as an SPN against the account, so Kerberos works
   rather than silently falling back to NTLM. Also non-fatal. `-SkipSpn`
5. Opens the firewall on the domain profile only. `-SkipFirewall`
6. Writes `appsettings.Production.json`.
7. Grants "Log on as a service", creates the service, and starts it.

`Uninstall-Edict.ps1` removes the service, firewall rules and SPN, and optionally
the DNS record and files.

### If the script will not run

```
Install-Edict.ps1 cannot be loaded. The file ... is not digitally signed.
```

That is PowerShell's execution policy, not a problem with the script. Copying
files to a server over the network usually tags them mark-of-the-web, and the
Windows Server default policy of `RemoteSigned` then refuses them.

Diagnose:

```powershell
Get-ExecutionPolicy -List
Get-Item .\*.ps1 -Stream * | Select-Object FileName, Stream
```

- A `Zone.Identifier` stream: `Unblock-File .\*.ps1`
- `AllSigned` against `LocalMachine`: `Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass`
- `AllSigned` against `MachinePolicy` or `UserPolicy`: enforced by Group Policy,
  which outranks both of the above. Sign the scripts with a code-signing
  certificate trusted on that machine. Execution policy governs script files but
  not commands typed into the console, so the signing commands themselves will
  run.

Re-copying a new build re-tags the files, so `Unblock-File` is worth running as a
habit after each copy.

### If you install on a domain controller

User rights on a DC are usually governed by the Default Domain Controllers
Policy. If that GPO defines "Log on as a service", the installer's local grant
is reverted at the next policy refresh and the service stops starting — with no
obvious cause. The installer detects a DC and tells you to check:

```powershell
gpresult /scope computer /v | Select-String "Log on as a service"
```

If it is defined there, add the account to it in that GPO instead.

### DNS: internal, not public

The hostname must resolve to the host's private address on your LAN, and the
record belongs in **Active Directory DNS on a domain controller** — not with a
public DNS provider.

If your AD domain shares its name with a public domain you own, you have
split-brain DNS: machines using the DC for resolution get the AD zone, and the
outside world gets the public zone. The record goes in the AD zone only. A public
record pointing at an RFC1918 address is useless outside the LAN, and Edict is an
administrative tool that should never be resolvable or reachable from the
internet. The firewall rule the installer creates is scoped to the domain profile
for the same reason.

Clients must use the domain controller for DNS. A domain-joined machine pointed
at public DNS cannot resolve internal names, and will also fail secure-channel
checks and DC location — symptoms that look like unrelated problems. Set DHCP to
hand out the DC as the DNS server, and configure forwarders on the DC for
everything else.

### Certificate trust

If the installer created a self-signed certificate, it exports the public half to
`edict-https.cer` in the install folder. Distribute it to Trusted Root
Certification Authorities via Group Policy, or browsers warn on every visit. If
you have AD CS, issue a certificate for the hostname into `LocalMachine\My`
before installing and the script will find and use it.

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

## The settings catalog

Slice 2. Reads Administrative Template definitions from the domain Central Store
at `\\<domain>\SYSVOL\<domain>\Policies\PolicyDefinitions`, falling back to this
machine's local store, and caches them in SQLite. Which store was used is shown
on the page, because the two can disagree and editing against the wrong one is
confusing.

Refresh is explicit — a button, not a background job.

Search covers display names, explain text, category paths and registry keys and
values, ranked so a name match beats a passing mention. Three things it does that
GPMC cannot:

- **Search explain text.** Typing `llmnr` finds the multicast name resolution
  setting even though the acronym appears nowhere in its name.
- **Search by registry value.** Typing `NoDriveTypeAutoRun` finds the AutoPlay
  setting that writes it — useful when working backwards from a value seen on a
  machine.
- **Search by part of an internal name.** `encrypt` finds `NoEncryptOnMove`.

Problems reading the definitions — a malformed file, an unresolvable reference —
are listed on the page rather than silently dropped. Some of them are defects in
Microsoft's own files; see `DECISIONS.md` D16.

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
