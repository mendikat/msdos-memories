# Descarga la suite SingleStepTests 80386 en modo real (~600 MB, formato MOO) en testdata/80386.
# Uso: powershell -File tools/download-80386-tests.ps1
$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot '..\testdata\80386'
$dest = Join-Path $root 'v1_ex_real_mode'
New-Item -ItemType Directory -Force $dest | Out-Null

$raw = 'https://raw.githubusercontent.com/SingleStepTests/80386/main'
foreach ($f in '80386.csv', 'revocation_list.txt') { Invoke-WebRequest "$raw/$f" -OutFile (Join-Path $root $f) }

$files = Invoke-RestMethod 'https://api.github.com/repos/SingleStepTests/80386/contents/v1_ex_real_mode'
$pending = $files | Where-Object { -not (Test-Path (Join-Path $dest $_.name)) }
Write-Host "$($pending.Count) de $($files.Count) ficheros por descargar..."

if ($PSVersionTable.PSVersion.Major -ge 7) {
    $pending | ForEach-Object -ThrottleLimit 8 -Parallel {
        Invoke-WebRequest $_.download_url -OutFile (Join-Path $using:dest $_.name)
    }
} else {
    foreach ($f in $pending) { Invoke-WebRequest $f.download_url -OutFile (Join-Path $dest $f.name) }
}
Write-Host "Listo: $dest"
