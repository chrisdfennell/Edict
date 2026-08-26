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

**VERIFIED** by experiment against a live domain (`tools\Test-ImportSemantics.ps1`).
A source GPO containing only `ValueA` was backed up and imported into a target
containing `ValueA` and `ValueB`. Afterwards the target contained `ValueA` alone:

```
Target now contains:
  ValueA = 1
ValueB IS GONE   ->  Import-GPO REPLACES the target's settings.
```

So import replaces, and the seed-and-mutate design is load-bearing rather than
merely tidy. Changing one setting genuinely does require reconstructing the whole
of a GPO's contents.

One consequence is better than expected. Because the seed is a *complete* backup
of the target taken moments earlier, every payload the target had is present in
the folder we import — whatever the CSE. That means the design is correct whether
import replaces per-CSE or wholesale, and we do not have to know which. The
remaining risk is not in the semantics but in the copying: anything we fail to
carry from the seed is destroyed. That is why the hidden files in D21 matter, and
why the copy is validated before an import is attempted.

Still unconfirmed, and to be settled before Edict may write to a GPO that is not
`EDICT-TEST-`: whether importing a backup whose `registry.pol` is the only payload
prunes the extension GUIDs of other CSEs. Setting a security setting needs GPMC
rather than a cmdlet, so this requires a manual step.

## D3 — Import does not carry GPO-object-level state

Links, security filtering, WMI filter assignment and delegation are not part of
the import path. They need separate calls: `New-GPLink` / `Set-GPLink`,
`Set-GPPermission`, and — for WMI filters — a direct write to the `gPCWQLFilter`
attribute, because the GroupPolicy module has no cmdlet that assigns one.

Consequence for Slice 4: what looks like one screen is two write paths with two
different failure modes and two different rollback stories.

## D4 — Identity: the app runs as the admin. No impersonation.

> **Superseded by D12.** The conclusion below — Edict acts as the administrator
> and never impersonates — still holds and is still the core of the design. What
> changed is that Edict is reachable across the domain rather than bound to
> localhost, which changes *how* it comes to hold that token. The analysis of why
> impersonation and delegation were rejected is unchanged and worth reading first.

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

> **Superseded by D12.** Edict is now installed as a Windows service so it can
> be reached from a browser anywhere on the domain. The container reasoning here
> still stands.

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

## D12 — Edict is a Windows service running as the administrator's own account

Supersedes the localhost-only, launch-it-yourself model of D4 and D11. The
requirement changed: Edict has to be reachable from a browser anywhere on the
domain, at a name like `https://ad.contoso.com`.

That reintroduces the double hop D4 solved by being a desktop process. Three
ways out were considered:

1. **Service running as the administrator's own account.** Windows stores the
   password as an LSA secret and hands the process a primary token with network
   credentials. The process genuinely *is* that administrator, permanently.
2. **Credential prompt per session.** A low-privilege service account hosts the
   app; the operator supplies a password; `LogonUser` yields a primary token that
   is used for the session. More code, and a privileged token lives in a shared
   process.
3. **Kerberos delegation (KCD/RBCD).** No stored credentials, but the host gains
   the right to act as users against a domain controller — if it is compromised,
   the domain is. It also fails outright for accounts in Protected Users or
   flagged "sensitive and cannot be delegated", which is exactly how Domain
   Admins should be configured.

**Chosen: option 1.** It is the smallest change, it preserves D4's core property
that the actor is a named human, it introduces no secret handling of our own —
Windows owns the credential — and it avoids granting delegation rights against a
domain controller.

Consequences:

- The authorization model is unchanged and now carries the full weight.
  `ProcessIdentityHandler` requires the authenticated browser caller to be the
  same account the service runs as. Every other caller is refused and logged by
  name. There is no role system and no second user; that is deliberate for a
  single-admin tool.
- Password rotation on that account breaks the service until the credential is
  updated. This is the standing cost of the choice.
- If a second administrator ever needs access, option 1 does not stretch. That is
  option 2, and it is a rewrite of the identity layer rather than a config change.

## D13 — Deployed on the domain controller, at the operator's direction

The brief specified a domain member server, and a web listener on a domain
controller is additional attack surface on the most sensitive machine in the
domain. The concern was raised twice and the operator chose `DC01`, which
is the only always-on server in this environment. Recorded rather than
re-litigated.

One consequence is smaller than it looks: the LSA secret holding the service
account's password adds nothing to the blast radius *on a DC specifically*, since
a domain controller already stores every secret in the domain. Anything able to
read it there already owns everything. The listener itself remains the real cost.

One consequence is larger than it looks: **user rights on a domain controller are
governed by the Default Domain Controllers Policy.** If that GPO defines "Log on
as a service", the local grant made by the installer is reverted at the next
policy refresh and the service silently stops starting. `Install-Edict.ps1`
detects a DC and prints the check rather than working around it.

## D14 — HTTPS, and endpoints configured rather than coded

Once Edict is reachable across the network, Blazor Server ships the entire UI
state over the wire — GPO contents, security filtering, and eventually policy
diffs. Plain HTTP was defensible when the binding was localhost-only. It is not
now.

Listening endpoints and the certificate come from the `Kestrel` section of
configuration rather than from code, which is the framework's own supported
mechanism and keeps deployment shape out of the binary.
`Install-Edict.ps1` writes `appsettings.Production.json` and finds or creates the
certificate.

A self-signed certificate is created when no suitable one exists, and its public
half is exported for distribution to Trusted Root Certification Authorities via
Group Policy — which the tool will eventually be able to do itself.

## D15 — ADMX resolution happens across the whole store, not file by file

Categories and supported-on definitions are routinely referenced across
namespaces: AttachmentManager.admx parents its category onto one declared in
Windows.admx. Nothing can be resolved until every file is loaded, so parsing is
two passes — parse all files raw, then resolve references, display strings and
category paths.

Category path resolution walks parents with a cycle guard. A cycle in the source
data would otherwise hang the refresh rather than fail it.

## D16 — Microsoft's own policy definitions are not uniform, and we accommodate it

Discovered by running the parser against a real store rather than fixtures. Two
findings, both now covered by tests:

**Root namespaces vary.** Policy definitions ship under at least three
arrangements: the documented `schemas.microsoft.com/GroupPolicy/2006/07/...`
namespace, an older `www.microsoft.com/GroupPolicy/...` variant (DmaGuard,
EventLogging, GameDVR, Multitasking), and **no namespace at all** (Camera, LAPS,
DeliveryOptimization, EarlyLaunchAM, nca). Matching a hard-coded namespace
silently drops those files. Both parsers now take the root element's own
namespace as authoritative and check only the element name.

**Some definitions are simply wrong.** `TerminalServer.admx` declares the
`AutoSubscription` policy with `parentCategory ref="AutoSubscription"`, and no
ADMX file anywhere defines that category — so GPMC cannot place it in its tree
either. Such policies are kept, marked uncategorised, and reported as a problem.

The governing rule: one malformed file must never cost the operator the
catalogue. Parse failures and unresolvable references become problems on the
result, surfaced in the UI, rather than exceptions.

## D17 — Search uses SQLite FTS5 with BM25 ranking

The brief calls search the single biggest quality-of-life win over GPMC, so it
is treated as a feature rather than a lookup. `LIKE` over three and a half
thousand settings — each with several paragraphs of explain text — is exactly
the workload it is worst at.

- **FTS5 with the porter tokenizer**, over display name, keywords, explain text,
  category path and registry key/value.
- **BM25 with per-column weights**, so a display-name hit outranks a passing
  mention in explain text. Without weighting, the much longer explain text
  dominates.
- **Operator input is never FTS syntax.** Every term is tokenized to letters and
  digits, quoted, and the last term gets a prefix wildcard for as-you-type
  narrowing. A query containing a quote, an asterisk or the word AND searches for
  those characters instead of erroring.
- **Identifiers are split into words** and indexed separately: `NoEncryptOnMove`
  is one token to the tokenizer, so without this, searching "encrypt" misses it.
- **Element value names are indexed too.** Many settings write nothing under
  their own value name and do all their work through elements — AutoPlay's
  `NoDriveTypeAutoRun` is one. Working backwards from a registry value observed
  on a real machine is a routine task GPMC cannot do at all, and it only works if
  element identifiers are in the index.

Measured at roughly 3.5 ms per query over the full store.

## D18 — The catalog cache is disposable, and refresh is explicit

The SQLite catalogue is a cache of files on disk and never a source of truth. A
schema version mismatch is therefore resolved by deleting and rebuilding rather
than by migrating — there is nothing in it that cannot be regenerated.

Refresh is a button, not a background job. Re-reading several hundred files is
not something to do behind the operator's back, and a catalogue that changed
underneath a staged edit would be worse than a stale one. Refresh replaces the
whole catalogue inside a transaction: a partially refreshed catalogue is worse
than an out-of-date one.

Filtering by Computer or User includes policies declared for both, which is
about a third of the real store. Excluding them would silently hide settings the
operator can legitimately configure on that side.

## D19 — Interactivity is declared globally, not per page

Registering interactive server components and mapping the render mode endpoint is
not enough: in a .NET 8+ Blazor Web App every component renders as **static
server-side HTML** unless a render mode is actually declared on it.

The failure mode is quiet and misleading. Prerendering still runs, so
`OnInitializedAsync` executes and the page fills with real data — it looks
completely working. But nothing is wired up: no button, search box, filter or
sort does anything at all, with no error anywhere. Edict shipped in this state
through two slices before anyone clicked a button.

`@rendermode="InteractiveServer"` is therefore declared once on `<Routes />` and
`<HeadOutlet />` in `App.razor`, covering the whole application, rather than
being repeated per page where a new page could silently be forgotten.

The symptom to remember: a page that displays correct data but ignores every
interaction is not a broken event handler, it is a missing render mode. Confirm
by looking for `<!--Blazor:{"type":"server"` markers in the served HTML — if
there are none, nothing on the page is interactive.

## D20 — We never author Backup.xml or manifest.xml. Microsoft's tooling does.

A GPO backup folder contains several files whose exact shape `Import-GPO`
depends on: `Backup.xml`, `bkupInfo.xml`, `gpreport.xml`, `manifest.xml`, and the
CSE payloads under `DomainSysvol\`. Getting any of them subtly wrong produces an
import that appears to succeed and configures nothing — the failure this project
exists to design out.

So we do not write them. The write path always starts from a backup folder that
`Backup-GPO` produced, and Edict mutates only the payload files whose format it
has actually proven — currently `registry.pol` alone.

- **Modifying an existing GPO:** the mandatory pre-write `Backup-GPO` (D2) is the
  seed. Copy it, replace `registry.pol`, import.
- **Creating a new GPO:** `New-GPO` makes an empty one, `Backup-GPO` produces a
  valid empty backup folder, we add `registry.pol` to it, and import. The new GPO
  exists but is unlinked and empty for the few seconds in between, so it applies
  to nothing even if the import then fails.

This means the only binary or XML format Edict is ever responsible for producing
is one whose reader/writer round-trips a Windows-authored file byte for byte.
Everything else is Microsoft's own output, copied.

The cost is that a write requires a GPO to exist first, so creation is two steps
rather than one. That is a good trade for never hand-authoring a manifest.

## D21 — A GPO backup folder contains hidden files, and the seed copy must carry them

Confirmed by capturing a real `Backup-GPO` output rather than working from
memory. The structure is:

```
<path>\manifest.xml                                        (hidden)
<path>\{backup-id}\Backup.xml
<path>\{backup-id}kupInfo.xml                            (hidden)
<path>\{backup-id}\gpreport.xml
<path>\{backup-id}\DomainSysvol\GPO\GPO.cmt
<path>\{backup-id}\DomainSysvol\GPO\Machine
egistry.pol
```

`manifest.xml` sits at the root of the backup path, not inside the backup folder,
and both it and `bkupInfo.xml` carry the hidden attribute. `Get-ChildItem`
without `-Force` does not list them, which is how a first look at the folder
concluded they did not exist at all.

The consequence for D20's seed-and-mutate approach is direct: the copy that seeds
an emitted backup must include hidden files. A copy driven by an enumeration that
skips them produces a folder missing its manifest — and an import that fails, or
worse, appears to work.

Any code that copies a backup folder therefore copies the directory tree wholesale
rather than enumerating and copying file by file, and a test asserts that
`manifest.xml` survives the round trip.

## D22 — Import-GPO copies only what Backup.xml declares, so adding a file is not enough

Found by running the write path against a live domain. `Import-GPO` reported
success and configured nothing: no error, no event, exactly the silent no-op this
project exists to design out. Edict's read-back caught it.

`Backup.xml` enumerates each Client Side Extension and the files backed up for it.
The marker is the `bkp:Location` attribute, which gives a file's path *inside the
backup folder*. From the failing run, seeded from a newly created empty GPO:

```xml
<GroupPolicyExtension bkp:ID="{35378EAC-683F-11D2-A89A-00C04FBBCFA2}" bkp:DescName="Registry">
  <FSObjectFile bkp:Path="%GPO_FSPATH%\Adm\*.*" bkp:SourceExpandedPath="..."/>
</GroupPolicyExtension>
```

No `bkp:Location` anywhere under Registry, because the source GPO had no
Administrative Template settings. Compare the comment file in the same document,
which does carry one:

```xml
<FSObjectFile bkp:Path="%GPO_FSPATH%\GPO.cmt" ... bkp:Location="DomainSysvol\GPO\GPO.cmt"/>
```

Writing `registry.pol` into the folder therefore achieves nothing on its own.
Import walks the manifest, not the tree.

**Consequence for D20.** Seed-and-swap is correct only when the seed already
declares the file being replaced — that is, when the GPO already has
Administrative Template settings in that hive. Adding them to a hive that had
none silently does nothing.

The remedy is a bounded amendment rather than an abandonment of D20: when Edict
adds a `registry.pol` the seed did not declare, it must also add the single
`FSObjectFile` element that declares it, in a form copied verbatim from a backup
Microsoft produced. We still do not author `Backup.xml`; we insert one element
whose exact shape is taken from real output, and only for the one payload whose
format we have proven.

The alternative — calling `Set-GPRegistryValue` once before backing up, so
Microsoft's own tooling creates the file and the declaration — was rejected: for
an existing GPO that writes to the domain *before* the operator has confirmed the
preview, which D1 forbids.

## D23 — Slice 3 verified end to end against a live domain

`Edict.Web.exe verify` passes all thirteen checks against `contoso.com`,
using a throwaway unlinked GPO. Confirmed working, in one run, through the real
PowerShell and a real domain controller:

- reading the inventory
- creating an unlinked GPO
- taking the mandatory pre-write backup, hidden manifest included
- previewing changes without touching the domain
- emitting a backup folder Import-GPO accepts, and verifying the result by
  reading it back
- a DWORD, a multi-string and a deletion marker surviving the round trip through
  SYSVOL byte-correct
- editing an existing GPO: one value changed, one added, three removed
- recognising a write that changes nothing, and importing nothing
- deleting the throwaway GPO

The registry.pol format, the backup folder structure, the manifest declaration
and the replace-not-merge semantics are all now confirmed against reality rather
than inferred from documentation. Every one of them was wrong on first attempt.

Still outstanding before the write path may touch a GPO that matters:

- Backups are written to disk but not committed to git (D10), so there is no
  browsable history yet.
- Whether importing an Administrative-Templates-only backup prunes other CSEs'
  extension GUIDs is unconfirmed. The seed carries every payload through, so the
  design does not depend on the answer, but it has not been demonstrated.
- Link order (D8) is still unverified.

## D24 — The history repository records a readable rendering, not the raw backups

The brief requires the pre-write backup to be committed to a git repository. What
gets committed is a *readable rendering* of the GPO's Administrative Template
settings — one sorted line per registry value — rather than the backup folder
itself.

`registry.pol` is binary, and the folder enclosing it is named for a fresh backup
GUID on every run, so committing the raw output would produce a repository that
grows steadily and never diffs usefully. The whole point of the history is that
`git diff` shows what changed.

The raw backups stay on disk, timestamped, and every commit message names the one
it came from. So the repository answers "what changed, when, and by whom", and the
backup folder answers "put it back". Slice 6 browses the former.

Details that matter:

- **Folders are named by GPO GUID**, so a rename continues an object's history
  rather than starting a new one under a new name.
- **The author is the process identity**, which is truthful because Edict never
  impersonates (D12).
- **A snapshot identical to the last one records nothing**, or every preview would
  add an empty commit.
- **Recording never fails a write.** A GPO changed correctly but not recorded is a
  worse-documented success; throwing would turn it into a failure after the fact.
  Failures are logged and swallowed.
- **The repository is created with no remote**, and its README says why. It holds
  real domain policy (D10).


## D25 — Link management is a direct write with a confirmation, not a preview

Linking a GPO to a container is the only write in Edict that does not go through
the backup-and-import path, because a link is not part of the GPO. It lives on the
container's `gPLink` attribute, and `New-GPLink` / `Set-GPLink` / `Remove-GPLink`
are the supported way to change it.

That means there is no backup to take and no diff to render, so the preview step
required by the brief has nothing to show. What stands in for it is an explicit
confirmation that names the consequence in the operator's terms — "everything in
`contoso.com/Workstations` will start applying this GPO at its next policy
refresh" — before anything is sent to the domain. The inventory is re-read
afterwards, so what the screen shows is the domain's answer rather than ours.

**Link order is deliberately not exposed.** Whether the first or the last entry in
`gPLink` is link order 1 is still unverified (D8). Reading it wrong only mislabels
a column; *writing* it wrong would silently change which GPO wins a conflict. A
new link is appended and reordering is left to GPMC until D8 is settled.

`New-GPLink` fails rather than creating a second link to the same container, so
the link picker marks containers the GPO is already linked to and refuses to
select them, and it counts a *disabled* link as a link — it occupies the container
just the same.

The container list comes from a dedicated ADSI search rather than from the
inventory, because the inventory only knows containers that already have links.
The one an operator wants is usually the OU with nothing linked to it yet.

## D26 — A script too large for the command line is staged to a file

`Invoke-GpoWrite.ps1` grew past the command line when link operations were added
to it: 27,276 characters once base64-encoded, against a `CreateProcess` limit of
32,767 for the whole command line. The runner's guard caught it and refused,
which is the behaviour that guard was written for — Windows would otherwise have
truncated the script into something that still parses and does something else.

Past the budget, `PowerShellRunner` now writes the prelude and script to a file in
a per-run directory under `%TEMP%\Edict\scripts` and invokes it with `-File`,
deleting the directory afterwards. Below the budget nothing changes.

Two details are load-bearing:

- **The file is written UTF-8 with a byte order mark.** Without one, Windows
  PowerShell 5.1 reads the file as ANSI and silently mangles every non-ASCII
  character in it. Verified both ways by `tools\Test-ScriptStaging.ps1`: with the
  BOM an em-dash arrives as codepoint 8212, without it as 226. This is the third
  time this particular trap has been hit.
- **Each run gets its own randomly named directory.** Edict runs as a domain
  administrator, so a predictable path in a shared temporary directory is
  somewhere another user could pre-plant a link.

The alternative was splitting `Invoke-GpoWrite.ps1` into one script per operation.
That is still worth doing if it keeps growing, but it duplicates the envelope
helpers and module-import prelude across every file, and it would not have helped
the next script that grows past the limit on its own.

## D27 — Security filtering is one primitive, and lowering a permission needs `-Replace`

Who a GPO applies to is a permission on the GPO, not part of its contents, so it
sits outside the backup-and-import path for the same reason a link does (D25):
there is nothing to back up and nothing to diff. The confirmation carries the
weight instead, and the inventory is re-read afterwards.

The gateway exposes a single primitive, `SetGpoPermissionAsync`, because all three
operations an operator wants are the same call at a different level:

| What the operator wants | Level |
|---|---|
| Make the GPO apply to someone | `Apply` (GpoApply — Read and Apply) |
| Stop it applying, but leave them able to read it | `Read` (GpoRead) |
| Remove them from the GPO altogether | `None` |

**`Set-GPPermission` is passed `-Replace` and that is not optional.** Without it
the cmdlet only ever *raises* a trustee's permission level, and silently does
nothing when asked to lower one. The case that matters — taking Apply away from
Authenticated Users — would report success and change nothing. `verify` proves the
lowering works against a real domain on a throwaway, unlinked GPO.

**Removing Authenticated Users offers to keep Read, and defaults to it.** Group
Policy is retrieved in the *computer's* security context, so a GPO scoped to a
user group with Authenticated Users removed outright stops applying to everyone
unless something else grants the computer account Read. That is a silent failure
of exactly the kind this tool exists to prevent, so the dialog names it and
suggests Domain Computers rather than letting the operator find out later.

The picker searches with `anr=`, the same ambiguous name resolution GPMC's object
picker uses, and injects the well-known principals by hand. Authenticated Users is
not a directory object, so no search would ever return it — and it is the single
most common trustee in a GPO's security filtering.

A trustee type has to be told to `Set-GPPermission` and the inventory does not
record one. Removal guesses from the name: trailing `$` means a computer account,
everything else in security filtering is in practice a group. A wrong guess fails
at the cmdlet rather than granting something unintended.

## D28 — WMI filters are assigned, not authored, and there is no cmdlet for it

Edict assigns an existing WMI filter to a GPO and clears one. It does not create,
edit or delete filters. Writing a WQL query that silently matches nothing is its
own class of mistake, GPMC's editor is adequate for the handful of times one gets
written, and assignment is what the build order asked for.

Two things about this are unlike everything else in the gateway.

**Reading the filters needs the directory, not the module.** The GroupPolicy
module can only tell you which filter a GPO already uses; it cannot enumerate
them. They are `msWMI-Som` objects under `CN=SOM,CN=WMIPolicy,CN=System`, so
`Get-WmiFilters.ps1` reads them with ADSI, the way `Get-ScopesOfManagement.ps1`
already does for containers. A domain where no filter was ever created has no
container at all; that is reported as a note, not an error.

**Writing needs the object model, not a cmdlet.** There is no `Set-GPWmiFilter`.
The filter is a settable property on `Microsoft.GroupPolicy.Gpo`, and the only way
to obtain something to put in it is `GPDomain.GetWmiFilter`, which is addressed by
a path string rather than a GUID:

```
MSFT_SomFilter.Domain="contoso.com",ID="{GUID}"
```

**That path spelling is the one thing here taken from documentation rather than
observed**, which is exactly the shape of the four assumptions that have already
been wrong (see the working brief). So the script fails loudly with the attempted
path in the failure detail rather than leaving a GPO quietly unfiltered, and
`verify` assigns and clears a real filter on the throwaway GPO to settle it. A
silently unassigned filter would leave a GPO applying to machines it was meant to
skip — the failure mode this project exists to prevent.

The query lives in `msWMI-Parm2` as a length-prefixed composite:

```
1;3;10;49;WQL;root\CIMv2;SELECT * FROM Win32_OperatingSystem WHERE ...;
```

`WmiFilterMapper` finds the `WQL` markers rather than trusting the counts. With a
single query — nearly every filter in practice — everything after the namespace is
rejoined, so a semicolon inside a string literal survives. With several there is
no way to tell such a semicolon from a separator, so each query is taken as one
field. That is a display concern only: the raw value is kept alongside, the filter
is still assignable, and nothing parsed here is ever written back.

Showing the query beside the filter's name is the point of the screen. GPMC puts
it two clicks away, which is why nobody checks it before assigning.

## D29 — A recipe stages into the change set; it is never a second way to write

A recipe is a parameterised set of Administrative Template settings, one JSON file
per recipe in its own git repository. Applying one does not touch the domain: it
stages settings into the ordinary change set, which is then targeted at a GPO,
previewed and applied exactly like a hand-made change.

That is the whole design constraint. A recipe that could write to the domain
directly would be a second write path, and the brief allows one (D1). Because it
stages, a recipe inherits the automatic backup, the mandatory preview and the
read-back for free, and there is nothing extra to get right.

**Its own repository, not a folder in the history repo.** The history repository's
commits *are* the record of what changed in the domain; a timeline that
interleaved "someone edited a template" with "this GPO changed" would answer
neither question well. Recipes live in `C:\ProgramData\Edict\recipes`, local and
with no remote, for the same reason the history repo has none (D10): a recipe is
domain policy in template form.

**Unlike the history, a failed recipe save is not swallowed.** Recording history
must never fail a change that already happened, so those errors are logged and
ignored (D24). Saving a recipe is the operator's entire intent — losing it quietly
would be worse than an error.

Decisions inside the format:

- **An unresolved placeholder is always a problem, never a value.** Writing the
  literal text `{{LockTimeout}}` into a policy would produce a GPO that looks
  configured and does nothing sensible.
- **A recipe with problems is not returned at all.** Half a recipe applied to a
  GPO is worse than none — the same reason `PolicyEmitResult` refuses a selection
  it cannot express.
- **A referenced policy the catalog no longer holds blocks the whole recipe.**
  Central Stores change. Applying the four settings that still exist and saying
  nothing about the fifth is exactly this project's failure mode.
- **An unknown `schemaVersion` is refused, not guessed at.** A later build may mean
  something different by the same fields.
- **The id must be safe as a file name**, because it is one, and a file name that
  can climb out of the recipe folder is a hole.
- **Values are captured literally.** "Save as a recipe" records what was staged;
  turning a value into a parameter is a deliberate edit afterwards, because only
  the operator knows which values are the variable ones.

Recipes describe Administrative Templates only, so the brief's "map department
drives" example is still out of reach — that needs Group Policy Preferences.

## D30 — Six recipes ship with Edict, seeded once, and an enum value is an index

Edict ships six recipes as embedded resources, written into the recipe repository
the first time it is created: turn off LLMNR, RDP hardening, screen lock, turn off
AutoPlay and AutoRun, PowerShell script block logging, and limit diagnostic data.

**Seeded only at creation, never again.** Re-seeding on start would resurrect a
recipe the operator had deliberately deleted and overwrite one they had edited. A
template quietly reverting is exactly the kind of surprise this project exists to
avoid. `Recipes:SeedShippedRecipes` turns it off entirely for a machine that wants
only its own.

**Every id, element and value came from a real ADMX store, not from memory.** They
were found by loading `C:\Windows\PolicyDefinitions` with Edict's own parser, and
then each recipe was bound with its declared defaults and emitted, so the actual
registry values could be read back and checked:

| Recipe | Emits |
|---|---|
| Turn off LLMNR | `EnableMulticast = 0` |
| RDP hardening | `UserAuthentication = 1`, `MinEncryptionLevel = 3`, `fPromptForPassword = 1`, `DisablePasswordSaving = 1` |
| Screen lock | `ScreenSaveActive = "1"`, `ScreenSaverIsSecure = "1"`, `ScreenSaveTimeOut = "900"` |
| AutoPlay off | `NoDriveTypeAutoRun = 255`, `NoAutorun = 1`, `NoAutoplayfornonVolume = 1` |
| Script block logging | `EnableScriptBlockLogging = 1`, `EnableScriptBlockInvocationLogging = 0` |
| Diagnostic data | `AllowTelemetry = 1` |

Unit tests keep a broken one from shipping — each must parse with no problems and
no warnings, be named for its id, carry a description and help text for every
parameter, and have a default that is legal. What they cannot check is that a
policy id still exists, because that needs a real catalog; the recipe screen
reports a missing policy and refuses to stage the recipe (D29).

**An enum element's value is the option's index, not its registry value.** That is
what `PolicyValueEmitter` expects, because ADML display names are localized and
the underlying values are not unique. It makes a recipe referring to an enum
fragile in one specific way: if Microsoft ever reorders the options in an ADMX
file, the recipe silently means something else. Three of the six are affected —
RDP's encryption level, AutoPlay's drive scope, and the diagnostic data level.
Their help text spells out what each index means so a wrong one is at least
visible, but this is a real weakness and worth revisiting if recipes get much use.
Referring to options by their underlying value would need the emitter to change.

## D31 — Writing real recipes found two bugs in the write path

Five more recipes were added (Windows Update on a schedule, Windows Firewall on
everywhere, Defender real-time and PUA protection, never install MSI packages
elevated, block insecure guest logons), bringing the shipped set to eleven. Each
was bound against a real ADMX catalog and *planned* through `PolicyChangeSet`, not
merely emitted — and doing that surfaced two defects that had nothing to do with
recipes. Both would have hit an operator staging the same settings by hand.

**A policy that writes its own value name twice looked like a conflict.** Some
policies declare a `valueName` and an element that writes to the same name —
"Join Microsoft MAPS" and "Configure detection for potentially unwanted
applications" are both like this. Enabling one emitted the policy's enabled value
*and* the element's chosen value, so the change set reported "two settings
disagree" and refused to plan. Only the option whose value happened to equal the
policy's enabled value worked; MAPS was usable at Basic and nowhere else.

`PolicyValueEmitter` now collapses values a single policy writes more than once,
keeping the last — the element's, which is what the client ends up with after both
writes land. This is confined to one policy's own output: two *different* policies
writing the same value is still reported as a conflict for the operator to resolve.

*Not yet confirmed against GPMC.* The reasoning is strong — any other reading makes
those policies unusable at most of their settings — but no captured backup covers
this shape. `tools\Capture-BackupFixture.ps1` against a GPO with "Join Microsoft
MAPS" set to Advanced would settle it and give the comparison tests a fixture.

**A policy staged for both hives silently lost one.** `PolicyChangeSet` keyed by
policy id alone, so staging a policy of class Both for the machine half and then
the user half replaced the first with the second. It is now keyed by policy *and*
hive.

This one matters beyond tidiness: "Always install with elevated privileges" is a
privilege escalation only when both halves are set, so the recipe that turns it off
has to write both. Under the old key it wrote one, reported success, and left the
hole open — a GPO that looks configured and is not.

`Unstage`, `Contains` and `Get` keep their single-argument forms, meaning "any
hive", and gained hive-aware overloads.

## D32 — Restore is an ordinary write with the old backup as the desired state

Every write already took a backup and D24 said the backup folder answers "put it
back". Nothing acted on that: `Restore-GPO` appeared nowhere in the code, and the
only mention of restoring was a sentence in an error message. Recovering meant
finding a GUID-named folder on the domain controller and running `Import-GPO` by
hand, at the moment least suited to it.

**Restoring is not a second write path.** The contents of the chosen backup become
the desired state and the rest is the ordinary sequence: a fresh backup of what is
there now, a diff to preview, then the same import (D1, D2). Three consequences
fall out for free rather than being designed:

- a restore is previewed like anything else, so nobody restores blind;
- a restore takes its own backup first, so a restore chosen by mistake is not a
  dead end;
- a restore is verified by read-back afterwards, like every other write.

`Restore-GPO` was deliberately not used. It restores a GPO's whole state including
its ACL, which is more than Edict understands, and it would be a write primitive
outside D1. Importing puts back only Administrative Templates — the import declares
only `registry.pol` (D22), so security settings and preferences in the same GPO are
left alone. That is a smaller promise than GPMC makes and the honest one.

**Restore points are found from metadata Edict writes, not from Microsoft's
`Backup.xml`.** No real `Backup.xml` has ever been captured and read here — the
fixtures cover `registry.pol` only — so parsing it for the GPO's identity would be
guessing at a format, which is exactly how the four wrong assumptions happened.
`edict-backup.json` is written into each working folder instead, recording the GPO,
the backup id, the time and who took it. Backups from before this existed are not
listed; they are still on disk and still importable by hand.

Two things the tests caught that reasoning had not:

- **Applying a write copies the whole working folder**, sidecar included, so the
  same metadata appeared in folders that were not restore points. The metadata now
  records the folder it belongs to and a copy is ignored.
- **A backup's reported timestamp cannot be relied on to order restore points** —
  the fake domain reports the Unix epoch for all of them. The folder name is
  timestamp-prefixed, so it breaks ties and keeps the order stable.

## D33 — Which GPO sets this, and what two GPOs disagree about

The question GPMC cannot answer. Edict already reads a GPO's settings and resolves
them back to named policies, so answering it across the whole domain needed only
somewhere to hold the answers.

**Reading every GPO is explicit and never automatic.** There is no cmdlet that
enumerates a GPO's registry values, so reading one means backing it up — an index
of the domain is one `Backup-GPO` per GPO. It runs when the operator asks, shows
progress, and records when it was built, because a stale answer read as a current
one is worse than no answer. A GPO that cannot be read is listed as a failure and
the index says it is incomplete rather than looking whole.

**Disagreements are found at the registry value, not the policy.** Two different
policies can write the same value — that is the case worth catching and the one
comparing policies by name would miss entirely. Values no definition claims are
included too: they take effect whether or not Edict can name them.

Deliberately excluded, because they would be noise or guesses:

- **Two GPOs setting the same value the same way** is redundant, not dangerous.
- **One GPO writing a value twice** cannot disagree with itself.
- **The same value name in different hives** is two different files applied to two
  different things.

**Nothing says which GPO wins.** That depends on link order (still unverified,
D8) and on where each GPO is linked. A precedence claim that might be backwards
would be worse than none, so the screen lists what disagrees and stops there.

The analysis itself lives in `Edict.Policy` as pure computation over snapshots, so
it is tested without a domain; the web layer only gathers and caches. That split
is why the awkward cases above have tests at all — there is no test project for
the web layer.

## D34 — Security settings are read, not written, and the format came from a real file

`GptTmpl.inf` can now be read and written by `SecurityTemplateFile`, and a GPO's
security settings are shown on its page. **Edict still does not change them.**

The format was taken from a real domain-authored file — the Default Domain Policy
as cached under `%SystemRoot%\System32\GroupPolicy\DataStore` on a domain member —
and the reader round-trips it byte for byte. Three details would have been guessed
wrong:

- it is **UTF-16 little-endian with a byte order mark**, which is what
  `[Unicode] Unicode=yes` at the top is declaring;
- lines end **CRLF**, and the file ends with one;
- **spacing is not uniform**: `Name = Value` in most sections, `Path=4,1` under
  `[Registry Values]`.

Because of the last one, every line is kept exactly as read and an unmodified
template is written back unchanged. Canonicalising the spacing would rewrite lines
Edict was never asked to touch — the same discipline as `RegistryPolFile`.

**Why reading first, and why writing is not done yet.** An import copies only what
`Backup.xml` declares (D22), so writing security settings means adding a
`GroupPolicyExtension` block for the Security CSE
(`{827D319E-6EAC-11D2-A4EA-00C04F79F83A}`) to the manifest. D20 says never author
`Backup.xml` — seed it from a real backup. Edict's seed is a backup of the *target*
GPO, so a target with no security settings has no such block, and adding one means
authoring a structure that has never been captured and read here. That is exactly
how the earlier wrong assumptions happened.

**What is needed to go further:** a captured backup of a GPO that has security
settings, so the real Security extension block in its `Backup.xml` can be read.
`tools\Capture-BackupFixture.ps1` against a throwaway GPO with, say, a minimum
password length set would provide it.

Until then the honest position is the one now implemented: show what is there, say
plainly that Edict does not manage it, and leave it untouched — which an
Administrative-Templates-only import already does.
