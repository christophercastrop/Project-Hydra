#!/bin/bash
# PostgreSQL desechable y sin red. Se observa el resultado de cada barrera
# por separado: un error posterior al retirar permisos no acredita el rechazo.
set -euo pipefail
aqui="$(cd "$(dirname "$0")" && pwd)"
imagen="$(awk '$1 == "image:" && $2 ~ /^postgres:/ {print $2}' "$aqui/local/docker-compose.produccion.yml")"
[[ "$imagen" =~ ^postgres:18\.[0-9]+@sha256:[0-9a-f]{64}$ ]]
if [ "${GITHUB_ACTIONS:-}" = true ]; then imagen="ghcr.io/christophercastrop/$imagen"; fi
tmp="$(mktemp -d)"
motor="$(command -v docker)"
id=""
limpiar() {
    if [ -n "$id" ]; then "$motor" rm -fv "$id" >/dev/null; fi
    rm -rf "$tmp"
}
trap limpiar EXIT
id="$("$motor" run -d --pull=never --network none -e POSTGRES_PASSWORD_FILE=/proc/sys/kernel/random/uuid \
    -e POSTGRES_DB=caemanager "$imagen" -c listen_addresses='')"
for intento in {1..60}; do
    if "$motor" exec "$id" sh -c 'test "$(cat /proc/1/comm)" = postgres && pg_isready -q -U postgres'; then break; fi
    sleep 1
done
psql_aislado() {
    "$motor" exec -i "$id" psql -X -w -qAt -d caemanager -v ON_ERROR_STOP=1 "$@"
}
sql() { psql_aislado -U postgres "$@"; }

primera=20261229010300_AnadeCorreccionEvidenciasInbound
segunda=20261229010310_LimitaAccesoAlPeriodoEnLaEmpresa
ultima="$(awk 'NR == 1 {print $3}' "$aqui/previa/corte-cuatro.sql")"
destino="$primera,$segunda,$ultima"
sql <<SQL
CREATE TABLE "__EFMigrationsHistory" ("MigrationId" text PRIMARY KEY);
INSERT INTO "__EFMigrationsHistory" VALUES ('$primera'), ('$segunda,$ultima');
SQL
# El texto concatenado coincide. Exigir el error de compatibilidad antes de
# crear roles, incluso si un paso posterior también rechazaría la misma fila.
if sql -v "destino=$destino" -f - < "$aqui/bootstrap/comprobacion-previa.sql" >"$tmp/bootstrap" 2>&1; then exit 1; fi
grep -Fq 'Base o historial incompatible con el despliegue' "$tmp/bootstrap"

# La instalación de solo historial debe parar antes de llamar al lector.
# Se redirige únicamente el nombre del contenedor al clúster de este ensayo.
(
    export motor id destino DIR_VOLCADOS="$tmp/privado" PATH="$tmp:$PATH"
    mkdir "$tmp/deploy"
    cp -r "$aqui"/{comprobacion-previa.sh,volcado-logs.sh,previa} "$tmp/deploy/"
    git init -q "$tmp"
    git -C "$tmp" add deploy
    git -C "$tmp" -c user.name=pruebas -c user.email=pruebas@localhost commit -qm historial
    sha="$(git -C "$tmp" rev-parse HEAD)"
    cat > "$tmp/docker" <<'DOBLE'
#!/bin/bash
set -eu
if [ "$1" = inspect ]; then
    if [ "$3" = '{{.Id}}' ]; then printf 'sha256:%064d\n' 1; else echo "$destino"; fi
    exit 0
fi
[ "$1" = exec ] && [ "$2" = -i ] && [ "$3" = caemanager-staging-db ] || exit 1
shift 3
exec "$motor" exec -i "$id" "$@"
DOBLE
    chmod +x "$tmp/docker"
    if bash "$tmp/deploy/comprobacion-previa.sh" staging "$sha" posterior azul transitoria > "$tmp/salida"; then exit 1; fi
    cmp "$tmp/salida" <(echo 'NO APTO POSTERIOR')
    grep -Fq 'Se requiere la misma historia' "$DIR_VOLCADOS"/*.log
)

# Invocar la consulta como el lector real. Se comprueba «generica» directamente,
# sin que la decisión posterior sobre «avanza» pueda enmascarar el resultado.
sql <<SQL
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = '$segunda,$ultima';
INSERT INTO "__EFMigrationsHistory" VALUES ('$segunda'), ('$ultima');
CREATE ROLE cae_previa LOGIN NOINHERIT;
COMMENT ON ROLE cae_previa IS 'talveg.previa.historia.v1';
GRANT SELECT ("MigrationId") ON "__EFMigrationsHistory" TO cae_previa;
CREATE SCHEMA auxiliar;
CREATE TABLE auxiliar.datos (dato integer);
CREATE SEQUENCE auxiliar.numero;
SQL
modo=true
veredicto() {
    local resultado
    resultado="$(
        {
            echo 'BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;'
            echo 'SET LOCAL search_path = pg_catalog, pg_temp;'
            cat "$aqui/previa/generica.sql"
            echo "SELECT :'generica'::boolean;"
            echo 'COMMIT;'
        } | psql_aislado -U cae_previa -v "solo_historia=$modo" -v "destino=${2:-$destino}" -f -
    )"
    if [ "$resultado" != "$1" ]; then
        echo "Se esperaba $1 en modo solo_historia=$modo y se obtuvo '$resultado'." >&2
        exit 1
    fi
}
rechazar_cambio() {
    echo "Se comprueba el rechazo de $1"
    sql -c "$1"
    veredicto f
    sql -c "$2"
    veredicto t
}
veredicto t
veredicto f "$destino,20990101000000_Otra"
rechazar_cambio "COMMENT ON ROLE cae_previa IS 'otra'" "COMMENT ON ROLE cae_previa IS 'talveg.previa.historia.v1'"
rechazar_cambio 'CREATE SCHEMA comprobacion_previa' 'DROP SCHEMA comprobacion_previa'
rechazar_cambio 'CREATE ROLE cae_recuento_previo' 'DROP ROLE cae_recuento_previo'

modo=false
sql -c "COMMENT ON ROLE cae_previa IS 'talveg.previa.corte_cuatro.v1'"
veredicto f
sql -c 'CREATE ROLE cae_recuento_previo NOLOGIN NOINHERIT BYPASSRLS'
veredicto t
rechazar_cambio "COMMENT ON ROLE cae_previa IS 'otra'" "COMMENT ON ROLE cae_previa IS 'talveg.previa.corte_cuatro.v1'"
for rol in cae_previa cae_recuento_previo; do
    for permiso in 'CREATE ON DATABASE caemanager' 'CREATE ON SCHEMA auxiliar' \
                   'TRUNCATE ON auxiliar.datos' 'INSERT (dato) ON auxiliar.datos' 'UPDATE ON SEQUENCE auxiliar.numero'; do
        rechazar_cambio "GRANT $permiso TO $rol" "REVOKE $permiso FROM $rol"
    done
done
echo 'Comprobados los rechazos de instalación y de lectura.'
