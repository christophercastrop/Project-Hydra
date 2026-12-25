#!/bin/bash
# Historial de despliegues por entorno y retención de las N últimas imágenes
# caemanager:<sha> en el VPS (P1-F1).
#
# Uso:
#   imagenes-retenidas.sh registrar <staging|produccion> <sha>
#   imagenes-retenidas.sh retener [<staging|produccion> <sha recién registrado>]
#   imagenes-retenidas.sh anterior <staging|produccion> <sha actual>
#   imagenes-retenidas.sh ultimo <staging|produccion>
#
# `registrar` y `retener` los llama ci-deploy.sh tras un despliegue que llegó a
# sano, y `retener` también ANTES de liberar-disco.sh y de recibir la imagen
# nueva: si no, las imágenes de despliegues que fallan tras cargarse (que nunca
# llegan al `retener` final) se acumularían hasta que el disco crítico
# impidiera desplegar (hallazgo de Codex). `anterior` lo usa deploy/volver-atras.sh (que además hace `source` de
# este fichero). Staging y producción comparten el daemon Docker del VPS, así
# que la retención trabaja sobre los dos historiales a la vez: se conservan
# las N últimas imágenes DISTINTAS de cada entorno (la unión de ambas) y
# cualquier imagen que use un contenedor; el resto de etiquetas caemanager:<sha>
# se retira con `docker image rm` (sin -f: una imagen en uso nunca se fuerza).
#
# N sale, por este orden, de la variable IMAGENES_RETENIDAS, de la línea
# `IMAGENES_RETENIDAS=<n>` de $CONFIG_DESPLIEGUE (/etc/talveg/despliegue.conf;
# se lee esa línea, el fichero nunca se ejecuta) o del valor por defecto, 5.
# Admite de 2 a 50: con 1 no quedaría ninguna imagen a la que volver. Un valor
# fuera de rango no borra nada: se avisa y se sale con error.
#
# El historial vive fuera del checkout de /opt/talveg (el `git checkout
# --detach` de cada despliegue no debe poder tocarlo): un fichero por entorno
# en $DIR_HISTORIAL_DESPLIEGUES, con dos clases de línea en orden cronológico:
#   <fecha ISO> <sha>                                    despliegue sano
#   <fecha ISO> vuelta <sha destino> [<sha de origen>]   vuelta atrás sana
# La segunda la escribe volver-atras.sh (`anotar_vuelta`) y solo cuenta para
# `anterior`: su segundo campo no es un SHA, así que `ultimo`, `retener` y la
# comprobación de historial válido la ignoran.
#
# liberar-disco.sh ya no poda estas imágenes (las marca la etiqueta
# es.talveg.despliegue que les pone deploy.yml): esta retención es lo único que
# las retira, y por eso corre en cada despliegue sano.
#
# `retener` falla CERRADO: si el historial de cualquiera de los dos entornos no
# existe, no se puede leer o no tiene ninguna entrada válida —o, cuando se le
# pasa <entorno> <sha>, si ese SHA no es la última entrada del historial de su
# entorno (el `registrar` de este despliegue falló)—, no retira ninguna
# caemanager:<sha>, lo avisa con ::warning:: y sale con 0. Sin historial, la
# lista de retenidas quedaría reducida a las que usa un contenedor y se
# borrarían las imágenes que guarda volver-atras.sh (hallazgo de Codex
# posterior a #922). La poda de las colgantes (sin -a) sí se hace siempre.

set -euo pipefail

DIR_HISTORIAL_DESPLIEGUES="${DIR_HISTORIAL_DESPLIEGUES:-/var/lib/talveg/despliegues}"
CONFIG_DESPLIEGUE="${CONFIG_DESPLIEGUE:-/etc/talveg/despliegue.conf}"
IMAGENES_RETENIDAS_POR_DEFECTO=5
REPOSITORIO_IMAGEN_DESPLIEGUE="caemanager"

es_entorno() { [ "${1:-}" = "staging" ] || [ "${1:-}" = "produccion" ]; }
es_sha() { [[ "${1:-}" =~ ^[0-9a-f]{40}$ ]]; }

fichero_historial() { echo "$DIR_HISTORIAL_DESPLIEGUES/$1"; }

# Imprime N o falla si el valor configurado no es un entero entre 2 y 50.
imagenes_retenidas_n() {
    local n="${IMAGENES_RETENIDAS:-}"
    if [ -z "$n" ] && [ -r "$CONFIG_DESPLIEGUE" ]; then
        n="$(sed -n 's/^IMAGENES_RETENIDAS=\([^[:space:]]*\)[[:space:]]*$/\1/p' "$CONFIG_DESPLIEGUE" | tail -1)"
    fi
    n="${n:-$IMAGENES_RETENIDAS_POR_DEFECTO}"
    if ! [[ "$n" =~ ^[0-9]+$ ]] || [ "$n" -lt 2 ] || [ "$n" -gt 50 ]; then
        echo "::error::IMAGENES_RETENIDAS='$n' no es un entero entre 2 y 50 — no se retira ninguna imagen." >&2
        return 1
    fi
    echo "$n"
}

# Añade <línea> al historial <fichero>. Si lo último que hay escrito no acaba en
# salto (una escritura cortada por falta de disco, una edición a mano), empieza
# en una línea nueva: pegada a la anterior se perderían las dos.
anadir_al_historial() {
    local fichero="$1" linea="$2" salto=""
    if [ -s "$fichero" ] && [ -n "$(tail -c 1 "$fichero" 2> /dev/null)" ]; then
        salto=$'\n'
    fi
    printf '%s%s\n' "$salto" "$linea" >> "$fichero"
}

registrar_despliegue() {
    local entorno="$1" sha="$2"
    es_entorno "$entorno" || { echo "::error::entorno no válido: '$entorno'" >&2; return 1; }
    es_sha "$sha" || { echo "::error::SHA no válido: '$sha'" >&2; return 1; }
    mkdir -p "$DIR_HISTORIAL_DESPLIEGUES"
    anadir_al_historial "$(fichero_historial "$entorno")" "$(date -u +%Y-%m-%dT%H:%M:%SZ) $sha" || return 1
    echo "Historial de $entorno: registrado $sha."
}

# Los <límite> SHAs más recientes del historial de un entorno (todos si no se
# da), del más reciente al más antiguo, sin repetir (cuenta la aparición más
# reciente de cada uno). El límite lo aplica awk leyendo la entrada ENTERA: con
# `| head -n N` detrás, un historial largo cerraba la tubería antes de tiempo y
# SIGPIPE + pipefail abortaban `retener` para siempre (hallazgo de Codex).
shas_recientes() {
    local fichero limite="${2:-0}"
    fichero="$(fichero_historial "$1")"
    [ -f "$fichero" ] && [ -r "$fichero" ] || return 1
    awk '$2 ~ /^[0-9a-f]{40}$/ { print $2 }' "$fichero" | tac \
        | awk -v limite="$limite" '!visto[$0]++ && (limite == 0 || n < limite) { print; n++ }'
}

# Anota que <entorno> volvió a <sha destino> (desde <sha de origen>, si se
# conoce). Falla, sin escribir nada, si el historial no tiene ya algún
# despliegue: uno creado solo con esta línea dejaría de ser «entorno sin
# historial» para exigir_no_retroceder de ci-deploy.sh, que no desplegaría.
anotar_vuelta() {
    local entorno="$1" destino="$2" origen="${3:-}" motivo
    es_entorno "$entorno" || { echo "entorno no válido: '$entorno'" >&2; return 1; }
    es_sha "$destino" || { echo "SHA no válido: '$destino'" >&2; return 1; }
    es_sha "$origen" || origen=""
    motivo="$(motivo_historial_inservible "$entorno")"
    [ -z "$motivo" ] || { echo "$motivo" >&2; return 1; }
    anadir_al_historial "$(fichero_historial "$entorno")" \
        "$(date -u +%Y-%m-%dT%H:%M:%SZ) vuelta $destino${origen:+ $origen}" || return 1
    echo "Historial de $entorno: anotada la vuelta a $destino."
}

# El SHA de la última línea válida del historial, de cualquiera de las dos
# clases: la imagen que, según él, sirve ahora. Vacío si no se puede saber.
ultima_en_servicio() {
    awk '$2 ~ /^[0-9a-f]{40}$/ { s = $2 }
         $2 == "vuelta" && $3 ~ /^[0-9a-f]{40}$/ { s = $3 }
         END { print s }' "$(fichero_historial "$1")" 2> /dev/null || true
}

# La imagen que servía justo antes del ÚLTIMO DESPLIEGUE de <sha actual>,
# distinta de ella, tanto si llegó con un despliegue como con una vuelta atrás:
# con A, B, vuelta a A y C, la anterior a C es A. Se parte del despliegue y no
# de la vuelta para que, tras volver de B a A, «anterior» retroceda desde A y no
# ofrezca otra vez B. Falla si el SHA actual no consta como desplegado en el
# historial o si no hay nada antes.
imagen_anterior() {
    local entorno="$1" actual="$2" fichero
    fichero="$(fichero_historial "$entorno")"
    if [ ! -r "$fichero" ]; then
        echo "::error::no hay historial de despliegues de $entorno en $fichero." >&2
        return 1
    fi
    awk -v actual="$actual" '
        $2 ~ /^[0-9a-f]{40}$/ { n++; sha[n] = $2; if ($2 == actual) ultima = n }
        $2 == "vuelta" && $3 ~ /^[0-9a-f]{40}$/ { n++; sha[n] = $3 }
        END {
            if (!ultima) { exit 2 }
            for (i = ultima - 1; i >= 1; i--) if (sha[i] != actual) { print sha[i]; exit 0 }
            exit 3
        }' "$fichero" || {
        case $? in
            2) echo "::error::la imagen en marcha ($actual) no consta como desplegada en el historial de $entorno: indica el SHA de destino explícitamente." >&2 ;;
            *) echo "::error::no hay ninguna imagen de $entorno anterior a $actual en el historial." >&2 ;;
        esac
        return 1
    }
}

# Imprime por qué el historial de <entorno> no sirve para decidir qué se
# retiene, o nada si sirve. Un directorio en su lugar cuenta como ilegible: awk
# lo saltaría con un aviso y saldría con 0, como un historial vacío.
motivo_historial_inservible() {
    local fichero
    fichero="$(fichero_historial "$1")"
    if [ ! -e "$fichero" ]; then
        echo "no existe el historial de $1 ($fichero)"
    elif [ ! -f "$fichero" ] || [ ! -r "$fichero" ]; then
        echo "no se puede leer el historial de $1 ($fichero)"
    elif ! awk '$2 ~ /^[0-9a-f]{40}$/ { hay = 1 } END { exit hay ? 0 : 1 }' "$fichero" 2> /dev/null; then
        echo "el historial de $1 ($fichero) no tiene ninguna entrada válida"
    fi
}

# El último SHA desplegado en <entorno>. Falla si el historial no existe, no se
# puede leer o no tiene ninguna entrada válida (lo usa exigir_no_retroceder de
# ci-deploy.sh, que no puede confundir «no lo sé» con «no hay nada»).
ultimo_despliegue() {
    local motivo
    es_entorno "${1:-}" || { echo "::error::entorno no válido: '${1:-}'" >&2; return 1; }
    motivo="$(motivo_historial_inservible "$1")"
    if [ -n "$motivo" ]; then
        echo "::error::$motivo." >&2
        return 1
    fi
    shas_recientes "$1" 1
}

podar_colgantes_de_despliegue() {
    # Redesplegar un SHA con otra imagen (otro ID) deja la anterior sin
    # etiqueta: la retención ya no la ve y liberar-disco.sh la excluye por su
    # es.talveg.despliegue (hallazgo de Codex). Sin -a, `image prune` solo
    # quita las colgantes, y nunca una que use un contenedor.
    docker image prune -f --filter "label=es.talveg.despliegue" > /dev/null \
        || echo "::warning::no se pudieron retirar las imágenes de despliegue sin etiqueta." >&2
}

retener_imagenes() {
    local entorno_actual="${1:-}" sha_actual="${2:-}"
    local n entorno etiqueta motivo="" recientes
    if [ -n "$entorno_actual$sha_actual" ]; then
        es_entorno "$entorno_actual" || { echo "::error::entorno no válido: '$entorno_actual'" >&2; return 1; }
        es_sha "$sha_actual" || { echo "::error::SHA no válido: '$sha_actual'" >&2; return 1; }
    fi
    n="$(imagenes_retenidas_n)" || return 1

    local conservar=""
    for entorno in staging produccion; do
        motivo="$(motivo_historial_inservible "$entorno")"
        [ -z "$motivo" ] || break
        if ! recientes="$(shas_recientes "$entorno" "$n")"; then
            motivo="no se pudo leer el historial de $entorno"
            break
        fi
        conservar+="$recientes"$'\n'
    done
    if [ -z "$motivo" ] && [ -n "$entorno_actual" ] \
        && [ "$(shas_recientes "$entorno_actual" 1)" != "$sha_actual" ]; then
        motivo="$sha_actual no es el último despliegue del historial de $entorno_actual (¿falló registrar?)"
    fi
    if [ -n "$motivo" ]; then
        echo "::warning::retención de imágenes omitida: $motivo. No se retira ninguna ${REPOSITORIO_IMAGEN_DESPLIEGUE}:<sha> (volver-atras.sh depende de ellas); revisa el historial en $DIR_HISTORIAL_DESPLIEGUES." >&2
        podar_colgantes_de_despliegue
        return 0
    fi
    # Las que usa cualquier contenedor, aunque esté parado. Si `docker ps` falla
    # no se sabe cuáles son, y no se retira ninguna (como sin historial).
    local en_uso
    if ! en_uso="$(docker ps -a --format '{{.Image}}')"; then
        echo "::warning::retención de imágenes omitida: no se pudo listar los contenedores (docker ps -a). No se retira ninguna ${REPOSITORIO_IMAGEN_DESPLIEGUE}:<sha>." >&2
        podar_colgantes_de_despliegue
        return 0
    fi
    # `printf | sed`, no `sed <<<`: si Bash no pudiera crear el fichero temporal
    # del here-string, sed no correría y las imágenes en uso quedarían fuera de
    # `conservar`. sed lee la entrada entera (sin SIGPIPE) y su estado se mira.
    local en_uso_despliegue
    if ! en_uso_despliegue="$(printf '%s\n' "$en_uso" | sed -n "s/^${REPOSITORIO_IMAGEN_DESPLIEGUE}://p")"; then
        echo "::warning::retención de imágenes omitida: no se pudo filtrar la lista de contenedores. No se retira ninguna ${REPOSITORIO_IMAGEN_DESPLIEGUE}:<sha>." >&2
        podar_colgantes_de_despliegue
        return 0
    fi
    conservar+="$en_uso_despliegue"$'\n'

    echo "Retención de imágenes: se conservan las $n últimas de cada entorno y las que usa un contenedor."
    while read -r etiqueta; do
        es_sha "$etiqueta" || continue
        # Línea exacta comparada en bash, sin proceso externo: con
        # `printf | grep -q` bajo pipefail, el SIGPIPE de una lista larga
        # convertía «se conserva» en «se retira»; con `grep <<<`, un fichero
        # temporal que no se puede crear (disco lleno) daba 1, otra vez «se
        # retira». `conservar` acaba siempre en salto de línea.
        if [[ $'\n'"$conservar" == *$'\n'"$etiqueta"$'\n'* ]]; then
            continue
        fi
        echo "  retirando ${REPOSITORIO_IMAGEN_DESPLIEGUE}:${etiqueta}"
        docker image rm "${REPOSITORIO_IMAGEN_DESPLIEGUE}:${etiqueta}" > /dev/null \
            || echo "::warning::no se pudo retirar ${REPOSITORIO_IMAGEN_DESPLIEGUE}:${etiqueta}." >&2
    done < <(docker image ls "$REPOSITORIO_IMAGEN_DESPLIEGUE" --format '{{.Tag}}')

    podar_colgantes_de_despliegue
}

main_imagenes_retenidas() {
    case "${1:-}" in
        registrar) registrar_despliegue "${2:-}" "${3:-}" ;;
        retener) retener_imagenes "${2:-}" "${3:-}" ;;
        anterior) imagen_anterior "${2:-}" "${3:-}" ;;
        ultimo) ultimo_despliegue "${2:-}" ;;
        *)
            echo "uso: imagenes-retenidas.sh registrar <staging|produccion> <sha> | retener [<staging|produccion> <sha>] | anterior <staging|produccion> <sha> | ultimo <staging|produccion>" >&2
            return 2
            ;;
    esac
}

if [ "${BASH_SOURCE[0]}" = "$0" ]; then
    main_imagenes_retenidas "$@"
fi
