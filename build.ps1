param(
    [string]$Dotnet = "dotnet",
    [string]$ArchiveDirectory
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
[xml]$buildProps = Get-Content -LiteralPath (Join-Path $root "Directory.Build.props") -Encoding UTF8
$version = ([string]$buildProps.Project.PropertyGroup.Version).Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid release version: $version" }

$publishRoot = Join-Path $root "publish"
$tempRoot = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path
$stagingDir = Join-Path $tempRoot ("OneSSessionMonitor-publish-" + [Guid]::NewGuid().ToString("N"))

function Invoke-Dotnet {
    & $Dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed with exit code $LASTEXITCODE" }
}

Write-Host "Building and testing OneSSessionMonitor $version"
Invoke-Dotnet test (Join-Path $root "OneSSessionMonitor.slnx") -c Release --nologo

New-Item -ItemType Directory -Path $stagingDir -Force | Out-Null
try {
    foreach ($component in "Gui", "Service") {
        $project = Join-Path $root "src\OneSSessionMonitor.$component\OneSSessionMonitor.$component.csproj"
        $componentDir = Join-Path $stagingDir $component
        Invoke-Dotnet publish $project -c Release -r win-x64 --no-self-contained -o $componentDir --nologo
        $settings = Join-Path (Split-Path -Parent $project) "appsettings.json"
        Copy-Item -LiteralPath $settings -Destination $componentDir -Force

        if ($component -eq "Service") {
            foreach ($name in "INSTALL_SERVICE.ps1", "UNINSTALL_SERVICE.ps1", "UPDATE_SERVICE.ps1") {
                Copy-Item -LiteralPath (Join-Path $root "scripts\$name") -Destination $componentDir
            }
        }

    }

    if ($ArchiveDirectory) {
        New-Item -ItemType Directory -Path $ArchiveDirectory -Force | Out-Null
        foreach ($component in "Gui", "Service") {
            $archive = Join-Path $ArchiveDirectory "OneSSessionMonitor-$component-$version-win-x64.zip"
            Compress-Archive -Path (Join-Path $stagingDir "$component\*") -DestinationPath $archive -Force
        }
    }

    foreach ($component in "Gui", "Service") {
        $destination = Join-Path $publishRoot $component
        New-Item -ItemType Directory -Path $destination -Force | Out-Null
        foreach ($file in Get-ChildItem -LiteralPath (Join-Path $stagingDir $component)) {
            if ($file.Name -eq "appsettings.json" -and (Test-Path -LiteralPath (Join-Path $destination $file.Name))) {
                continue
            }
            Copy-Item -LiteralPath $file.FullName -Destination $destination -Recurse -Force
        }
        Write-Host "Published $component to $destination"
    }
}
finally {
    if (Test-Path -LiteralPath $stagingDir) {
        $actualStaging = (Resolve-Path -LiteralPath $stagingDir).Path
        if ($actualStaging -eq $stagingDir -and (Split-Path -Parent $actualStaging) -eq $tempRoot) {
            Remove-Item -LiteralPath $actualStaging -Recurse -Force
        }
    }
}
