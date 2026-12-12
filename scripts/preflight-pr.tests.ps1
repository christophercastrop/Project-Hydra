<#
.SYNOPSIS
    Pruebas de scripts/preflight-pr.ps1: la gobernanza del cuerpo y la guarda de proyectos de test.

.DESCRIPTION
    Sin red y sin dotnet: cuerpo, ficheros y autor son datos sinteticos. Los casos son los de
    scripts/verificar-gobernanza-pr.tests.sh (los mismos incidentes reales: #674, #673, #678, #688, #828).
      - Siempre: cada caso comprueba el veredicto esperado del espejo PowerShell.
      - Con -ContraSh: ademas ejecuta scripts/verificar-gobernanza-pr.sh (la AUTORIDAD) con el mismo caso y exige
        el mismo codigo de salida, la misma secuencia de etiquetas OK/PROBLEMA y el mismo contador de problemas.
        Si el .sh cambia una regla y el espejo no, este test se pone en rojo. Corre en CI
        (.github/workflows/gobernanza-pr-tests.yml, donde hay bash y pwsh). Sin bash en el PATH, -ContraSh sale
        con codigo 2 en vez de dar una paridad falsa; sin -ContraSh solo comprueba el espejo.
      - La guarda Assert-ProyectoDeTestPermitido rechaza Integration y E2E y solo admite los cuatro proyectos unitarios.
      - Test-CambiosSeguidos (salto a la Dell), contra un repositorio git desechable: un fichero sin seguimiento no
        impide el salto; uno seguido modificado, en el indice o borrado, si.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\preflight-pr.tests.ps1
    pwsh -File scripts/preflight-pr.tests.ps1 -ContraSh
#>
[CmdletBinding()]
param([switch]$ContraSh)

$ErrorActionPreference = 'Stop'
if ($ContraSh -and -not (Get-Command bash -ErrorAction SilentlyContinue)) {
    Write-Host 'USO: -ContraSh necesita bash en el PATH (es el verificador autoritativo); sin bash, ejecuta el script sin -ContraSh.' -ForegroundColor Red
    exit 2
}
. (Join-Path $PSScriptRoot 'preflight-pr.ps1')

$raizRepo = Split-Path -Parent $PSScriptRoot
$verificadorSh = Join-Path $PSScriptRoot 'verificar-gobernanza-pr.sh'
$tmp = Join-Path ([IO.Path]::GetTempPath()) ('preflight-pr-tests-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp | Out-Null
$o = [string][char]0x00F3     # o con tilde: el script de pruebas es ASCII
$ap = [string][char]0x00AA    # ordinal femenino (2a pasada)
$raya = [string][char]0x2014  # raya
$fallos = 0
$pruebas = 0
$utf8 = New-Object Text.UTF8Encoding($false)

# Cargar solo las funciones de preflight.ps1, sin ejecutar su preflight, en un ambito desechable.
$pruebas++
$pisadas = @(& {
    $ruta = Join-Path $PSScriptRoot 'preflight.ps1'
    $ast = [Management.Automation.Language.Parser]::ParseFile($ruta, [ref]$null, [ref]$null)
    $antes = @{}
    foreach ($f in $ast.EndBlock.Statements) {
        if ($f -is [Management.Automation.Language.FunctionDefinitionAst]) {
            . ([scriptblock]::Create($f.Extent.Text))
            $antes[$f.Name] = (Get-Item "Function:$($f.Name)").ScriptBlock
        }
    }
    if (-not $antes.ContainsKey('Add-Omitido')) { throw 'No se cargo Add-Omitido de preflight.ps1' }
    . (Join-Path $PSScriptRoot 'preflight-pr.ps1')
    $antes.Keys | Where-Object { (Get-Item "Function:$_").ScriptBlock -ne $antes[$_] }
})
if ($pisadas.Count) {
    Write-Host "FALLO: preflight-pr.ps1 sobrescribe funciones de preflight.ps1: $pisadas" -ForegroundColor Red
    $fallos++
}
else { Write-Host 'OK: cargar preflight-pr.ps1 conserva las funciones de preflight.ps1' }

function Convert-AEtiquetas([string[]]$Lineas) {
    $etiquetas = New-Object System.Collections.Generic.List[string]
    foreach ($l in $Lineas) {
        if ($l -match '^(OK|PROBLEMA)\b') { $etiquetas.Add($Matches[1]) }
        elseif ($l -match '^Problemas: \d+$') { $etiquetas.Add($l.Trim()) }
    }
    return ($etiquetas.ToArray() -join ',')
}

function Invoke-Caso {
    param(
        [string]$Descripcion,
        [int]$Esperado,
        [string[]]$Cuerpo,
        [string[]]$Ficheros,
        [string]$Autor = 'dependabot[bot]',
        [string]$Menciona = ''
    )
    $script:pruebas++
    $textoCuerpo = (($Cuerpo -join "`n") + "`n")
    $r = Invoke-GobernanzaCuerpoPr -Cuerpo $textoCuerpo -Ficheros $Ficheros -Autor $Autor
    $codigo = if ($r.Problemas -gt 0) { 1 } else { 0 }
    $errores = New-Object System.Collections.Generic.List[string]
    if ($codigo -ne $Esperado) { $errores.Add("codigo esperado $Esperado, obtenido $codigo") }
    if ($Menciona -ne '' -and (($r.Lineas -join "`n") -notmatch [regex]::Escape($Menciona))) {
        $errores.Add("la salida no menciona '$Menciona'")
    }
    if ($ContraSh) {
        $id = [Guid]::NewGuid().ToString('N')
        $fCuerpo = Join-Path $tmp "cuerpo-$id.txt"
        $fFich = Join-Path $tmp "ficheros-$id.txt"
        [IO.File]::WriteAllText($fCuerpo, $textoCuerpo, $utf8)
        [IO.File]::WriteAllText($fFich, ((($Ficheros -join "`n") + "`n")), $utf8)
        $args2 = @($verificadorSh, $fCuerpo, $fFich)
        if ($Autor -ne '') { $args2 += $Autor }
        $ErrorActionPreference = 'Continue'   # el stderr de un nativo no debe lanzar excepcion
        $salidaSh = @(& bash @args2 2>&1 | ForEach-Object { "$_" })
        $codigoSh = $LASTEXITCODE
        $ErrorActionPreference = 'Stop'
        if ($codigoSh -ne $codigo) { $errores.Add("PARIDAD: el .sh sale con $codigoSh y el espejo con $codigo") }
        $etSh = Convert-AEtiquetas $salidaSh
        $etPs = Convert-AEtiquetas $r.Lineas
        if ($etSh -ne $etPs) { $errores.Add("PARIDAD: etiquetas del .sh '$etSh' frente a las del espejo '$etPs'") }
    }
    if ($errores.Count -gt 0) {
        Write-Host "FALLO: $Descripcion" -ForegroundColor Red
        $errores | ForEach-Object { Write-Host "    $_" -ForegroundColor Red }
        $r.Lineas | ForEach-Object { Write-Host "    | $_" }
        $script:fallos++
    }
    else { Write-Host "OK: $Descripcion" }
}

$roles = 'deploy/bootstrap/roles-de-cluster.sql'
$neutros = @('src/Foo.cs')
$rev = "## Revisi${o}n Codex"
# Lineas que toda seccion de revision valida lleva ademas del veredicto (endurecimiento del 2026-10-26).
$revL = 'Revisor: Codex'
$refL = 'Refutacion: intente saltarme el filtro de tenant con un id de otro tenant'
$nb = [string][char]0x00A0     # espacio de no separacion: NO es espacio ASCII (el .sh y este espejo coinciden)
$nfdO = 'o' + [string][char]0x0301   # o + acento combinante (NFD)

Write-Host '=== Regla 1: paso operativo de roles de cluster (aislada de la regla 2) ==='
Invoke-Caso 'toca roles-de-cluster.sql sin seccion: falla' 1 @('## Resumen', 'Anade un rol nuevo.') @($roles, 'src/Foo.cs') -Menciona 'Paso operativo en servidores'
Invoke-Caso 'seccion presente pero solo nombra staging: falla' 1 @('## Paso operativo en servidores', 'Aplicar en staging con psql.') @($roles)
Invoke-Caso 'seccion presente pero solo nombra produccion: falla' 1 @('## Paso operativo en servidores', "Aplicar en producci${o}n con psql.") @($roles)
Invoke-Caso 'seccion presente pero vacia: falla' 1 @('## Paso operativo en servidores', '', '## Otra seccion', 'texto') @($roles)
Invoke-Caso 'seccion completa (staging y produccion): pasa' 0 @('## Resumen', 'cambio', '', '## Paso operativo en servidores', "Ejecutar el GRANT en staging y en producci${o}n antes de desplegar.") @($roles, 'deploy/bootstrap/otro.sql')
Invoke-Caso "'produccion' sin tilde tambien cuenta" 0 @('## Paso operativo en servidores', 'Aplicar en staging y produccion.') @($roles)
Invoke-Caso 'no toca roles-de-cluster.sql: la regla no aplica' 0 @('## Resumen', 'Cambio cualquiera.') @('src/Foo.cs', 'tests/FooTests.cs')
Invoke-Caso 'fichero de nombre parecido no dispara la regla' 0 @('## Resumen', 'Cambio cualquiera.') @('deploy/bootstrap/roles-de-cluster-otro.sql')

Write-Host '=== Rename, limite de paginacion, tabulador ==='
Invoke-Caso 'rename de roles-de-cluster.sql (visto por previous_filename) si dispara' 1 @('## Resumen', 'Renombra el fichero de roles.') @('deploy/bootstrap/roles-de-cluster-2027.sql', $roles)
$muchos3000 = 0..2999 | ForEach-Object { "src/Archivo$_.cs" }
$muchos2999 = 0..2998 | ForEach-Object { "src/Archivo$_.cs" }
Invoke-Caso '3000 ficheros o mas: falla cerrado' 1 @('## Resumen', 'PR enorme.') $muchos3000 -Menciona 'trunca'
Invoke-Caso '2999 ficheros: no dispara el limite' 0 @('## Resumen', 'PR grande pero no al limite.') $muchos2999
Invoke-Caso "'##<TAB>Otra seccion' cierra la seccion objetivo (queda vacia): falla" 1 @('## Paso operativo en servidores', "##`tOtra secci${o}n", 'Aplicar en staging y en produccion.') @($roles)
Invoke-Caso 'titulo con espacios finales y CRLF se reconoce' 0 @("## Paso operativo en servidores  `r", "Aplicar en staging y produccion.`r") @($roles)

Write-Host '=== Regla 2: revision Codex en el cuerpo ==='
Invoke-Caso 'sin seccion de revision Codex: falla' 1 @('## Resumen', 'Cambio cualquiera.') $neutros -Autor '' -Menciona 'Revision Codex'
Invoke-Caso "marcador 'resultado abajo' sin rellenar: falla" 1 @($rev, "2$ap pasada $raya (resultado abajo)") $neutros -Autor '' -Menciona 'resultado abajo'
Invoke-Caso "'resultado' y 'abajo' con varios espacios: sigue fallando" 1 @($rev, 'resultado    abajo') $neutros -Autor ''
Invoke-Caso "marcador 'pendiente': falla" 1 @($rev, 'pendiente de ejecutar') $neutros -Autor ''
Invoke-Caso "nombre de estado 'Pendiente' con inicial mayuscula: falla" 1 @($rev, 'Estado: Pendiente') $neutros -Autor ''
Invoke-Caso "marcador 'TODO': falla" 1 @($rev, 'TODO: pedirle a Codex que revise esto') $neutros -Autor ''
Invoke-Caso "'todo' en minusculas no es un marcador" 0 @($rev, $revL, $refL, 'Codex reviso todo el diff, sin hallazgos.') $neutros -Autor ''
Invoke-Caso "'independiente' no dispara 'pendiente'" 0 @($rev, $revL, $refL, 'El hallazgo es independiente del diseno actual; aceptados 0, rechazados 1.') $neutros -Autor ''
Invoke-Caso "'pendientes' dentro de una frase real no es marcador (#828)" 0 @($rev, $revL, $refL, 'Sin hallazgos nuevos pendientes de esta pasada.') $neutros -Autor ''
Invoke-Caso 'hallazgos aceptados y rechazados: pasa' 0 @($rev, $revL, $refL, 'Hallazgos: aceptados 1, rechazados 1', '- Aceptado: falta validar el tenant objetivo en el comando.', '- Rechazado: el guardarrail de RLS ya cubre ese camino (falso positivo).') $neutros -Autor ''
# Endurecimiento del 2026-10-26: "sin hallazgos" a secas ya no basta (antes pasaba).
Invoke-Caso "'sin hallazgos' sola: falla" 1 @($rev, 'sin hallazgos') $neutros -Autor '' -Menciona 'Revisor'
Invoke-Caso 'revisor, refutacion y sin hallazgos: pasa' 0 @($rev, $revL, $refL, 'sin hallazgos') $neutros -Autor ''
Invoke-Caso "recuento 'aceptados 2, rechazados 0': pasa" 0 @($rev, $revL, $refL, 'Hallazgos: aceptados 2, rechazados 0') $neutros -Autor ''
Invoke-Caso 'revisor-puente, vineta e Intentos de refutacion: pasa' 0 @($rev, '- Revisor: revisor-puente', "- Intentos de refutaci${o}n: ruta alternativa por el job", 'sin hallazgos') $neutros -Autor ''
Invoke-Caso "'Refutacion' sin tilde: pasa" 0 @($rev, $revL, 'Refutacion: estado degradado sin tenant', 'sin hallazgos') $neutros -Autor ''
Invoke-Caso "'Refutaci${o}n' con tilde: pasa" 0 @($rev, $revL, "Refutaci${o}n: estado degradado sin tenant", 'sin hallazgos') $neutros -Autor ''
Invoke-Caso "Codex nombrado en prosa pero sin linea 'Revisor:': falla" 1 @($rev, 'Lo reviso Codex.', $refL, 'sin hallazgos') $neutros -Autor ''
Invoke-Caso "'Revisor:' que no es revisor-puente ni Codex: falla" 1 @($rev, 'Revisor: yo mismo', $refL, 'sin hallazgos') $neutros -Autor ''
Invoke-Caso 'negar a Codex en la linea de revisor no cuenta: falla' 1 @($rev, 'Revisor: no se uso Codex', $refL, 'sin hallazgos') $neutros -Autor ''
Invoke-Caso 'sin linea de refutacion: falla' 1 @($rev, $revL, 'sin hallazgos') $neutros -Autor '' -Menciona 'refutar'
Invoke-Caso "'Refutacion:' vacia: falla" 1 @($rev, $revL, 'Refutacion:', 'sin hallazgos') $neutros -Autor ''
Invoke-Caso "'Refutacion:' con solo un comentario HTML: falla" 1 @($rev, $revL, 'Refutacion: <!-- luego -->', 'sin hallazgos') $neutros -Autor ''
Invoke-Caso 'sin veredicto contable: falla' 1 @($rev, $revL, $refL, 'Todo correcto.') $neutros -Autor '' -Menciona 'veredicto'
Invoke-Caso "recuento sin numeros ('aceptados y rechazados'): falla" 1 @($rev, $revL, $refL, 'Hay aceptados y rechazados.') $neutros -Autor ''

# --- Endurecimiento: formatos legitimos que deben pasar (revision adversarial 2026-10-26)
Invoke-Caso 'negrita en revisor y refutacion, con vineta: pasa' 0 @($rev, '- **Revisor:** Codex', '- **Refutacion:** probe un id de otro tenant', 'sin hallazgos') $neutros -Autor ''
Invoke-Caso "negrita con los dos puntos fuera ('**Revisor**: Codex'): pasa" 0 @($rev, '**Revisor**: Codex', $refL, 'sin hallazgos') $neutros -Autor ''
Invoke-Caso 'revisor entre comillas invertidas: pasa' 0 @($rev, 'Revisor: `Codex`', $refL, 'sin hallazgos') $neutros -Autor ''
Invoke-Caso 'cita (>) y lista numerada: pasa' 0 @($rev, '> Revisor: Codex', '1. Refutacion: ruta alternativa por el job', 'sin hallazgos') $neutros -Autor ''
Invoke-Caso 'recuento con el orden invertido: pasa' 0 @($rev, $revL, $refL, 'Rechazados 1, aceptados 2') $neutros -Autor ''
Invoke-Caso 'recuento con numeros intermedios (gravedad): pasa' 0 @($rev, $revL, $refL, 'Aceptados: 3 (1 grave), rechazados: 0') $neutros -Autor ''
Invoke-Caso 'dos comentarios HTML en la linea de refutacion: el texto de en medio cuenta' 0 @($rev, $revL, 'Refutacion: <!-- a --> probe el bypass <!-- b -->', 'sin hallazgos') $neutros -Autor ''
Invoke-Caso "'Refutacion' en NFD (o + U+0301): pasa" 0 @($rev, $revL, "Refutaci${nfdO}n: estado degradado sin tenant", 'sin hallazgos') $neutros -Autor ''
Invoke-Caso 'fin de linea CRLF en todas las lineas: pasa' 0 @("$rev`r", "$revL`r", "$refL`r", "sin hallazgos`r") $neutros -Autor ''

# --- Endurecimiento: lo que debe seguir fallando
Invoke-Caso "'Codexx' no es Codex: falla" 1 @($rev, 'Revisor: Codexx', $refL, 'sin hallazgos') $neutros -Autor ''
Invoke-Caso "'revisor-puentex' no es revisor-puente: falla" 1 @($rev, 'Revisor: revisor-puentex', $refL, 'sin hallazgos') $neutros -Autor ''
Invoke-Caso "refutacion en negrita pero vacia ('**Refutacion:**'): falla" 1 @($rev, $revL, '**Refutacion:**', 'sin hallazgos') $neutros -Autor ''
# NBSP: no es espacio ASCII ni para el .sh (grep) ni para este espejo (clase ASCII explicita; `\s` de .NET si lo casaria).
Invoke-Caso "NBSP tras 'Revisor:': falla (no es espacio ASCII)" 1 @($rev, "Revisor:${nb}Codex", $refL, 'sin hallazgos') $neutros -Autor ''
Invoke-Caso "NBSP dentro de 'sin hallazgos': falla (no es espacio ASCII)" 1 @($rev, $revL, $refL, "sin${nb}hallazgos") $neutros -Autor ''
Invoke-Caso 'seccion de revision vacia: falla' 1 @($rev, '', '## Otra seccion', 'texto') $neutros -Autor ''
Invoke-Caso 'dependabot[bot] exime de la revision' 0 @('## Resumen', 'Bump de Serilog 4.4.0 a 4.4.1.') $neutros -Autor 'dependabot[bot]'
Invoke-Caso 'autor vacio no exime' 1 @('## Resumen', 'Cambio cualquiera.') $neutros -Autor ''
Invoke-Caso "bot con nombre parecido no exime ('dependabot')" 1 @('## Resumen', 'Cambio cualquiera.') $neutros -Autor 'dependabot'
Invoke-Caso 'solo un comentario HTML: falla' 1 @($rev, '<!-- -->') $neutros -Autor ''
Invoke-Caso 'comentario HTML junto a contenido real: pasa' 0 @($rev, $revL, $refL, '<!-- nota interna -->sin hallazgos') $neutros -Autor ''
Invoke-Caso "marcador 'TODOs' (plural): falla" 1 @($rev, 'TODOs: repasar con Codex') $neutros -Autor ''
Invoke-Caso "marcador 'resultados abajo' (plural): falla" 1 @($rev, "2$ap pasada $raya resultados abajo") $neutros -Autor ''
Invoke-Caso "marcador 'resultado-abajo' (con guion): falla" 1 @($rev, 'resultado-abajo') $neutros -Autor ''
Invoke-Caso "'Todo' con inicial mayuscula no es marcador" 0 @($rev, $revL, $refL, 'Todo el equipo reviso esto, sin hallazgos.') $neutros -Autor ''
Invoke-Caso "'resultado' y 'abajo' en lineas distintas no es el marcador" 0 @($rev, $revL, $refL, 'resultado final', 'abajo el detalle: sin hallazgos') $neutros -Autor ''

Write-Host '=== Variantes del titulo de la regla 2 ==='
Invoke-Caso "'## Revision de Codex' (con acento y 'de'): pasa" 0 @("## Revisi${o}n de Codex", $revL, $refL, 'sin hallazgos') $neutros -Autor ''
Invoke-Caso "'## Revision Codex' (sin tilde): pasa" 0 @('## Revision Codex', $revL, $refL, 'sin hallazgos') $neutros -Autor ''
Invoke-Caso "'## Revision de Codex' (sin tilde, con 'de'): pasa" 0 @('## Revision de Codex', $revL, $refL, 'sin hallazgos') $neutros -Autor ''
Invoke-Caso "variante con marcador 'pendiente': sigue fallando" 1 @("## Revisi${o}n de Codex", 'pendiente de ejecutar') $neutros -Autor ''
Invoke-Caso 'variante vacia: sigue fallando' 1 @("## Revisi${o}n de Codex", '', '## Otra seccion', 'texto') $neutros -Autor ''
Invoke-Caso "'## Revision por Codex' (no aceptada): falla" 1 @("## Revisi${o}n por Codex", 'sin hallazgos') $neutros -Autor ''

Write-Host '=== Combinacion de las dos reglas ==='
Invoke-Caso 'faltan las dos secciones a la vez: falla con 2 problemas' 1 @('## Resumen', 'Cambio grande.') @($roles) -Autor '' -Menciona 'Problemas: 2'
Invoke-Caso 'las dos secciones completas: pasa' 0 @($rev, $revL, $refL, 'sin hallazgos', '', '## Paso operativo en servidores', "GRANT en staging y producci${o}n antes del despliegue.") @($roles, 'src/Foo.cs') -Autor ''

Write-Host '=== Guarda de proyectos de test (nunca Integration ni E2E) ==='
function Test-Guarda([string]$Descripcion, [string]$Ruta, [bool]$DebeLanzar) {
    $script:pruebas++
    $lanzo = $false
    try { Assert-ProyectoDeTestPermitido $Ruta } catch { $lanzo = $true }
    if ($lanzo -ne $DebeLanzar) {
        Write-Host "FALLO: $Descripcion (lanzo=$lanzo, esperado=$DebeLanzar)" -ForegroundColor Red
        $script:fallos++
    }
    else { Write-Host "OK: $Descripcion" }
}
Test-Guarda 'IntegrationTests se rechaza' 'tests/CaeManager.IntegrationTests' $true
Test-Guarda 'E2ETests se rechaza' 'tests/CaeManager.E2ETests' $true
Test-Guarda 'IntegrationTests con barras de Windows se rechaza' 'tests\CaeManager.IntegrationTests' $true
Test-Guarda 'e2e en minusculas se rechaza' 'tests/caemanager.e2etests' $true
Test-Guarda 'un proyecto desconocido se rechaza' 'tests/CaeManager.Otro.Tests' $true
Test-Guarda 'una ruta con subcarpeta se rechaza' 'tests/CaeManager.Domain.Tests/Sub' $true
Test-Guarda 'Domain se admite' 'tests/CaeManager.Domain.Tests' $false
Test-Guarda 'Application se admite' 'tests/CaeManager.Application.Tests' $false
Test-Guarda 'Architecture se admite' 'tests/CaeManager.Architecture.Tests' $false
Test-Guarda 'Web (bUnit) se admite' 'tests/CaeManager.Web.Tests' $false

Write-Host '=== Guarda sobre el comando que se ejecuta ==='
function Test-GuardaComando([string]$Comando, [bool]$DebeLanzar) {
    $script:pruebas++
    $lanzo = $false
    try { Assert-ComandoPermitido $Comando } catch { $lanzo = $true }
    if ($lanzo -ne $DebeLanzar) {
        Write-Host "FALLO: comando '$Comando' (lanzo=$lanzo, esperado=$DebeLanzar)" -ForegroundColor Red
        $script:fallos++
    }
    else { Write-Host "OK: comando '$Comando' $(if ($DebeLanzar) { 'se rechaza' } else { 'se admite' })" }
}
Test-GuardaComando 'dotnet test tests/CaeManager.IntegrationTests --no-build' $true
Test-GuardaComando 'dotnet  test  "tests\CaeManager.E2ETests"' $true
Test-GuardaComando 'dotnet test --no-build tests/CaeManager.Domain.Tests' $true
Test-GuardaComando 'dotnet test' $true
Test-GuardaComando 'dotnet vstest algo.dll' $true
Test-GuardaComando 'dotnet build tests/CaeManager.IntegrationTests' $true
Test-GuardaComando 'dotnet test tests/CaeManager.Otro.Tests --no-restore' $true
Test-GuardaComando 'dotnet test tests/CaeManager.Domain.Tests --no-restore -nodeReuse:false' $false
Test-GuardaComando 'dotnet test tests/CaeManager.Web.Tests --no-restore -nodeReuse:false' $false
Test-GuardaComando 'dotnet restore CaeManager.slnx' $false
Test-GuardaComando 'dotnet build CaeManager.slnx --no-restore -warnaserror -nodeReuse:false' $false
Test-GuardaComando 'dotnet format CaeManager.slnx --no-restore --verify-no-changes' $false
# Con plaza de compilacion el preflight anade -maxcpucount:4 al final de restore, build y test.
Test-GuardaComando 'dotnet restore CaeManager.slnx -maxcpucount:4' $false
Test-GuardaComando 'dotnet build CaeManager.slnx --no-restore -warnaserror -nodeReuse:false -maxcpucount:4' $false
Test-GuardaComando 'dotnet test tests/CaeManager.Domain.Tests --no-restore -nodeReuse:false -maxcpucount:4' $false
Test-GuardaComando 'dotnet test tests/CaeManager.IntegrationTests --no-restore -nodeReuse:false -maxcpucount:4' $true
# Y en los tests, con plaza, los RunSettings de xUnit al final, tras `--`.
Test-GuardaComando 'dotnet test tests/CaeManager.Web.Tests --no-restore -nodeReuse:false -maxcpucount:4 -- xUnit.MaxParallelThreads=4' $false
Test-GuardaComando 'dotnet test tests/CaeManager.E2ETests --no-restore -nodeReuse:false -maxcpucount:4 -- xUnit.MaxParallelThreads=4' $true

Write-Host '=== Hilos de xUnit con plaza de compilacion ==='
function Test-ArgumentosXunit([string]$Descripcion, [bool]$ModoPlaza, [int]$Nucleos, [int]$Plazas, [string]$Esperado) {
    $script:pruebas++
    $r = Get-ArgumentosXunitEnPlaza $ModoPlaza $Nucleos $Plazas
    if ($r -cne $Esperado) {
        Write-Host "FALLO: $Descripcion -> '$r' (se esperaba '$Esperado')" -ForegroundColor Red
        $script:fallos++
    }
    else { Write-Host "OK: $Descripcion" }
}
Test-ArgumentosXunit 'sin plaza (CI o sin modulo) no se anade nada' $false 16 4 ''
Test-ArgumentosXunit 'ROG: 16 nucleos entre 4 plazas -> 4 hilos' $true 16 4 ' -- xUnit.MaxParallelThreads=4'
Test-ArgumentosXunit 'division no exacta: se redondea hacia abajo' $true 10 4 ' -- xUnit.MaxParallelThreads=2'
Test-ArgumentosXunit 'menos nucleos que plazas: suelo de 2 hilos' $true 2 4 ' -- xUnit.MaxParallelThreads=2'
Test-ArgumentosXunit '7 nucleos entre 4 plazas: suelo de 2, no 1' $true 7 4 ' -- xUnit.MaxParallelThreads=2'
Test-ArgumentosXunit '12 nucleos entre 4 plazas -> 3 hilos' $true 12 4 ' -- xUnit.MaxParallelThreads=3'
Test-ArgumentosXunit 'cero plazas no divide por cero' $true 8 0 ' -- xUnit.MaxParallelThreads=8'

# Los proyectos que el script ejecuta existen de verdad, y son solo esos cuatro.
$pruebas++
$fuente = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'preflight-pr.ps1'))
$proyectosEjecutados = [regex]::Matches($fuente, "'(tests/CaeManager\.[A-Za-z0-9]+\.Tests)'\)") | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique
$esperados = @('tests/CaeManager.Application.Tests', 'tests/CaeManager.Architecture.Tests', 'tests/CaeManager.Domain.Tests', 'tests/CaeManager.Web.Tests')
$faltan = @($esperados | Where-Object { -not (Test-Path -LiteralPath (Join-Path $raizRepo $_) -PathType Container) })
if (($proyectosEjecutados -join ',') -ne ($esperados -join ',') -or $faltan.Count -gt 0) {
    Write-Host "FALLO: los proyectos que ejecuta el script son '$($proyectosEjecutados -join ',')' y faltan carpetas: '$($faltan -join ',')'" -ForegroundColor Red
    $fallos++
}
else { Write-Host 'OK: el script ejecuta exactamente Domain, Application, Architecture y Web, y existen' }

# Verificar los argumentos efectivos de los cuatro proyectos, con y sin plaza.
$pruebas++
$conPlaza = @(Get-PasosPreflight $true $false | Where-Object EsTest)
$sinPlaza = @(Get-PasosPreflight $false $false | Where-Object EsTest)
$sufijo = ' -maxcpucount:4' + (Get-ArgumentosXunitEnPlaza $true ([Environment]::ProcessorCount))
$correctos = $conPlaza.Count -eq 4 -and $sinPlaza.Count -eq 4
foreach ($proyecto in $esperados) {
    $orden = "dotnet test $proyecto --no-restore -nodeReuse:false"
    $correctos = $correctos -and $sinPlaza.Comando -ccontains $orden -and $conPlaza.Comando -ccontains ($orden + $sufijo)
}
if (-not $correctos) {
    Write-Host 'FALLO: los argumentos de test con y sin plaza no son los previstos' -ForegroundColor Red
    $fallos++
}
else { Write-Host 'OK: el paso de tests anade los hilos de xUnit tras -maxcpucount' }

# Remoto del repositorio: el de la URL viva gana a `origin` de HydraProyect; sin ninguno, `personal`; sin ambos, nada.
function Test-Remoto([string]$Descripcion, [object[]]$Remotos, $Esperado) {
    $script:pruebas++
    $r = Resolve-RemotoDelRepositorio $Remotos
    if ("$r" -ne "$Esperado") {
        Write-Host "FALLO: $Descripcion -> '$r' (se esperaba '$Esperado')" -ForegroundColor Red
        $script:fallos++
    }
    else { Write-Host "OK: $Descripcion" }
}
function New-Remoto([string]$Nombre, [string]$Url) { [pscustomobject]@{ Nombre = $Nombre; Url = $Url } }
$hydraOrg = New-Remoto 'origin' 'https://github.com/HydraProyect/Project-Hydra.git'
$forgejo = New-Remoto 'forgejo' 'http://forgejo.interno:3000/HydraProyect/Project-Hydra.git'
Test-Remoto 'clon de la ROG: origin a HydraProyect y personal al vivo -> personal' @($forgejo, $hydraOrg, (New-Remoto 'personal' 'https://github.com/christophercastrop/Project-Hydra.git')) 'personal'
Test-Remoto 'checkout de CI: origin al vivo sin .git -> origin' @((New-Remoto 'origin' 'https://github.com/christophercastrop/Project-Hydra')) 'origin'
Test-Remoto 'remoto vivo por SSH con otro nombre -> ese' @($hydraOrg, (New-Remoto 'gh' 'git@github.com:christophercastrop/Project-Hydra.git')) 'gh'
Test-Remoto 'personal con otra URL y ninguno vivo -> personal' @($hydraOrg, (New-Remoto 'personal' 'https://example.invalid/otro.git')) 'personal'
Test-Remoto 'solo HydraProyect y Forgejo -> ninguno' @($hydraOrg, $forgejo) ''
Test-Remoto 'un repositorio de nombre parecido no cuenta' @((New-Remoto 'fork' 'https://github.com/christophercastrop/Project-Hydra-copia.git')) ''
Test-Remoto 'la misma ruta en otro servidor no cuenta' @((New-Remoto 'ajeno' 'https://evil.example/otra/christophercastrop/Project-Hydra.git')) ''
Test-Remoto 'la misma ruta bajo otra ruta de github.com no cuenta' @((New-Remoto 'ajeno' 'https://github.com/x/christophercastrop/Project-Hydra')) ''
Test-Remoto 'https con usuario en la URL cuenta' @((New-Remoto 'conusuario' 'https://x-access-token@github.com/christophercastrop/Project-Hydra.git/')) 'conusuario'
Test-Remoto 'ssh:// cuenta' @((New-Remoto 'ssh' 'ssh://git@github.com/christophercastrop/Project-Hydra.git')) 'ssh'

# Ratchet de lineas: ninguna linea con una orden git y la palabra origin (fuera de comentario). No cubre una
# orden partida en varias lineas ni origin dentro de una variable: solo impide volver al patron literal de antes.
$pruebas++
$conOrigin = @(($fuente -split "`n") | Where-Object { $_ -match '^\s*[^#]*\bgit\b[^#]*\borigin\b' })
if ($conOrigin.Count -gt 0) {
    Write-Host "FALLO: ordenes git que aun nombran origin: $($conOrigin -join ' | ')" -ForegroundColor Red
    $fallos++
}
else { Write-Host 'OK: ninguna linea del script con una orden git nombra origin' }

Write-Host '=== Salto a la Dell: solo los cambios en ficheros seguidos lo impiden ==='
# Repositorio git real y desechable: un fichero sin seguimiento (como un preflight.log) no cuenta; un
# fichero seguido modificado, uno nuevo en el indice o uno borrado si (la Dell compila lo empujado).
function Test-Cambios([string]$Descripcion, [scriptblock]$Preparar, [bool]$Esperado) {
    $script:pruebas++
    $repo = Join-Path $tmp ('repo-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $repo | Out-Null
    $ErrorActionPreference = 'Continue'   # avisos de git por stderr (CRLF, hints) no deben abortar la prueba
    git -C $repo -c init.defaultBranch=main init -q 2>$null | Out-Null
    [IO.File]::WriteAllText((Join-Path $repo 'seguido.txt'), 'a', $utf8)
    git -C $repo -c core.autocrlf=false add seguido.txt 2>$null | Out-Null
    git -C $repo -c user.name=pruebas -c user.email=pruebas@example.invalid -c commit.gpgsign=false commit -q -m inicial 2>$null | Out-Null
    & $Preparar $repo
    $r = Test-CambiosSeguidos $repo
    if ($r -ne $Esperado) {
        Write-Host "FALLO: $Descripcion -> $r (se esperaba $Esperado)" -ForegroundColor Red
        $script:fallos++
    }
    else { Write-Host "OK: $Descripcion" }
}
Test-Cambios 'arbol limpio -> sin cambios' { param($r) } $false
Test-Cambios 'solo un fichero sin seguimiento (preflight.log) -> no impide el salto' { param($r) [IO.File]::WriteAllText((Join-Path $r 'preflight.log'), 'x', $utf8) } $false
Test-Cambios 'fichero seguido modificado -> impide el salto' { param($r) [IO.File]::WriteAllText((Join-Path $r 'seguido.txt'), 'b', $utf8) } $true
Test-Cambios 'fichero seguido modificado y otro sin seguimiento -> impide el salto' { param($r) [IO.File]::WriteAllText((Join-Path $r 'seguido.txt'), 'b', $utf8); [IO.File]::WriteAllText((Join-Path $r 'preflight.log'), 'x', $utf8) } $true
Test-Cambios 'fichero nuevo en el indice -> impide el salto' { param($r) [IO.File]::WriteAllText((Join-Path $r 'nuevo.txt'), 'n', $utf8); git -C $r -c core.autocrlf=false add nuevo.txt 2>$null | Out-Null } $true
Test-Cambios 'fichero seguido borrado -> impide el salto' { param($r) Remove-Item -LiteralPath (Join-Path $r 'seguido.txt') } $true
function Test-CambiosGitFalla {
    # Ruta inexistente: git sale con codigo distinto de 0 sin depender de si hay un repositorio por encima de $tmp.
    $script:pruebas++
    $ErrorActionPreference = 'Continue'
    $r = Test-CambiosSeguidos (Join-Path $tmp 'no-existe')
    if ($r -ne $true) {
        Write-Host "FALLO: git falla -> $r (se esperaba True: sin certeza no se salta)" -ForegroundColor Red
        $script:fallos++
    }
    else { Write-Host 'OK: git falla -> se trata como sucio' }
}
Test-CambiosGitFalla

# Las dos decisiones de la Dell (el salto y la validez del veredicto tras la espera) usan esa regla y no
# vuelven a `git status` (en cualquier forma), que contaba los ficheros sin seguimiento. Se miran solo las
# lineas de codigo (sin comentarios) y se exige la llamada como condicion, no una mencion suelta.
$pruebas++
$cuerposDell = @('Start-CompilacionEnDell', 'Get-ResultadoDell') | ForEach-Object {
    $m = [regex]::Match($fuente, "(?ms)^function $_\b.*?^\}")
    $codigo = (($m.Value -split "`n") | Where-Object { $_ -notmatch '^\s*#' }) -join "`n"
    [pscustomobject]@{ Nombre = $_; Cuerpo = $codigo }
}
$malos = @($cuerposDell | Where-Object { $_.Cuerpo.Trim() -eq '' -or $_.Cuerpo -notmatch '(\bif \(|-or \()\(?Test-CambiosSeguidos\)' -or $_.Cuerpo -match '\bgit\b[^\r\n]*\bstatus\b' })
if ($malos.Count -gt 0) {
    Write-Host "FALLO: no usan Test-CambiosSeguidos (o usan git status --porcelain a secas): $(($malos | ForEach-Object { $_.Nombre }) -join ', ')" -ForegroundColor Red
    $fallos++
}
else { Write-Host 'OK: el salto a la Dell y la validez de su veredicto usan Test-CambiosSeguidos' }

Write-Host '=== Preflight completo en la Dell (sin red ni dotnet) ==='
$pruebas++
$plan = @(Get-PasosPreflight $true $false)
$previos = @(
    'dotnet restore CaeManager.slnx -maxcpucount:4',
    'dotnet build CaeManager.slnx --no-restore -warnaserror -nodeReuse:false -maxcpucount:4',
    'dotnet format CaeManager.slnx --no-restore --verify-no-changes'
)
$proyectos = $plan[3..6] | ForEach-Object { $_.Comando.Split(' ')[2].Split('.')[1] }
if ($plan.Count -ne 7 -or ($plan[0..2].Comando -join '|') -cne ($previos -join '|') -or
    ($proyectos -join ',') -cne 'Domain,Application,Architecture,Web') {
    Write-Host 'FALLO: orden o argumentos del preflight con plaza' -ForegroundColor Red
    $fallos++
}
else { Write-Host 'OK: restore, build estricto, verificacion de formato, Domain, Application, Architecture y Web' }

# El hilo del limite no es de fondo: con `exit` el auxiliar seguia vivo hasta agotarlo y el veredicto,
# ya escrito, se daba por invalido. Se ejecuta el auxiliar real con un bld simulado, en verde y en rojo.
$bldSimulado = Join-Path $tmp 'bld-auxiliar.ps1'
[IO.File]::WriteAllText($bldSimulado, @'
function Invoke-ParallelBuild($Branch, [switch]$SoloDell, $Command, $RepoRoot) {
    if (-not $SoloDell) { throw 'Falta -SoloDell' }
    if ($Command -eq 'sinPlazaDell') { throw 'BLD-SIN-PLAZA-DELL' }
    if ($Command -eq 'rojo') { throw 'bld roto' }
    [pscustomobject]@{ Output = 'ok'; Dest = 'dell'; Sha = $env:PF_HEAD; ExitCode = 0 }
}
'@)
foreach ($caso in @(@('verde', 0, '(?m)^PF-FIN dell a{40} 0\s*\z'), @('rojo', 1, '^bld roto\z'),
        @('sinPlazaDell', 1, '^BLD-SIN-PLAZA-DELL'))) {
    $pruebas++
    $logAuxiliar = Join-Path $tmp "auxiliar-$($caso[0]).log"
    $codigoHijo = 'function git { $global:LASTEXITCODE = 0; "$env:PF_HEAD refs" }; & {' + (Get-AuxiliarDell).ToString() + '} -LimiteMs 60000'
    $psi = New-Object Diagnostics.ProcessStartInfo
    $psi.FileName = (Get-Process -Id $PID).Path
    $psi.Arguments = '-NoProfile -NonInteractive -EncodedCommand ' + [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($codigoHijo))
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.EnvironmentVariables['PF_HEAD'] = 'a' * 40
    $psi.EnvironmentVariables['PF_BLD'] = $bldSimulado
    $psi.EnvironmentVariables['PF_ORDEN'] = $caso[0]
    $psi.EnvironmentVariables['PF_LOG'] = $logAuxiliar
    $hijo = [Diagnostics.Process]::Start($psi)
    try {
        if ($hijo.WaitForExit(30000) -and $hijo.ExitCode -eq $caso[1] -and [IO.File]::ReadAllText($logAuxiliar) -match $caso[2]) {
            Write-Host "OK: el auxiliar en $($caso[0]) termina al escribir el resultado, sin agotar su limite"
        }
        else {
            Write-Host "FALLO: el auxiliar en $($caso[0]) no termino a tiempo o no devolvio el codigo $($caso[1]) y el log esperado" -ForegroundColor Red
            $fallos++
        }
    }
    finally {
        if (-not $hijo.HasExited) { $hijo.Kill() }
        $hijo.Dispose()
    }
}

# Solo el auxiliar, sin el padre que normalmente lo corta. El git simulado nunca llega a cargar bld.
$pruebas++
$codigoHijo = 'function git { [Console]::WriteLine("esperando"); [Threading.Thread]::Sleep(30000); exit 0 }; & {' +
    (Get-AuxiliarDell).ToString() + '} -LimiteMs 500'
$psi = New-Object Diagnostics.ProcessStartInfo
$psi.FileName = (Get-Process -Id $PID).Path
$psi.Arguments = '-NoProfile -NonInteractive -EncodedCommand ' + [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($codigoHijo))
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true
$psi.RedirectStandardOutput = $true
$psi.EnvironmentVariables['PF_REMOTO'] = $tmp
$hijo = [Diagnostics.Process]::Start($psi)
try {
    if ($hijo.WaitForExit(10000) -and $hijo.ExitCode -ne 0 -and $hijo.StandardOutput.ReadToEnd().Trim() -eq 'esperando') {
        Write-Host 'OK: el auxiliar bloqueado se termina por su propio limite'
    }
    else {
        Write-Host 'FALLO: el auxiliar bloqueado no se termino por su propio limite' -ForegroundColor Red
        $fallos++
    }
}
finally {
    if (-not $hijo.HasExited) { $hijo.Kill() }
    $hijo.Dispose()
}

function Test-PreflightDell([string]$Descripcion, [string]$Caso, [string]$Esperado, [string]$Motivo = '', [string]$Diagnostico = '') {
    $script:pruebas++
    $sha = 'a' * 40
    $avisos = New-Object System.Collections.ArrayList
    $resultados = New-Object System.Collections.ArrayList
    $locales = New-Object System.Collections.ArrayList
    $cortes = New-Object System.Collections.ArrayList
    function Stop-Con([string]$Causa) { [void]$cortes.Add($Causa) }
    $ordenes = New-Object System.Collections.ArrayList
    $sondeos = New-Object System.Collections.ArrayList
    $pasos = @(Get-PasosPreflight ($Caso -ne 'sinModulo') ($Caso -eq 'corregir'))
    $proc = [pscustomobject]@{ ExitCode = 0; HasExited = $Caso -ne 'tiempo'; Cerrado = $false; Limite = 0 }
    if ($Caso -eq 'auxiliar') { $proc.ExitCode = 1 }
    $proc | Add-Member ScriptMethod WaitForExit { param($ms) $this.Limite = $ms; return $this.HasExited }
    $proc | Add-Member ScriptMethod Dispose { $this.Cerrado = $true }
    $proc | Add-Member NoteProperty Id 123
    function taskkill.exe { if ("$args" -eq '/T /F /PID 123') { $proc.HasExited = $true } }
    function Enter-PlazaCompilacion([switch]$NoEsperar) {
        [void]$sondeos.Add([bool]$NoEsperar)
        return 'local'
    }
    function git {
        Set-Variable LASTEXITCODE 0 -Scope 1
        if ($args[0] -eq 'rev-parse') {
            if (-not $proc.Cerrado) {
                if ($Caso -in @('headDell', 'rojoHeadDell')) { return 'b' * 40 }
                if ($Caso -eq 'rojoRevParseDell') { Set-Variable LASTEXITCODE 1 -Scope 1 }
            }
            if ($Caso -eq 'cambio' -and $proc.Cerrado) { return 'b' * 40 }
            return $sha
        }
        if ($args[0] -eq 'status' -and -not $proc.Cerrado) {
            if ($Caso -in @('sucioDell', 'rojoSucioDell')) { return ' M seguido.txt' }
            if ($Caso -eq 'rojoStatusDell') { Set-Variable LASTEXITCODE 1 -Scope 1 }
            if ($Caso -eq 'rojoExcepcionDell') { throw 'git status interrumpido' }
        }
        if ($Caso -eq 'sucio' -and $proc.Cerrado) { return ' M seguido.txt' }
    }
    function Invoke-ComandoSimulado {
        $comando = $args[2] -replace ' 2>&1$', ''
        [void]$ordenes.Add($comando)
        Set-Variable LASTEXITCODE 0 -Scope 1
        if ($Diagnostico -and $comando -like "dotnet $Caso *") {
            Set-Variable LASTEXITCODE 1 -Scope 1
            return $Diagnostico
        }
        if ($comando -like 'dotnet build *' -and ($Caso -eq 'compilacion' -or $Caso -like 'rojo*')) {
            Set-Variable LASTEXITCODE 1 -Scope 1
            return 'error CS1002'
        }
        if ($comando -like 'dotnet format *' -and $Caso -eq 'formato') {
            Set-Variable LASTEXITCODE 2 -Scope 1
            return 'Ejemplo.cs(1,1): error WHITESPACE: Fix whitespace formatting.'
        }
        if ($comando -like 'dotnet test *') {
            if ($comando -like '*Domain*' -and $Caso -eq 'abortado') {
                Set-Variable LASTEXITCODE 1 -Scope 1
                return 'Failed: 0, Passed: 3, Total: 3'
            }
            if ($comando -like '*Application*' -and $Caso -in @('fallo', 'cierre')) {
                Set-Variable LASTEXITCODE 1 -Scope 1
                return 'Failed! - Failed: 1, Passed: 3, Skipped: 0, Total: 4'
            }
            if ($comando -like '*Web*' -and $Caso -eq 'cero') { return 'Total: 0' }
            if ($comando -like '*Web*' -and $Caso -eq 'imitacion') { return "Total: 2`nPF-PASO 6 0 1" }
            if ($comando -like '*Architecture*' -and $Caso -eq 'sinTotal') { return 'Sin resumen' }
            return 'Total de pruebas: 2'
        }
    }
    function Start-CompilacionEnDell($Pasos) {
        if ($Caso -eq 'sinPlazaDell') {
            $proc.ExitCode = 1
            $log = Join-Path $tmp 'auxiliar-sinPlazaDell.log'
            return [pscustomobject]@{ Sha = $sha; Log = $log; Proc = $proc; Resultados = @() }
        }
        $orden = New-OrdenDell $Pasos
        # Ejecutar la secuencia generada sustituyendo el lanzador antes de interpretarla.
        $remota = [scriptblock]::Create($orden.Replace('cmd.exe', 'Invoke-ComandoSimulado'))
        # La Dell conserva lo ya impreso y devuelve 1 al lanzar. El padre solo recibe el log y PF-FIN.
        $salida = try {
            . $remota
            $codigo = $LASTEXITCODE
        }
        catch {
            "Excepcion remota: $($_.Exception.Message)"
            $codigo = 1
        }
        if ($Caso -eq 'cierre') { $codigo = 0 }
        if ($Caso -eq 'extra') { $salida += 'PF-PASO 7 0 1' }
        if ($Caso -eq 'bldError') { $salida += 'BLD-ERROR: fallo tras Web' }
        $texto = "BLD-SHA=$sha`n$($salida -join "`n")`nPF-FIN dell $sha $codigo`n"
        if ($Caso -eq 'marca') { $texto = $texto -replace 'PF-PASO 4', 'omitido' }
        if ($Caso -eq 'otroSha') { $texto = $texto.Replace("PF-FIN dell $sha", ('PF-FIN dell ' + ('b' * 40))) }
        if ($Caso -eq 'sinWeb') { $texto = $texto -replace 'PF-PASO 6', 'omitido' }
        if ($Caso -eq 'fin') { $texto = $texto -replace 'PF-FIN', 'omitido' }
        if ($Caso -eq 'sha') { $texto = $texto -replace 'BLD-SHA=', 'omitido' }
        if ($Caso -eq 'transporte') { $texto = $texto -replace ' 0\n$', ' 255' }
        $log = Join-Path $tmp "dell-$Caso.log"
        [IO.File]::WriteAllText($log, $texto, $utf8)
        return [pscustomobject]@{ Sha = $sha; Log = $log; Proc = $proc; Resultados = @() }
    }

    $destino = Get-DestinoPreflight $pasos ($Caso -ne 'sinModulo') ($Caso -eq 'corregir') 6>$null
    $r = $destino.Veredicto
    Invoke-PasosPreflight $destino $pasos ($Caso -eq 'corregir') {
        param($Nombre, $Comando, $Pista, [switch]$EsTest)
        [void]$locales.Add($Comando)
    } 6>$null
    $ok = ($r -split ' ')[0] -eq $Esperado -and $r.Contains($Motivo)
    if ($Esperado -in @('pasa', 'falla')) {
        $ok = $ok -and $locales.Count -eq 0 -and $resultados.Count -eq $pasos.Count -and
            $cortes.Count -eq [int]($Esperado -eq 'falla')
    }
    else {
        # Cada resultado dudoso debe ejecutar el plan local completo, sin heredar filas de la Dell.
        $ok = $ok -and $cortes.Count -eq 0 -and $resultados.Count -eq 0 -and
            $locales.Count -eq $pasos.Count -and ($locales -join '|') -ceq ($pasos.Comando -join '|')
    }
    if ($Esperado -eq 'invalido' -or $Caso -eq 'corregir') {
        $ok = $ok -and $destino.Plaza -eq 'local' -and ($sondeos -join ',') -eq 'False'
    }
    if ($Caso -eq 'sinModulo') { $ok = $ok -and $ordenes.Count -eq 0 -and $sondeos.Count -eq 0 }
    elseif ($Caso -eq 'corregir') { $ok = $ok -and $ordenes.Count -eq 0 -and -not $destino.Remoto }
    else {
        $ok = $ok -and $proc.Cerrado -and $proc.HasExited -and $proc.Limite -eq 7200000
        if ($Caso -eq 'sinPlazaDell') {
            $ok = $ok -and $proc.ExitCode -eq 1 -and $ordenes.Count -eq 0 -and
                [IO.File]::ReadAllText($destino.Remoto.Log) -match '^BLD-SIN-PLAZA-DELL'
        }
        elseif ($Caso -like '*Dell' -and $destino.Remoto) {
            $log = [IO.File]::ReadAllText($destino.Remoto.Log)
            $ok = $ok -and $log -match '(?m)^BLD-ERROR:' -and $log -match "PF-FIN dell $sha 1\s*\z"
            if ($Caso -like 'rojo*') {
                $ok = $ok -and $ordenes.Count -eq 2 -and $log -match 'error CS1002' -and $log -match '(?m)^PF-PASO 1 1 '
            }
            else { $ok = $ok -and $ordenes.Count -eq $pasos.Count }
        }
        if ($Esperado -ne 'invalido') {
            $filas = $destino.Remoto.Resultados
            $n = switch ($Caso) { 'fallo' { 5 } 'compilacion' { 2 } 'formato' { 3 } default { 7 } }
            $ok = $ok -and -not $destino.Plaza -and $sondeos.Count -eq 0 -and $filas.Count -eq $n -and
                $filas[-1].Estado -eq $Esperado -and ($ordenes -join '|') -ceq ($pasos[0..($n - 1)].Comando -join '|')
            foreach ($fila in $filas) {
                $ok = $ok -and $fila.Paso.Contains('[Dell]') -and $null -ne $fila.Segundos
            }
        }
    }
    if (-not $ok) {
        Write-Host "FALLO: $Descripcion (resultado '$r', esperado '$Esperado', sondeos '$sondeos', plaza '$($destino.Plaza)', pasos locales $($locales.Count), cortes $($cortes.Count), ordenes '$ordenes')" -ForegroundColor Red
        $script:fallos++
    }
    else { Write-Host "OK: $Descripcion" }
}
Test-PreflightDell 'con plaza local libre va a la Dell: siete pasos iguales al plan local y sin pedir plaza local' 'pasa' 'pasa'
Test-PreflightDell 'una prueba fallida en Application corta antes de Architecture' 'fallo' 'falla'
Test-PreflightDell 'un error de compilacion de la rama corta antes del formato' 'compilacion' 'falla'
Test-PreflightDell 'el formato incorrecto corta antes de Domain' 'formato' 'falla'
foreach ($codigo in 'CS2012', 'CS0041', 'CS1504', 'CS0006', 'CS2001', 'CS8032', 'CS99999') {
    Test-PreflightDell "$codigo en la Dell obliga a repetir en local" 'build' 'invalido' 'sin error de la rama' "CSC : error $codigo"
}
Test-PreflightDell 'un fallo de escritura invalida el paso mixto' 'build' 'invalido' 'sin error de la rama' "error CS1002`nerror CS0016"
Test-PreflightDell 'un fallo de copia de MSBuild invalida el paso mixto' 'build' 'invalido' 'sin error de la rama' "error MSB3021`nerror CS1002"
Test-PreflightDell 'un origen de NuGet inaccesible invalida el paso mixto' 'restore' 'invalido' 'sin error de la rama' "error NU1605`nerror NU1301"
Test-PreflightDell 'un fallo al cargar el proyecto invalida el formato' 'format' 'invalido' 'sin error de la rama' "Ejemplo.cs(1,1): error WHITESPACE: espacio`nerror MSB4236"
Test-PreflightDell 'una excepcion de E/S invalida el formato' 'format' 'invalido' 'sin error de la rama' "Ejemplo.cs(1,1): error WHITESPACE: espacio`nUnhandled exception: System.IO.IOException"
Test-PreflightDell 'una mencion de WHITESPACE sin ubicacion no acredita formato' 'format' 'invalido' 'sin error de la rama' 'error WHITESPACE'
Test-PreflightDell 'un proceso abortado sin pruebas fallidas no condena la rama' 'abortado' 'invalido' 'sin pruebas fallidas'
Test-PreflightDell 'sin el marcador de Application se repite en local' 'marca' 'invalido' 'falta el paso 4'
Test-PreflightDell 'un cierre sin el ultimo paso no vale' 'sinWeb' 'invalido' 'falta el paso 6'
Test-PreflightDell 'sin el cierre del auxiliar se repite en local' 'fin' 'invalido' 'cierre de la Dell'
Test-PreflightDell 'sin BLD-SHA se repite en local' 'sha' 'invalido' 'sin confirmacion del SHA'
Test-PreflightDell 'BLD-ERROR invalida incluso con SHA y cierre correctos' 'bldError' 'invalido' 'sin confirmacion del SHA'
Test-PreflightDell 'un auxiliar con salida no nula invalida un log verde' 'auxiliar' 'invalido' 'fallo del auxiliar'
Test-PreflightDell 'un octavo paso invalida el plan' 'extra' 'invalido' 'sobran pasos'
Test-PreflightDell 'un test de Web imprime un PF-PASO que imita el suyo' 'imitacion' 'invalido' 'sobran pasos'
Test-PreflightDell 'Application falla pero el cierre indica exito' 'cierre' 'invalido' 'cierre incoherente'
Test-PreflightDell 'el SHA devuelto debe ser el enviado' 'otroSha' 'invalido' 'destino, SHA'
Test-PreflightDell 'un error de transporte tras Web invalida los pasos' 'transporte' 'invalido' 'codigo final incoherente'
Test-PreflightDell 'cero pruebas en Web aunque hayan corrido en los otros tres proyectos' 'cero' 'invalido' 'sin pruebas acreditadas'
Test-PreflightDell 'sin resumen de Architecture se repite en local' 'sinTotal' 'invalido' 'sin pruebas acreditadas'
Test-PreflightDell 'HEAD cambio durante la espera' 'cambio' 'invalido' 'HEAD o el arbol'
Test-PreflightDell 'un fichero seguido cambio durante la espera' 'sucio' 'invalido' 'HEAD o el arbol'
Test-PreflightDell 'HEAD cambia en la Dell durante la orden' 'headDell' 'invalido' 'sin confirmacion del SHA'
Test-PreflightDell 'git status detecta un cambio en la Dell durante la orden' 'sucioDell' 'invalido' 'sin confirmacion del SHA'
Test-PreflightDell 'CS1002 con arbol modificado en la Dell se repite en local' 'rojoSucioDell' 'invalido' 'sin confirmacion del SHA'
Test-PreflightDell 'CS1002 con otro HEAD en la Dell se repite en local' 'rojoHeadDell' 'invalido' 'sin confirmacion del SHA'
Test-PreflightDell 'CS1002 con error de rev-parse en la Dell se repite en local' 'rojoRevParseDell' 'invalido' 'sin confirmacion del SHA'
Test-PreflightDell 'CS1002 con error de status en la Dell se repite en local' 'rojoStatusDell' 'invalido' 'sin confirmacion del SHA'
Test-PreflightDell 'CS1002 con excepcion de Git en la Dell se repite en local' 'rojoExcepcionDell' 'invalido' 'sin confirmacion del SHA'
Test-PreflightDell 'el limite total corta el arbol del propietario del mutex y vuelve a local' 'tiempo' 'invalido' 'tiempo agotado'
Test-PreflightDell 'sin plaza en la Dell se ejecuta en local' 'sinPlazaDell' 'invalido' 'fallo del auxiliar'
Test-PreflightDell 'sin modulo o en CI no se pide plaza' 'sinModulo' ''
Test-PreflightDell 'con -Corregir se espera plaza local' 'corregir' ''

Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
Write-Host ''
Write-Host "Pruebas: $pruebas . Fallos: $fallos$(if ($ContraSh) { ' (con paridad contra el .sh)' } else { ' (sin paridad: use -ContraSh donde haya bash)' })"
if ($fallos -gt 0) { exit 1 }
exit 0
