# Fails if a built file carries the name or the profile folder of the account that built it.
# Looks at every file under the given paths, as UTF-8/ANSI and as UTF-16, and inside zip files (the APK).
#   powershell -ExecutionPolicy Bypass -File tools\check-private-paths.ps1 dist\agent dist\DeskPanel-Setup-2.0.0.exe
param([Parameter(Mandatory, ValueFromRemainingArguments)][string[]]$Path)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
# The profile folder counts anywhere. The bare name only as a word of its own: a short name can be part of
# another, unrelated word, such as the name of an algorithm inside a library.
$folders = @($env:USERPROFILE, ($env:USERPROFILE -replace '\\', '/')) | Where-Object { $_ } | Select-Object -Unique
$word = New-Object Text.RegularExpressions.Regex ("(?<![A-Za-z])$([regex]::Escape($env:USERNAME))(?![A-Za-z])"), 'IgnoreCase'
$needles = $folders
$latin = [Text.Encoding]::GetEncoding(28591)
$script:hits = 0
$script:checked = 0

function Test-Bytes([byte[]]$bytes, [string]$name) {
    $script:checked++
    $texts = @($latin.GetString($bytes), [Text.Encoding]::Unicode.GetString($bytes))
    if ($bytes.Length -gt 1) { $texts += [Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1) }
    foreach ($text in $texts) {
        $found = $word.IsMatch($text)
        foreach ($needle in $needles) { if ($text.IndexOf($needle, [StringComparison]::OrdinalIgnoreCase) -ge 0) { $found = $true } }
        if ($found) {
            Write-Host "PRIVATE PATH in $name"
            $script:hits++
            return
        }
    }
}

foreach ($root in $Path) {
    $files = @(if (Test-Path -LiteralPath $root -PathType Container) { Get-ChildItem -LiteralPath $root -Recurse -File -Force } else { Get-Item -LiteralPath $root })
    foreach ($file in $files) {
        $bytes = [IO.File]::ReadAllBytes($file.FullName)
        Test-Bytes $bytes $file.FullName
        if ($file.Extension -in '.apk', '.zip') {
            $zip = New-Object IO.Compression.ZipArchive((New-Object IO.MemoryStream(, $bytes)))
            foreach ($entry in $zip.Entries) {
                $buffer = New-Object IO.MemoryStream
                $stream = $entry.Open()
                try { $stream.CopyTo($buffer) } finally { $stream.Dispose() }
                Test-Bytes $buffer.ToArray() "$($file.FullName)!$($entry.FullName)"
            }
        }
    }
}
Write-Host "checked $script:checked files and entries, $script:hits with private paths"
if ($script:hits -or -not $script:checked) { exit 1 }
