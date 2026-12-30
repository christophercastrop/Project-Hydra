#!/bin/bash
# Prueba del latido del backup (P36) sin Docker, sin Borg y sin red: `docker`,
# `borg` y `curl` falsos en el PATH registran cada llamada y fallan según el
# escenario.
#
# La propiedad que importa no es «el guion corre», es la que hace útil al dead
# man's switch: el ping de ÉXITO solo llega si el backup terminó bien; un fallo
# de cualquier etapa avisa a `<url>/fail` y NUNCA envía el ping de éxito; y un
# fallo al avisar no convierte un backup bueno en uno malo.
#
# Ejecutable a mano: bash scripts/backup-borg.tests.sh
set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SCRIPT="$SCRIPT_DIR/backup-borg.sh"
URL="https://uptime.example.invalid/api/v1/heartbeat/TOKEN-DE-PRUEBA"

TMP_ROOT="$(mktemp -d)"
trap 'rm -rf "$TMP_ROOT"' EXIT
MOCK_BIN="$TMP_ROOT/bin"
mkdir -p "$MOCK_BIN"

# Volumen /data de mentira, como el punto de montaje real del volumen
# caemanager-data: un documento publicado y el temporal de una escritura a medias
# (DiskFileStorageService escribe `<ruta>.tmp-<guid>` y luego hace rename).
TENANT_PRUEBA="0123456789abcdef0123456789abcdef"
PUNTO_MONTAJE="$TMP_ROOT/volumenes/caemanager-data/_data"
mkdir -p "$PUNTO_MONTAJE/documentos/$TENANT_PRUEBA"
echo pdf > "$PUNTO_MONTAJE/documentos/$TENANT_PRUEBA/a.pdf"
TEMPORAL_PRUEBA="0123456789abcdef0123456789abcdef.pdf.tmp-fedcba9876543210fedcba9876543210"
echo medio > "$PUNTO_MONTAJE/documentos/$TENANT_PRUEBA/$TEMPORAL_PRUEBA"
PUNTO_MONTAJE_SIN_DOCUMENTOS="$TMP_ROOT/volumenes/vacio/_data"
mkdir -p "$PUNTO_MONTAJE_SIN_DOCUMENTOS"
export PUNTO_MONTAJE

cat > "$MOCK_BIN/docker" <<'EOF'
#!/bin/bash
# docker exec caemanager-db pg_dump ...  /  docker cp <ranura de la app>:RUTA DEST
# docker inspect -f '<plantilla de /data>' <ranura>  /  docker volume inspect -f '{{ .Mountpoint }}' VOL
# ESC_CONTENEDORES_APP: qué contenedores de la app existen (por defecto, las dos ranuras).
# ESC_VOLUMEN: nombre del volumen montado en /data ("" = /data no es un volumen con nombre).
# ESC_PUNTO_MONTAJE: lo que devuelve `docker volume inspect` (por defecto, el volumen de mentira).
# ESC_TIPO_VOLUMEN: «driver número-de-opciones» del volumen (por defecto, `local 0`).
echo "docker $*" >> "${LOG_DOCKER:-/dev/null}"
if [ "$1" = "volume" ] && [ "$2" = "inspect" ]; then
  case "$4" in
    *Driver*) printf '%s\n' "${ESC_TIPO_VOLUMEN-local 0}" ;;
    *) printf '%s\n' "${ESC_PUNTO_MONTAJE-$PUNTO_MONTAJE}" ;;
  esac
  exit 0
fi
if [ "$1" = "inspect" ] && [ "$2" = "-f" ]; then
  printf '%s\n' "${ESC_VOLUMEN-caemanager-data}"
  exit 0
fi
if [ "$1" = "inspect" ]; then
  case " ${ESC_CONTENEDORES_APP-caemanager-app-azul caemanager-app-verde} " in *" $2 "*) exit 0 ;; *) exit 1 ;; esac
fi
if [ "$1" = "exec" ]; then
  if [ "$3" = psql ]; then
    echo "${ESC_SIN_PREVIA-t}"
    exit 0
  fi
  if flock -n -x "$FICHERO_CERROJO_DESPLIEGUE" true; then exit 1; fi
  [ "${ESC_DUMP_VACIO:-0}" = "1" ] || echo "contenido-del-dump"
  exit 0
fi
if [ "$1" = "cp" ]; then
  origen="$2"; destino="$3"
  case "$origen" in
    *dataprotection-keys)
      mkdir -p "$destino"
      [ "${ESC_SIN_CLAVES:-0}" = "1" ] || echo "<key id='x'/>" > "$destino/key-x.xml"
      ;;
    *documentos)
      mkdir -p "$destino"; echo pdf > "$destino/a.pdf"
      ;;
  esac
  exit 0
fi
exit 0
EOF
# `unshare` y `mount` falsos: el CI no corre como root. `unshare` registra sus
# opciones y ejecuta el programa de detrás de `--`; el bind de `mount` se imita
# copiando el origen en el destino (solo dentro del directorio de trabajo del
# guion: el origen no se toca) y el remount de solo lectura puede fallar a voluntad.
cat > "$MOCK_BIN/unshare" <<'EOF'
#!/bin/bash
echo "unshare $*" >> "$LOG_ORDEN"
while [ $# -gt 0 ] && [ "$1" != "--" ]; do shift; done
shift
exec "$@"
EOF
cat > "$MOCK_BIN/mount" <<'EOF'
#!/bin/bash
echo "mount $*" >> "$LOG_ORDEN"
if [ "$1" = "--bind" ]; then cp -a "$2"/. "$3"/; exit 0; fi
if [ "$1" = "-o" ] && [ "$2" = "remount,bind,ro" ] && [ "${ESC_RO_FALLA:-0}" = "1" ]; then exit 32; fi
exit 0
EOF
cat > "$MOCK_BIN/borg" <<'EOF'
#!/bin/bash
echo "borg $*" >> "$LOG_BORG"
echo "borg $1" >> "$LOG_ORDEN"
# `borg info --json` (comprobación de que el repositorio está cifrado, S-D-11):
# ESC_CIFRADO = modo de encriptación que devuelve (por defecto repokey-blake2;
# SINJSON = un JSON sin el bloque encryption); ESC_INFO_FALLA=1 = borg info falla.
if [ "$1" = "info" ]; then
  [ "${ESC_INFO_FALLA:-0}" = "1" ] && exit 2
  modo="${ESC_CIFRADO-repokey-blake2}"
  if [ "$modo" = "SINJSON" ]; then printf '{\n    "cache": {},\n    "repository": {"id": "x"}\n}\n'; exit 0; fi
  printf '{\n    "cache": {},\n    "encryption": {\n        "mode": "%s"\n    },\n    "repository": {\n        "id": "x"\n    }\n}\n' "$modo"
  exit 0
fi
# En `create`: umask, ruta y permisos del directorio de trabajo (S-D-12) y, con
# ESC_TERM_EN_BORG=1, un SIGTERM al guion mientras borg corre.
if [ "$1" = "create" ]; then
  echo "umask $(umask)" >> "$LOG_ORDEN"
  echo "dir-trabajo $PWD" >> "$LOG_ORDEN"
  echo "permisos-trabajo $(stat -c %a "$PWD" 2>/dev/null || stat -f %Lp "$PWD")" >> "$LOG_ORDEN"
  if [ "${ESC_TERM_EN_BORG:-0}" = "1" ]; then kill -TERM "$PPID"; fi
fi
# ESC_PROBAR_RO=1 (escenario con root real): ¿documentos/ es de solo lectura y
# está montado, visto desde el propio borg?
if [ "$1" = "create" ] && [ "${ESC_PROBAR_RO:-0}" = "1" ]; then
  if touch documentos/escritura-de-prueba 2>/dev/null; then echo "documentos-escribible" >> "$LOG_ORDEN"; else echo "documentos-solo-lectura" >> "$LOG_ORDEN"; fi
  awk -v d="$PWD/documentos" '$5 == d { print "montado-visto-desde-borg" }' /proc/self/mountinfo >> "$LOG_ORDEN"
fi
# En `create` el directorio de trabajo es lo que entra en el archivo: se copia para
# poder comprobar QUÉ entra (y con qué permisos), no solo que borg se llamó.
if [ "$1" = "create" ]; then rm -rf "$LOG_BORG.archivo"; mkdir -p "$LOG_BORG.archivo"; for a in "${@:2}"; do case "$a" in -*|::*|zstd) ;; *) [ -e "$a" ] && cp -a "$a" "$LOG_BORG.archivo/" ;; esac; done; fi
if [ "$1" = "create" ] && [ "${ESC_BORG_CREATE_FALLA:-0}" = "1" ]; then exit 2; fi
exit 0
EOF
cat > "$MOCK_BIN/curl" <<'EOF'
#!/bin/bash
echo "curl $*" >> "$LOG_CURL"
# `-K -`: la configuración (la URL) llega por stdin; se registra aparte para poder
# comprobar que NO viaja en los argumentos.
case " $* " in *" -K - "*) echo "cfg $(cat)" >> "$LOG_CURL" ;; esac
[ "${ESC_CURL_FALLA:-0}" = "1" ] && exit 22
exit 0
EOF
chmod +x "$MOCK_BIN"/*

FALLOS=0
PRUEBAS=0

# .env de producción de mentira, con un centinela reconocible: si aparece en un log o en
# argv, se filtró. El centinela se arma en ejecución para que este fichero no contenga
# nada que parezca una credencial (gitleaks).
SENTINELA="CENTINELA-ENV-$(printf '%s%s' abc123 xyz789)"
ENV_FALSO="$TMP_ROOT/env-falso"
printf 'POSTGRES_PASSWORD=%s\nSENTRY_DSN=https://%s@sentry.example.invalid/1\n' "$SENTINELA" "$SENTINELA" > "$ENV_FALSO"

# ejecutar NOMBRE [VAR=valor ...] -> deja $SALIDA, $CODIGO, $LOG_CURL, $LOG_BORG
ejecutar() {
  local nombre="$1"; shift
  export LOG_CURL="$TMP_ROOT/$nombre.curl" LOG_BORG="$TMP_ROOT/$nombre.borg" LOG_DOCKER="$TMP_ROOT/$nombre.docker" \
         LOG_ORDEN="$TMP_ROOT/$nombre.orden"
  : > "$LOG_CURL"; : > "$LOG_BORG"; : > "$LOG_DOCKER"; : > "$LOG_ORDEN"
  SALIDA=$(env ENV_PRODUCCION="$ENV_FALSO" FICHERO_CERROJO_DESPLIEGUE="$TMP_ROOT/cerrojo" \
      "$@" PATH="$MOCK_BIN:$PATH" BORG_REPO=repo-falso BORG_PASSPHRASE=x \
      bash "$SCRIPT" 2>&1)
  CODIGO=$?
}

comprobar() {   # comprobar "descripción" condición-en-bash
  PRUEBAS=$((PRUEBAS + 1))
  if eval "$2"; then
    echo "  ok   $1"
  else
    echo "  FALLO $1"
    FALLOS=$((FALLOS + 1))
  fi
}

llamadas_curl() { grep -c '^curl' "$LOG_CURL"; }

echo "== éxito con heartbeat: un solo ping, a la URL sin /fail"
ejecutar exito BETTERSTACK_HEARTBEAT_URL="$URL"
comprobar "termina con 0" '[ "$CODIGO" -eq 0 ]'
comprobar "un único curl" '[ "$(llamadas_curl)" -eq 1 ]'
comprobar "el curl va a la URL exacta (por stdin)" 'grep -q "^cfg url = \"$URL\"\$" "$LOG_CURL"'
comprobar "la URL NO viaja en los argumentos de curl (saldría en ps)" '[[ "$(grep "^curl" "$LOG_CURL")" != *"$URL"* ]]'
comprobar "no se avisó de fallo" '! grep -q "/fail" "$LOG_CURL"'

echo "== sin URL de heartbeat: cero llamadas de red"
ejecutar sinurl
comprobar "termina con 0" '[ "$CODIGO" -eq 0 ]'
comprobar "curl no se llamó" '[ "$(llamadas_curl)" -eq 0 ]'

echo "== dump vacío: falla, avisa /fail y NO manda el ping de éxito"
ejecutar previa BETTERSTACK_HEARTBEAT_URL="$URL" ESC_SIN_PREVIA=f
comprobar "una previa interrumpida impide el volcado y avisa" \
  '[ "$CODIGO" -ne 0 ] && grep -q "$URL/fail" "$LOG_CURL" && ! grep -q "pg_dump" "$LOG_DOCKER" && ! grep -q "^borg create" "$LOG_BORG"'
ejecutar dumpvacio BETTERSTACK_HEARTBEAT_URL="$URL" ESC_DUMP_VACIO=1
comprobar "termina distinto de 0" '[ "$CODIGO" -ne 0 ]'
comprobar "un único curl, el de /fail" '[ "$(llamadas_curl)" -eq 1 ] && grep -q "$URL/fail" "$LOG_CURL"'
comprobar "no llegó a borg create" '! grep -q "^borg create" "$LOG_BORG"'

echo "== ranuras de la app (P1-F2): lee de la que exista, aunque sea solo verde o la anterior"
ejecutar soloverde ESC_CONTENEDORES_APP="caemanager-app-verde"
comprobar "termina con 0" '[ "$CODIGO" -eq 0 ]'
comprobar "copia las claves de caemanager-app-verde y busca su volumen /data" \
  '[ "$(grep -c "^docker cp caemanager-app-verde:/data/dataprotection-keys " "$LOG_DOCKER")" -eq 1 ] && grep -q "^docker inspect -f .* caemanager-app-verde\$" "$LOG_DOCKER"'
ejecutar anterior ESC_CONTENEDORES_APP="caemanager-app"
comprobar "con el contenedor único anterior a P1-F2 también" \
  '[ "$CODIGO" -eq 0 ] && [ "$(grep -c "^docker cp caemanager-app:/data/dataprotection-keys " "$LOG_DOCKER")" -eq 1 ] && grep -q "^docker inspect -f .* caemanager-app\$" "$LOG_DOCKER"'
ejecutar sinapp BETTERSTACK_HEARTBEAT_URL="$URL" ESC_CONTENEDORES_APP=""
comprobar "sin ningún contenedor de la app: falla y avisa /fail" \
  '[ "$CODIGO" -ne 0 ] && grep -q "$URL/fail" "$LOG_CURL" && ! grep -q "^borg create" "$LOG_BORG"'

echo "== sin claves de Data Protection: falla y avisa /fail"
ejecutar sinclaves BETTERSTACK_HEARTBEAT_URL="$URL" ESC_SIN_CLAVES=1
comprobar "termina distinto de 0" '[ "$CODIGO" -ne 0 ]'
comprobar "solo el aviso /fail" '[ "$(llamadas_curl)" -eq 1 ] && grep -q "$URL/fail" "$LOG_CURL"'

echo "== borg create falla: falla y avisa /fail"
ejecutar borgroto BETTERSTACK_HEARTBEAT_URL="$URL" ESC_BORG_CREATE_FALLA=1
comprobar "termina distinto de 0" '[ "$CODIGO" -ne 0 ]'
comprobar "solo el aviso /fail" '[ "$(llamadas_curl)" -eq 1 ] && grep -q "$URL/fail" "$LOG_CURL"'
comprobar "no hubo prune tras el fallo" '! grep -q "^borg prune" "$LOG_BORG"'

echo "== fallo sin URL: no llama a la red aunque falle"
ejecutar fallosinurl ESC_DUMP_VACIO=1
comprobar "termina distinto de 0" '[ "$CODIGO" -ne 0 ]'
comprobar "curl no se llamó" '[ "$(llamadas_curl)" -eq 0 ]'

echo "== el ping falla tras un backup bueno: el backup sigue siendo bueno"
ejecutar pingroto BETTERSTACK_HEARTBEAT_URL="$URL" ESC_CURL_FALLA=1
comprobar "termina con 0" '[ "$CODIGO" -eq 0 ]'
comprobar "lo dice en la salida" 'grep -q "el ping a Better Stack falló" <<<"$SALIDA"'

echo "== URL con barra final: /fail sin barra doble"
ejecutar barra BETTERSTACK_HEARTBEAT_URL="$URL/" ESC_DUMP_VACIO=1
comprobar "el aviso va a .../TOKEN-DE-PRUEBA/fail" 'grep -q "TOKEN-DE-PRUEBA/fail" "$LOG_CURL" && ! grep -q "//fail" "$LOG_CURL"'


echo "== el .env de producción entra en el archivo, con 0600, y su contenido no sale por ningún lado"
ejecutar envok BETTERSTACK_HEARTBEAT_URL="$URL"
ARCH="$LOG_BORG.archivo"
comprobar "termina con 0" '[ "$CODIGO" -eq 0 ]'
comprobar "el archivo Borg lleva env-produccion, byte a byte igual al .env" '[ -f "$ARCH/env-produccion" ] && cmp -s "$ARCH/env-produccion" "$ENV_FALSO"'
comprobar "y sigue llevando dump, claves y documentos" '[ -s "$ARCH/CaeManager.dump" ] && [ -f "$ARCH/dataprotection-keys/key-x.xml" ] && [ -f "$ARCH/documentos/$TENANT_PRUEBA/a.pdf" ]'
comprobar "permisos 0600" '[ "$(stat -c %a "$ARCH/env-produccion" 2>/dev/null || stat -f %Lp "$ARCH/env-produccion")" = "600" ]'
# Negativas de secretos comparadas en Bash, sin `grep <<<`: si Bash no pudiera
# crear el fichero temporal del here-string, grep no correría y su 1 se leería
# como «no está» (revisión Codex de #2106, ronda 2).
comprobar "el contenido NO sale en la salida del guion" '[[ "$SALIDA" != *"$SENTINELA"* ]]'
comprobar "el contenido NO va en argv de borg" '! grep -q "$SENTINELA" "$LOG_BORG"'
comprobar "el contenido NO va en argv de curl ni en su configuración" '! grep -q "$SENTINELA" "$LOG_CURL"'
comprobar "el contenido NO va en argv de docker" '! grep -q "$SENTINELA" "$LOG_DOCKER"'
comprobar "la salida dice que se incluyó, sin mostrarlo" 'grep -q "env-produccion" <<<"$SALIDA"'

echo "== fallo tras copiar el .env: tampoco se filtra"
ejecutar envfalla BETTERSTACK_HEARTBEAT_URL="$URL" ESC_BORG_CREATE_FALLA=1
comprobar "termina distinto de 0" '[ "$CODIGO" -ne 0 ]'
comprobar "el contenido NO sale en la salida" '[[ "$SALIDA" != *"$SENTINELA"* ]]'
comprobar "ni en los logs de curl / borg / docker" '! grep -q "$SENTINELA" "$LOG_CURL" "$LOG_BORG" "$LOG_DOCKER"'

echo "== sin .env (ruta inexistente): la BD SE RESPALDA igualmente; el guion sale con error y avisa /fail"
ejecutar sinenv BETTERSTACK_HEARTBEAT_URL="$URL" ENV_PRODUCCION="$TMP_ROOT/no-existe"
comprobar "termina distinto de 0" '[ "$CODIGO" -ne 0 ]'
comprobar "dice qué falta y cómo salir" 'grep -q "no hay .env de producción" <<<"$SALIDA" && grep -q "BACKUP_SIN_ENV=1" <<<"$SALIDA"'
comprobar "se creó el archivo Borg" 'grep -q "^borg create" "$LOG_BORG"'
comprobar "el archivo lleva la BD, las claves y los documentos" '[ -s "$LOG_BORG.archivo/CaeManager.dump" ] && [ -f "$LOG_BORG.archivo/dataprotection-keys/key-x.xml" ] && [ -f "$LOG_BORG.archivo/documentos/$TENANT_PRUEBA/a.pdf" ]'
comprobar "y no lleva env-produccion" '[ ! -e "$LOG_BORG.archivo/env-produccion" ]'
comprobar "prune y compact también corrieron (la retención no se salta)" 'grep -q "^borg prune" "$LOG_BORG" && grep -q "^borg compact" "$LOG_BORG"'
comprobar "avisó /fail y no mandó el ping de éxito (un único curl)" '[ "$(llamadas_curl)" -eq 1 ] && grep -q "$URL/fail" "$LOG_CURL"'
comprobar "la salida dice que la BD quedó respaldada sin el .env" 'grep -q "BACKUP DE LA BD COMPLETADO" <<<"$SALIDA" && ! grep -q "^BACKUP COMPLETADO" <<<"$SALIDA"'

echo "== .env vacío: igual (archivo con la BD, exit != 0, /fail)"
: > "$TMP_ROOT/env-vacio"
ejecutar envvacio BETTERSTACK_HEARTBEAT_URL="$URL" ENV_PRODUCCION="$TMP_ROOT/env-vacio"
comprobar "termina distinto de 0" '[ "$CODIGO" -ne 0 ]'
comprobar "hay archivo con la BD" '[ -s "$LOG_BORG.archivo/CaeManager.dump" ]'
comprobar "solo el aviso /fail" '[ "$(llamadas_curl)" -eq 1 ] && grep -q "$URL/fail" "$LOG_CURL"'

echo "== sin .env y sin heartbeat configurado: sigue saliendo con error y con el archivo hecho"
ejecutar sinenv-sinurl ENV_PRODUCCION="$TMP_ROOT/no-existe"
comprobar "termina distinto de 0, con la BD respaldada, sin llamadas de red" '[ "$CODIGO" -ne 0 ] && [ -s "$LOG_BORG.archivo/CaeManager.dump" ] && [ "$(llamadas_curl)" -eq 0 ]'

echo "== .env que existe pero no se puede copiar (hallazgo de Codex): la BD se respalda igual"
# Un directorio pasa `-s` (tiene tamaño) y hace fallar `install` con cualquier usuario,
# root incluido: reproduce «existe pero no se puede leer» sin depender de permisos.
mkdir -p "$TMP_ROOT/env-directorio"
ejecutar envilegible BETTERSTACK_HEARTBEAT_URL="$URL" ENV_PRODUCCION="$TMP_ROOT/env-directorio"
comprobar "termina distinto de 0" '[ "$CODIGO" -ne 0 ]'
comprobar "dice que existe pero no se pudo copiar" 'grep -q "no se pudo copiar" <<<"$SALIDA"'
comprobar "se creó el archivo Borg con la BD" '[ -s "$LOG_BORG.archivo/CaeManager.dump" ] && [ ! -e "$LOG_BORG.archivo/env-produccion" ]'
comprobar "avisó /fail y no mandó el ping de éxito" '[ "$(llamadas_curl)" -eq 1 ] && grep -q "$URL/fail" "$LOG_CURL"'

echo "== BACKUP_SIN_ENV=1: se omite a sabiendas, con aviso"
ejecutar sinenv-explicito ENV_PRODUCCION="$TMP_ROOT/no-existe" BACKUP_SIN_ENV=1
comprobar "termina con 0" '[ "$CODIGO" -eq 0 ]'
comprobar "avisa de que el archivo NO lleva el .env" 'grep -q "NO incluye el .env" <<<"$SALIDA"'
comprobar "el archivo Borg no lleva env-produccion" '[ ! -e "$LOG_BORG.archivo/env-produccion" ]'

echo "== documentos/ se lee del punto de montaje del volumen, sin copia temporal en el host"
ejecutar encaliente BETTERSTACK_HEARTBEAT_URL="$URL"
ARCH="$LOG_BORG.archivo"
comprobar "termina con 0 y manda el ping de éxito" '[ "$CODIGO" -eq 0 ] && [ "$(llamadas_curl)" -eq 1 ] && ! grep -q "/fail" "$LOG_CURL"'
comprobar "ya NO hay docker cp de documentos/" '! grep -q "^docker cp .*:/data/documentos" "$LOG_DOCKER"'
comprobar "pregunta el punto de montaje del volumen de /data" 'grep -q "^docker volume inspect -f {{ .Mountpoint }} caemanager-data\$" "$LOG_DOCKER"'
comprobar "el montaje va en un espacio de nombres privado" 'grep -q "^unshare --mount --propagation private -- " "$LOG_ORDEN"'
comprobar "bind del documentos/ del volumen sobre el documentos/ del directorio de trabajo" \
  'grep -q "^mount --bind $PUNTO_MONTAJE/documentos .*/documentos\$" "$LOG_ORDEN"'
comprobar "bind, luego solo lectura, luego borg create (en ese orden)" \
  '[ "$(grep -E "^(mount|borg create)" "$LOG_ORDEN" | cut -d" " -f1-2 | tr "\n" "|")" = "mount --bind|mount -o|borg create|" ] && grep -q "^mount -o remount,bind,ro .*/documentos\$" "$LOG_ORDEN"'
comprobar "las rutas del archivo son las de siempre: documentos/<tenantId>/<fichero> en la raíz" \
  '[ -f "$ARCH/documentos/$TENANT_PRUEBA/a.pdf" ] && [ -s "$ARCH/CaeManager.dump" ] && [ -f "$ARCH/dataprotection-keys/key-x.xml" ]'
# El patrón se prueba por su efecto, no por su texto: se saca de los argumentos
# reales de borg create y se aplica (re: de Borg = expresión regular de Python
# con re.search; esta usa solo sintaxis común con ERE) a rutas como las del archivo.
PATRON=$(grep "^borg create" "$LOG_BORG" | sed -n 's/.* --exclude re:\([^ ]*\) .*/\1/p')
excluye() { grep -Eq -- "$PATRON" <<<"$1"; }
G="0123456789abcdef0123456789abcdef"; H="fedcba9876543210fedcba9876543210"
comprobar "borg create lleva un --exclude re:" '[ -n "$PATRON" ]'
comprobar "excluye el temporal de una escritura, con y sin extensión" \
  'excluye "documentos/$TENANT_PRUEBA/$G.pdf.tmp-$H" && excluye "documentos/$TENANT_PRUEBA/$G.tmp-$H"'
comprobar "NO excluye documentos legítimos, aunque su extensión empiece por .tmp-" \
  '! excluye "documentos/$TENANT_PRUEBA/$G.pdf" && ! excluye "documentos/$TENANT_PRUEBA/$G" && ! excluye "documentos/$TENANT_PRUEBA/$G.tmp-1" && ! excluye "documentos/$TENANT_PRUEBA/$G.tmp-$H.pdf"'
comprobar "NO excluye nada fuera de documentos/<tenant>/" \
  '! excluye "CaeManager.dump" && ! excluye "dataprotection-keys/key-$G.tmp-$H" && ! excluye "env-produccion" && ! excluye "documentos/$TENANT_PRUEBA" && ! excluye "documentos/$G.pdf.tmp-$H"'
comprobar "borg create recibe rutas relativas (no la ruta del volumen)" \
  'grep -q " CaeManager.dump dataprotection-keys documentos" <<<"$(grep "^borg create" "$LOG_BORG")" && ! grep -q "$PUNTO_MONTAJE" <<<"$(grep "^borg create" "$LOG_BORG")"'
comprobar "pregunta el driver y las opciones del volumen" 'grep -q "^docker volume inspect -f {{ .Driver }} {{ len .Options }} caemanager-data\$" "$LOG_DOCKER"'

echo "== volumen que no es local sin opciones (nfs, bind con driver_opts): falla antes de borg y avisa /fail"
ejecutar volumenremoto BETTERSTACK_HEARTBEAT_URL="$URL" ESC_TIPO_VOLUMEN="local 3"
comprobar "termina distinto de 0, avisa /fail y no llega a borg create" \
  '[ "$CODIGO" -ne 0 ] && grep -q "$URL/fail" "$LOG_CURL" && ! grep -q "^borg create" "$LOG_BORG"'

echo "== el volumen aún no tiene documentos/: archivo con documentos/ vacío, sin montaje"
ejecutar sindocumentos ESC_PUNTO_MONTAJE="$PUNTO_MONTAJE_SIN_DOCUMENTOS"
comprobar "termina con 0" '[ "$CODIGO" -eq 0 ]'
comprobar "no monta nada" '! grep -qE "^(unshare|mount)" "$LOG_ORDEN"'
comprobar "el archivo lleva un documentos/ vacío" '[ -d "$LOG_BORG.archivo/documentos" ] && [ -z "$(ls -A "$LOG_BORG.archivo/documentos")" ]'

echo "== /data no es un volumen con nombre: falla antes de borg y avisa /fail"
ejecutar sinvolumen BETTERSTACK_HEARTBEAT_URL="$URL" ESC_VOLUMEN=""
comprobar "termina distinto de 0, avisa /fail y no llega a borg create" \
  '[ "$CODIGO" -ne 0 ] && grep -q "$URL/fail" "$LOG_CURL" && ! grep -q "^borg create" "$LOG_BORG"'

echo "== punto de montaje inaccesible (cron sin root): falla antes de borg y avisa /fail"
ejecutar sinroot BETTERSTACK_HEARTBEAT_URL="$URL" ESC_PUNTO_MONTAJE="$TMP_ROOT/no-existe"
comprobar "termina distinto de 0, avisa /fail y no llega a borg create" \
  '[ "$CODIGO" -ne 0 ] && grep -q "$URL/fail" "$LOG_CURL" && ! grep -q "^borg create" "$LOG_BORG"'
comprobar "lo explica" 'grep -q "como root" <<<"$SALIDA"'

echo "== el remount de solo lectura falla: borg NO lee documentos/ con permiso de escritura"
ejecutar sinro BETTERSTACK_HEARTBEAT_URL="$URL" ESC_RO_FALLA=1
comprobar "termina distinto de 0, avisa /fail y no llega a borg create ni a prune" \
  '[ "$CODIGO" -ne 0 ] && grep -q "$URL/fail" "$LOG_CURL" && ! grep -q "^borg create" "$LOG_BORG" && ! grep -q "^borg prune" "$LOG_BORG"'

echo "== repositorio cifrado (S-D-11): borg info --json antes de volcar nada"
for modo in repokey-blake2 repokey keyfile-blake2; do
  ejecutar "cifrado-$modo" ESC_CIFRADO="$modo"
  comprobar "modo $modo: se comprueba con borg info --json y el backup sigue" \
    '[ "$CODIGO" -eq 0 ] && grep -q "^borg info --json\$" "$LOG_BORG" && grep -q "^borg create" "$LOG_BORG"'
done
for modo in none authenticated authenticated-blake2; do
  ejecutar "sincifrar-$modo" BETTERSTACK_HEARTBEAT_URL="$URL" ESC_CIFRADO="$modo"
  comprobar "modo $modo: aborta, avisa /fail y no vuelca ni crea archivo" \
    '[ "$CODIGO" -ne 0 ] && grep -q "$URL/fail" "$LOG_CURL" && ! grep -q "^docker exec" "$LOG_DOCKER" && ! grep -q "^borg create" "$LOG_BORG" && grep -q "NO está cifrado" <<<"$SALIDA"'
done
ejecutar infosinjson BETTERSTACK_HEARTBEAT_URL="$URL" ESC_CIFRADO=SINJSON
comprobar "salida de borg info sin el modo de encriptación: aborta (no se supone cifrado)" \
  '[ "$CODIGO" -ne 0 ] && grep -q "$URL/fail" "$LOG_CURL" && ! grep -q "^docker exec" "$LOG_DOCKER" && ! grep -q "^borg create" "$LOG_BORG" && grep -q "no se pudo leer la encriptación" <<<"$SALIDA"'
ejecutar infofalla BETTERSTACK_HEARTBEAT_URL="$URL" ESC_INFO_FALLA=1
comprobar "borg info falla (repo inaccesible, passphrase incorrecta): aborta y avisa /fail" \
  '[ "$CODIGO" -ne 0 ] && grep -q "$URL/fail" "$LOG_CURL" && ! grep -q "^docker exec" "$LOG_DOCKER" && ! grep -q "^borg create" "$LOG_BORG"'

echo "== registro con hora de inicio y fin de cada fase (S-D-10)"
ejecutar ventana
comprobar "termina con 0" '[ "$CODIGO" -eq 0 ]'
comprobar "cada fase deja su hora UTC" \
  '( for f in "inicio del volcado de la BD" "fin del volcado de la BD" "inicio de la copia de dataprotection-keys" "fin de la copia de dataprotection-keys" "inicio de borg create" "fin de borg create"; do grep -Eq "\[[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z\] $f" <<<"$SALIDA" || exit 1; done )'
comprobar "y un resumen de la ventana con el nombre del archivo" \
  'grep -Eq "VENTANA \(caemanager-[0-9T-]+\): BD volcada entre [0-9TZ:-]+ y [0-9TZ:-]+; claves copiadas desde [0-9TZ:-]+; documentos/ leídos entre [0-9TZ:-]+ y [0-9TZ:-]+\." <<<"$SALIDA"'

echo "== directorio de trabajo (S-D-12): umask 077, 0700, prefijo fijo y limpieza de restos"
TMP_BACKUP="$TMP_ROOT/tmpbackup"
mkdir -p "$TMP_BACKUP"
# Un resto de una ejecución muerta a la fuerza (PID inexistente), otro de una ejecución
# VIVA (el PID de esta prueba) y un directorio de otro prefijo que no es suyo.
RESTO_MUERTO="$TMP_BACKUP/caemanager-backup.2147483646.restoMuerto"
RESTO_VIVO="$TMP_BACKUP/caemanager-backup.$$.restoVivo"
OTRO_PREFIJO="$TMP_BACKUP/otro-prefijo.2147483646.x"
mkdir -p "$RESTO_MUERTO" "$RESTO_VIVO" "$OTRO_PREFIJO"
echo secreto > "$RESTO_MUERTO/CaeManager.dump"
ejecutar restos TMPDIR="$TMP_BACKUP"
comprobar "termina con 0" '[ "$CODIGO" -eq 0 ]'
comprobar "borra el resto de un PID que ya no vive, y avisa" \
  '[ ! -e "$RESTO_MUERTO" ] && grep -q "borrando el directorio de trabajo que dejó una ejecución anterior" <<<"$SALIDA"'
comprobar "respeta el de una ejecución viva" '[ -d "$RESTO_VIVO" ]'
comprobar "no toca directorios de otro prefijo" '[ -d "$OTRO_PREFIJO" ]'
comprobar "su propio directorio de trabajo se borra al terminar" '[ "$(ls -A "$TMP_BACKUP" | wc -l)" -eq 2 ]'
comprobar "borg create corre con umask 0077" 'grep -q "^umask 0077\$" "$LOG_ORDEN"'
comprobar "en un directorio caemanager-backup.<pid>.<aleatorio> de modo 0700" \
  'grep -Eq "^dir-trabajo $TMP_BACKUP/caemanager-backup\.[0-9]+\.[A-Za-z0-9]+\$" "$LOG_ORDEN" && grep -q "^permisos-trabajo 700\$" "$LOG_ORDEN"'

echo "== SIGTERM durante borg create: el trap borra el directorio de trabajo y avisa /fail"
ejecutar sigterm TMPDIR="$TMP_BACKUP" BETTERSTACK_HEARTBEAT_URL="$URL" ESC_TERM_EN_BORG=1
comprobar "termina con 143 (128 + SIGTERM)" '[ "$CODIGO" -eq 143 ]'
comprobar "avisa /fail y no manda el ping de éxito" '[ "$(llamadas_curl)" -eq 1 ] && grep -q "$URL/fail" "$LOG_CURL"'
comprobar "no deja su directorio de trabajo" '[ "$(ls -A "$TMP_BACKUP" | wc -l)" -eq 2 ]'
# Bash ya corre el trap de EXIT ante una señal con él armado, así que la prueba de
# arriba no distingue los manejadores explícitos: se fijan además por su texto.
comprobar "el guion atrapa INT, TERM y HUP con exit (para que corra el trap de EXIT)" \
  'grep -q "^trap .exit 130. INT\$" "$SCRIPT" && grep -q "^trap .exit 143. TERM\$" "$SCRIPT" && grep -q "^trap .exit 129. HUP\$" "$SCRIPT"'

echo "== con root real (CI de Linux): bind de solo lectura en un espacio de nombres privado, sin montaje colgado"
# Aquí `unshare` y `mount` son los de verdad (solo docker, borg y curl son falsos):
# es la única forma de probar el aislamiento que protege los documentos del
# `rm -rf` del directorio de trabajo. En CI (CI=true) no se puede omitir.
if [ "$(uname -s)" = "Linux" ] && command -v unshare >/dev/null 2>&1 && sudo -n true 2>/dev/null; then
  MOCK_BIN_ROOT="$TMP_ROOT/bin-root"
  mkdir -p "$MOCK_BIN_ROOT"
  cp "$MOCK_BIN/docker" "$MOCK_BIN/borg" "$MOCK_BIN/curl" "$MOCK_BIN_ROOT/"
  export LOG_CURL="$TMP_ROOT/root.curl" LOG_BORG="$TMP_ROOT/root.borg" LOG_DOCKER="$TMP_ROOT/root.docker" LOG_ORDEN="$TMP_ROOT/root.orden"
  : > "$LOG_CURL"; : > "$LOG_BORG"; : > "$LOG_DOCKER"; : > "$LOG_ORDEN"
  SALIDA=$(sudo -n env PATH="$MOCK_BIN_ROOT:$PATH" ENV_PRODUCCION="$ENV_FALSO" BORG_REPO=repo-falso BORG_PASSPHRASE=x \
      FICHERO_CERROJO_DESPLIEGUE="$TMP_ROOT/cerrojo" \
      LOG_CURL="$LOG_CURL" LOG_BORG="$LOG_BORG" LOG_DOCKER="$LOG_DOCKER" LOG_ORDEN="$LOG_ORDEN" \
      PUNTO_MONTAJE="$PUNTO_MONTAJE" ESC_PROBAR_RO=1 bash "$SCRIPT" 2>&1)
  CODIGO=$?
  sudo -n chown -R "$(id -u):$(id -g)" "$TMP_ROOT"
  comprobar "termina con 0" '[ "$CODIGO" -eq 0 ]'
  comprobar "borg ve documentos/ montado y de solo lectura" \
    'grep -q "^montado-visto-desde-borg\$" "$LOG_ORDEN" && grep -q "^documentos-solo-lectura\$" "$LOG_ORDEN" && ! grep -q "^documentos-escribible" "$LOG_ORDEN"'
  comprobar "el archivo lleva documentos/<tenantId>/a.pdf leído a través del bind" '[ -f "$LOG_BORG.archivo/documentos/$TENANT_PRUEBA/a.pdf" ]'
  # Cualquier punto de montaje terminado en /documentos, sin suponer dónde cae el
  # mktemp del guion (TMPDIR): en un runner de CI no hay otro.
  montajes_colgados() { awk '$5 ~ /\/documentos$/ { print $5 }' /proc/self/mountinfo; }
  comprobar "al terminar no queda ningún montaje sobre un documentos/ temporal" '[ -z "$(montajes_colgados)" ]'
  comprobar "los documentos del volumen siguen intactos y sin escrituras" \
    '[ -f "$PUNTO_MONTAJE/documentos/$TENANT_PRUEBA/a.pdf" ] && [ -f "$PUNTO_MONTAJE/documentos/$TENANT_PRUEBA/$TEMPORAL_PRUEBA" ] && [ ! -e "$PUNTO_MONTAJE/documentos/escritura-de-prueba" ]'
elif [ "${CI:-}" = "true" ]; then
  comprobar "en CI hace falta Linux con unshare y sudo sin contraseña para esta prueba" 'false'
else
  echo "  omitido: hace falta Linux con unshare y sudo sin contraseña (en CI no se omite)"
fi
echo ""
echo "$PRUEBAS comprobaciones, $FALLOS fallo(s)"
[ "$FALLOS" -eq 0 ]
