param(
    [Parameter(Mandatory)][string]$Source,
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference = 'Stop'
# Build-time only. meshoptimizer v1.3 at 9e1f07b159d3cb777f1c67ed31fc11fd117986f4.
$root = (Resolve-Path -LiteralPath (Join-Path $Source 'src')).Path
$verify = @{
    'meshoptimizer.h' = 'E3688EF553F603391747895A5C221EF1528574CC7F8173782417A96CB531F61B'
    'simplifier.cpp' = '719303B6970398631E30724E8EEBC6CD2E7E08B67FE8AB7CBF7EECAFDAA08616'
    'allocator.cpp' = 'D2CC48691FE2F4C6D097BF7A766389CFB7F83CA14A5F747E3944332656D02254'
}
foreach ($name in $verify.Keys) {
    # Git for Windows may check the upstream files out with CRLF.
    $src = [IO.File]::ReadAllText((Join-Path $root $name)).Replace("`r`n", "`n")
    $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($src)))
    if ($digest -ne $verify[$name]) {throw "Unexpected meshoptimizer source $name ($digest)."}
}
$vs = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$cl = & $vs -latest -products '*' -find 'VC\Tools\MSVC\**\bin\Hostx64\x64\cl.exe' | Select-Object -First 1
if (!$cl) { throw 'MSVC x64 not found.' }
$vc = [IO.Path]::GetFullPath((Join-Path (Split-Path $cl) '../../..'))
$kit = Get-ItemPropertyValue -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots' -Name KitsRoot10
$version = '10.0.26100.0'
if (!(Test-Path (Join-Path $kit "Lib/$version/um/x64/advapi32.lib"))) {
    $kit = Split-Path (Split-Path (Get-Command makeappx.exe).Source)
}
$build = [IO.Directory]::CreateDirectory($Output).FullName
$prev = $env:PATH
Push-Location -LiteralPath $build
try {
    $env:PATH = (Split-Path $cl) + ';' + $prev
    # Reject sharp folds across multiple successive collapses around bevels.
    $src = [IO.File]::ReadAllText((Join-Path $root 'simplifier.cpp')).Replace('ndp <= 0.25f', 'ndp <= 0.83f')
    # Prune only disconnected parts completely outside the sampled shots.
    # No sparse vertex remapping is used in the authoring tool.
    $marker = 'measureComponents(component_errors, component_count, components, vertex_positions, vertex_count);'
    if (!$src.Contains($marker)) {throw 'Unexpected component pass.'}
    $src = $src.Insert($src.IndexOf($marker) + $marker.Length, @'

        if (vertex_lock)
            for (size_t vi=0; vi<vertex_count; ++vi)
                if (vertex_lock[vi] & (meshopt_SimplifyVertex_Lock | meshopt_SimplifyVertex_Priority))
                    component_errors[components[vi]] = FLT_MAX;
'@)
    [IO.File]::WriteAllText((Join-Path $build 'reduce.cpp'), $src)
    & $cl /nologo /LD /O2 /DNDEBUG /EHsc /MT /std:c++17 /utf-8 "/I$vc/include" "/I$kit/Include/$version/ucrt" "/I$kit/Include/$version/um" "/I$kit/Include/$version/shared" "/I$root" 'reduce.cpp' (Join-Path $PSScriptRoot 'Coverage.cpp') (Join-Path $root 'allocator.cpp') /link /out:meshreduce.dll /export:meshopt_simplifyWithAttributes "/libpath:$vc/lib/x64" "/libpath:$kit/Lib/$version/ucrt/x64" "/libpath:$kit/Lib/$version/um/x64"
    if ($LASTEXITCODE) {throw 'Build of meshreduce.dll failed.'}
}
finally {
    Pop-Location
    $env:PATH = $prev
}
