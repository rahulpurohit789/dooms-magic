param([switch]$Whisper, [switch]$Movie)
$ErrorActionPreference = 'Stop'
if (!$Whisper -and !$Movie) { throw 'Specify -Whisper or -Movie or both.' }
$runtime = Join-Path $PSScriptRoot 'runtime'
$stage = Join-Path ([IO.Path]::GetTempPath()) ([Guid]::NewGuid())
New-Item -ItemType Directory -Path $stage, $runtime -Force | Out-Null

function Download($url, $name, $sha) {
    $file = Join-Path $stage $name
    curl.exe -fsSL --retry 2 --output $file $url
    if ($LASTEXITCODE -ne 0 -or (Get-FileHash $file -Algorithm SHA256).Hash -ne $sha) {
        throw "Could not verify $name"
    }
    return $file
}

# whisper-cli.exe needs the Visual C++ runtime beside it. The four files come out of Microsoft's own
# redistributable, which is a small setup program followed by cabinet archives. It is read as a file
# and never run, so nothing is installed: its ".wixburn" section says where the archive with the
# packages starts, and the x64 runtime's cabinet in there holds the DLLs.
function VisualCppRuntime($redist) {
    $bytes = [IO.File]::ReadAllBytes($redist)
    $header = [BitConverter]::ToInt32($bytes, 0x3C)
    $table = $header + 24 + [BitConverter]::ToUInt16($bytes, $header + 20)
    $burn = -1
    for ($section = 0; $section -lt [BitConverter]::ToUInt16($bytes, $header + 6); $section++) {
        $entry = $table + 40 * $section
        if ([Text.Encoding]::ASCII.GetString($bytes, $entry, 8).TrimEnd([char]0) -eq '.wixburn') {
            $burn = [BitConverter]::ToInt32($bytes, $entry + 20)
        }
    }
    if ($burn -lt 0 -or [BitConverter]::ToUInt32($bytes, $burn) -ne 0x00F14300) { throw 'Could not read VC_redist.x64.exe' }
    $signature = [BitConverter]::ToInt32($bytes, $burn + 32)
    $start = [BitConverter]::ToInt32($bytes, $burn + 24) + [BitConverter]::ToInt32($bytes, $burn + 48)
    if ($signature) { $start = $signature + [BitConverter]::ToInt32($bytes, $burn + 36) }
    $packages = Join-Path $stage 'packages.cab'
    $file = [IO.File]::Create($packages)
    try { $file.Write($bytes, $start, [BitConverter]::ToInt32($bytes, $burn + 52)) } finally { $file.Dispose() }
    $unpacked = Join-Path $stage 'vc'
    New-Item -ItemType Directory -Path $unpacked | Out-Null
    # a12 is packages\vcRuntimeMinimum_amd64\cab1.cab in this version of the redistributable.
    expand.exe $packages '-F:a12' $unpacked | Out-Null
    expand.exe (Join-Path $unpacked 'a12') '-F:*.dll_amd64' $unpacked | Out-Null
    $files = @{
        'msvcp140.dll' = '0F885B509A685D2BBFA652FED26B5FB31D88FBDAB0A978C641D1C7B8AA460AA9'
        'vcomp140.dll' = '55ABA23CDCD6484FBB06F4155B8CA75ADFCE7A881F10AFD0C49457165E677164'
        'vcruntime140.dll' = 'D5E4D9A3E835FA679450145D6A7D94E36573A509317111904D9B3712C30D9066'
        'vcruntime140_1.dll' = '1F2D41C4AA5DB0BC33EBF7B66D72943A817D7CE6CBE880502A9403823633093F'
    }
    foreach ($name in $files.Keys) {
        $source = Join-Path $unpacked "${name}_amd64"
        if (!(Test-Path $source) -or (Get-FileHash $source -Algorithm SHA256).Hash -ne $files[$name]) { throw "Could not verify $name" }
        Copy-Item $source (Join-Path $runtime $name) -Force
    }
}

try {
    if ($Whisper) {
        $archive = Download 'https://github.com/ggml-org/whisper.cpp/releases/download/v1.7.6/whisper-bin-x64.zip' 'whisper.zip' '0d2eca299c248f965bd0341bcb219db4b433c7f0c0ce2200d4df85765e8156a9'
        $model = Download 'https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.en.bin' 'ggml-base.en.bin' 'a03779c86df3323075f5e796cb2ce5029f00ec8869eee3fdfb897afe36c6d002'
        Expand-Archive $archive -DestinationPath $stage
        Copy-Item "$stage\Release\whisper-cli.exe", "$stage\Release\ggml*.dll", "$stage\Release\whisper.dll", $model $runtime -Force
        # Version 14.44.35211 of the Visual C++ 2015-2022 Redistributable.
        VisualCppRuntime (Download 'https://download.visualstudio.microsoft.com/download/pr/73aabf2e-9532-4f68-99f7-3247081a619c/CC0FF0EB1DC3F5188AE6300FAEF32BF5BEEBA4BDD6E8E445A9184072096B713B/VC_redist.x64.exe' 'VC_redist.x64.exe' 'CC0FF0EB1DC3F5188AE6300FAEF32BF5BEEBA4BDD6E8E445A9184072096B713B')
    }
    if ($Movie) {
        $archive = Download 'https://github.com/GyanD/codexffmpeg/releases/download/7.1.1/ffmpeg-7.1.1-essentials_build.zip' 'ffmpeg.zip' '04861d3339c5ebe38b56c19a15cf2c0cc97f5de4fa8910e4d47e5e6404e4a2d4'
        Expand-Archive $archive -DestinationPath $stage
        Copy-Item "$stage\ffmpeg-7.1.1-essentials_build\bin\*.exe" $runtime -Force
    }
    Write-Host "Installed in $runtime"
} finally {
    Remove-Item $stage -Recurse -Force
}
