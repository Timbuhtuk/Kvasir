param(
    [Parameter(Mandatory, Position = 0, ParameterSetName = 'Run')]
    [scriptblock]$Action,
    [Parameter(Mandatory, ParameterSetName = 'Clean')]
    [switch]$CleanupOnly
)

$ErrorActionPreference = 'Stop'
$artifacts = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../artifacts'))
$pool = Join-Path $artifacts '.kvasir-temp'

function Assert-PlainDirectory([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force
    if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unsafe build directory: $Path"
    }
}

function Assert-BuildTree([string]$Path) {
    Assert-PlainDirectory $Path
    if (Test-Path -LiteralPath (Join-Path $Path '.git')) { throw "Repository inside build directory: $Path" }
    foreach ($child in [IO.Directory]::EnumerateDirectories($Path)) {
        Assert-BuildTree $child
    }
}

# Each run holds its own lock outside the directory being removed. A killed
# process releases its handle, so the next run can finish the cleanup.
function Remove-BuildWorkspace([IO.FileStream]$Lock) {
    $marker = $Lock.Name
    $directory = Join-Path ([IO.Path]::GetDirectoryName($marker)) ([IO.Path]::GetFileNameWithoutExtension($marker))
    try {
        Assert-PlainDirectory $artifacts
        Assert-PlainDirectory $pool
        if ([IO.Path]::GetDirectoryName($directory) -ne $pool -or
            [IO.Path]::GetFileName($directory) -notmatch '^run-[0-9a-f]{32}$') {
            throw "Unexpected workspace: $directory"
        }
        if ([IO.Directory]::Exists($directory)) {
            Assert-BuildTree $directory
            for ($attempt = 0; ; $attempt++) {
                try {
                    [IO.Directory]::Delete($directory, $true)
                    break
                } catch [IO.IOException] {
                    if ($attempt -ge 3) { throw }
                    Start-Sleep -Milliseconds 250
                }
            }
        }
    } finally {
        $Lock.Dispose()
    }
    [IO.File]::Delete($marker)
}

if ($CleanupOnly -and ![IO.Directory]::Exists($pool)) { return }
foreach ($path in @($artifacts, $pool)) {
    $null = [IO.Directory]::CreateDirectory($path)
    Assert-PlainDirectory $path
}
foreach ($item in Get-ChildItem -LiteralPath $pool -File -Filter 'run-*.lock' -Force) {
    if ($item.Name -notmatch '^run-[0-9a-f]{32}\.lock$' -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
    try {
        $handle = [IO.File]::Open($item.FullName, 'Open', 'ReadWrite', 'None')
    } catch [IO.IOException] {
        continue
    }
    try { Remove-BuildWorkspace $handle }
    catch { Write-Warning "Could not clean previous build: $_" }
}
if ($CleanupOnly) { return }

$workspace = Join-Path $pool "run-$([guid]::NewGuid().ToString('N'))"
$handle = [IO.File]::Open("$workspace.lock", 'CreateNew', 'ReadWrite', 'None')
try {
    $null = New-Item -Path $workspace -ItemType Directory
} catch {
    $handle.Dispose()
    [IO.File]::Delete("$workspace.lock")
    throw
}
try {
    & $Action $workspace
} finally {
    Remove-BuildWorkspace $handle
}
