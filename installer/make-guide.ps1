# Fills the setup folder (out\Skippy-<version>, next to the setup program) with the install guides in
# Japanese and English (PDFs made with Edge from installer\guide) and, when they exist, the user guides from out\manual.
param([string]$Repo = (Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference = 'Stop'
$ver = [regex]::Match((Get-Content (Join-Path $PSScriptRoot 'Skippy.iss') -Raw), '#define AppVersion "([^"]+)"').Groups[1].Value
$out = Join-Path $Repo "out\Skippy-$ver"
$work = Join-Path $Repo 'out\installer\guide'
New-Item -ItemType Directory -Force -Path $work, $out | Out-Null
Copy-Item (Join-Path $PSScriptRoot 'guide\*') $work -Force
$edge = "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe" |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $edge) { throw 'Microsoft Edge not found' }
foreach ($l in 'JA', 'EN') {
    $page = Join-Path $work "guide-$($l.ToLower()).html"
    $html = [IO.File]::ReadAllText($page, [Text.Encoding]::UTF8).Replace('<!--VERSION-->', $ver)
    [IO.File]::WriteAllText($page, $html, (New-Object Text.UTF8Encoding $false))
    $pdf = Join-Path $out "Skippy-Install-Guide-$l.pdf"
    if (Test-Path $pdf) { Remove-Item $pdf }
    $p = Start-Process $edge -PassThru -Wait -ArgumentList '--headless', '--disable-gpu', "`"--user-data-dir=$work\edge`"", '--no-pdf-header-footer', "`"--print-to-pdf=$pdf`"", ([Uri]$page).AbsoluteUri
    if (-not (Test-Path $pdf)) { throw "The guide PDF was not made (Edge exit code $($p.ExitCode))" }
    $manual = Join-Path $Repo "out\manual\Skippy-Guide-$l.pdf"
    if (Test-Path $manual) { Copy-Item $manual $out -Force } else { Write-Warning "No user guide: $manual" }
}
Remove-Item (Join-Path $work 'edge') -Recurse -Force -ErrorAction SilentlyContinue
Write-Host "Guides: $out"
