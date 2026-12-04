#Requires -Version 7.0
<#
.SYNOPSIS
    Checks that CODEMAP.md (and AGENTS.md) still match the repository.

.DESCRIPTION
    - Every tracked code file under src/ is listed in CODEMAP.md.
    - Every repo path mentioned in CODEMAP.md or AGENTS.md (in backticks or as a relative link) exists.
    Exits 1 and lists the problems otherwise. Run from anywhere inside the repo.
    CI runs it on changes to src/ (.github/workflows/codemap.yml); .githooks/pre-commit runs it locally.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = (git -C $PSScriptRoot rev-parse --show-toplevel).Trim()
Push-Location $root
try {
    $tracked = @(git ls-files --cached --others --exclude-standard)
    $topLevel = $tracked | ForEach-Object { ($_ -split '/')[0] } | Sort-Object -Unique
    $codeFiles = $tracked | Where-Object { $_ -match '^src/' -and $_ -match '\.(cs|csproj)$' -and (Test-Path -LiteralPath $_) }
    $map = Get-Content CODEMAP.md -Raw
    $problems = [System.Collections.Generic.List[string]]::new()

    foreach ($f in $codeFiles) {
        if (-not $map.Contains("``$f``")) { $problems.Add("CODEMAP.md: '$f' is not mapped; add it to the components table.") }
    }

    foreach ($doc in 'CODEMAP.md', 'AGENTS.md') {
        $text = Get-Content $doc -Raw
        $refs = @([regex]::Matches($text, '`([^`\s]+)`') | ForEach-Object { $_.Groups[1].Value }) +
            @([regex]::Matches($text, '\]\(([^)\s:]+)\)') | ForEach-Object { ($_.Groups[1].Value -split '#')[0] })
        foreach ($ref in $refs | Where-Object { $_ } | Sort-Object -Unique) {
            $first = ($ref -split '/')[0]
            $isPath = $ref.Contains('/') -and $first -in $topLevel
            if ($isPath -and $ref -notmatch '[*{}]' -and -not (Test-Path -LiteralPath $ref)) {
                $problems.Add("${doc}: '$ref' does not exist.")
            }
        }
    }

    if ($problems.Count) {
        foreach ($p in $problems) {
            if ($env:GITHUB_ACTIONS) { Write-Host "::error::$p" } else { Write-Host "✖ $p" -ForegroundColor Red }
        }
        exit 1
    }
    Write-Host "✔ Code map is current ($(@($codeFiles).Count) code files mapped)." -ForegroundColor Green
}
finally { Pop-Location }
