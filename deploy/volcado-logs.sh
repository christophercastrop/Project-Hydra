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
#   permisos 0600 dentro de un directorio 0700, conserva los
#   $VOLCADOS_RETENIDOS ficheros más recientes de ese directorio y borra el
#   resto (solo ficheros regulares con la forma de nombre de este guion, sin
#   bajar a subdirectorios). Por su stdout sale SOLO la ruta y cómo leerla,
#   nunca una línea de los logs.
#
#   Siempre sale con 0: quien llama ya está fallando y un volcado que no se
#   pudo escribir no debe cambiar su resultado. Si no se puede crear el fichero,
#   lo dice y no vuelca nada (en ningún caso cae al stdout).
#
# Variables (con sus valores reales por defecto; los tests las sustituyen):
# DIR_VOLCADOS, VOLCADOS_RETENIDOS, VOLCADO_LINEAS.

set -uo pipefail

DIR_VOLCADOS="${DIR_VOLCADOS:-/var/log/talveg/despliegues}"
VOLCADOS_RETENIDOS="${VOLCADOS_RETENIDOS:-20}"
VOLCADO_LINEAS="${VOLCADO_LINEAS:-300}"

# Conserva los $VOLCADOS_RETENIDOS más recientes. El nombre empieza por la
# fecha UTC en formato fijo, así que el orden de nombre es el cronológico.
# `-type f` no sigue enlaces simbólicos y `-maxdepth 1` no baja de nivel: el
# borrado no sale del directorio ni toca nada que no haya creado este guion.
rotar_volcados() {
    local actual="$1" viejo
    find "$DIR_VOLCADOS" -mindepth 1 -maxdepth 1 -type f -name '[0-9]*T[0-9]*Z-*.log' -printf '%f\n' 2>/dev/null \
        | LC_ALL=C sort -r | tail -n "+$(( VOLCADOS_RETENIDOS + 1 ))" \
        | while IFS= read -r viejo; do
            [ "$DIR_VOLCADOS/$viejo" = "$actual" ] && continue
            rm -f -- "$DIR_VOLCADOS/$viejo"
        done
    return 0
}

volcar_logs_en_vps() {
    local etiqueta="${1:-sin-etiqueta}" fichero contenedor
    [ "$#" -gt 0 ] && shift
    etiqueta="${etiqueta//[^A-Za-z0-9._-]/_}"
    case "$VOLCADOS_RETENIDOS" in ''|*[!0-9]*|0) VOLCADOS_RETENIDOS=20 ;; esac
    case "$VOLCADO_LINEAS" in ''|*[!0-9]*|0) VOLCADO_LINEAS=300 ;; esac

    # umask 077: el directorio (y /var/log/talveg, si no existía) nace 0700 y el
    # fichero 0600. El chmod cubre un directorio que ya existiera con otros
    # permisos; un enlace simbólico en su lugar se rechaza.
    umask 077
    if ! mkdir -p -- "$DIR_VOLCADOS" 2>/dev/null || [ -L "$DIR_VOLCADOS" ] \
        || ! chmod 700 -- "$DIR_VOLCADOS" 2>/dev/null \
        || ! fichero="$(mktemp --suffix=.log -- "$DIR_VOLCADOS/$(date -u +%Y%m%dT%H%M%SZ)-${etiqueta}-XXXXXX" 2>/dev/null)"; then
        echo "No se pudo crear el fichero de volcado en $DIR_VOLCADOS: los logs de los contenedores no se han guardado, y tampoco se imprimen aquí."
        return 0
    fi

    if [ "$#" -eq 0 ]; then
        echo "(sin contenedores que volcar)" >> "$fichero" 2>/dev/null
    fi
    for contenedor in "$@"; do
        {
            echo "=== docker logs --tail $VOLCADO_LINEAS $contenedor ==="
            docker logs --tail "$VOLCADO_LINEAS" "$contenedor" 2>&1 || echo "(docker logs $contenedor falló)"
        } >> "$fichero" 2>&1 < /dev/null
    done

    rotar_volcados "$fichero"
    echo "Logs de los contenedores guardados en el VPS, fuera de este log: $fichero (permisos 0600). Para leerlos: ssh al VPS y less $fichero"
    return 0
}

if [ "${BASH_SOURCE[0]}" = "$0" ]; then
    volcar_logs_en_vps "$@"
    exit 0
fi
