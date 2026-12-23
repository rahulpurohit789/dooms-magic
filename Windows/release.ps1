# Builds the release zip: the app, Whisper with its English model and the Visual C++ runtime it needs.
# The same commit gives the same zip, byte for byte, on any x64 Windows with the .NET SDK that global.json
# names, so anyone can check a published zip by building it and comparing the SHA-256.
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $sdk = (Get-Content global.json -Raw | ConvertFrom-Json).sdk.version
    $found = dotnet --version
    if ($found -ne $sdk) {
        throw "A release is built with the .NET SDK $sdk and this machine picks $found. Install $sdk, for example with dotnet-install.ps1 -Version $sdk."
    }
    if (Get-Command git -ErrorAction SilentlyContinue) {
        # Sources checked out before .gitattributes was here may still have Windows line endings.
        $ErrorActionPreference = 'Continue'
        $changed = @(git ls-files --eol -- . 2>$null | Where-Object { $_ -match '^i/lf\s+w/crlf' })
        $ErrorActionPreference = 'Stop'
        if ($changed.Count -gt 0) {
            throw "$($changed.Count) files here were checked out with Windows line endings, so the build would differ. Clone the repository again and build there."
        }
    }
    foreach ($folder in 'dist', 'release', 'bin', 'obj') {
        if (Test-Path $folder) { Remove-Item $folder -Recurse -Force }
    }
    & ./build.ps1
    & ./dist/Get-Media.ps1 -Whisper
    $missing = 'DoomsMagic.exe', 'runtime/whisper-cli.exe', 'runtime/ggml-base.en.bin', 'runtime/vcruntime140.dll' |
        Where-Object { !(Test-Path (Join-Path dist $_)) }
    if ($missing) { throw "The build lacks $($missing -join ', ')" }

    $date = ([xml](Get-Content DoomsMagic.csproj -Raw)).SelectSingleNode('//ReleaseDate').InnerText
    $dist = (Resolve-Path dist).Path
    $release = (New-Item -ItemType Directory -Path release).FullName
    $zip = Join-Path $release 'DoomsMagic-Windows.zip'
    dotnet msbuild Pack.proj -nologo -v:minimal -t:Zip "-p:Folder=$dist" "-p:Zip=$zip" "-p:Date=$date"
    if ($LASTEXITCODE -ne 0) { throw 'Could not write the zip' }

    # One line per file in the zip, so two builds that differ show where.
    $files = Get-ChildItem $dist -Recurse -File | ForEach-Object {
        $name = $_.FullName.Substring($dist.Length + 1).Replace('\', '/')
        "$((Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $name"
    }
    $files = [string[]]@($files)
    [Array]::Sort($files, [Comparison[string]] { param($a, $b) [string]::CompareOrdinal($a.Substring(66), $b.Substring(66)) })
    [IO.File]::WriteAllText((Join-Path $release 'DoomsMagic-Windows-files.txt'), ($files -join "`n") + "`n")
    $hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText((Join-Path $release 'SHA256SUMS-windows.txt'), "$hash  DoomsMagic-Windows.zip`n")

    Write-Host ''
    $files | ForEach-Object { Write-Host $_ }
    Write-Host ''
    Write-Host "DoomsMagic-Windows.zip  $((Get-Item $zip).Length) bytes"
    Write-Host "SHA-256  $hash"
} finally {
    Pop-Location
}
