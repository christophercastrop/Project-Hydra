#!/bin/bash
# Inyectar fallos intermedios que quedarían ocultos por el éxito del último
# comando. Las funciones del relevo se invocan como condiciones, sin errexit.
set -euo pipefail
aqui="$(cd "$(dirname "$0")" && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
export DIR_RANURAS="$tmp/ranuras" DIR_VOLCADOS="$tmp/privado"
source "$aqui/relevo-app.sh"

escribir_ranuras staging anterior
original="$(fichero_ranuras staging)"
cp "$original" "$tmp/original"
fallo_escritura() (
    # mktemp y printf pueden dejar un fichero utilizable pese al error.
    case "$1" in
        mkdir) mkdir() { return 1; } ;;
        mktemp) mktemp() { command mktemp "$@"; return 1; } ;;
        printf) printf() { builtin printf 'incompleto'; return 1; } ;;
        chmod) chmod() { return 1; } ;;
    esac
    if escribir_ranuras staging nueva; then
        echo "Se publicó la candidata tras fallar $1" >&2
        exit 1
    fi
    cmp "$original" "$tmp/original"
)
for paso in mkdir mktemp printf chmod; do fallo_escritura "$paso"; done

# La activa puede perder la salud entre la elección de ranura y la retirada.
# La lectura del fichero también puede fallar después de devolver direcciones.
(
    RAIZ_DESPLIEGUE="$tmp/raiz"
    mkdir -p "$RAIZ_DESPLIEGUE/deploy/local"
    comprobar_previa() { return 0; }
    exigir_guarda_de_correo() { return 0; }
    exigir_lectores_inbound() { return 0; }
    salto_por_hacer() { return 0; }
    asegurar_ficheros_ranuras() { return 0; }
    asegurar_montaje_caddy() { return 0; }
    ranura_que_sirve() { echo caemanager-staging-app-azul; }
    ranuras_en_fichero() {
        printf 'caemanager-staging-app-azul\ncaemanager-staging-app-verde\n'
        [ "$fallo" != lectura ]
    }
    sana() { [ "$fallo" != salud ]; }
    registro_del_salto() {
        echo "$tmp/retirada.log"
        [ "$fallo" != registro ]
    }
    recargar_caddy() {
        echo recarga >> "$tmp/acciones"
        [ -f "$DIR_RANURAS/.staging-retirada-pendiente" ]
    }
    docker() { echo compose >> "$tmp/acciones"; return 1; }
    for fallo in lectura salud registro ninguno; do
        : > "$tmp/acciones"
        # El control se detiene en la lectura de la configuración de Compose.
        if (desplegar staging prueba) > "$tmp/salida" 2>&1; then exit 1; fi
        if [ "$fallo" = ninguno ]; then
            cmp "$tmp/acciones" <(printf 'recarga\ncompose\n')
        else
            [ ! -s "$tmp/acciones" ]
            cmp "$original" "$tmp/original"
        fi
        [ ! -e "$DIR_RANURAS/.staging-retirada-pendiente" ]
    done
)

# Si falla la recarga durante el drenaje, el fichero ya puede anunciar solo
# la activa. La saliente debe seguir viva hasta confirmar la retirada.
(
    RAIZ_DESPLIEGUE="$tmp"
    mkdir "$tmp/deploy"
    marca="$DIR_RANURAS/.staging-retirada-pendiente"
    escribir_ranuras staging app-verde app-azul
    id_de() { echo original; }
    sana() { [ "$1" = app-verde ]; }
    recargar_caddy() {
        [ -f "$marca" ] && [ "$(ranuras_en_fichero staging)" = app-verde ] || return 1
        echo recarga >> "$tmp/drenaje"
        [ "$confirmada" = si ]
    }
    docker() {
        echo "$*" >> "$tmp/drenaje"
        [ ! -e "$marca" ]
    }
    confirmada=no
    if retirar_saliente staging app-azul original; then exit 1; fi
    [ -f "$marca" ]
    cmp "$tmp/drenaje" <(echo recarga)
    confirmada=si
    retirar_saliente staging app-azul original
    [ ! -e "$marca" ]
    cmp "$tmp/drenaje" <(printf 'recarga\nrecarga\nstop -t 30 app-azul\n')
)

# Una inspección puede emitir el texto esperado y terminar con error.
# Solo se permite reintentar la recarga si la inspección también terminó bien.
SALTO_SIN_ACREDITAR=si
sana() { return 0; }
recargar_caddy() { echo recarga >> "$tmp/recargas"; [ "$(wc -l < "$tmp/recargas")" -gt 1 ]; }
docker() { echo "caemanager:$sha"; return 1; }
timeout() { shift 3; "$@"; }
sha=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
if conmutar_ranura staging candidata "$sha"; then exit 1; fi
[ "$(wc -l < "$tmp/recargas")" -eq 1 ]
parar_con_tope() { return 0; }
docker() { echo no; return 1; }
rc=0
rechazar_candidata candidata POSTERIOR >"$tmp/salida" 2>&1 || rc=$?
[ "$rc" = 1 ]
cmp "$tmp/salida" <(echo 'NO APTO PARADA')

# Los dos recuentos generales dan cero. Solo falla la resolución de la
# siembra después de la copia. Un recuento final no debe ocultar el error.
INVENTARIO_INBOUND=",$MIGRACION_SIN_DUDA,"
inventario_inbound() { echo "$INVENTARIO_INBOUND"; }
confirmar_parada_de_lectores() { return 0; }
copiar_base() { echo copia >> "$tmp/traza"; }
contratos_con_duda() {
    if [ "${2:-}" = salvo-siembra ] || [ -e "$tmp/contado" ]; then
        echo 0
        return 0
    fi
    touch "$tmp/contado"
    echo recuento >> "$tmp/traza"
    echo "$lectura_simulada"
    return "$estado_lectura"
}
dato_de_la_base() {
    [[ "$2" == *'UPDATE public."ContratosAcceso"'* ]] || return 1
    echo ajuste >> "$tmp/traza"
    echo "$ajuste_simulado"
    return "$estado_ajuste"
}
registro_del_salto() {
    [ "$registro" = disponible ] || return 1
    echo "$tmp/recuento"
}
siembra() {
    local lectura_simulada="$1" estado_lectura="$2" ajuste_simulado="$3" estado_ajuste="$4" registro="$5"
    local esperado="$6" ultimo="$7" estado=0
    rm -f "$tmp/contado" "$tmp/recuento"
    : > "$tmp/traza"
    parar_y_copiar staging "$sha" "" >"$tmp/salida" 2>&1 || estado=$?
    [ "$estado" = "$esperado" ]
    [ "$(head -1 "$tmp/traza")" = copia ]
    [ "$(tail -1 "$tmp/traza")" = "$ultimo" ]
    if [ "$esperado" = 1 ]; then
        grep -Fxq 'NO APTO CONTRATOS' "$tmp/salida"
        [ ! -e "$tmp/recuento" ]
    else
        grep -Fq '9347' "$tmp/recuento"
    fi
    if grep -Eq '9347|8312|8675' "$tmp/salida"; then exit 1; fi
}
siembra 8312:0 0 9347 0 disponible 0 ajuste
siembra 8312:0 1 9347 0 disponible 1 recuento
for valor in 8312 0:0 8312: 8312:x; do
    siembra "$valor" 0 9347 0 disponible 1 recuento
done
siembra 8312:0 0 9347 1 disponible 1 ajuste
siembra 8312:0 0 8675:x 0 disponible 1 ajuste
siembra 8312:0 0 9347 0 ausente 1 ajuste

# Un resultado mal formado se rechaza sin tratarlo como un recuento real.
contratos_con_duda() { echo "$valor"; }
registro=disponible
for valor in 8312 0:0 8312: 8312:x; do
    if exigir_sin_contratos_con_duda staging "$sha" >"$tmp/salida" 2>&1; then exit 1; fi
    cmp "$tmp/salida" <(echo 'NO APTO CONTRATOS')
    [ ! -e "$tmp/recuento" ]
done
echo 'Rechazos del relevo comprobados con dobles.'
