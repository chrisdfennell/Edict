# Edict — working brief

The durable version of the brief this project was started from. `DECISIONS.md`
records what has been settled and why; this records the standing constraints and
how to work here.

## What this is

A web app that makes creating and managing Group Policy Objects fast and legible,
replacing the parts of GPMC that are hostile to use: finding a setting, seeing
what a GPO actually does, and applying a repeatable configuration.

Target user is a **single domain admin managing a modest Active Directory
environment**. Not a multi-tenant product. Correctness, auditability, and not
silently corrupting a GPO matter more than features.

## Stack

- .NET 10, Blazor Server (the brief said .NET 8; see `DECISIONS.md` D5)
- Windows Authentication; Edict runs **as** the administrator and never
  impersonates (D4, D12)
- SQLite + EF Core for local state
- MudBlazor for UI
- LibGit2Sharp for the GPO backup repository (not yet wired up)

Deployed to a domain member server with delegated GPO rights — in practice the
domain controller, at the operator's direction (D13). No public exposure.

## Hard constraints

These are where homegrown GPO tools break. Do not relax them without discussion.

**Never hand-edit SYSVOL.** Writing policy files into the GPT and hoping the
client picks them up is the failure mode designed out from the start.

**The write path is: emit a GPO backup folder, then `Import-GPO`.** Import
handles CSE registration, GPC/GPT version synchronisation, and migration tables.
`Set-GPRegistryValue` only covers Administrative Templates; security settings live
in `GptTmpl.inf` and preferences are XML under `Preferences\`, and both need the
right Client Side Extension GUIDs appended to `gPCMachineExtensionNames` and
`gPCUserExtensionNames`. Get those wrong and the policy applies to nothing — no
error, no event. `Import-GPO` does it correctly; we do not reimplement it.

**The GroupPolicy module is Windows PowerShell 5.1 only.** It cannot load
in-process under .NET 10. Edict shells out to `powershell.exe`, and every
PowerShell string lives in `src/Edict.GroupPolicy/PowerShell/Scripts` behind the
single `IGroupPolicyGateway` abstraction. Do not scatter cmdlet invocations
through the app.

**Every write is preceded by an automatic `Backup-GPO`** of the target's current
state, so there is always a restore point and a diff.

**Every write has a preview step.** The operator sees a rendered diff and confirms
before anything touches the domain. No blind apply path, not even for "simple"
changes. `GpoWriteService` enforces this by having no method that prepares and
applies in one call.

## Build order

1. **Read-only inventory** — done. GPO list and detail: name, GUID, times, enabled
   state, links, security filtering, WMI filter.
2. **ADMX catalog** — done. Parse ADMX/ADML from the Central Store, falling back
   to the local store; cache in SQLite with FTS5 search. Search is the single
   biggest quality-of-life win over GPMC: treat it as a feature, not plumbing.
3. **Backup emitter and import** — done, verified end to end against a live domain
   (D23). Administrative Templates only.
4. **Editing UI** — next. Search the catalog, stage settings, preview the diff,
   apply. Create or modify a GPO. Link management, security filtering and WMI
   filter assignment on one screen.
5. **Recipes** — parameterised templates as JSON, versioned in the git repo.
6. **History** — the git-backed backup repo as a browsable timeline, with readable
   diffs rather than raw XML.

## Non-goals

- Multi-forest and cross-domain migration
- GPO modelling and results (RSoP) — GPMC does this fine
- Managing anything outside Group Policy
- Any agent on client machines

## Testing

- Unit tests for the ADMX parser and the `registry.pol` reader/writer, using real
  fixture files.
- `IGroupPolicyGateway` sits behind an interface so it can be faked. **The fake
  must be faithful to observed behaviour** — a fake that is wrong in the same
  direction as an assumption is worse than no fake (this happened; see D22).
- Anything touching a real domain is opt-in and guarded three ways (D9):
  `EDICT_INTEGRATION_ENABLE=1`, an `EDICT-TEST-` name prefix asserted in code, and
  never linking anything. The domain here is **both lab and production**, so a
  domain-name check would be theatre.

## Working style

- **Verify against the real environment, not documentation.** Four assumptions
  taken from docs or memory have been wrong: ADMX root namespaces, the deletion
  marker encoding, the hidden `manifest.xml`, and what `Import-GPO` actually
  copies. Capture the real artefact and read it before writing code against it.
- **Ask before making architectural decisions that were not specified.** Better to
  answer a question than unwind a choice.
- **When something in the Group Policy API behaves unexpectedly, stop and say so**
  rather than working around it. Silent workarounds in this domain produce
  policies that appear to apply and do not.
- Small commits, conventional commit messages.
- **No `Co-Authored-By` trailers and no AI attribution** in commits or PRs.
- Keep `DECISIONS.md` current with anything non-obvious and why.

## Deployment loop

From the repo on the workstation:

```powershell
.\publish.ps1 -Destination \\DC01\C$\Edict-Staging
```

Then on the DC, elevated:

```powershell
cd C:\Edict-Staging\deploy
.\Update-Edict.ps1          # or Install-Edict.ps1 the first time
```

The build is stamped with the git commit and shown in Edict's title bar, so the
running build can always be matched to source. `tools\` ships alongside for the
lab utilities.
