<#
.SYNOPSIS
    Preflight de PR: lo que mas rojos da en el CI, en el orden en que conviene verlo, parando en el primer fallo.

.DESCRIPTION
    Se ejecuta en local ANTES de abrir cualquier PR. Medido en las ultimas 60 ejecuciones rojas de CI,
    fallan sobre todo formato, compilacion, tests unitarios y la gobernanza del cuerpo de la PR.
    Pasos, en este orden; el primero que falla corta la ejecucion con un mensaje claro:
      0. Remoto del repositorio: el que apunta a christophercastrop/Project-Hydra o, si no hay, `personal`
         (Resolve-RemotoDelRepositorio); sin remoto o si falla `git fetch <remoto> main`, corta. Frescura (solo
         aviso): si la rama no contiene el ultimo <remoto>/main, recomienda integrarlo antes de encolar.
      1. dotnet restore CaeManager.slnx                                   (job "Compilacion y tests unitarios")
      2. dotnet build CaeManager.slnx --no-restore -warnaserror           (los mismos flags que el CI)
      3. dotnet format CaeManager.slnx --no-restore --verify-no-changes   (job "Verificar formato"). Con -Corregir
         se aplica el formato y se vuelve a verificar.
      4. Tests de Domain, Application, Architecture (incluye los ratchets) y Web (bUnit).
      5. Solo con -CuerpoPr: la gobernanza del cuerpo de la PR (ver abajo).
    NUNCA ejecuta IntegrationTests ni E2ETests: necesitan PostgreSQL y navegadores y solo corren en CI. El script
    lo impide de forma explicita: cada `dotnet test` pasa por Assert-ProyectoDeTestPermitido, una lista cerrada
    de cuatro proyectos; cualquier otra ruta (y en particular Integration o E2E) lanza una excepcion.
    (La compilacion de la solucion SI compila esos proyectos, como el CI; compilar no es ejecutar.)

    Plaza de compilacion (solo en la maquina de desarrollo, nunca en CI): si existe el modulo
    %USERPROFILE%\.claude\scripts\PlazaCompilacion.ps1 (o el que diga HYDRA_PLAZA_COMPILACION) y no hay CI
    (GITHUB_ACTIONS=true o CI), los pasos 1 a 4 en local usan una de las 4 plazas de la maquina (mutex
    Global\HydraCompilacion-1..4) y con -maxcpucount:4 en restore, build y test; en los tests, ademas,
    xUnit.MaxParallelThreads = nucleos / 4 plazas, minimo 2 (ver Get-ArgumentosXunitEnPlaza). Los procesos van en prioridad
    BelowNormal solo si HYDRA_BLD_PRIORIDAD_BAJA=1 (transicion: mientras haya ramas con el preflight antiguo,
    que corre en Normal, BelowNormal dejaria sin CPU a quien lo usa; por defecto, Normal). Imprime
    PLAZA-COMPILACION n/4, o ESPERANDO-PLAZA-COMPILACION mientras espera. La Dell va primero: si no hay
    cambios en ficheros seguidos y HEAD esta empujado, se intenta ejecutar todo el bloque 1-4 en una plaza
    de la Dell (salvo -Corregir), aunque la maquina local tenga plazas. Se espera solo a la Dell hasta dos
    horas. Un fallo de la rama corta el preflight. Si la Dell no responde, no tiene plaza o no da un
    veredicto valido, se ejecuta el bloque completo con plaza local.
    La Dell conserva obj/bin entre ejecuciones. En una compilacion incremental puede no volver a
    emitirse un warning de un proyecto que no se recompila, incluso con -warnaserror.
    Sin el modulo, o en CI, el preflight se comporta exactamente como antes.

    Gobernanza del cuerpo (-CuerpoPr <fichero>): reimplementa en PowerShell, sin llamar a bash, las reglas
    de scripts/verificar-gobernanza-pr.sh, que sigue siendo la AUTORIDAD (lo ejecuta el CI):
      - existe una seccion "## Revision Codex" (o una de las tres variantes que acepta el .sh) con contenido real;
      - esa seccion lleva las lineas "Revisor:" (revisor-puente o Codex), "Refutacion:" con contenido y el veredicto
        ("sin hallazgos" o "aceptados N, rechazados M"), como el .sh;
      - esa seccion no lleva marcadores provisionales: "resultado(s) abajo", la palabra "pendiente" (tambien el
        nombre de estado "Pendiente"; "pendientes" no cuenta) ni TODO/TODOs en mayusculas;
      - si el diff contra <remoto>/main toca deploy/bootstrap/roles-de-cluster.sql, existe la seccion
        "## Paso operativo en servidores" y nombra staging y produccion.
    La paridad con el .sh la comprueba scripts/preflight-pr.tests.ps1 -ContraSh, que corre en CI
    (gobernanza-pr-tests.yml) con los mismos casos que verificar-gobernanza-pr.tests.sh. Si el .sh cambia, el
    cambio se replica aqui en el mismo PR o ese test se pone en rojo.
    Las etiquetas y el milestone de la PR no se pueden comprobar antes de crearla: `gh pr create` con
    --label "Type: ..." --label "Priority: ..." --milestone "...".

    Salida: PASA / FALLA / OMITIDO por paso, tiempo total y resumen final; codigo de salida 0 en verde, 1 en rojo,
    2 por uso incorrecto. El log de cada paso queda en %TEMP%\preflight-pr\<worktree>-<fecha>-<PID>\ (carpeta
    propia de cada ejecucion, para poder correr varios worktrees a la vez).
    Para la comprobacion rapida por proyectos tocados y la pista de E2E existe scripts/preflight.ps1; este
    script es el recorrido completo y ordenado previo a la PR.

.PARAMETER Corregir
    Aplica `dotnet format` (en vez de solo verificarlo) y vuelve a verificar. Deja cambios sin commitear.

.PARAMETER CuerpoPr
    Ruta de un fichero (UTF-8) con el cuerpo de la PR. Activa la validacion de gobernanza del cuerpo.

.PARAMETER Autor
    Login de quien abrira la PR. Solo "dependabot[bot]" exime de la seccion de revision (como en el .sh);
    vacio o cualquier otro valor la exige.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\preflight-pr.ps1
    powershell -ExecutionPolicy Bypass -File scripts\preflight-pr.ps1 -Corregir
    powershell -ExecutionPolicy Bypass -File scripts\preflight-pr.ps1 -CuerpoPr $env:TEMP\cuerpo-pr.txt
#>
[CmdletBinding()]
param(
    [switch]$Corregir,
    [string]$CuerpoPr = '',
    [string]$Autor = ''
)

# ---------------------------------------------------------------------------------------------------------
# Gobernanza del cuerpo: espejo de scripts/verificar-gobernanza-pr.sh (la autoridad). Se define antes de la
# guarda de dot-sourcing para que scripts/preflight-pr.tests.ps1 pueda cargar las funciones sin ejecutar nada.
# ---------------------------------------------------------------------------------------------------------

function Split-Lineas([string]$Texto) {
    # Los registros que ve awk: separados por LF, sin un registro vacio extra tras el ultimo LF.
    if ([string]::IsNullOrEmpty($Texto)) { return @() }
    $partes = $Texto -split "`n"
    if ($Texto.EndsWith("`n")) { $partes = $partes[0..($partes.Length - 2)] }
    return $partes
}

function Get-SeccionCuerpo([string[]]$Lineas, [string]$Titulo) {
    # extraer_seccion del .sh: desde la linea "## <titulo>" (comparada sin espacios finales y con igualdad exacta)
    # hasta el siguiente encabezado de nivel 2 ("##" solo, o "##" + espacio/tabulador) o el final.
    $encontrada = $false
    $acum = New-Object System.Collections.Generic.List[string]
    foreach ($l in $Lineas) {
        $linea = $l -replace '[ \t\r\n\f\v]+$', ''
        if (-not $encontrada -and $linea -ceq $Titulo) { $encontrada = $true; continue }
        if ($encontrada -and $l -match '^##([ \t]|$)') { break }
        if ($encontrada) { $acum.Add($l) }
    }
    # $(...) de bash quita los saltos de linea finales.
    return (($acum.ToArray() -join "`n").TrimEnd("`n"))
}

function Get-SeccionRevision([string[]]$Lineas) {
    # extraer_seccion_variantes del .sh: la primera variante del titulo con contenido no vacio.
    $o = [string][char]0x00F3
    $titulos = @("## Revisi${o}n Codex", "## Revisi${o}n de Codex", '## Revision Codex', '## Revision de Codex')
    foreach ($t in $titulos) {
        $r = Get-SeccionCuerpo $Lineas $t
        if ($r -ne '') { return $r }
    }
    return ''
}

function Test-SeccionConContenido([string]$Seccion) {
    # seccion_no_vacia del .sh: quita comentarios HTML de una sola linea y exige algun caracter visible.
    foreach ($l in @(Split-Lineas $Seccion)) {
        $sin = $l -replace '<!--.*-->', ''
        if ($sin -match '[^ \t\r\n\f\v]') { return $true }
    }
    return $false
}

function Test-LineaCoincide([string]$Texto, [string]$Patron, [bool]$DistingueMayusculas) {
    # grep -E sobre texto de varias lineas: el patron se aplica linea a linea, nunca a traves de saltos de linea.
    foreach ($l in @(Split-Lineas $Texto)) {
        if ($DistingueMayusculas) { if ($l -cmatch $Patron) { return $true } }
        else { if ($l -match $Patron) { return $true } }
    }
    return $false
}

function Invoke-GobernanzaCuerpoPr {
    # Devuelve @{ Problemas; Lineas } con el mismo esquema de salida que el .sh: lineas "OK ..." / "PROBLEMA ...",
    # una linea vacia y "Problemas: N". La prosa va sin tildes (script en ASCII); la paridad con el .sh se
    # comprueba por veredicto, etiquetas y contador, no por texto.
    param([string]$Cuerpo, [string[]]$Ficheros = @(), [string]$Autor = '')

    $ficheroRoles = 'deploy/bootstrap/roles-de-cluster.sql'
    $limitePaginacion = 3000
    $lineas = New-Object System.Collections.Generic.List[string]
    $problemas = 0
    $lineasCuerpo = @(Split-Lineas $Cuerpo)
    $numFicheros = @($Ficheros | Where-Object { $_ -ne '' }).Count

    # Regla 1: paso operativo de roles de cluster.
    if ($numFicheros -ge $limitePaginacion) {
        $lineas.Add("PROBLEMA  Esta PR toca $numFicheros ficheros o mas: la API de GitHub trunca /pulls/N/files en $limitePaginacion y no se puede confirmar si toca o no $ficheroRoles. Revisar el diff a mano.")
        $problemas++
    }
    elseif ($Ficheros -ccontains $ficheroRoles) {
        $seccion = Get-SeccionCuerpo $lineasCuerpo '## Paso operativo en servidores'
        if (-not (Test-SeccionConContenido $seccion)) {
            $lineas.Add("PROBLEMA  Esta PR toca $ficheroRoles pero el cuerpo no tiene la seccion '## Paso operativo en servidores' (o esta vacia): ningun adaptador de despliegue ejecuta roles-de-cluster.sql, el paso manual hay que declararlo.")
            $problemas++
        }
        elseif ($seccion -notmatch 'staging') {
            $lineas.Add("PROBLEMA  La seccion 'Paso operativo en servidores' no menciona 'staging'.")
            $problemas++
        }
        elseif ($seccion -notmatch 'producci') {
            $lineas.Add("PROBLEMA  La seccion 'Paso operativo en servidores' no menciona 'produccion'.")
            $problemas++
        }
        else {
            $lineas.Add('OK        Paso operativo de roles de cluster: seccion presente, nombra staging y produccion.')
        }
    }
    else {
        $lineas.Add("OK        No toca $ficheroRoles : la regla no aplica.")
    }

    # Regla 2: revision Codex en el cuerpo.
    if ($Autor -ceq 'dependabot[bot]') {
        $lineas.Add('OK        Autor dependabot[bot]: regla de revision Codex no aplica.')
    }
    else {
        $seccion = Get-SeccionRevision $lineasCuerpo
        # Sin comentarios HTML de una sola linea (SECCION_LIMPIA del .sh).
        $limpia = ((@(Split-Lineas $seccion) | ForEach-Object { $_ -replace '<!--[^>]*-->', '' }) -join "`n")
        if (-not (Test-SeccionConContenido $seccion)) {
            $lineas.Add("PROBLEMA  Falta la seccion '## Revision Codex' en el cuerpo (o esta vacia): lineas 'Revisor:', 'Refutacion:' y el veredicto ('sin hallazgos' o 'aceptados N, rechazados M').")
            $problemas++
        }
        elseif (Test-LineaCoincide $seccion 'resultados?[ \t\r\f\v\-]+abajo' $false) {
            $lineas.Add("PROBLEMA  La seccion 'Revision Codex' tiene el marcador provisional 'resultado abajo'.")
            $problemas++
        }
        elseif (Test-LineaCoincide $seccion '\bpendiente\b' $false) {
            $lineas.Add("PROBLEMA  La seccion 'Revision Codex' tiene el marcador provisional 'pendiente' (tampoco vale el nombre de estado 'Pendiente').")
            $problemas++
        }
        elseif (Test-LineaCoincide $seccion '\bTODOs?\b' $true) {
            $lineas.Add("PROBLEMA  La seccion 'Revision Codex' tiene el marcador provisional 'TODO'.")
            $problemas++
        }
        # Espacio = clase ASCII explicita (como el [[:space:]] del .sh): `\s` de .NET casaria ademas con NBSP y
        # compania, y el veredicto divergiria del .sh. Mismos patrones que el .sh, sin tildes en la prosa.
        elseif (-not (Test-LineaCoincide $limpia '^[ \t\r\f\v>*_0-9.-]*Revisor[*_]*[ \t\r\f\v]*:[*_]*[ \t\r\f\v]*[`*_]*(revisor-puente|codex)([ \t\r\f\v:;,.()*_`]|$)' $false)) {
            $lineas.Add("PROBLEMA  La seccion 'Revision Codex' no nombra al revisor: falta una linea 'Revisor: revisor-puente' o 'Revisor: Codex'.")
            $problemas++
        }
        elseif (-not (Test-LineaCoincide $limpia '^[ \t\r\f\v>*_0-9.-]*(intentos[ \t\r\f\v]+de[ \t\r\f\v]+)?refutaci[^: \t\r\f\v]{1,3}n[*_]*[ \t\r\f\v]*:[*_]*[ \t\r\f\v]*[^ \t\r\f\v*_]' $false)) {
            $lineas.Add("PROBLEMA  La seccion 'Revision Codex' no dice que se intento refutar: falta una linea 'Refutacion: <que se intento romper>' con contenido.")
            $problemas++
        }
        elseif (-not (Test-LineaCoincide $limpia 'sin[ \t\r\f\v]+hallazgos|aceptad[oa]s?[^0-9]*[0-9]+.*rechazad[oa]s?[^0-9]*[0-9]+|rechazad[oa]s?[^0-9]*[0-9]+.*aceptad[oa]s?[^0-9]*[0-9]+' $false)) {
            $lineas.Add("PROBLEMA  La seccion 'Revision Codex' no da el veredicto contable: falta 'sin hallazgos' o 'aceptados N, rechazados M' (con numeros, en una sola linea).")
            $problemas++
        }
        else {
            $lineas.Add("OK        Seccion 'Revision Codex' presente, con revisor, refutacion y veredicto, y sin marcadores provisionales.")
        }
    }

    $lineas.Add('')
    $lineas.Add("Problemas: $problemas")
    return [pscustomobject]@{ Problemas = $problemas; Lineas = $lineas.ToArray() }
}

function Assert-ProyectoDeTestPermitido([string]$Ruta) {
    # Lista cerrada: este preflight solo ejecuta estos cuatro proyectos. IntegrationTests y E2ETests necesitan
    # PostgreSQL / navegadores y solo corren en CI; no hay bandera para saltarse esta guarda.
    $r = $Ruta.Replace('\', '/').TrimEnd('/')
    if ($r -match '(?i)integration|e2e') {
        throw "preflight-pr: '$Ruta' es un proyecto de integracion o E2E; esos tests solo corren en CI y este script nunca los ejecuta."
    }
    if ($r -notmatch '^tests/CaeManager\.(Domain|Application|Architecture|Web)\.Tests$') {
        throw "preflight-pr: '$Ruta' no esta en la lista de proyectos de test permitidos (Domain, Application, Architecture, Web)."
    }
}

function Assert-ComandoPermitido([string]$Comando) {
    # Guarda sobre el COMANDO que de verdad se va a ejecutar (Invoke-Paso y New-OrdenDell), no sobre un argumento
    # del llamador: nada que mencione Integration o E2E, y todo `dotnet test` apunta a uno de los cuatro proyectos.
    if ($Comando -match '(?i)integration|e2e') {
        throw "preflight-pr: el comando '$Comando' menciona un proyecto de integracion o E2E; esos tests solo corren en CI."
    }
    if ($Comando -match '(?i)\bdotnet\s+(test|vstest|run|exec)\b') {
        $m = [regex]::Match($Comando, '(?i)^\s*dotnet\s+test\s+("?)([^"\s]+)\1(\s|$)')
        if (-not $m.Success) { throw "preflight-pr: el comando '$Comando' no es un 'dotnet test <proyecto>' de la lista permitida." }
        Assert-ProyectoDeTestPermitido $m.Groups[2].Value
    }
}

function Get-ArgumentosXunitEnPlaza([bool]$ModoPlaza, [int]$Nucleos, [int]$Plazas = 4) {
    # -maxcpucount limita los nodos de MSBuild, no los hilos de xUnit: sin esto cada preflight en plaza corre
    # sus tests con tantos hilos como nucleos (xUnit 2, sin xunit.runner.json en Application ni Web), y con 4
    # plazas ocupadas la maquina tiene 4 veces mas hilos de test que nucleos. Los tests con una guarda de tiempo
    # real (WaitFor* de bUnit, WaitAsync) caducaban entonces sin que el codigo fallara. Con plaza, cada preflight
    # usa su parte de los nucleos; sin plaza (CI o sin modulo), nada cambia. Va al final del comando: todo lo
    # que sigue a `--` son RunSettings (la misma sintaxis que el bloque de integracion de ci.yml). Suelo de 2
    # hilos: con 1 solo, un test que bloquee su hilo esperando una continuacion del mismo contexto colgaria la
    # corrida entera (hipotesis de la revision, no observada; en la ROG, 16 / 4 = 4 y el suelo no actua).
    if (-not $ModoPlaza) { return '' }
    $hilos = [int][Math]::Max(2, [Math]::Floor($Nucleos / [Math]::Max(1, $Plazas)))
    return " -- xUnit.MaxParallelThreads=$hilos"
}

function Resolve-RemotoDelRepositorio([object[]]$Remotos) {
    # Remoto contra el que se mide todo (frescura, diff del cuerpo, rama empujada para la Dell). Desde
    # 2026-11-30 el repositorio vive en christophercastrop/Project-Hydra y `origin` de los clones de la ROG
    # sigue apuntando a HydraProyect, que GitHub tiene deshabilitado: medir contra origin/main comparaba con
    # una referencia local que ya no se actualiza, sin avisar. Primero el remoto cuya URL es el repositorio
    # vivo (en CI es `origin`, el del checkout); si ninguno lo es, el remoto llamado `personal`; si tampoco
    # existe, $null y quien llama corta. $Remotos: objetos con Nombre y Url (ver Get-RemotosGit).
    $vivo = @($Remotos | Where-Object { "$($_.Url)" -match '(?i)^(https://([^/@]+@)?github\.com/|ssh://git@github\.com/|git@github\.com:)christophercastrop/Project-Hydra(\.git)?/?$' })
    if ($vivo.Count -gt 0) { return $vivo[0].Nombre }
    if (@($Remotos | Where-Object { $_.Nombre -eq 'personal' }).Count -gt 0) { return 'personal' }
    return $null
}

function Get-RemotosGit {
    foreach ($n in @(git remote 2>$null)) {
        [pscustomobject]@{ Nombre = "$n"; Url = "$(git remote get-url $n 2>$null)" }
    }
}

function Test-CambiosSeguidos([string]$Ruta = '.') {
    # $true si el arbol de $Ruta tiene cambios en ficheros SEGUIDOS (modificados, en el indice o borrados).
    # Los ficheros sin seguimiento no cuentan: no forman parte de lo empujado, que es lo que compila la Dell,
    # y un log o un borrador sin seguimiento no debe impedir el salto (el 2026-12-08 un preflight.log sin
    # seguimiento dejo la Dell ociosa durante horas). Si git falla, se trata como sucio: sin certeza no se salta.
    $salida = @(git -C $Ruta status --porcelain --untracked-files=no 2>$null)
    if ($LASTEXITCODE -ne 0) { return $true }
    return $salida.Count -gt 0
}

function Get-PasosPreflight([bool]$ModoPlaza, [bool]$AplicarFormato) {
    # Mismo orden y argumentos en ambas maquinas. Cada tabla se puede pasar directamente a Invoke-Paso.
    $mcpu = if ($ModoPlaza) { ' -maxcpucount:4' } else { '' }
    $argsXunit = Get-ArgumentosXunitEnPlaza $ModoPlaza ([Environment]::ProcessorCount)
    @{ Nombre = 'Restaurar dependencias'; Comando = 'dotnet restore CaeManager.slnx' + $mcpu }
    @{
        Nombre = 'Compilar (warnings como errores)'
        Comando = 'dotnet build CaeManager.slnx --no-restore -warnaserror -nodeReuse:false' + $mcpu
        Pista = 'Corrige el primer error de compilacion; el CI usa -warnaserror: un warning tambien tumba.'
    }
    if ($AplicarFormato) {
        @{ Nombre = 'Formato: aplicar (dotnet format)'; Comando = 'dotnet format CaeManager.slnx --no-restore' }
    }
    @{
        Nombre = 'Formato (verify-no-changes)'
        Comando = 'dotnet format CaeManager.slnx --no-restore --verify-no-changes'
        Pista = 'Ejecuta de nuevo con -Corregir para aplicar el formato, revisa el diff y commitea.'
    }
    foreach ($par in @(
            @('Tests de Domain', 'tests/CaeManager.Domain.Tests'),
            @('Tests de Application', 'tests/CaeManager.Application.Tests'),
            @('Tests de Architecture (ratchets)', 'tests/CaeManager.Architecture.Tests'),
            @('Tests de Web (bUnit)', 'tests/CaeManager.Web.Tests'))) {
        @{ Nombre = $par[0]; Comando = ("dotnet test {0} --no-restore -nodeReuse:false" -f $par[1]) + $mcpu + $argsXunit; EsTest = $true }
    }
}

function New-OrdenDell($Pasos) {
    # Invoke-ParallelBuild inserta la orden en un -EncodedCommand. Compartir la plantilla de test
    # deja sitio para la envoltura y la rama bajo el limite de cmd.exe (8191 caracteres).
    $plantilla = ''
    $ordenes = foreach ($paso in $Pasos) {
        Assert-ComandoPermitido $paso.Comando
        if ($paso.EsTest) {
            $proyecto = $paso.Comando.Split(' ')[2]
            $modelo = $paso.Comando.Replace($proyecto, 'tests/CaeManager.$p.Tests')
            if ($plantilla -and $plantilla -cne $modelo) { throw 'Los argumentos de test difieren entre proyectos' }
            $plantilla = $modelo
            $proyecto.Split('.')[1]
        }
        else { $paso.Comando }
    }
    # cmd redirige stderr antes de que PowerShell 5.1 lo convierta en excepcion con ErrorActionPreference=Stop.
    # El auxiliar recoge LASTEXITCODE al volver y libera el cerrojo del worktree en su finally.
    # Un throw en la Dell devuelve 1, igual que un build rojo. Invalidar por stdout antes de relanzar.
    $orden = @'
try{{
$i=0
foreach($p in '{0}'){{
if($p -notlike 'dotnet *'){{$p="{1}"}}
$t=[Diagnostics.Stopwatch]::StartNew()
cmd.exe /d /c "$p 2>&1"
$c=$LASTEXITCODE
"PF-PASO $i $c $([int]$t.Elapsed.TotalSeconds)"
if($c){{break}}
$i++
}}
if((git rev-parse HEAD) -ne $sha -or $LASTEXITCODE -or (git status --porcelain --untracked-files=no) -or $LASTEXITCODE){{throw 'Arbol modificado'}}
$LASTEXITCODE=$c
}}catch{{"BLD-ERROR: $_";throw}}
'@
    return $orden -f ($ordenes -join "','"), $plantilla
}

function Get-AuxiliarDell {
    return {
        param([int]$LimiteMs = 7200000)
        $ErrorActionPreference = 'Stop'
        try {
            # El propietario del mutex se limita aunque muera el padre. Un runspace independiente
            # sigue avanzando incluso si el hilo de Invoke-ParallelBuild esta bloqueado en ssh.
            $vigia = [powershell]::Create().AddScript({
                param($ms)
                [Threading.Thread]::Sleep($ms)
                try { & taskkill.exe /T /F /PID $PID 2>$null | Out-Null }
                finally { [Diagnostics.Process]::GetCurrentProcess().Kill() }
            }).AddArgument($LimiteMs)
            $null = $vigia.BeginInvoke()
            $lr = git ls-remote $env:PF_REMOTO "refs/heads/$env:PF_RAMA" 2>$null
            if ($LASTEXITCODE -ne 0 -or ("$lr" -split '\s+')[0] -ne $env:PF_HEAD) { throw 'La rama empujada no es HEAD.' }
            . $env:PF_BLD
            $r = Invoke-ParallelBuild -Branch $env:PF_RAMA -SoloDell -Command $env:PF_ORDEN -RepoRoot $PWD.Path
            [IO.File]::WriteAllText($env:PF_LOG, "$($r.Output)`nPF-FIN $($r.Dest) $($r.Sha) $($r.ExitCode)`n")
            # Con `exit`, el hilo de $vigia mantendria vivo el proceso hasta agotar el limite.
            [Environment]::Exit(0)
        }
        catch {
            [IO.File]::WriteAllText($env:PF_LOG, $_.Exception.Message)
            [Environment]::Exit(1)
        }
    }
}

function Start-CompilacionEnDell($Pasos) {
    $bld = Join-Path (Split-Path -Parent $moduloPlazas) 'Invoke-ParallelBuild.ps1'
    if (-not (Test-Path -LiteralPath $bld -PathType Leaf)) { throw "no existe $bld" }
    $rama = git symbolic-ref --quiet --short HEAD 2>$null
    if (-not $rama -or $rama -match "'") { throw 'HEAD sin rama utilizable por la Dell' }
    if (Test-CambiosSeguidos) { throw 'hay cambios en ficheros seguidos' }
    $head = git rev-parse HEAD 2>$null
    if ($LASTEXITCODE -ne 0 -or $head -notmatch '^[0-9a-f]{40}$') { throw 'no se pudo leer HEAD' }

    # bld.ps1 omite Output en verde. Su funcion devuelve el log tambien en verde y con -SoloDell
    # sondea y toma exclusivamente una plaza de la Dell, sin espera. El proceso hijo posee el mutex.
    $hijo = Get-AuxiliarDell
    $log = Join-Path $logs 'Preflight-Dell.log'
    $psi = New-Object Diagnostics.ProcessStartInfo
    $psi.FileName = 'powershell.exe'
    $psi.Arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand ' + [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($hijo.ToString()))
    $psi.UseShellExecute = $false
    $psi.WorkingDirectory = $raiz
    $psi.EnvironmentVariables['PF_BLD'] = $bld
    $psi.EnvironmentVariables['PF_RAMA'] = $rama
    $psi.EnvironmentVariables['PF_HEAD'] = $head
    $psi.EnvironmentVariables['PF_REMOTO'] = $remotoRepo
    $psi.EnvironmentVariables['PF_ORDEN'] = New-OrdenDell $Pasos
    $psi.EnvironmentVariables['PF_LOG'] = $log
    Write-Host ">>> Preflight en la Dell ($rama @ $($head.Substring(0, 9)))" -ForegroundColor Cyan
    $proc = if ($prioridadBaja) { Start-ProcesoPrioridadBaja $psi } else { [Diagnostics.Process]::Start($psi) }
    return [pscustomobject]@{ Proc = $proc; Log = $log; Sha = $head; Resultados = @() }
}

function Test-ErrorDeRamaDell([string]$Comando, [string]$Salida) {
    # El prefijo CS tambien cubre escritura de binarios y simbolos (CS0016/0041/2012), lectura
    # (CS1504/2001), referencias (CS0006) y carga de analizadores (CS8032). Admitir solo errores
    # conocidos del codigo. Si se mezclan con otro diagnostico dudoso, repetir todo el plan.
    # Una excepcion de la herramienta puede salir sin codigo, incluso tras los avisos de formato.
    if ($Salida -match '\b(?:Unhandled exception|System\.[\w.]*Exception)\b') { return $false }
    $compila = $Comando -like 'dotnet build *'
    $formato = $Comando -like 'dotnet format *'
    $encontrado = $false
    foreach ($linea in ($Salida -split "`n")) {
        if ($linea -notmatch '^\s*(?:(.*?):\s*)?(?:fatal\s+)?error\b\s*([^\s:]*)') { continue }
        $origen = $Matches[1]
        $codigo = $Matches[2]
        $encontrado = $true
        if ($compila -and $codigo -cin @(
            'CS0029', 'CS0103', 'CS0117', 'CS0120', 'CS0161', 'CS0165', 'CS0266',
            'CS1001', 'CS1002', 'CS1003', 'CS1026', 'CS1061', 'CS1503', 'CS1513', 'CS1519',
            'CS8600', 'CS8602', 'CS8603', 'CS8604', 'CS8618'
        )) { continue }
        # Solo conflictos de versiones. Fuentes, cache y auditoria de NuGet dependen de la maquina.
        if (-not $formato -and $codigo -cin @('NU1605', 'NU1608')) { continue }
        if ($origen -match '\(\d+,\d+\)\s*$') {
            if ($formato -and $codigo -ceq 'WHITESPACE') { continue }
            if (($compila -or $formato) -and $codigo -cmatch '^(CA|IDE|RZ|BL|SYSLIB|ASP|xUnit)\d+$') { continue }
        }
        # Incluye MSBuild (copias, bloqueos, SDK), errores sin codigo y codigos desconocidos.
        return $false
    }
    return $encontrado
}

function Get-ResultadoDell($Remoto, $Pasos, [int]$LimiteMs = 7200000) {
    # El limite incluye sondeo, reserva, transporte y los siete pasos. Al morir el propietario
    # del mutex, PlazaCompilacion recupera la plaza como abandonada. Cortar ssh no confirma que
    # haya terminado el proceso remoto. El cerrojo de Invoke-ParallelBuild solo cubre su worktree
    # (caduca a las 3 h), por lo que otra rama podria ocupar la plaza mientras aquel sigue activo.
    $proc = $Remoto.Proc
    try {
        if (-not $proc.WaitForExit($LimiteMs)) {
            [IO.File]::AppendAllText($Remoto.Log, "`nTiempo agotado esperando a la Dell ($LimiteMs ms).")
            return 'invalido (tiempo agotado)'
        }
        if ($proc.ExitCode -ne 0) { return 'invalido (fallo del auxiliar)' }
    }
    finally {
        if (-not $proc.HasExited) {
            & taskkill.exe /T /F /PID $proc.Id 2>$null | Out-Null
            if (-not $proc.HasExited) { $proc.Kill() }
        }
        $proc.Dispose()
    }

    $texto = [IO.File]::ReadAllText($Remoto.Log)
    if ($texto -notmatch '(?m)^PF-FIN dell ([0-9a-f]{40}) (-?\d+)\s*\z' -or $Matches[1] -ne $Remoto.Sha) {
        return 'invalido (destino, SHA o cierre de la Dell)'
    }
    $codigo = [int]$Matches[2]
    if ($texto -notmatch "(?m)^BLD-SHA=$($Remoto.Sha)\r?$" -or $texto -match '(?m)^BLD-ERROR:') {
        return 'invalido (sin confirmacion del SHA)'
    }
    if ((git rev-parse HEAD 2>$null) -ne $Remoto.Sha -or $LASTEXITCODE -or (Test-CambiosSeguidos)) {
        return 'invalido (HEAD o el arbol de trabajo cambiaron durante la espera)'
    }

    # Solo cuenta la salida entre cierres consecutivos. Un Total de Domain nunca acredita Web.
    $marcas = [regex]::Matches($texto, '(?m)^PF-PASO (\d+) (-?\d+) (\d+)\r?$')
    if ($marcas.Count -gt $Pasos.Count) { return 'invalido (sobran pasos)' }
    $inicio = 0
    for ($i = 0; $i -lt $Pasos.Count; $i++) {
        $paso = $Pasos[$i]
        $m = $marcas[$i]
        if (-not $m -or [int]$m.Groups[1].Value -ne $i) { return "invalido (falta el paso $i)" }
        $salida = $texto.Substring($inicio, $m.Index - $inicio)
        $inicio = $m.Index + $m.Length
        $cod = [int]$m.Groups[2].Value
        $nombre = "$($paso.Nombre) [Dell]"
        if ($paso.EsTest) {
            $total = 0
            foreach ($linea in ($salida -split "`n")) {
                if ($linea -match 'Total( de pruebas)?:\s*(\d+)') { $total += [int]$Matches[2] }
            }
            if ($total -eq 0) { return "invalido ($nombre sin pruebas acreditadas)" }
            $nombre += " [$total pruebas]"
        }
        $estado = 'PASA'
        if ($cod -ne 0) {
            if ($codigo -ne $cod -or $marcas.Count -ne ($i + 1)) { return 'invalido (cierre incoherente)' }
            # Sin evidencia del fallo de la rama (disco, transporte, descubrimiento...), repetir en local.
            if ($paso.EsTest) {
                if ($salida -notmatch '(Failed|Con error|Errores):\s*[1-9]') { return "invalido ($nombre sin pruebas fallidas)" }
            }
            elseif (-not (Test-ErrorDeRamaDell $paso.Comando $salida)) {
                return "invalido ($nombre sin error de la rama)"
            }
            $estado = 'FALLA'
        }
        $Remoto.Resultados += [pscustomobject]@{ Paso = $nombre; Estado = $estado; Segundos = [int]$m.Groups[3].Value }
        if ($cod -ne 0) { return 'falla' }
    }
    if ($codigo -ne 0) { return 'invalido (codigo final incoherente)' }
    return 'pasa'
}

function Get-DestinoPreflight($Pasos, [bool]$ModoPlaza, [bool]$AplicarFormato) {
    $destino = @{ Plaza = $null; Remoto = $null; Veredicto = '' }
    if (-not $ModoPlaza) { return $destino }

    # La Dell primero: con la plaza local por delante quedaba ociosa mientras esta maquina tuviera una libre.
    # -Corregir debe modificar el arbol local. Una vez en la Dell, terminar alli evita duplicar
    # trabajo y mezclar resultados de dos arboles aunque se libere una plaza local.
    if (-not $AplicarFormato) {
        try {
            $destino.Remoto = Start-CompilacionEnDell $Pasos
            $destino.Veredicto = Get-ResultadoDell $destino.Remoto $Pasos
        }
        catch { $destino.Veredicto = "invalido ($($_.Exception.Message))" }
        if ($destino.Veredicto -in @('pasa', 'falla')) { return $destino }
        $aviso = "Resultado de la Dell $($destino.Veredicto). Se ejecuta todo en local."
        if ($destino.Remoto) { $aviso += " Log: $($destino.Remoto.Log)" }
        [void]$avisos.Add($aviso)
        Write-Host "AVISO: $aviso" -ForegroundColor Yellow
    }
    $destino.Plaza = Enter-PlazaCompilacion
    return $destino
}

function Add-OmitidoPr([string]$Nombre) {
    [void]$resultados.Add([pscustomobject]@{ Paso = $Nombre; Estado = 'OMITIDO'; Segundos = 0 })
}

function Invoke-PasosPreflight($Destino, $Pasos, [bool]$Corregir, [scriptblock]$EjecutarPaso) {
    if ($Destino.Veredicto -in @('pasa', 'falla')) {
        $remoto = $Destino.Remoto
        [void]$resultados.AddRange($remoto.Resultados)
        if ($Destino.Veredicto -eq 'falla') {
            $ultimo = $resultados[$resultados.Count - 1]
            for ($i = $resultados.Count; $i -lt $Pasos.Count; $i++) {
                Add-OmitidoPr "$($Pasos[$i].Nombre) [Dell]"
            }
            Get-Content -LiteralPath $remoto.Log -Encoding UTF8 | Select-String -Pattern 'error|Failed|Con error' |
                ForEach-Object { $_.Line.Trim() } | Select-Object -Unique -First 25 | ForEach-Object { Write-Host "    $_" }
            Stop-Con $ultimo.Paso
        }
        return
    }

    foreach ($paso in $Pasos) {
        & $EjecutarPaso @paso
        if ($Corregir -and $paso.Comando -eq 'dotnet format CaeManager.slnx --no-restore') {
            [void]$avisos.Add('-Corregir ha aplicado el formato: hay cambios sin commitear, revisalos con git diff y anadelos al commit.')
        }
    }
}

# Carga como biblioteca: solo quedan definidas las funciones de arriba.
if ($MyInvocation.InvocationName -eq '.') { return }

# ---------------------------------------------------------------------------------------------------------
# Ejecucion
# ---------------------------------------------------------------------------------------------------------

$ErrorActionPreference = 'Continue'
Set-Location (Split-Path -Parent $PSScriptRoot)
$raiz = (Get-Location).Path
$reloj = [Diagnostics.Stopwatch]::StartNew()

if ($CuerpoPr -ne '' -and -not (Test-Path -LiteralPath $CuerpoPr -PathType Leaf)) {
    Write-Host "USO: -CuerpoPr '$CuerpoPr' no es un fichero." -ForegroundColor Red
    exit 2
}

$raizLogs = Join-Path $env:TEMP 'preflight-pr'
$carpetaWorktree = (Split-Path -Leaf $raiz) -replace '[^\w.-]+', '-'
$logs = Join-Path $raizLogs ('{0}-{1}-{2}' -f $carpetaWorktree, (Get-Date -Format 'yyyyMMdd-HHmmss'), $PID)
New-Item -ItemType Directory -Force $logs | Out-Null
# Limpieza de ejecuciones viejas (>7 dias); nunca las recientes, que pueden estar en uso.
Get-ChildItem -LiteralPath $raizLogs -ErrorAction SilentlyContinue |
    Where-Object { $_.PSIsContainer -and $_.LastWriteTime -lt (Get-Date).AddDays(-7) } |
    ForEach-Object { try { Remove-Item -LiteralPath $_.FullName -Recurse -Force -ErrorAction Stop } catch {} }

$resultados = New-Object System.Collections.ArrayList
$avisos = New-Object System.Collections.ArrayList

# Plaza de compilacion de maquina (solo en la maquina de desarrollo). El modulo vive fuera del repositorio
# (%USERPROFILE%\.claude\scripts\PlazaCompilacion.ps1; HYDRA_PLAZA_COMPILACION lo sustituye). Con el modulo:
# como mucho 4 preflights o bld compilando a la vez en la maquina, cada uno con -maxcpucount:4. Sin el modulo,
# o en CI, todo sigue como antes.
# Prioridad BelowNormal de los procesos de compilacion y test: solo con HYDRA_BLD_PRIORIDAD_BAJA=1, la misma
# variable que usa bld (Invoke-ParallelBuild.ps1). Transicion (2026-11-17): mientras queden ramas con el
# preflight antiguo, que corre en Normal, BelowNormal deja sin CPU a quien lo usa (medido: pasos ficticios de
# 18 s a 60 s); por defecto, Normal. Las plazas y -maxcpucount:4 van siempre.
$enCi = ($env:GITHUB_ACTIONS -eq 'true') -or (-not [string]::IsNullOrEmpty($env:CI) -and $env:CI -notin @('false', '0'))
$modoPlaza = $false
$plaza = $null
$remoto = $null
$moduloPlazas = ''
if (-not $enCi) {
    $moduloPlazas = $env:HYDRA_PLAZA_COMPILACION
    if ([string]::IsNullOrEmpty($moduloPlazas) -and $env:USERPROFILE) {
        $moduloPlazas = Join-Path $env:USERPROFILE '.claude\scripts\PlazaCompilacion.ps1'
    }
    if ($moduloPlazas -and (Test-Path -LiteralPath $moduloPlazas -PathType Leaf)) {
        try { . $moduloPlazas; $modoPlaza = $true }
        catch { [void]$avisos.Add("no se pudo cargar $moduloPlazas ($($_.Exception.Message)): se compila sin plaza.") }
    }
}
$prioridadBaja = $modoPlaza -and ($env:HYDRA_BLD_PRIORIDAD_BAJA -eq '1')

function Write-Resumen([int]$Codigo, [string]$Causa) {
    Write-Host "`n=== Resumen preflight-pr ==="
    $resultados | ForEach-Object { '{0,-40} {1,-10} {2,6} s' -f $_.Paso, $_.Estado, $_.Segundos } | Write-Host
    Write-Host ('Tiempo total: {0:mm\:ss} ({1} s)' -f $reloj.Elapsed, [int]$reloj.Elapsed.TotalSeconds)
    Write-Host "Logs de esta ejecucion: $logs"
    if ($remoto) { Write-Host "Log completo de la Dell: $($remoto.Log)" }
    foreach ($a in $avisos) { Write-Host "AVISO: $a" -ForegroundColor Yellow }
    if ($Codigo -eq 0) { Write-Host "`nPREFLIGHT-PR: PASA" -ForegroundColor Green }
    else { Write-Host "`nPREFLIGHT-PR: FALLA - $Causa" -ForegroundColor Red }
}

function Stop-Con([string]$Causa) {
    if ($plaza) { Exit-PlazaCompilacion $plaza }
    Write-Resumen 1 $Causa
    exit 1
}

function Invoke-Paso([string]$Nombre, [string]$Comando, [string]$Pista = '', [switch]$EsTest) {
    # El veredicto es el codigo de salida de ESTE proceso (cmd.exe /s /c con su redireccion al log propio);
    # el log solo se lee para mostrar errores y, en los pasos de tests, para exigir que corrieran pruebas.
    # cmd.exe y WaitForExit en vez de Start-Process -Wait: este ultimo espera tambien a
    # los procesos hijos que dejan los servidores de MSBuild y se quedaria colgado.
    Assert-ComandoPermitido $Comando
    $log = Join-Path $logs (($Nombre -replace '[^\w]+', '-') + '.log')
    $sw = [Diagnostics.Stopwatch]::StartNew()
    Write-Host ">>> $Nombre" -ForegroundColor Cyan
    $psi = New-Object Diagnostics.ProcessStartInfo
    $psi.FileName = 'cmd.exe'
    $psi.Arguments = "/d /s /c `"$Comando > `"$log`" 2>&1`""
    $psi.UseShellExecute = $false
    $psi.WorkingDirectory = $raiz
    # Con HYDRA_BLD_PRIORIDAD_BAJA=1: el proceso (y cmd -> dotnet -> nodos MSBuild y testhost) nace en BelowNormal.
    $proc = if ($prioridadBaja) { Start-ProcesoPrioridadBaja $psi } else { [Diagnostics.Process]::Start($psi) }
    $proc.WaitForExit()
    $codigo = $proc.ExitCode
    $proc.Dispose()
    $seg = [int]$sw.Elapsed.TotalSeconds
    if ($codigo -eq 0 -and $EsTest) {
        # Un `dotnet test` sin pruebas descubiertas sale con 0: sin esto seria un verde falso (mismo control que gate.sh).
        $total = 0; $vistos = 0
        foreach ($m in (Select-String -LiteralPath $log -Pattern 'Total( de pruebas)?:\s*(\d+)')) {
            $total += [int]$m.Matches[0].Groups[2].Value; $vistos++
        }
        if ($vistos -eq 0) { $codigo = 1; Write-Host "    el resultado no trae el resumen de pruebas: no se sabe cuantas corrieron" -ForegroundColor Red }
        elseif ($total -eq 0) { $codigo = 1; Write-Host "    0 pruebas ejecutadas (descubrimiento roto): un verde sin pruebas no cuenta" -ForegroundColor Red }
        else { $Nombre = "$Nombre [$total pruebas]" }
    }
    if ($codigo -eq 0) {
        [void]$resultados.Add([pscustomobject]@{ Paso = $Nombre; Estado = 'PASA'; Segundos = $seg })
        Write-Host "OK  $Nombre ($seg s)" -ForegroundColor Green
        return
    }
    [void]$resultados.Add([pscustomobject]@{ Paso = $Nombre; Estado = 'FALLA'; Segundos = $seg })
    Write-Host "--- $Nombre : FALLA (codigo de salida $codigo)" -ForegroundColor Red
    Write-Host "    log completo: $log"
    if (Test-Path -LiteralPath $log) {
        Get-Content -LiteralPath $log | Select-String -Pattern 'error|Failed|Con error' |
            ForEach-Object { $_.Line.Trim() } | Select-Object -Unique -First 25 | ForEach-Object { Write-Host "    $_" }
    }
    if ($Pista -ne '') { Write-Host "    $Pista" -ForegroundColor Yellow }
    Stop-Con "$Nombre (codigo $codigo)"
}

# 0. Remoto del repositorio y frescura respecto a su main. Sin remoto o sin fetch, corta: compararse con un
# main local viejo daria por buena una rama atrasada y calcularia el diff del cuerpo contra otra base.
$remotoRepo = Resolve-RemotoDelRepositorio @(Get-RemotosGit)
if (-not $remotoRepo) {
    Write-Host 'Ningun remoto apunta a christophercastrop/Project-Hydra ni se llama personal: no hay contra que medir la rama.' -ForegroundColor Red
    Stop-Con 'sin remoto del repositorio'
}
$mainRepo = "$remotoRepo/main"
git fetch $remotoRepo main --quiet
if ($LASTEXITCODE -ne 0) {
    Write-Host "git fetch $remotoRepo main ha fallado: sin el main actual no se puede medir la frescura ni el diff del cuerpo." -ForegroundColor Red
    Stop-Con "git fetch $remotoRepo main"
}
# Frescura: solo aviso, no corta.
git merge-base --is-ancestor $mainRepo HEAD 2>$null
if ($LASTEXITCODE -ne 0) {
    $atras = (git rev-list --count "HEAD..$mainRepo" 2>$null)
    $msg = "la rama NO contiene el ultimo $mainRepo (le faltan $atras commits). Integralo antes de encolar: git merge $mainRepo (o git rebase $mainRepo si la rama aun no esta publicada) y repite el preflight."
    [void]$avisos.Add($msg)
    Write-Host "AVISO: $msg" -ForegroundColor Yellow
}
else { Write-Host "OK  La rama contiene el ultimo $mainRepo." -ForegroundColor Green }

$pasos = @(Get-PasosPreflight $modoPlaza $Corregir)
try {
    $destino = Get-DestinoPreflight $pasos $modoPlaza $Corregir
}
catch {
    [void]$avisos.Add("no se pudo tomar plaza de compilacion ($($_.Exception.Message)): se compila sin plaza.")
    $destino = @{ Plaza = $null; Remoto = $null; Veredicto = '' }
}
$plaza = $destino.Plaza
$remoto = $destino.Remoto
try {
    Invoke-PasosPreflight $destino $pasos $Corregir ${function:Invoke-Paso}
}
finally {
    if ($plaza) { Exit-PlazaCompilacion $plaza; $plaza = $null }
}

# 5. Gobernanza del cuerpo de la PR.
if ($CuerpoPr -ne '') {
    $nombre = 'Gobernanza del cuerpo de la PR'
    $sw = [Diagnostics.Stopwatch]::StartNew()
    Write-Host ">>> $nombre" -ForegroundColor Cyan
    $cuerpo = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $CuerpoPr).Path, (New-Object Text.UTF8Encoding($false)))
    # --no-renames: un renombrado aparece como baja del nombre viejo y alta del nuevo, para ver ambas rutas
    # (como el .sh, que recibe filename y previous_filename).
    $tocados = @(git diff --name-only --no-renames "$mainRepo...HEAD" 2>$null)
    if ($LASTEXITCODE -ne 0) {
        [void]$resultados.Add([pscustomobject]@{ Paso = $nombre; Estado = 'FALLA'; Segundos = 0 })
        Write-Host "No se pudo calcular el diff contra $mainRepo." -ForegroundColor Red
        Stop-Con "$nombre (sin $mainRepo)"
    }
    $r = Invoke-GobernanzaCuerpoPr -Cuerpo $cuerpo -Ficheros $tocados -Autor $Autor
    $r.Lineas | ForEach-Object { Write-Host $_ }
    $seg = [int]$sw.Elapsed.TotalSeconds
    if ($r.Problemas -gt 0) {
        [void]$resultados.Add([pscustomobject]@{ Paso = $nombre; Estado = 'FALLA'; Segundos = $seg })
        Stop-Con "$nombre ($($r.Problemas) problema/s)"
    }
    [void]$resultados.Add([pscustomobject]@{ Paso = $nombre; Estado = 'PASA'; Segundos = $seg })
}
else {
    Add-OmitidoPr 'Gobernanza del cuerpo de la PR'
    Write-Host 'Sin -CuerpoPr: la gobernanza del cuerpo no se ha comprobado.' -ForegroundColor Yellow
}

$sucio = @(git status --porcelain 2>$null)
if ($sucio.Count -gt 0) {
    $validado = if ($destino.Veredicto -eq 'pasa') { "la Dell solo ha validado HEAD ($($remoto.Sha))" }
                else { 'el preflight ha validado el arbol de trabajo local' }
    [void]$avisos.Add("hay $($sucio.Count) fichero/s sin commitear: $validado. La PR solo lleva lo commiteado.")
}

Write-Resumen 0 ''
exit 0
