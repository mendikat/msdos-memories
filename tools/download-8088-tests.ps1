# Descarga la suite SingleStepTests 8088 v2 (~730 MB) en testdata/8088/v2.
# Uso: powershell -File tools/download-8088-tests.ps1
$ErrorActionPreference = 'Stop'
$dest = Join-Path $PSScriptRoot '..\testdata\8088\v2'
New-Item -ItemType Directory -Force $dest | Out-Null

$files = Invoke-RestMethod 'https://api.github.com/repos/SingleStepTests/8088/contents/v2'
$pending = $files | Where-Object { -not (Test-Path (Join-Path $dest $_.name)) }
Write-Host "$($pending.Count) de $($files.Count) ficheros por descargar..."

if ($PSVersionTable.PSVersion.Major -ge 7) {
    $pending | ForEach-Object -ThrottleLimit 8 -Parallel {
        Invoke-WebRequest $_.download_url -OutFile (Join-Path $using:dest $_.name)
    }
} else {
    # Windows PowerShell 5.1 no tiene -Parallel: descarga secuencial.
    foreach ($f in $pending) { Invoke-WebRequest $f.download_url -OutFile (Join-Path $dest $f.name) }
}
Write-Host "Listo: $dest"
