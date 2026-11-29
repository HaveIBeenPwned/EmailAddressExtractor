param(
    [Parameter(Mandatory)][string]$BeforeDll,
    [Parameter(Mandatory)][string]$AfterDll,
    [Parameter(Mandatory)][string[]]$InputFiles,
    [ValidateRange(1, 1000)][int]$Threads = 4,
    [ValidateRange(3, 99)][int]$Pairs = 7,
    [switch]$NoDebug
)

$ErrorActionPreference = 'Stop'
$directory = [IO.Directory]::CreateTempSubdirectory('extraction-compare-')
$output = Join-Path $directory.FullName 'addresses.txt'
$report = "$output.report.txt"
$times = @{ before = @(); after = @() }
$debugArgs = if (-not $NoDebug) { '--debug' }
try {
    for ($i = 0; $i -le $Pairs; $i++) {
        $order = if ($i % 2 -eq 0) { 'before', 'after' } else { 'after', 'before' }
        foreach ($version in $order) {
            $dll = if ($version -eq 'before') { $BeforeDll } else { $AfterDll }
            $timer = [Diagnostics.Stopwatch]::StartNew()
            $log = & dotnet $dll @InputFiles --yes @debugArgs --threads $Threads -o $output 2>&1
            $timer.Stop()
            if ($LASTEXITCODE -ne 0) { throw "$version exited with $LASTEXITCODE`: $log" }
            $digest = (Get-FileHash -LiteralPath $output, $report).Hash -join ':'
            if ($i -eq 0 -and $version -eq 'before') { $expectedDigest = $digest }
            if ($digest -ne $expectedDigest) { throw "$version produced different addresses or counts on pair $i." }
            Remove-Item -LiteralPath $output, $report
            if ($i -gt 0) { $times[$version] += $timer.Elapsed.TotalMilliseconds }
        }
    }
    foreach ($version in 'before', 'after') {
        $samples = @($times[$version] | Sort-Object)
        $median = ($samples[[int][math]::Floor(($Pairs - 1) / 2)] + $samples[[int][math]::Floor($Pairs / 2)]) / 2
        '{0}: median {1:F0} ms including save (range {2:F0}-{3:F0} ms, {4} runs)' -f $version, $median, $samples[0], $samples[-1], $Pairs
    }
}
finally {
    foreach ($file in $output, $report) {
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
    }
    $directory.Delete()
}
