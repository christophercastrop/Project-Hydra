#!/bin/bash
# Ensayo independiente. Dos clústeres desechables de la misma imagen local,
# sin red, sin puertos, sin datos ni roles del host.
set -euo pipefail
aqui="$(cd "$(dirname "$0")" && pwd)"
imagen="$(awk '$1 == "image:" && $2 ~ /^postgres:/ {print $2}' "$aqui/local/docker-compose.produccion.yml")"
[[ "$imagen" =~ ^postgres:18\.[0-9]+@sha256:[0-9a-f]{64}$ ]]
# El servicio del trabajo de integración ya descargó el mismo digest del espejo.
if [ "${GITHUB_ACTIONS:-}" = true ]; then
    imagen="ghcr.io/christophercastrop/$imagen"
fi
MOTOR="$(command -v docker)"
tmp="$(mktemp -d)"
export MOTOR ID DIR_VOLCADOS="$tmp/privado"
ID=""
origen=""
limpiar() {
    local rc=$? fichero contenedor
    trap - EXIT
    trap '' HUP INT TERM
    for fichero in "$tmp"/*.cid; do
        [ -f "$fichero" ] || continue
        contenedor="$(<"$fichero")"
        [[ "$contenedor" =~ ^[0-9a-f]{64}$ ]] && "$MOTOR" rm -fv "$contenedor" >/dev/null || rc=1
    done
    rm -rf "$tmp" || rc=1
    exit "$rc"
}
trap limpiar EXIT
trap 'exit 1' HUP INT TERM
iniciar_cluster() {
    # Docker guarda el ID incluso si run falla después de crear el contenedor.
    ID="$("$MOTOR" run -d --cidfile "$tmp/$1.cid" --pull=never --network none -e POSTGRES_PASSWORD_FILE=/proc/sys/kernel/random/uuid \
        -e POSTGRES_DB=caemanager "$imagen" -c listen_addresses='')"
    local listo=no intento
    # Esperar al proceso final, no al PostgreSQL transitorio de initdb.
    for intento in {1..60}; do
        if "$MOTOR" exec "$ID" sh -c 'test "$(cat /proc/1/comm)" = postgres && pg_isready -q -U postgres'; then listo=si; break; fi
        sleep 1
    done
    [ "$listo" = si ] || return 1
    "$MOTOR" exec -i "$ID" psql --username=postgres --dbname=postgres -v ON_ERROR_STOP=1 \
        < "$aqui/bootstrap/roles-de-cluster.sql" >/dev/null
}
sql() {
    "$MOTOR" exec -i "$ID" psql -X -w -qAt -U postgres -d caemanager -v ON_ERROR_STOP=1 "$@"
}
iniciar_cluster origen
sql <<'SQL'
CREATE TABLE "__EFMigrationsHistory" ("MigrationId" text PRIMARY KEY);
CREATE TABLE "RequisitosPlantilla" ("AmbitoDocumento" text);
CREATE TABLE "AjustesRequisitoContrato" ("Clase" text, "AmbitoDocumento" text);
CREATE TABLE "EvidenciasInbound" ("SoloConclusionAptitud" boolean, "ConclusionAptitud" text, "Estado" text);
CREATE TABLE "VeredictosInbound" ("Tipo" text, "Estado" text);
ALTER TABLE "RequisitosPlantilla" ENABLE ROW LEVEL SECURITY;
ALTER TABLE "RequisitosPlantilla" FORCE ROW LEVEL SECURITY;
GRANT UPDATE ("Estado") ON "EvidenciasInbound", "VeredictosInbound" TO cae_app_runtime;
GRANT UPDATE ("AmbitoDocumento") ON "AjustesRequisitoContrato" TO cae_app_runtime;
GRANT SELECT ("Estado", "ConclusionAptitud") ON "EvidenciasInbound" TO cae_app_soporte;
GRANT SELECT ("AmbitoDocumento") ON "RequisitosPlantilla" TO cae_app_soporte;
INSERT INTO "__EFMigrationsHistory" VALUES ('20261229010300_AnadeCorreccionEvidenciasInbound');
SQL
mkdir -p "$tmp/deploy/bootstrap"
cp "$aqui"/{comprobacion-previa,volcado-logs}.sh "$tmp/deploy/"
cp -r "$aqui/previa" "$tmp/deploy/"
cp "$aqui/bootstrap/comprobacion-previa.sql" "$tmp/deploy/bootstrap/"
git init -q "$tmp"
git -C "$tmp" add deploy
git -C "$tmp" -c user.name=prueba -c user.email=prueba@localhost commit -qm previa
sha="$(git -C "$tmp" rev-parse HEAD)"
export SHA_PRUEBA="$sha"

# Sustituir solo la etiqueta de imagen y el nombre del contenedor. psql
# recibe exactamente las opciones y el SQL de la comprobación real.
cat > "$tmp/docker" <<'DOBLE'
#!/bin/bash
set -eu
if [ "$1" = inspect ]; then
    case "$3" in
        '{{.Id}}') printf 'sha256:%064d\n' 1 ;;
        '{{.Image}} '*) printf 'sha256:%064d caemanager:%s true healthy %s\n' 1 "$SHA_PRUEBA" "$DESTINO" ;;
        *) echo "$DESTINO" ;;
    esac
    exit 0
fi
[ "$1" = exec ] && [ "$2" = -i ] && [ "$3" = caemanager-staging-db ] || exit 1
shift 3
if [ "${INTERRUMPIR:-0}" = 1 ] && [[ "$*" == *" -U postgres "*" -v destino="* ]]; then
    "$MOTOR" exec -i "$ID" "$@"
    # La instalación ya se ha confirmado y todavía no empezó la lectura.
    kill -TERM "$PID_PREVIA"
    exit 0
fi
exec "$MOTOR" exec -i "$ID" "$@"
DOBLE
chmod +x "$tmp/docker"
export PATH="$tmp:$PATH"
m5=20261229010300_AnadeCorreccionEvidenciasInbound
m6=20261229010310_LimitaAccesoAlPeriodoEnLaEmpresa
m8=20261229010335_AnadeSelloYControlDeAusenciaInbound
m9=20261229010347_AnadeFechasDeRequisitoPlantilla
fin="$(awk 'NR == 1 {print $3}' "$aqui/previa/corte-cuatro.sql")"
destino="$m5,$m6,$m8,$m9,$fin"
probar() {
    local rc=0
    DESTINO="${2:-$destino}" bash -c 'export PID_PREVIA=$$; exec bash "$@"' previa \
        "$tmp/deploy/comprobacion-previa.sh" staging "$sha" \
        >"$tmp/publico" 2>&1 || rc=$?
    [ "$rc" = "$1" ]
    if [ "$rc" = 0 ]; then
        cmp -s "$tmp/publico" <(printf 'APTO\n')
    else
        cmp -s "$tmp/publico" <(printf 'NO APTO PREVIA\n')
    fi
}
posterior() {
    local rc=0
    local -a opciones=(transitoria)
    if [ "${3:-}" = lectura ]; then opciones=(); fi
    DESTINO="${2:-$destino}" bash -c 'export PID_PREVIA=$$; exec bash "$@"' posterior \
        "$tmp/deploy/comprobacion-previa.sh" staging "$sha" posterior azul "${opciones[@]}" \
        >"$tmp/publico" 2>&1 || rc=$?
    [ "$rc" = "$1" ]
    if [ "$rc" = 0 ]; then
        cmp -s "$tmp/publico" <(printf 'APTO\n')
    else
        cmp -s "$tmp/publico" <(printf 'NO APTO POSTERIOR\n')
    fi
}
posterior 1 "$m5" lectura # La consulta por sí sola no puede instalar el rol.
probar 1 "$m6,$fin" # Una historia divergente tampoco permite crear roles.
[ "$(sql -c "SELECT count(*) FROM pg_roles WHERE rolname IN ('cae_previa','cae_recuento_previo')")" = 0 ]
# Un prefijo exacto anterior a 02A no basta para instalar la previa.
anterior=20261229010244_AnadeLecturaIndicePendientesInbound
sql -c "UPDATE \"__EFMigrationsHistory\" SET \"MigrationId\" = '$anterior' WHERE \"MigrationId\" = '$m5'"
probar 1 "$anterior,$destino"
[ "$(sql -c "SELECT count(*) FROM pg_roles WHERE rolname IN ('cae_previa','cae_recuento_previo')")" = 0 ]
sql -c "UPDATE \"__EFMigrationsHistory\" SET \"MigrationId\" = '$m5' WHERE \"MigrationId\" = '$anterior'"
sql -c 'CREATE ROLE cae_previa NOLOGIN'
probar 1
[ "$(sql -c "SELECT rolcanlogin FROM pg_roles WHERE rolname = 'cae_previa'")" = f ]
sql -c 'DROP ROLE cae_previa'
sin_previa() {
    [ "$(sql -c "SELECT to_regrole('cae_previa') IS NULL AND to_regrole('cae_recuento_previo') IS NULL
                     AND to_regnamespace('comprobacion_previa') IS NULL")" = t ]
}
permisos() {
    sql -c "SELECT grantee, table_name, column_name, privilege_type, is_grantable
            FROM information_schema.column_privileges
            WHERE table_schema = 'public' AND grantee IN ('cae_app_runtime','cae_app_soporte')
            ORDER BY 1,2,3,4,5"
}
# Misma ruta que Borg. La copia debe restaurarse con los tres roles del
# bootstrap, incluidas las ACL de columna compartidas con la previa.
permisos > "$tmp/permisos"
[ "$(wc -l < "$tmp/permisos")" = 6 ]
probar 0
"$MOTOR" exec "$ID" pg_dump -U postgres --format=custom caemanager > "$tmp/CaeManager.dump"
origen="$ID"
ID=""
iniciar_cluster restaurado
"$MOTOR" exec -i "$ID" pg_restore --clean --if-exists --no-owner \
    --username=postgres --dbname=caemanager < "$tmp/CaeManager.dump"
ID="$origen" sin_previa
sin_previa
permisos > "$tmp/restaurados"
cmp "$tmp/permisos" "$tmp/restaurados"
probar 0
sin_previa
permisos > "$tmp/tras-previa"
cmp "$tmp/permisos" "$tmp/tras-previa"
INTERRUMPIR=1 probar 1
sin_previa

# Simular la interrupción entre el COMMIT de instalación y la lectura.
instalar() {
    sql -v "destino=$destino" -f - < "$aqui/bootstrap/comprobacion-previa.sql"
}
instalar
denegado() {
    if "$MOTOR" exec -i "$ID" psql -X -w -qAt -U cae_previa -d caemanager \
        -v ON_ERROR_STOP=1 -v VERBOSITY=verbose -c 'SET default_transaction_read_only = off' -c "$1" \
        >"$tmp/error" 2>&1; then exit 1; fi
    grep -Fq '42501' "$tmp/error"
}
denegado 'DELETE FROM public."__EFMigrationsHistory"'
denegado 'INSERT INTO public."RequisitosPlantilla" VALUES (NULL)'
denegado 'SELECT * FROM public."RequisitosPlantilla"'
denegado 'SET ROLE cae_recuento_previo'
sql -c 'CREATE SEQUENCE public.prueba_previa'
denegado "SELECT nextval('public.prueba_previa')"
oid="$(sql -c "SELECT 'cae_previa'::regrole::oid")"
posterior 0 "$m5" lectura
[ "$(sql -c "SELECT 'cae_previa'::regrole::oid")" = "$oid" ]
posterior 1 "$destino" lectura # Solo es un prefijo, incluso con lector disponible.
probar 0
sin_previa
probar 1 "$destino,20990101000000_Otra"
sin_previa
sql -c "INSERT INTO \"RequisitosPlantilla\" VALUES ('EspecificoCentro')"
probar 1
sin_previa
( # El checkout se conserva y el SHA de la imagen retenida es distinto.
    sha=bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb
    export SHA_PRUEBA="$sha"
    probar 0 "$m5"
    sin_previa
    posterior 0 "$m5"
    sin_previa
    probar 1
    posterior 1
    sin_previa
    instalar
    oid="$(sql -c "SELECT 'cae_previa'::regrole::oid")"
    posterior 0 "$m5" lectura
    [ "$(sql -c "SELECT 'cae_previa'::regrole::oid")" = "$oid" ]
    posterior 0 "$m5"
    sin_previa
)
posterior 1 # El mismo prefijo que admite la previa no acredita la migración.
sin_previa
sql -c "TRUNCATE \"RequisitosPlantilla\"; INSERT INTO \"AjustesRequisitoContrato\" VALUES ('Incluir','EspecificoTce')"
probar 1
sql -c "TRUNCATE \"AjustesRequisitoContrato\"; INSERT INTO \"EvidenciasInbound\" VALUES (true,NULL,'Aceptada')"
probar 1
sql -c "TRUNCATE \"EvidenciasInbound\"; INSERT INTO \"VeredictosInbound\" VALUES ('Validado','EnVentana')"
probar 1
sql -c "TRUNCATE \"VeredictosInbound\"; INSERT INTO \"__EFMigrationsHistory\" VALUES ('$m6')"
sha=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa probar 1 "$m5" # Vuelta sobre la primera migración del salto
sin_previa
probar 0       # El mismo despliegue puede terminar el salto
sql -c "INSERT INTO \"__EFMigrationsHistory\" VALUES ('$m9')"
probar 1       # Falta una migración intermedia
posterior 1
sql -c "INSERT INTO \"__EFMigrationsHistory\" VALUES ('$m8'); INSERT INTO \"RequisitosPlantilla\" VALUES (NULL)"
probar 0       # Las fechas ya se aplicaron
posterior 1    # Falta solo la última.
sql -c "INSERT INTO \"__EFMigrationsHistory\" VALUES ('$fin')"
probar 0
sin_previa
posterior 0
sin_previa
INTERRUMPIR=1 posterior 1
sin_previa
instalar
posterior 1 "$m5,$m6,$m8,$m9" lectura
posterior 1 "$m5,$m6,$m8,$m9"
sin_previa
# Una fila con dos identificadores no equivale a dos migraciones.
instalar
sql -c "DELETE FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" IN ('$m8','$m9'); INSERT INTO \"__EFMigrationsHistory\" VALUES ('$m8,$m9')"
posterior 1 "$destino" lectura
probar 1
sin_previa
probar 1
posterior 1
sin_previa
sql -c "DELETE FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = '$m8,$m9'; INSERT INTO \"__EFMigrationsHistory\" VALUES ('$m8'),('$m9')"
posterior 0
sin_previa
instalar
sql -c 'GRANT USAGE ON SEQUENCE public.prueba_previa TO cae_previa'
probar 1
posterior 1 "$destino" lectura
posterior 1
sql -c 'REVOKE USAGE ON SEQUENCE public.prueba_previa FROM cae_previa'
posterior 0
sin_previa
instalar
sql -c 'GRANT UPDATE ("AmbitoDocumento") ON "RequisitosPlantilla" TO cae_recuento_previo'
probar 1
posterior 1 "$destino" lectura
posterior 1
sql -c 'REVOKE UPDATE ("AmbitoDocumento") ON "RequisitosPlantilla" FROM cae_recuento_previo'
posterior 0
sin_previa
instalar
sql -c 'GRANT DELETE ON "__EFMigrationsHistory" TO cae_previa'
DIR_VOLCADOS="$tmp/permiso-inesperado" probar 1
# El lector debe rechazarlo por sí mismo, aunque también falle el DROP ROLE.
grep -Fxq 'NO APTO' "$tmp/permiso-inesperado"/*.log
posterior 1 "$destino" lectura
posterior 1
[ "$(sql -c "SELECT has_table_privilege('cae_previa', 'public.\"__EFMigrationsHistory\"', 'DELETE')")" = t ]
sql -c 'REVOKE DELETE ON "__EFMigrationsHistory" FROM cae_previa'
probar 0
sin_previa
posterior 0
sin_previa
permisos > "$tmp/tras-posterior"
cmp "$tmp/permisos" "$tmp/tras-posterior"
echo 'Comprobaciones previa y posterior con PostgreSQL aislado correctas'
