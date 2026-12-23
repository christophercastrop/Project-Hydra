<#
.SYNOPSIS
    Respalda a Google Drive lo que no vive en GitHub, sin exponer .git a la sincronizacion.

.DESCRIPTION
    El repositorio es publico, asi que GitHub no puede ser la copia de seguridad de todo:
    los ficheros locales con valores reales (*.local.md, appsettings.Development.json)
    estan deliberadamente fuera del control de versiones. Y sincronizar la carpeta de
    trabajo entera contra Drive es peor que no hacer nada: el cliente de Drive escribe
    dentro de .git mientras git escribe en el mismo sitio, que es una via conocida de
    corrupcion del historial, y de paso sube 15 GB de .claude/worktrees y de binarios
    de compilacion que se regeneran solos.

    Este script invierte el planteamiento: Drive no toca la carpeta de trabajo. Se le
    entregan estos artefactos cerrados por ejecucion:

      1. hydra-<fecha>.bundle          - el repositorio publico entero (todas las ramas)
                                          en un solo fichero, verificado antes de
                                          publicarse. Se restaura con `git clone`.
      2. hydra-negocio-<fecha>.bundle  - el repositorio de documentacion de negocio
                                          (docs/business/ hasta 2026-08-13, ahora vive
                                          aparte y SIN remoto — ver CLAUDE.md). Esta
                                          copia es su UNICA redundancia fuera del disco
                                          local: a diferencia del repo publico, no hay
                                          GitHub detras que lo respalde. Se omite en
                                          silencio si $RaizNegocio no existe.
      3. locales-<fecha>.zip           - los ficheros ignorados del repo publico que si
                                          importan, mas un parche con el trabajo sin
                                          commitear y los ficheros que git no sigue
                                          (nada de eso lo ve un bundle).
      4. negocio-locales-<fecha>.zip   - lo mismo para el repositorio de negocio. Se
                                          anadio el 2026-08-28, cuando se descubrio que
                                          el artefacto 3 solo miraba el repo publico:
                                          26 documentos de disenio de dominio llevaban
                                          dos semanas sin rastrear y fuera de toda
                                          copia. La asimetria estaba al reves — el repo
                                          sin remoto era el peor cubierto. No se genera
                                          si no hay nada pendiente.

    Cada artefacto se escribe con extension .part y solo se renombra al terminar, para
    que Drive nunca sincronice un fichero a medio escribir.

.PARAMETER Destino
    Carpeta de Drive donde se dejan los artefactos.

.PARAMETER RaizNegocio
    Repositorio local (sin remoto) con la documentacion de negocio. Si no existe en esta
    maquina, ese bundle simplemente no se genera — no es un error.

.PARAMETER Conservar
    Cuantas copias de cada tipo se mantienen. Las mas antiguas se borran.

.PARAMETER IncluirDatosSubidos
    Incluye src/CaeManager.Web/App_Data (documentos subidos). Apagado a proposito: son
    datos personales de trabajadores, y una cuenta personal de Google Drive no figura
    como subencargado en Project-Hydra-Negocio/tecnico/RGPD-TRATAMIENTO-DATOS.md. Actívalo solo si esa carpeta
    contiene unicamente datos de prueba.

.EXAMPLE
    pwsh scripts/respaldo-local.ps1
    powershell -ExecutionPolicy Bypass -File scripts\respaldo-local.ps1 -Conservar 30
#>
[CmdletBinding()]
param(
    [string]$Destino = "G:\Mi unidad\Hydra-Respaldos",
    [string]$RaizNegocio = "C:\Users\chris\Project-Hydra-Negocio",
    [int]$Conservar = 14,
    [switch]$IncluirDatosSubidos,
    # Repositorio que se respalda; permite usar este guion desde otro worktree.
    [string]$Raiz
)

$ErrorActionPreference = "Stop"

# Aqui y no como valor por defecto del parametro: con powershell.exe 5.1 -File,
# $PSScriptRoot todavia esta vacio cuando se evaluan los parametros.
if (-not $Raiz) { $Raiz = Split-Path -Parent $PSScriptRoot }
$Raiz = (Resolve-Path -LiteralPath $Raiz).ProviderPath.TrimEnd('\')

# Lo que no se pudo copiar. No detiene el respaldo, pero tampoco se calla: la tarea
# programada no guarda la salida, asi que se publica junto a las copias.
$incidencias = New-Object System.Collections.Generic.List[string]
function Anotar-Incidencia([string]$Texto) {
    $script:incidencias.Add($Texto)
    Write-Warning $Texto
}

$marca = Get-Date -Format "yyyy-MM-dd_HHmm"
$temporal = Join-Path $env:TEMP "hydra-respaldo-$marca"

function Escribir($mensaje) {
    Write-Host "[$(Get-Date -Format 'HH:mm:ss')] $mensaje"
}

# Reutilizada para el repo publico y para el de negocio: mismo criterio de verificacion
# para ambos, un bundle que no pasa `git bundle verify` no se publica nunca.
function Generar-Bundle([string]$RaizRepo, [string]$Prefijo, [string]$CarpetaTemporal) {
    $destinoBundle = Join-Path $CarpetaTemporal "$Prefijo-$marca.bundle"
    Push-Location $RaizRepo
    try {
        # Sin 2>&1: en Windows PowerShell 5.1 redirigir la salida de error de un
        # ejecutable nativo envuelve cada linea en un ErrorRecord y, con
        # $ErrorActionPreference = "Stop", aborta el script aunque git haya terminado
        # con codigo 0. git escribe su progreso por stderr, asi que aqui pasaria siempre.
        git bundle create $destinoBundle --all HEAD | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "git bundle create ($Prefijo) fallo con codigo $LASTEXITCODE" }

        git bundle verify $destinoBundle | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "El bundle de $Prefijo no supera 'git bundle verify'" }

        $ramasRepo = (git for-each-ref --format="%(refname:short)" refs/heads | Measure-Object).Count
        $commitsRepo = (git rev-list --all --count)
    }
    finally { Pop-Location }
    return [PSCustomObject]@{
        Ruta    = $destinoBundle
        Ramas   = $ramasRepo
        Commits = $commitsRepo
        MB      = [math]::Round((Get-Item $destinoBundle).Length / 1MB, 1)
    }
}

# Captura lo que NINGUN bundle ve: el trabajo sin commitear y los ficheros que git
# no sigue. Se extrajo a funcion cuando se descubrio (2026-08-28) que solo se aplicaba
# al repositorio publico: 26 documentos de disenio de dominio del repo de negocio
# llevaban dos semanas sin rastrear y, por tanto, fuera de toda copia — justo el repo
# que NO tiene remoto y para el que el bundle es la unica redundancia.
function Capturar-Local([string]$RaizRepo, [string]$AreaDestino, [string[]]$Patrones) {
    $copiados = 0
    New-Item -ItemType Directory -Path $AreaDestino -Force | Out-Null

    foreach ($patron in $Patrones) {
        $encontrados = Get-ChildItem -Path (Join-Path $RaizRepo $patron) -Force -ErrorAction SilentlyContinue
        foreach ($f in $encontrados) {
            $relativa = $f.FullName.Substring($RaizRepo.Length).TrimStart('\')
            $destinoF = Join-Path $AreaDestino $relativa
            New-Item -ItemType Directory -Path (Split-Path -Parent $destinoF) -Force | Out-Null
            Copy-Item $f.FullName $destinoF -Force
            $copiados++
        }
    }

    # git escribe los nombres en UTF-8 y Windows PowerShell 5.1 los lee con la pagina de
    # codigos de la consola: sin esto, un nombre con acentos no se encuentra al copiarlo.
    $codificacionPrevia = [Console]::OutputEncoding
    Push-Location $RaizRepo
    try {
        [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
        $parche = Join-Path $AreaDestino "cambios-sin-commitear.patch"
        # Lo escribe git y no una redireccion de PowerShell, que recodificaria el texto y
        # dejaria un parche que `git apply` no acepta.
        git diff --binary "--output=$parche" HEAD
        # Sin parche se sigue: los ficheros sin seguimiento aun se pueden salvar.
        if ($LASTEXITCODE -ne 0) { Anotar-Incidencia "Sin parche de cambios (git diff, codigo $LASTEXITCODE): $RaizRepo" }
        # El parche cuenta como elemento respaldado. Sin esto el guion decia
        # "0 elementos" mientras publicaba un zip con trabajo real dentro — un
        # mensaje asi invita a creer que el artefacto esta vacio y a ignorarlo.
        if (Test-Path -LiteralPath $parche) {
            if ((Get-Item -LiteralPath $parche).Length -eq 0) { Remove-Item -LiteralPath $parche -Force }
            else { $copiados++ }
        }

        # Los ficheros nuevos todavia sin `git add` no salen en `git diff HEAD`.
        # core.quotepath=false: por defecto git entrecomilla y escapa los nombres con
        # acentos, y Test-Path aborta el guion con "Caracteres no validos en la ruta".
        $nuevos = git -c core.quotepath=false ls-files --others --exclude-standard
        if ($LASTEXITCODE -ne 0) { throw "git ls-files fallo con codigo $LASTEXITCODE en $RaizRepo" }
        foreach ($n in $nuevos) {
            $origen = Join-Path $RaizRepo $n
            # LiteralPath: un corchete en el nombre no es un comodin.
            if (-not (Test-Path -LiteralPath $origen)) {
                Anotar-Incidencia "No se pudo leer y queda fuera de la copia: $origen"
                continue
            }
            $destinoN = Join-Path (Join-Path $AreaDestino "sin-seguimiento") $n
            try {
                New-Item -ItemType Directory -Path (Split-Path -Parent $destinoN) -Force | Out-Null
                Copy-Item -LiteralPath $origen -Destination $destinoN -Force
                $copiados++
            }
            catch { Anotar-Incidencia "No se pudo copiar: $origen ($($_.Exception.Message))" }
        }
    }
    finally {
        Pop-Location
        [Console]::OutputEncoding = $codificacionPrevia
    }

    return $copiados
}

if (-not (Test-Path (Join-Path $raiz ".git"))) {
    throw "No parece un repositorio git: $raiz"
}

# Se comprueba la unidad de Drive antes de trabajar: si no esta montada, fallar aqui es
# mejor que generar los artefactos y no poder colocarlos.
$unidad = Split-Path -Qualifier $Destino
if (-not (Test-Path $unidad)) {
    throw "La unidad de Google Drive ($unidad) no esta montada. Arranca Drive para escritorio y reintenta."
}
if (-not (Test-Path $Destino)) {
    New-Item -ItemType Directory -Path $Destino -Force | Out-Null
    Escribir "Creada la carpeta de destino: $Destino"
}
New-Item -ItemType Directory -Path $temporal -Force | Out-Null

try {
    # --- 1. Los repositorios ---------------------------------------------------------
    # --all incluye ramas, etiquetas y notas; HEAD entra aparte porque --all no lo
    # arrastra y sin el un `git clone` del bundle no sabe que rama sacar.
    Escribir "Generando el bundle del repositorio publico..."
    $infoHydra = Generar-Bundle -RaizRepo $raiz -Prefijo "hydra" -CarpetaTemporal $temporal
    $bundle = $infoHydra.Ruta
    $ramas = $infoHydra.Ramas
    $commits = $infoHydra.Commits
    Escribir "Bundle correcto: $ramas ramas, $commits commits, $($infoHydra.MB) MB"

    $bundleNegocio = $null
    if (Test-Path (Join-Path $RaizNegocio ".git")) {
        Escribir "Generando el bundle del repositorio de negocio (sin remoto)..."
        $infoNegocio = Generar-Bundle -RaizRepo $RaizNegocio -Prefijo "hydra-negocio" -CarpetaTemporal $temporal
        $bundleNegocio = $infoNegocio.Ruta
        Escribir "Bundle correcto: $($infoNegocio.Ramas) ramas, $($infoNegocio.Commits) commits, $($infoNegocio.MB) MB"
    }
    else {
        Escribir "Repositorio de negocio no encontrado en $RaizNegocio - se omite ese bundle."
    }

    # --- 2. Lo que los repositorios no guardan --------------------------------------
    # Se hace para LOS DOS repositorios. El de negocio lo necesita mas, no menos: no
    # tiene remoto, asi que su bundle es su unica redundancia y todo lo que quede sin
    # commitear ahi no existe en ningun otro sitio del mundo.
    $areaLocal = Join-Path $temporal "locales"

    # Ficheros ignorados a proposito pero que cuesta o es imposible regenerar.
    $patronesPublico = @(
        "*.local.md",
        "src\CaeManager.Web\appsettings.Development.json",
        ".claude\settings.local.json",
        ".claude\launch.json"
    )
    $copiados = Capturar-Local -RaizRepo $raiz -AreaDestino $areaLocal -Patrones $patronesPublico

    if ($IncluirDatosSubidos) {
        $datos = Join-Path $raiz "src\CaeManager.Web\App_Data"
        if (Test-Path $datos) {
            Escribir "AVISO: incluyendo App_Data (documentos subidos) por peticion explicita."
            Copy-Item $datos (Join-Path $areaLocal "App_Data") -Recurse -Force
        }
    }

    # Los worktrees son checkouts aparte: `git diff HEAD` en la raiz NO ve su
    # trabajo sin commitear. Se descubrio el 2026-08-28 auditando ramas abiertas —
    # habia cambios de codigo reales (DbContext, paginas Razor, informes, RLS) en
    # sesiones pausadas, ninguno respaldado. La guia de restauracion decia que
    # .claude/worktrees "se regenera solo": cierto para lo commiteado, falso para
    # esto. Se captura el parche y lo no rastreado de cada uno; el codigo
    # commiteado ya viaja en el bundle, que incluye --all.
    $raizWorktrees = Join-Path $areaLocal "worktrees"
    $conPendiente = 0
    Push-Location $raiz
    try { $listaWt = git worktree list --porcelain } finally { Pop-Location }
    foreach ($linea in $listaWt) {
        if ($linea -notlike "worktree *") { continue }
        $rutaWt = $linea.Substring(9)
        if ($rutaWt -eq $raiz) { continue }          # la raiz ya se capturo arriba
        if (-not (Test-Path $rutaWt)) { continue }   # worktree registrado pero borrado
        $nombreWt = Split-Path -Leaf $rutaWt
        $areaWt = Join-Path $raizWorktrees $nombreWt
        # Un worktree danado no puede dejar sin copia a todo lo demas.
        try { $n = Capturar-Local -RaizRepo $rutaWt -AreaDestino $areaWt -Patrones @() }
        catch { Anotar-Incidencia "Worktree sin respaldar o incompleto: $rutaWt ($($_.Exception.Message))"; continue }
        if ($n -gt 0) { $conPendiente++; $copiados += $n }
        else { Remove-Item $areaWt -Recurse -Force -ErrorAction SilentlyContinue }
    }
    if ($conPendiente -gt 0) {
        Escribir "Worktrees con trabajo sin commitear respaldados: $conPendiente"
    }

    $zip = Join-Path $temporal "locales-$marca.zip"
    Compress-Archive -Path (Join-Path $areaLocal "*") -DestinationPath $zip -Force
    Escribir "Ficheros locales del repo publico empaquetados: $copiados elementos"

    # Mismo tratamiento para el repositorio de negocio. Sin patrones de ficheros
    # ignorados: ahi no hay appsettings ni configuracion local que rescatar, solo
    # documentacion — lo que importa es el trabajo sin commitear y lo no rastreado.
    $zipNegocio = $null
    if (Test-Path (Join-Path $RaizNegocio ".git")) {
        $areaNegocio = Join-Path $temporal "locales-negocio"
        $copiadosNegocio = Capturar-Local -RaizRepo $RaizNegocio -AreaDestino $areaNegocio -Patrones @()
        if ((Get-ChildItem -Path $areaNegocio -Force -ErrorAction SilentlyContinue | Measure-Object).Count -gt 0) {
            $zipNegocio = Join-Path $temporal "negocio-locales-$marca.zip"
            Compress-Archive -Path (Join-Path $areaNegocio "*") -DestinationPath $zipNegocio -Force
            Escribir "Ficheros locales del repo de negocio empaquetados: $copiadosNegocio elementos"
        }
        else {
            Escribir "Repo de negocio sin trabajo pendiente ni ficheros sin rastrear - no se genera su zip."
        }
    }

    # --- 3. Publicar en Drive ------------------------------------------------------
    # .part primero y rename despues: Drive sincroniza lo que ve, y lo que ve tiene que
    # estar completo o no estar.
    $artefactos = @($bundle, $zip)
    if ($bundleNegocio) { $artefactos += $bundleNegocio }
    if ($zipNegocio) { $artefactos += $zipNegocio }
    foreach ($artefacto in $artefactos) {
        $nombre = Split-Path -Leaf $artefacto
        $parcial = Join-Path $Destino "$nombre.part"
        Copy-Item $artefacto $parcial -Force
        Move-Item $parcial (Join-Path $Destino $nombre) -Force
        Escribir "Publicado: $nombre"
    }

    # --- 4. Rotacion ---------------------------------------------------------------
    # hydra-negocio-*.bundle no colisiona con hydra-*.bundle: el patron exige que
    # justo despues de "hydra-" venga la marca de fecha (digitos), no "negocio".
    foreach ($tipo in @("hydra-????-??-??_*.bundle", "hydra-negocio-*.bundle", "locales-*.zip", "negocio-locales-*.zip")) {
        $viejos = Get-ChildItem -Path (Join-Path $Destino $tipo) -ErrorAction SilentlyContinue |
                  Sort-Object LastWriteTime -Descending |
                  Select-Object -Skip $Conservar
        foreach ($v in $viejos) {
            Remove-Item $v.FullName -Force
            Escribir "Rotado (borrado): $($v.Name)"
        }
    }

    # --- 5. Instrucciones junto a la copia ------------------------------------------
    # El dia que hagan falta, la maquina donde vivia este script puede no existir. Las
    # instrucciones tienen que estar dentro de Drive, no en el repositorio que se
    # intenta restaurar.
    $comoRestaurar = @"
COMO RESTAURAR ESTA COPIA
=========================
Generado por scripts/respaldo-local.ps1. Ultima actualizacion: $(Get-Date -Format 'yyyy-MM-dd HH:mm')

1. EL REPOSITORIO PUBLICO (hydra-<fecha>.bundle)

   git -c core.longpaths=true clone hydra-<fecha>.bundle C:\Project-Hydra

   El -c core.longpaths=true NO es opcional en Windows: este repositorio tiene rutas
   que pasan de 260 caracteres (los directorios por Command/Query del patron CQRS) y
   sin esa opcion el clon deja el arbol de trabajo a medias con "Filename too long".
   Comprobado: con la opcion, 1.667 archivos y arbol limpio; sin ella, falla.

   Restaura en una ruta CORTA (C:\Project-Hydra, no dentro de Documentos\...\algo).

   El bundle contiene todas las ramas y etiquetas. Para verlo antes de clonar:
     git bundle verify hydra-<fecha>.bundle
     git bundle list-heads hydra-<fecha>.bundle

1b. EL REPOSITORIO DE NEGOCIO (hydra-negocio-<fecha>.bundle, si existe)

   git clone hydra-negocio-<fecha>.bundle C:\Users\chris\Project-Hydra-Negocio

   Este repositorio nunca tuvo remoto (ver CLAUDE.md del repositorio publico, seccion
   "Documentos que hay que leer segun la tarea"): antes de este cambio del 2026-08-13
   vivia como docs/business/ dentro del repositorio publico; ahora es privado y esta
   copia en Drive es su UNICA redundancia. Si este bundle falta o esta corrupto y la
   maquina original ya no existe, ese contenido se ha perdido.

2. LOS FICHEROS LOCALES DEL REPOSITORIO PUBLICO (locales-<fecha>.zip)

   Descomprimir SOBRE la carpeta ya restaurada, respetando la estructura:
     - RUNBOOK-GRAPH-M365.local.md ......... identificadores reales del tenant M365
     - src/CaeManager.Web/appsettings.Development.json
     - .claude/ ............................ configuracion de las sesiones de agente
     - cambios-sin-commitear.patch ......... trabajo en curso al hacer la copia:
                                             git apply cambios-sin-commitear.patch
     - sin-seguimiento/ .................... ficheros que aun no estaban en git;
                                             copiar a mano a su ruta equivalente

2b. LOS FICHEROS LOCALES DEL REPOSITORIO DE NEGOCIO (negocio-locales-<fecha>.zip)

   Solo existe si al hacer la copia habia trabajo pendiente. Mismo procedimiento,
   descomprimiendo sobre C:\Users\chris\Project-Hydra-Negocio:
     - cambios-sin-commitear.patch ......... git apply cambios-sin-commitear.patch
     - sin-seguimiento/ .................... documentos que aun no estaban en git

   Este es el artefacto mas critico de los cuatro, y el ultimo en existir. El repo de
   negocio no tiene remoto: si se pierde el disco, lo unico que queda de el es su
   bundle mas este zip. Un documento sin commitear ahi no existe en ningun otro sitio.

3. QUE NO ESTA AQUI

   - Los documentos subidos (App_Data): excluidos a proposito, son datos personales
     de trabajadores y esta cuenta de Drive no figura como subencargado en
     Project-Hydra-Negocio/tecnico/RGPD-TRATAMIENTO-DATOS.md. Se respaldan por la via que decida ese documento.
   - Los secretos de produccion (fichero .env del servidor, secreto de cliente
     de Graph): nunca han estado en este equipo. Ver Project-Hydra-Negocio/tecnico/DEPLOY.md y Project-Hydra-Negocio/tecnico/RUNBOOK-CLAVES.md.
   - node_modules, bin, obj, .claude/worktrees: se regeneran solos.
"@
    Set-Content -Path (Join-Path $Destino "COMO-RESTAURAR.txt") -Value $comoRestaurar -Encoding utf8

    $negocioLog = if ($bundleNegocio) { "SI ($($infoNegocio.MB)MB, $($infoNegocio.Commits) commits)" } else { "no" }
    $linea = "{0}  bundle={1}MB  ramas={2}  commits={3}  locales={4}  negocio={5}  incidencias={6}" -f `
        (Get-Date -Format "yyyy-MM-dd HH:mm"),
        [math]::Round((Get-Item $bundle).Length / 1MB, 1), $ramas, $commits, $copiados, $negocioLog, $incidencias.Count
    Add-Content -Path (Join-Path $Destino "historial.log") -Value $linea -Encoding utf8

    $rutaIncidencias = Join-Path $Destino "ULTIMAS-INCIDENCIAS.txt"
    if ($incidencias.Count -gt 0) { Set-Content -Path $rutaIncidencias -Value $incidencias -Encoding utf8 }
    else { Remove-Item -LiteralPath $rutaIncidencias -Force -ErrorAction SilentlyContinue }

    Escribir "Respaldo completado en: $Destino (incidencias: $($incidencias.Count))"
}
finally {
    Remove-Item $temporal -Recurse -Force -ErrorAction SilentlyContinue
}
