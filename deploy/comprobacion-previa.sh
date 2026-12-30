#!/bin/bash
# Solo recibe el entorno y la imagen del relevo. No acepta SQL ni opciones de CI.
set -euo pipefail

# No usar DROP OWNED ni CASCADE. Un objeto o permiso adicional debe impedir
# la retirada, nunca desaparecer con ella. Las marcas nacen en la transacción
# de instalación y distinguen los restos de una interrupción de roles ajenos.
retirar_previa() {
    timeout -k 5 60 docker exec -i "$retirar_en" psql -X -w -qAt -U postgres -d caemanager \
        -v ON_ERROR_STOP=1 -v retirada=1 -f - <<'SQL'
BEGIN;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '3s';
SET LOCAL statement_timeout = '30s';
SELECT pg_advisory_xact_lock(hashtextextended('talveg.comprobacion_previa', 0));
DO $retirar$
DECLARE
    lector oid := to_regrole('cae_previa');
    rol_recuento oid := to_regrole('cae_recuento_previo');
    marca text := shobj_description(lector, 'pg_authid');
BEGIN
    IF lector IS NULL AND rol_recuento IS NULL AND to_regnamespace('comprobacion_previa') IS NULL THEN
        RETURN;
    END IF;
    IF EXISTS (SELECT FROM pg_auth_members WHERE roleid IN (lector, rol_recuento) OR member IN (lector, rol_recuento)) THEN
        RAISE EXCEPTION 'Pertenencia inesperada en la previa';
    END IF;
    IF marca = 'talveg.previa.corte_cuatro.v1'
       AND shobj_description(rol_recuento, 'pg_authid') = marca
       AND obj_description(to_regnamespace('comprobacion_previa'), 'pg_namespace') = marca
       AND (SELECT nspowner FROM pg_namespace WHERE nspname = 'comprobacion_previa') = 'postgres'::regrole
       AND (SELECT proowner FROM pg_proc WHERE oid = to_regprocedure('comprobacion_previa.corte_cuatro()')) = rol_recuento THEN
        DROP FUNCTION comprobacion_previa.corte_cuatro() RESTRICT;
        DROP SCHEMA comprobacion_previa RESTRICT;
        REVOKE SELECT ("AmbitoDocumento") ON public."RequisitosPlantilla" FROM cae_recuento_previo;
        REVOKE SELECT ("Clase", "AmbitoDocumento") ON public."AjustesRequisitoContrato" FROM cae_recuento_previo;
        REVOKE SELECT ("SoloConclusionAptitud", "ConclusionAptitud", "Estado") ON public."EvidenciasInbound" FROM cae_recuento_previo;
        REVOKE SELECT ("Tipo", "Estado") ON public."VeredictosInbound" FROM cae_recuento_previo;
        REVOKE USAGE ON SCHEMA public FROM cae_recuento_previo;
        DROP ROLE cae_recuento_previo;
    ELSIF marca IS DISTINCT FROM 'talveg.previa.historia.v1' OR rol_recuento IS NOT NULL
          OR to_regnamespace('comprobacion_previa') IS NOT NULL THEN
        RAISE EXCEPTION 'La instalación de la previa no es la esperada';
    END IF;
    REVOKE SELECT ("MigrationId") ON public."__EFMigrationsHistory" FROM cae_previa;
    REVOKE USAGE ON SCHEMA public FROM cae_previa;
    REVOKE CONNECT ON DATABASE caemanager FROM cae_previa;
    DROP ROLE cae_previa;
END $retirar$;
COMMIT;
SQL
}

# Bajo el cerrojo del relevo, con la imagen ya verificada.
preparar_previa() {
    local directorio="$1" sha="$2" db="$3" destino="$4" estado sql cabeza
    local ruta=deploy/bootstrap/comprobacion-previa.sql
    local -a repo=(git --no-replace-objects -C "$directorio/..")
    cabeza="$("${repo[@]}" rev-parse --verify HEAD)" || return 1
    # Una regla de otra versión en el propio SHA no autoriza ni la instalación.
    [ "$cabeza" != "$sha" ] || [ "$corresponde" = si ] || return 1
    if [ "$cabeza" != "$sha" ]; then corresponde=no; fi
    local -a psql=(timeout -k 5 60 docker exec -i "$db" psql -X -w -qAt -U postgres -d caemanager -v ON_ERROR_STOP=1)
    estado="$("${psql[@]}" -f - <<'SQL'
BEGIN READ ONLY;
SET LOCAL search_path = pg_catalog, pg_temp;
SELECT CASE
    WHEN NOT EXISTS (SELECT FROM pg_roles WHERE rolname IN ('cae_previa','cae_recuento_previo'))
         AND NOT EXISTS (SELECT FROM pg_namespace WHERE nspname = 'comprobacion_previa') THEN 'ausente'
    WHEN shobj_description(to_regrole('cae_previa'), 'pg_authid') = 'talveg.previa.historia.v1'
         AND to_regrole('cae_recuento_previo') IS NULL
         AND to_regnamespace('comprobacion_previa') IS NULL THEN 'solo_historia'
    WHEN EXISTS (
        SELECT FROM pg_namespace n JOIN pg_proc p ON p.pronamespace = n.oid
        JOIN pg_roles r ON r.oid = p.proowner
        WHERE n.nspname = 'comprobacion_previa' AND n.nspowner = 'postgres'::regrole
          AND obj_description(n.oid, 'pg_namespace') = 'talveg.previa.corte_cuatro.v1'
          AND shobj_description(r.oid, 'pg_authid') = 'talveg.previa.corte_cuatro.v1'
          AND p.proname = 'corte_cuatro' AND p.pronargs = 0 AND p.prosecdef
          AND r.rolname = 'cae_recuento_previo' AND r.rolbypassrls
          AND NOT (r.rolcanlogin OR r.rolsuper OR r.rolcreatedb OR r.rolcreaterole OR r.rolreplication OR r.rolinherit)
          AND NOT EXISTS (SELECT FROM pg_auth_members WHERE roleid = r.oid OR member = r.oid)
          AND EXISTS (SELECT FROM pg_roles u WHERE u.rolname = 'cae_previa'
                       AND shobj_description(u.oid, 'pg_authid') = 'talveg.previa.corte_cuatro.v1'
                       AND u.rolcanlogin AND NOT u.rolinherit
                       AND has_function_privilege(u.oid, p.oid, 'EXECUTE'))
          AND p.proacl IS NOT NULL AND NOT EXISTS (
              SELECT FROM aclexplode(p.proacl) a WHERE a.grantee = 0 AND a.privilege_type = 'EXECUTE')
    ) THEN 'instalada'
    ELSE 'incompleta' END;
COMMIT;
SQL
    )" || return 1
    case "$estado" in
        instalada) retirar_en="$db"; return 0 ;;
        solo_historia) retirar_en="$db"; retirar_previa || return 1; retirar_en= ;;
        ausente) ;;
        *) return 1 ;;
    esac
    if [ "$cabeza" != "$sha" ]; then
        # volver-atras.sh no cambia el checkout. Sin el SHA exacto nunca
        # ejecutar un blob como postgres ni habilitar el recuento transversal.
        # Solo se permite leer la historia si ya coincide con la imagen.
        retirar_en="$db"
        "${psql[@]}" -v "destino=$destino" -v solo_historia=1 -f - <<'SQL' || return 1
BEGIN;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '3s';
SET LOCAL statement_timeout = '30s';
SELECT pg_advisory_xact_lock(hashtextextended('talveg.comprobacion_previa', 0));
SELECT current_database() = 'caemanager' AND NOT pg_is_in_recovery()
       AND NOT EXISTS (SELECT FROM pg_prepared_xacts WHERE database = current_database())
       AND count(*) FILTER (WHERE "MigrationId" = '20261229010300_AnadeCorreccionEvidenciasInbound') = 1
       AND coalesce(string_agg("MigrationId", ',' ORDER BY "MigrationId" COLLATE "C"), '') = :'destino'
       AS misma_historia FROM public."__EFMigrationsHistory"
\gset
\if :misma_historia
CREATE ROLE cae_previa LOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
COMMENT ON ROLE cae_previa IS 'talveg.previa.historia.v1';
ALTER ROLE cae_previa SET default_transaction_read_only = on;
GRANT CONNECT ON DATABASE caemanager TO cae_previa;
GRANT USAGE ON SCHEMA public TO cae_previa;
GRANT SELECT ("MigrationId") ON public."__EFMigrationsHistory" TO cae_previa;
COMMIT;
\else
DO $$ BEGIN RAISE EXCEPTION 'La vuelta requiere la misma historia'; END $$;
\endif
SQL
        return 0
    fi
    [[ "$("${repo[@]}" ls-tree "$sha" -- "$ruta")" == "100644 blob "* ]] || return 1
    sql="$("${repo[@]}" cat-file blob "$sha:$ruta")" || return 1
    [ -n "$sql" ] || return 1
    retirar_en="$db"
    "${psql[@]}" -v "destino=$destino" -f - <<< "$sql" || return 1
}

consultas() {
    cat <<'SQL' || return 1
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL statement_timeout = '30s';
SET LOCAL lock_timeout = '3s';
SET LOCAL row_security = off;
SQL
    cat "$generica" || return 1
    # Cuando el esquema coincide (también en volver-atras.sh) no hay que
    # aplicar las condiciones de partida de una migración futura.
    printf '\n%s\n' '\if :avanza' || return 1
    if [ "$corresponde" = si ]; then
        cat "$propia" || return 1
    else
        printf '%s\n' '\set propia false' || return 1
    fi
    cat <<'SQL'

\else
\set propia true
\endif
SELECT CASE WHEN :'generica'::boolean AND :'propia'::boolean THEN 'APTO' ELSE 'NO APTO' END;
COMMIT;
SQL
}

comprobar() {
    [ "$#" = 2 ] && [[ "$2" =~ ^[0-9a-f]{40}$ ]] || return 1
    local directorio db destino registro generica propia cabecera fichero corresponde=no
    case "$1" in
        staging) db=caemanager-staging-db ;;
        produccion) db=caemanager-db ;;
        *) return 1 ;;
    esac
    directorio="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)" || return 1
    generica="$directorio/previa/generica.sql"
    propia="$directorio/previa/corte-cuatro.sql"
    for fichero in "$generica" "$propia"; do
        [ -f "$fichero" ] && [ -s "$fichero" ] && [ ! -L "$fichero" ] || return 1
    done
    registro="$(source "$directorio/volcado-logs.sh" && registro_privado "previa-$1")" || return 1
    exec 2>>"$registro" || return 1
    destino="$(timeout -k 5 15 docker inspect -f '{{index .Config.Labels "es.talveg.migraciones-ef"}}' "caemanager:$2")" || return 1
    [[ "$destino" =~ ^[0-9]{14}_[[:alnum:]_]+(,[0-9]{14}_[[:alnum:]_]+)*$ ]] || return 1
    tr ',' '\n' <<< "$destino" | LC_ALL=C sort -cu || return 1
    IFS= read -r cabecera < "$propia" || return 1
    case "$cabecera" in
        "-- ultima-migracion ${destino##*,}"|"-- sha $2")
            corresponde=si ;;
        *) echo "Comprobación de otra versión" >&2 ;;
    esac
    preparar_previa "$directorio" "$2" "$db" "$destino" >>"$registro" || return 1
    consultas | timeout -k 5 60 docker exec -i "$db" psql -X -w -qAt -U cae_previa -d caemanager \
        -v ON_ERROR_STOP=1 -v "destino=$destino" -f - \
        | tee -a "$registro" | cmp -s - <(printf 'APTO\n')
}

# Armar la retirada antes del COMMIT. Ni siquiera un APTO de psql habilita
# el relevo hasta que se haya confirmado la retirada de todos los permisos.
retirar_en=
finalizar() {
    local rc=$?
    trap - EXIT
    trap '' HUP INT TERM
    if [ -n "$retirar_en" ]; then
        retirar_previa >&2 || rc=1
    fi
    if [ "$rc" = 0 ]; then
        echo APTO >&3
        exit 0
    fi
    echo 'NO APTO PREVIA' >&3
    exit 1
}
# Reservar la salida pública también si la señal llega con stdout redirigido.
exec 3>&1 >/dev/null 2>/dev/null
trap finalizar EXIT
trap 'exit 1' HUP INT TERM
comprobar "$@" || exit 1
