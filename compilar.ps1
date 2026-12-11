# Compila los dos puentes .NET. Hace falta el SDK de .NET 8 o superior.
# Si Tekla está en otra ruta:  .\compilar.ps1 -TeklaBin "D:\Tekla Structures\2026.0\bin" -TsdApiDir "D:\...\tools\ExportingFireCheckDataToUDA"
param(
    [string]$TeklaBin = "C:\Program Files\Tekla Structures\2026.0\bin",
    [string]$TsdApiDir = "C:\Program Files\Tekla\Structural\Structural Designer 2026\tools\ExportingFireCheckDataToUDA"
)
$ErrorActionPreference = "Stop"
$raiz = Split-Path -Parent $MyInvocation.MyCommand.Path
Get-Process TeklaBridge, TsdBridge -ErrorAction SilentlyContinue | Stop-Process -Force
if (Test-Path "$TeklaBin\Tekla.Structures.Model.dll") {
    dotnet build "$raiz\puentes\TeklaBridge" -c Release -v q -p:TeklaBin="$TeklaBin"
    if ($LASTEXITCODE -ne 0) { throw "No compila TeklaBridge" }
} else { Write-Warning "Tekla Structures no esta en $TeklaBin - no se compila TeklaBridge." }
if (Test-Path "$TsdApiDir\TSD.API.Remoting.dll") {
    dotnet build "$raiz\puentes\TsdBridge" -c Release -v q -p:TsdApiDir="$TsdApiDir"
    if ($LASTEXITCODE -ne 0) { throw "No compila TsdBridge" }
} else { Write-Warning "La API de Structural Designer no esta en $TsdApiDir - no se compila TsdBridge." }
if (-not (Test-Path "$raiz\.venv")) {
    uv venv "$raiz\.venv"
    uv pip install --python "$raiz\.venv\Scripts\python.exe" -e "$raiz[dev]"
}
Write-Host "Listo. Reinicia Claude Code para que recargue el servidor."
