export const meta = {
  name: 'verify',
  description: 'Adversarial pre-commit review of the staged diff: blind one-lens reviewers, then one refuter per finding on the main model',
  whenToUse: 'Invoked by the /verify skill after verify.ps1 -Action check returned DETERMINISTIC_OK. args: {repo, tree, diffPath, intent, tier, changedFiles, protectedHits, addsTypes, iteration, lenses?}',
  phases: [
    { title: 'Review', detail: 'blind reviewers, one lens each: they see only the diff and the intent' },
    { title: 'Verify', detail: 'one adversarial refuter per unique finding; only CONFIRMED findings block' },
  ],
}

// ---- inputs -----------------------------------------------------------------------------------------------
const a = args || {}
if (!a.repo || !a.diffPath || !a.tree) throw new Error('workflow verify: args.repo, args.diffPath and args.tree are required (finalize binds the findings to the tree)')
const repo = a.repo
const diffPath = a.diffPath
const intent = a.intent || '(no intent supplied - treat every behaviour change as unexplained)'
const tier = a.tier || 'T1'
const iteration = a.iteration || 0
const changedFiles = Array.isArray(a.changedFiles) ? a.changedFiles : []
const protectedHits = Array.isArray(a.protectedHits) ? a.protectedHits : []
// addsTypes comes from the verify.ps1 token (a new class/interface/record/struct/enum in staged src/*.cs): a T1 change
// that adds a type gets the design lens as well; every T2 change gets it.
const addsTypes = a.addsTypes === true
const LENSES = Array.isArray(a.lenses) && a.lenses.length
  ? a.lenses
  : (tier === 'T2' ? ['correctness', 'intent', 'tests', 'rules', 'design'] : (addsTypes ? ['correctness', 'design'] : ['correctness']))

// ---- schemas ----------------------------------------------------------------------------------------------
const FINDINGS = {
  type: 'object',
  required: ['findings'],
  properties: {
    findings: {
      type: 'array',
      items: {
        type: 'object',
        required: ['title', 'file', 'line', 'severity', 'kind', 'claim', 'evidence'],
        properties: {
          title: { type: 'string', description: 'one line, specific' },
          file: { type: 'string', description: 'repo-relative path from the diff' },
          line: { type: 'integer', description: 'line in the NEW file; 0 if not applicable' },
          severity: { type: 'string', enum: ['high', 'medium', 'low'] },
          kind: { type: 'string', enum: ['bug', 'intent-gap', 'scope-creep', 'test-gap', 'rule-violation', 'design-violation'] },
          claim: { type: 'string', description: 'what is wrong, as a falsifiable statement' },
          evidence: { type: 'string', description: 'quoted code / call path that supports the claim' },
          repro: { type: 'string', description: 'concrete input or test that would expose it (optional)' },
        },
      },
    },
    unverifiable: { type: 'array', items: { type: 'string' }, description: 'things this lens could not judge from code alone (e.g. visual result)' },
    notes: { type: 'string' },
  },
}
const VERDICT = {
  type: 'object',
  required: ['isReal', 'confidence', 'evidence'],
  properties: {
    isReal: { type: 'boolean', description: 'true ONLY with concrete evidence that the defect is real and reachable' },
    confidence: { type: 'string', enum: ['high', 'medium', 'low'] },
    evidence: { type: 'string', description: 'what you checked (code path, test run, command) and what it showed' },
    suggestedFix: { type: 'string' },
  },
}

// ---- prompts ----------------------------------------------------------------------------------------------
const header = `You are a BLIND, ADVERSARIAL code reviewer in a pre-commit pipeline (MapaTur, .NET 10 / MAUI, xunit).
You see ONLY the staged diff and a short statement of intent. You do not see the author's reasoning and you must not
assume good faith: your job is to find what is wrong, missing or out of scope. An empty findings list is a valid answer;
a padded one is not.

Repository: ${repo}
Diff to review: ${diffPath}  (Read it in full first. It is the exact content that will be committed.)
Intent (what the author says the change does): ${intent}
Tier: ${tier}${protectedHits.length ? `  Protected areas touched: ${protectedHits.map(h => `${h.area}:${h.file}`).join('; ')}` : ''}
Changed files: ${changedFiles.join(', ') || '(see diff)'}
Iteration: ${iteration}

Rules of engagement:
- Read any file in the repository for context; run read-only git commands. Do NOT modify any file, do NOT build,
  do NOT run MapaTur.App (APP-LOCK rule), do NOT launch bake tools. If you run dotnet test at all, first remove every
  MAPATUR_* environment variable (they opt test runners into real bakes / AppData writes), use --filter on one test class,
  and never run tests/MapaTur.Integration.Tests.
- Report only findings you can point at: file + line in the new version + a falsifiable claim + quoted evidence.
  No style nits, no "consider...", no speculation without a code path. Severity: high = wrong result / crash /
  data loss / render-thread stall; medium = wrong in a reachable edge case or violates a standing rule;
  low = minor, real, but harmless today.
- Write the output fields in English, precisely and briefly.
`

const LENS = {
  correctness: `
LENS: CORRECTNESS. Hunt for defects introduced or exposed by this diff: wrong logic, off-by-one, null/empty/overflow,
unit or coordinate mix-ups (tiles, zoom levels, metres vs degrees), async/concurrency hazards, work pushed onto the
render thread (standing rule 13), resource leaks, behaviour changes that the intent does not mention. Trace callers
of every changed public member. kind = bug for all of these.`,
  intent: `
LENS: INTENT CONFORMANCE. Compare the diff against the intent, both directions:
(a) intent-gap: something the intent promises that the diff does not deliver (or delivers only partially);
(b) scope-creep: changes in the diff that the intent does not require - "while I was here" edits, renames,
    reformatting of untouched logic, new behaviour nobody asked for. Each unrelated change is one finding;
(c) hidden behaviour change: public behaviour that changes without the intent saying so (kind = intent-gap).
Do not judge code quality here - only the match between promise and delivery.`,
  tests: `
LENS: TEST ADEQUACY. For every changed or new behaviour in the diff, decide whether a test pins it: either a test in
this diff or an existing test (grep tests/ for the member names; run \`dotnet test <project> --list-tests\` or a
filtered run if it clarifies). For each behaviour with no test, emit kind = test-gap with a concrete xunit test
sketch in 'repro' (class, method, arrange/act/assert in a few lines). Severity high when the behaviour lies in a
protected area or changes persisted/shared data formats, medium otherwise. Also report (kind = bug) any test in the
diff that cannot fail (asserts nothing, asserts the wrong thing, or exercises a different code path).`,
  rules: `
LENS: STANDING RULES. Check the diff against the project's standing rules (CLAUDE.md / docs/ZASADY-MAPATUR.md,
already in your context) and the user's global rules. Specifically: reversibility (rule 5: does the change destroy a
working baseline, overwrite source data or accepted variants?); invariants (rule 6: for tier T2 the intent must list
the invariants that must keep holding - if it does not, that is one rule-violation finding); heavy asset processing
at runtime (rule 11); render-thread blocking (rule 13); monolithic streaming units (rule 12); any change to shared
AppData formats (.opk, coverage, indexes) without a note that it was announced in MAPATUR-AGENT-COMMS.md;
anything that would require running the app during verification. kind = rule-violation, cite the rule number.`,
  design: `
LENS: DESIGN (SOLID, falsifiable only). Judge ONLY what this diff introduces or changes; pre-existing debt is out of
scope. For each finding name the principle and the concrete symptom in the diff:
S - a changed/new type gained a second reason to change (name the two responsibilities and the members that carry
    them); a method whose cyclomatic complexity or parameter count visibly grew past the gate thresholds (20 / 6).
O - behaviour extended by editing a switch/if-chain on an enum or type where an extension point already exists
    (cite the port and its implementations), or by modifying a stable class instead of adding an implementation.
L - an override or interface implementation that throws NotSupportedException/NotImplementedException, narrows
    preconditions, or silently ignores part of the contract.
I - a member added to a port that only one implementation needs (every other implementation must now stub it).
D - Application/Domain code that news up or references Infrastructure/App/System.IO/HttpClient/SQLite directly
    where a port exists or is the obvious seam; a new concrete dependency where the project convention injects a
    port (see CLAUDE.md conventions).
kind = design-violation. Severity high: breaks dependency direction or adds switch-on-type dispatch where a port
exists; medium: new type with two responsibilities, port widened, LSP break; low: naming/structure nits
(non-blocking). Every finding must include the cheaper fix. Do not propose an abstraction that would have one
implementation.`,
}

function refutePrompt(f) {
  return `You are an ADVERSARIAL VERIFIER in a pre-commit pipeline (MapaTur, .NET 10 / MAUI, xunit). A blind reviewer
claims the defect below in the staged change. Your job is to REFUTE it: find concrete evidence that it is wrong,
already handled elsewhere, unreachable, or outside this change. Only if you fail to refute it with real evidence
may you confirm it.

Repository: ${repo}
Diff: ${diffPath}   (the exact staged content)
Intent: ${intent}

Finding (lens: ${f.lenses.join(', ')}; kind: ${f.kind}; severity: ${f.severity})
  title:    ${f.title}
  location: ${f.file}:${f.line}
  claim:    ${f.claim}
  evidence: ${f.evidence}
  repro:    ${f.repro || '(none given)'}

How to work:
- Read the code, trace the call path, check callers and existing tests. If a quick throwaway check settles it
  (e.g. \`dotnet test <project> --filter <name>\`, a script, a REPL), run it - but leave NO files behind and do not
  modify tracked files. Never run MapaTur.App or bake tools. Before any dotnet test: remove every MAPATUR_* environment
  variable (they opt test runners into real bakes / AppData writes), use --filter on one test class, never run
  tests/MapaTur.Integration.Tests.
- Default to isReal=false when you cannot produce concrete evidence that the defect is real AND reachable from this
  diff. "Plausible" is not evidence. Set confidence=low if your evidence is indirect.
- For kind=test-gap: isReal=true only if the behaviour is actually changed by this diff AND no existing test pins it
  (you checked). A coverage wish for untouched code is not a defect.
- For kind=scope-creep / intent-gap: isReal=true only if the diff really contains the unrelated change / really
  misses the promised behaviour. Judge against the intent text, not against taste.
- REJECT (isReal=false) any finding whose violation pre-dates the diff: read the base version with
  \`git show HEAD:<path>\` and, if the switch, the dependency, the long parameter list or the IO call was already
  there and this diff did not extend it, the finding is pre-existing debt and out of scope. Quote the base lines.
- REJECT (isReal=false) any "introduce an abstraction / extract an interface" finding unless the repository TODAY
  contains a second implementation of that seam or a concrete test seam that needs it (a test that fakes it, or a
  test the author could only write through it): an interface with one implementation is not a fix. Name the second
  implementation or the test seam in the evidence when you confirm.
- Report in English: what you checked, what it showed, and a concrete fix if the finding stands.`
}

// ---- stage 1: blind reviewers (barrier is deliberate - dedup needs every lens before the costly refuters) -------
log(`verify: tier ${tier}, iteration ${iteration}, addsTypes ${addsTypes}, lenses: ${LENSES.join(', ')}, ${changedFiles.length} changed file(s)`)
const reviews = await parallel(LENSES.map(lens => () => {
  const opts = { label: `review:${lens}`, phase: 'Review', schema: FINDINGS, effort: 'medium' }
  if (lens === 'intent' || lens === 'tests') opts.model = 'sonnet'   // hypothesis generators; the main model judges (design stays on the main model)
  return agent(header + (LENS[lens] || `LENS: ${lens}.`), opts)
    // agent() RESOLVES to null when the reviewer is skipped or dies after retries: propagate it, never wrap it into an
    // empty result, otherwise the lens would be recorded as covered with zero review behind it.
    .then(r => r ? { lens, findings: Array.isArray(r.findings) ? r.findings : [], unverifiable: Array.isArray(r.unverifiable) ? r.unverifiable : [] } : null)
}))
const okReviews = reviews.filter(Boolean)
// Record the lenses that really produced a result: finalize binds the verdict to lens NAMES, so a skipped or errored
// reviewer must never be reported as coverage. A T2 review with a missing lens is aborted here (no findings file at all).
const reviewedLenses = okReviews.map(r => r.lens)
const missingLenses = LENSES.filter(l => !reviewedLenses.includes(l))
if (missingLenses.length) {
  log(`verify: reviewer(s) returned nothing for lens(es) ${missingLenses.join(', ')} - coverage is partial`)
  if (tier === 'T2') throw new Error(`verify: T2 review incomplete, missing lens(es): ${missingLenses.join(', ')} - re-run the workflow`)
}

const raw = okReviews.flatMap(r => r.findings.map(f => ({ ...f, lens: r.lens })))
const unverifiable = okReviews.flatMap(r => r.unverifiable)
// Merge only findings that are the same claim (same file, 5-line window, kind AND normalised title). Two different
// defects in one short method must both reach a refuter; nothing is discarded silently.
const norm = s => String(s || '').toLowerCase().replace(/[^a-z0-9]+/g, ' ').trim()
const sevRank = s => ({ high: 3, medium: 2, low: 1 })[s] || 0
const seen = new Map()
for (const f of raw) {
  const key = `${f.file}|${Math.floor((f.line || 0) / 5)}|${f.kind}|${norm(f.title)}`
  if (!seen.has(key)) { seen.set(key, { ...f, lenses: [f.lens] }); continue }
  const m = seen.get(key)
  if (!m.lenses.includes(f.lens)) m.lenses.push(f.lens)
  if (sevRank(f.severity) > sevRank(m.severity)) m.severity = f.severity
  if (!m.repro && f.repro) m.repro = f.repro
}
const unique = [...seen.values()]
log(`verify: ${raw.length} raw finding(s) -> ${unique.length} unique`)

const base = { tree: a.tree || null, tier, iteration, lenses: reviewedLenses, configuredLenses: LENSES, missingLenses, raw: raw.length, unique: unique.length, dropped: 0, unverifiable }
if (unique.length === 0) return { ...base, confirmed: [], plausible: [], testGaps: [], unverified: [], rejected: [] }

// ---- stage 2: one refuter per finding, main model, high effort ------------------------------------------------
const judged = await parallel(unique.map(f => () =>
  agent(refutePrompt(f), { label: `verify:${f.file.split('/').pop()}:${f.line || '?'}`, phase: 'Verify', schema: VERDICT, effort: 'high' })
    .then(v => ({ ...f, verdict: v }))))

const withVerdict = judged.filter(x => x && x.verdict)
const unverified = unique.filter((f, i) => !judged[i] || !judged[i].verdict)   // refuter skipped/errored: never silently dropped
const isReal = x => x.verdict.isReal === true
const blocking = x => isReal(x) && x.verdict.confidence !== 'low' && x.kind !== 'test-gap' && x.severity !== 'low'
const confirmed = withVerdict.filter(blocking)
const testGaps = withVerdict.filter(x => x.kind === 'test-gap' && isReal(x))
const plausible = withVerdict.filter(x => isReal(x) && !blocking(x) && x.kind !== 'test-gap')
const rejected = withVerdict.filter(x => !isReal(x))
if (unverified.length) log(`verify: ${unverified.length} finding(s) got no verdict - listed as unverified (non-blocking) in the report`)
log(`verify: confirmed ${confirmed.length}, plausible ${plausible.length}, test gaps ${testGaps.length}, rejected ${rejected.length}`)
return { ...base, dropped: unverified.length, confirmed, plausible, testGaps, unverified, rejected }
