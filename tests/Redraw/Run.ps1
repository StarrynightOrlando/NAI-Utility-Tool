# Run from a Windows checkout with the same SDK as the desktop app.
# A fresh copy prevents any use of the installed app's settings or output.
param([string]$PackageSource)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$sandbox = Join-Path $root ('build\redraw-' + [guid]::NewGuid().ToString('N').Substring(0, 10))
$project = Join-Path $sandbox 'src\NAITool'
New-Item -Path $project -ItemType Directory | Out-Null
Write-Host "Offline test directory $sandbox"
Copy-Item -LiteralPath "$root\Directory.Build.props","$root\global.json" -Destination $sandbox
Get-ChildItem -LiteralPath "$root\src\NAITool" -Exclude bin,obj,App.xaml.cs |
    Copy-Item -Destination $project -Recurse
Copy-Item -LiteralPath "$PSScriptRoot\RedrawChecks.cs" -Destination "$project\App.xaml.cs"
New-Item -ItemType Directory -Path "$sandbox\assets","$sandbox\models" | Out-Null
foreach ($folder in 'icon','i18n','img','splash','svg') {
    Copy-Item -LiteralPath "$root\assets\$folder" -Destination "$sandbox\assets" -Recurse
}
$extra = @()
if ($PackageSource) { $extra = @('--source', $PackageSource) }
dotnet build "$project\NAITool.csproj" -c Release -p:Platform=x64 @extra
if ($LASTEXITCODE) { throw 'Test build failed' }
$app = Join-Path $sandbox 'build\Release'
foreach ($phase in 1,2) {
    $process = Start-Process -FilePath "$app\bin\NAI Utility Tool.exe" -WorkingDirectory "$app\bin" -PassThru -WindowStyle Hidden
    if (!$process.WaitForExit(60000)) {
        $process.Kill()
        throw "Timed out in phase $phase"
    }
    Get-Content -LiteralPath "$app\phase-$phase.log"
    if ($process.ExitCode -ne 0) { throw "Redraw checks failed in phase $phase" }
}
