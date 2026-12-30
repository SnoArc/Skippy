# Stages everything the Skippy installer ships into out\installer\stage (no AI CLIs and no local LLM:
# those are optional and installed later from Settings, only when the user presses Install).
param(
    [string]$Repo = (Split-Path -Parent $PSScriptRoot),
    [string]$OcrDir = $(if ($env:SKIPPY_OCR) { $env:SKIPPY_OCR } else { Join-Path (Split-Path -Parent $PSScriptRoot | Split-Path -Parent) 'Cpp\DrawingOcr\out\build\x64-release' })
)
$ErrorActionPreference = 'Stop'
$stage = Join-Path $Repo 'out\installer\stage'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stage | Out-Null

function Copy-Tree($from, $to, [string[]]$exclude = @()) {
    if (-not (Test-Path $from)) { throw "Missing: $from" }
    New-Item -ItemType Directory -Force -Path $to | Out-Null
    robocopy $from $to /E /NFL /NDL /NJH /NJS /NP /XF *.pdb *.ilk *.lib *.exp $exclude | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed ($LASTEXITCODE): $from" }
}

# 1. Skippy + Qt runtime (no test programs, no build files)
$rel = Join-Path $Repo 'out\build\x64-release'
Copy-Item (Join-Path $rel 'Skippy.exe') $stage
Get-ChildItem $rel -Filter *.dll | Copy-Item -Destination $stage
Copy-Tree (Join-Path $rel 'platforms') (Join-Path $stage 'platforms')
Copy-Tree (Join-Path $rel 'styles') (Join-Path $stage 'styles')
foreach ($d in 'imageformats', 'tls', 'networkinformation', 'generic') {   # only there when Qt's own tool put them there
    if (Test-Path (Join-Path $rel $d)) { Copy-Tree (Join-Path $rel $d) (Join-Path $stage $d) }
}

# 2. Servers, each in its own folder (their .NET DLL versions differ)
Copy-Tree (Join-Path $Repo 'local_mcp\LocalFiles.Mcp\bin\x64\Release\net472') (Join-Path $stage 'local_mcp')
Copy-Tree (Join-Path $Repo 'local_mcp\RagServer\bin\Release\net472') (Join-Path $stage 'rag')
# Helper that runs beside LocalFiles.Mcp.exe: index update at logon (same DLLs)
foreach ($f in 'LocalFiles.Startup\bin\x64\Release\net472\LocalFiles.Startup.exe', 'LocalFiles.Startup\bin\x64\Release\net472\LocalFiles.Startup.exe.config') {
    Copy-Item (Join-Path $Repo "local_mcp\$f") (Join-Path $stage 'local_mcp')
}

# 3. RAG models (no personal knowledge base, no caches)
$be = Join-Path $stage 'backend'
New-Item -ItemType Directory -Force -Path $be | Out-Null
Copy-Tree (Join-Path $Repo 'backend\models') (Join-Path $be 'models')

# DrawingOcr reads attached and scanned PDFs. models\plan (98 MB, floor plans, --plans) is not used by Skippy.
$ocr = Join-Path $stage 'DrawingOcr'
New-Item -ItemType Directory -Force -Path $ocr | Out-Null
if (-not (Test-Path (Join-Path $OcrDir 'DrawingOcr.exe'))) { throw "DrawingOcr is not built: $OcrDir" }
Copy-Item (Join-Path $OcrDir 'DrawingOcr.exe') $ocr
Get-ChildItem $OcrDir -Filter *.dll | Copy-Item -Destination $ocr
Copy-Tree (Join-Path $OcrDir 'models\ocr') (Join-Path $ocr 'models\ocr')

# 4. Microsoft Visual C++ runtime installer (Skippy, RagServer, DrawingOcr and llama-server need it). It is run by
#    the setup program and not installed itself, so it stays outside the stage folder.
$vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -property installationPath
$redist = Get-ChildItem (Join-Path $vs 'VC\Redist\MSVC') -Recurse -Filter vc_redist.x64.exe |
    Sort-Object { [version]$_.VersionInfo.FileVersion } | Select-Object -Last 1
if (-not $redist) { throw 'vc_redist.x64.exe not found in Visual Studio' }
if ((Get-AuthenticodeSignature $redist.FullName).Status -ne 'Valid') { throw "Bad signature: $($redist.FullName)" }
Copy-Item $redist.FullName (Join-Path $Repo 'out\installer\vc_redist.x64.exe') -Force

# Every file the program looks for in the installed layout must be there.
foreach ($f in 'Skippy.exe', 'platforms\qwindows.dll', 'local_mcp\LocalFiles.Mcp.exe', 'local_mcp\LocalFiles.Startup.exe',
    'local_mcp\e_sqlite3.dll', 'rag\RagServer.exe', 'rag\onnxruntime.dll',
    'DrawingOcr\DrawingOcr.exe', 'DrawingOcr\DirectML.dll', 'DrawingOcr\models\ocr\PP-OCRv6_medium_rec.onnx',
    'backend\models\multilingual-e5-small\model.onnx', 'backend\models\multilingual-e5-small\tokenizer.json',
    'backend\models\japanese-reranker-xsmall-v2\model.onnx', 'backend\models\japanese-reranker-xsmall-v2\tokenizer.json') {
    if (-not (Test-Path (Join-Path $stage $f))) { throw "Not staged: $f" }
}

$size = (Get-ChildItem $stage -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("Staged {0:N0} MB in {1}" -f $size, $stage)
