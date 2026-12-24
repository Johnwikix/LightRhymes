param(
    [string]$OutDir = '',
    [string]$IntDir = ''
)
$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$msbuild = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -find 'MSBuild/**/Bin/MSBuild.exe' | Select-Object -First 1
if (-not $msbuild) { throw 'Install Visual Studio C++ x64 build tools before building FoliaScript.' }

$proj = Join-Path $PSScriptRoot 'FoliaScript.vcxproj'
$argsList = @('"' + $proj + '"', '/nologo', '/v:minimal', '/p:Configuration=Release', '/p:Platform=x64')
if (-not [string]::IsNullOrWhiteSpace($OutDir)) {
    $normOut = ([System.IO.Path]::GetFullPath($OutDir)).TrimEnd('\', '/') + '\'
    $argsList += '/p:FoliaScriptOutDir="' + $normOut.TrimEnd('\') + '\\"'
}
if (-not [string]::IsNullOrWhiteSpace($IntDir)) {
    $normInt = ([System.IO.Path]::GetFullPath($IntDir)).TrimEnd('\', '/') + '\'
    $argsList += '/p:FoliaScriptIntDir="' + $normInt.TrimEnd('\') + '\\"'
}

$start = [Diagnostics.ProcessStartInfo]::new($msbuild)
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$start.Arguments = ($argsList -join ' ')

# Deduplicate PATH/Path for .NET Framework MSBuild.
$path = $env:Path
foreach ($key in @($start.Environment.Keys)) {
    if ($key -ieq 'path') { [void]$start.Environment.Remove($key) }
}
$start.Environment['Path'] = $path

$process = [Diagnostics.Process]::Start($start)
$stdout = $process.StandardOutput.ReadToEndAsync()
$stderr = $process.StandardError.ReadToEndAsync()
$process.WaitForExit()
Write-Output $stdout.Result
Write-Output $stderr.Result
if ($process.ExitCode -ne 0) { throw 'FoliaScript native build failed.' }
