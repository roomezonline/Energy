# ============================================================================
#  archive-seals.ps1
#  ----------------------------------------------------------------------------
#  Downloads the signed anchor archive from the server, verifies it *locally*
#  (independently of the server), and appends a chained entry to a local
#  append-only ledger.
#
#  Why: an anchor stored only in the same database it protects is not evidence.
#  This script produces an off-site artefact whose authenticity can be checked
#  later with the same key, plus a ledger that makes silently dropping an older
#  archive detectable.
#
#  What is verified:
#    1. every anchor line: anchor-v1 payload HMAC with -Key
#    2. the archive manifest: line count, line-set SHA-256, and its HMAC
#    3. the ledger: previous entry hash is carried into the next entry
#
#  Honest limitation: this runs on a machine that holds -Key. If that machine
#  is the database server, an attacker who owns it owns the key too. Run this
#  from a separate machine/account for a real seal.
#
#  Usage:
#    powershell -File scripts/archive-seals.ps1 `
#      -BaseUrl http://127.0.0.1:5204 -Username <user> -Password <pass> `
#      -Key <Integrity:AnchorSigningKey> -OutDir <folder>
#
#  Exit codes: 0 = verified and archived, 1 = verification failed, 2 = usage/IO
# ============================================================================

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $BaseUrl,
    [Parameter(Mandatory = $true)] [string] $Username,
    [Parameter(Mandatory = $true)] [string] $Password,
    [Parameter(Mandatory = $true)] [string] $Key,
    [string] $OutDir = '.\archive',
    [string] $Ledger = ''
)

$ErrorActionPreference = 'Stop'

function HmacHex([string] $payload, [string] $key) {
    $hmac = New-Object System.Security.Cryptography.HMACSHA256
    $hmac.Key = [Text.Encoding]::UTF8.GetBytes($key)
    $bytes = $hmac.ComputeHash([Text.Encoding]::UTF8.GetBytes($payload))
    return ([BitConverter]::ToString($bytes) -replace '-', '')
}

function Sha256Hex([string] $text) {
    $sha = [Security.Cryptography.SHA256]::Create()
    $bytes = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($text))
    return ([BitConverter]::ToString($bytes) -replace '-', '')
}

function Fail([string] $message) {
    Write-Host "FAILED: $message" -ForegroundColor Red
    exit 1
}

try {
    $login = Invoke-RestMethod -Method Post -Uri "$BaseUrl/api/v2/auth/login" `
        -ContentType 'application/json' `
        -Body (@{ username = $Username; password = $Password } | ConvertTo-Json)

    if (-not $login.token) { Fail 'login returned no token' }
    $headers = @{ Authorization = "Bearer $($login.token)" }

    if (-not (Test-Path $OutDir)) { New-Item -ItemType Directory -Path $OutDir | Out-Null }

    $stamp = (Get-Date).ToUniversalTime().ToString('yyyyMMdd-HHmmss')
    $fileName = "energy-anchors-archive-$stamp.txt"
    $filePath = Join-Path (Resolve-Path $OutDir) $fileName
    $tempPath = [IO.Path]::GetTempFileName()

    Invoke-WebRequest -UseBasicParsing "$BaseUrl/api/v2/admin/energy/anchors/archive" `
        -Headers $headers -OutFile $tempPath

    $text = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($tempPath))
    Remove-Item $tempPath -ErrorAction SilentlyContinue

    $allLines = $text -split "`n" | ForEach-Object { $_.TrimEnd("`r") } | Where-Object { $_.Length -gt 0 }

    $anchorLines = @($allLines | Where-Object { -not $_.StartsWith('#') })
    $manifestLine = @($allLines | Where-Object { $_.StartsWith('# archive-v1|') })

    if ($manifestLine.Count -ne 1) { Fail "expected exactly one manifest line, found $($manifestLine.Count)" }
    if ($anchorLines.Count -eq 0) { Fail 'archive contains no anchor lines' }

    # ---- 1) every anchor line must verify with the key ----
    $devices = @{}
    foreach ($line in $anchorLines) {
        $p = $line.Split('|')
        if ($p.Count -ne 7) { Fail "malformed anchor line: $line" }
        if ($p[0] -ne 'anchor-v1') { Fail "unknown anchor format: $($p[0])" }

        $payload = ($p[0..5] -join '|')
        $expected = HmacHex $payload $Key
        if ($expected -ne $p[6].ToUpperInvariant()) {
            Fail "anchor signature mismatch for device $($p[1])"
        }
        $devices[$p[1]] = $true
    }

    # ---- 2) the manifest must seal exactly these lines ----
    $m = ($manifestLine[0]).Split('|')
    # expected: "# archive-v1" | devices | lines | sha256 | createdTicks | hmac
    if ($m.Count -ne 6) { Fail 'malformed manifest line' }

    $declaredDevices = [int]$m[1]
    $declaredLines = [int]$m[2]
    $declaredHash = $m[3]
    $createdTicks = $m[4]
    $declaredSig = $m[5]

    if ($declaredLines -ne $anchorLines.Count) {
        Fail "manifest says $declaredLines line(s), file has $($anchorLines.Count)"
    }
    if ($declaredDevices -ne $devices.Count) {
        Fail "manifest says $declaredDevices device(s), file has $($devices.Count)"
    }

    $actualHash = Sha256Hex (($anchorLines -join "`n") + "`n")
    if ($actualHash -ne $declaredHash.ToUpperInvariant()) {
        Fail 'line-set hash does not match the manifest (file was edited)'
    }

    $manifestPayload = "archive-v1|$declaredDevices|$declaredLines|$($declaredHash.ToUpperInvariant())|$createdTicks"
    if ((HmacHex $manifestPayload $Key) -ne $declaredSig.ToUpperInvariant()) {
        Fail 'manifest signature mismatch (wrong key or edited manifest)'
    }

    [IO.File]::WriteAllText($filePath, $text, (New-Object Text.UTF8Encoding($false)))

    # ---- 3) append a chained ledger entry ----
    if ([string]::IsNullOrWhiteSpace($Ledger)) { $Ledger = Join-Path $OutDir 'archive-ledger.jsonl' }

    $previous = '-'
    if (Test-Path $Ledger) {
        $last = Get-Content $Ledger -Tail 1
        if ($last) { $previous = ($last | ConvertFrom-Json).entryHash }
    }

    $archivedAt = (Get-Date).ToUniversalTime().ToString('o')
    $canonical = "$archivedAt|$fileName|$declaredDevices|$declaredLines|$actualHash|$previous"
    $entryHash = Sha256Hex $canonical

    $entry = [ordered]@{
        archivedAtUtc   = $archivedAt
        file            = $fileName
        devices         = $declaredDevices
        lines           = $declaredLines
        linesSha256     = $actualHash
        manifestSig     = $declaredSig.ToUpperInvariant()
        previousEntryHash = $previous
        entryHash       = $entryHash
    } | ConvertTo-Json -Compress

    Add-Content -Path $Ledger -Value $entry -Encoding UTF8

    Write-Host "OK: $($anchorLines.Count) anchor line(s) from $($devices.Count) device(s) verified" -ForegroundColor Green
    Write-Host "    file:   $filePath"
    Write-Host "    ledger: $Ledger (entry $($entryHash.Substring(0, 12))...)"
    exit 0
}
catch {
    Fail $_.Exception.Message
}
