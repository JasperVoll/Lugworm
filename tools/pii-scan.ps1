# Lugworm PII / debug scan, shared by tools/release.ps1 (every staged file and archive,
# the source export) and tools/publish-source.ps1 (the public site/ before an import).
# Dot-source it; the caller defines Fail([string]$msg), which must stop the script.
# tests/tooling/test_pii_scan.py runs this file on crafted probes.

# Literal terms (escaped): private identifiers that must never ship. The author's name
# is deliberate attribution (README, CITATION, LICENSE) and is not a term.
$scanTerms = @('cjv' + '4306', '01_' + 'IDAC', 'Programming\\' + 'IAMLabSlicer', 'Programming\\' + 'Lugworm',
               'awj' + '19', 'Next' + 'cloud', 'collaborating.' + 'tuhh.de', 'tu-' + 'harburg', 'h5a-' + 'nbk-185')
# Regex patterns (not escaped): user-profile paths in any spelling (C:\Users, C:\\Users in
# JSON, C:/Users, and the Git Bash, WSL and macOS spellings, which count only with a user
# name behind them on the same line), private LAN addresses and mDNS names. The 10/8 class
# is left out: four-part version numbers such as 10.0.26200.0 would match it.
$scanPatterns = @('[A-Za-z]:[\\/]+Users[\\/]',
                  '/(mnt/[a-z]/|[a-z]/)?Users/[^/\r\n]+/',
                  '\b192\.168\.\d{1,3}\.\d{1,3}\b',
                  '\b172\.(1[6-9]|2\d|3[01])\.\d{1,3}\.\d{1,3}\b',
                  '(?-i)\b[\w-]+\.local\b')
$debugTerms = @('\bin\' + 'Debug\', '/bin/' + 'Debug/')
# Allowed: attribution, and the placeholder hosts used by the docs, tooltips and tests
# (192.168.1.14 in the recorded console clip is a placeholder as well, owner decision 2026-09-23).
$allowTerms = @('Jasper Vollmert - IDAC', 'Copyright (c) 2026 Jasper Vollmert', 'jasper.vollmert@tuhh.de',
                '192.168.1.42', '192.168.1.50', '192.168.1.77', '192.168.1.10', '192.168.1.14', '192.168.1.1',
                'printer.local')
# Whole tokens only: a plain substring removal cut an allowed address out of a longer
# one (its last octet survived) and an allowed host name out of a longer .local name,
# hiding real hosts from the patterns below (tests/tooling/test_pii_scan.py).
$allowRegexes = @($allowTerms | ForEach-Object { [regex]('(?<![\w.-])' + [regex]::Escape($_) + '(?![\w-]|\.\w)') })
function Test-Bytes([byte[]]$bytes, [string]$name, [switch]$TextDoc) {
    # UTF-16 is decoded from offset 0 and 1: a string after an odd-length prefix (a .NET
    # #US heap entry starts with a length byte) is unreadable at the other alignment.
    $texts = @([Text.Encoding]::GetEncoding(28591).GetString($bytes))
    foreach ($enc in @([Text.Encoding]::Unicode, [Text.Encoding]::BigEndianUnicode)) {
        $texts += $enc.GetString($bytes)
        if ($bytes.Length -gt 1) { $texts += $enc.GetString($bytes, 1, $bytes.Length - 1) }
    }
    foreach ($text in $texts) {
        foreach ($allow in $allowRegexes) { $text = $allow.Replace($text, '') }
        foreach ($term in $scanTerms) {
            if ($text -match [regex]::Escape($term).Replace('\\\\', '\\')) {
                Fail "PII scan hit '$term' in $name"
            }
        }
        foreach ($pattern in $scanPatterns) {
            if ($text -match $pattern) {
                Fail "PII pattern '$pattern' matched '$($Matches[0])' in $name"
            }
        }
        # Debug-path markers catch build output; a Markdown page of the source export may
        # legitimately describe the bin\Debug folder (RUNNING_IN_VS.md), so text docs skip it.
        if (-not $TextDoc) {
            foreach ($term in $debugTerms) {
                if ($text.IndexOf($term, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
                    Fail "Debug artifact marker '$term' in $name"
                }
            }
        }
    }
    # A ZIP container (.xlsx, .yak, a nested zip) deflates its entries, so the raw bytes
    # above hide an Office lastModifiedBy or a saved user path: open it and scan every
    # entry the same way. A file that claims to be a ZIP but cannot be opened fails closed.
    if ($bytes.Length -ge 4 -and $bytes[0] -eq 0x50 -and $bytes[1] -eq 0x4B -and $bytes[2] -eq 3 -and $bytes[3] -eq 4) {
        Add-Type -AssemblyName System.IO.Compression
        $archive = $null
        try { $archive = New-Object IO.Compression.ZipArchive((New-Object IO.MemoryStream(, $bytes)), [IO.Compression.ZipArchiveMode]::Read) }
        catch { Fail "cannot open ZIP container $name for the scan" }
        try {
            foreach ($entry in $archive.Entries) {
                $ms = New-Object IO.MemoryStream
                $es = $entry.Open()
                try { $es.CopyTo($ms) } finally { $es.Dispose() }
                Test-Bytes $ms.ToArray() "$name!$($entry.FullName)" -TextDoc:$TextDoc
            }
        }
        finally { $archive.Dispose() }
    }
}
