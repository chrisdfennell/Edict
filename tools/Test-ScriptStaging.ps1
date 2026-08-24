# Proves the staged-script delivery PowerShellRunner uses for scripts too large to
# pass via -EncodedCommand: written UTF-8 with a byte order mark, run with -File.
#
# Checks the four things that could differ from -EncodedCommand: the exit code
# reaches the caller, the parameter prelude reaches the script body, stdout is
# UTF-8, and non-ASCII characters survive. The last one has a negative control,
# because without the BOM PowerShell 5.1 reads the file as ANSI and mangles them
# silently.
#
# This harness is deliberately pure ASCII: its own file encoding must not be part
# of what is under test, so the em-dash is spliced in by codepoint.
#
# Run it anywhere with Windows PowerShell 5.1. It touches no domain.

$ErrorActionPreference = 'Stop'

$dir = Join-Path $env:TEMP ("edict-staging-test-" + [guid]::NewGuid().ToString('N'))
[void] (New-Item -ItemType Directory -Path $dir)

try {
    # Padding to push it past 24,000 base64 characters, the runner's budget.
    $padding = ("# " + ('x' * 78) + "`r`n") * 200

    $body = @'
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }

# An em-dash, mangled if PowerShell reads this file as ANSI.
$marker = 'em-dash: @@DASH@@'   # index 9 is the dash itself

[Console]::Out.Write((@{ ok = $true; data = @{ target = $Target; codepoint = [int][char]$marker[9] } } | ConvertTo-Json -Compress))
exit 3
'@

    $prelude = "`$Target = 'OU=Workstations,DC=contoso,DC=com'`r`n"
    $script = ($prelude + $padding + $body).Replace('@@DASH@@', [string][char]0x2014)

    $encodedLength = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($script)).Length
    Write-Host "Script is $($script.Length) characters, $encodedLength encoded (budget 24000)."

    if ($encodedLength -le 24000) { throw "Test is invalid: the script fits on the command line." }

    $path = Join-Path $dir 'Invoke-GpoWrite.ps1'
    [IO.File]::WriteAllText($path, $script, (New-Object Text.UTF8Encoding($true)))

    $psi = New-Object Diagnostics.ProcessStartInfo
    $psi.FileName = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.StandardOutputEncoding = New-Object Text.UTF8Encoding($false)
    # ArgumentList does not exist on .NET Framework's ProcessStartInfo, which is what
    # PowerShell 5.1 has. The runner itself is .NET 10 and uses ArgumentList.
    $psi.Arguments = '-NoProfile -NonInteractive -NoLogo -ExecutionPolicy Bypass -File "' + $path + '"'

    $p = [Diagnostics.Process]::Start($psi)
    $stdout = $p.StandardOutput.ReadToEnd()
    $stderr = $p.StandardError.ReadToEnd()
    $p.WaitForExit()

    Write-Host ""
    Write-Host "exit code : $($p.ExitCode)"
    Write-Host "stdout    : $stdout"
    if ($stderr) { Write-Host "stderr    : $stderr" }

    $parsed = $stdout | ConvertFrom-Json

    $checks = [ordered]@{
        'exit code survives -File'      = ($p.ExitCode -eq 3)
        'envelope parses'               = ($parsed.ok -eq $true)
        'prelude variable reached body' = ($parsed.data.target -eq 'OU=Workstations,DC=contoso,DC=com')
        'em-dash survives the BOM'      = ($parsed.data.codepoint -eq 8212)
        'nothing on stderr'             = [string]::IsNullOrWhiteSpace($stderr)
    }

    Write-Host ""
    foreach ($c in $checks.GetEnumerator()) {
        Write-Host ("{0} {1}" -f $(if ($c.Value) { 'PASS' } else { 'FAIL' }), $c.Key)
    }

    # Negative control. If this also came back as 8212 the BOM would be doing
    # nothing and the claim in the runner's comment would be wrong.
    $noBom = Join-Path $dir 'NoBom.ps1'
    [IO.File]::WriteAllText($noBom, $script, (New-Object Text.UTF8Encoding($false)))
    $psi.Arguments = '-NoProfile -NonInteractive -NoLogo -ExecutionPolicy Bypass -File "' + $noBom + '"'
    $p2 = [Diagnostics.Process]::Start($psi)
    $out2 = $p2.StandardOutput.ReadToEnd()
    [void] $p2.StandardError.ReadToEnd()
    $p2.WaitForExit()
    $cp2 = ($out2 | ConvertFrom-Json).data.codepoint
    Write-Host ""
    Write-Host "without a BOM, the same character reads as codepoint $cp2 (8212 is the em-dash)"
    Write-Host ("{0} the BOM is what makes the difference" -f $(if ($cp2 -ne 8212) { 'PASS' } else { 'FAIL' }))
    if ($cp2 -eq 8212) { exit 1 }

    if ($checks.Values -contains $false) { exit 1 }
    Write-Host "`nAll checks passed."
}
finally {
    Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue
}
