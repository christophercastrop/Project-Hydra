#!/bin/bash
# Relevo sin corte de la aplicación (P1-F2): arranca la versión nueva junto a
# la vieja, conmuta Caddy cuando la nueva está sana y deja drenar la vieja.
#
# Por qué: recrear el contenedor de la app en cada despliegue mataba el proceso
# que guarda en memoria los circuitos Blazor Server de todos los usuarios; su
# reconexión llegaba a un proceso que no los conocía y la interfaz mostraba
# «sesión perdida» (ReconnectModal), con los cambios sin guardar perdidos, y
# durante el arranque de la nueva Caddy respondía 502.
#
# Modelo:
#   - Dos ranuras por entorno en el compose, app-azul y app-verde (perfil
#     "ranura"), con container_name <prefijo>-azul / <prefijo>-verde.
#   - Un fichero por entorno en $DIR_RANURAS, importado por el Caddyfile dentro
#     de su reverse_proxy, con UNA línea: `to <activa>:8080 [<saliente>:8080]`.
#     Es el único estado del relevo: la primera dirección es la ranura activa.
#   - El Caddyfile fija afinidad por cookie (quien tenía la página abierta sigue
#     en la saliente) y stream_close_delay (una recarga no corta los WebSocket
#     abiertos). Ver su cabecera, con lo medido.
#
# Órdenes:
#   relevo-app.sh desplegar <staging|produccion> <sha>
#       Con la imagen caemanager:<sha> ya cargada y el cerrojo de despliegue
#       YA TOMADO por quien llama (ci-deploy.sh, volver-atras.sh):
#         0. Cada comprobación previa retira sus permisos antes de dar paso a la copia.
#            Exige una historia compatible y, al avanzar, el SQL del SHA verificado y
#            las condiciones de la versión. Después exige EnvioCorreo__Modo en la
#            ranura nueva, y en staging que ese valor sea Cerrado o SoloPermitidos
#            (este, con al menos una dirección exacta en
#            EnvioCorreo__DestinatariosPermitidos__N y ninguna entrada que no lo
#            sea) y que la imagen declare la guarda; en producción, una imagen que no la declara solo
#            arranca con Abierto (exigir_guarda_de_correo). Si no, sale con 1
#            antes de tocar Caddy, el fichero de ranuras, el migrador o los
#            contenedores.
#            Antes del migrador se comprueba también la compatibilidad Inbound de
#            todas las ranuras vivas. Si no consta, se aborta sin detenerlas.
#            Excepciones de salto_con_parada (02A a 04, 6 a 7, 7 a 8B y 9B a 9D). Se comprueba
#            que cabe una copia de la base y, justo antes del `up`, se paran esas
#            ranuras, se hace la copia y se lee entera (parar_y_copiar). Si algo
#            falla, solo se recupera la misma ranura con su historial exacto y sin
#            sesiones ni transacciones preparadas. Si hay duda, queda parada y sale con 1:
#            repetir el despliegue sigue desde ahí, y conserva la copia. Entre
#            la 09 y la 10 de 9D se comprueba y relee la misma copia de 9B.
#         1. Saca de Caddy y para las salientes de un relevo anterior que sigan
#            en el fichero (la libre si aún drenaba, o una cuyo drenaje murió).
#         2. `docker compose up -d --wait --no-build` de los servicios sin
#            perfil (db, migrador, seq y, en producción, caddy) y de la ranura
#            libre, con IMAGEN_TAG=<sha>. El migrador corre aquí, con la
#            ranura activa sirviendo: expand/contract (runbook de despliegue).
#         3. Sana la nueva, la posterior exige que la base, la imagen y la
#            ranura tengan el mismo inventario de migraciones. Solo entonces
#            reescribe el fichero de ranuras con la nueva
#            primero y la activa detrás, y recarga Caddy. Si la recarga falla,
#            restaura el fichero, para la nueva y sale con 1: sigue sirviendo
#            la de antes.
#         4. Lanza el drenaje de la anterior (systemd-run si existe), salvo que
#            la anterior no declare la guarda y el modo no sea Abierto: esa nunca
#            drena. Se saca de Caddy y se para con reintentos acotados, stop y
#            kill, solo si la nueva está sana. Lo mismo vale para las salientes
#            del paso 1 y para cualquier contenedor del entorno que ignore la
#            guarda aunque el fichero ya no lo anote (sin_guarda_sin_anotar).
#       Sale con 0 solo si la nueva ranura quedó sirviendo y no queda en marcha
#       ninguna imagen que ignore la guarda con modo distinto de Abierto.
#   relevo-app.sh comprobar-guarda <staging|produccion> <sha>
#       Solo la guarda de correo, sobre la misma ranura, sin tocar nada más.
#       volver-atras.sh la llama antes de restaurar el historial de migraciones.
#   relevo-app.sh retirar-sin-guarda <staging|produccion> <sha>
#       Con el cerrojo de despliegue tomado por quien llama, retira las imágenes
#       que ignoran la guarda y que un relevo fallido dejó vivas, junto a la ranura
#       que sirve. Sale con 1 si alguna sigue viva o si la que sirve la ignora, y
#       sin parar nada si no puede leer el modo o confirmar que Caddy sirve la
#       sana. volver-atras.sh la llama cuando el destino ya sirve y no pasa por
#       `desplegar`.
#   relevo-app.sh activa <staging|produccion>
#       Imprime el container_name de la ranura activa (o del contenedor
#       anterior a P1-F2, si aún no ha habido relevo). Sale con 1 si no hay.
#   relevo-app.sh recargar <staging|produccion>
#       Recarga Caddy con los ficheros de ranuras tal como están y el
#       Caddyfile aprobado (volver-atras.sh, antes de dar por buena una ranura
#       que ya figura como activa).
#   relevo-app.sh drenar <staging|produccion> <contenedor> <id> <max_s>
#       Lo lanza `desplegar`; no se llama a mano. Cada $DRENAJE_INTERVALO s
#       cuenta las conexiones TCP establecidas al 8080 del contenedor (las de
#       Caddy: circuitos abiertos y keep-alive), y cuando lleva dos lecturas
#       seguidas en 0 —o vence <max_s>— toma el cerrojo de despliegue, lo quita
#       del fichero de ranuras, recarga Caddy y lo para. Nunca toca un
#       contenedor que ya no sea el mismo (<id>) ni la ranura activa.
#
# Transición desde el despliegue de un solo contenedor (anterior a P1-F2): el
# contenedor <prefijo> (caemanager-app, caemanager-staging-app) se trata como
# activa mientras no haya fichero de ranuras, drena como cualquier saliente y
# al final se borra (ya no pertenece a ningún servicio del compose). Si el
# contenedor de Caddy no tiene aún el montaje de $DIR_RANURAS, se recrea desde
# docker-compose.produccion.yml. Ese primer relevo aún corta a quien tuviera un
# circuito abierto: sus navegadores no llevan la cookie de afinidad.
#
# Variables (con sus valores reales por defecto; los tests las sustituyen):
# RAIZ_DESPLIEGUE, DIR_RANURAS, CONTENEDOR_CADDY, DRENAJE_MAX_PRODUCCION,
# DRENAJE_MAX_STAGING, DRENAJE_INTERVALO, RELEVO_ESPERA_SALUD,
# RELEVO_INTENTOS_PARADA, RELEVO_ESPERA_PARADA, RELEVO_TOPE_STOP, RELEVO_TOPE_KILL,
# VOLCADO_LOGS_GUION, DIR_COPIAS_RELEVO, RELEVO_TOPE_COPIA.

set -euo pipefail

RAIZ_DESPLIEGUE="${RAIZ_DESPLIEGUE:-/opt/talveg}"
DIR_RANURAS="${DIR_RANURAS:-/var/lib/talveg/caddy-ranuras}"
CONTENEDOR_CADDY="${CONTENEDOR_CADDY:-caemanager-caddy}"
# Máximo de drenaje. Producción: lo bastante para terminar lo que se tenía
# entre manos; staging: poco, comparte la máquina (4 GB) con producción y
# durante el drenaje hay dos contenedores de la app. El Caddyfile fija
# stream_close_delay por encima del máximo de producción: si se sube este, hay
# que subir aquel.
DRENAJE_MAX_PRODUCCION="${DRENAJE_MAX_PRODUCCION:-1800}"
DRENAJE_MAX_STAGING="${DRENAJE_MAX_STAGING:-300}"
DRENAJE_INTERVALO="${DRENAJE_INTERVALO:-30}"
RELEVO_ESPERA_SALUD="${RELEVO_ESPERA_SALUD:-180}"
# Parada de una saliente que ignora la guarda de correo. El tope de stop supera
# los 30 s de gracia de `docker stop -t 30`.
RELEVO_INTENTOS_PARADA="${RELEVO_INTENTOS_PARADA:-3}"
RELEVO_ESPERA_PARADA="${RELEVO_ESPERA_PARADA:-5}"
RELEVO_TOPE_STOP="${RELEVO_TOPE_STOP:-45}"
RELEVO_TOPE_KILL="${RELEVO_TOPE_KILL:-15}"
# Copia de la base previa a un salto con parada. Contiene datos personales: solo root,
# y ni su ruta ni su tamaño salen por la salida, que llega al registro público del run.
DIR_COPIAS_RELEVO="${DIR_COPIAS_RELEVO:-/var/lib/talveg/copias-relevo}"
RELEVO_TOPE_COPIA="${RELEVO_TOPE_COPIA:-600}"
CLAVE_GUARDA_CORREO="EnvioCorreo__Modo"
ETIQUETA_GUARDA_CORREO="es.talveg.guarda-correo"
# Modos que staging admite, separados por «|», y el que solo vale con lista.
MODOS_CORREO_STAGING="Cerrado|SoloPermitidos"
MODO_CORREO_CON_LISTA="SoloPermitidos"
CLAVE_LISTA_CORREO="EnvioCorreo__DestinatariosPermitidos"
MODO_CORREO_SIN_GUARDA="Abierto"
GUION_RELEVO="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")"
# Guarda los logs de una ranura fallida en un fichero del VPS (ver
# volcar_ranura_fallida). Por defecto, el de al lado de este guion.
VOLCADO_LOGS_GUION="${VOLCADO_LOGS_GUION:-$(dirname "$GUION_RELEVO")/volcado-logs.sh}"

es_entorno() { [ "${1:-}" = staging ] || [ "${1:-}" = produccion ]; }
prefijo() { [ "$1" = staging ] && echo caemanager-staging-app || echo caemanager-app; }
fichero_ranuras() { echo "$DIR_RANURAS/$1.caddy"; }
max_drenaje() { [ "$1" = staging ] && echo "$DRENAJE_MAX_STAGING" || echo "$DRENAJE_MAX_PRODUCCION"; }
unidad_drenaje() { echo "talveg-drenaje-$1"; }

en_marcha() { [ "$(docker inspect -f '{{.State.Running}}' "$1" 2>/dev/null || true)" = "true" ]; }
# Falso solo si consta que no corre: parado o inexistente. A diferencia de en_marcha,
# un estado ilegible o un fallo de Docker no cuentan como parado. Lo inexistente solo
# se distingue por el mensaje de Docker: si cambiara, el error iría del lado de cerrar.
puede_estar_en_marcha() {
    local salida
    if salida="$(docker inspect -f '{{.State.Running}}' "$1" 2>/dev/null)"; then
        [ "$salida" != false ]
        return
    fi
    case "$(docker inspect -f '{{.State.Running}}' "$1" 2>&1 > /dev/null || true)" in
        *[Nn]"o such object"*|*[Nn]"o such container"*) return 1 ;;
    esac
}
# En marcha y, si tiene healthcheck, healthy. Es lo que se exige a la ranura
# que se queda sirviendo antes de retirar otra. Una salud vacía es que no tiene
# healthcheck; si la lectura falla, no está sana.
sana() {
    local salud
    en_marcha "$1" || return 1
    salud="$(docker inspect -f '{{if .State.Health}}{{.State.Health.Status}}{{end}}' "$1" 2>/dev/null)" || return 1
    [ -z "$salud" ] || [ "$salud" = healthy ]
}
id_de() { docker inspect -f '{{.Id}}' "$1" 2>/dev/null || true; }

# Direcciones del fichero de ranuras, sin el puerto, una por línea (la activa
# primero). Vacío si no hay fichero.
ranuras_en_fichero() {
    local f
    f="$(fichero_ranuras "$1")"
    [ -f "$f" ] || return 0
    awk '$1 == "to" { for (i = 2; i <= NF; i++) { sub(/:8080$/, "", $i); print $i }; exit }' "$f"
}

activa() {
    local primera
    primera="$(ranuras_en_fichero "$1" | awk 'NR == 1')"
    if [ -n "$primera" ]; then
        echo "$primera"
        return 0
    fi
    # Sin fichero: despliegue anterior a P1-F2, un solo contenedor.
    if en_marcha "$(prefijo "$1")"; then
        prefijo "$1"
        return 0
    fi
    return 1
}

# escribir_ranuras ENTORNO ACTIVA [SALIENTE] — escritura atómica (mismo
# directorio + mv), porque Caddy puede leerlo en cualquier momento.
escribir_ranuras() {
    local entorno="$1" activa_="$2" saliente="${3:-}" f tmp linea
    f="$(fichero_ranuras "$entorno")"
    mkdir -p "$DIR_RANURAS" || return 1
    linea="to ${activa_}:8080"
    [ -n "$saliente" ] && linea="$linea ${saliente}:8080"
    tmp="$(mktemp "$DIR_RANURAS/.$entorno.XXXXXX")" || return 1
    if ! printf '# Generado por deploy/relevo-app.sh (P1-F2): la primera dirección es la ranura activa.\n%s\n' "$linea" > "$tmp" ||
       ! chmod 644 "$tmp" || ! mv -fT "$tmp" "$f"; then
        rm -f "$tmp"
        return 1
    fi
}

# El Caddyfile importa los ficheros de los DOS entornos: si falta uno, Caddy no
# carga la configuración. Se crea el que falte con lo que sirva ese entorno
# ahora (o el nombre anterior a P1-F2, que da 502 como hoy si no corre).
asegurar_ficheros_ranuras() {
    local e a
    for e in produccion staging; do
        [ -f "$(fichero_ranuras "$e")" ] && continue
        a="$(activa "$e" || prefijo "$e")"
        escribir_ranuras "$e" "$a"
        echo "Fichero de ranuras de $e creado: $a"
    done
}

# Sin `| grep -q`: con pipefail, grep -q sale en la primera coincidencia y el
# SIGPIPE del productor puede convertir un «sí» en fallo (141).
caddy_tiene_montaje() {
    local destinos
    destinos=" $(docker inspect -f '{{range .Mounts}}{{.Destination}} {{end}}' "$CONTENEDOR_CADDY" 2>/dev/null || true) "
    [[ "$destinos" == *" /etc/caddy/ranuras "* ]]
}

# Transición: el Caddy anterior a P1-F2 no monta $DIR_RANURAS. Recrearlo corta
# un instante los WebSocket (1001); los circuitos siguen vivos en su contenedor
# y la reconexión de Blazor los recupera.
#
# Antes de recrearlo se valida el Caddyfile del checkout con un Caddy
# desechable (misma imagen, mismos ficheros de ranuras, mismo DOMINIO): si no
# valida, no se recrea, porque un Caddy que no arranca deja sin proxy a los dos
# entornos. El Caddy nuevo arranca con el Caddyfile aprobado si existe, y si
# no, con el del checkout (compose). Es el que se acaba de validar.
validar_caddyfile() {
    local imagen dominio acme
    imagen="$(docker inspect -f '{{.Config.Image}}' "$CONTENEDOR_CADDY" 2>/dev/null)" || return 1
    dominio="$(docker exec "$CONTENEDOR_CADDY" printenv DOMINIO 2>/dev/null || true)"
    acme="$(docker exec "$CONTENEDOR_CADDY" printenv ACME_EMAIL 2>/dev/null || true)"
    docker run --rm -i --network none -e DOMINIO="$dominio" -e ACME_EMAIL="$acme" \
        -v "$DIR_RANURAS:/etc/caddy/ranuras:ro" --entrypoint caddy "$imagen" \
        validate --config /dev/stdin --adapter caddyfile < "$1"
}

asegurar_montaje_caddy() {
    docker inspect "$CONTENEDOR_CADDY" > /dev/null 2>&1 || return 0
    caddy_tiene_montaje && return 0
    echo "Caddy sin el montaje de ranuras (anterior a P1-F2): se valida el Caddyfile y se recrea desde docker-compose.produccion.yml."
    local fuente="$RAIZ_DESPLIEGUE/deploy/local/Caddyfile"
    [ -f "$(caddyfile_aprobado)" ] && fuente="$(caddyfile_aprobado)"
    if ! validar_caddyfile "$fuente"; then
        echo "El Caddyfile con el que arrancaría Caddy ($fuente) no valida: no se recrea Caddy (sigue el anterior)." >&2
        return 1
    fi
    # El `up` lee el .env de producción, que la guarda de correo de un relevo
    # de staging no ha validado. Se valida antes en silencio: si Compose no lo
    # puede interpretar, su error cita el valor y llegaría al log público.
    if ! ( cd "$RAIZ_DESPLIEGUE/deploy/local" && docker compose -f docker-compose.produccion.yml config -q > /dev/null 2>&1 ); then
        echo "No se pudo leer la configuración de producción (docker compose config; su error no se imprime porque puede citar el .env): no se recrea Caddy (sigue el anterior)." >&2
        return 1
    fi
    ( cd "$RAIZ_DESPLIEGUE/deploy/local" && docker compose -f docker-compose.produccion.yml up -d --no-deps --no-build caddy )
}

# Recarga por stdin: el Caddyfile montado es un bind de fichero suelto, y tras
# un `git checkout` el contenedor sigue viendo el inodo viejo. `docker exec`
# hereda el entorno del contenedor (DOMINIO, ACME_EMAIL).
#
# QUÉ Caddyfile: Caddy es uno solo para los dos entornos, y cualquier recarga
# aplica el fichero entero, bloque de producción incluido. Solo `desplegar
# produccion` —el único paso que ha pasado la aprobación de producción— usa el
# del checkout, y si Caddy lo acepta lo guarda como aprobado. Todo lo demás
# (desplegar staging, cualquier drenaje) recarga con el aprobado: si no, un
# despliegue de staging, o el checkout que dejó staging, metería en
# producción un Caddyfile que producción no ha aprobado.
#
# ARRANQUE: la primera vez no hay aprobado. Se usa el del checkout y se guarda
# como aprobado, con aviso. Eso pasa una sola vez, en el primer relevo tras
# P1-F2 —el de staging, que el procedimiento de transición hace ir primero y
# que la coordinación revisa antes de aprobar producción— y su checkout es el
# Caddyfile de P1-F2. Si alguien borra el aprobado, vuelve a pasar: por eso el
# aviso.
#
# La copia que se va a guardar se prepara ANTES de recargar: si no se puede
# preparar, no se recarga; y si se recarga, guardarla es un `mv` en el mismo
# directorio. Así nunca queda aplicada una configuración que el aprobado no
# refleje y que una recarga posterior de staging desharía.
caddyfile_aprobado() { echo "$DIR_RANURAS/Caddyfile.aprobado"; }
recargar_caddy() {
    local entorno_checkout="${1:-}" fuente aprobado tmp=""
    aprobado="$(caddyfile_aprobado)"
    # Sin aprobado y sin entorno (recarga que solo cambia ranuras: la previa
    # al up, el fin de un drenaje, `recargar`): se recarga con el Caddyfile
    # con el que corre Caddy, su /etc/caddy/Caddyfile montado (un bind de
    # fichero suelto conserva el inodo con el que arrancó). Así no entra el
    # checkout ni se crea el aprobado antes de un up que puede fallar
    # (revisión de Codex, pasada 4). El arranque del aprobado queda para la
    # conmutación.
    if [ -z "$entorno_checkout" ] && [ ! -f "$aprobado" ]; then
        docker exec "$CONTENEDOR_CADDY" caddy reload --config /etc/caddy/Caddyfile --adapter caddyfile
        return
    fi
    if [ "$entorno_checkout" = produccion ] || [ ! -f "$aprobado" ]; then
        fuente="$RAIZ_DESPLIEGUE/deploy/local/Caddyfile"
        [ -f "$aprobado" ] || echo "::warning::no hay Caddyfile aprobado: se usa el del checkout y queda como aprobado (arranque de P1-F2)." >&2
        tmp="$(mktemp "$DIR_RANURAS/.Caddyfile.XXXXXX")" && cp "$fuente" "$tmp" && chmod 644 "$tmp" \
            || { rm -f "$tmp"; echo "No se pudo preparar la copia del Caddyfile aprobado: no se recarga." >&2; return 1; }
    else
        fuente="$aprobado"
    fi
    if ! docker exec -i "$CONTENEDOR_CADDY" caddy reload --config /dev/stdin --adapter caddyfile < "$fuente"; then
        [ -n "$tmp" ] && rm -f "$tmp"
        return 1
    fi
    # Un `mv` fallido tiene que ser un fallo: si no, el aprobado se queda en
    # la versión anterior y la siguiente recarga, o el siguiente arranque de
    # Caddy, desharía esta (revisión de Codex). Quien llama restaura.
    if [ -n "$tmp" ] && ! mv -f "$tmp" "$aprobado"; then
        rm -f "$tmp"
        echo "Caddy aceptó la recarga, pero no se pudo guardar el Caddyfile aprobado." >&2
        return 1
    fi
    return 0
}

detener_drenaje_previo() {
    command -v systemctl > /dev/null 2>&1 || return 0
    systemctl stop "$(unidad_drenaje "$1")" > /dev/null 2>&1 || true
}

lanzar_drenaje() {
    local entorno="$1" contenedor="$2" id="$3" max
    max="$(max_drenaje "$entorno")"
    if command -v systemd-run > /dev/null 2>&1; then
        # Unidad transitoria: sobrevive al fin de la sesión SSH del despliegue,
        # deja su salida en journald y su nombre fijo impide dos drenajes del
        # mismo entorno a la vez.
        # `|| return 1` explícito: se llama a la izquierda de `||`, donde
        # errexit no actúa, y sin él un fallo acababa en «lanzado».
        systemd-run --unit "$(unidad_drenaje "$entorno")" --collect --quiet \
            --setenv=RAIZ_DESPLIEGUE="$RAIZ_DESPLIEGUE" --setenv=DIR_RANURAS="$DIR_RANURAS" \
            --setenv=CONTENEDOR_CADDY="$CONTENEDOR_CADDY" --setenv=DRENAJE_INTERVALO="$DRENAJE_INTERVALO" \
            bash "$GUION_RELEVO" drenar "$entorno" "$contenedor" "$id" "$max" || return 1
        echo "Drenaje de $contenedor lanzado (máx. ${max} s): journalctl -u $(unidad_drenaje "$entorno")"
    else
        # 9>&-: el hijo no debe heredar el cerrojo de despliegue que tiene quien
        # llama, o lo retendría durante todo el drenaje.
        setsid nohup bash "$GUION_RELEVO" drenar "$entorno" "$contenedor" "$id" "$max" \
            >> "/var/log/$(unidad_drenaje "$entorno").log" 2>&1 < /dev/null 9>&- &
        echo "Drenaje de $contenedor lanzado (máx. ${max} s): /var/log/$(unidad_drenaje "$entorno").log"
    fi
}

# La salida de este guion llega al log del run de deploy.yml (público) cuando
# lo llama ci-deploy.sh: los logs de la ranura fallida van a un fichero 0600
# del VPS (deploy/volcado-logs.sh) y aquí solo sale su ruta. Nunca
# `docker logs` directo (decisión del 2026-12-06, condición c de la cabecera
# de deploy.yml).
volcar_ranura_fallida() {
    local contenedor="$1" etiqueta="$2"
    bash "$VOLCADO_LOGS_GUION" "$etiqueta" "$contenedor" < /dev/null >&2 \
        || echo "No se pudo ejecutar $VOLCADO_LOGS_GUION: los logs de $contenedor no se han guardado, y tampoco se imprimen aquí." >&2
    # Con techo: quien llama tiene el cerrojo de despliegue.
    timeout -k 10 60 docker stop "$contenedor" > /dev/null 2>&1 || true
}

# Lee `docker compose config` por stdin y mira si <servicio> lleva <clave> con
# valor en su `environment:`. Sale con 0 si lo lleva, 1 si no y 2 si el servicio
# no aparece (config falló, o el instrumento no observa lo que debe). Lee la
# salida entera y no imprime nada: esa salida lleva todas las credenciales del
# entorno, y el valor no sale de awk. Vacío, solo espacios y null cuentan como
# ausente, igual que los trata la aplicación.
#
# Con un tercer argumento, además sale con 3 si la clave no vale exactamente uno
# de esos valores (separados por «|») o si dos grafías de la clave no valen lo
# mismo, y con 5 si una línea del entorno no se puede leer: no es un modo leído,
# y retirar_sin_guarda_pendientes solo para algo con un 3. El nombre se compara como lo
# ve la aplicación: sin distinguir mayúsculas y con «:» igual a «__», así que
# cualquier otra grafía cuenta (podría decidir el modo efectivo). El valor se
# compara entero, solo sin los espacios de alrededor ni un par de comillas YAML
# que lo envuelva: «Solo Permitidos» no es SoloPermitidos.
#
# Con cuarto y quinto argumento (<modo> <clave de lista>) mira además la lista,
# como EnvioCorreoOptions.EsValida(), y sale con 4 si alguna entrada no es una
# dirección exacta (con cualquier modo) o si el modo es <modo> y la lista no lleva
# ninguna. Cuenta como entrada todo nombre que sea <clave de lista> o empiece por
# <clave de lista>__, en cualquier grafía, y solo vale <clave de lista>__<número>
# con una dirección exacta (sin nombre visible, sin espacios, sin un dominio
# suelto). El patrón es más estricto que MailAddress: lo que rechace de más deja
# staging sin relevar, no con correo abierto. Las direcciones tampoco salen de awk.
clave_con_valor_en_servicio() {
    awk -v servicio="$1" -v clave="$2" -v exigido="${3:-}" -v modo_con_lista="${4:-}" -v lista="${5:-}" '
        function valor_de(linea) {
            linea = substr(linea, length("      " clave ":") + 1)
            gsub(/[ \t\r"]/, "", linea)
            gsub("\047", "", linea)
            return linea
        }
        # Lo que recibiría la aplicación: sin los espacios de alrededor ni un
        # par de comillas de YAML que lo envuelva, pero con todo lo de dentro.
        function crudo_de(resto) {
            gsub(/^[ \t]+|[ \t\r]+$/, "", resto)
            if (resto ~ /^".*"$/ || resto ~ /^\047.*\047$/) resto = substr(resto, 2, length(resto) - 2)
            return resto
        }
        function admitido(v,   partes, n, i) {
            n = split(exigido, partes, "|")
            for (i = 1; i <= n; i++) if (v == partes[i]) return 1
            return 0
        }
        BEGIN {
            atomo = "[A-Za-z0-9_%+\047-]+"
            etiqueta = "[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?"
            exacta = "^" atomo "(\\." atomo ")*@" etiqueta "(\\." etiqueta ")+$"
            clave_n = tolower(clave); lista_n = tolower(lista)
            hijo = "^" lista_n "__[0-9]+$"
        }
        /^[^ ]/ { en_servicios = ($0 == "services:"); actual = 0; en_entorno = 0; next }
        en_servicios && /^  [^ ]/ { actual = ($0 == "  " servicio ":"); if (actual) visto = 1; en_entorno = 0; next }
        actual && /^    [^ ]/ { en_entorno = ($0 == "    environment:"); next }
        # Cada variable, con el nombre como lo ve la aplicación. Las líneas más
        # sangradas son continuación de un valor, no variables.
        en_entorno && (exigido != "" || lista != "") && /^      [^ ]/ {
            linea = substr($0, 7); sub(/\r$/, "", linea)
            p = index(linea, ": ")
            if (p) { nombre = substr(linea, 1, p - 1); resto = substr(linea, p + 2) }
            else if (linea ~ /:$/) { nombre = substr(linea, 1, length(linea) - 1); resto = "" }
            else { ilegible = 1; linea = ""; next }
            linea = ""
            if (nombre ~ /^".*"$/ || nombre ~ /^\047.*\047$/) nombre = substr(nombre, 2, length(nombre) - 2)
            nombre = tolower(nombre); gsub(/:/, "__", nombre)
            if (exigido != "" && nombre == clave_n) {
                valor = crudo_de(resto)
                if (!admitido(valor) || (vistos++ && valor != modo)) discrepa = 1
                modo = valor
                valor = ""
            }
            if (lista != "" && (nombre == lista_n || index(nombre, lista_n "__") == 1)) {
                if (nombre ~ hijo && crudo_de(resto) ~ exacta) direcciones++
                else lista_mala = 1
            }
            resto = ""
        }
        en_entorno && index($0, "      " clave ":") == 1 {
            valor = valor_de($0)
            presente = (valor != "" && valor != "null" && valor != "~")
            valor = ""
        }
        END {
            if (!visto) exit 2
            if (!presente) exit 1
            if (ilegible) exit 5
            if (discrepa) exit 3
            if (lista_mala || (modo_con_lista != "" && modo == modo_con_lista && !direcciones)) exit 4
            exit 0
        }'
}

# Guarda de envío de correo (C-04). Sin EnvioCorreo__Modo la aplicación arranca
# cerrada, y un `.env` que no la lleve dejaría sin activación, recuperación de
# contraseña ni avisos de seguridad con solo un aviso en el log, después de
# conmutar. El cierre por defecto de la aplicación no cambia y aquí no se da
# valor a la clave: se exige que alguien la haya decidido en el `.env` del
# entorno.
#
# En staging se exige además que el valor sea Cerrado o SoloPermitidos, y este
# con al menos una dirección exacta en EnvioCorreo__DestinatariosPermitidos__N y
# ninguna entrada que no lo sea: staging arranca como Production, nada más lo
# distingue, y una copia del `.env` de producción (Abierto) dejaría salir correo
# real a destinatarios reales. Con SoloPermitidos solo sale correo a las
# direcciones de la lista. Ni el valor ni las direcciones se imprimen. En producción
# no se valida: uno ilegible impide arrancar (ValidateOnStart) y lo resuelve el
# `up`.
#
# Mide la configuración efectiva de la ranura que va a arrancar, la misma que
# usará el `up`: entra lo que aporten env_file y environment y queda fuera un
# comentario. Va antes de tocar nada, así que abortar deja sirviendo lo que ya
# servía y sin migrar. stderr se descarta porque un error de análisis del `.env`
# puede citar la línea.
#
# También cubre volver-atras.sh, que la pide con `comprobar-guarda` antes de
# restaurar nada y vuelve a pasar por ella al entrar en `desplegar`. Los mensajes
# hablan solo del relevo: quien llama responde de lo que haya hecho antes.
#
# El modo solo protege en una imagen que lo interprete. Una anterior a la guarda
# registra SMTP y Microsoft 365 sin envolver, así que se comporta como Abierto
# aunque el `.env` diga otra cosa. Por eso se mira la etiqueta del Dockerfile
# (ETIQUETA_GUARDA_CORREO), que lleva lo que declara esa imagen y no lo que el
# guion supone: sin ella, o si no se puede leer, staging no arranca y producción
# solo arranca si el modo efectivo es Abierto, que es lo que esa imagen haría.
#
# Lee imagen (caemanager:<sha>) o contenedor, que hereda las etiquetas de la suya.
# Se compara con 1: una etiqueta ausente imprime «<no value>» y un fallo de inspect
# no imprime nada, y ambos cuentan como «no declara».
declara_guarda_de_correo() {
    [ "$(docker inspect -f "{{index .Config.Labels \"$ETIQUETA_GUARDA_CORREO\"}}" "$1" 2>/dev/null || true)" = 1 ]
}

# Resuelve la configuración efectiva de <servicio> con la imagen <sha> y sale con
# el código de clave_con_valor_en_servicio.
medir_guarda_de_correo() {
    local entorno="$1" sha="$2" servicio="$3" modo_exigido="$4" modo_con_lista="${5:-}" lista="${6:-}"
    local -a args
    args=(-f "docker-compose.$entorno.yml")
    [ "$entorno" = staging ] && args+=(--env-file .env.staging)

    ( cd "$RAIZ_DESPLIEGUE/deploy/local" \
        && IMAGEN_TAG="$sha" docker compose "${args[@]}" --profile ranura config 2>/dev/null ) \
        | clave_con_valor_en_servicio "$servicio" "$CLAVE_GUARDA_CORREO" "$modo_exigido" "$modo_con_lista" "$lista"
}

exigir_guarda_de_correo() {
    local entorno="$1" sha="$2" servicio="$3" fichero=.env modo_exigido="" modo_con_lista="" lista="" resultado=0
    local intacto="El relevo no ha tocado Caddy, el fichero de ranuras, el migrador ni los contenedores: sigue sirviendo la ranura de antes."
    [ "$entorno" = staging ] && fichero=.env.staging
    [ "$entorno" = staging ] && modo_exigido="$MODOS_CORREO_STAGING" modo_con_lista="$MODO_CORREO_CON_LISTA" lista="$CLAVE_LISTA_CORREO"

    if ! declara_guarda_de_correo "caemanager:$sha"; then
        if [ "$entorno" = staging ]; then
            echo "::error::Relevo de staging abortado: caemanager:$sha no declara $ETIQUETA_GUARDA_CORREO (es anterior a la guarda o no se pudo leer). Ignoraría $CLAVE_GUARDA_CORREO y enviaría correo real con lo que tenga configurado, así que staging no la arranca: elige una imagen que la declare. $intacto" >&2
            return 1
        fi
        modo_exigido="$MODO_CORREO_SIN_GUARDA"
    fi

    medir_guarda_de_correo "$entorno" "$sha" "$servicio" "$modo_exigido" "$modo_con_lista" "$lista" || resultado=$?

    case "$resultado" in
        0) return 0 ;;
        2) echo "::error::Relevo de $entorno abortado: no se pudo resolver la configuración efectiva de $servicio para comprobar $CLAVE_GUARDA_CORREO (revisa $fichero y docker-compose.$entorno.yml; el error de Compose no se imprime porque puede citar valores). $intacto" >&2 ;;
        5) echo "::error::Relevo de $entorno abortado: una línea del entorno efectivo de $servicio no tiene la forma «nombre: valor», así que no se puede comprobar $CLAVE_GUARDA_CORREO (revisa $fichero y docker-compose.$entorno.yml; la línea no se imprime porque puede llevar valores). $intacto" >&2 ;;
        4) echo "::error::Relevo de $entorno abortado: la lista ${CLAVE_LISTA_CORREO}__<n> del entorno efectivo de $servicio no vale: con $MODO_CORREO_CON_LISTA tiene que llevar al menos una dirección, y con cualquier modo cada entrada tiene que ser ${CLAVE_LISTA_CORREO}__<número> con una dirección exacta (sin nombre visible, sin espacios, una por entrada). Corrígelo en $fichero en el servidor y repite la operación. $intacto" >&2 ;;
        3)
            if [ "$entorno" = staging ]; then
                echo "::error::Relevo de $entorno abortado: $CLAVE_GUARDA_CORREO no es ${MODOS_CORREO_STAGING//|/ ni } en el entorno efectivo de $servicio (o dos grafías de la clave no coinciden), y en staging no se admite otro modo, para que no salga correo real a quien no esté en la lista. Corrígelo en $fichero en el servidor y repite la operación. $intacto" >&2
            else
                echo "::error::Relevo de $entorno abortado: caemanager:$sha no declara $ETIQUETA_GUARDA_CORREO y $CLAVE_GUARDA_CORREO no es $MODO_CORREO_SIN_GUARDA en el entorno efectivo de $servicio: esa imagen ignoraría el modo y enviaría correo igualmente. Elige una imagen que declare la guarda. $intacto" >&2
            fi ;;
        *) echo "::error::Relevo de $entorno abortado: falta $CLAVE_GUARDA_CORREO, o no tiene valor, en el entorno efectivo de $servicio. Añádela a $fichero en el servidor y repite la operación. Sin ella no sale ningún correo: ni activación, ni recuperación de contraseña, ni avisos de seguridad. $intacto" >&2 ;;
    esac
    return 1
}

# La saliente no interpreta el modo y el modo no es Abierto: mientras drena
# seguiría enviando con el `.env` con el que arrancó. La primera vez que un entorno
# releva a una imagen con la guarda, la saliente siempre es de estas en staging. Si
# el modo no se puede medir, cuenta como que no es Abierto.
saliente_ignora_la_guarda() {
    local entorno="$1" sha="$2" servicio="$3" saliente="$4"
    declara_guarda_de_correo "$saliente" && return 1
    ! medir_guarda_de_correo "$entorno" "$sha" "$servicio" "$MODO_CORREO_SIN_GUARDA"
}

parada_confirmada() { ! puede_estar_en_marcha "$1"; }

# Sigue parada tras una pausa: una política de reinicio la devolvería a la vida.
parada_estable() {
    parada_confirmada "$1" || return 1
    sleep "$RELEVO_ESPERA_PARADA"
    parada_confirmada "$1"
}

# Para el contenedor o devuelve 1: hasta RELEVO_INTENTOS_PARADA vueltas de stop y
# kill, cada orden con su tope (unos 4 min en el peor caso). Primero le quita la
# política de reinicio, porque `restart: unless-stopped` podría arrancarlo tras el
# kill. El código de salida de esas órdenes no decide: decide lo que dice el
# contenedor después.
parar_con_tope() {
    local contenedor="$1" intento politica
    for (( intento = 1; intento <= RELEVO_INTENTOS_PARADA; intento++ )); do
        timeout "$RELEVO_TOPE_KILL" docker update --restart=no "$contenedor" > /dev/null 2>&1 || true
        # Durante el salto, dos lecturas de Running=false no descartan un
        # reinicio tardío de 02A tras kill. Si update no surtió efecto,
        # conservar la ranura en marcha y abortar antes de la parada.
        if [ -n "${PARADA_ENTORNO:-}" ]; then
            politica="$(docker inspect -f '{{.HostConfig.RestartPolicy.Name}}' "$contenedor" 2>/dev/null)" || return 1
            [ "$politica" = no ] || return 1
        fi
        timeout "$RELEVO_TOPE_STOP" docker stop -t 30 "$contenedor" > /dev/null 2>&1 || true
        parada_estable "$contenedor" && return 0
        timeout "$RELEVO_TOPE_KILL" docker kill "$contenedor" > /dev/null 2>&1 || true
        parada_estable "$contenedor" && return 0
        [ "$intento" -lt "$RELEVO_INTENTOS_PARADA" ] && sleep "$RELEVO_ESPERA_PARADA"
    done
    return 1
}

# Retira una saliente que ignora la guarda. Como en retirar_saliente, nunca si la
# que se queda no está sana: dejaría el entorno sin servir. Devuelve 1, con
# ::error::, si la saliente sigue viva. Con un tercer argumento, el entorno, además
# la saca de Caddy: va aquí para que una sola comprobación de `sana` decida las dos
# cosas. Un fallo de Caddy no impide la parada: la cookie vieja reintenta en la nueva.
retirar_sin_guarda() {
    local contenedor="$1" nueva="$2" entorno_en_caddy="${3:-}"
    if ! sana "$nueva"; then
        echo "::error::$contenedor ignora la guarda de correo y sigue en marcha: no se para porque $nueva no está sana y dejaría el entorno sin servir." >&2
        return 1
    fi
    if [ -n "$entorno_en_caddy" ]; then
        local pendiente="$DIR_RANURAS/.$entorno_en_caddy-retirada-pendiente"
        { : > "$pendiente" && escribir_ranuras "$entorno_en_caddy" "$nueva" && recargar_caddy && rm -f "$pendiente"; } \
            || echo "::warning::no se pudo sacar $contenedor de Caddy; la cookie vieja reintentará en la activa." >&2
    fi
    if ! parar_con_tope "$contenedor"; then
        echo "::error::no se pudo parar $contenedor, que ignora la guarda de correo, tras $RELEVO_INTENTOS_PARADA intentos de stop y kill." >&2
        return 1
    fi
    case "$contenedor" in
        *-azul|*-verde) ;;
        *) docker rm "$contenedor" > /dev/null 2>&1 || true ;;
    esac
    echo "$contenedor retirada."
}

# Contenedores del entorno fuera de <anotados> que ignoran la guarda y pueden seguir
# vivos. El fichero de ranuras se reescribe antes de confirmar la parada, así que un
# relevo fallido pudo borrar de él una imagen viva, y fiarse de lo anotado daría este
# por bueno. Se miran los tres nombres posibles: una ranura la recrearía el up, pero
# el contenedor anterior a las ranuras no pertenece a ningún servicio del compose.
sin_guarda_sin_anotar() {
    local entorno="$1" sha="$2" servicio="$3" anotados="$4" base c
    base="$(prefijo "$entorno")"
    for c in "$base" "$base-azul" "$base-verde"; do
        [[ $'\n'"$anotados"$'\n' == *$'\n'"$c"$'\n'* ]] && continue
        if puede_estar_en_marcha "$c" && saliente_ignora_la_guarda "$entorno" "$sha" "$servicio" "$c"; then
            echo "$c"
        fi
    done
}

# Para quien da por bueno un <sha> que ya sirve sin pasar por `desplegar`: un relevo
# a ese sha pudo conmutar y acabar en error con una imagen sin guarda viva. Con el
# cerrojo de despliegue tomado por quien llama. Devuelve 1 si alguna sigue viva, y
# también si la propia activa ignora la guarda. Se queda la primera del fichero, la
# que quien llama comprobó. Nada se para sin leer el modo, sin esa activa sana y sin
# que Caddy acepte servirla: un error visible es preferible a cortar el servicio.
retirar_sin_guarda_pendientes() {
    local entorno="$1" sha="$2" activa_ servicio candidatas c modo=0 fallo=0
    activa_="$(activa "$entorno" || true)"
    if [ -z "$activa_" ]; then
        echo "::error::$entorno no tiene ninguna ranura en marcha: no se pueden retirar las imágenes que ignoran la guarda de correo." >&2
        return 1
    fi
    servicio="app-$(ranura_libre "$activa_")"
    # Lo mismo que rechaza exigir_guarda_de_correo al arrancarla: staging nunca admite
    # una imagen sin la guarda, sea cual sea el modo.
    if saliente_ignora_la_guarda "$entorno" "$sha" "$servicio" "$activa_" || { [ "$entorno" = staging ] && ! declara_guarda_de_correo "$activa_"; }; then
        echo "::error::$activa_ sirve $entorno e ignora la guarda de correo con un modo que no lo admite o que no se pudo leer: puede enviar correo." >&2
        return 1
    fi
    candidatas="$(sin_guarda_sin_anotar "$entorno" "$sha" "$servicio" "$activa_")"
    [ -n "$candidatas" ] || return 0

    medir_guarda_de_correo "$entorno" "$sha" "$servicio" "$MODO_CORREO_SIN_GUARDA" || modo=$?
    if [ "$modo" != 3 ]; then
        echo "::error::no se pudo leer $CLAVE_GUARDA_CORREO de $entorno: no se para nada, y sigue en marcha $candidatas, que ignora la guarda de correo." >&2
        return 1
    fi
    if ! sana "$activa_"; then
        echo "::error::$activa_ no está sana: no se para nada, y sigue en marcha $candidatas, que ignora la guarda de correo." >&2
        return 1
    fi
    local pendiente="$DIR_RANURAS/.$entorno-retirada-pendiente"
    if ! : > "$pendiente" || ! escribir_ranuras "$entorno" "$activa_" $(ranuras_en_fichero "$entorno" | grep -vx -- "$activa_" | grep -Fxv -- "$candidatas" | awk 'NR == 1' || true) || ! recargar_caddy; then
        echo "::error::no se pudo confirmar que Caddy sirve $activa_: no se para nada, y sigue en marcha $candidatas, que ignora la guarda de correo." >&2
        return 1
    fi
    rm -f "$pendiente" || fallo=1
    for c in $candidatas; do
        retirar_sin_guarda "$c" "$activa_" || fallo=1
    done
    return "$fallo"
}

# La ranura que sirve de verdad: la primera del fichero que esté SANA (en marcha
# y healthy); si ninguna lo está, la primera en marcha. Si la activa murió o no
# responde y queda una saliente sana (Caddy ya la usa por el reintento), esa es
# la que hay que conservar, y la nueva va en la ranura de la otra, no en la de
# la sana. Imprime el contenedor, o nada si no hay ninguno.
ranura_que_sirve() {
    local entorno="$1" activa_="" candidata primera_en_marcha=""
    for candidata in $(ranuras_en_fichero "$entorno"); do
        if sana "$candidata"; then activa_="$candidata"; break; fi
        [ -z "$primera_en_marcha" ] && en_marcha "$candidata" && primera_en_marcha="$candidata"
    done
    [ -n "$activa_" ] || activa_="$primera_en_marcha"
    if [ -z "$activa_" ] && [ ! -f "$(fichero_ranuras "$entorno")" ] && en_marcha "$(prefijo "$entorno")"; then
        activa_="$(prefijo "$entorno")"   # sin fichero: el contenedor único anterior a P1-F2
    fi
    echo "$activa_"
}

# Ranura en la que arranca la versión nueva: la otra que la que sirve.
ranura_libre() {
    case "$1" in
        *-azul) echo verde ;;
        *) echo azul ;;
    esac
}

comprobar_guarda() {
    local entorno="$1" sha="$2" nueva
    nueva="$(ranura_libre "$(ranura_que_sirve "$entorno")")"
    exigir_guarda_de_correo "$entorno" "$sha" "app-$nueva"
}

# El inventario lo graba el flujo de despliegue. En la saliente se lee del
# contenedor, no de una etiqueta de imagen que se haya podido reasignar.
inventario_inbound() {
    local lista
    lista="$(docker inspect -f '{{index .Config.Labels "es.talveg.migraciones-ef"}}' "$1" 2>/dev/null)" || return 1
    [[ "$lista" =~ ^[0-9]{14}_[[:alnum:]_]+(,[0-9]{14}_[[:alnum:]_]+)*$ ]] || return 1
    printf ',%s,' "$lista"
}

# La base solo está en la red privada de Compose. Incluye las copias con
# nombre distinto (p. ej. un run o una recreación interrumpida). La red
# compartida de Caddy no identifica el entorno de una aplicación.
otros_lectores_inbound() {
    local entorno="$1" pref="$2" base="${2%-app}" lista nombre redes red proyecto
    local -a args=(-f "docker-compose.$entorno.yml")
    [ "$entorno" = staging ] && args+=(--env-file .env.staging)
    proyecto="$(cd "$RAIZ_DESPLIEGUE/deploy/local" &&
        IMAGEN_TAG="$3" docker compose "${args[@]}" --profile ranura config 2>/dev/null |
            awk '/^name: / {print $2}')" || return 1
    [[ "$proyecto" =~ ^[a-z0-9][a-z0-9_-]*$ ]] || return 1
    red="${proyecto}_default"
    lista="$(docker ps --all --format '{{.Names}}|{{.Networks}}')" || return 1
    while IFS='|' read -r nombre redes; do
        [ "$nombre" = "$base-db" ] || continue
        # Si la base existe, su red debe coincidir con la del despliegue.
        [ "$redes" = "$red" ] || return 1
    done <<< "$lista"
    while IFS='|' read -r nombre redes; do
        [ -n "$nombre" ] || continue
        case "$nombre" in
            "$pref"|"$pref-azul"|"$pref-verde"|"$base-db"|"$base-migrador"|"$base-seq"|caemanager-caddy) continue ;;
        esac
        if [[ ",$redes," == *",$red,"* || "$nombre" == "$pref-"* ]]; then
            printf '%s\n' "$nombre"
        fi
    done <<< "$lista"
}

# Los saltos que admiten parar la aplicación se nombran por su primera
# migración: con ella aplicada, la versión anterior ya no puede volver. Cualquier otra
# pareja, o un inventario que no se puede leer, aborta. Con las dos versiones al otro lado
# del salto no actúa.
#   - De 02A (tiene M5 y no M6) a 04 (M8).
#   - De la tanda 6 a la 7: la que sirve lleva EXACTAMENTE las migraciones del destino
#     anteriores a la tanda. Con una de menos o de más, no es este salto.
MIGRACION_02A="20261229010300_AnadeCorreccionEvidenciasInbound"
SALTO_04="20261229010310_LimitaAccesoAlPeriodoEnLaEmpresa"
MIGRACION_04="20261229010335_AnadeSelloYControlDeAusenciaInbound"
SALTO_7="20261229020100_AnadeProcedenciaSugerida"
# De la tanda 7 a 8B. El relleno de FinPorCierre puede impedir
# el Down de 8B incluso si la aplicación nueva nunca llega a arrancar.
SALTO_8B="20261230010000_HistorialMarcaIdentidadInbound"
APERTURA_7="20261229030000_AbreEscrituraCertificadosInbound"
# Solo el lote completo y en orden permite retirar automáticamente la 7.
# Un destino parcial o posterior conserva la exigencia de inventarios iguales.
LOTE_8B="$SALTO_8B,20261230020000_ViaDeAltaCentro,20261230040000_AcotaPeriodoEnContratoGeneral"
LOTE_8B+=",20261230050000_RectificaEntradaInbound,20261230060000_ConservaFinPorCierre"
LOTE_8B+=",20261230070000_DistingueAmbitoOriginalInbound,20261230080000_PreparaCertificadoPosteriorInbound"
# 9B y 9C conservan el esquema de 8B. La 09 cambia los destinatarios y
# admite un estado que esas versiones no saben leer.
SALTO_9D="20261230090000_EligeEmpresaYAdmiteEspecificosInbound"
ULTIMA_9D="20261230100000_AnadeToleranciaMensualDias"
LOTE_9D="$SALTO_9D,$ULTIMA_9D"

# Imprime la primera migración del salto que separa al <contenedor> del destino.
salto_con_parada() {
    local actual previas
    actual="$(inventario_inbound "$1")" || return 1
    if [[ "$2" == *",$SALTO_9D,"* ]]; then
        [[ "$actual" == *",$SALTO_7,"* && "$actual" == *",$APERTURA_7,$LOTE_8B," &&
           "$2" == "$actual$LOTE_9D," ]] || return 1
        echo "$SALTO_9D"
        return 0
    fi
    # Un destino posterior a la apertura que omita el primer turno de 8B
    # tampoco puede acogerse a las paradas antiguas de 02A o de la tanda 6.
    if [[ "$2" == *",$SALTO_8B,"* || "$2" == *",$APERTURA_7,"?* ]]; then
        [[ "$actual" == *",$APERTURA_7," && "$actual" == *",$SALTO_7,"* &&
           "$2" == "$actual$LOTE_8B," ]] || return 1
        echo "$SALTO_8B"
        return 0
    fi
    if [[ "$actual" == *",$MIGRACION_02A,"* && "$actual" != *",$SALTO_04,"* \
        && "$2" == *",$SALTO_04,"* && "$2" == *",$MIGRACION_04,"* ]]; then
        echo "$SALTO_04"
        return 0
    fi
    [[ "$2" == *",$SALTO_7,"* && "$actual" == *",$MIGRACION_04,"* ]] || return 1
    previas="$(tr ',' '\n' <<< "$2" | LC_ALL=C sort | LC_ALL=C awk -v primera="$SALTO_7" '$0 != "" && $0 < primera')" || return 1
    [ "$(tr ',' '\n' <<< "$actual" | LC_ALL=C sort | sed '/^$/d')" = "$previas" ] || return 1
    echo "$SALTO_7"
}

# Con 0, deja en RANURAS_A_PARAR las que hay que parar antes de migrar (ninguna, en un
# relevo normal).
RANURAS_A_PARAR=()
# Ranuras del entorno ya paradas con otra versión, pero que Docker podría volver a
# arrancar. En un salto se les quita ese reinicio; fuera de él, abortan el relevo.
RANURAS_CON_REINICIO=()
# Primera migración del salto. Con varias ranuras que parar, la más antigua.
PRIMERA_DEL_SALTO=""
# «si» cuando la imagen lleva 04 y ninguna ranura viva acredita ya el destino: puede que
# el salto esté por hacer aunque no haya nada que parar (salto_por_hacer).
SALTO_SIN_ACREDITAR=no
# Turnos de la tanda 7 que cambian los retornos de Trabajadores y asignaciones, la
# materialización, la revalidación y la decisión de contrato. No basta con saber
# interpretar una corrección de certificado del corte 4.
TURNOS_INCOMPATIBLES=(
    20261229020600_NormalizaIdentidadYProyectaRetirada
    20261229020700_CotejaAsignacionPendiente
    20261229020800_FijaRevisionDocumental
    20261229020900_ControlaGeneracionDeIdentidad
    20261229021100_ConservaDudaDePropiaActividad
)
# El <contenedor> lleva el <mínimo>, 02A y todos los turnos incompatibles del <destino>.
admite_destino() {
    local actual turno
    actual="$(inventario_inbound "$1")" || return 1
    [[ "$actual" == *",$3,"* && "$actual" == *",$MIGRACION_02A,"* ]] || return 1
    # Una ranura ya parada de la 7 tampoco puede reiniciarse durante 8B.
    [[ "$2" != *",$APERTURA_7,$LOTE_8B," || "$actual" == "$2" ]] || return 1
    [[ "$2" != *",$SALTO_9D,"* || "$actual" == "$2" ]] || return 1
    for turno in "${TURNOS_INCOMPATIBLES[@]}"; do
        [[ "$2" != *",$turno,"* || "$actual" == *",$turno,"* ]] || return 1
    done
}

exigir_lectores_inbound() {
    RANURAS_A_PARAR=()
    RANURAS_CON_REINICIO=()
    PRIMERA_DEL_SALTO=""
    SALTO_SIN_ACREDITAR=no
    local pref destino contenedor actual minimo="" motivo=""
    local otros estado ranura_viva conocida turno primera
    local -a lectores
    local apertura="$APERTURA_7"
    local corte3="$MIGRACION_02A" corte4="$MIGRACION_04"
    APERTURA_INBOUND=no
    INVENTARIO_INBOUND=""
    pref="$(prefijo "$1")"
    destino="$(inventario_inbound "caemanager:$2")" || {
        echo "No se puede comprobar el inventario de migraciones de caemanager:$2." >&2
        return 1
    }
    # También sin lectores, rechazar lotes parciales, desordenados o posteriores.
    if [[ "$destino" == *",$SALTO_9D,"* || "$destino" == *",$ULTIMA_9D,"* ||
          "$destino" == *",$APERTURA_7,$LOTE_8B,"?* ]]; then
        [[ "$destino" == *",$SALTO_7,"* && "$destino" == *",$APERTURA_7,$LOTE_8B,$LOTE_9D," ]] || {
            echo "El inventario de destino no corresponde al salto declarado a 9D." >&2
            return 1
        }
    fi
    # Desde M6 la consulta de acceso puede ocultar una plaza ocupada.
    if [[ "$destino" == *,20261229010310_LimitaAccesoAlPeriodoEnLaEmpresa,* ]]; then
        minimo="$corte3"
        motivo="la lectura separada de cupo de 02A"
    fi
    # 03 puede subir a un Centro de baja, descartar antes de 24 h
    # y consumir el recálculo de 04 con el criterio anterior.
    if [[ "$destino" == *",$corte4,"* ]]; then
        minimo="$corte4"
        motivo="el control de Centros, ausencia y cumplimiento de 04"
    fi
    # Los turnos incompatibles exigen el mismo inventario y doble comprobación
    # aunque el destino todavía mantenga la escritura de certificados cerrada.
    for turno in "$apertura" "${TURNOS_INCOMPATIBLES[@]}"; do
        if [[ "$destino" == *",$turno,"* ]]; then
            INVENTARIO_INBOUND="$destino"
            break
        fi
    done
    if [[ -n "$INVENTARIO_INBOUND" && ( "$destino" != *",$corte3,"* || "$destino" != *",$corte4,"* ) ]]; then
        echo "Inventario incompleto para el relevo de lectores Inbound." >&2
        return 1
    fi
    [ -n "$minimo" ] || return 0
    [[ "$destino" == *",$MIGRACION_04,"* ]] && SALTO_SIN_ACREDITAR=si
    # Incluye el contenedor único anterior al relevo y las salientes que
    # Caddy ya no anuncia. Pueden seguir atendiendo circuitos o consumiendo eventos.
    lectores=("$pref" "$pref-azul" "$pref-verde")
    if [ -n "$INVENTARIO_INBOUND" ]; then
        otros="$(otros_lectores_inbound "$1" "$pref" "$2")" || {
            echo "No se pudo comprobar la red de la base de $1 antes de migrar." >&2
            return 1
        }
        while read -r contenedor; do
            [ -z "$contenedor" ] || lectores+=("$contenedor")
        done <<< "$otros"
    fi
    for contenedor in "${lectores[@]}"; do
        # Solo las ranuras conocidas y el contenedor único pueden acreditar
        # el salto o entrar en la parada. Nunca intervenir en copias ajenas.
        case "$contenedor" in
            "$pref"|"$pref-azul"|"$pref-verde") conocida=si ;;
            *) conocida=no ;;
        esac
        ranura_viva="$conocida"
        if ! puede_estar_en_marcha "$contenedor"; then
            [ -n "$INVENTARIO_INBOUND" ] || continue
            ranura_viva=no
            # Un reinicio automático puede caer entre el inventario y el Up.
            if estado="$(docker inspect -f '{{.State.Running}} {{.HostConfig.RestartPolicy.Name}}' "$contenedor" 2>&1)"; then
                [ "$estado" != 'false no' ] || continue
            else
                case "$estado" in
                    *[Nn]"o such object"*|*[Nn]"o such container"*) continue ;;
                    *) return 1 ;;
                esac
            fi
        fi
        if [ "$ranura_viva" = si ] && primera="$(salto_con_parada "$contenedor" "$destino")"; then
            RANURAS_A_PARAR+=("$contenedor")
            [[ -z "$PRIMERA_DEL_SALTO" || "$primera" < "$PRIMERA_DEL_SALTO" ]] && PRIMERA_DEL_SALTO="$primera"
            continue
        fi
        # Parada, pero con reinicio: no sirve a nadie, así que en un salto se retira sin
        # mirar qué versión es.
        if [ "$conocida" = si ] && [ "$ranura_viva" = no ] && ! admite_destino "$contenedor" "$destino" "$minimo"; then
            RANURAS_CON_REINICIO+=("$contenedor")
            continue
        fi
        if ! actual="$(inventario_inbound "$contenedor")" || [[ "$actual" != *",$minimo,"* ]]; then
            echo "Relevo de $1 abortado antes de migrar. Retira $contenedor. No consta $motivo." >&2
            return 1
        fi
        if [[ -n "$INVENTARIO_INBOUND" && "$actual" != *",$corte3,"* ]]; then
            echo "Retira $contenedor. No consta el lector de correcciones del corte 3." >&2
            return 1
        fi
        for turno in "${TURNOS_INCOMPATIBLES[@]}"; do
            if [[ "$destino" == *",$turno,"* && "$actual" != *",$turno,"* ]]; then
                echo "Retira $contenedor antes de migrar. Requiere parada y drenaje por $turno." >&2
                return 1
            fi
        done
        # La tanda 7 confunde los plazos del contrato general y la Participación
        # (B032) y no puede materializar Rectificacion (B037). No mezclar
        # inventarios al avanzar más allá de la apertura. La lista va ordenada.
        if [[ "$destino" == *",$apertura,"?* && "$actual" != "$destino" ]]; then
            echo "Retira $contenedor antes de migrar. Requiere parada y drenaje por B032 y B037." >&2
            return 1
        fi
        if [ "$ranura_viva" = si ]; then
            SALTO_SIN_ACREDITAR=no
        fi
    done
    if [[ "$destino" == *",$apertura,"* ]]; then
        APERTURA_INBOUND=si
    fi
    return 0
}

contenedor_db() { [ "$1" = staging ] && echo caemanager-staging-db || echo caemanager-db; }
contenedor_migrador() { [ "$1" = staging ] && echo caemanager-staging-migrador || echo caemanager-migrador; }

# Un valor de la base del entorno. Su error no se imprime.
dato_de_la_base() {
    timeout 60 docker exec "$(contenedor_db "$1")" psql -X -w -U postgres -d caemanager -v ON_ERROR_STOP=1 -Atc "$2" 2>/dev/null
}
# «f» si no consta la migración <primera> ni ninguna posterior y «t» si consta alguna.
# Tras la previa, la ausencia de la base o de su historia interrumpe el relevo.
salto_empezado() {
    local tabla
    tabla="$(dato_de_la_base "$1" "SELECT to_regclass('public.\"__EFMigrationsHistory\"') IS NOT NULL;")" || return 1
    [ "$tabla" = t ] || return 1
    dato_de_la_base "$1" "SELECT EXISTS (SELECT FROM public.\"__EFMigrationsHistory\" WHERE \"MigrationId\" COLLATE \"C\" >= '$2');"
}

# La previa acepta cualquier prefijo. Para 9D solo se puede partir de 9B,
# reanudar después de la 09 o relevar una base ya al día. Una imagen viva
# por sí sola no acredita el esquema de una base restaurada.
estado_base_9d() {
    local historia origen="${INVENTARIO_INBOUND%"$LOTE_9D,"}"
    historia="$(dato_de_la_base "$1" "SELECT string_agg(\"MigrationId\", ',' ORDER BY \"MigrationId\" COLLATE \"C\")
        FROM public.\"__EFMigrationsHistory\" HAVING bool_and(strpos(\"MigrationId\", ',') = 0);")" || return 1
    case ",$historia," in
        "$origen") echo 9B ;;
        "$origen$SALTO_9D,") echo 09 ;;
        "$INVENTARIO_INBOUND") echo 10 ;;
        *) return 1 ;;
    esac
}

# Decide si este relevo hace un salto: deja PARAR_Y_COPIAR en «si» o «no» y, con «si»,
# PRIMERA_DEL_SALTO. Devuelve 1 si no se puede saber. También cuando no hay nada vivo que
# parar: tras un corte del servidor o un fallo con la base caída, la anterior queda parada
# y sin copia, y repetir el despliegue no puede migrar sin ella.
PARAR_Y_COPIAR=no
ESTADO_9D=""
salto_por_hacer() {
    local entorno="$1" destino primera empezado
    PARAR_Y_COPIAR=no
    ESTADO_9D=""
    if [[ "$INVENTARIO_INBOUND" == *",$SALTO_9D,"* ]]; then
        ESTADO_9D="$(estado_base_9d "$entorno")" || return 1
        case "$ESTADO_9D" in
            9B)
                [ "$SALTO_SIN_ACREDITAR" = si ] || return 1
                PARAR_Y_COPIAR=si
                PRIMERA_DEL_SALTO="$SALTO_9D" ;;
            09) [ "$SALTO_SIN_ACREDITAR" = si ] && [ "${#RANURAS_A_PARAR[@]}" = 0 ] || return 1 ;;
            10) [ "${#RANURAS_A_PARAR[@]}" = 0 ] || return 1 ;;
            *) return 1 ;;
        esac
        return 0
    fi
    [ "${#RANURAS_A_PARAR[@]}" -gt 0 ] && { PARAR_Y_COPIAR=si; return 0; }
    [ "$SALTO_SIN_ACREDITAR" = si ] || return 0
    docker inspect -f '{{.Id}}' "$(contenedor_db "$entorno")" >/dev/null 2>&1 || return 1
    destino="$(inventario_inbound "caemanager:$2")" || return 1
    for primera in "$SALTO_04" "$SALTO_7" "$SALTO_8B"; do
        [[ "$destino" == *",$primera,"* ]] || continue
        empezado="$(salto_empezado "$entorno" "$primera")" || return 1
        case "$empezado" in
            f) PARAR_Y_COPIAR=si; PRIMERA_DEL_SALTO="$primera"; return 0 ;;
            t) ;;
            *) return 1 ;;
        esac
    done
}

# Contratos de acceso que harían abortar a esta migración, ya con la aplicación parada.
# La condición es la suya: los activos, por su restricción CHECK (también los eliminados),
# y los suspendidos sin cerrar. Imprime cuántos hay, o devuelve 1 si no se puede saber.
MIGRACION_SIN_DUDA="20261229021100_ConservaDudaDePropiaActividad"
CON_DUDA="c.\"PropiaActividad\" = 'NoLoSe' AND (c.\"Estado\" = 'Activo' OR (c.\"Estado\" = 'Suspendido' AND NOT c.\"EstaEliminado\" AND c.\"FechaCierreReal\" IS NULL))"
# El único contrato de la siembra de demostración que nace con la duda (InboundDemoSeeder,
# RiberaPendiente): nace pendiente de confirmar, pero la versión anterior deja aceptarlo.
# Se reconoce por el marcador de demostración del Tenant, su nombre, la Empresa y las notas.
CONTRATO_DE_SIEMBRA="c.\"Notas\" = 'Revisión de la instalación eléctrica de baja tensión.'
    AND EXISTS (SELECT FROM public.\"Tenants\" t WHERE t.\"Id\" = c.\"TenantId\"
        AND t.\"Nombre\" = 'Logística Delta Sur S.A. (Inbound demo)' AND t.\"DatosDemoCompletadosEnUtc\" IS NOT NULL)
    AND EXISTS (SELECT FROM public.\"Empresas\" e WHERE e.\"TenantId\" = c.\"TenantId\" AND e.\"Id\" = c.\"EmpresaContratistaId\"
        AND e.\"RazonSocial\" = 'Electricidad Ribera Baja S.L.')"
# Con «salvo-siembra», en staging no cuenta ese contrato: lo resuelve
# resolver_contrato_de_siembra. En producción no se escribe nunca, así que cuenta.
contratos_con_duda() {
    local columna empezado filtro=""
    [ "$1" = staging ] && [ "${2:-}" = salvo-siembra ] && filtro=" AND ($CONTRATO_DE_SIEMBRA) IS NOT TRUE"
    empezado="$(salto_empezado "$1" "$MIGRACION_SIN_DUDA")" || return 1
    case "$empezado" in
        f) ;;
        t) echo 0; return 0 ;;
        *) return 1 ;;
    esac
    # Una instalación cortada antes de crear la tabla no tiene contratos.
    columna="$(dato_de_la_base "$1" "SELECT count(*) FROM pg_attribute WHERE attrelid = to_regclass('public.\"ContratosAcceso\"') AND attname = 'PropiaActividad' AND NOT attisdropped;")" || return 1
    case "$columna" in
        0) echo 0; return 0 ;;
        1) ;;
        *) return 1 ;;
    esac
    # El total y el subconjunto eliminado se miden en la misma sentencia. Cero sigue
    # siendo la señal de que no hace falta resolver la siembra.
    dato_de_la_base "$1" "SELECT CASE WHEN count(*) = 0 THEN '0'
        ELSE count(*)::text || ':' || count(*) FILTER (WHERE c.\"EstaEliminado\") END
        FROM public.\"ContratosAcceso\" c WHERE $CON_DUDA$filtro;"
}
# Los recuentos del salto también son datos de la base. Nunca se envían a CI.
guardar_recuento() {
    local fichero
    fichero="$(registro_del_salto "contratos-$1")" || return 1
    printf '%s\n' "$2" >> "$fichero"
}

# Devuelve 1 si el <sha> lleva esa migración y queda algún contrato por resolver.
exigir_sin_contratos_con_duda() {
    local entorno="$1" destino cuantos
    destino="$(inventario_inbound "caemanager:$2")" || return 1
    [[ "$destino" == *",$MIGRACION_SIN_DUDA,"* ]] || return 0
    if ! cuantos="$(contratos_con_duda "$entorno" "${3:-}")" || ! [[ "$cuantos" =~ ^(0|[1-9][0-9]*:[0-9]+)$ ]]; then
        echo 'NO APTO CONTRATOS' >&2
        return 1
    fi
    [ "$cuantos" = 0 ] && return 0
    guardar_recuento "$entorno" "Contratos de acceso con la propia actividad sin resolver: ${cuantos%:*}
Eliminados: ${cuantos#*:}
Si la aplicación está operativa, resuelve los visibles en ella. Para los eliminados o si la migración quedó a medias, solicita revisión antes de repetir el despliegue." 2>/dev/null || true
    echo 'NO APTO CONTRATOS' >&2
    return 1
}
# Solo en staging, con la aplicación parada y la copia hecha: responde «No» en el contrato
# de la siembra que alguien aceptó con la duda, como el otro contrato que la misma siembra
# da a esa Empresa. Ningún otro contrato se toca, ni aquí ni en producción. Quien llama
# vuelve a contar después: si esto falla o no basta, no se migra.
resolver_contrato_de_siembra() {
    local entorno="$1" resueltos
    [ "$entorno" = staging ] && [[ "$INVENTARIO_INBOUND" == *",$MIGRACION_SIN_DUDA,"* ]] || return 0
    local pendientes
    pendientes="$(contratos_con_duda "$entorno")" && [[ "$pendientes" =~ ^(0|[1-9][0-9]*:[0-9]+)$ ]] || return 1
    [ "$pendientes" != 0 ] || return 0
    resueltos="$(dato_de_la_base "$entorno" "WITH r AS (UPDATE public.\"ContratosAcceso\" c SET \"PropiaActividad\" = 'No', \"Version\" = gen_random_uuid() WHERE $CON_DUDA AND ($CONTRATO_DE_SIEMBRA) RETURNING 1) SELECT count(*) FROM r;")" || return 1
    [[ "$resueltos" =~ ^[0-9]+$ ]] || return 1
    guardar_recuento "$entorno" "Contratos de demostración con la propia actividad resuelta como «No»: $resueltos" 2>/dev/null
}

# Antes de parar nada: la base responde y queda sitio para una copia tan grande como
# ella, más 1 GiB. Llenar el disco pararía también PostgreSQL, que comparte máquina.
copia_posible() {
    local base libre empezado
    empezado="$(salto_empezado "$1" "$PRIMERA_DEL_SALTO")" && [ "$empezado" = f ] || return 1
    base="$(dato_de_la_base "$1" 'SELECT pg_database_size(current_database());')" || return 1
    [[ "$base" =~ ^[0-9]+$ ]] || return 1
    ( umask 077; mkdir -p "$DIR_COPIAS_RELEVO" ) 2>/dev/null && chmod 700 "$DIR_COPIAS_RELEVO" || return 1
    libre="$(df -PB1 "$DIR_COPIAS_RELEVO" 2>/dev/null | awk 'NR == 2 { print $4 }')"
    [[ "$libre" =~ ^[0-9]+$ ]] && [ "$libre" -gt $(( base + 1073741824 )) ]
}

leer_copia() {
    local db="$1" fichero="$2" indice
    [ -s "$fichero" ] &&
        indice="$(docker exec -i "$db" timeout -k 10 "$RELEVO_TOPE_COPIA" pg_restore --list < "$fichero" 2>/dev/null)" &&
        [[ "$indice" == *"TABLE DATA public __EFMigrationsHistory "* ]] &&
        docker exec -i "$db" timeout -k 10 "$RELEVO_TOPE_COPIA" pg_restore --exit-on-error --file=/dev/null < "$fichero" > /dev/null 2>&1
}

# El cerrojo del relevo serializa los intentos. Publicar solo la referencia
# a la última copia de 9B verificada en este entorno. Un corte antes de la
# 09 obliga a hacer otra, pues la aplicación anterior pudo volver a escribir.
registrar_copia_9d() (
    umask 077
    cd "$DIR_COPIAS_RELEVO" || return 1
    sha256sum "$2/base.dump" > "$2/registro" &&
        mv -fT "$2/registro" ".$1-9d"
)

comprobar_copia_9d() (
    local suma ruta
    cd "$DIR_COPIAS_RELEVO" || return 1
    read -r suma ruta < ".$1-9d" || return 1
    [[ "$suma" =~ ^[0-9a-f]{64}$ && "$ruta" =~ ^$1-[0-9a-f]{12}-[[:alnum:]]{6}/base\.dump$ ]] || return 1
    printf '%s  %s\n' "$suma" "$ruta" | sha256sum --check --status || return 1
    # En el primer intento se acaba de leer con pg_restore. En un reintento
    # tras la 09, volver a comprobar también el índice y el contenido entero.
    if [ "$ESTADO_9D" = 09 ]; then
        leer_copia "$(contenedor_db "$1")" "$ruta"
    fi
)

# Copia de la base, leída entera después: listar su índice no detecta un final cortado.
# Los topes van dentro del contenedor, para que al vencer no quede un pg_dump vivo que
# bloquee a las migraciones. Solo toma su nombre definitivo cuando se ha podido leer.
copiar_base() {
    local entorno="$1" sha="$2" db carpeta
    db="$(contenedor_db "$entorno")"
    carpeta="$( umask 077; mktemp -d "$DIR_COPIAS_RELEVO/$entorno-${sha:0:12}-XXXXXX" 2>/dev/null )" || return 1
    if ( umask 077
         docker exec "$db" timeout -k 10 "$RELEVO_TOPE_COPIA" pg_dump -w -U postgres -d caemanager -Fc > "$carpeta/base.parcial" 2>/dev/null ) \
        && leer_copia "$db" "$carpeta/base.parcial" 2>/dev/null \
        && mv "$carpeta/base.parcial" "$carpeta/base.dump" 2>/dev/null; then
        if [ "$ESTADO_9D" = 9B ]; then
            registrar_copia_9d "$entorno" "${carpeta##*/}" 2>/dev/null || return 1
        fi
        return 0
    fi
    rm -f "$carpeta/base.parcial"
    rmdir "$carpeta" 2>/dev/null || true
    return 1
}

# Parada en curso: el entorno, la ranura que servía y su identidad.
# Vacíos fuera de ella. Los lee también la salida del guion, por si se corta a medias (main_relevo).
PARADA_ENTORNO=""
PARADA_SERVIA=""
PARADA_ID=""

confirmar_parada_de_lectores() {
    local entorno="$1" sha="$2"
    exigir_lectores_inbound "$entorno" "$sha" && [ "$(( ${#RANURAS_A_PARAR[@]} + ${#RANURAS_CON_REINICIO[@]} ))" = 0 ] || {
        echo "::error::sigue en marcha una versión incompatible de $entorno o no se pudo comprobar: no se migra." >&2
        return 1
    }
}

parar_y_copiar() {
    local entorno="$1" sha="$2" contenedor
    PARADA_SERVIA="$3"
    if [ -n "$PARADA_SERVIA" ]; then
        # Si conviven una 04 y otra 02A, nunca tratar la 04 como la que se para.
        [[ " ${RANURAS_A_PARAR[*]} " == *" $PARADA_SERVIA "* ]] || return 1
        PARADA_ID="$(id_de "$PARADA_SERVIA")"
        [ -n "$PARADA_ID" ] || return 1
    fi
    PARADA_ENTORNO="$entorno"
    for contenedor in "${RANURAS_A_PARAR[@]}"; do
        echo "$contenedor no puede convivir con caemanager:$sha: se para antes de migrar. $entorno no responde hasta que termine el relevo."
        if ! parar_con_tope "$contenedor"; then
            echo "::error::no se pudo parar $contenedor: no se migra." >&2
            return 1
        fi
    done
    for contenedor in "${RANURAS_CON_REINICIO[@]}"; do
        echo "$contenedor ya estaba parada y no puede volver a arrancar con caemanager:$sha: se le quita el reinicio."
        if ! parar_con_tope "$contenedor"; then
            echo "::error::no se pudo retirar $contenedor: no se migra." >&2
            return 1
        fi
    done
    confirmar_parada_de_lectores "$entorno" "$sha" || return 1
    # Entre el recuento anterior y la parada se pudo aceptar otro contrato.
    exigir_sin_contratos_con_duda "$entorno" "$sha" salvo-siembra || return 1
    if ! copiar_base "$entorno" "$sha"; then
        echo "::error::no se pudo hacer y leer la copia de la base de $entorno: no se migra." >&2
        return 1
    fi
    echo "Copia de la base de $entorno hecha y leída entera."
    resolver_contrato_de_siembra "$entorno" || { echo 'NO APTO CONTRATOS' >&2; return 1; }
    exigir_sin_contratos_con_duda "$entorno" "$sha"
}

# «f» únicamente si la historia sigue siendo exactamente la de la ranura
# anterior. No basta con que falte la primera migración del salto.
historia_distinta() {
    local anterior
    [ -n "$2" ] || return 1
    anterior="$(inventario_inbound "$2")" || return 1
    [[ "$anterior" == *",$MIGRACION_02A,"* ]] || return 1
    dato_de_la_base "$1" "SELECT (',' || string_agg(\"MigrationId\", ',' ORDER BY \"MigrationId\" COLLATE \"C\") || ',') IS DISTINCT FROM '$anterior' FROM public.\"__EFMigrationsHistory\";"
}

# Tras un fallo con la aplicación parada. Solo vuelve a arrancar la que servía si
# consta que no se aplicó ninguna migración del salto y ya nadie puede aplicarla: el
# migrador parado, sus sesiones cerradas y la historia leída DESPUÉS de eso. Que una
# sesión llegue por red no prueba que sea del migrador. Esperamos sin matar sesiones
# ajenas. Si sigue alguna o hay trabajo preparado, solo se puede avanzar.
recuperar_parada() {
    local entorno="$PARADA_ENTORNO" servia="$PARADA_SERVIA" intento limite sesiones="" empezado=""
    [ -n "$entorno" ] || return 0
    trap '' HUP INT TERM PIPE   # una segunda señal no deja esto a medias
    PARADA_ENTORNO=""
    PARADA_SERVIA=""
    if parar_con_tope "$(contenedor_migrador "$entorno")"; then
        for (( intento = 1; intento <= RELEVO_INTENTOS_PARADA; intento++ )); do
            sesiones="$(dato_de_la_base "$entorno" "SELECT count(*) + (SELECT count(*) FROM pg_prepared_xacts WHERE database = current_database()) FROM pg_stat_activity WHERE datname = current_database() AND backend_type = 'client backend' AND pid <> pg_backend_pid();")" || sesiones=""
            [ "$sesiones" = 0 ] && break
            sleep "$RELEVO_ESPERA_PARADA"
        done
        [ -n "$servia" ] && [ "$sesiones" = 0 ] && { empezado="$(historia_distinta "$entorno" "$servia")" || empezado=""; }
    fi
    if [ -z "$servia" ]; then
        echo "::error::$entorno queda PARADO: no hay una ranura anterior que pueda recuperarse con seguridad. Repite hacia delante." >&2
        return 1
    fi
    if [ "$(id_de "$servia")" != "$PARADA_ID" ]; then
        echo "::error::La ranura de $entorno ha cambiado. Repite el despliegue hacia delante." >&2
        return 1
    fi
    if [ "$empezado" != f ]; then
        if en_marcha "$servia"; then
            echo "::error::La anterior sigue en marcha. Comprueba el esquema y el reinicio antes de repetir." >&2
            return 1
        fi
        echo "::error::$entorno queda PARADO: no consta el esquema anterior sin migraciones en curso. Repite el despliegue o corrige hacia delante." >&2
        return 1
    fi
    docker update --restart=unless-stopped "$servia" > /dev/null 2>&1 || {
        echo "::error::No se recuperó la política de reinicio de $servia." >&2
        return 1
    }
    docker start "$servia" > /dev/null 2>&1 || true
    limite=$(( SECONDS + RELEVO_ESPERA_SALUD ))
    while :; do
        if sana "$servia"; then
            echo "Sin migraciones aplicadas: $servia vuelve a servir $entorno." >&2
            return 0
        fi
        [ "$SECONDS" -ge "$limite" ] && break
        sleep "$RELEVO_ESPERA_PARADA"
    done
    echo "::error::no se aplicó ninguna migración, pero $servia no volvió a estar sana: $entorno puede no responder." >&2
    return 1
}

registro_del_salto() (
    source "$VOLCADO_LOGS_GUION" || return 1
    registro_privado "salto-$1"
)

confirmar_imagen() {
    local imagen
    imagen="$(timeout -k 5 15 docker inspect -f '{{.Config.Image}}' "$1" 2>/dev/null)" || return 1
    [ "$imagen" = "caemanager:$2" ]
}

# Compose puede reutilizar la candidata parada por un rechazo del mismo SHA.
# En ese caso conserva el restart=no que dejó parar_con_tope.
asegurar_reinicio_candidata() {
    local politica
    politica="$(timeout -k 5 15 docker inspect -f '{{.HostConfig.RestartPolicy.Name}}' "$1")" || return 1
    [ "$politica" = unless-stopped ] && return 0
    [ "$politica" = no ] || return 1
    timeout -k 5 15 docker update --restart=unless-stopped "$1" >/dev/null || return 1
    politica="$(timeout -k 5 15 docker inspect -f '{{.HostConfig.RestartPolicy.Name}}' "$1")" || return 1
    [ "$politica" = unless-stopped ]
}

# Si ya no hay una ranura anterior, un fallo transitorio de Caddy no debe
# obligar a repetir todo el despliegue. Solo se reintenta esta misma recarga.
conmutar_ranura() {
    recargar_caddy "$1" && return 0
    [ "$SALTO_SIN_ACREDITAR" = si ] && sana "$2" &&
        confirmar_imagen "$2" "$3" &&
        recargar_caddy "$1"
}

comprobar_base() {
    local guion
    guion="$(dirname "$GUION_RELEVO")/comprobacion-previa.sh"
    [ -f "$guion" ] && [ ! -L "$guion" ] &&
        bash "$guion" "$@" 2>/dev/null | cmp -s - <(printf 'APTO\n')
}

comprobar_previa() {
    if comprobar_base "$1" "$2"; then
        echo APTO
    else
        echo 'NO APTO PREVIA' >&2
        return 1
    fi
}

# Incluso sin tráfico de Caddy la candidata puede ejecutar tareas de fondo.
rechazar_candidata() {
    # Aunque falle update, intentar parar la candidata que no debe servir.
    # La política se verifica aparte antes de permitir cualquier recuperación.
    local politica PARADA_ENTORNO=""
    if parar_con_tope "$1" 2>/dev/null &&
       politica="$(timeout -k 5 15 docker inspect -f '{{.HostConfig.RestartPolicy.Name}}' "$1" 2>/dev/null)" &&
       [ "$politica" = no ]; then
        echo "NO APTO $2" >&2
    else
        echo 'NO APTO PARADA' >&2
        return 1
    fi
}

# El contenedor migrador persiste después de up. No guardar en él una
# declaración que docker start pueda volver a presentar después de un Down.
arrancar_con_relevo_inbound() (
    dir="$(mktemp -d /tmp/talveg-04.XXXXXXXXXX)" || return 1
    trap 'rmdir "$dir/$TALVEG_INBOUND_04" 2>/dev/null || true; rmdir "$dir"' EXIT
    mkdir "$dir/$TALVEG_INBOUND_04" || return 1
    docker compose "${args[@]}" -f - up -d --wait --wait-timeout "$RELEVO_ESPERA_SALUD" --no-build "$@" <<YAML || return 1
services:
  migrador:
    volumes:
      - type: bind
        source: $dir
        target: /run/talveg-relevo
        bind:
          create_host_path: false
YAML
    [ ! -d "$dir/$TALVEG_INBOUND_04" ]
)

desplegar() {
    local entorno="$1" sha="$2" activa_="" nueva cont_nueva id_activa servicios previas previa sin_guarda_viva=0
    # No heredar una declaración de otra ejecución, ni anticiparla al preparar Compose.
    local TALVEG_INBOUND_04=cerrada APERTURA_INBOUND=no INVENTARIO_INBOUND=""
    comprobar_previa "$entorno" "$sha" || return 1
    local -a args
    args=(-f "docker-compose.$entorno.yml")
    [ "$entorno" = staging ] && args+=(--env-file .env.staging)

    activa_="$(ranura_que_sirve "$entorno")"
    nueva="$(ranura_libre "$activa_")"
    cont_nueva="$(prefijo "$entorno")-$nueva"
    echo "Relevo de $entorno: activa ${activa_:-<ninguna>}, nueva $cont_nueva (caemanager:$sha)."

    exigir_guarda_de_correo "$entorno" "$sha" "app-$nueva" || return 1
    exigir_lectores_inbound "$entorno" "$sha" || return 1
    local inventario_previsto="$INVENTARIO_INBOUND" apertura_prevista="$APERTURA_INBOUND"
    if ! salto_por_hacer "$entorno" "$sha" || { [ "$PARAR_Y_COPIAR" = si ] && ! copia_posible "$entorno"; }; then
        echo "::error::Relevo de $entorno abortado antes de parar nada: comprueba el historial, la conexión y el espacio para la copia." >&2
        return 1
    fi
    if [ "$PARAR_Y_COPIAR" = no ] && [ "${#RANURAS_CON_REINICIO[@]}" -gt 0 ]; then
        echo "::error::Relevo de $entorno abortado antes de migrar. Retira ${RANURAS_CON_REINICIO[*]}: es otra versión y puede reiniciarse." >&2
        return 1
    fi
    # Con el destino ya acreditado por la que sirve, esa migración está aplicada.
    local siembra=""
    [ "$PARAR_Y_COPIAR" = si ] && siembra=salvo-siembra   # se resuelve tras la copia
    if [ "$SALTO_SIN_ACREDITAR" = si ] && ! exigir_sin_contratos_con_duda "$entorno" "$sha" "$siembra"; then
        echo "::error::Relevo de $entorno abortado antes de parar nada: esta ejecución no ha cambiado ni la aplicación ni la base." >&2
        return 1
    fi

    asegurar_ficheros_ranuras
    asegurar_montaje_caddy

    # Salientes de un relevo anterior que siguen en el fichero (la ranura libre
    # si aún drenaba, o una cuyo drenaje murió, p. ej. tras reiniciar el VPS).
    # ANTES del up solo se saca de Caddy la ranura libre, porque el up la
    # recrea. Las demás se paran DESPUÉS de
    # conmutar: si la nueva no llega a sana, siguen ahí (pueden ser lo único
    # que sirve). El drenaje anterior no se para aquí: solo actúa bajo el
    # cerrojo, que tiene este despliegue, y si su contenedor se recrea, lo
    # detecta por el Id y termina.
    local anunciadas pendiente="$DIR_RANURAS/.$entorno-retirada-pendiente"
    if ! anunciadas="$(ranuras_en_fichero "$entorno")" || [ -z "$anunciadas" ]; then
        echo 'NO APTO RETIRADA' >&2
        return 1
    fi
    previas="$(awk -v activa="$activa_" '$0 != activa && $0 != "sin-ranura.invalid"' <<< "$anunciadas")" || return 1
    # Una interrupción entre el mv y la recarga deja el fichero adelantado
    # respecto a Caddy. Exigir su confirmación también en el siguiente relevo.
    if [ -e "$pendiente" ] || [[ $'\n'"$previas"$'\n' == *$'\n'"$cont_nueva"$'\n'* ]]; then
        # Tras un salto interrumpido la única dirección puede ser la candidata
        # parada. No dirigirle tráfico al arrancar, ni siquiera por cookie.
        [ -z "$activa_" ] || sana "$activa_" || return 1
        local otra registro_retirada
        local -a originales
        mapfile -t originales <<< "$anunciadas"
        otra="$(awk -v nueva="$cont_nueva" '$0 != nueva {print; exit}' <<< "$previas")" || return 1
        registro_retirada="$(registro_del_salto "retirada-$entorno" 2>/dev/null)" || return 1
        : > "$pendiente" || return 1
        escribir_ranuras "$entorno" "${activa_:-sin-ranura.invalid}" "$otra" || return 1
        # Con el aprobado, no con el del checkout: esta recarga solo cambia
        # las ranuras. Si aplicara aquí el Caddyfile nuevo y luego fallara el
        # up, Caddy quedaría con un Caddyfile que el aprobado no refleja
        # (revisión de Codex, pasada 3). El nuevo entra solo en la
        # conmutación, que sí restaura si algo falla.
        if ! recargar_caddy >>"$registro_retirada" 2>&1; then
            # El siguiente intento debe volver a exigir la retirada.
            escribir_ranuras "$entorno" "${originales[0]}" "${originales[1]:-}" ||
                echo "::warning::no se pudo restaurar el fichero de ranuras de $entorno." >&2
            echo 'NO APTO RETIRADA' >&2
            return 1
        fi
        rm -f "$pendiente" || return 1
    fi

    cd "$RAIZ_DESPLIEGUE/deploy/local"
    export IMAGEN_TAG="$sha"
    # Servicios sin perfil (db, migrador, seq y caddy en producción) más la
    # ranura nueva. La activa no se nombra: Compose no la toca.
    # Capturados con su estado antes del mapfile: dentro de `< <(…)` un fallo de
    # `docker compose config` se perdía y se arrancaba solo parte de los servicios.
    local lista_servicios
    # stderr a /dev/null: si Compose no puede interpretar el .env, cita el valor
    # en su error, y esta salida llega al log público del run.
    if ! lista_servicios="$(docker compose "${args[@]}" config --services 2>/dev/null)"; then
        echo "No se pudo leer la lista de servicios (docker compose config --services; su error no se imprime porque puede citar el .env): no se arranca $cont_nueva." >&2
        return 1
    fi
    mapfile -t servicios < <(printf '%s\n' "$lista_servicios")
    # Compose y la recarga escriben incluso después de migrar. Un EPIPE en SSH
    # no debe impedir la conmutación, tampoco al repetir con la base ya migrada.
    local registro="" fd
    if [ "$PARAR_Y_COPIAR" = si ] || [ "$SALTO_SIN_ACREDITAR" = si ]; then
        registro="$(registro_del_salto "$entorno" 2>/dev/null)" && exec {fd}>>"$registro" || return 1
    else
        exec {fd}>&1
    fi
    if [ "$PARAR_Y_COPIAR" = si ]; then
        if ! parar_y_copiar "$entorno" "$sha" "$activa_"; then
            recuperar_parada || true
            return 1
        fi
        # La anterior pudo modificar los datos entre la primera lectura y la
        # parada. Repetir en frío antes del migrador bajo el mismo cerrojo.
        if ! comprobar_previa "$entorno" "$sha"; then
            recuperar_parada || true
            return 1
        fi
        # Ya no sirve ni drena: Caddy no debe seguir anunciándola tras conmutar.
        activa_=""
    fi
    if [[ "$ESTADO_9D" = 9B || "$ESTADO_9D" = 09 ]] && ! comprobar_copia_9d "$entorno" 2>/dev/null; then
        echo "::error::No se ha podido verificar la copia de 9B en $entorno. No se migra." >&2
        recuperar_parada || true
        return 1
    fi
    # La copia y su lectura pueden durar minutos. Tras la previa en frío y
    # también en los turnos incompatibles sin parada se revalidan los lectores.
    if [ "$PARAR_Y_COPIAR" = si ] || [ -n "$inventario_previsto" ] || [ "$apertura_prevista" = si ]; then
        if ! confirmar_parada_de_lectores "$entorno" "$sha" ||
            [ "$INVENTARIO_INBOUND" != "$inventario_previsto" ] || [ "$APERTURA_INBOUND" != "$apertura_prevista" ]; then
            echo "No se puede confirmar el relevo Inbound antes del migrador." >&2
            recuperar_parada || true
            return 1
        fi
    fi
    if [ -n "$ESTADO_9D" ]; then
        local confirmado
        if ! confirmado="$(estado_base_9d "$entorno")" || [ "$confirmado" != "$ESTADO_9D" ]; then
            echo "::error::No se pudo confirmar el historial de $entorno antes del migrador de 9D." >&2
            recuperar_parada || true
            return 1
        fi
    fi
    # Bash procesa una señal pendiente justo al terminar el comando en primer
    # plano. Si up ha tenido éxito, salir ahí dejaría Caddy apuntando a una ranura parada.
    # Aplazar la salida, sin cambiar el resultado de Compose ni el de Caddy.
    local interrumpido=0
    trap 'interrumpido=1' HUP INT TERM PIPE
    local fallo=0
    if [ "$apertura_prevista" = si ]; then
        TALVEG_INBOUND_04=sin_anteriores_al_corte_3:caemanager
        arrancar_con_relevo_inbound "${servicios[@]}" "app-$nueva" >&"$fd" 2>&1 || fallo=1
    else
        TALVEG_INBOUND_04=cerrada docker compose "${args[@]}" up -d --wait --wait-timeout "$RELEVO_ESPERA_SALUD" --no-build \
            "${servicios[@]}" "app-$nueva" >&"$fd" 2>&1 || fallo=1
    fi
    if [ "$fallo" = 1 ]; then
        # Compose puede fallar en la espera después de arrancar la candidata.
        # Si sigue viva, no recuperar otra versión en paralelo. Aun así,
        # recuperar_parada debe detener el migrador del salto.
        if { puede_estar_en_marcha "$cont_nueva" || [ -n "$(id_de "$cont_nueva")" ]; } &&
           ! rechazar_candidata "$cont_nueva" ARRANQUE; then
            PARADA_SERVIA=""
        fi
        echo "La ranura nueva $cont_nueva no llegó a sana: Caddy sigue en ${activa_:-<ninguna>}." >&2
        volcar_ranura_fallida "$cont_nueva" "${entorno}-${sha:0:7}-ranura"
        recuperar_parada || true
        return 1
    fi
    # Tras un up correcto el esquema pudo cambiar. Ni siquiera una posterior
    # fallida autoriza a arrancar la versión anterior en el trap de salida.
    PARADA_ENTORNO=""
    if ! confirmar_imagen "$cont_nueva" "$sha"; then
        rechazar_candidata "$cont_nueva" IMAGEN
        return 1
    fi
    if ! asegurar_reinicio_candidata "$cont_nueva" 2>/dev/null; then
        rechazar_candidata "$cont_nueva" REINICIO
        return 1
    fi
    if ! comprobar_base "$entorno" "$sha" posterior "$nueva" transitoria; then
        rechazar_candidata "$cont_nueva" POSTERIOR
        return 1
    fi
    echo APTO || interrumpido=1

    local -a antes
    if ! anunciadas="$(ranuras_en_fichero "$entorno")" || [ -z "$anunciadas" ] ||
       ! : > "$pendiente" || ! escribir_ranuras "$entorno" "$cont_nueva" "$activa_"; then
        rechazar_candidata "$cont_nueva" RANURAS
        return 1
    fi
    mapfile -t antes <<< "$anunciadas"
    if ! conmutar_ranura "$entorno" "$cont_nueva" "$sha" >&"$fd" 2>&1; then
        echo "Caddy no aceptó la conmutación a $cont_nueva: se restaura el fichero de ranuras anterior." >&2
        # Caddy pudo aceptar el cambio aunque el cliente perdiera la respuesta.
        # La marca obliga a confirmar la retirada antes del siguiente up.
        if escribir_ranuras "$entorno" "${antes[0]}" "${antes[1]:-}" && recargar_caddy >&"$fd" 2>&1; then
            rm -f "$pendiente" || true
        else
            echo "::warning::no se pudo confirmar la restauración de las ranuras anteriores en Caddy." >&2
        fi
        rechazar_candidata "$cont_nueva" CONMUTACION
        return 1
    fi
    rm -f "$pendiente" || echo "::warning::se repetirá la retirada en el próximo relevo." >&2
    exec {fd}>&-
    trap 'exit 1' HUP INT TERM PIPE
    if [ "$interrumpido" = 1 ]; then
        echo "::error::Se interrumpió el despliegue. Caddy ya conmutó a $cont_nueva. Verifica el entorno y repite hacia delante." >&2
        return 1
    fi
    echo "Caddy conmutado: $entorno sirve $cont_nueva (caemanager:$sha)."

    # Salientes de relevos anteriores que no son la activa ni la nueva: ya
    # fuera de Caddy, se paran ahora que la nueva sirve. Una que consta parada o
    # que ya no existe no puede enviar, y su etiqueta quizá ni se pueda leer.
    previas+=$'\n'"$(sin_guarda_sin_anotar "$entorno" "$sha" "app-$nueva" "$cont_nueva"$'\n'"$activa_"$'\n'"$previas")"
    for previa in $previas; do
        [ "$previa" = "$cont_nueva" ] && continue
        echo "Saliente de un relevo anterior: se retira $previa."
        if puede_estar_en_marcha "$previa" && saliente_ignora_la_guarda "$entorno" "$sha" "app-$nueva" "$previa"; then
            retirar_sin_guarda "$previa" "$cont_nueva" || sin_guarda_viva=1
            continue
        fi
        docker stop -t 30 "$previa" > /dev/null 2>&1 \
            || echo "::warning::no se pudo parar $previa: sigue en marcha fuera de Caddy; párala a mano."
        case "$previa" in
            *-azul|*-verde) ;;
            *) docker rm "$previa" > /dev/null 2>&1 || true ;;
        esac
    done

    if [ -n "$activa_" ]; then
        detener_drenaje_previo "$entorno"
        # El drenaje dejaría una ventana de envío real, y puede aplazarse sin
        # límite (retirar_saliente), así que esta saliente nunca pasa por él: o
        # queda parada aquí, o el relevo acaba en error.
        if saliente_ignora_la_guarda "$entorno" "$sha" "app-$nueva" "$activa_"; then
            echo "$activa_ no declara la guarda de correo y el modo no es $MODO_CORREO_SIN_GUARDA: se retira sin drenar."
            retirar_sin_guarda "$activa_" "$cont_nueva" "$entorno" || sin_guarda_viva=1
        else
            id_activa="$(id_de "$activa_")"
            lanzar_drenaje "$entorno" "$activa_" "$id_activa" \
                || echo "::warning::no se pudo lanzar el drenaje de $activa_: sigue en marcha y con sus circuitos; páralo a mano cuando se vacíe (runbook)."
        fi
    fi

    # La nueva ya sirve, pero el relevo no se da por bueno: quien llama no lo
    # registra y queda en rojo. Repetir el despliegue la vuelve a buscar aunque
    # ya no figure en el fichero de ranuras.
    if [ "$sin_guarda_viva" != 0 ]; then
        echo "::error::Relevo de $entorno incompleto: $cont_nueva ya conmutó, pero sigue en marcha una imagen que ignora $CLAVE_GUARDA_CORREO y puede enviar correo. Párala a mano, o repite el despliegue, que vuelve a intentarlo." >&2
        return 1
    fi
}

# Recarga Caddy con el fichero de ranuras tal como está y el Caddyfile
# aprobado. Para cuando el fichero y la configuración cargada pueden no
# coincidir (un relevo interrumpido entre escribir y recargar): la usa
# volver-atras.sh antes de dar por buena una ranura que ya figura como activa.
recargar() {
    recargar_caddy
}

# Conexiones TCP establecidas al 8080 del contenedor, sin las de loopback
# (el healthcheck). Imprime el número, o nada si no se pudo leer.
conexiones_establecidas() {
    local tablas
    tablas="$(docker exec "$1" cat /proc/net/tcp /proc/net/tcp6 2>/dev/null)" || return 0
    printf '%s\n' "$tablas" | awk '
        $2 ~ /:1F90$/ && $4 == "01" && $3 !~ /^0100007F:/ && $3 !~ /^0000000000000000FFFF00000100007F:/ && $3 !~ /^00000000000000000000000001000000:/ { n++ }
        END { print n + 0 }'
}

retirar_saliente() {
    local entorno="$1" contenedor="$2" id="$3" a
    exec 9>"$RAIZ_DESPLIEGUE/deploy/.ci-deploy.lock"
    if ! flock -w 600 9; then
        echo "Sin cerrojo de despliegue en 10 min: $contenedor sigue en marcha; se reintenta en la próxima vuelta." >&2
        exec 9>&-
        return 1
    fi
    if [ "$(id_de "$contenedor")" != "$id" ]; then
        echo "$contenedor ya no es el contenedor que drenaba (se recreó): nada que hacer."
        return 0
    fi
    a="$(activa "$entorno" || true)"
    if [ "$a" = "$contenedor" ]; then
        echo "$contenedor es la ranura activa de $entorno: no se retira." >&2
        return 0
    fi
    # Nunca se retira la saliente si la que se queda no está sana: si la nueva
    # murió tras pasar /salud, Caddy sirve por la saliente (reintento) y
    # pararla dejaría el entorno sin servir. Se aplaza y se reintenta en la
    # siguiente vuelta; si la activa no se recupera, lo resuelve el siguiente
    # despliegue (que conserva la viva).
    if [ -z "$a" ] || ! sana "$a"; then
        echo "::warning::la ranura activa de $entorno (${a:-<ninguna>}) no está sana: $contenedor no se retira todavía." >&2
        exec 9>&-
        return 1
    fi
    local pendiente="$DIR_RANURAS/.$entorno-retirada-pendiente"
    if ! { : > "$pendiente" && escribir_ranuras "$entorno" "$a" && recargar_caddy && rm -f "$pendiente"; }; then
        echo "::warning::no se confirmó la retirada de $contenedor de Caddy. Se reintenta el drenaje." >&2
        exec 9>&-
        return 1
    fi
    # `if !` explícito: esta función se llama a la izquierda de `&&`, donde
    # errexit no actúa, y un stop fallido acababa en «retirado».
    if ! docker stop -t 30 "$contenedor" > /dev/null; then
        echo "::warning::no se pudo parar $contenedor: se reintenta en la próxima vuelta." >&2
        exec 9>&-
        return 1
    fi
    case "$contenedor" in
        *-azul|*-verde) ;;
        *) docker rm "$contenedor" > /dev/null ;;   # anterior a P1-F2: sin servicio en el compose
    esac
    echo "$contenedor retirado de $entorno."
}

drenar() {
    local entorno="$1" contenedor="$2" id="$3" max="$4" inicio="$SECONDS" vacias=0 n
    echo "Drenando $contenedor ($entorno), máx. ${max} s."
    while true; do
        if [ "$(id_de "$contenedor")" != "$id" ] || ! en_marcha "$contenedor"; then
            echo "$contenedor ya no está en marcha o se recreó: fin del drenaje."
            return 0
        fi
        n="$(conexiones_establecidas "$contenedor")"
        if [ "$n" = "0" ]; then vacias=$((vacias + 1)); else vacias=0; fi
        echo "$(( SECONDS - inicio )) s: ${n:-?} conexiones."
        if [ "$vacias" -ge 2 ] || [ $(( SECONDS - inicio )) -ge "$max" ]; then
            retirar_saliente "$entorno" "$contenedor" "$id" && return 0
        fi
        sleep "$DRENAJE_INTERVALO"
    done
}

main_relevo() {
    local orden="${1:-}"
    case "$orden" in
        desplegar)
            es_entorno "${2:-}" && [[ "${3:-}" =~ ^[0-9a-f]{40}$ ]] && [ $# -eq 3 ] \
                || { echo "uso: relevo-app.sh desplegar <staging|produccion> <sha de 40>" >&2; exit 2; }
            # Un corte a medias (señal, o salida del run rota) también recupera la parada.
            trap 'recuperar_parada || true' EXIT
            trap 'exit 1' HUP INT TERM PIPE
            desplegar "$2" "$3" ;;
        comprobar-guarda)
            es_entorno "${2:-}" && [[ "${3:-}" =~ ^[0-9a-f]{40}$ ]] && [ $# -eq 3 ] \
                || { echo "uso: relevo-app.sh comprobar-guarda <staging|produccion> <sha de 40>" >&2; exit 2; }
            comprobar_guarda "$2" "$3" ;;
        retirar-sin-guarda)
            es_entorno "${2:-}" && [[ "${3:-}" =~ ^[0-9a-f]{40}$ ]] && [ $# -eq 3 ] \
                || { echo "uso: relevo-app.sh retirar-sin-guarda <staging|produccion> <sha de 40>" >&2; exit 2; }
            retirar_sin_guarda_pendientes "$2" "$3" ;;
        activa)
            es_entorno "${2:-}" && [ $# -eq 2 ] || { echo "uso: relevo-app.sh activa <staging|produccion>" >&2; exit 2; }
            activa "$2" ;;
        recargar)
            es_entorno "${2:-}" && [ $# -eq 2 ] || { echo "uso: relevo-app.sh recargar <staging|produccion>" >&2; exit 2; }
            recargar ;;
        drenar)
            es_entorno "${2:-}" && [ -n "${3:-}" ] && [ -n "${4:-}" ] && [[ "${5:-}" =~ ^[0-9]+$ ]] && [ $# -eq 5 ] \
                || { echo "uso: relevo-app.sh drenar <entorno> <contenedor> <id> <max_s>" >&2; exit 2; }
            drenar "$2" "$3" "$4" "$5" ;;
        *)
            echo "uso: relevo-app.sh <desplegar|comprobar-guarda|retirar-sin-guarda|activa|recargar|drenar> ..." >&2; exit 2 ;;
    esac
}

if [ "${BASH_SOURCE[0]}" = "$0" ]; then
    main_relevo "$@"
fi
