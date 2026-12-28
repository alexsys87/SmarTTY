# Builds SmarTTY into a single self-contained executable:
#   bin\Release\net10.0-windows\publish\SmarTTY.exe
$ErrorActionPreference = 'Stop'

$projectDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$projectFile = Join-Path $projectDir 'SmarTTY.csproj'

if (-not (Test-Path -LiteralPath $projectFile)) {
    Write-Error "Project file not found: $projectFile"
    exit 1
}

Push-Location $projectDir
try {
    Write-Host 'Building single-file release executable...'
    & dotnet publish $projectFile -c Release -p:SingleExe=true
    if ($LASTEXITCODE -ne 0) {
        Write-Error "dotnet publish failed with exit code $LASTEXITCODE"
        exit $LASTEXITCODE
    }

    $exePath = Join-Path $projectDir 'bin\Release\net10.0-windows\publish\SmarTTY.exe'
    if (Test-Path -LiteralPath $exePath) {
        Write-Host ''
        Write-Host "Build completed: $exePath"
    }
}
finally {
    Pop-Location
}
