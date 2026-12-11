#Requires -Version 5.1
<#
.SYNOPSIS
    Skiff M0 (Task 4 / M0-2+4 prep): build and optionally launch the mpv
    hand-off command for a Bilibili DASH video+audio pair.

.DESCRIPTION
    This helper is used ONLY during the user-coordinated live M0 verification.
    It does not fetch playinfo, decrypt anything, or obtain cookies by itself:
    the operator copies the signed DASH URLs and the raw cookie string from the
    WebView2 DevTools session.

    Provenance (recorded by the controller on 2026-12-10/11, verified):
      * mpv v0.42.0-269-gafd386480, built 2026-12-10 00:31:08
      * FFmpeg N-129782-ga08586ab6
      * Source: shinchiro/mpv-winbuild-cmake release 20261210
        https://github.com/shinchiro/mpv-winbuild-cmake/releases/download/20261210/mpv-x86_64-20261210-git-afd386480c.7z
        sha256 f91b579ecbbf620c7dcd4de100e5a79589fb5ea224e9d2e95c78c792d5eea63a (verified)
      * mpv-dev package sha256 9f7cb0c52e4e1297aa5ab2e33fe59273b81646a8d93b9361042d8d4c875d3af5 (verified)
        libmpv-2.dll for M2: <workspace>/tmp/mpv/dev/libmpv-2.dll (GPL build;
        personal use is acceptable, LGPL was preferred but is not published
        by this builder -- revisit in M2 planning).
      * Runnable mpv follows the R10 test-directory convention:
        D:\deepseek_use\test\mpv\mpv.exe
        NEVER run binaries from inside the workspace: the process sandbox
        breaks GUI/media processes there. Archives stay in <workspace>/tmp/mpv/
        and are not committed.

    Environment facts (design doc 5.2.2 and 3.1):
      * System proxy is a Clash-family helper at 127.0.0.1:7897. It may be up
        or down; this script supports both paths, and the live session decides
        the default after A/B testing.
      * mpv/FFmpeg do NOT read the Windows system proxy. For https, proxying
        requires HTTP_PROXY/HTTPS_PROXY environment variables; mpv
        --http-proxy has no effect on https. -ProxyMode FollowSystem sets
        those variables for the mpv child only and restores the session
        values afterwards; -ProxyMode Direct removes them for the child.
      * The machine has a MuMu virtual display adapter next to the physical
        NVIDIA RTX 4070 Laptop GPU. Use -D3D11Adapter to pin the adapter
        (`mpv.exe --no-config --d3d11-adapter=help` lists names/indexes).
        On this machine that listing currently shows adapters 0/1 =
        NVIDIA GeForce RTX 4070 Laptop GPU and 2 = Microsoft Basic Render
        Driver. Adapter verification belongs to the live session: inspect the
        mpv log / help listing, not this helper.

    Cookie cleaning (design doc 5.2.2):
      --http-header-fields is a comma-separated string-list option. mpv 0.42
      DOES support backslash-escaping the list separator inside a single
      value (verified for this build with a Lua
      get_property_native("http-header-fields") probe: one --http-header-
      fields argument with '\,', including the WebView2 UA's mandatory
      "(KHTML, like Gecko)" comma, parses back into exactly three header
      values). This script therefore keeps the one-argument brief form and
      escapes commas inside header values as '\,'.

      Cookie values are still cleaned rather than escaped, because mpv's
      list escaping is easy to get wrong and these cookies are not needed for
      playback. Raw cookie pairs are split on ';' and trimmed; any pair whose
      value contains a comma, a backslash, or looks like JSON (starts with
      { or [, contains a double quote, or is percent-encoded JSON such as
      %7B...%22) is DROPPED and logged by name. CR/LF are stripped from all
      header values (header-injection guard). Everything else keeps its
      original order. The minimal required cookie set is determined
      empirically in the live session, so no hard-coded keep-list is used
      beyond dropping dangerous values.

    The constructed command line is printed for the validation report.
    Cookies and signed URLs are credentials: redact them before pasting any
    output into docs/. The tee log written by -LogFile intentionally contains
    no credential values (only metadata plus raw mpv output).

    Usage notes for the live session (this machine currently has only Windows
    PowerShell 5.1 on PATH; the pwsh examples below apply unchanged):
      * Prefer invoking the helper in-session so the literal cookie string is
        passed through untouched:
            Set-ExecutionPolicy -Scope Process Bypass
            & .\scripts\m0\mpv-handoff.ps1 -VideoUrl ... -Cookie '...'
      * `powershell.exe -File ...` re-parses quotes on its own command line
        and can mangle a raw cookie that contains double quotes. The cleaning
        rules still drop JSON-valued cookies, but in-session invocation is
        safer for exact cookie fidelity.
      * The mpv exit code is printed in the summary; the helper never calls
        `exit`, so an interactive session is not terminated (the script
        itself returns 0 unless it throws).

.PARAMETER VideoUrl
    Signed video stream URL (data.dash.video[] highest qn candidate).

.PARAMETER AudioUrl
    Signed audio stream URL (data.dash.audio[] highest quality candidate).

.PARAMETER Cookie
    Raw cookie string copied from DevTools (Application -> Cookies), including
    HttpOnly SESSDATA. Cleaned as described above.

.PARAMETER UserAgent
    Actual WebView2 User-Agent string. Real WebView2 UAs contain a comma
    ("... (KHTML, like Gecko) ..."); the helper escapes it as '\,' so mpv
    still parses the three header fields correctly. Backslashes are rejected
    (they would confuse mpv's list escaping and real UAs do not contain them).

.PARAMETER MpvPath
    Runnable mpv executable. Default D:\deepseek_use\test\mpv\mpv.exe (R10).

.PARAMETER ProxyMode
    Direct (default): no proxy environment variables for the mpv child.
    FollowSystem: HTTP_PROXY/HTTPS_PROXY = -ProxyAddress for the mpv child.

.PARAMETER ProxyAddress
    Proxy URL used by -ProxyMode FollowSystem. Default http://127.0.0.1:7897.

.PARAMETER LogFile
    Optional tee target for raw mpv output, e.g. to evidence
    "Using hardware decoding (d3d11va)". Overwritten on each run so the
    evidence always belongs to the current invocation.

.PARAMETER DryRun
    Print the constructed command line and metadata, but do not start mpv.

.PARAMETER D3D11Adapter
    Optional --d3d11-adapter value (name substring or index) used to keep mpv
    on the physical GPU. Empty = mpv auto-selection.

.EXAMPLE
    pwsh -File scripts/m0/mpv-handoff.ps1 `
        -VideoUrl 'https://upos-sz-mirror.../video.m4s?deadline=...' `
        -AudioUrl 'https://upos-sz-mirror.../audio.m4s?deadline=...' `
        -Cookie 'SESSDATA=...; buvid3=...; b_nut=...; DedeUserID=...; bili_jct=...' `
        -UserAgent 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) ... Edg/...' `
        -ProxyMode Direct `
        -LogFile 'D:\deepseek_use\test\mpv\m0-direct.log'

.EXAMPLE
    # Command-only sanity check; no mpv process is started.
    pwsh -File scripts/m0/mpv-handoff.ps1 `
        -VideoUrl 'https://example.invalid/video.m4s' `
        -AudioUrl 'https://example.invalid/audio.m4s' `
        -Cookie 'SESSDATA=dummy; bmg_af_sc={"a":1,"b":2}' `
        -UserAgent 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) Test/1.0' `
        -DryRun
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $VideoUrl,

    [Parameter(Mandatory = $true)]
    [string] $AudioUrl,

    [string] $Cookie = '',

    [string] $UserAgent = '',

    [string] $MpvPath = 'D:\deepseek_use\test\mpv\mpv.exe',

    [ValidateSet('Direct', 'FollowSystem')]
    [string] $ProxyMode = 'Direct',

    [string] $ProxyAddress = 'http://127.0.0.1:7897',

    [string] $LogFile = '',

    [switch] $DryRun,

    [string] $D3D11Adapter = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Baseline mpv arguments, verbatim from the design doc 5.2.2 / task brief.
$BaselineMpvArgs = @(
    '--no-config'
    '--hwdec=d3d11va'
    '--vo=gpu'
    '--gpu-context=d3d11'
    '--cache=yes'
    '--demuxer-max-bytes=96MiB'
    '--demuxer-max-back-bytes=32MiB'
)

# Windows environment variables are case-insensitive, so upper/lower-case
# spellings address the same variable. Both are kept here to document the
# Windows (HTTP_PROXY) and ffmpeg (http_proxy) expectations.
$ProxyVariableNames = @('HTTP_PROXY', 'HTTPS_PROXY', 'http_proxy', 'https_proxy')

function Format-PwshArgument {
    <#
        Renders one native argument as a copy-pasteable PowerShell token.
        The script itself launches mpv through the call operator with an
        argument array, so this function only affects the printed command.
    #>
    param([Parameter(Mandatory = $true)][string] $Value)

    if ($Value -match '^[A-Za-z0-9_./:=@%+-]+$') {
        return $Value
    }
    return "'" + $Value.Replace("'", "''") + "'"
}

function Remove-HeaderNewlines {
    param([Parameter(Mandatory = $true)][AllowEmptyString()][string] $Value)
    return [regex]::Replace($Value, '[\r\n]', '')
}

function ConvertTo-MpvListValue {
    <#
        Escapes one --http-header-fields item for mpv's string-list "-set"
        syntax. mpv 0.42 treats '\,' as a literal comma inside a value; a
        plain comma separates list items. Backslashes are NOT escaped by mpv
        (a '\\' input stays two characters), so they are left untouched and
        header values containing them are rejected/dropped earlier.
    #>
    param([Parameter(Mandatory = $true)][string] $Value)
    return $Value.Replace(',', '\,')
}

function Split-MpvListValue {
    <#
        Mirrors the mpv 0.42 list parser for the escape form used above:
        '\,' is a literal comma, any other backslash is kept as-is, and an
        unescaped ',' separates items. Used purely as a round-trip self-check
        so a malformed header value never reaches mpv.
    #>
    param([Parameter(Mandatory = $true)][string] $Value)

    $items = New-Object 'System.Collections.Generic.List[string]'
    $current = New-Object System.Text.StringBuilder

    for ($index = 0; $index -lt $Value.Length; $index++) {
        $character = $Value[$index]
        if ($character -eq '\' -and ($index + 1) -lt $Value.Length -and $Value[$index + 1] -eq ',') {
            [void]$current.Append(',')
            $index++
            continue
        }
        if ($character -eq ',') {
            $items.Add($current.ToString())
            [void]$current.Clear()
            continue
        }
        [void]$current.Append($character)
    }

    $items.Add($current.ToString())
    return $items
}

function Get-CleanedCookie {
    <#
        Splits the raw DevTools cookie string and drops pairs that would
        corrupt the comma-separated --http-header-fields argument.
    #>
    param([AllowEmptyString()][string] $RawCookie)

    $kept = New-Object 'System.Collections.Generic.List[string]'
    $dropped = New-Object 'System.Collections.Generic.List[object]'

    if ([string]::IsNullOrWhiteSpace($RawCookie)) {
        return [pscustomobject]@{ Kept = $kept; Dropped = $dropped }
    }

    foreach ($rawPair in ($RawCookie -split ';')) {
        $pair = $rawPair.Trim()
        if ($pair.Length -eq 0) {
            continue
        }

        $equalsIndex = $pair.IndexOf('=')
        if ($equalsIndex -lt 1) {
            $dropped.Add([pscustomobject]@{
                Name   = $pair
                Reason = 'malformed (no name=value)'
            })
            continue
        }

        $name = (Remove-HeaderNewlines $pair.Substring(0, $equalsIndex)).Trim()
        $value = (Remove-HeaderNewlines $pair.Substring($equalsIndex + 1)).Trim()

        if ($name.Length -eq 0) {
            $dropped.Add([pscustomobject]@{
                Name   = $pair
                Reason = 'malformed (empty name)'
            })
            continue
        }
        if ($name.Contains(',')) {
            $dropped.Add([pscustomobject]@{
                Name   = $name
                Reason = 'comma in name (would shred --http-header-fields)'
            })
            continue
        }
        if ($name.Contains('\')) {
            $dropped.Add([pscustomobject]@{
                Name   = $name
                Reason = 'backslash in name (ambiguous under mpv list escaping)'
            })
            continue
        }
        if ($value.Contains(',')) {
            $dropped.Add([pscustomobject]@{
                Name   = $name
                Reason = 'comma in value (not needed for playback; mpv list escaping is avoided here)'
            })
            continue
        }
        if ($value.Contains('\')) {
            $dropped.Add([pscustomobject]@{
                Name   = $name
                Reason = 'backslash in value (ambiguous under mpv list escaping)'
            })
            continue
        }
        # JSON-looking values (e.g. bmg_af_sc) are not needed for playback and
        # often contain quotes/encoded JSON that break the header list.
        if ($value -match '^[\[\{]' -or $value -match '%7[bB]|%5[bB]|%22|"') {
            $dropped.Add([pscustomobject]@{
                Name   = $name
                Reason = 'JSON-like value'
            })
            continue
        }

        $kept.Add($name + '=' + $value)
    }

    return [pscustomobject]@{ Kept = $kept; Dropped = $dropped }
}

# --- Input validation -------------------------------------------------------

$videoUrl = $VideoUrl.Trim()
$audioUrl = $AudioUrl.Trim()
$userAgent = (Remove-HeaderNewlines $UserAgent).Trim()
$mpvPath = $MpvPath.Trim()
$proxyAddress = $ProxyAddress.Trim()
$d3d11Adapter = $D3D11Adapter.Trim()

if ($videoUrl -match '[\r\n]') {
    throw 'VideoUrl contains CR/LF; refusing to build a header-injection-prone command.'
}
if ($audioUrl -match '[\r\n]') {
    throw 'AudioUrl contains CR/LF; refusing to build a header-injection-prone command.'
}
if ($userAgent.Contains('\')) {
    throw 'UserAgent contains a backslash, which is ambiguous in mpv list escaping (real WebView2 UAs do not contain one).'
}
if ($audioUrl.Contains(',')) {
    Write-Warning 'AudioUrl contains a comma. --audio-file is a list option; mpv may split the URL. Verify the URL from DevTools.'
}
if ($ProxyMode -eq 'FollowSystem' -and $proxyAddress -notmatch '^https?://') {
    throw ("ProxyAddress must be an http:// or https:// URL when -ProxyMode FollowSystem (got '{0}')." -f $proxyAddress)
}

$cookieInfo = Get-CleanedCookie -RawCookie $Cookie

# --- Header assembly (exact order required by the brief) --------------------

$headerFields = New-Object 'System.Collections.Generic.List[string]'
$headerFields.Add('Referer: https://www.bilibili.com')
if ($userAgent.Length -gt 0) {
    $headerFields.Add('User-Agent: ' + $userAgent)
}
else {
    Write-Warning 'No -UserAgent supplied; the User-Agent header is omitted and mpv will use its own UA (CDN may answer 403).'
}
if ($cookieInfo.Kept.Count -gt 0) {
    $headerFields.Add('Cookie: ' + ($cookieInfo.Kept -join '; '))
}
else {
    Write-Warning 'No cookie pairs survived cleaning (or -Cookie was empty); Bilibili CDN will likely answer 403.'
}

# Escape literal commas inside each field value (the WebView2 UA contains
# one: "... (KHTML, like Gecko) ...") so the header string still arrives as
# ONE --http-header-fields argument and mpv recovers exactly three values.
$escapedHeaderFields = New-Object 'System.Collections.Generic.List[string]'
foreach ($headerField in $headerFields) {
    if ($headerField -match '[\r\n]') {
        throw 'Internal error: constructed header field contains CR/LF.'
    }
    $escapedHeaderFields.Add((ConvertTo-MpvListValue $headerField))
}
$headerValue = $escapedHeaderFields -join ','
$expectedCommas = $headerFields.Count - 1

# Round-trip self-check: the local parser mirrors mpv's, so the escaped
# header must parse back into the exact original field values. A mismatch
# means a comma/backslash would be shredded by mpv's list parser.
$parsedHeaderFields = @(Split-MpvListValue $headerValue)
if ($parsedHeaderFields.Count -ne $headerFields.Count) {
    throw ("Header self-check failed: expected {0} field(s) after mpv-style parsing, got {1}." -f $headerFields.Count, $parsedHeaderFields.Count)
}
for ($fieldIndex = 0; $fieldIndex -lt $headerFields.Count; $fieldIndex++) {
    if ($parsedHeaderFields[$fieldIndex] -ne $headerFields[$fieldIndex]) {
        throw ("Header self-check failed: field {0} changed after mpv-style parsing. Expected '{1}', got '{2}'." -f ($fieldIndex + 1), $headerFields[$fieldIndex], $parsedHeaderFields[$fieldIndex])
    }
}

# --- Argument construction --------------------------------------------------

$mpvArgs = New-Object 'System.Collections.Generic.List[string]'
foreach ($baselineArg in $BaselineMpvArgs) {
    $mpvArgs.Add($baselineArg)
}
if ($d3d11Adapter.Length -gt 0) {
    $mpvArgs.Add('--d3d11-adapter=' + $d3d11Adapter)
}
$mpvArgs.Add('--http-header-fields=' + $headerValue)
$mpvArgs.Add($videoUrl)
$mpvArgs.Add('--audio-file=' + $audioUrl)

$keptNames = @($cookieInfo.Kept | ForEach-Object { ($_ -split '=', 2)[0] }) -join ', '
$droppedNames = @($cookieInfo.Dropped | ForEach-Object { $_.Name }) -join ', '
if ($keptNames.Length -eq 0) {
    $keptNames = '(none)'
}
if ($droppedNames.Length -eq 0) {
    $droppedNames = '(none)'
}

$adapterLabel = if ($d3d11Adapter.Length -gt 0) { $d3d11Adapter } else { '(auto; use -D3D11Adapter to pin the NVIDIA GPU)' }
$proxyPlan = if ($ProxyMode -eq 'FollowSystem') {
    'HTTP_PROXY/HTTPS_PROXY=' + $proxyAddress + ' for the mpv child; session values restored after exit'
}
else {
    'HTTP_PROXY/HTTPS_PROXY unset for the mpv child; session values restored after exit'
}

$mpvExists = Test-Path -LiteralPath $mpvPath -PathType Leaf
$commandLine = '& ' + (Format-PwshArgument $mpvPath) + ' ' + (($mpvArgs | ForEach-Object { Format-PwshArgument $_ }) -join ' ')

# --- Report ----------------------------------------------------------------

Write-Host ''
Write-Host '===== Skiff M0 mpv hand-off ====='
Write-Host ('mpv path        : ' + $mpvPath)
Write-Host ('mpv present     : ' + $mpvExists)
Write-Host ('proxy mode      : ' + $ProxyMode)
Write-Host ('proxy env plan  : ' + $proxyPlan)
Write-Host ('d3d11 adapter   : ' + $adapterLabel)
Write-Host ('cookie pairs    : ' + $cookieInfo.Kept.Count + ' kept, ' + $cookieInfo.Dropped.Count + ' dropped')
Write-Host ('kept names      : ' + $keptNames)
Write-Host ('dropped names   : ' + $droppedNames)
foreach ($droppedCookie in $cookieInfo.Dropped) {
    Write-Host ('  dropped cookie: ' + $droppedCookie.Name + ' [' + $droppedCookie.Reason + ']')
}
Write-Host ('header fields   : ' + $headerFields.Count + ' (mpv list separators: ' + $expectedCommas + '; commas inside values escaped as "\,"; CR/LF-free)')
Write-Host ''
Write-Host 'Constructed command line (PowerShell, header kept as one argument):'
Write-Host $commandLine
Write-Host ''
Write-Host 'Note: literal commas inside header values appear as "\," because mpv 0.42'
Write-Host '      parses --http-header-fields as a comma-separated list; mpv restores'
Write-Host '      the literal comma (the WebView2 UA always contains one).'
Write-Host ''
Write-Host 'SECURITY: the line above contains signed URLs and cookie values. Redact them before pasting into docs/.'

if ($DryRun) {
    Write-Host ''
    Write-Host 'DryRun: mpv was NOT started.'
    return
}

if (-not $mpvExists) {
    throw ("mpv executable not found at '{0}'. Copy the mpv build to the R10 test directory first; do not run it from inside the workspace." -f $mpvPath)
}

# --- Launch (proxy env for the child only, restored in finally) -------------

$logPath = $null
if (-not [string]::IsNullOrWhiteSpace($LogFile)) {
    $logCandidate = $LogFile.Trim()
    if (-not [System.IO.Path]::IsPathRooted($logCandidate)) {
        $logCandidate = Join-Path (Get-Location).Path $logCandidate
    }
    $logPath = [System.IO.Path]::GetFullPath($logCandidate)
    $logDirectory = [System.IO.Path]::GetDirectoryName($logPath)
    if (-not [string]::IsNullOrWhiteSpace($logDirectory) -and -not (Test-Path -LiteralPath $logDirectory)) {
        New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
    }
}

$savedProxyValues = @{}
foreach ($proxyVariableName in $ProxyVariableNames) {
    $savedProxyValues[$proxyVariableName] = [Environment]::GetEnvironmentVariable($proxyVariableName, 'Process')
}

$exitCode = 0
$logWriter = $null
$previousErrorActionPreference = $ErrorActionPreference

try {
    foreach ($proxyVariableName in $ProxyVariableNames) {
        if ($ProxyMode -eq 'FollowSystem') {
            [Environment]::SetEnvironmentVariable($proxyVariableName, $proxyAddress, 'Process')
        }
        else {
            [Environment]::SetEnvironmentVariable($proxyVariableName, $null, 'Process')
        }
    }

    if ($null -ne $logPath) {
        $logWriter = New-Object System.IO.StreamWriter($logPath, $false, (New-Object System.Text.UTF8Encoding($false)))
        $logWriter.AutoFlush = $true
        $logWriter.WriteLine(('=== Skiff M0 mpv hand-off {0} ===' -f (Get-Date -Format 'o')))
        $logWriter.WriteLine('mpv: ' + $mpvPath)
        $logWriter.WriteLine('proxy mode: ' + $ProxyMode)
        if ($ProxyMode -eq 'FollowSystem') {
            $logWriter.WriteLine('proxy address: ' + $proxyAddress)
        }
        $logWriter.WriteLine('d3d11 adapter: ' + $adapterLabel)
        $logWriter.WriteLine('cookie pairs kept (names only): ' + $keptNames)
        $logWriter.WriteLine('cookie pairs dropped (names only): ' + $droppedNames)
        $logWriter.WriteLine('note: signed URLs and cookie values are intentionally not written to this log.')
        $logWriter.WriteLine('--- mpv output ---')
    }

    # Windows PowerShell 5.1 surfaces native stderr as ErrorRecords and, with
    # EAP=Stop, aborts on the first stderr line. mpv logs to stderr, so the
    # launch always goes through this relaxed, line-normalizing pipeline
    # (console only, or console + -LogFile); EAP is restored in finally.
    $ErrorActionPreference = 'Continue'
    & $mpvPath @mpvArgs 2>&1 | ForEach-Object {
        if ($_ -is [System.Management.Automation.ErrorRecord]) {
            $line = $_.Exception.Message
        }
        else {
            $line = [string]$_
        }
        Write-Host $line
        if ($null -ne $logWriter) {
            $logWriter.WriteLine($line)
        }
    }
    $exitCode = $LASTEXITCODE
}
finally {
    $ErrorActionPreference = $previousErrorActionPreference
    if ($null -ne $logWriter) {
        $logWriter.Dispose()
    }
    foreach ($proxyVariableName in $ProxyVariableNames) {
        [Environment]::SetEnvironmentVariable($proxyVariableName, $savedProxyValues[$proxyVariableName], 'Process')
    }
}

# --- Post-run summary -------------------------------------------------------

Write-Host ''
Write-Host ('mpv exit code   : ' + $exitCode)
if ($null -ne $logPath) {
    Write-Host ('log file        : ' + $logPath)
    $hardwareDecodeLine = Select-String -LiteralPath $logPath -Pattern 'Using hardware decoding' -SimpleMatch -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -ne $hardwareDecodeLine) {
        Write-Host ('evidence        : ' + $hardwareDecodeLine.Line.Trim())
    }
    else {
        Write-Warning 'No "Using hardware decoding" line found in the log. Check the stream URL/cookie and that the log captured mpv output.'
    }
}
