<#
.SYNOPSIS
    Preflight local antes de abrir una PR: lo que el CI rechazaria despues, aqui y ahora.

.DESCRIPTION
    Espeja .github/workflows/ci.yml (jobs "compilacion-y-unitarios", que incluye los tests
    bUnit, y "formato"), sin anadir pasos propios:
      1. dotnet build-server shutdown (sin servidores de compilacion viejos).
      2. dotnet build CaeManager.slnx -warnaserror -nodeReuse:false. Compila TODA la solucion,
         incluidos tests/CaeManager.IntegrationTests y tests/CaeManager.E2ETests (solo compilar).
      3. dotnet format CaeManager.slnx --no-restore --verify-no-changes (mismas banderas del CI).
      4. Tests Domain, Application, Architecture y Web (bUnit). Con -Rapido: Architecture mas los
         proyectos de test tocados (carpeta de tests o su proyecto de src, por git diff
         <remoto>/main...HEAD y cambios sin commitear; sin base fiable, todos); si cambia un fichero de build global
         (*.props, *.targets, *.slnx, .config) corren todos.
      5. Pista de E2E: clases de tests/CaeManager.E2ETests que mencionan las rutas @page o los
         ficheros tocados. No las ejecuta.
    Nunca ejecuta la suite de integracion (necesita PostgreSQL y el turno de la base).
    Los tests corren con --no-build sobre lo compilado en el paso 2.

    Salida: PASA / FALLA / OMITIDO por paso y codigo de salida distinto de 0 si algo falla.
    El log completo de cada paso queda en una carpeta propia de cada ejecucion,
    %TEMP%\preflight\<carpeta-del-worktree>-<yyyyMMdd-HHmmss>-<PID>\, que el resumen imprime.
    Asi varios worktrees (o dos ejecuciones del mismo) pueden correr a la vez sin pisarse el log.
    PASA/FALLA de cada paso sale del codigo de salida de su proceso, nunca de leer un log.

.PARAMETER Rapido
    Solo Architecture mas los proyectos de test tocados respecto al main del remoto vivo
    (el de Resolve-RemotoDelRepositorio en scripts/preflight-pr.ps1).

.EXAMPLE
    pwsh -File scripts/preflight.ps1 -Rapido
    powershell -ExecutionPolicy Bypass -File scripts\preflight.ps1
#>
param([switch]$Rapido)

$ErrorActionPreference = 'Continue'
Set-Location (Split-Path -Parent $PSScriptRoot)
$raiz = (Get-Location).Path
$raizLogs = Join-Path $env:TEMP 'preflight'
# Carpeta de logs unica por ejecucion: worktree + marca de tiempo + PID. Nunca se comparte ni se reutiliza.
$carpetaWorktree = (Split-Path -Leaf $raiz) -replace '[^\w.-]+', '-'
$logs = Join-Path $raizLogs ('{0}-{1}-{2}' -f $carpetaWorktree, (Get-Date -Format 'yyyyMMdd-HHmmss'), $PID)
New-Item -ItemType Directory -Force $logs | Out-Null
Get-ChildItem -LiteralPath $logs -File -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
# Limpieza de carpetas de ejecuciones viejas (>7 dias); nunca las recientes, que pueden estar en uso.
Get-ChildItem -LiteralPath $raizLogs -ErrorAction SilentlyContinue |
    Where-Object { $_.PSIsContainer -or $_.Extension -eq '.log' } |
    Where-Object { $_.LastWriteTime -lt (Get-Date).AddDays(-7) } |
    ForEach-Object { try { Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction Stop } catch {} }
$resultados = New-Object System.Collections.ArrayList

function Invoke-Paso([string]$Nombre, [string]$Comando) {
    $log = Join-Path $logs (($Nombre -replace '[^\w]+', '-') + '.log')
    $reloj = [Diagnostics.Stopwatch]::StartNew()
    # El veredicto es el codigo de salida de ESTE proceso (cmd.exe /s /c con su redireccion al log propio),
    # leido de su objeto Process; el log solo sirve para mostrar errores tras un fallo.
    $psi = New-Object Diagnostics.ProcessStartInfo
    $psi.FileName = 'cmd.exe'
    $psi.Arguments = "/d /s /c `"$Comando > `"$log`" 2>&1`""
    $psi.UseShellExecute = $false
    $psi.WorkingDirectory = $raiz
    $proc = [Diagnostics.Process]::Start($psi)
    $proc.WaitForExit()
    $codigo = $proc.ExitCode
    $proc.Dispose()
    $ok = ($codigo -eq 0)
    $s = [int]$reloj.Elapsed.TotalSeconds
    [void]$resultados.Add([pscustomobject]@{ Paso = $Nombre; Estado = $(if ($ok) { 'PASA' } else { 'FALLA' }); Segundos = $s })
    if (-not $ok) {
        Write-Host "--- $Nombre : FALLA (codigo de salida $codigo, log: $log)" -ForegroundColor Red
        if (Test-Path -LiteralPath $log) {
            Get-Content -LiteralPath $log | Select-String -Pattern 'error|Failed|Con error' |
                ForEach-Object { $_.Line.Trim() } | Select-Object -Unique -First 25 | ForEach-Object { Write-Host "    $_" }
        }
    } else { Write-Host "OK  $Nombre ($s s)" -ForegroundColor Green }
    return $ok
}

function Add-Omitido([string]$Nombre, [string]$Motivo) {
    [void]$resultados.Add([pscustomobject]@{ Paso = $Nombre; Estado = "OMITIDO ($Motivo)"; Segundos = 0 })
}

# Ficheros tocados: rama respecto al main del remoto vivo del repositorio mas lo aun sin commitear (tambien
# ficheros nuevos). El remoto sale de la misma regla que scripts/preflight-pr.ps1 (Resolve-RemotoDelRepositorio):
# `origin` de los clones de la ROG sigue en HydraProyect, deshabilitado desde 2026-11-30, y su origin/main ya no
# avanza; medir contra el daba por tocado todo lo fusionado despues, o por no tocado lo que ya no existe alli.
# Sin base fiable (sin remoto, fetch fallido o diff fallido) no se adivina: -Rapido corre todos los proyectos.
. (Join-Path $PSScriptRoot 'preflight-pr.ps1')
$baseDiff = $null
# Solo -Rapido decide algo con la base (el completo corre todo): solo entonces se sale a la red. La referencia
# se fija con refspec explicito y nombre completo (refs/remotes/...), para que una rama local llamada
# <remoto>/main o un remoto sin la refspec por defecto no den un diff vacio.
$remotoRepo = Resolve-RemotoDelRepositorio @(Get-RemotosGit)
if (-not $Rapido) { $remotoRepo = $null }   # sin -Rapido no hace falta base: sin fetch
elseif (-not $remotoRepo) {
    Write-Host 'AVISO: ningun remoto apunta a christophercastrop/Project-Hydra ni se llama personal.' -ForegroundColor Yellow
}
else {
    git fetch --quiet --no-tags $remotoRepo "+refs/heads/main:refs/remotes/$remotoRepo/main" 2>$null
    if ($LASTEXITCODE -ne 0) { Write-Host "AVISO: git fetch $remotoRepo main ha fallado." -ForegroundColor Yellow }
    else { $baseDiff = "refs/remotes/$remotoRepo/main" }
}
$tocadosRama = @()
if ($baseDiff) {
    # --no-renames: un fichero movido entre proyectos cuenta como tocado en el origen y en el destino.
    $tocadosRama = @(git diff --name-only --no-renames "$baseDiff...HEAD" 2>$null)
    if ($LASTEXITCODE -ne 0) { Write-Host "AVISO: git diff $baseDiff...HEAD ha fallado." -ForegroundColor Yellow; $baseDiff = $null }
}
$sinBase = -not $baseDiff
if ($sinBase -and $Rapido) { Write-Host 'AVISO: sin base para el diff, -Rapido corre todos los proyectos de test.' -ForegroundColor Yellow }
$tocados = $tocadosRama + @(git diff --name-only --no-renames HEAD) + @(git ls-files --others --exclude-standard) |
    Where-Object { $_ } | Sort-Object -Unique

# 1-2. Servidores de compilacion y build de toda la solucion
[void](Invoke-Paso 'build-server shutdown' 'dotnet build-server shutdown')
$compila = Invoke-Paso 'Compilar solucion (-warnaserror)' 'dotnet build CaeManager.slnx -warnaserror -nodeReuse:false'

# 3. Formato, igual que el job "formato" del CI (tras compilar ya esta restaurado)
[void](Invoke-Paso 'Formato (dotnet format)' 'dotnet format CaeManager.slnx --no-restore --verify-no-changes')

# 4. Tests unitarios
$proyectos = [ordered]@{
    'Domain'       = @('tests/CaeManager.Domain.Tests', 'src/CaeManager.Domain')
    'Application'  = @('tests/CaeManager.Application.Tests', 'src/CaeManager.Application')
    'Architecture' = @('tests/CaeManager.Architecture.Tests', $null)
    'Web'          = @('tests/CaeManager.Web.Tests', 'src/CaeManager.Web')
}
$globales = $sinBase -or [bool]($tocados | Where-Object { $_ -match '(^|/)(Directory\.[^/]+|[^/]+\.(props|targets|slnx))$|^\.config/' })
foreach ($nombre in $proyectos.Keys) {
    $carpeta, $fuente = $proyectos[$nombre]
    $paso = "Tests de $nombre"
    $toca = $globales -or [bool]($tocados | Where-Object { $_.StartsWith("$carpeta/") -or ($fuente -and $_.StartsWith("$fuente/")) })
    if ($Rapido -and $nombre -ne 'Architecture' -and -not $toca) { Add-Omitido $paso '-Rapido: sin cambios'; continue }
    if (-not $compila) { Add-Omitido $paso 'no compila'; continue }
    [void](Invoke-Paso $paso "dotnet test $carpeta --no-build")
}

# 5. Pista de E2E (no se ejecutan): clases que mencionan rutas @page o ficheros tocados
$e2e = Get-ChildItem tests/CaeManager.E2ETests -Filter *.cs -Recurse -File | Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' }
$pistas = New-Object System.Collections.Generic.HashSet[string]
foreach ($f in ($tocados | Where-Object { $_ -match '\.(razor|cs)$' -and (Test-Path $_) })) {
    if ($f -like 'tests/CaeManager.E2ETests/*') { [void]$pistas.Add($f); continue }
    # Pagina con @page: sus rutas (las que los E2E navegan). Resto de ficheros: su nombre como palabra.
    $patrones = @()
    if ($f -like '*.razor') {
        foreach ($m in (Select-String -Path $f -Pattern '^@page\s+"([^"{]+)')) {
            $r = $m.Matches[0].Groups[1].Value.TrimEnd('/')
            if ($r.Length -ge 3) { $patrones += [regex]::Escape($r) + '\b' }
        }
    }
    if ($patrones.Count -eq 0) { $patrones = @('\b' + [IO.Path]::GetFileNameWithoutExtension($f) + '\b') }
    foreach ($p in $patrones) {
        $e2e | Select-String -Pattern $p -CaseSensitive -List | ForEach-Object { [void]$pistas.Add($_.Path.Substring((Get-Location).Path.Length + 1).Replace('\', '/')) }
    }
}
Write-Host "`nE2E posiblemente afectados (pista, no se ejecutan):"
if ($pistas.Count -eq 0) { Write-Host '    ninguno detectado' } else { $pistas | Sort-Object | ForEach-Object { Write-Host "    $_" } }

# 6. Resumen
Write-Host "`n=== Resumen preflight$(if ($Rapido) { ' (-Rapido)' }) ==="
$resultados | ForEach-Object { '{0,-36} {1,-34} {2,5} s' -f $_.Paso, $_.Estado, $_.Segundos } | Write-Host
Write-Host "Logs de esta ejecucion: $logs"
$fallos = @($resultados | Where-Object { $_.Estado -eq 'FALLA' }).Count
if ($fallos -gt 0) { Write-Host "`nPREFLIGHT: FALLA ($fallos paso/s)" -ForegroundColor Red; exit 1 }
Write-Host "`nPREFLIGHT: PASA" -ForegroundColor Green
exit 0