#!/bin/bash
# Vuelta atrás de un entorno a una imagen caemanager:<sha> ya presente en el
# VPS, sin reconstruir nada (P1-F1).
#
# Uso (en el VPS, como root):
#   bash /opt/talveg/deploy/volver-atras.sh <staging|produccion> <sha|anterior>
#
# `anterior` es la imagen que servía en ese entorno justo antes de que se
# desplegara la que está en marcha, según el historial en el que ci-deploy.sh
# registra cada despliegue sano y este guion cada vuelta atrás sana
# (deploy/imagenes-retenidas.sh). Con un SHA explícito se vuelve a esa
# imagen, que tiene que estar cargada en Docker: este guion nunca construye,
# nunca descarga y nunca hace checkout de /opt/talveg (el checkout traería con
# él un ci-deploy.sh viejo, que es el comando forzado de la clave SSH).
#
# Orden, y en cada paso se detiene con un mensaje y código distinto de 0:
#   1. Cerrojo de despliegue (el mismo que ci-deploy.sh): nunca a la vez que un
#      despliegue ni que otra vuelta atrás. Si el destino ya sirve y /salud
#      responde, recarga Caddy, retira lo que un relevo fallido dejó vivo sin
#      guarda de correo (relevo-app.sh retirar-sin-guarda), anota la vuelta si
#      el historial no la refleja y termina.
#   2. La imagen existe y su etiqueta OCI de revisión es ese SHA.
#   3. GUARDA DE CORREO: la misma comprobación que hará el relevo
#      (relevo-app.sh comprobar-guarda), antes del paso 4 porque ese paso puede
#      reescribir __EFMigrationsHistory. Una imagen de destino anterior a la
#      guarda (sin la etiqueta es.talveg.guarda-correo) ignoraría el modo: en
#      staging se detiene, y en producción solo sigue si el modo efectivo es
#      Abierto. Este guion no decide esa regla, la decide el relevo.
#   4. ESQUEMA: la lista de migraciones de EF de la imagen (etiqueta
#      es.talveg.migraciones-ef, ver listar-migraciones-ef.sh) tiene que ser
#      exactamente la de `__EFMigrationsHistory`. Si la base tiene migraciones
#      que la imagen no conoce, volver exigiría deshacer esquema, y este guion
#      NUNCA hace un downgrade: se detiene. Si la imagen trae migraciones que la
#      base no tiene, arrancarla aplicaría esquema nuevo: eso es un despliegue,
#      no una vuelta atrás, y también se detiene. Una imagen sin la etiqueta
#      (construida antes de P1-F1) no se puede comprobar: se detiene. Única
#      excepción: base en la línea base compactada e imagen anterior a la
#      compactación (P1-M3), mismo esquema; se le devuelve su historial y sigue.
#   5. Relevo sin corte (deploy/relevo-app.sh desplegar, P1-F2), igual que
#      ci-deploy.sh: <sha> arranca en la ranura libre, Caddy conmuta cuando está
#      sana y la ranura que servía drena. Si no llega a sana, sigue sirviendo la
#      de antes.
#   6. SALUD: la ranura activa corre caemanager:<sha> y su /salud responde. Solo
#      entonces se da por buena y se anota en el historial (si no se puede
#      anotar, avisa y sale con 0). Si no, sale con 1 y lo dice.
#
# La vuelta atrás usa los docker-compose.*.yml del checkout ACTUAL (el de la
# versión de la que se vuelve), no los del commit de destino.
#
# Variables para los tests (deploy/volver-atras.tests.sh), con sus valores
# reales por defecto: RAIZ_DESPLIEGUE, VOLVER_ATRAS_INTENTOS_SALUD,
# VOLVER_ATRAS_ESPERA_SALUD, RELEVO_APP (el guion del relevo), y las de
# imagenes-retenidas.sh.

set -euo pipefail

DIR_VOLVER_ATRAS="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=deploy/imagenes-retenidas.sh
source "$DIR_VOLVER_ATRAS/imagenes-retenidas.sh"

RAIZ_DESPLIEGUE="${RAIZ_DESPLIEGUE:-/opt/talveg}"
VOLVER_ATRAS_INTENTOS_SALUD="${VOLVER_ATRAS_INTENTOS_SALUD:-12}"
VOLVER_ATRAS_ESPERA_SALUD="${VOLVER_ATRAS_ESPERA_SALUD:-5}"
RELEVO_APP="${RELEVO_APP:-$DIR_VOLVER_ATRAS/relevo-app.sh}"
ETIQUETA_MIGRACIONES="es.talveg.migraciones-ef"
ETIQUETA_REVISION="org.opencontainers.image.revision"

detener() { echo "VUELTA ATRÁS DETENIDA: $*" >&2; exit 1; }

# Ranura activa del entorno (P1-F2): la que Caddy tiene primera en su fichero
# de ranuras. Vacío si no hay ninguna.
contenedor_app() { bash "$RELEVO_APP" activa "$1" 2>/dev/null || true; }
contenedor_db() { [ "$1" = "staging" ] && echo caemanager-staging-db || echo caemanager-db; }

# SHA de la imagen que corre ahora el contenedor app del entorno (vacío si no
# hay contenedor o no es una caemanager:<sha>).
sha_en_marcha() {
    local imagen
    imagen="$(docker inspect "$(contenedor_app "$1")" --format '{{.Config.Image}}' 2>/dev/null || true)"
    case "$imagen" in
        "${REPOSITORIO_IMAGEN_DESPLIEGUE}":*) echo "${imagen#"${REPOSITORIO_IMAGEN_DESPLIEGUE}":}" ;;
    esac
}

# P1-M3: la compactación de migraciones sustituye en __EFMigrationsHistory las
# 185 migraciones previas por la fila de la línea base (lo hace el migrador,
# TransicionLineaBaseCompactada). El esquema es idéntico, así que volver a una
# imagen anterior a la compactación solo exige devolverle su historial: sin
# esto, la comparación de abajo se detendría por «migraciones que la imagen no
# conoce». Se reconoce la imagen por la huella de su inventario (sha256 de los
# 185 ids ordenados por bytes y unidos con \n, en UTF-8), la misma que fija
# TransicionLineaBaseCompactadaTests; cualquier otro inventario sigue el camino
# normal. Si la vuelta atrás no llega a sano, el siguiente despliegue hacia
# delante vuelve a transicionar el historial él solo.
ID_LINEA_BASE_COMPACTADA="20260926160042_LineaBaseCompactada"
HUELLA_HISTORIA_PREVIA="d2383fbbee1cd2d634a893be56cf7027ddcfb1c1391675758a784937213164c8"

# Reescribe __EFMigrationsHistory de la línea base a los ids de la imagen, en una
# transacción, con el mismo cerrojo consultivo que el migrador y solo si la
# base sigue exactamente en la línea base. client_encoding UTF8 explícito: un
# id lleva «ñ» y tiene que llegar byte a byte.
restaurar_historia_previa() {
    local entorno="$1" ids="$2" id valores=""
    while IFS= read -r id; do
        [ -n "$valores" ] && valores+=$',\n'
        valores+="    ('${id//\'/\'\'}', 'restaurada-volver-atras')"
    done <<< "$ids"
    if ! docker exec -i "$(contenedor_db "$entorno")" psql -U postgres -d caemanager -v ON_ERROR_STOP=1 -q <<SQL
SET client_encoding = 'UTF8';
BEGIN;
SELECT pg_advisory_xact_lock(hashtextextended('transicion_linea_base_compactada', 0));
LOCK TABLE "__EFMigrationsHistory" IN ACCESS EXCLUSIVE MODE;
DO \$\$
BEGIN
    IF (SELECT array_agg("MigrationId") FROM "__EFMigrationsHistory") IS DISTINCT FROM ARRAY['$ID_LINEA_BASE_COMPACTADA']::varchar[] THEN
        RAISE EXCEPTION 'P1-M3: __EFMigrationsHistory ya no es solo la línea base compactada; no se toca.';
    END IF;
END
\$\$;
DELETE FROM "__EFMigrationsHistory";
INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion") VALUES
$valores;
COMMIT;
SQL
    then
        echo "No se pudo restaurar el historial previo en $(contenedor_db "$entorno"); la transacción no dejó nada a medias." >&2
        return 1
    fi
}

# Compara el inventario de migraciones de la imagen con la base. Devuelve 0
# solo si coinciden exactamente; si no, explica la diferencia y devuelve 1.
comprobar_esquema() {
    local entorno="$1" sha="$2" en_imagen en_base sobran faltan
    en_imagen="$(docker image inspect "${REPOSITORIO_IMAGEN_DESPLIEGUE}:${sha}" \
        --format "{{index .Config.Labels \"$ETIQUETA_MIGRACIONES\"}}" 2>/dev/null || true)"
    # Una etiqueta ausente no da vacío: la plantilla de Go imprime «<no value>».
    [ "$en_imagen" = "<no value>" ] && en_imagen=""
    en_imagen="$(printf '%s' "$en_imagen" | tr ',' '\n' | sed '/^$/d' | LC_ALL=C sort -u)"
    if [ -z "$en_imagen" ]; then
        echo "La imagen ${REPOSITORIO_IMAGEN_DESPLIEGUE}:${sha} no lleva la etiqueta $ETIQUETA_MIGRACIONES (se construyó antes de P1-F1): no se puede comprobar su esquema." >&2
        return 1
    fi
    if ! en_base="$(docker exec "$(contenedor_db "$entorno")" psql -U postgres -d caemanager -v ON_ERROR_STOP=1 -tAc \
            'SELECT "MigrationId" FROM "__EFMigrationsHistory"')"; then
        echo "No se pudo leer __EFMigrationsHistory de $(contenedor_db "$entorno")." >&2
        return 1
    fi
    en_base="$(printf '%s\n' "$en_base" | tr -d '\r' | sed '/^$/d' | LC_ALL=C sort -u)"
    if [ "$en_base" = "$ID_LINEA_BASE_COMPACTADA" ] \
        && [ "$(printf '%s' "$en_imagen" | sha256sum | cut -d' ' -f1)" = "$HUELLA_HISTORIA_PREVIA" ]; then
        echo "La base de $entorno está en la línea base compactada y ${sha} es anterior a la compactación (P1-M3): el esquema es el mismo; se le devuelve su historial de $(printf '%s\n' "$en_imagen" | wc -l) migraciones."
        restaurar_historia_previa "$entorno" "$en_imagen" || return 1
        HISTORIA_RESTAURADA=1
        if ! en_base="$(docker exec "$(contenedor_db "$entorno")" psql -U postgres -d caemanager -v ON_ERROR_STOP=1 -tAc \
                'SELECT "MigrationId" FROM "__EFMigrationsHistory"')"; then
            echo "No se pudo releer __EFMigrationsHistory de $(contenedor_db "$entorno") tras restaurarlo." >&2
            return 1
        fi
        en_base="$(printf '%s\n' "$en_base" | tr -d '\r' | sed '/^$/d' | LC_ALL=C sort -u)"
    fi
    if [ -z "$en_base" ]; then
        echo "__EFMigrationsHistory de $(contenedor_db "$entorno") está vacía: no hay esquema con que comparar." >&2
        return 1
    fi

    sobran="$(LC_ALL=C comm -23 <(printf '%s\n' "$en_base") <(printf '%s\n' "$en_imagen"))"
    faltan="$(LC_ALL=C comm -13 <(printf '%s\n' "$en_base") <(printf '%s\n' "$en_imagen"))"
    if [ -n "$sobran" ]; then
        echo "La base de $entorno tiene migraciones que ${sha} no conoce:" >&2
        printf '  %s\n' $sobran >&2
        echo "Volver a esa imagen exigiría deshacer esquema, y este guion nunca hace un downgrade." >&2
        echo "Opciones: desplegar hacia delante un arreglo, o restaurar la base desde Borg (runbook de despliegue)." >&2
        return 1
    fi
    if [ -n "$faltan" ]; then
        echo "${sha} trae migraciones que la base de $entorno no tiene:" >&2
        printf '  %s\n' $faltan >&2
        echo "Arrancarla aplicaría esquema nuevo: eso es un despliegue, no una vuelta atrás." >&2
        return 1
    fi
    echo "Esquema compatible: la base de $entorno y ${sha} tienen las mismas $(printf '%s\n' "$en_base" | wc -l) migraciones."
}

# El contenedor app corre caemanager:<sha> y /salud responde. Reintenta
# VOLVER_ATRAS_INTENTOS_SALUD veces, VOLVER_ATRAS_ESPERA_SALUD s entre intentos.
comprobar_salud() {
    local entorno="$1" sha="$2" contenedor imagen intento
    contenedor="$(contenedor_app "$entorno")"
    imagen="$(docker inspect "$contenedor" --format '{{.Config.Image}}' 2>/dev/null || true)"
    if [ "$imagen" != "${REPOSITORIO_IMAGEN_DESPLIEGUE}:${sha}" ]; then
        echo "$contenedor corre '${imagen:-<ninguna>}', no ${REPOSITORIO_IMAGEN_DESPLIEGUE}:${sha}." >&2
        return 1
    fi
    for (( intento = 1; intento <= VOLVER_ATRAS_INTENTOS_SALUD; intento++ )); do
        if docker exec "$contenedor" curl -fsS --max-time 5 http://localhost:8080/salud > /dev/null; then
            echo "/salud de $contenedor responde (intento $intento)."
            return 0
        fi
        [ "$intento" -lt "$VOLVER_ATRAS_INTENTOS_SALUD" ] && sleep "$VOLVER_ATRAS_ESPERA_SALUD"
    done
    echo "/salud de $contenedor no respondió tras $VOLVER_ATRAS_INTENTOS_SALUD intentos." >&2
    return 1
}

# Anota la vuelta atrás en el historial. Un fallo al escribir solo avisa: la
# vuelta atrás ya ha funcionado.
anotar_vuelta_o_avisar() {
    anotar_vuelta "$@" \
        || echo "::warning::no se pudo anotar en el historial de $1 la vuelta a $2: «volver-atras.sh $1 anterior» no la tendrá en cuenta; la próxima vez, indica el SHA de destino explícitamente." >&2
}

main_volver_atras() {
    local entorno="${1:-}" destino="${2:-}" actual sha revision
    if ! es_entorno "$entorno" || [ -z "$destino" ] || [ $# -ne 2 ]; then
        echo "uso: volver-atras.sh <staging|produccion> <sha|anterior>" >&2
        exit 2
    fi

    exec 9>"$RAIZ_DESPLIEGUE/deploy/.ci-deploy.lock"
    flock -w 600 9 || detener "no se obtuvo el cerrojo de despliegue en 10 min: hay un despliegue o una vuelta atrás en marcha."

    actual="$(sha_en_marcha "$entorno")"
    echo "$entorno corre ahora: ${actual:-<desconocido>}"

    if [ "$destino" = "anterior" ]; then
        [ -n "$actual" ] || detener "no se sabe qué imagen corre $entorno: indica el SHA de destino explícitamente."
        sha="$(imagen_anterior "$entorno" "$actual")" || detener "no hay imagen anterior en el historial."
    else
        sha="$destino"
    fi
    es_sha "$sha" || detener "SHA no válido: '$sha' (se esperan 40 caracteres hexadecimales)."
    if [ "$sha" = "$actual" ]; then
        # `.Config.Image` también existe en un contenedor parado o insano (p. ej.
        # tras una vuelta atrás anterior que no llegó a sano): coincidir con el
        # destino no basta, tiene que responder /salud (hallazgo de Codex).
        comprobar_salud "$entorno" "$sha" \
            || detener "$entorno está configurado con ${sha} pero no está sano: no hay imagen distinta a la que volver con esta orden. Revisa los logs y decide a mano."
        # El fichero de ranuras dice que ${sha} es la activa, pero un relevo
        # interrumpido entre escribirlo y recargar Caddy dejaría a Caddy
        # sirviendo otra (hallazgo de Codex): se recarga antes de decir «nada
        # que hacer».
        bash "$RELEVO_APP" recargar "$entorno" < /dev/null \
            || detener "no se pudo recargar Caddy con las ranuras de $entorno: revisa 'docker logs caemanager-caddy'."
        # El relevo que dejó aquí esta imagen pudo acabar en error con otra viva
        # que ignora la guarda de correo: esa no se da por buena aunque /salud responda.
        bash "$RELEVO_APP" retirar-sin-guarda "$entorno" "$sha" < /dev/null \
            || detener "$entorno corre ${sha}, pero no se da por bueno: hay en marcha una imagen que ignora la guarda de correo y puede enviar. El error de arriba dice cuál."
        # Si una vuelta atrás conmutó pero no llegó a anotarse (p. ej. porque
        # /salud aún no respondía), se anota ahora, sin origen: ya no se conoce.
        [ "$(ultima_en_servicio "$entorno")" = "$sha" ] || anotar_vuelta_o_avisar "$entorno" "$sha"
        echo "$entorno ya corre ${REPOSITORIO_IMAGEN_DESPLIEGUE}:${sha} y /salud responde: nada que hacer."
        exit 0
    fi
    echo "Destino: ${REPOSITORIO_IMAGEN_DESPLIEGUE}:${sha}"

    revision="$(docker image inspect "${REPOSITORIO_IMAGEN_DESPLIEGUE}:${sha}" \
        --format "{{index .Config.Labels \"$ETIQUETA_REVISION\"}}" 2>/dev/null)" \
        || detener "${REPOSITORIO_IMAGEN_DESPLIEGUE}:${sha} no está en el VPS (¿retirada por la retención?). Este guion no reconstruye."
    [ "$revision" = "$sha" ] || detener "${REPOSITORIO_IMAGEN_DESPLIEGUE}:${sha} declara la revisión '$revision'."

    bash "$RELEVO_APP" comprobar-guarda "$entorno" "$sha" < /dev/null \
        || detener "la guarda de correo no admite arrancar ${sha}: no se ha restaurado el historial de migraciones ni se ha arrancado nada."

    comprobar_esquema "$entorno" "$sha" || detener "el esquema no admite volver a ${sha}."

    if ! bash "$RELEVO_APP" desplegar "$entorno" "$sha" < /dev/null; then
        [ -z "${HISTORIA_RESTAURADA:-}" ] || echo "Aviso P1-M3: __EFMigrationsHistory ya tiene de nuevo las 185 migraciones previas a la compactación; una ranura que ya estaba sirviendo no las lee, y el siguiente despliegue hacia delante vuelve a transicionarlo solo." >&2
        detener "el relevo de $entorno a ${sha} no terminó bien: sigue sirviendo la ranura de antes, salvo que el error de arriba diga que ya conmutó (en ese caso no queda anotado en el historial: la próxima vuelta atrás tiene que indicar el SHA de destino, no «anterior»). Revisa los logs y decide a mano."
    fi

    comprobar_salud "$entorno" "$sha" \
        || detener "$entorno arrancó ${sha} pero no está sano: no se da por buena ni se anota en el historial. Si se recupera, repite esta orden con el SHA para que quede anotada; si no, la próxima vuelta atrás tiene que indicar el SHA de destino, no «anterior»."

    anotar_vuelta_o_avisar "$entorno" "$sha" "$actual"

    echo "VUELTA ATRÁS COMPLETADA: $entorno corre ${REPOSITORIO_IMAGEN_DESPLIEGUE}:${sha} y /salud responde."
}

if [ "${BASH_SOURCE[0]}" = "$0" ]; then
    main_volver_atras "$@"
fi
