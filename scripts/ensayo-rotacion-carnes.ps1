# Ejecutar tras compilar IntegrationTests. Los dos procesos usan la misma DLL ya compilada.
[CmdletBinding()]
param([ValidateSet("Debug", "Release")][string]$Configuracion = "Debug")

$ErrorActionPreference = "Stop"
$proyecto = Join-Path $PSScriptRoot "../tests/CaeManager.IntegrationTests"
$dll = (Resolve-Path -LiteralPath (Join-Path $proyecto "bin/$Configuracion/net10.0/CaeManager.IntegrationTests.dll")).Path
$caso = "Dos_instancias_que_confirman_la_misma_emergencia_solo_publican_una_clave"
$id = [Guid]::NewGuid().ToString("N")
$temporal = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path.TrimEnd([IO.Path]::DirectorySeparatorChar)
$destino = Join-Path $temporal "talveg-ensayo-$id"
$carpeta = New-Item -ItemType Directory -Path $destino
$anterior = $env:TALVEG_ENSAYO_DOS_PROCESOS
$puestoAnterior = $env:TALVEG_PUESTO_ENSAYO
$procesos = @()
$candado = $null

function Esperar-MarcaDeRotacion([string]$marca) {
    $tiempo = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path -LiteralPath (Join-Path $destino $marca))) {
        if ($tiempo.Elapsed.TotalMinutes -ge 1 -or ($procesos | Where-Object { $_.HasExited })) {
            throw "No se alcanzó la marca $marca del ensayo."
        }
        Start-Sleep -Milliseconds 25
    }
}

try {
    $env:TALVEG_ENSAYO_DOS_PROCESOS = $id
    foreach ($puesto in "a", "b") {
        $env:TALVEG_PUESTO_ENSAYO = $puesto
        $argumentos = @("vstest", ('"' + $dll + '"'), "--Tests:$caso")
        $procesos += Start-Process -FilePath "dotnet" -ArgumentList $argumentos -PassThru -WindowStyle Hidden
        if ($puesto -eq "a") {
            # El inicializador de IntegrationTests modifica roles del clúster de pruebas una vez por proceso.
            Esperar-MarcaDeRotacion "a-listo"
            $candado = [IO.File]::Open((Join-Path $destino "carnes.json.lock"), [IO.FileMode]::OpenOrCreate,
                [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        }
    }
    Esperar-MarcaDeRotacion "a-esperando"
    Esperar-MarcaDeRotacion "b-esperando"
    $candado.Dispose()
    $candado = $null
    foreach ($proceso in $procesos) {
        $proceso.WaitForExit()
        if ($proceso.ExitCode -ne 0) { throw "Fallo del proceso de prueba $($proceso.Id)." }
    }
    foreach ($marca in "a-fin", "b-fin") {
        if (-not (Test-Path -LiteralPath (Join-Path $destino $marca))) { throw "Falta la marca $marca del ensayo." }
    }
    Write-Output "Los dos procesos observaron una sola rotación y un rechazo."
}
finally {
    if ($null -ne $candado) { $candado.Dispose() }
    $env:TALVEG_ENSAYO_DOS_PROCESOS = $anterior
    $env:TALVEG_PUESTO_ENSAYO = $puestoAnterior
    foreach ($proceso in $procesos) {
        $proceso.WaitForExit()
        $proceso.Dispose()
    }
    $ruta = (Resolve-Path -LiteralPath $carpeta.FullName).Path
    if ($ruta -ne $destino -or (Split-Path -Parent $ruta) -ne $temporal -or
        ((Get-Item -LiteralPath $ruta).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "No se reconoce la carpeta temporal del ensayo."
    }
    Remove-Item -LiteralPath $ruta -Recurse -Force
}
