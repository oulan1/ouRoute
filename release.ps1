param(
    [string]$Version = "",
    [switch]$Push
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

if ($Version -ne "") {
    $clean = $Version.TrimStart('v', 'V')
    if ($clean -notmatch '^\d+\.\d+\.\d+$') {
        throw "Invalid version format: '$Version' (expected X.Y.Z)"
    }
    $propsPath = Join-Path $root "Directory.Build.props"
    $content = Get-Content $propsPath -Raw -Encoding UTF8
    $updated = [regex]::Replace($content, '<Version>[^<]+</Version>', "<Version>$clean</Version>")
    [System.IO.File]::WriteAllText($propsPath, $updated, [System.Text.UTF8Encoding]::new($false))
    Write-Host "Updated Directory.Build.props -> $clean" -ForegroundColor Cyan
}

$propsXml = [xml](Get-Content (Join-Path $root "Directory.Build.props") -Raw -Encoding UTF8)
$ver = $propsXml.Project.PropertyGroup.Version
Write-Host "=== Building ouRoute v$ver ===" -ForegroundColor Magenta

dotnet test tests/ouRoute.Tests/ouRoute.Tests.csproj -c Release
if ($LASTEXITCODE -ne 0) { throw "Tests failed ($LASTEXITCODE)" }

if (Test-Path "tools/ouRoute.Admin/ouRoute.Admin.csproj") {
    dotnet publish tools/ouRoute.Admin/ouRoute.Admin.csproj -c Release -r win-x64 --self-contained false -o tools/dist
    if ($LASTEXITCODE -ne 0) { throw "Admin publish failed ($LASTEXITCODE)" }
}

dotnet publish src/ouRoute.App/ouRoute.App.csproj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -p:DebugSymbols=false -o publish/app
if ($LASTEXITCODE -ne 0) { throw "App publish failed ($LASTEXITCODE)" }

New-Item -ItemType Directory -Force -Path publish/payload/core | Out-Null
Copy-Item publish/app/ouRoute.exe publish/payload/ouRoute.exe -Force
Copy-Item -Recurse core-assets/* publish/payload/core/ -Force
if (Test-Path src/ouRoute.Installer/payload.zip) { Remove-Item src/ouRoute.Installer/payload.zip -Force }
Compress-Archive -Path publish/payload/* -DestinationPath src/ouRoute.Installer/payload.zip -CompressionLevel Optimal

dotnet publish src/ouRoute.Installer/ouRoute.Installer.csproj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -p:DebugSymbols=false -o publish/setup
if ($LASTEXITCODE -ne 0) { throw "Installer publish failed ($LASTEXITCODE)" }

$setupOut = Join-Path $env:USERPROFILE "Desktop\ouRoute-Setup.exe"
Copy-Item publish/setup/ouRoute-Setup.exe $setupOut -Force
$hash = (Get-FileHash $setupOut -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "Desktop: $setupOut ($((Get-Item $setupOut).Length) bytes)" -ForegroundColor Green
Write-Host "SHA-256: $hash" -ForegroundColor Gray

Remove-Item src/ouRoute.Installer/payload.zip -Force -ErrorAction SilentlyContinue
Remove-Item publish -Recurse -Force -ErrorAction SilentlyContinue

# Guard against secret leaks before any git operation
$status = git status --porcelain
$forbidden = $status | Where-Object { $_ -match '(secrets/|tools/|Admin|\.key$|issued_keys\.log|\.plain\.json)' }
if ($forbidden) {
    throw "ABORTED: Forbidden files detected in git status:`n$($forbidden -join "`n")"
}

if ($Push) {
    git add -A
    git commit -m "release: v$ver"
    git tag "v$ver"
    git push origin main
    git push origin "v$ver"
    Write-Host "Pushed v$ver to origin!" -ForegroundColor Green
}
