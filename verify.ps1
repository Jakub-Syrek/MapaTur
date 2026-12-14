#Requires -Version 5.1
<#
.SYNOPSIS
    MapaTur pre-commit verification gate: deterministic checks + verdict tokens keyed by the staged tree hash.
.DESCRIPTION
    Full protocol and the stage diagram: docs/VERIFY-PIPELINE.md
    Every verdict is keyed by `git write-tree` (the hash of exactly the staged content). The repo's pre-commit hook lets
    a commit through only when <git-common-dir>/verify/<tree>.json says "status": "PASS". Any edit after the review
    changes the hash and therefore invalidates the verdict - that is the point.

    -Action tier      classify the staged change: T0 (docs only) / T1 (small code diff) / T2 (protected path or large)
    -Action check     layer 0: secret scan; for T1/T2 also signature-params (added single-line declarations with more
                      than maxParameters parameters, default 6), build core libs (with --no-incremental when
                      .verify.json has analyzerBaseline, followed by analyzer-ratchet: unique CAxxxx warnings per rule
                      must not exceed the baseline), dotnet format, mapped tests. Writes the token (T0 -> PASS directly;
                      T1/T2 -> DETERMINISTIC_OK or FAIL) and verify/<tree>.diff for the reviewers.
    -Action auto-t0   used by .githooks/pre-commit: if the change is T0 and secrets are clean, self-issue PASS (no build)
    -Action finalize  after the adversarial review: -Findings <json> [-Reviewer claude|codex|human] [-Intent "..."]
                      -> PASS or FAIL token + report card verify/<tree>.md
    -Action status    print the token for the current staged tree
    -Action diff      (re)write verify/<tree>.diff and print the path
    -Action selftest  needs no staged change: feeds fixed path lists and declaration lines through the classification,
                      type-detection and signature-params logic; prints PASS/FAIL per case, exit 1 on any FAIL

    Never launches MapaTur.App, never touches AppData, never needs APP-LOCK: it builds core libraries only and strips
    every MAPATUR_* environment variable before dotnet test (see Clear-AppEnvironment).
.EXAMPLE
    .\verify.ps1 -Action check
    .\verify.ps1 -Action finalize -Findings C:\Repos\MapaTur\.git\verify\<tree>.findings.json -Reviewer claude
#>
[CmdletBinding()]
param(
    [ValidateSet('tier', 'check', 'auto-t0', 'finalize', 'status', 'diff', 'selftest')]
    [string]$Action = 'status',
    [string]$Findings,
    [ValidateSet('claude', 'codex', 'human')]
    [string]$Reviewer = 'claude',
    [string]$Intent,
    [int]$Iteration = 0,
    [switch]$Json
)

$ErrorActionPreference = 'Stop'
# Native output (git, dotnet) is decoded with the console code page; force UTF-8 so Polish text and diff content survive.
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$root = (& git rev-parse --show-toplevel 2>$null)
if (-not $root) { throw 'verify.ps1: not inside a git repository' }
$root = "$root".Trim()
Set-Location $root
$cfgPath = Join-Path $root '.verify.json'
if (-not (Test-Path $cfgPath)) { throw "verify.ps1: missing $cfgPath (repo not enrolled in the pipeline)" }
$cfg = Get-Content $cfgPath -Raw | ConvertFrom-Json
$common = "$(& git rev-parse --path-format=absolute --git-common-dir)".Trim()
$vdir = Join-Path $common 'verify'
New-Item -ItemType Directory -Force -Path $vdir | Out-Null
$utf8 = New-Object System.Text.UTF8Encoding $false

function Write-Utf8([string]$Path, [string]$Text) { [System.IO.File]::WriteAllText($Path, $Text, $utf8) }

function Get-Tree {
    $t = (& git write-tree 2>$null)
    if (-not $t) { throw 'verify.ps1: git write-tree failed (unmerged entries?)' }
    "$t".Trim()
}

function Test-Prefix([string]$Path, [string]$Pattern) {
    $cmp = [System.StringComparison]::OrdinalIgnoreCase
    if ($Pattern.StartsWith('*.')) { return $Path.EndsWith($Pattern.Substring(1), $cmp) }
    return $Path.StartsWith($Pattern, $cmp)
}

function Get-TestProjects([string[]]$CodeFiles) {
    $set = New-Object 'System.Collections.Generic.HashSet[string]'
    $srcProjects = New-Object 'System.Collections.Generic.HashSet[string]'
    foreach ($f in $CodeFiles) {
        if ($f -match '^src/([^/]+)/') { [void]$srcProjects.Add($Matches[1]) }
        if ($f -match '^tests/([^/]+)/') { [void]$set.Add("tests/$($Matches[1])/$($Matches[1]).csproj"); continue }
        $best = $null
        foreach ($k in $cfg.testMap.PSObject.Properties.Name) {
            if ($f.StartsWith($k, [System.StringComparison]::OrdinalIgnoreCase) -and ($null -eq $best -or $k.Length -gt $best.Length)) { $best = $k }
        }
        if ($best) { foreach ($t in @($cfg.testMap.$best)) { [void]$set.Add($t) } }
    }
    if ($srcProjects.Count -ge [int]$cfg.fullSuiteWhenProjectsTouched) { foreach ($t in $cfg.allTests) { [void]$set.Add($t) } }
    @($set | Sort-Object)
}

function Split-StagedFiles([string[]]$Files) {
    # Pure path logic (no index access) so -Action selftest can feed it fixed lists: code vs docs per file + protected hits.
    $never = @(); if ($cfg.PSObject.Properties.Name -contains 'neverDocsOnly') { $never = @($cfg.neverDocsOnly) }
    $docs = @(); $code = @()
    foreach ($f in $Files) {
        # neverDocsOnly wins over docsOnly: anything under src/, tests/, CI or the gate's own files is code whatever its extension.
        $forced = $false
        foreach ($p in $never) { if (Test-Prefix $f $p) { $forced = $true; break } }
        $isDoc = $false
        if (-not $forced) { foreach ($p in $cfg.docsOnly) { if (Test-Prefix $f $p) { $isDoc = $true; break } } }
        if ($isDoc) { $docs += $f } else { $code += $f }
    }
    $hits = @()
    foreach ($area in $cfg.protected) {
        foreach ($pre in $area.paths) {
            foreach ($f in $code) { if (Test-Prefix $f $pre) { $hits += [pscustomobject]@{ area = $area.name; file = $f } } }
        }
    }
    [pscustomobject]@{ code = $code; docs = $docs; protectedHits = $hits }
}

function Resolve-Tier($Split, [int]$ChangedLines) {
    $code = @($Split.code); $hits = @($Split.protectedHits)
    $tier = 'T1'; $reason = "code diff of $ChangedLines lines, no protected path"
    if ($code.Count -eq 0) { $tier = 'T0'; $reason = 'docs/handoff only' }
    elseif ($hits.Count -gt 0) { $tier = 'T2'; $reason = 'protected area(s): ' + ((@($hits | Select-Object -ExpandProperty area -Unique)) -join ', ') }
    elseif ($ChangedLines -gt [int]$cfg.t1MaxChangedLines) { $tier = 'T2'; $reason = "$ChangedLines changed lines > t1MaxChangedLines ($($cfg.t1MaxChangedLines))" }
    [pscustomobject]@{ tier = $tier; reason = $reason }
}

function Get-AddedCsLines([string[]]$CodeFiles) {
    # ADDED lines of the staged C# files under src/ - the only input of addsTypes and signature-params. Each item: file, text
    # (the raw diff line, leading '+' included, so the detectors can insist on "modifier right after the +").
    # Returned enumerated (no ",$out"): every caller wraps it in @() or pipes it, and a single nested array would silently
    # give "0 declarations checked" and addsTypes=false.
    # Moved code is not new code: with --no-renames a moved/renamed file shows up as 100% added lines, so an added line whose
    # trimmed text also appears among the REMOVED lines of the same staged diff is dropped here (pre-image filter). The
    # count of such lines is kept in $script:movedAddedLines for the step summaries.
    $cs = @($CodeFiles | Where-Object { $_ -match '^src/.*\.cs$' })
    $out = @()
    $script:movedAddedLines = 0
    if ($cs.Count -eq 0) { return $out }
    $file = ''
    $added = @()
    $removed = New-Object 'System.Collections.Generic.HashSet[string]'
    foreach ($raw in @(& git -c core.quotepath=off diff --cached -U0 --no-color --no-renames -- @cs)) {
        $line = "$raw"
        if ($line -match '^\+\+\+ b/(.*)$') { $file = $Matches[1]; continue }
        if ($line.StartsWith('+++') -or $line.StartsWith('---')) { continue }
        if ($line.StartsWith('-')) { [void]$removed.Add($line.Substring(1).Trim()); continue }
        if (-not $line.StartsWith('+')) { continue }
        $added += [pscustomobject]@{ file = $file; text = $line }
    }
    return @(Select-NewAddedLines $added $removed)
}

function Select-NewAddedLines($Added, $Removed) {
    # Pure pre-image filter (selftested): keeps the added lines whose trimmed text is NOT among the removed lines; the
    # dropped ones are moved code and are counted in $script:movedAddedLines.
    $kept = @()
    $script:movedAddedLines = 0
    foreach ($a in @($Added)) {
        if ($Removed.Contains($a.text.Substring(1).Trim())) { $script:movedAddedLines++; continue }
        $kept += $a
    }
    return $kept
}

function Test-TypeDeclarationLine([string]$DiffLine) {
    # An added line that declares a class/interface/record/struct/enum (nested and file-local included); a new type on a T1
    # change pulls the design lens into the review (workflow verify: a.addsTypes).
    # Modifiers in any order and count (protected internal, private protected, public ref struct, unsafe, new, file ...).
    return [bool]($DiffLine -match '^\+\s*(\[[^\]]*\]\s*)*((public|internal|private|protected|static|sealed|abstract|partial|readonly|file|unsafe|new|ref)\s+)*(class|interface|record|struct|enum)\s+\w')
}

$script:declarationKeywords = @('public', 'private', 'internal', 'protected', 'static', 'new', 'ref', 'out', 'in', 'params', 'this',
    'async', 'unsafe', 'extern', 'override', 'virtual', 'abstract', 'sealed', 'readonly', 'partial', 'return', 'operator',
    'implicit', 'explicit', 'delegate', 'event', 'const', 'volatile', 'required')

function Get-DeclarationParameterCount([string]$DiffLine) {
    # Single-line method / constructor / record / delegate declarations only: after the '+' and whitespace the line must start
    # with an access modifier (calls, attributes, lambdas and locals therefore never match). Returns the number of top-level
    # parameters (commas inside <> () [] ignored) or $null when the line is not such a declaration, including a signature
    # whose closing parenthesis is on a later line.
    $s = $DiffLine
    if ($s.StartsWith('+')) { $s = $s.Substring(1) }
    $s = $s.TrimStart()
    if ($s -notmatch '^(public|internal|private|protected)\b') { return $null }
    # The member name is the identifier (optionally generic) directly before the first '(' that is not itself a modifier
    # keyword (a tuple return type sits right after 'static'); the prefix before it must be a plain signature.
    $m = [regex]::Match($s, '(\w+)\s*(<[^()=;{]*>)?\s*\(')
    while ($m.Success -and $script:declarationKeywords -contains $m.Groups[1].Value) { $m = $m.NextMatch() }
    if (-not $m.Success) { return $null }
    $prefix = $s.Substring(0, $m.Index)
    if ($prefix -match '[={;"]') { return $null }
    $open = $m.Index + $m.Length - 1
    $depth = 0; $count = 0; $content = $false
    for ($i = $open; $i -lt $s.Length; $i++) {
        $ch = $s[$i]
        if ($ch -eq '"' -or $ch -eq "'") {
            # String/char literal (default values, attributes): skip to the closing quote, commas inside do not separate parameters.
            $q = $ch; $i++
            while ($i -lt $s.Length -and $s[$i] -ne $q) { if ($s[$i] -eq '\') { $i++ }; $i++ }
            $content = $true
            continue
        }
        if ($i -gt $open -and $depth -ge 1 -and -not [char]::IsWhiteSpace($ch) -and -not ($depth -eq 1 -and $ch -eq ')')) { $content = $true }
        if ($ch -eq '(' -or $ch -eq '<' -or $ch -eq '[') { $depth++; continue }
        if ($ch -eq ')' -or $ch -eq '>' -or $ch -eq ']') {
            $depth--
            if ($depth -eq 0) {
                if ($ch -ne ')') { return $null }
                if ($content) { $count++ }
                return $count
            }
            continue
        }
        if ($depth -eq 1 -and $ch -eq ',') { $count++ }
    }
    return $null
}

function Invoke-SignatureParams([string[]]$CodeFiles) {
    # Deterministic SRP guard for the added lines: no single-line declaration may take more than maxParameters parameters.
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $max = 6; if ($cfg.PSObject.Properties.Name -contains 'maxParameters') { $max = [int]$cfg.maxParameters }
    $hits = @(); $checked = 0
    foreach ($l in @(Get-AddedCsLines $CodeFiles)) {
        $n = Get-DeclarationParameterCount $l.text
        if ($null -eq $n) { continue }
        $checked++
        if ($n -gt $max) {
            $snippet = $l.text.Substring(1).Trim()
            if ($snippet.Length -gt 140) { $snippet = $snippet.Substring(0, 140) + '...' }
            $hits += "$($l.file): $n parameters > $max`: $snippet"
        }
    }
    $sw.Stop()
    $ok = $hits.Count -eq 0
    $verdict = if ($ok) { 'OK' } else { "FAIL: $($hits.Count) declaration(s) over $max parameters" }
    Write-Host ("signature-params -> {0} ({1} declaration(s) checked, {2} moved line(s) ignored)" -f $verdict, $checked, $script:movedAddedLines)
    foreach ($h in $hits) { [Console]::Error.WriteLine("  $h") }
    [pscustomobject]@{
        step = 'signature-params'; ok = $ok; exitCode = $(if ($ok) { 0 } else { 1 }); seconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
        summary = @("$checked declaration(s) checked, $($hits.Count) with more than $max parameters"); tail = $hits
    }
}

function Invoke-AnalyzerRatchet([string[]]$BuildOutput, $Baseline = $null) {
    # Ratchet (design decision D2): rules listed in .verify.json analyzerBaseline are WarningsNotAsErrors in Directory.Build.props,
    # so the build stays green while the legacy violations exist; this step fails when a rule's unique (file,line,col) count
    # exceeds its baseline. The baseline can only go down: a count below it is reported so .verify.json can be lowered.
    # Needs the core libs built with --no-incremental, otherwise an up-to-date project re-emits no analyzer warning at all.
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $sets = @{}
    foreach ($line in $BuildOutput) {
        if ("$line" -match '^\s*(.+?)\((\d+),(\d+)\): warning (CA\d{4}):') {
            $rule = $Matches[4]; $key = "$($Matches[1])($($Matches[2]),$($Matches[3]))".ToLowerInvariant()
            if (-not $sets.ContainsKey($rule)) { $sets[$rule] = New-Object 'System.Collections.Generic.HashSet[string]' }
            [void]$sets[$rule].Add($key)
        }
    }
    $baseline = $Baseline
    if ($null -eq $baseline) { $baseline = $cfg.analyzerBaseline }
    $baseRules = @($baseline.PSObject.Properties.Name)
    $rules = @(@($baseRules) + @($sets.Keys) | Sort-Object -Unique)
    $report = @(); $failed = @(); $offenders = @()
    foreach ($r in $rules) {
        $count = 0; if ($sets.ContainsKey($r)) { $count = $sets[$r].Count }
        $hasBase = $baseRules -contains $r
        $base = 0; if ($hasBase) { $base = [int]$baseline.$r }
        $msg = "$($r): $count (baseline $base)"
        if (-not $hasBase) { $msg = "$($r): $count (no baseline - an unlisted rule is treated as 0)" }
        if ($count -gt $base) {
            $msg += ' - EXCEEDS baseline: fix the new violation, never raise the baseline'
            $failed += $r
            $offenders += @($sets[$r] | Sort-Object | ForEach-Object { "  $r $_" })
        } elseif ($count -lt $base) {
            $msg += " - baseline can be lowered to $count"
        }
        $report += $msg
    }
    if ($rules.Count -eq 0) { $report = @('analyzerBaseline is empty and the build emitted no CA warning') }
    $sw.Stop()
    $ok = $failed.Count -eq 0
    $verdict = if ($ok) { 'OK' } else { "FAIL: $($failed -join ', ') over baseline" }
    Write-Host "analyzer-ratchet -> $verdict"
    foreach ($m in $report) { Write-Host "  $m" }
    foreach ($o in $offenders) { [Console]::Error.WriteLine($o) }
    [pscustomobject]@{
        step = 'analyzer-ratchet'; ok = $ok; exitCode = $(if ($ok) { 0 } else { 1 }); seconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
        summary = $report; tail = @($report + $offenders | Select-Object -Last 25)
    }
}

function Clear-AppEnvironment {
    # Rule 20 / APP-LOCK: the gate must never touch the shared AppData. The test projects contain env-gated RUNNERS (TatraBakeRunner
    # on MAPATUR_BAKE_TATRA=1, the Z17 download/probe runners) and the app honours MAPATUR_SHOT_DIR / MAPATUR_AUTOSHOT_SEC, so a
    # variable inherited from a bake or measurement shell would turn `dotnet test` into a real bake or app run. Strip every
    # MAPATUR_* variable from this process before the first dotnet test; the child processes inherit the cleaned block.
    $names = @('MAPATUR_BAKE_TATRA', 'MAPATUR_SHOT_DIR', 'MAPATUR_AUTOSHOT_SEC')
    $names += @(Get-ChildItem Env: | Where-Object { $_.Name -like 'MAPATUR_*' } | Select-Object -ExpandProperty Name)
    $removed = @()
    foreach ($n in @($names | Sort-Object -Unique)) {
        if (Test-Path "Env:$n") { $removed += $n }
        Remove-Item "Env:$n" -ErrorAction SilentlyContinue
    }
    if ($removed.Count -gt 0) { Write-Host "env:     removed $($removed -join ', ') before dotnet test (rule 20 / APP-LOCK)" }
}

function Get-Classification {
    # --no-renames on both commands so --name-only and --numstat use the same paths (a renamed+modified file counts as D+A).
    # core.quotepath=off: non-ASCII paths (e.g. Polish names) come back raw, not quoted with octal escapes,
    # so prefix/extension matching and the src/*.cs detectors see them.
    $files = @(& git -c core.quotepath=off diff --cached --name-only --no-renames --diff-filter=ACMD | ForEach-Object { "$_".Trim() } | Where-Object { $_ })
    if ($files.Count -eq 0) { throw 'verify.ps1: nothing is staged (git add first)' }
    $split = Split-StagedFiles $files
    $code = @($split.code); $docs = @($split.docs); $hits = @($split.protectedHits)
    $lines = 0
    foreach ($row in @(& git -c core.quotepath=off diff --cached --numstat --no-renames)) {
        $parts = "$row" -split "`t", 3
        if ($parts.Count -lt 3 -or $code -notcontains $parts[2]) { continue }
        if ($parts[0] -match '^\d+$') { $lines += [int]$parts[0] }
        if ($parts[1] -match '^\d+$') { $lines += [int]$parts[1] }
    }
    $t = Resolve-Tier $split $lines
    $addsTypes = @(Get-AddedCsLines $code | Where-Object { Test-TypeDeclarationLine $_.text }).Count -gt 0
    [pscustomobject]@{
        tree = Get-Tree; tier = $t.tier; reason = $t.reason; files = $files; code = $code; docs = $docs
        changedLines = $lines; protectedHits = $hits; addsTypes = $addsTypes; testProjects = @(Get-TestProjects $code)
    }
}

function Show-Classification($c) {
    Write-Host "tree:    $($c.tree)"
    Write-Host "tier:    $($c.tier)  ($($c.reason))"
    Write-Host "files:   $($c.files.Count) staged ($($c.code.Count) code, $($c.docs.Count) docs), $($c.changedLines) changed code lines"
    Write-Host "types:   addsTypes=$($c.addsTypes) (new class/interface/record/struct/enum in staged src/*.cs -> design lens also on T1)"
    if ($c.protectedHits.Count -gt 0) { foreach ($h in $c.protectedHits) { Write-Host "  protected [$($h.area)] $($h.file)" } }
    if ($c.testProjects.Count -gt 0) { Write-Host "tests:   $($c.testProjects -join ', ')" }
}

function Invoke-SecretScan {
    $hits = @(); $file = ''
    foreach ($raw in @(& git -c core.quotepath=off diff --cached -U0 --no-color)) {
        $line = "$raw"
        if ($line -match '^\+\+\+ b/(.*)$') { $file = $Matches[1]; continue }
        if ($line.StartsWith('+++') -or -not $line.StartsWith('+')) { continue }
        foreach ($p in $cfg.secretPatterns) {
            if ($line -match $p) {
                $masked = [regex]::Replace($line, $p, '***REDACTED***')
                if ($masked.Length -gt 160) { $masked = $masked.Substring(0, 160) + '...' }
                $hits += [pscustomobject]@{ file = $file; pattern = $p; snippet = $masked }
                break
            }
        }
    }
    return ,$hits
}

function Invoke-Native([string]$Name, [string[]]$Argv) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $rest = @(); if ($Argv.Length -gt 1) { $rest = $Argv[1..($Argv.Length - 1)] }
    $prev = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    $out = @(& $Argv[0] @rest 2>&1 | ForEach-Object { "$_" })
    $code = $LASTEXITCODE
    $ErrorActionPreference = $prev
    $sw.Stop()
    # The token keeps only summary + tail; the full output stays here for the caller (analyzer-ratchet reads the build's warnings).
    $script:lastNativeOutput = $out
    $summary = @($out | Where-Object { $_ -match 'Passed!|Failed!|error [A-Z]+\d+|Build succeeded|Build FAILED|Total tests|needs formatting|Formatted code|warning MSB' } | Select-Object -Last 6)
    if ($summary.Count -eq 0) { $summary = @($out | Where-Object { $_.Trim() } | Select-Object -Last 3) }
    $verdict = if ($code -eq 0) { 'OK' } else { "FAIL (exit $code)" }
    Write-Host ("{0} -> {1} in {2}s" -f $Name, $verdict, [int]$sw.Elapsed.TotalSeconds)
    [pscustomobject]@{
        step = $Name; ok = ($code -eq 0); exitCode = $code; seconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
        summary = $summary; tail = @($out | Select-Object -Last 25)
    }
}

function Get-TokenPath([string]$Tree) { Join-Path $vdir "$Tree.json" }
function Read-Token([string]$Tree) { $p = Get-TokenPath $Tree; if (Test-Path $p) { Get-Content $p -Raw | ConvertFrom-Json } else { $null } }
function Save-Token($Token) { $p = Get-TokenPath $Token.tree; Write-Utf8 $p ($Token | ConvertTo-Json -Depth 12); $p }
function Write-Diff([string]$Tree) {
    # git writes the bytes itself: the reviewers get the exact staged content, no console re-encoding.
    $p = Join-Path $vdir "$Tree.diff"
    & git -c core.quotepath=off diff --cached --no-color --no-renames "--output=$p" | Out-Null
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $p)) { throw "verify.ps1: git diff --cached --output failed (exit $LASTEXITCODE)" }
    $p
}

function New-ReportCard($t, $f) {
    $sb = New-Object System.Text.StringBuilder
    $null = $sb.AppendLine("# Verification report - tree $($t.tree)")
    $null = $sb.AppendLine('')
    $null = $sb.AppendLine("- Verdict: **$($t.status)**")
    $null = $sb.AppendLine("- Tier: $($t.tier) ($($t.reason))")
    $null = $sb.AppendLine("- Reviewer: $($t.review.reviewer)   Iteration: $($t.iteration)   Branch: $($t.branch)")
    $null = $sb.AppendLine("- Checked: $($t.createdAt)   Finalized: $($t.finalizedAt)")
    if ($t.intent) { $null = $sb.AppendLine(''); $null = $sb.AppendLine('## Intent'); $null = $sb.AppendLine(''); $null = $sb.AppendLine("$($t.intent)") }
    $null = $sb.AppendLine(''); $null = $sb.AppendLine('## Change'); $null = $sb.AppendLine('')
    $null = $sb.AppendLine("$(@($t.code).Count) code file(s), $(@($t.docs).Count) docs file(s), $($t.changedLines) changed code lines")
    foreach ($x in @($t.code)) { $null = $sb.AppendLine("- $x") }
    foreach ($x in @($t.docs)) { $null = $sb.AppendLine("- (docs) $x") }
    if (@($t.protectedHits).Count -gt 0) {
        $null = $sb.AppendLine(''); $null = $sb.AppendLine('Protected areas touched:')
        foreach ($h in @($t.protectedHits)) { $null = $sb.AppendLine("- [$($h.area)] $($h.file)") }
    }
    $null = $sb.AppendLine(''); $null = $sb.AppendLine('## Layer 0 - deterministic gate'); $null = $sb.AppendLine('')
    $null = $sb.AppendLine('| step | result | seconds | summary |'); $null = $sb.AppendLine('|---|---|---|---|')
    foreach ($s in @($t.deterministic.steps)) {
        $r = if ($s.ok) { 'OK' } else { 'FAIL' }
        $sum = ((@($s.summary) | ForEach-Object { "$_".Trim() }) -join ' / ') -replace '\|', '/'
        $null = $sb.AppendLine("| $($s.step) | $r | $($s.seconds) | $sum |")
    }
    $null = $sb.AppendLine(''); $null = $sb.AppendLine('## Layer 1 - adversarial review'); $null = $sb.AppendLine('')
    if ($null -eq $f) {
        $null = $sb.AppendLine("No findings file: $($t.review.note)")
    } else {
        $null = $sb.AppendLine("Lenses: $(@($f.lenses) -join ', ')   raw findings: $($f.raw)   unique: $($f.unique)   refuters dropped: $($f.dropped)")
        $buckets = @(
            @{ name = 'CONFIRMED (blocking)'; items = @($f.confirmed) },
            @{ name = 'Plausible, not confirmed (non-blocking, read them)'; items = @($f.plausible) },
            @{ name = 'Test gaps (non-blocking)'; items = @($f.testGaps) },
            @{ name = 'Unverified (refuter missing, non-blocking)'; items = @($f.unverified) }
        )
        foreach ($b in $buckets) {
            $null = $sb.AppendLine(''); $null = $sb.AppendLine("### $($b.name): $($b.items.Count)")
            foreach ($i in $b.items) {
                $null = $sb.AppendLine("- **$($i.title)** [$($i.severity)/$($i.kind)] $($i.file):$($i.line) (lens: $(@($i.lenses) -join ','))")
                $null = $sb.AppendLine("  - claim: $($i.claim)")
                if ($i.verdict) { $null = $sb.AppendLine("  - verdict: isReal=$($i.verdict.isReal) confidence=$($i.verdict.confidence) - $($i.verdict.evidence)") }
                if ($i.verdict -and $i.verdict.suggestedFix) { $null = $sb.AppendLine("  - fix: $($i.verdict.suggestedFix)") }
            }
        }
        $null = $sb.AppendLine(''); $null = $sb.AppendLine("Rejected by refuters: $(@($f.rejected).Count)")
    }
    $null = $sb.AppendLine(''); $null = $sb.AppendLine('## NOT verified by this pipeline - the user decides'); $null = $sb.AppendLine('')
    foreach ($u in @($cfg.unverifiable)) { $null = $sb.AppendLine("- $u") }
    if ($f -and $f.unverifiable) { foreach ($u in @($f.unverifiable)) { $null = $sb.AppendLine("- (from review) $u") } }
    $sb.ToString()
}

if ($Action -eq 'auto-t0') {
    $c0 = Get-Classification
    if ($c0.tier -ne 'T0') { exit 0 }
    $existing0 = Read-Token $c0.tree
    if ($existing0 -and $existing0.status -eq 'PASS') { exit 0 }
    $Action = 'check'
}

switch ($Action) {
    'tier' {
        $c = Get-Classification
        if ($Json) { $c | ConvertTo-Json -Depth 6 } else { Show-Classification $c }
        exit 0
    }
    'diff' {
        Write-Output (Write-Diff (Get-Tree))
        exit 0
    }
    'selftest' {
        # Fixed inputs through the same functions -Action check uses; no index, no build. Exit 1 on any FAIL.
        function Write-SelfTestResult([string]$Name, $Expected, $Actual) {
            $same = ("$Expected" -eq "$Actual") -and (($null -eq $Expected) -eq ($null -eq $Actual))
            if ($same) { Write-Host "PASS  $Name -> $Actual" } else { Write-Host "FAIL  $Name -> expected [$Expected] got [$Actual]"; $script:failures++ }
        }
        $script:failures = 0
        $over = [int]$cfg.t1MaxChangedLines + 1
        $tierCases = @(
            @{ files = @('docs/x.md'); lines = 0; expect = 'T0' },
            @{ files = @('.github/workflows/ci.yml'); lines = 0; expect = 'T2 verify-gate' },
            @{ files = @('src/MapaTur.App/Resources/AppIcon/appicon.svg'); lines = 0; expect = 'T1' },
            @{ files = @('verify.ps1'); lines = 0; expect = 'T2 verify-gate' },
            @{ files = @('src/MapaTur.Application/Terrain/X.cs'); lines = 0; expect = 'T2 streaming-lod-cache' },
            @{ files = @('dev/fetch-logs/a.ps1'); lines = 0; expect = 'T1' },
            @{ files = @('testdata/maps/x.py'); lines = 0; expect = 'T1' },
            @{ files = @('docs/x.md', 'src/MapaTur.Domain/A.cs'); lines = 0; expect = 'T1' },
            @{ files = @('src/MapaTur.Domain/A.cs'); lines = $over; expect = 'T2' }
        )
        foreach ($tc in $tierCases) {
            $split = Split-StagedFiles $tc.files
            $t = Resolve-Tier $split $tc.lines
            $areas = @($split.protectedHits | Select-Object -ExpandProperty area -Unique)
            $actual = $t.tier; if ($areas.Count -gt 0) { $actual += ' ' + ($areas -join ',') }
            Write-SelfTestResult "classification [$($tc.files -join ', ')] lines=$($tc.lines)" $tc.expect $actual
        }
        $svg = Split-StagedFiles @('src/MapaTur.App/Resources/AppIcon/appicon.svg')
        Write-SelfTestResult 'classification appicon.svg under src/ counts as code (neverDocsOnly)' 1 @($svg.code).Count
        $typeCases = @(
            @{ line = '+public sealed class Foo'; expect = $true },
            @{ line = '+    internal record struct P(int X, int Y);'; expect = $true },
            @{ line = '+    [Serializable] public enum Kind'; expect = $true },
            @{ line = '+    interface IFoo'; expect = $true },
            @{ line = '+    file static partial class Ext'; expect = $true },
            @{ line = '+    var classify = 1;'; expect = $false },
            @{ line = '+        // class comment'; expect = $false },
            @{ line = '+    public void Register(Type t) { }'; expect = $false },
            @{ line = '+    protected internal sealed class Foo'; expect = $true },
            @{ line = '+    private protected class Bar'; expect = $true },
            @{ line = '+    public ref struct Span2'; expect = $true },
            @{ line = '+    public unsafe struct Raw'; expect = $true },
            @{ line = '+    public new class Shadow'; expect = $true }
        )
        foreach ($tc in $typeCases) { Write-SelfTestResult "addsTypes '$($tc.line)'" $tc.expect (Test-TypeDeclarationLine $tc.line) }
        # moved-code filter: an added line that also appears as a removed line is not new code.
        $movedRemoved = New-Object 'System.Collections.Generic.HashSet[string]'
        [void]$movedRemoved.Add('public void Seven(int a, int b, int c, int d, int e, int f, int g)')
        $movedAdded = @(
            [pscustomobject]@{ file = 'src/X.cs'; text = '+    public void Seven(int a, int b, int c, int d, int e, int f, int g)' },
            [pscustomobject]@{ file = 'src/X.cs'; text = '+    public void Fresh(int a)' }
        )
        $movedKept = @(Select-NewAddedLines $movedAdded $movedRemoved)
        Write-SelfTestResult 'moved-line filter keeps only the genuinely new line' 1 $movedKept.Count
        Write-SelfTestResult 'moved-line filter counts the moved line' 1 $script:movedAddedLines
        Write-SelfTestResult 'moved-line filter kept line is Fresh' $true ($movedKept[0].text -like '*Fresh*')
        $sigCases = @(
            @{ line = '+public MapBounds Expand(double meters)'; expect = 1 },
            @{ line = '+    private static void F(int a, Dictionary<int, string> b, (int x, int y) c)'; expect = 3 },
            @{ line = '+    public Foo(int a, int b)'; expect = 2 },
            @{ line = '+    public int Sum(int a, int b) => a + b;'; expect = 2 },
            @{ line = '+    public void None()'; expect = 0 },
            @{ line = '+    private static (int x, int y) Pair(int a, Func<int, int> f)'; expect = 2 },
            @{ line = '+    public void M<T>(T a, IList<T> b) where T : class'; expect = 2 },
            @{ line = '+    public void Seven(int a, int b, int c, int d, int e, int f, int g)'; expect = 7 },
            @{ line = '+    internal Foo(int a, int b, int c, int d, int e, int f, int g = 0) : base(a)'; expect = 7 },
            @{ line = '+        Foo(a, b, c, d, e, f, g);'; expect = $null },
            @{ line = '+    [Fact]'; expect = $null },
            @{ line = '+    var f = (int a, int b, int c, int d, int e, int f, int g) => 0;'; expect = $null },
            @{ line = '+    public int X => Compute(a, b);'; expect = $null },
            @{ line = '+    public Func<int, int> F = x => x;'; expect = $null },
            @{ line = '+    public static void Multi('; expect = $null },
            @{ line = '+    public string Name { get; set; }'; expect = $null },
            @{ line = '+    public void M(string s = "a,b,c,d,e,f,g")'; expect = 1 },
            @{ line = "+    public void N(char c = ',', string t = `"x,y`", int x = 0)"; expect = 3 }
        )
        foreach ($tc in $sigCases) { Write-SelfTestResult "signature-params '$($tc.line)'" $tc.expect (Get-DeclarationParameterCount $tc.line) }
        # analyzer-ratchet: parsing, de-duplication and the baseline comparison on synthetic build output.
        $ratchetBase = [pscustomobject]@{ CA1502 = 2; CA1506 = 0 }
        $w = { param($f, $l, $r) "C:\\x\\$f($l,5): warning $($r): synthetic [C:\\x\\P.csproj]" }
        $ratchetCases = @(
            @{ name = 'two unique CA1502 (one duplicated line) at baseline 2 -> OK'; lines = @((& $w A.cs 10 CA1502), (& $w A.cs 10 CA1502), (& $w B.cs 3 CA1502)); expect = 'True' },
            @{ name = 'three unique CA1502 over baseline 2 -> FAIL'; lines = @((& $w A.cs 10 CA1502), (& $w B.cs 3 CA1502), (& $w C.cs 7 CA1502)); expect = 'False' },
            @{ name = 'unlisted rule CA1505 counts as baseline 0 -> FAIL (CA1502 at 0 < 2 still hints lowering)'; lines = @((& $w A.cs 1 CA1505)); expect = 'False lower' },
            @{ name = 'one CA1502 below baseline 2 -> OK and lowering hint'; lines = @((& $w A.cs 10 CA1502)); expect = 'True lower' }
        )
        foreach ($tc in $ratchetCases) {
            $step = Invoke-AnalyzerRatchet $tc.lines $ratchetBase 6>$null
            $actual = "$($step.ok)"
            if (@($step.summary | Where-Object { $_ -match 'baseline can be lowered' }).Count -gt 0) { $actual += ' lower' }
            Write-SelfTestResult "analyzer-ratchet $($tc.name)" $tc.expect $actual
        }
        $total = $tierCases.Count + 1 + $typeCases.Count + 3 + $sigCases.Count + $ratchetCases.Count
        Write-Host ''
        Write-Host "selftest: $($total - $script:failures)/$total passed"
        if ($script:failures -gt 0) { exit 1 } else { exit 0 }
    }
    'status' {
        $tree = Get-Tree
        $t = Read-Token $tree
        if ($Json) { if ($t) { $t | ConvertTo-Json -Depth 12 } else { '{}' }; exit 0 }
        if (-not $t) { Write-Host "tree $tree : NO token (run -Action check)"; exit 1 }
        Write-Host "tree $tree : $($t.status)  tier $($t.tier)  reviewer $($t.review.reviewer)  iteration $($t.iteration)  created $($t.createdAt)"
        Write-Host "token: $(Get-TokenPath $tree)"
        exit 0
    }
    'check' {
        $c = Get-Classification
        Show-Classification $c
        $existing = Read-Token $c.tree
        if ($existing -and $existing.status -eq 'PASS') {
            Write-Host "verdict: PASS (already verified; token kept)"
            Write-Host "token:   $(Get-TokenPath $c.tree)"
            exit 0
        }
        $secrets = Invoke-SecretScan
        $steps = @([pscustomobject]@{
            step = 'secret-scan'; ok = ($secrets.Count -eq 0); exitCode = $(if ($secrets.Count -eq 0) { 0 } else { 1 }); seconds = 0
            summary = @("$($secrets.Count) hit(s)"); tail = @($secrets | ForEach-Object { "$($_.file): $($_.snippet)" })
        })
        if ($secrets.Count -gt 0) {
            Write-Host "secret-scan -> FAIL: $($secrets.Count) hit(s)"
            foreach ($s in $secrets) { [Console]::Error.WriteLine("  secret? $($s.file): $($s.snippet)") }
        } else { Write-Host 'secret-scan -> OK' }
        if ($c.tier -ne 'T0') {
            $steps += Invoke-SignatureParams $c.code
            # analyzer-ratchet only when .verify.json carries a baseline; it needs --no-incremental so the compiler (and the
            # analyzers) run even for an up-to-date project. TreatWarningsAsErrors stays as Directory.Build.props configures it.
            $ratchet = $cfg.PSObject.Properties.Name -contains 'analyzerBaseline'
            $buildOutput = @()
            foreach ($p in $cfg.build) {
                $buildArgs = @('dotnet', 'build', $p, '--nologo', '-v', 'q'); if ($ratchet) { $buildArgs += '--no-incremental' }
                $steps += Invoke-Native "build $p" $buildArgs
                if ($ratchet) { $buildOutput += @($script:lastNativeOutput) }
            }
            if ($ratchet) { $steps += Invoke-AnalyzerRatchet $buildOutput }
            # dotnet format counts every reported analyzer diagnostic as a failure, fixer or not; the ratcheted rules
            # (kept as warnings on purpose) are therefore excluded here exactly as in .github/workflows/ci.yml.
            $fmtArgs = @('dotnet', 'format', $p, '--verify-no-changes', '--severity', 'warn', '--no-restore')
            if ($cfg.PSObject.Properties.Name -contains 'analyzerBaseline' -and $cfg.analyzerBaseline) {
                $fmtArgs += '--exclude-diagnostics'; $fmtArgs += @($cfg.analyzerBaseline.PSObject.Properties.Name)
            }
            foreach ($p in $cfg.format) { $fmtArgs[2] = $p; $steps += Invoke-Native "format $p" $fmtArgs }
            if (@($c.testProjects).Count -gt 0) { Clear-AppEnvironment }
            foreach ($p in $c.testProjects) { $steps += Invoke-Native "test $p" @('dotnet', 'test', $p, '--nologo', '-v', 'q') }
        }
        $ok = @($steps | Where-Object { -not $_.ok }).Count -eq 0
        $status = if (-not $ok) { 'FAIL' } elseif ($c.tier -eq 'T0') { 'PASS' } else { 'DETERMINISTIC_OK' }
        $diffPath = $null
        if ($c.tier -ne 'T0') { $diffPath = Write-Diff $c.tree }
        $review = $null
        if ($c.tier -eq 'T0') { $review = [ordered]@{ reviewer = 'none'; note = 'T0: docs-only change, no review required' } }
        $token = [ordered]@{
            status = $status; tree = $c.tree; tier = $c.tier; reason = $c.reason; iteration = $Iteration
            createdAt = (Get-Date).ToString('s'); finalizedAt = $(if ($c.tier -eq 'T0') { (Get-Date).ToString('s') } else { $null })
            branch = "$(& git rev-parse --abbrev-ref HEAD)".Trim(); intent = $Intent
            files = $c.files; code = $c.code; docs = $c.docs; changedLines = $c.changedLines
            protectedHits = $c.protectedHits; addsTypes = $c.addsTypes; testProjects = $c.testProjects
            deterministic = [ordered]@{ ok = $ok; steps = $steps }
            review = $review; diffPath = $diffPath
        }
        $path = Save-Token $token
        Write-Host ''
        Write-Host "verdict: $status   tier: $($c.tier)   tree: $($c.tree)"
        Write-Host "token:   $path"
        if ($diffPath) { Write-Host "diff:    $diffPath" }
        if ($status -eq 'DETERMINISTIC_OK') { Write-Host 'next:    run the adversarial review (workflow verify), then: verify.ps1 -Action finalize -Findings <json>' }
        if ($ok) { exit 0 } else { exit 1 }
    }
    'finalize' {
        $tree = Get-Tree
        $t = Read-Token $tree
        if (-not $t) { throw "verify.ps1 finalize: no token for tree $tree - run -Action check first (did the tree change after the review?)" }
        if ($t.status -eq 'PASS') { Write-Host "verdict: PASS (already finalized)"; Write-Host "token:   $(Get-TokenPath $tree)"; exit 0 }
        if (-not $t.deterministic.ok) { throw "verify.ps1 finalize: layer 0 is FAIL for $tree - fix, git add, re-run -Action check" }
        $f = $null
        if ($Findings) {
            if (-not (Test-Path $Findings)) { throw "verify.ps1 finalize: findings file not found: $Findings" }
            $f = Get-Content $Findings -Raw | ConvertFrom-Json
            # Bind the review to THIS tree: a findings file from an earlier tree must never yield a PASS here.
            if (-not $f.tree) { throw "verify.ps1 finalize: findings file has no 'tree' field - it did not come from the verify workflow" }
            if ("$($f.tree)" -ne $tree) { throw "verify.ps1 finalize: findings are for tree $($f.tree) but the staged tree is $tree - re-run the adversarial review on this tree" }
            if (-not $f.tier) { throw "verify.ps1 finalize: findings file has no 'tier' field - it did not come from the verify workflow" }
            if ("$($f.tier)" -ne "$($t.tier)") { throw "verify.ps1 finalize: findings were produced for tier $($f.tier) but the token says $($t.tier) - re-run the review" }
            # Lens coverage by NAME (the workflow records only lenses whose reviewer actually returned a result).
            $required = @('correctness')
            if ("$($t.tier)" -eq 'T2') { $required = @('correctness', 'intent', 'tests', 'rules', 'design') }
            elseif ($t.addsTypes -eq $true) { $required = @('correctness', 'design') }
            foreach ($l in $required) {
                if (@($f.lenses) -notcontains $l) { throw "verify.ps1 finalize: the review is missing lens '$l' (tier $($t.tier), lenses present: $(@($f.lenses) -join ',')) - re-run the review" }
            }
        } elseif ($Reviewer -ne 'human') {
            throw 'verify.ps1 finalize: -Findings <json> is required (only -Reviewer human may finalize without it)'
        }
        $confirmed = @(); if ($f -and $f.confirmed) { $confirmed = @($f.confirmed) }
        $status = if ($confirmed.Count -gt 0) { 'FAIL' } else { 'PASS' }
        $note = if ($f) { "findings: $Findings" } else { 'human review, no findings file' }
        $t | Add-Member -NotePropertyName status -NotePropertyValue $status -Force
        $t | Add-Member -NotePropertyName iteration -NotePropertyValue $Iteration -Force
        $t | Add-Member -NotePropertyName finalizedAt -NotePropertyValue ((Get-Date).ToString('s')) -Force
        if ($Intent) { $t | Add-Member -NotePropertyName intent -NotePropertyValue $Intent -Force }
        $t | Add-Member -NotePropertyName review -NotePropertyValue ([ordered]@{
            reviewer = $Reviewer; note = $note; confirmed = $confirmed.Count
            plausible = $(if ($f) { @($f.plausible).Count } else { 0 }); testGaps = $(if ($f) { @($f.testGaps).Count } else { 0 })
            rejected = $(if ($f) { @($f.rejected).Count } else { 0 }); lenses = $(if ($f) { @($f.lenses) } else { @() })
        }) -Force
        $path = Save-Token $t
        $cardPath = Join-Path $vdir "$tree.md"
        Write-Utf8 $cardPath (New-ReportCard $t $f)
        Write-Host "verdict: $status   tree: $tree   confirmed: $($confirmed.Count)"
        Write-Host "token:   $path"
        Write-Host "card:    $cardPath"
        if ($status -eq 'PASS') { exit 0 } else { exit 1 }
    }
}
