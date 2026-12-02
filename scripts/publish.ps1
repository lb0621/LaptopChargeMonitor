# Publish ChargeMonitor as a single-file executable into dist/
# Usage: powershell -ExecutionPolicy Bypass -File scripts\publish.ps1

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

# C:\Program Files\dotnet often holds only the runtime, not the SDK — prefer a dotnet
# whose --list-sdks actually returns an 8.x SDK.
function Resolve-Dotnet {
    $candidates = @()
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { $candidates += $cmd.Source }
    $candidates += (Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe')
    $candidates += 'C:\Program Files\dotnet\dotnet.exe'

    $fallback = $null
    foreach ($exe in $candidates) {
        if (-not (Test-Path $exe)) { continue }
        $sdks = & $exe --list-sdks 2>$null
        if (-not $sdks) { continue }
        if ($sdks -match '^8\.') { return $exe }
        if (-not $fallback) { $fallback = $exe }
    }
    if ($fallback) { return $fallback }
    throw '.NET SDK not found. Install the .NET 8 SDK, or set the path manually.'
}

$dotnet = Resolve-Dotnet
Write-Host "dotnet: $dotnet"

# A running instance locks the exe and publish would silently keep the old binary
Get-Process ChargeMonitor -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600

Remove-Item (Join-Path $root 'dist\*.exe') -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $root 'dist\*.pdb') -Force -ErrorAction SilentlyContinue

& $dotnet publish (Join-Path $root 'src\ChargeMonitor.App\ChargeMonitor.App.csproj') `
    -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true `
    -o (Join-Path $root 'dist')

if ($LASTEXITCODE -ne 0) { throw "publish failed with exit code $LASTEXITCODE" }

# Debug symbols are not part of the deliverable
Remove-Item (Join-Path $root 'dist\*.pdb') -Force -ErrorAction SilentlyContinue

$exe = Get-Item (Join-Path $root 'dist\ChargeMonitor.exe')
'{0}  {1:N0} bytes  {2}' -f $exe.Name, $exe.Length, $exe.LastWriteTime
