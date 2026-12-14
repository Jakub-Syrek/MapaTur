# Pre-commit verification pipeline (MapaTur pilot)

Status: pilot in MapaTur (2026-10-07), template for B35, FactCheckOverlay and QuickAnswer afterwards.
Decisions by the user (2026-10-07): git hook + Claude guard; automatic fix loop with a hard limit of 2 review
iterations; five protected areas (verify-gate = the pipeline's own code and CI/analyzer config, plus the four MapaTur
areas: renderer/light/shadows/shaders, streaming/LOD/cache, terrain pipeline and bake, shared AppData formats); MapaTur
first. SOLID gate (architecture tests, metric ratchet, design lens) added 2026-10-08, see "SOLID gate" below.

The idea in one sentence: **no commit without a verdict bound to the exact bytes being committed**, where the verdict
is produced by a deterministic gate plus an adversarial, blind, multi-lens LLM review whose findings must survive a
refutation pass, and where the human spot-checks a short report card instead of reading every line.

## Flow

![Verify pipeline flow](VERIFY-PIPELINE-flow.svg)

One-screen version: `docs/VERIFY-PIPELINE.html` (same SVG). The Mermaid source below is the editable form.

```mermaid
%%{init: {"flowchart": {"nodeSpacing": 16, "rankSpacing": 34, "curve": "basis", "padding": 8}, "themeVariables": {"fontSize": "13px"}}}%%
flowchart LR
    subgraph S0["Stage"]
        A["git add"] --> B["tree =<br/>git write-tree"] --> C{"tier?"}
    end
    subgraph L0["Layer 0 · deterministic gate"]
        G["build core libs<br/>dotnet format<br/>mapped tests<br/>secret scan"]
    end
    subgraph L1["Layer 1 · blind adversarial review"]
        R["reviewers, diff + intent only<br/>correctness · intent · tests · rules · design"] --> V["one refuter per finding<br/>main model, default = refuted"]
    end
    subgraph L2["Layer 2 · hard gates"]
        TOK["PASS token<br/>verify/tree.json"] --> PC{"pre-commit hook<br/>token for THIS tree?"} -->|yes| CM{"commit-msg hook<br/>AI trailer?"}
    end
    C -->|"T0: docs only"| TOK
    C -->|"T1 / T2: code"| G
    G -->|ok| R
    G -->|fail| FIX
    V -->|"confirmed, severity ≥ medium"| FIX["fix, git add<br/>max 2 review iterations<br/>then STOP and report"]
    V -->|"nothing confirmed"| TOK
    FIX -.->|"new tree"| B
    PC -->|no| REJ["rejected"]
    CM -->|yes| REJ
    CM -->|no| H["commit<br/>human spot check<br/>of the report card"]
    GUARD["Claude guard<br/>PreToolUse hook"] -.->|"blocks bypasses<br/>before git runs"| PC

    classDef machine fill:#dedbd1,stroke:#8d8a80,color:#1f2420
    classDef llm fill:#cfc6ea,stroke:#7f77dd,color:#26215c
    classDef gate fill:#f3d9b1,stroke:#ba7517,color:#412402
    classDef human fill:#bfe3d4,stroke:#1d9e75,color:#04342c
    classDef stop fill:#f7c1c1,stroke:#a32d2d,color:#501313
    class A,B,C,G,TOK machine
    class R,V,FIX llm
    class PC,CM,GUARD gate
    class H human
    class REJ stop
```

Why the tree hash is the backbone: `git write-tree` returns the id of the tree git would commit right now. It depends
only on content, not on time, author or agent, so a verdict stored under that id is automatically void the moment any
byte changes. The same mechanism therefore gates Claude, Codex and a human identically, and it works in every worktree
of the repository because the token directory lives next to the shared `.git`.

## Stages and their logic

| # | Stage | Input | Logic | Output / exit |
|---|---|---|---|---|
| 0 | Stage the change | working tree | `git add` exactly the intended files; nothing is edited until the verdict | index |
| 1 | Tree id | index | `git write-tree` | `tree` (40 hex) |
| 2 | Classify tier | staged file list, `.verify.json` | all files match `docsOnly` -> **T0**, except that `neverDocsOnly` wins: anything under `src/`, `tests/`, `tools/`, `scripts/`, `.github/`, `.githooks/`, `.claude/workflows/` and the gate's own files (`verify.ps1`, `.verify.json`, `.editorconfig`, `Directory.Build.props`, `Directory.Packages.props`, `CodeMetricsConfig.txt`, `global.json`) is never docs-only, so an `.svg` under `src/` or a workflow under `.github/` is code; `dev/` and `testdata/` scripts are code (**T1**), their notes stay T0. Any code file under a `protected` prefix, or changed code lines > `t1MaxChangedLines` -> **T2**; otherwise **T1**. Also computes `addsTypes` (an added line declaring a class/interface/record/struct/enum under `src/`), maps changed paths to test projects (`testMap`), full suite when >= 3 src projects are touched | tier, reason, `addsTypes`, test list |
| 3 | Layer 0 - deterministic gate (`verify.ps1 -Action check`) | staged diff | secret scan on added lines (`secretPatterns`, masked in output); for T1/T2: `dotnet build` of the four core libraries, `dotnet format --verify-no-changes` on the same four (as CI), `dotnet test` of the mapped projects. Never builds or runs `MapaTur.App`, so no APP-LOCK is needed | token `verify/<tree>.json`: `PASS` (T0), `DETERMINISTIC_OK` or `FAIL` (with per-step tails); `verify/<tree>.diff` for the reviewers |
| 3a | `signature-params` (T1/T2, part of layer 0) | added lines of staged `.cs` files under `src/` | every single-line method or constructor declaration (must start with an access modifier, so calls, attributes and lambdas are ignored; commas inside `<>` and `()` do not count) with more than `maxParameters` (default 6) top-level parameters is a failure. `verify.ps1 -Action selftest` feeds the sample declarations and the classification cases through the same code | step `signature-params` in the token: ok or FAIL with file + snippet |
| 3b | `analyzer-ratchet` (T1/T2, only when `.verify.json` has `analyzerBaseline`) | output of the `--no-incremental` build of the four core libraries | collects unique `(file, line, rule)` for each `warning CAxxxx` line, counts per rule and compares with the baseline: count > baseline -> FAIL (fix the new violation; never raise the baseline); count < baseline -> prints "baseline can be lowered to N" (lower it in the same change). Rules with zero pre-existing violations are not in the baseline at all: for them `TreatWarningsAsErrors` already turns the warning into a build error | per-rule counts in the token; ok or FAIL |
| 4 | Layer 1 - blind review (workflow `verify`, phase Review) | `<tree>.diff`, intent, tier | reviewers run in parallel, one lens each, and see only diff + intent, never the author's reasoning. T1: `correctness`. T2: `correctness`, `intent` (gaps and scope creep), `tests` (behaviours without a pinning test, with an xunit sketch), `rules` (standing rules 5/6/11/12/13, AppData-format announcements), `design` (SOLID rubric, see 4a). T1 adds `design` when `addsTypes` is true. Reviewers may read the repo and run read-only commands; they never edit, build or run the app | findings: file, line, severity, kind, claim, evidence, repro |
| 4a | `design` lens (T2 always; T1 when `addsTypes`) | diff + intent | judges ONLY what the diff introduces or changes, pre-existing debt is out of scope; one finding per principle symptom: S (a changed/new type gained a second reason to change; complexity/parameter count visibly past 20 / 6), O (behaviour extended by editing a switch/if-chain on an enum or type where a port with implementations already exists), L (override that throws NotSupported/NotImplemented, narrows preconditions or ignores part of the contract), I (member added to a port that only one implementation needs), D (Application/Domain code newing up or referencing Infrastructure/App/System.IO/HttpClient/SQLite where a port exists or is the obvious seam). `kind = design-violation`; severity high = breaks dependency direction or adds switch-on-type dispatch where a port exists, medium = two responsibilities, widened port, LSP break, low = nits (non-blocking). Every finding carries the cheaper fix and never proposes an abstraction with one implementation | findings of kind `design-violation` |
| 5 | Dedupe | all findings | key = file + 5-line bucket + kind + normalised title; same-key findings merged, lenses deduped, highest severity kept | unique findings |
| 6 | Layer 1 - refutation (phase Verify) | each unique finding | one refuter per finding on the main model, effort high, instructed to **refute**: trace the code, check callers and tests, run a throwaway check if it settles it; `isReal` only with concrete evidence that the defect is real and reachable from this diff; default refuted. Two extra rejection rules for `design-violation`: (1) a violation that pre-dates the diff is rejected, proven by reading the base version with `git show HEAD:<path>`; (2) an "introduce an abstraction/interface" finding is rejected unless the repo has a second implementation or a concrete test seam for it today | verdict: isReal, confidence, evidence, suggestedFix |
| 7 | Bucket | verdicts | **confirmed** (blocking) = isReal and confidence != low and kind != test-gap and severity != low; **plausible** = isReal but low confidence or low severity; **testGaps** = isReal test-gap (never blocking, always reported); **unverified** = refuter skipped or errored (reported, never silently dropped); **rejected** = refuted | findings JSON |
| 8 | Finalize (`verify.ps1 -Action finalize`) | findings JSON, token | recomputes `write-tree`; refuses a findings file whose tree differs from the current write-tree or whose tier differs from the token, refuses if layer 0 is not green; T2 needs 4 lenses (plus `design`); `confirmed` > 0 -> `FAIL`, else `PASS`; writes the report card | token status, `verify/<tree>.md` |
| 9 | Fix loop | FAIL | fix only confirmed findings, `git add` (new tree), back to stage 1. Hard limit: 2 review iterations, then stop and report to the user (standing rule 18: no "the next fix will solve it") | new tree or STOP |
| 10 | Layer 2 - git hooks | commit attempt | `pre-commit`: `write-tree` must have a `PASS` token (T0 self-issues via `auto-t0` after a clean secret scan); `commit-msg`: rejects `Co-Authored-By: Claude/Codex`, `Generated with Claude` and similar | commit or rejection |
| 11 | Claude guard (global `PreToolUse` hook) | every Bash/PowerShell call | if the command is a `git commit`: blocks AI trailers, `--no-verify`/`-n`, `-a`/`--all` (stages at commit time, so the tree would differ), `core.hooksPath` overrides, `-Reviewer human|codex`; in enrolled repos (those with `.verify.json`) also requires the PASS token before git runs | allow or block with a message to the model |
| 12 | Layer 3 - human spot check | report card | the user reads: change summary, gate results with numbers, confirmed findings and fixes, plausible and test-gap items, and the explicit **NOT verified** list. For MapaTur that list always contains visual quality and frame pacing in the compiled app (ZASADY 1-3): the pipeline never claims them | acceptance or rejection by the user |

## SOLID gate

Added 2026-10-08. Flow diagram: `docs/SOLID-GATE-flow.svg` (each principle mapped to the check that can fail the build or
block the commit, and the path of a change from design note to commit). The project conventions it enforces are written
in Polish, with real examples from this repo, in `CLAUDE.md` § "KONWENCJE PROJEKTOWE (SOLID w praktyce)"; `AGENTS.md`
carries a one-paragraph pointer for Codex. Three mechanisms, three places:

| Mechanism | Where it runs | What it pins |
|---|---|---|
| Architecture tests (`tests/MapaTur.Architecture.Tests`, NetArchTest.Rules + xunit + FluentAssertions) | `dotnet test` in layer 0 (every `testMap` entry and `allTests` include the project) and in CI | dependency direction and the port/adapter convention: Domain depends on no other MapaTur assembly and never touches `System.IO`, `System.Net` or `Microsoft.Data`; Routing depends only on Domain; Climbing on no MapaTur assembly; Application never references Infrastructure or App; Infrastructure never references App, declares no public interfaces (ports live in Application) and its adapters (classes implementing an Application interface) are sealed; Application types that use `System.IO`/`System.Net.Http` must be a subset of an explicit allowlist |
| Metric analyzers (`CodeMetricsConfig.txt` + root `.editorconfig`, rules CA1501/CA1502/CA1505/CA1506) and `signature-params` | the layer 0 build of the four core libraries (`--no-incremental`, so warnings are re-emitted) and the diff scan in `verify.ps1` | per-method cyclomatic complexity <= 20 (CA1502), class coupling <= 60 per type / 30 per method (CA1506), maintainability index >= 15 (CA1505), inheritance depth <= 5 (CA1501), <= 6 parameters per declaration |
| `design` review lens + refuter rules (`.claude/workflows/verify.js`) | layer 1, every T2 change and every T1 change that adds a type (`addsTypes` in the token) | SOLID symptoms introduced by this diff only (rubric in stage 4a), with two extra rejection rules in the refuter (stage 6) |

**Why MapaTur.App is excluded from metric errors (D1).** The gate compiles only Domain, Application, Infrastructure and
Routing: `MapaTur.App` is MAUI and is not buildable in the gate, and its view-models hold the 600-line methods that would
turn every analyzer into noise. The analyzer severities are therefore scoped in `.editorconfig` to
`src/MapaTur.{Domain,Application,Infrastructure,Routing}/**.cs`; App, Climbing, OrthoBake, `tools/` and `dev/` keep their
previous behaviour, and the `design` lens is the only SOLID control for App code.

**Ratchet rule (D2).** A metric rule that the core code already satisfies at the chosen threshold stays a plain warning,
which `TreatWarningsAsErrors` in `Directory.Build.props` turns into a build error: a new violation fails the build. A rule
with pre-existing violations is listed in `<WarningsNotAsErrors>` and ratcheted instead: `.verify.json` `analyzerBaseline`
stores the count per rule (for example `{"CA1502": 7, "CA1506": 2}`), the `analyzer-ratchet` step counts the unique
`(file, line, rule)` warnings of the current build and fails when a count exceeds its baseline. The baseline can only go
down: when the step prints "baseline can be lowered to N", lower it in the same change; never raise it to make a red
gate green. Fix the new violation instead (split the method, inject the dependency, move the IO behind a port).

**Allowlist rule (D3).** Architecture rules that fail today are written as an explicit allowlist of the current offenders
("legacy; do not add") so only NEW offenders fail: today the `System.IO` allowlist for Application contains at least
`PackageInstaller` (`src/MapaTur.Application/Packaging/PackageInstaller.cs`), `BakedTileAvailabilityIndex`
(`src/MapaTur.Application/Terrain/BakedTileAvailabilityIndex.cs`) and `ImportTrackFileUseCase`
(`src/MapaTur.Application/Tracks/ImportTrackFileUseCase.cs`); the exact set is the constant in the test. The same
pattern applies to any Infrastructure adapter that is not sealed. Adding a name to an allowlist is a deliberate user
decision recorded in the diff, not a way to turn a red test green; new IO in Application goes behind a port.

**Design lens rubric (D4).** The `design` reviewer sees diff + intent only and judges only what the diff introduces or
changes. For each finding it names the principle and the concrete symptom (S/O/L/I/D as in stage 4a), sets
`kind = design-violation`, grades severity (high: breaks dependency direction or adds switch-on-type dispatch where a
port exists; medium: new type with two responsibilities, widened port, LSP break; low: nits, non-blocking) and must
include the cheaper fix; it never proposes an abstraction that would have one implementation. The refuter applies two
additional rejection rules on top of the default "refute unless proven": (1) a violation that pre-dates the diff is
rejected, proven by reading the base version with `git show HEAD:<path>`; (2) an "introduce an abstraction/interface"
finding is rejected unless a second implementation or a concrete test seam exists in the repo today. The blocking
policy is unchanged: confirmed, confidence != low, severity != low.

**What stays with the user.** None of this runs `MapaTur.App`, OrthoBake or RockBake, so the SOLID gate needs no
APP-LOCK (D6). It also does not judge whether a given port is the right port: it only pins direction, size and the
"no new case in an existing switch when a port exists" rule.

## Token lifecycle

```mermaid
sequenceDiagram
    participant Au as Author (Claude / Codex / human)
    participant V as verify.ps1
    participant W as workflow verify
    participant G as .git/verify/
    participant H as pre-commit hook

    Au->>V: -Action check
    V->>V: tree = git write-tree, classify tier
    V->>V: secret scan (+ build, format, tests for T1/T2)
    V->>G: write tree.json (PASS | DETERMINISTIC_OK | FAIL), tree.diff
    Au->>W: args {repo, tree, diffPath, intent, tier, ...}
    W->>W: blind reviewers -> dedupe -> refuters -> buckets
    W-->>Au: findings JSON
    Au->>G: write tree.findings.json
    Au->>V: -Action finalize -Findings ... -Reviewer claude
    V->>V: tree unchanged? layer 0 green? confirmed == 0?
    V->>G: tree.json = PASS | FAIL, tree.md (report card)
    Au->>H: git commit -m "..."
    H->>G: read <write-tree>.json
    H-->>Au: commit (PASS) or rejection (anything else)
```

## Files

| Path | Role |
|---|---|
| `.verify.json` | tiers, protected areas, build/format/test mapping, secret patterns, "not verifiable" list |
| `verify.ps1` | layer 0, token store, finalize, report card (`-Action tier/check/auto-t0/finalize/status/diff/selftest`) |
| `.githooks/pre-commit`, `.githooks/commit-msg` | layer 2 (repo has `core.hooksPath=.githooks`; the files live in the branch, so another worktree gets them after rebasing on main) |
| `.claude/workflows/verify.js` | layer 1 (Workflow tool: named workflow `verify`) |
| `.claude/skills/verify/SKILL.md` | the `/verify` protocol Claude follows |
| `CodeMetricsConfig.txt`, root `.editorconfig` (CA1501/CA1502/CA1505/CA1506 sections), `Directory.Build.props` (`WarningsNotAsErrors`) | SOLID gate: metric thresholds, scope (four core libraries) and the ratchet set |
| `tests/MapaTur.Architecture.Tests/` | SOLID gate: architecture tests (dependency direction, ports/adapters, legacy allowlists) |
| `docs/SOLID-GATE-flow.svg` | SOLID gate flow diagram |
| `C:\Users\jaqbs\.claude\hooks\guard-commit.sh` + `PreToolUse` in `C:\Users\jaqbs\.claude\settings.json` | the Claude guard (global, all repos) |
| `<git-common-dir>/verify/<tree>.{json,diff,findings.json,md}` | tokens and artefacts; outside the working tree, shared by all worktrees of the repo, never committed |

## Protocol per author

**Claude:** `/verify` (the skill runs the whole chain: check -> workflow -> finalize -> fix loop -> report card).

**Codex:** `git add` -> `.\verify.ps1 -Action check` -> your own adversarial review -> write a findings file in the
shape below -> `.\verify.ps1 -Action finalize -Findings <file> -Reviewer codex` -> `git commit`. The hooks reach your
worktree after you rebase on main.

**Human:** `git add` -> `.\verify.ps1 -Action check` -> read the diff -> `.\verify.ps1 -Action finalize -Reviewer human`
-> `git commit`. T0 (docs only) needs nothing: the hook self-issues the token after a clean secret scan.
`git commit --no-verify` remains a deliberate human escape hatch; agents are blocked from using it.

## Findings file

```json
{
  "tree": "<40 hex>", "tier": "T2", "iteration": 0, "lenses": ["correctness", "intent", "tests", "rules"],
  "raw": 7, "unique": 5, "dropped": 0,
  "confirmed": [ { "title": "...", "file": "src/...", "line": 42, "severity": "high", "kind": "bug",
                   "claim": "...", "evidence": "...", "lenses": ["correctness"],
                   "verdict": { "isReal": true, "confidence": "high", "evidence": "...", "suggestedFix": "..." } } ],
  "plausible": [], "testGaps": [], "unverified": [], "rejected": [], "unverifiable": ["..."]
}
```
Only `confirmed` decides PASS/FAIL. Everything else is reported on the card.

## What this pipeline deliberately does not do

- It never runs `MapaTur.App`, OrthoBake or RockBake and never touches the shared AppData, so it needs no APP-LOCK
  and cannot collide with the other agent's test instance.
- It never judges visual quality or frame pacing (ZASADY 1-3): those stay with the user and are listed as
  "NOT verified" on every card.
- It never rewrites history and never bypasses hooks. `--no-verify` is for humans only.
- A PASS is "no confirmed defect and the gate is green", not "accepted by the user".
