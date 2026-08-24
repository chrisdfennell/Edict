# Edict — the screenshot set

Nine captures of the running product, each with the caption it should carry.
Taken against a live Active Directory domain and then redacted: the domain,
account and GPO names are rewritten, everything else is real. No mockups, no
seeded data, no composited screens.

Captured at 1500px wide, 2× device scale. See "How these were taken" at the end.

---

## 1. Home

![Home](screenshots/home.png)

**Three things you came here to do.** Edict opens on the question rather than a
tree: find a setting, inspect a GPO, change something. Each card carries the
live number that matters — how many settings are in the catalog, how many GPOs
exist and how many of them apply to nothing.

Anything worth attention is surfaced underneath — here, three malformed policy
definition files — followed by the most recent changes, so the last thing that
happened to the domain is visible without navigating anywhere.

> Short caption: *Opens on the job, not a tree.*

---

## 2. Every GPO in the domain

![GPO list](screenshots/gpo-list.png)

**The whole estate on one screen.** Name, which halves are enabled, how many
links, what it actually applies to, its WMI filter and when it changed — sortable,
searchable, no clicking through a console tree to find out that a GPO is linked
nowhere.

The **Links** column is the one GPMC makes you hunt for. A GPO reading
`Not linked` applies to nothing at all.

> Short caption: *Name, links, filtering and scope — without opening anything.*

---

## 3. What a GPO is

![GPO detail](screenshots/gpo-detail.png)

**Identity, scope and permissions in one view.** GUID, owner, both version
numbers, where it is linked and with what inheritance, who holds Apply, and the
full permission list underneath — not spread across four tabs.

Computer and user version numbers are shown separately and deliberately: the two
halves of a GPO disagreeing is a sign of interrupted replication or an
interrupted write, and nothing in GPMC puts them side by side.

> Short caption: *Everything about a GPO, on one page.*

---

## 4. What a GPO actually does

![GPO settings](screenshots/gpo-settings.png)

**The part GPMC buries.** Every Administrative Template setting the GPO
configures, resolved through the ADMX catalog into readable names, categories and
states — including the per-setting options, like `TPM 1.2: No`, that the HTML
report renders as a wall of text.

These are read on demand rather than eagerly, because reading them means backing
the GPO up first. Edict says so on the button instead of doing it silently.

> Short caption: *Eight settings, in words, not a registry dump.*

---

## 5. Search that actually finds things

![Catalog search](screenshots/catalog-search.png)

**Type `llmnr`, get the setting.** The policy is called "Turn off multicast name
resolution" — the acronym appears nowhere in its name. Edict searches explain
text as well as titles, so the thing you know it by finds the thing Microsoft
called it.

3,136 settings, indexed with SQLite FTS5 and ranked so a name match beats a
passing mention. This is the single biggest quality-of-life win over GPMC, and it
is treated as a feature rather than plumbing.

> Short caption: *Search the explain text, not just the title.*

---

## 6. Search backwards, from the registry

![Registry search](screenshots/catalog-search-registry.png)

**You saw a value on a machine. Which policy writes it?** Type
`NoDriveTypeAutoRun` and Edict names the AutoPlay setting that produces it.
Working backwards from a registry value seen in the wild is a routine task that
GPMC has no answer for at all.

> Short caption: *From a registry value back to the policy that sets it.*

---

## 7. Exactly what a setting writes

![Setting detail](screenshots/setting-detail.png)

**No guessing what "Enabled" means.** The full explain text, and then the part
that matters: the hive, the key, the value name, and what gets written when the
setting is enabled versus disabled — here, `EnableMulticast = 0` when enabled and
`1` when disabled.

The defining ADMX file and the setting's internal identifier are shown too, so a
setting can be traced back to the file it came from.

> Short caption: *The registry value, before you commit to anything.*

---

## 8. Staging a change

![Stage a setting](screenshots/stage-setting.png)

**The dialog shows the write before you stage it.** Pick Not configured, Enabled
or Disabled, and Edict renders the exact registry values that choice produces —
`Software\Policies\Microsoft\Windows NT\DNSClient\EnableMulticast = 0` — while
the dialog is still open.

"Not configured" is spelled out as *removes this setting's values, leaves the
policy alone*, because that distinction is where hand-rolled GPO tooling usually
goes wrong.

> Short caption: *See the value it writes while you are still deciding.*

---

## 9. Preview, then apply

![Preview diff](screenshots/preview-diff.png)

**The screen the whole tool is built around.** Three numbered steps — which GPO,
which settings, what it will do — ending in a diff with a **Was** and a
**Becomes** column, and the path of the backup taken before anything is written.

The apply button is the only way a change reaches the domain, and it cannot be
reached without this diff on screen first. `GpoWriteService` enforces that by
having no method that prepares and applies in one call. The backup is not
optional and not a checkbox; it has already happened by the time you are looking
at this.

> Short caption: *No change reaches the domain without this screen in front of it.*

---

## Pull quotes

Short lines for a page header, a repo description or a slide.

- Group Policy, with a diff in front of you.
- Every write is previewed. Every write is backed up. Every write is read back.
- Type `llmnr`; get "Turn off multicast name resolution".
- The settings a GPO configures, in words — the part GPMC buries.
- 3,136 settings, searched by name, explain text or registry value.
- Never hand-edits SYSVOL. Emits a backup folder and lets `Import-GPO` do the rest.
- There is no code path that applies a change without showing it to you first.

## The three-line pitch

> GPMC makes three things hard: finding a setting, seeing what a GPO actually
> does, and changing it without holding your breath. Edict does those three
> things. Every write is preceded by an automatic backup, shown as a diff you
> have to confirm, and read back afterwards to prove it took.

## How these were taken

Captured with Playwright driving Chrome against the deployed instance over
Kerberos, at 1500 CSS px wide and `deviceScaleFactor: 2`, cropped to content
height.

Identifying strings — the domain, the account name, GPO names and SIDs — are
rewritten in the DOM before the shutter, not blurred afterwards, so the captures
stay legible and no redaction boxes appear. `CONTOSO.COM` and `avery.dean`
stand in for the real domain and operator, and the GPO names were chosen to sort
in the same order as the originals so the sorted Name column still reads as
sorted.

Everything else on screen is genuine: real ADMX definitions from a real store,
a real GPO's real settings, a real preview diff produced by a real `Backup-GPO`.

**No policy was changed to produce these.** The change set staged for captures 8
and 9 was discarded afterwards and the apply button was never pressed. Two things
did happen on disk, both of them ordinary product behaviour rather than side
effects of the capture:

- Reading a GPO's settings (capture 4) and previewing a change (capture 9) each
  run `Backup-GPO` first, so a few restore-point folders were written under
  `C:\ProgramData\Edict\backups`.
- Previewing also commits the pre-write snapshot to the history repository, which
  is why the home page in capture 1 shows a `Before:` entry under **Recent
  changes**. That is the baseline Edict keeps so the first change to a GPO has
  something to diff against — see `DECISIONS.md` D10 and D24.
