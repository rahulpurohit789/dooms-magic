$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    dotnet restore DoomsMagic.csproj --source https://api.nuget.org/v3/index.json
    if ($LASTEXITCODE -ne 0) { throw 'Restore failed' }
    dotnet publish DoomsMagic.csproj -c Release --no-restore -o dist
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed' }
    # Get-Media.ps1 -Whisper adds Whisper, its model and the Visual C++ runtime it needs to dist\runtime.
    Copy-Item LICENSE, THIRD-PARTY-NOTICES.txt, README.md, Get-Media.ps1 dist -Force
} finally {
    Pop-Location
}
