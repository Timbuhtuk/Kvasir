param(
    [string]$FfmpegUrl,
    [string]$YtDlpUrl
)

$ErrorActionPreference = 'Stop'
$appData = (New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot '../src/Kvasir/appdata') -Force).FullName
$downloads = (New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot '../artifacts/release-media') -Force).FullName

function Get-ReleaseFile([string]$Url, [string]$Path, [string]$Sha256) {
    if (!$Sha256 -or !(Test-Path -LiteralPath $Path) -or (Get-FileHash -LiteralPath $Path).Hash -ne $Sha256) {
        & curl.exe --fail --silent --location --retry 2 --max-time 180 --output $Path $Url
        if ($LASTEXITCODE -ne 0) { throw "Download failed for $(Split-Path -Leaf $Path) (curl exit $LASTEXITCODE)." }
    }
    if ($Sha256 -and (Get-FileHash -LiteralPath $Path).Hash -ne $Sha256) {
        throw "SHA-256 mismatch for $(Split-Path -Leaf $Path)."
    }
}

& "$PSScriptRoot/with-build-workspace.ps1" {
    param($work)

    $ffmpegHash = ''
    if (!$FfmpegUrl) {
        $FfmpegUrl = 'https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip'
        $ffmpegHash = 'B9BBBB3ACECE000CBEEC994F856649354E52C773807841E78908374B24D658FD'
    }
    $ffmpegArchivePath = Join-Path $work 'ffmpeg.zip'
    Get-ReleaseFile $FfmpegUrl $ffmpegArchivePath $ffmpegHash
    $ffmpegArchive = [IO.Compression.ZipFile]::OpenRead($ffmpegArchivePath)
    try {
        foreach ($name in @('ffmpeg.exe', 'ffprobe.exe', 'ffplay.exe')) {
            $entry = $ffmpegArchive.Entries | Where-Object Name -EQ $name | Select-Object -First 1
            if (!$entry -and $name -eq 'ffmpeg.exe') { throw 'The FFmpeg archive must contain ffmpeg.exe.' }
            if ($entry) {
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $appData $name), $true)
            }
        }
        foreach ($name in @('LICENSE', 'README.txt')) {
            $entry = $ffmpegArchive.Entries | Where-Object Name -EQ $name | Select-Object -First 1
            if ($entry) {
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $downloads "FFmpeg-$name"), $true)
            }
        }
    } finally {
        $ffmpegArchive.Dispose()
    }

    $ytDlpHash = ''
    if (!$YtDlpUrl) {
        $YtDlpUrl = 'https://github.com/yt-dlp/yt-dlp/releases/download/2026.11.23/yt-dlp.exe'
        $ytDlpHash = '622ED48023CAC1DAA52A3BF3A6AC38F03514DE214B5F0FA069389FD0F6D17E5C'
        $ytDlpArchivePath = Join-Path $work 'yt-dlp.zip'
        Get-ReleaseFile 'https://github.com/yt-dlp/yt-dlp/releases/download/2026.11.23/yt-dlp_win.zip' $ytDlpArchivePath '824860984B96CA01DE09F98F7BFD74ED7BBDCE72A3340B51AF8B9DC5EE037A5F'
        $ytDlpArchive = [IO.Compression.ZipFile]::OpenRead($ytDlpArchivePath)
        try {
            $entry = $ytDlpArchive.GetEntry('_internal/THIRD_PARTY_LICENSES.txt')
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $downloads 'yt-dlp-THIRD_PARTY_LICENSES.txt'), $true)
        } finally {
            $ytDlpArchive.Dispose()
        }
    }
    Get-ReleaseFile $YtDlpUrl (Join-Path $appData 'yt-dlp.exe') $ytDlpHash

    $denoVersion = '2.9.10'
    $denoArchivePath = Join-Path $work 'deno.zip'
    Get-ReleaseFile "https://github.com/denoland/deno/releases/download/v$denoVersion/deno-x86_64-pc-windows-msvc.zip" `
        $denoArchivePath 'A450F28DE01BCAD49005EB4A1963883E871C19A0A1F642292882E5D079F3482D'
    $denoArchive = [IO.Compression.ZipFile]::OpenRead($denoArchivePath)
    try {
        $entry = $denoArchive.GetEntry('deno.exe')
        if (!$entry) { throw 'The Deno archive must contain deno.exe.' }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $appData 'deno.exe'), $true)
    } finally {
        $denoArchive.Dispose()
    }

    $denoSource = "https://raw.githubusercontent.com/denoland/deno/v$denoVersion"
    Get-ReleaseFile "$denoSource/LICENSE.md" (Join-Path $downloads 'Deno-LICENSE.txt') `
        'F62497FFFECC0852960C8D3E6934B9DB86D16396E9B604072E923892CAE3A588'
    Get-ReleaseFile "$denoSource/cli/tsc/dts/node/LICENSE" (Join-Path $downloads 'Deno-Node-declarations-LICENSE.txt') `
        'C2CFCCB812FE482101A8F04597DFC5A9991A6B2748266C47AC91B6A5AAE15383'
    Get-ReleaseFile "$denoSource/cli/tsc/dts/node/undici/LICENSE" (Join-Path $downloads 'Deno-Undici-declarations-LICENSE.txt') `
        'A6DB8096B2707BC0102D256917D4D33F298BA36D8C3F25DE067A2B5BB379DB27'

    $rustyV8Source = 'https://raw.githubusercontent.com/denoland/rusty_v8/v158.0.0'
    $v8Source = 'https://raw.githubusercontent.com/denoland/v8/297f7771e10071f09a77a53b3d1955957e4ceca5'
    Get-ReleaseFile "$rustyV8Source/LICENSE" (Join-Path $downloads 'Deno-rusty-v8-LICENSE.txt') `
        '1C6356FB751D45F0C53093EBF8A7F5E580E802F51999178E19D60F3EC39E147D'
    Get-ReleaseFile "$v8Source/LICENSE" (Join-Path $downloads 'Deno-V8-LICENSE.txt') `
        '6AB33AF8774A0F396EE3AEEB761E3229057682D6F9FA7F572E390C2CB3A6E509'

    $typescriptSource = 'https://raw.githubusercontent.com/microsoft/TypeScript/v6.0.3'
    Get-ReleaseFile "$typescriptSource/LICENSE.txt" (Join-Path $downloads 'Deno-TypeScript-LICENSE.txt') `
        'A7D00BFD54525BC694B6E32F64C7EBCF5E6B7AE3657BE5CC12767BCE74654A47'
    Get-ReleaseFile "$typescriptSource/ThirdPartyNoticeText.txt" (Join-Path $downloads 'Deno-TypeScript-ThirdPartyNoticeText.txt') `
        '1AF3C68039C57E539422DA82A4FAADA506CE6D0EA6F90E0B699D02DBCDB7A90C'

    $rustSource = 'https://raw.githubusercontent.com/rust-lang/rust/1.95.0'
    Get-ReleaseFile "$rustSource/LICENSE-APACHE" (Join-Path $downloads 'Deno-Rust-APACHE.txt') `
        '62C7A1E35F56406896D7AA7CA52D0CC0D272AC022B5D2796E7D6905DB8A3636A'
    Get-ReleaseFile "$rustSource/LICENSE-MIT" (Join-Path $downloads 'Deno-Rust-MIT.txt') `
        'B71BD43A069CA0641A9ECFE585CA7B3C53B5CC1608F8B68321168698E28B5EA1'

    $icuLicense = Join-Path $work 'icu-license.base64'
    Get-ReleaseFile 'https://chromium.googlesource.com/chromium/deps/icu/+/2a51536dfb3b448bdf3dae70c782ea2879c90904/LICENSE?format=TEXT' `
        $icuLicense '5454B44B5CA65CBFDF73F11DD63CA33E2EC90FEC2A6C187D64FF8368999127BE'
    $abseilLicense = Join-Path $work 'abseil-license.base64'
    Get-ReleaseFile 'https://chromium.googlesource.com/chromium/src/third_party/abseil-cpp/+/9a0a43cbad88a77703bd73093011a62bbe0a6740/LICENSE?format=TEXT' `
        $abseilLicense 'CB63961FAC969B523344C5C40EC27EF60D7E8C7B34D2EF63548EB19F35A261E4'
    [IO.File]::WriteAllBytes((Join-Path $downloads 'Deno-ICU-LICENSE.txt'), [Convert]::FromBase64String([IO.File]::ReadAllText($icuLicense)))
    [IO.File]::WriteAllBytes((Join-Path $downloads 'Deno-Abseil-LICENSE.txt'), [Convert]::FromBase64String([IO.File]::ReadAllText($abseilLicense)))

    @(
        "Deno $denoVersion (official Windows x64 binary)"
        "https://github.com/denoland/deno/releases/tag/v$denoVersion"
        "https://github.com/denoland/deno/blob/v$denoVersion/Cargo.lock"
        'https://github.com/denoland/rusty_v8/tree/v158.0.0'
    ) | Set-Content -LiteralPath (Join-Path $downloads 'Deno-SOURCES.txt') -Encoding utf8
}
$ffmpegVersion = & (Join-Path $appData 'ffmpeg.exe') -version
if ($LASTEXITCODE -ne 0) { throw "The FFmpeg version check exited with code $LASTEXITCODE." }
$ffmpegVersion | Select-Object -First 1
& (Join-Path $appData 'yt-dlp.exe') --version
if ($LASTEXITCODE -ne 0) { throw 'yt-dlp.exe failed to start.' }
& (Join-Path $appData 'deno.exe') --version
if ($LASTEXITCODE -ne 0) { throw 'deno.exe failed to start.' }
