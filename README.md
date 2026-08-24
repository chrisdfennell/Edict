# Edict

A Group Policy authoring tool for a single domain administrator. Finds settings,
shows what a GPO actually does, and applies repeatable configuration — the parts
of GPMC that are hostile to use.

**Slices 1, 2, 3, 4 and 6.** A read-only GPO inventory, a searchable catalog of
Administrative Template settings, and an editing UI that can create and modify
GPOs — Administrative Templates only.

**Writes are reachable from the UI.** Every one is preceded by an automatic
backup and requires a previewed diff to be confirmed; the result is read back and
compared against what was intended, and a mismatch is a loud failure rather than
a warning. There is no code path that applies a change without first preparing
and showing one.

The write path can only be exercised deliberately, through
`Edict.Web.exe verify`, which acts solely on throwaway `EDICT-TEST-` GPOs that
are never linked to anything. See *Verifying the write path* below.

Every write, whenever the UI does gain one, is preceded by an automatic backup
and requires a previewed diff to be confirmed. There is no method anywhere that
applies a change without first preparing and showing one.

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

Edict installs as a Windows service running under your own administrator account,
reachable over HTTPS from anywhere on the domain.

`publish.ps1` produces **one folder** containing the self-contained executable,
its configuration, and the deploy scripts under `deploy\`. That folder is the unit
you copy to the host.

The build is stamped with the current git commit, and Edict shows it in the title
bar — so you can always tell which build is actually running.

### First install

From this repository, publishing straight to the host:

```powershell
.\publish.ps1 -Destination \\DC01\C$\Edict-Staging
```

Then on the host, in an **elevated** PowerShell:

```powershell
cd C:\Edict-Staging\deploy
.\Install-Edict.ps1 -Hostname ad.contoso.com `
                    -ServiceAccount CONTOSO\gpo-admin -WhatIf
```

`-WhatIf` prints everything it would do and changes nothing. Drop it to run for
real; it prompts once for the account's password, which Windows stores as an LSA
secret. Edict never sees it.

What it does, each step skippable:

1. Copies the build to `C:\Program Files\Edict`.
2. Finds or creates an HTTPS certificate for the hostname, and grants the service
   account read access to its private key.
3. Adds a DNS record, targeting the logon server unless you pass `-DnsServer`.
   Non-fatal — DNS is a convenience, not a prerequisite. `-SkipDns`
4. Registers `HTTP/<hostname>` as an SPN so Kerberos works rather than silently
   falling back to NTLM. Also non-fatal. `-SkipSpn`
5. Opens the firewall on the domain profile only. `-SkipFirewall`
6. Writes `appsettings.Production.json`.
7. Grants "Log on as a service", creates the service, and starts it.

### Updating an existing install

Two commands. From this repository:

```powershell
.\publish.ps1 -Destination \\DC01\C$\Edict-Staging
```

Then on the host, elevated:

```powershell
cd C:\Edict-Staging\deploy
.\Update-Edict.ps1
```

`Update-Edict.ps1` stops the service, replaces the files, starts it again, and
prints the build that is now running. It deliberately does nothing else — no
password prompt, no certificate, no DNS, no SPN, no change to the domain at all.
`appsettings.Production.json` is preserved across the update, since it holds this
machine's endpoints and certificate rather than anything from the build. It
supports `-WhatIf` too.

Use `Install-Edict.ps1` again only when the hostname, account, ports or
certificate need to change.

`Uninstall-Edict.ps1` removes the service, firewall rules and SPN, and optionally
the DNS record and files.

### Notes on copying

`-Destination` accepts any path the publishing machine can write, including a UNC
admin share such as `\\DC01\C$\Edict-Staging`, which needs administrative
rights on the target. It mirrors rather than merges, so a file dropped from a
build does not linger, and it unblocks the copied scripts at the destination —
otherwise they arrive tagged mark-of-the-web and PowerShell's default
`RemoteSigned` policy refuses to run them.

If you copy by some other route, run `Unblock-File <path>\deploy\*.ps1` on the
host first.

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

## Verifying the write path against a real domain

Unit tests prove the write orchestration against a faithful fake domain. They
cannot prove the half that needs a domain: that the PowerShell runs, that
`Backup-GPO` produces a folder we can read, that our emitted folder is one
`Import-GPO` accepts, and that what comes back is what was asked for.

The deployed binary carries a subcommand for that:

```powershell
$env:EDICT_INTEGRATION_ENABLE = '1'
& 'C:\Program Files\Edict\Edict.Web.exe' verify
```

It creates a throwaway GPO, previews a write, applies it, reads it back
independently, edits it, and deletes it — printing PASS or FAIL for each step.

Without the environment variable it refuses and exits 2. Every GPO it creates is
named `EDICT-TEST-...` (asserted in code before each call), is **never linked to
anything**, and is deleted in a `finally`. Nothing it creates applies to any
machine or user at any point. That is the three-layer guard from `DECISIONS.md`
D9, which exists because this domain is both lab and production.

If a check fails it says which, and the pre-write backup path is named so the GPO
can be restored.

## History

Every change Edict makes is committed to a local git repository, and the
**History** page browses it as a timeline: what changed, when, by whom, and a
readable diff — the thing GPMC has never had.

What gets committed is one sorted line per registry value, so `git diff` shows
the change rather than a binary blob:

```
- Software\Policies\Microsoft\Windows NT\DNSClient\EnableMulticast = [Dword] 1
+ Software\Policies\Microsoft\Windows NT\DNSClient\EnableMulticast = [Dword] 0
```

A snapshot is taken from the pre-write backup as well as after the change, so
there is a baseline to diff against even the first time a GPO is touched. Folders
are named by GPO GUID, so renaming a GPO continues its history rather than
starting a new one, and each entry shows the name the GPO had at that moment.

The repository lives at `C:\ProgramData\Edict\history` and **has no remote**. It
holds real domain policy. The restorable backup folders sit alongside it, and
every commit message names the one it came from — the history answers "what
changed", the backup answers "put it back". See `DECISIONS.md` D10 and D24.

Recording never fails a write: a GPO changed correctly but not recorded is a
worse-documented success, not a failure.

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
