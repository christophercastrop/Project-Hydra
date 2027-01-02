#!/bin/bash
# Sin Docker. El doble devuelve una candidata sana incluso con una identidad
# mal formada, para aislar las comprobaciones previas a la consulta.
set -euo pipefail
aqui="$(cd "$(dirname "$0")" && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
export DIR_VOLCADOS="$tmp/privado" TRAZA="$tmp/traza" PATH="$tmp:$PATH"
export SHA_PRUEBA=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
export INVENTARIO=20261229010300_AnadeCorreccionEvidenciasInbound
export DIGEST
DIGEST="$(printf 'sha256:%064d' 1)"
cat > "$tmp/docker" <<'DOBLE'
#!/bin/bash
set -eu
echo "$*" >> "$TRAZA"
case "$1:$3" in
    'inspect:{{.Id}}') echo "$DIGEST"; exit "${ERROR_ID:-0}" ;;
    'inspect:{{.Image}} '*) echo "$DIGEST caemanager:${ETIQUETA:-$SHA_PRUEBA} true healthy $INVENTARIO" ;;
    inspect:*) echo "$INVENTARIO" ;;
    exec:*) cat >/dev/null; echo APTO ;;
    *) exit 1 ;;
esac
DOBLE
chmod +x "$tmp/docker"

comprobar() {
    local esperado="$1" codigo="$2" rc=0
    shift 2
    : > "$TRAZA"
    bash "$aqui/comprobacion-previa.sh" staging "$SHA_PRUEBA" "$@" > "$tmp/salida" 2>&1 || rc=$?
    [ "$rc" = "$codigo" ]
    cmp "$tmp/salida" <(echo "$esperado")
}
comprobar APTO 0 posterior azul
grep -q '^exec ' "$TRAZA"
for argumentos in 'posterior' 'posterior roja' 'previa azul' 'posterior azul otra' 'posterior verde transitoria extra'; do
    read -ra partes <<< "$argumentos"
    comprobar 'NO APTO PREVIA' 1 "${partes[@]}"
    [ ! -s "$TRAZA" ]
done
for id in "${DIGEST%?}" "${DIGEST}0" "${DIGEST%?}G" "sha512:${DIGEST#*:}"; do
    DIGEST="$id" comprobar 'NO APTO POSTERIOR' 1 posterior azul
    if grep -q '^exec ' "$TRAZA"; then exit 1; fi
done
ERROR_ID=1 comprobar 'NO APTO POSTERIOR' 1 posterior azul
if grep -q '^exec ' "$TRAZA"; then exit 1; fi
# Incluso cuando el identificador de imagen y el inventario coinciden.
ETIQUETA=bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb comprobar 'NO APTO POSTERIOR' 1 posterior azul
grep -q 'caemanager-staging-app-azul' "$TRAZA"
echo 'Argumentos e identidad de la posterior comprobados.'
