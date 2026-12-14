---
name: verify
description: Pre-commit verification pipeline for MapaTur - deterministic gate, blind adversarial review, PASS token keyed by `git write-tree`. Use before EVERY git commit in this repo, when the user says /verify, "zweryfikuj", "sprawdz przed commitem", or when guard-commit / the pre-commit hook rejected a commit for a missing PASS token. Protocol and stage diagram in docs/VERIFY-PIPELINE.md.
---

# /verify - pre-commit verification (MapaTur)

Read `docs/VERIFY-PIPELINE.md` once per session if you have not. Short version: every verdict is bound to the exact
staged tree (`git write-tree`); any edit after the review changes the hash and voids the verdict. Your job is to run
the stages below in order and to stop honestly when the pipeline says stop.

## Protocol

1. **Stage exactly what should be committed.** `git add` the files. From now until finalize, do not edit any file
   in the repo (edits would change the tree and void everything).
2. **Write the intent** (2-4 sentences, English): what the change should do and why; what it must NOT change. For
   tier T2 add an explicit `Invariants:` list (standing rule 6) - the `rules` lens fails the review without it.
3. **Layer 0 - deterministic gate:**
   ```
   pwsh -NoProfile -File verify.ps1 -Action check -Iteration <N> -Intent "<intent>"
   ```
   - `PASS` (tier T0, docs only): go to step 7.
   - `FAIL`: read the step tails in the token, fix, `git add`, run `check` again (deterministic fixes do not count
     against the review-iteration limit, but stop after 4 total runs and report). Two steps are SOLID guards:
     - `signature-params`: an ADDED single-line method/constructor declaration under `src/` with more than
       `maxParameters` (default 6) parameters. Fix = group the parameters into a type or drop some; never dodge it by
       splitting the signature over several lines.
     - `analyzer-ratchet` (only when `.verify.json` has `analyzerBaseline`): the core libs are built with
       `--no-incremental` and the unique `CAxxxx` warnings per rule (CA1502 complexity, CA1505 maintainability,
       CA1506 coupling, CA1501 inheritance depth) must not exceed the baseline. On FAIL fix the NEW violation in the
       code you touched - **never raise the baseline**. "baseline can be lowered to N" is an invitation: lower it
       (own T2 change to `.verify.json`). A rule the baseline does not list is treated as 0.
   - `DETERMINISTIC_OK`: note `tree`, `tier`, `diff` path, `protectedHits`, `addsTypes`, `code` file list from the
     output (all of them are also in the token JSON).
4. **Layer 1 - adversarial review.** Call the Workflow tool with the named workflow `verify` and args
   `{ repo, tree, diffPath, intent, tier, changedFiles: <code files>, protectedHits, addsTypes: <from the token>, iteration: <N> }`
   (`repo` = absolute repo path). The reviewers are blind: do not paste your reasoning anywhere they could see it.
   Lenses: T1 = `correctness`, plus `design` when `addsTypes` is true; T2 = `correctness`, `intent`, `tests`, `rules`,
   `design`. The `design` lens judges SOLID only for what the diff introduces (kind `design-violation`, rubric in
   `docs/VERIFY-PIPELINE.md` "SOLID gate"); its refuter rejects pre-existing debt and "add an interface" findings
   without a second implementation or a test seam, so a confirmed design finding blocks like any other.
5. **Save the result** verbatim as JSON to `<git-common-dir>/verify/<tree>.findings.json` (the `diff` path from
   step 3 tells you the directory). Then:
   ```
   pwsh -NoProfile -File verify.ps1 -Action finalize -Findings <that file> -Reviewer claude -Iteration <N> -Intent "<intent>"
   ```
6. **On FAIL:** fix ONLY the `confirmed` findings (read `plausible` and `testGaps` too; fix them if cheap and clearly
   right, otherwise leave them for the report). `git add`, N = N + 1, go back to step 3. **Hard limit: 2 review
   iterations.** If iteration 2 also fails, STOP: show the report card, list what is still wrong, and ask the user.
   Do not try a third time and do not commit.
7. **On PASS:** print the report card (`<git-common-dir>/verify/<tree>.md`) in the chat, including the
   "NOT verified by this pipeline" section - visual and frame-pacing acceptance in the real app belongs to the user
   (ZASADY 1-3). Then commit only if the user asked for a commit, with a plain `git commit -m` and no AI attribution.

## Never

- `git commit --no-verify`, `-n`, `-a`, `--amend --no-verify`, overriding `core.hooksPath` - the global guard
  blocks them and they would be dishonest anyway.
- `verify.ps1 -Reviewer human` or `-Reviewer codex` - those are for the other authors.
- Running `MapaTur.App`, OrthoBake or RockBake as part of verification (APP-LOCK rule). The pipeline builds core
  libraries only.
- Editing files between `check` and `finalize`.
- Declaring the change "done" on the strength of a PASS: PASS means "no confirmed defect found and the gate is
  green", not "the user has accepted it".
