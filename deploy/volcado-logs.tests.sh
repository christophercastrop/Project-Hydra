#!/bin/bash
# Tests de deploy/volcado-logs.sh y del camino de fallo de deploy/ci-deploy.sh
# (informar_relevo_fallido): cuando un despliegue o relevo falla, ninguna línea
# de `docker logs` llega a la salida que acaba en el log PÚBLICO del run de
# deploy.yml; los logs quedan en un fichero 0600 del VPS y la salida da solo la
# ruta y el estado de los contenedores. Decisión del 2026-12-06, condición c de
# la cabecera de deploy.yml.
#
# `docker` es un doble en el PATH (el volcado corre como proceso aparte, así
# que una función de bash no lo alcanzaría). Cada `docker logs` emite una línea
# centinela por stdout y otra por stderr: ninguna puede aparecer en la salida.
# Al final, mutaciones sobre COPIAS de los guiones: cada una tiene que hacer
# fallar su caso. Corre en CI sin VPS ni Docker.

set -uo pipefail

AQUI="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT
mkdir -p "$TMP/bin"

cat > "$TMP/bin/docker" <<'EOF'
#!/bin/bash
echo "docker $*" >> "$LOG_DOCKER"
case "$1" in
  logs) echo "LINEA_DE_LOG_CENTINELA ${*: -1} /restablecer?token=SECRETO_CENTINELA"
        echo "ERROR_DE_LOG_CENTINELA ${*: -1}" >&2 ;;
  compose)
    case "$*" in
      *" ps -a --format {{.Name}}") printf 'caemanager-db\ncaemanager-migrador\ncaemanager-caddy\n' ;;
      *" ps -a --format table "*) printf 'NAME\tSTATE\tSTATUS\ncaemanager-db\trunning\tUp 3 hours (healthy)\n' ;;
      *) echo "ps inesperado: $*" >&2; exit 1 ;;
    esac ;;
esac
exit 0
EOF
chmod +x "$TMP/bin/docker"
export PATH="$TMP/bin:$PATH" LOG_DOCKER="$TMP/docker.log"

fallos=0
comprobar() {
  local caso=$1 esperado=$2 obtenido=$3
  if [ "$esperado" = "$obtenido" ]; then
    echo "  ok   $caso"
  else
    echo "  FALLO $caso"
    echo "        esperado: $esperado"
    echo "        obtenido: $obtenido"
    fallos=$((fallos + 1))
  fi
}
centinelas() { printf '%s\n' "$1" | grep -c 'CENTINELA'; }
volcados() { find "$1" -maxdepth 1 -type f -name '*.log' 2>/dev/null | LC_ALL=C sort; }

GUION_VOLCADO="${VOLCADO_GUION_PRUEBA:-$AQUI/volcado-logs.sh}"
FUENTE_CI_DEPLOY="${CI_DEPLOY_PRUEBA:-$AQUI/ci-deploy.sh}"

echo "volcado-logs.sh: el volcado va a un fichero 0600 y la salida solo da la ruta"
D="$TMP/v1/var/log/talveg/despliegues"
: > "$LOG_DOCKER"
salida="$(DIR_VOLCADOS="$D" bash "$GUION_VOLCADO" produccion-0123456 caemanager-app-verde caemanager-db 2>&1)"; codigo=$?
f="$(volcados "$D" | head -1)"
comprobar "sale con 0" 0 "$codigo"
comprobar "crea un fichero con fecha y etiqueta en el nombre" si \
  "$([[ "$(basename "$f")" =~ ^[0-9]{8}T[0-9]{6}Z-produccion-0123456-.{6}\.log$ ]] && echo si || echo "no: ${f:-<ninguno>}")"
comprobar "el fichero es 0600" 600 "$(stat -c '%a' "$f" 2>/dev/null || echo '<sin fichero>')"
comprobar "el directorio es 0700, también el padre que no existía" "700 700" \
  "$(stat -c '%a' "$D" 2>/dev/null) $(stat -c '%a' "$(dirname "$D")" 2>/dev/null)"
comprobar "el fichero lleva stdout y stderr de cada contenedor" "2 2" \
  "$(grep -c '^LINEA_DE_LOG_CENTINELA' "$f" 2>/dev/null) $(grep -c '^ERROR_DE_LOG_CENTINELA' "$f" 2>/dev/null)"
comprobar "con --tail 300 por contenedor" 2 "$(grep -c '^docker logs --tail 300 caemanager-' "$LOG_DOCKER")"
comprobar "ninguna línea de los logs sale por la salida" 0 "$(centinelas "$salida")"
comprobar "la salida da la ruta y cómo leerla" si \
  "$(case "$salida" in *"$f (permisos 0600). Para leerlos: ssh al VPS y less $f"*) echo si ;; *) echo "no: $salida" ;; esac)"

echo "volcado-logs.sh: directorio existente con permisos abiertos"
D2="$TMP/v2"; mkdir -p "$D2"; chmod 755 "$D2"
salida="$(DIR_VOLCADOS="$D2" bash "$GUION_VOLCADO" staging-abc x 2>&1)"
comprobar "lo deja en 0700" 700 "$(stat -c '%a' "$D2")"
comprobar "y el fichero en 0600" 600 "$(stat -c '%a' "$(volcados "$D2" | head -1)" 2>/dev/null || echo '<sin fichero>')"

echo "volcado-logs.sh: la etiqueta no puede salir del directorio"
D3="$TMP/v3"
salida="$(DIR_VOLCADOS="$D3" bash "$GUION_VOLCADO" '../../fuera x' c 2>&1)"
comprobar "el fichero queda dentro, con la etiqueta saneada" "1 0" \
  "$(volcados "$D3" | grep -c '/[0-9]*T[0-9]*Z-.._.._fuera_x-......\.log$') $(find "$TMP" -maxdepth 1 -name '*fuera*' | wc -l)"

echo "volcado-logs.sh: sin poder crear el fichero, no vuelca nada y lo dice"
ln -s "$TMP/v2" "$TMP/enlace"
salida="$(DIR_VOLCADOS="$TMP/enlace" bash "$GUION_VOLCADO" e c 2>&1)"; codigo=$?
comprobar "rechaza un enlace simbólico como directorio" "0 0 si" \
  "$codigo $(centinelas "$salida") $(case "$salida" in *"No se pudo crear el fichero de volcado"*) echo si ;; *) echo "no: $salida" ;; esac)"
: > "$TMP/es-un-fichero"
salida="$(DIR_VOLCADOS="$TMP/es-un-fichero/sub" bash "$GUION_VOLCADO" e c 2>&1)"; codigo=$?
comprobar "directorio imposible: sale con 0, sin centinelas y avisando" "0 0 si" \
  "$codigo $(centinelas "$salida") $(case "$salida" in *"No se pudo crear el fichero de volcado"*) echo si ;; *) echo "no: $salida" ;; esac)"

echo "volcado-logs.sh: rotación acotada al directorio"
D4="$TMP/v4"; mkdir -p "$D4/sub"
for i in 01 02 03 04 05; do : > "$D4/2026010${i:1}T000000Z-viejo-$i.log"; done
: > "$D4/otro-fichero.log"; : > "$D4/sub/20250101T000000Z-sub-xx.log"
: > "$TMP/objetivo-del-enlace.log"; ln -s "$TMP/objetivo-del-enlace.log" "$D4/20240101T000000Z-enlace-xx.log"
DIR_VOLCADOS="$D4" VOLCADOS_RETENIDOS=3 bash "$GUION_VOLCADO" nuevo c > /dev/null 2>&1
comprobar "conserva los 3 más recientes, el nuevo incluido" \
  "20260104T000000Z-viejo-04.log 20260105T000000Z-viejo-05.log nuevo" \
  "$(find "$D4" -maxdepth 1 -type f -name '2*Z-*.log' -printf '%f\n' | LC_ALL=C sort | sed 's/^[0-9]*T[0-9]*Z-nuevo-.*/nuevo/' | tr '\n' ' ' | sed 's/ $//')"
comprobar "no toca otros nombres, subdirectorios ni enlaces" "si si si si" \
  "$([ -f "$D4/otro-fichero.log" ] && echo si || echo no) $([ -f "$D4/sub/20250101T000000Z-sub-xx.log" ] && echo si || echo no) $([ -L "$D4/20240101T000000Z-enlace-xx.log" ] && echo si || echo no) $([ -f "$TMP/objetivo-del-enlace.log" ] && echo si || echo no)"
DIR_VOLCADOS="$D4" VOLCADOS_RETENIDOS=abc bash "$GUION_VOLCADO" otro c > /dev/null 2>&1
comprobar "un VOLCADOS_RETENIDOS no numérico vuelve a 20 (no borra todo)" 4 \
  "$(find "$D4" -maxdepth 1 -type f -name '2*Z-*.log' | wc -l | tr -d ' ')"

echo "ci-deploy.sh: informar_relevo_fallido"
# Se carga el fuente tal cual con `source` (su guarda de BASH_SOURCE impide que
# corra main), como en ci-deploy-imagen.tests.sh.
D5="$TMP/v5"
: > "$LOG_DOCKER"
salida="$( (source "$FUENTE_CI_DEPLOY"; export DIR_VOLCADOS="$D5"; VOLCADO_LOGS_GUION="$GUION_VOLCADO"
  informar_relevo_fallido produccion-0123456 -f docker-compose.produccion.yml) 2>&1)"; codigo=$?
f="$(volcados "$D5" | head -1)"
comprobar "devuelve 0 (quien llama sale con 1 después)" 0 "$codigo"
comprobar "ninguna línea de docker logs en la salida" 0 "$(centinelas "$salida")"
comprobar "la salida da la ruta del volcado" si \
  "$(case "$salida" in *"ssh al VPS y less $f"*) [ -n "$f" ] && echo si || echo "no: sin fichero" ;; *) echo "no: $salida" ;; esac)"
comprobar "y el estado de los contenedores (nombre, estado y Status)" si \
  "$(case "$salida" in *"caemanager-db"*"running"*"Up 3 hours (healthy)"*) echo si ;; *) echo "no: $salida" ;; esac)"
comprobar "el estado se pide con -a y un formato explícito, sin variables de entorno" 1 \
  "$(grep -cxF 'docker compose -f docker-compose.produccion.yml ps -a --format table {{.Name}}\t{{.State}}\t{{.Status}}' "$LOG_DOCKER")"
comprobar "vuelca al fichero los tres contenedores del compose" 3 "$(grep -c '^LINEA_DE_LOG_CENTINELA' "$f" 2>/dev/null)"
comprobar "fichero 0600" 600 "$(stat -c '%a' "$f" 2>/dev/null || echo '<sin fichero>')"
salida="$( (source "$FUENTE_CI_DEPLOY"; export DIR_VOLCADOS="$D5"; VOLCADO_LOGS_GUION="$TMP/no-existe.sh"
  informar_relevo_fallido x -f c.yml) 2>&1)"; codigo=$?
comprobar "sin el guion de volcado: 0, sin centinelas y avisando" "0 0 si" \
  "$codigo $(centinelas "$salida") $(case "$salida" in *"no se han guardado"*) echo si ;; *) echo "no: $salida" ;; esac)"

echo "ci-deploy.sh: el relevo fallido pasa por informar_relevo_fallido y sale con 1"
L_RELEVO="$(grep -n 'if ! bash /opt/talveg/deploy/relevo-app.sh desplegar' "$FUENTE_CI_DEPLOY" | head -1 | cut -d: -f1)"
comprobar "las dos líneas siguientes son la llamada y el exit 1" \
  "$(printf '%s\n' '        informar_relevo_fallido "${ENTORNO}-${SHA:0:7}" "${args[@]}"' '        exit 1')" \
  "$( [ -n "$L_RELEVO" ] && sed -n "$((L_RELEVO + 1)),$((L_RELEVO + 2))p" "$FUENTE_CI_DEPLOY")"
comprobar "por defecto, el volcado del checkout del VPS" 1 \
  "$(grep -cxF 'VOLCADO_LOGS_GUION="${VOLCADO_LOGS_GUION:-/opt/talveg/deploy/volcado-logs.sh}"' "$FUENTE_CI_DEPLOY")"

echo "la clase entera: ningún guion de despliegue escribe logs de contenedores en su salida"
# Guiones que corren en el VPS dentro del comando forzado (y sus llamados). Las
# únicas apariciones de `docker logs` admitidas fuera de comentarios son las de
# volcado-logs.sh, que van a su fichero. `journalctl` y `compose … logs`, en
# ninguno. (Los .tests.sh no corren en el VPS.)
mapfile -t GUIONES < <(find "$AQUI" -type f -name '*.sh' ! -name '*.tests.sh' ! -name 'volcado-logs.sh' | LC_ALL=C sort)
comprobar "el inventario ve ci-deploy.sh y relevo-app.sh" "1 1" \
  "$(printf '%s\n' "${GUIONES[@]}" | grep -c '/ci-deploy\.sh$') $(printf '%s\n' "${GUIONES[@]}" | grep -c '/relevo-app\.sh$')"
comprobar "sin docker logs, compose logs ni journalctl ejecutables" "" \
  "$(grep -nE '^[^#]*(docker[[:space:]]+logs|docker[[:space:]]+compose[^#]*[[:space:]]logs([[:space:]]|$)|journalctl[[:space:]]+-)' "${GUIONES[@]}" \
     | grep -vE "revisa 'docker logs|: journalctl -u " || true)"
comprobar "en volcado-logs.sh, docker logs solo dentro del bloque redirigido al fichero" 1 \
  "$(grep -cE '^[^#"]*docker logs ' "$GUION_VOLCADO")"
comprobar "  y ese bloque cierra con la redirección al fichero" 1 \
  "$(grep -cxF '        } >> "$fichero" 2>&1 < /dev/null' "$GUION_VOLCADO")"

# Mutaciones: cada una devuelve un defecto concreto y su caso tiene que verlo.
if [ -z "${VOLCADO_GUION_PRUEBA:-}" ] && [ -z "${CI_DEPLOY_PRUEBA:-}" ]; then
  echo "mutaciones"
  mutar() { # NOMBRE FICHERO SED VARIABLE
    local nombre=$1 fuente=$2 expr=$3 var=$4 m="$TMP/mutante-$RANDOM.sh" resultado
    sed "$expr" "$fuente" > "$m"
    if cmp -s "$fuente" "$m"; then comprobar "mutación '$nombre' cambia el guion" si no; return; fi
    resultado="$(env "$var=$m" bash "$AQUI/volcado-logs.tests.sh" 2>&1 | grep -c '^  FALLO')"
    comprobar "mutación '$nombre' la caza algún caso" si "$([ "$resultado" -gt 0 ] && echo si || echo no)"
  }
  mutar "el volcado escribe en la salida y no en el fichero" "$AQUI/volcado-logs.sh" \
    's#^        } >> "\$fichero" 2>&1 < /dev/null$#        } < /dev/null#' VOLCADO_GUION_PRUEBA
  mutar "el stderr de docker logs sale por la salida" "$AQUI/volcado-logs.sh" \
    's#docker logs --tail "\$VOLCADO_LINEAS" "\$contenedor" 2>&1 ||#docker logs --tail "$VOLCADO_LINEAS" "$contenedor" 2>/dev/stderr ||#; s#^        } >> "\$fichero" 2>&1 < /dev/null$#        } >> "$fichero" < /dev/null#' VOLCADO_GUION_PRUEBA
  mutar "sin umask 077 (el directorio padre nace legible por otros)" "$AQUI/volcado-logs.sh" \
    's#^    umask 077$#    umask 022#' VOLCADO_GUION_PRUEBA
  mutar "la rotación borra todo" "$AQUI/volcado-logs.sh" \
    's#tail -n "+\$(( VOLCADOS_RETENIDOS + 1 ))"#tail -n +1#' VOLCADO_GUION_PRUEBA
  mutar "ci-deploy vuelve a volcar docker logs al stderr" "$FUENTE_CI_DEPLOY" \
    's#^    bash "\$VOLCADO_LOGS_GUION" "\$etiqueta" \$nombres < /dev/null >&2 \\$#    for n in $nombres; do docker logs --tail 300 "$n" >\&2; done; true \\#' CI_DEPLOY_PRUEBA
fi

echo
if [ "$fallos" -gt 0 ]; then
  echo "$fallos comprobaciones fallidas"
  exit 1
fi
echo "Todas las comprobaciones pasan"
