#!/bin/bash
# Volcado de los logs de los contenedores de un despliegue o relevo fallido a
# un FICHERO DEL VPS, nunca al stdout ni al stderr de quien llama.
#
# Por qué: deploy/ci-deploy.sh corre como comando forzado por SSH desde
# .github/workflows/deploy.yml, y todo lo que escribe (también lo que escribe
# deploy/relevo-app.sh, que llama) acaba en el log del run de GitHub Actions.
# El repositorio es público, así que ese log lo lee cualquiera. `docker logs`
# de la app, de la base de datos o de Caddy puede llevar datos de Trabajadores
# de cualquier Tenant propietario, o la URI de un restablecimiento de
# contraseña que Caddy registra en un 502 (hallazgo de la revisión de la PR
# #208). Decisión del 2026-12-06 (opción A, «fichero en el VPS»): el volcado
# se queda en el VPS y el run solo recibe su ruta. Es la condición c de la
# cabecera de deploy.yml.
#
# Uso: volcado-logs.sh <etiqueta> [<contenedor>...]
#   Escribe `docker logs --tail $VOLCADO_LINEAS` de cada contenedor (su stdout
#   y su stderr) en $DIR_VOLCADOS/<fecha UTC>-<etiqueta>-XXXXXX.log, con
#   permisos 0600 dentro de un directorio 0700 del usuario que lo ejecuta (root
#   en el VPS). Cada `docker logs` tiene un techo de $VOLCADO_TECHO_S segundos:
#   quien llama tiene tomado el cerrojo de despliegue. Conserva el volcado
#   actual y los anteriores más recientes hasta $VOLCADOS_RETENIDOS en total,
#   incluidos los incompletos (solo ficheros regulares con la forma de nombre
#   de este guion, sin bajar a subdirectorios). Por su stdout sale SOLO la ruta,
#   cómo leerla y un aviso si quedó incompleto o no se pudo guardar; nunca una
#   línea de los logs.
#
#   Siempre sale con 0: quien llama ya está fallando y un volcado que no se
#   pudo escribir no debe cambiar su resultado.
#
# Variables (con sus valores reales por defecto; los tests las sustituyen):
# DIR_VOLCADOS, VOLCADOS_RETENIDOS, VOLCADO_LINEAS, VOLCADO_TECHO_S.
# VOLCADO_LISTADO_INCOMPLETO=1 indica que quien llama no pudo listar los contenedores.

set +e
set -uo pipefail

DIR_VOLCADOS="${DIR_VOLCADOS:-/var/log/talveg/despliegues}"
VOLCADOS_RETENIDOS="${VOLCADOS_RETENIDOS:-20}"
VOLCADO_LINEAS="${VOLCADO_LINEAS:-300}"
VOLCADO_TECHO_S="${VOLCADO_TECHO_S:-60}"

# Entero positivo en base 10 (`08` no es octal, `00` no vale) o el valor por
# defecto: un valor raro no puede convertir la rotación en «borrar todo».
entero_positivo() {
    local valor="$1" defecto="$2"
    case "$valor" in ''|*[!0-9]*) echo "$defecto"; return ;; esac
    [ "${#valor}" -le 6 ] || { echo "$defecto"; return; }
    valor=$(( 10#$valor ))
    [ "$valor" -gt 0 ] && echo "$valor" || echo "$defecto"
}

# Conserva los $VOLCADOS_RETENIDOS más recientes. El nombre empieza por la
# fecha UTC en formato fijo, así que el orden de nombre es el cronológico.
# `-type f` no sigue enlaces simbólicos y `-maxdepth 1` no baja de nivel: el
# borrado no sale del directorio ni toca nada que no tenga la forma exacta de
# nombre de este guion. El fichero recién creado no se borra nunca.
rotar_volcados() {
    local actual="$1" viejo
    # El actual cuenta siempre como uno de los retenidos (aunque empate en el
    # segundo con otro o el reloj haya retrocedido): de los demás se conservan
    # los $VOLCADOS_RETENIDOS - 1 más recientes.
    find "$DIR_VOLCADOS" -mindepth 1 -maxdepth 1 -type f -regextype posix-extended \
        -regex '.*/[0-9]{8}T[0-9]{6}Z-[A-Za-z0-9._-]+-[A-Za-z0-9]{6}\.log' -printf '%f\n' 2>/dev/null \
        | grep -vxF -- "${actual##*/}" \
        | LC_ALL=C sort -r | tail -n "+$VOLCADOS_RETENIDOS" \
        | while IFS= read -r viejo; do
            rm -f -- "$DIR_VOLCADOS/$viejo"
        done
    return 0
}

# El directorio tiene que ser una ruta canónica (ningún componente es un enlace
# simbólico), del usuario que ejecuta y quedar en 0700.
preparar_directorio() {
    # Antes de crear nada (mkdir -p seguiría un padre simbólico) y después.
    [ "$(readlink -m -- "$DIR_VOLCADOS" 2>/dev/null)" = "$DIR_VOLCADOS" ] || return 1
    mkdir -p -- "$DIR_VOLCADOS" 2>/dev/null || return 1
    [ "$(readlink -f -- "$DIR_VOLCADOS" 2>/dev/null)" = "$DIR_VOLCADOS" ] || return 1
    [ -d "$DIR_VOLCADOS" ] && [ ! -L "$DIR_VOLCADOS" ] || return 1
    [ "$(stat -c '%u' -- "$DIR_VOLCADOS" 2>/dev/null)" = "$(id -u)" ] || return 1
    chmod 700 -- "$DIR_VOLCADOS" 2>/dev/null
}

# Para las órdenes del relevo cuya salida no puede depender de la conexión SSH.
# La ruta se entrega solo al proceso que abre el fichero.
registro_privado() (
    local fichero
    [[ "$1" =~ ^[a-z-]+$ ]] || return 1
    umask 077
    preparar_directorio || return 1
    fichero="$(mktemp --suffix=.log -- "$DIR_VOLCADOS/$(date -u +%Y%m%dT%H%M%SZ)-$1-XXXXXX")" || return 1
    VOLCADOS_RETENIDOS="$(entero_positivo "$VOLCADOS_RETENIDOS" 20)"
    rotar_volcados "$fichero" >/dev/null
    printf '%s\n' "$fichero"
)

volcar_logs_en_vps() {
    local etiqueta="${1:-sin-etiqueta}" fichero contenedor completo=1
    [ "${VOLCADO_LISTADO_INCOMPLETO:-0}" = 1 ] && completo=0
    [ "$#" -gt 0 ] && shift
    etiqueta="${etiqueta//[^A-Za-z0-9._-]/_}"
    VOLCADOS_RETENIDOS="$(entero_positivo "$VOLCADOS_RETENIDOS" 20)"
    VOLCADO_LINEAS="$(entero_positivo "$VOLCADO_LINEAS" 300)"
    VOLCADO_TECHO_S="$(entero_positivo "$VOLCADO_TECHO_S" 60)"

    # umask 077: el directorio (y /var/log/talveg, si no existía) nace 0700 y el
    # fichero 0600 (mktemp ya lo crea así).
    umask 077
    if ! preparar_directorio \
        || ! fichero="$(mktemp --suffix=.log -- "$DIR_VOLCADOS/$(date -u +%Y%m%dT%H%M%SZ)-${etiqueta}-XXXXXX" 2>/dev/null)"; then
        echo "No se pudo crear el fichero de volcado en $DIR_VOLCADOS: los logs de los contenedores no se han guardado, y tampoco se imprimen aquí."
        return 0
    fi

    if [ "$#" -eq 0 ]; then
        { echo "(sin contenedores que volcar)" >> "$fichero"; } 2>/dev/null || completo=0
    fi
    for contenedor in "$@"; do
        # El grupo exterior calla el error de Bash si no se puede abrir el
        # fichero; si no se abre, `docker logs` ni siquiera se ejecuta. Una
        # cabecera que no se escribe, un `docker logs` que falla o vence su
        # techo y una escritura fallida dejan el volcado como incompleto.
        { {
            echo "=== docker logs --tail $VOLCADO_LINEAS $contenedor ===" \
                && { timeout -k 10 "$VOLCADO_TECHO_S" docker logs --tail "$VOLCADO_LINEAS" "$contenedor" 2>&1 \
                    || { echo "(docker logs $contenedor falló o superó ${VOLCADO_TECHO_S} s)"; false; }; }
        } >> "$fichero" 2>&1 < /dev/null; } 2>/dev/null || completo=0
    done

    rotar_volcados "$fichero"
    if [ "$completo" = 1 ]; then
        echo "Logs de los contenedores guardados en el VPS, fuera de este log: $fichero (permisos 0600). Para leerlos: ssh al VPS y less $fichero"
    else
        echo "El volcado de los logs de los contenedores quedó INCOMPLETO en el VPS: $fichero (permisos 0600). Para leerlo: ssh al VPS y less $fichero"
    fi
    return 0
}

if [ "${BASH_SOURCE[0]}" = "$0" ]; then
    volcar_logs_en_vps "$@"
    exit 0
fi
