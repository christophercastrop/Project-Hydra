#!/bin/bash
# Solo dobles. La segunda batería ejecuta el mismo guion con PostgreSQL aislado.
set -euo pipefail
aqui="$(cd "$(dirname "$0")" && pwd)"
raiz="$(mktemp -d)"
trap 'rm -rf "$raiz"' EXIT
tmp="$raiz/deploy"
mkdir -p "$tmp/bin" "$tmp/bootstrap"
cp "$aqui"/{comprobacion-previa,volcado-logs,relevo-app}.sh "$tmp/"
cp -r "$aqui/previa" "$tmp/"
export DIR_VOLCADOS="$tmp/privado" TRAZA="$tmp/traza" SQL="$tmp/consulta"
export PATH="$tmp/bin:$PATH"
git init -q "$raiz"
cp "$aqui/bootstrap/comprobacion-previa.sql" "$tmp/bootstrap/"
git -C "$raiz" add deploy/bootstrap/comprobacion-previa.sql
git -C "$raiz" -c user.name=prueba -c user.email=prueba@localhost commit -qm previa
sha="$(git -C "$raiz" rev-parse HEAD)"
export INSTALACION="$tmp/instalacion"
export ID_IMAGEN="sha256:$(printf '%064d' 1)"
# Una modificación local no debe ejecutarse con el rol postgres.
echo 'SELECT 12345;' > "$tmp/bootstrap/comprobacion-previa.sql"
export INVENTARIO
INVENTARIO="$(bash "$aqui/listar-migraciones-ef.sh" "$aqui/..")"
[ "$(head -1 "$tmp/previa/corte-cuatro.sql")" = "-- ultima-migracion ${INVENTARIO##*,}" ] || {
    echo "La cabecera de corte-cuatro.sql debe identificar la última migración de EF: ${INVENTARIO##*,}." >&2
    exit 1
}
# Actualizar solo la cabecera tampoco basta. El destino es el inventario
# completo de la imagen, sin recortarlo en la última migración conocida.
(
    source "$tmp/relevo-app.sh"
    anterior=20261230080000_PreparaCertificadoPosteriorInbound
    origen="${INVENTARIO%%,$anterior,*},$anterior"
    inventario_inbound() { printf ',%s,' "$origen"; }
    if ! primera="$(salto_con_parada anterior ",$INVENTARIO,")" ||
        [ "$primera" != 20261230090000_EligeEmpresaYAdmiteEspecificosInbound ]; then
        echo "Falta declarar el salto desde $anterior hasta ${INVENTARIO##*,} en relevo-app.sh." >&2
        exit 1
    fi
    if salto_con_parada anterior ",$INVENTARIO,20990101000000_SinDeclarar," >/dev/null; then
        echo "Una migración sin declarar ha heredado la parada del salto anterior." >&2
        exit 1
    fi
)
cat > "$tmp/bin/docker" <<'DOBLE'
#!/bin/bash
set -eu
echo "$*" >> "$TRAZA"
case "$1" in
    inspect)
        if [ "$3" = '{{.Id}}' ]; then echo "$ID_IMAGEN"; exit 0; fi
        case "${*: -1}" in
            caemanager:*) echo "$INVENTARIO" ;;
            *-app-*)
                [[ "$3" == '{{.Image}} {{.Config.Image}} {{.State.Running}} {{.State.Health.Status}} {{index .Config.Labels "es.talveg.migraciones-ef"}}' ]] || exit 99
                echo "${ID_RANURA-$ID_IMAGEN} caemanager:$SHA_PRUEBA ${VIVA-true} ${SALUD-healthy} ${RANURA-$INVENTARIO}"
                exit "${FALLO_RANURA:-0}" ;;
            *) exit 99 ;;
        esac ;;
    exec)
        if [[ "$*" == *" -U postgres "* ]]; then
            if [[ "$*" == *" -v retirada=1 "* ]]; then
                cat >/dev/null
                echo 'PRIVADO RETIRADA' >&2
                exit "${FALLO_RETIRADA:-0}"
            fi
            if [[ "$*" == *" -v solo_historia=1 "* ]]; then
                cat > "$tmp_historia"
                exit "${HISTORIA_DISTINTA:-1}"
            fi
            if [[ "$*" == *" -v destino="* ]]; then
                cat > "$INSTALACION"
                echo 'PRIVADO INSTALACION' >&2
                exit "${FALLO_INSTALACION:-0}"
            fi
            cat >/dev/null
            echo "${CATALOGO-instalada}"
            exit "${FALLO_CATALOGO:-0}"
        fi
        cat > "$SQL"
        echo 'PRIVADO 839475' >&2
        if [ "${INTERRUMPIR:-0}" = 1 ]; then kill -TERM "$PID_PREVIA"; fi
        if [ "${HISTORIA_DISTINTA:-1}" = 1 ] && grep -Fqx '\set propia false' "$SQL"; then echo 'NO APTO'; exit 0; fi
        printf '%b' "${RESPUESTA-APTO\\n}"
        exit "${ESTADO:-0}" ;;
    *) exit 99 ;;
esac
DOBLE
chmod +x "$tmp/bin/docker"

probar() {
    local esperado="$1" entorno="$2" rc=0
    shift 2
    : > "$TRAZA"
    env "$@" bash -c 'export PID_PREVIA=$$; exec bash "$@"' previa \
        "$tmp/comprobacion-previa.sh" "$entorno" "$sha" > "$tmp/publico" 2>&1 || rc=$?
    if [ "$esperado" = si ]; then
        [ "$rc" = 0 ] && cmp -s "$tmp/publico" <(printf 'APTO\n') || exit 1
    else
        [ "$rc" = 1 ] && cmp -s "$tmp/publico" <(printf 'NO APTO PREVIA\n') || exit 1
    fi
}

probar si staging
grep -Fq "caemanager:$sha" "$TRAZA"
grep -Fq 'exec -i caemanager-staging-db psql -X -w -qAt -U cae_previa -d caemanager -v ON_ERROR_STOP=1' "$TRAZA"
grep -Fq -- "-v destino=$INVENTARIO" "$TRAZA"
grep -Fxq 'BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;' "$SQL"
grep -Fq 'SET LOCAL statement_timeout' "$SQL"
grep -Fq 'SET LOCAL lock_timeout' "$SQL"
grep -Fq 'public."__EFMigrationsHistory"' "$SQL"
grep -Fq 'comprobacion_previa.corte_cuatro()' "$SQL"
[ "$(tail -1 "$SQL")" = 'COMMIT;' ]
[ "$(stat -c %a "$DIR_VOLCADOS")" = 700 ]
[ "$(stat -c %a "$DIR_VOLCADOS"/*.log)" = 600 ]
grep -Fq 'PRIVADO 839475' "$DIR_VOLCADOS"/*.log
probar si produccion
grep -Fq 'exec -i caemanager-db psql' "$TRAZA"
[ ! -e "$INSTALACION" ]

posterior() {
    local esperado="$1" entorno="$2" color="$3" rc=0
    shift 3
    : > "$TRAZA"
    env SHA_PRUEBA="$sha" "$@" bash "$tmp/comprobacion-previa.sh" "$entorno" "$sha" posterior "$color" > "$tmp/publico" 2>&1 || rc=$?
    [ "$rc" = "$esperado" ]
    if [ "$rc" = 0 ]; then
        cmp -s "$tmp/publico" <(printf 'APTO\n')
    else
        cmp -s "$tmp/publico" <(printf 'NO APTO POSTERIOR\n')
    fi
    ! grep -q ' -U postgres ' "$TRAZA" || exit 1
}
posterior 0 staging azul CATALOGO=ausente
grep -Fq "caemanager:$sha" "$TRAZA"
grep -Fq 'caemanager-staging-app-azul' "$TRAZA"
tail -1 "$TRAZA" | grep -Fq 'caemanager-staging-app-azul'
grep -Fq 'exec -i caemanager-staging-db psql -X -w -qAt -U cae_previa -d caemanager -v ON_ERROR_STOP=1' "$TRAZA"
grep -Fq -- "-v destino=$INVENTARIO" "$TRAZA"
grep -Fxq 'BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;' "$SQL"
grep -Fq 'SET LOCAL statement_timeout' "$SQL"
grep -Fq 'SET LOCAL lock_timeout' "$SQL"
grep -Fq ":'generica'::boolean AND NOT :'avanza'::boolean" "$SQL"
! grep -Fq 'comprobacion_previa.corte_cuatro()' "$SQL" || exit 1
[ "$(tail -1 "$SQL")" = 'COMMIT;' ]
[ "$(stat -c %a "$DIR_VOLCADOS"/*-posterior-staging-*.log)" = 600 ]
grep -Fq 'PRIVADO 839475' "$DIR_VOLCADOS"/*-posterior-staging-*.log
posterior 0 produccion verde
grep -Fq 'caemanager-app-verde' "$TRAZA"
grep -Fq 'exec -i caemanager-db psql' "$TRAZA"
for dato in 'RESPUESTA=NO APTO\n' 'RESPUESTA=' 'RESPUESTA=APTO' 'RESPUESTA=APTO\n\n' \
            'RESPUESTA=APTO\n839475' 'RESPUESTA=APTO\0\n' 'ESTADO=1' 'ESTADO=124' \
            'INVENTARIO=' 'RANURA=' 'RANURA=20990101000000_Otra' 'FALLO_RANURA=1' "DIR_VOLCADOS=$TRAZA" \
            'ID_IMAGEN=' "ID_RANURA=sha256:$(printf '%064d' 2)" 'VIVA=false' 'SALUD=' 'SALUD=unhealthy'; do
    posterior 1 produccion verde "$dato"
done
[ ! -e "$INSTALACION" ]
export tmp_historia="$tmp/solo-historia.sql"
transitoria() {
    local esperado="$1" rc=0
    shift
    : > "$TRAZA"
    env SHA_PRUEBA="$sha" CATALOGO=ausente HISTORIA_DISTINTA=0 "$@" \
        bash -c 'export PID_PREVIA=$$; exec bash "$@"' posterior \
        "$tmp/comprobacion-previa.sh" staging "$sha" posterior azul transitoria > "$tmp/publico" 2>&1 || rc=$?
    [ "$rc" = "$esperado" ]
    if [ "$rc" = 0 ]; then
        cmp -s "$tmp/publico" <(printf 'APTO\n')
    else
        cmp -s "$tmp/publico" <(printf 'NO APTO POSTERIOR\n')
    fi
    [ ! -e "$INSTALACION" ]
}
transitoria 0
grep -Fq ' -v solo_historia=1 ' "$TRAZA"
grep -Fq 'GRANT SELECT ("MigrationId")' "$tmp_historia"
! grep -Eq 'cae_recuento_previo|CREATE FUNCTION|[[:space:]]BYPASSRLS' "$tmp_historia" || exit 1
grep -Fxq '\set solo_historia true' "$SQL"
grep -Fq ":'generica'::boolean AND NOT :'avanza'::boolean" "$SQL"
! grep -Fq 'comprobacion_previa.corte_cuatro()' "$SQL" || exit 1
tail -3 "$TRAZA" | head -1 | grep -Fq ' -U cae_previa '
tail -2 "$TRAZA" | head -1 | grep -Fq ' -v retirada=1 '
tail -1 "$TRAZA" | grep -Fq 'caemanager-staging-app-azul'
transitoria 1 CATALOGO=incompleta
! grep -Eq ' -U cae_previa | -v retirada=1 ' "$TRAZA" || exit 1
transitoria 1 HISTORIA_DISTINTA=1
! grep -q ' -U cae_previa ' "$TRAZA" || exit 1
tail -1 "$TRAZA" | grep -Fq ' -v retirada=1 '
for dato in 'RESPUESTA=NO APTO\n' 'RESPUESTA=APTO\n839475' 'ESTADO=124' 'INTERRUMPIR=1' 'FALLO_RETIRADA=1'; do
    transitoria 1 "$dato"
    tail -1 "$TRAZA" | grep -Fq ' -v retirada=1 '
done
transitoria 1 SALUD=unhealthy
tail -2 "$TRAZA" | head -1 | grep -Fq ' -v retirada=1 '
transitoria 0 CATALOGO=instalada
grep -Fxq '\set solo_historia false' "$SQL"
tail -2 "$TRAZA" | head -1 | grep -Fq ' -v retirada=1 '
for entorno in staging produccion; do
    probar si "$entorno" CATALOGO=ausente
    cmp "$aqui/bootstrap/comprobacion-previa.sql" "$INSTALACION"
    [ "$(grep ' -U postgres ' "$TRAZA" | grep -vc ' -v retirada=1 ')" = 2 ]
    tail -2 "$TRAZA" | head -1 | grep -Fq ' -U cae_previa '
    tail -1 "$TRAZA" | grep -Fq ' -v retirada=1 '
    rm "$INSTALACION"
done
probar no staging CATALOGO=ausente FALLO_INSTALACION=1
! grep -q ' -U cae_previa ' "$TRAZA" || exit 1
tail -1 "$TRAZA" | grep -Fq ' -v retirada=1 '
rm "$INSTALACION"
probar no staging CATALOGO=ausente 'RESPUESTA=NO APTO\n'
tail -1 "$TRAZA" | grep -Fq ' -v retirada=1 '
rm "$INSTALACION"
probar no staging FALLO_RETIRADA=1
probar no staging INTERRUMPIR=1
tail -1 "$TRAZA" | grep -Fq ' -v retirada=1 '
probar no staging CATALOGO=incompleta
! grep -q ' -v retirada=1 ' "$TRAZA" || exit 1
probar no staging CATALOGO=
probar no staging FALLO_CATALOGO=1
guardado=$sha
sha=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
probar no staging CATALOGO=ausente
probar si staging CATALOGO=ausente HISTORIA_DISTINTA=0
grep -Fq ' -v solo_historia=1 ' "$TRAZA"
tail -1 "$TRAZA" | grep -Fq ' -v retirada=1 '
sha=$guardado
[ ! -e "$INSTALACION" ]

for dato in 'RESPUESTA=NO APTO\n' 'RESPUESTA=' 'RESPUESTA=APTO' 'RESPUESTA=APTO\n\n' \
            'RESPUESTA=APTO\n839475' 'RESPUESTA=APTO\0\n' 'ESTADO=1' 'ESTADO=124' \
            'INVENTARIO=' 'INVENTARIO=<no value>' "INVENTARIO=$INVENTARIO,${INVENTARIO##*,}" \
            "INVENTARIO=${INVENTARIO##*,},$INVENTARIO" "DIR_VOLCADOS=$TRAZA"; do
    probar no produccion "$dato"
done
probar no otro
[ ! -s "$TRAZA" ]
for fichero in generica corte-cuatro; do
    ruta="$tmp/previa/$fichero.sql"
    mv "$ruta" "$ruta.guardado"
    probar no staging
    [ ! -s "$TRAZA" ]
    posterior 1 staging azul
    [ ! -s "$TRAZA" ]
    : > "$ruta"
    probar no staging
    [ ! -s "$TRAZA" ]
    mv "$ruta.guardado" "$ruta"
done
probar no staging "INVENTARIO=$INVENTARIO,20990101000000_Otra"
sed -i '1c-- sha bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb' "$tmp/previa/corte-cuatro.sql"
probar no staging
rechazar_relevo() {
    local rc=0
    : > "$TRAZA"
    DIR_RANURAS="$tmp/ranuras" RAIZ_DESPLIEGUE="$tmp" bash "$tmp/relevo-app.sh" desplegar staging "$sha" \
        > "$tmp/publico" 2>&1 || rc=$?
    [ "$rc" = 1 ]
    cmp -s "$tmp/publico" <(printf 'NO APTO PREVIA\n')
    [ ! -e "$tmp/ranuras" ]
    [ "$(grep -vc ' -U postgres ' "$TRAZA" || true)" = "$1" ]
    [ "$(grep ' -U postgres ' "$TRAZA" | grep -vc ' -v retirada=1 ' || true)" = "$2" ]
    if grep -Eq ' -U cae_previa | -v destino=' "$TRAZA"; then
        tail -1 "$TRAZA" | grep -Fq ' -v retirada=1 '
    fi
}
rechazar_relevo 1 0 # Regla de otro SHA en el checkout de destino, solo inspect y retirada.
tail -1 "$TRAZA" | grep -Fq ' -v retirada=1 '
sed -i "1c-- sha $sha" "$tmp/previa/corte-cuatro.sql"
probar si staging
ESTADO=124 rechazar_relevo 2 1
RESPUESTA='APTO\n839475' rechazar_relevo 2 1
CATALOGO=incompleta rechazar_relevo 1 1
CATALOGO=ausente FALLO_INSTALACION=1 rechazar_relevo 1 2
mv "$tmp/previa/generica.sql" "$tmp/guardada.sql"
rechazar_relevo 0 0
echo 'Comprobación previa con dobles correcta'
