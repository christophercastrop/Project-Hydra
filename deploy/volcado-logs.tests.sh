#!/bin/bash
# Tests de deploy/volcado-logs.sh y del camino de fallo de deploy/ci-deploy.sh
# (informar_relevo_fallido): cuando un despliegue o relevo falla, ninguna línea
# de `docker logs` ni ningún error de Compose que pueda citar el .env llega a
# la salida que acaba en el log PÚBLICO del run de deploy.yml; los logs quedan
# en un fichero 0600 del VPS y la salida da solo la ruta y el estado de los
# contenedores. Decisión del 2026-12-06, condición c de la cabecera de
# deploy.yml.
#
# `docker` es un doble en el PATH (el volcado corre como proceso aparte, así
# que una función de bash no lo alcanzaría). Cada `docker logs` emite una línea
# centinela por stdout y otra por stderr, y los errores simulados de Compose
# llevan otra: ninguna puede aparecer en la salida. Al final, mutaciones sobre
# COPIAS de los guiones: cada una tiene que hacer fallar el caso que la vigila.
# Corre en CI sin VPS ni Docker.

set -uo pipefail

AQUI="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
RAIZ="$(cd "$AQUI/.." && pwd)"
TMP="$(mktemp -d)"
TMP="$(readlink -f "$TMP")"
trap 'chmod -R u+rwX "$TMP" 2>/dev/null; rm -rf "$TMP"' EXIT
mkdir -p "$TMP/bin"

cat > "$TMP/bin/docker" <<'EOF'
#!/bin/bash
echo "docker $*" >> "$LOG_DOCKER"
case "$1" in
  logs)
    [ "${LOGS_FALLA:-0}" = 1 ] && { echo "Error response from daemon: SECRETO_CENTINELA"; exit 1; }
    echo "LINEA_DE_LOG_CENTINELA ${*: -1} /restablecer?token=SECRETO_CENTINELA"
    echo "ERROR_DE_LOG_CENTINELA ${*: -1}" >&2
    # Rompe el fichero del volcado tras el primer contenedor (escritura fallida).
    [ "${ROMPER_VOLCADO:-0}" = 1 ] && chmod 000 "$DIR_VOLCADOS"/*.log 2>/dev/null
    exit 0 ;;
  compose)
    case "$*" in
      *" ps -a -q")
        [ "${PS_FALLA:-0}" = 1 ] && { echo "failed to read .env: line 3: unterminated quoted value Clave=SECRETO_CENTINELA" >&2; exit 1; }
        printf '%s\n' ${IDS_PROYECTO:-caemanager-db caemanager-migrador caemanager-caddy} ;;
      *) echo "compose inesperado: $*" >&2; exit 1 ;;
    esac ;;
  inspect)
    nombre="${*: -1}"
    [ "$nombre" = no-existe ] && { echo "Error: No such object: SECRETO_CENTINELA" >&2; exit 1; }
    echo "/$nombre estado=running salud=healthy salida=0 reinicios=0" ;;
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
dice() { case "$2" in *"$1"*) echo si ;; *) echo "no: $2" ;; esac; }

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
comprobar "con --tail 300 y techo de tiempo por contenedor" 2 "$(grep -c '^docker logs --tail 300 caemanager-' "$LOG_DOCKER")"
comprobar "docker logs va bajo timeout, con SIGKILL de respaldo" 1 "$(grep -cE '^[^#"]*timeout -k 10 "\$VOLCADO_TECHO_S" docker logs ' "$GUION_VOLCADO")"
comprobar "ninguna línea de los logs sale por la salida" 0 "$(centinelas "$salida")"
comprobar "la salida da la ruta y cómo leerla" si "$(dice "$f (permisos 0600). Para leerlos: ssh al VPS y less $f" "$salida")"

echo "volcado-logs.sh: valores por defecto"
comprobar "por defecto, el directorio es /var/log/talveg/despliegues" /var/log/talveg/despliegues \
  "$(env -u DIR_VOLCADOS bash -c 'source "$1"; printf "%s\n" "$DIR_VOLCADOS"' _ "$GUION_VOLCADO")"
D14="$TMP/v14"; mkdir -p "$D14"
for i in {01..20}; do : > "$D14/20200101T000000Z-viejo-aaaa$i.log"; done
env -u VOLCADOS_RETENIDOS DIR_VOLCADOS="$D14" bash "$GUION_VOLCADO" nuevo c > /dev/null 2>&1
comprobar "por defecto, se retienen 20 volcados, incluido el nuevo" "20 1" \
  "$(volcados "$D14" | wc -l | tr -d ' ') $(volcados "$D14" | grep -c -- '-nuevo-')"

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

echo "volcado-logs.sh: sin un directorio seguro, no vuelca nada y lo dice"
ln -s "$TMP/v2" "$TMP/enlace"
salida="$(DIR_VOLCADOS="$TMP/enlace" bash "$GUION_VOLCADO" e c 2>&1)"; codigo=$?
comprobar "rechaza un enlace simbólico como directorio" "0 0 si" \
  "$codigo $(centinelas "$salida") $(dice "No se pudo crear el fichero de volcado" "$salida")"
salida="$(DIR_VOLCADOS="$TMP/enlace/sub" bash "$GUION_VOLCADO" e c 2>&1)"; codigo=$?
comprobar "rechaza un enlace simbólico en un directorio padre" "0 0 si no" \
  "$codigo $(centinelas "$salida") $(dice "No se pudo crear el fichero de volcado" "$salida") $([ -d "$TMP/v2/sub" ] && echo si || echo no)"
: > "$TMP/es-un-fichero"
salida="$(DIR_VOLCADOS="$TMP/es-un-fichero/sub" bash "$GUION_VOLCADO" e c 2>&1)"; codigo=$?
comprobar "directorio imposible: sale con 0, sin centinelas y avisando" "0 0 si" \
  "$codigo $(centinelas "$salida") $(dice "No se pudo crear el fichero de volcado" "$salida")"

echo "volcado-logs.sh: escritura fallida a mitad"
if [ "$(id -u)" != 0 ]; then
  salida="$(ROMPER_VOLCADO=1 DIR_VOLCADOS="$TMP/v6" bash "$GUION_VOLCADO" e c1 c2 2>&1)"; codigo=$?
  comprobar "lo anuncia como INCOMPLETO, sin centinelas" "0 0 si" \
    "$codigo $(centinelas "$salida") $(dice "quedó INCOMPLETO" "$salida")"
else
  echo "  (se omite: como root, chmod 000 no impide escribir)"
fi
D12="$TMP/v12"; mkdir -p "$D12"; : > "$D12/20200101T000000Z-viejo-aaaaaa.log"
salida="$(LOGS_FALLA=1 DIR_VOLCADOS="$D12" VOLCADOS_RETENIDOS=1 bash "$GUION_VOLCADO" e c1 2>&1)"; codigo=$?
comprobar "un docker logs que falla deja el volcado INCOMPLETO" "0 0 si" \
  "$codigo $(centinelas "$salida") $(dice "quedó INCOMPLETO" "$salida")"
comprobar "un volcado incompleto rota los antiguos y conserva el actual" "1 1" \
  "$(volcados "$D12" | wc -l | tr -d ' ') $(volcados "$D12" | grep -c -- '-e-')"

echo "volcado-logs.sh: rotación acotada al directorio"
D4="$TMP/v4"; mkdir -p "$D4/sub"
for i in 1 2 3 4 5; do : > "$D4/2026010${i}T000000Z-viejo-aaaaa$i.log"; done
: > "$D4/otro-fichero.log"; : > "$D4/1T2Z-nota.log"; : > "$D4/sub/20250101T000000Z-sub-aaaaaa.log"
: > "$TMP/objetivo-del-enlace.log"; ln -s "$TMP/objetivo-del-enlace.log" "$D4/20240101T000000Z-enlace-aaaaaa.log"
DIR_VOLCADOS="$D4" VOLCADOS_RETENIDOS=3 bash "$GUION_VOLCADO" nuevo c > /dev/null 2>&1
comprobar "conserva los 3 más recientes, el nuevo incluido" \
  "20260104T000000Z-viejo-aaaaa4.log 20260105T000000Z-viejo-aaaaa5.log nuevo" \
  "$(find "$D4" -maxdepth 1 -type f -name '2*Z-*.log' -printf '%f\n' | LC_ALL=C sort | sed 's/^[0-9]*T[0-9]*Z-nuevo-.*/nuevo/' | tr '\n' ' ' | sed 's/ $//')"
comprobar "no toca otros nombres, subdirectorios ni enlaces" "si si si si si" \
  "$([ -f "$D4/otro-fichero.log" ] && echo si || echo no) $([ -f "$D4/1T2Z-nota.log" ] && echo si || echo no) $([ -f "$D4/sub/20250101T000000Z-sub-aaaaaa.log" ] && echo si || echo no) $([ -L "$D4/20240101T000000Z-enlace-aaaaaa.log" ] && echo si || echo no) $([ -f "$TMP/objetivo-del-enlace.log" ] && echo si || echo no)"
for raro in abc 00 08 -1 9999999; do
  DIR_VOLCADOS="$D4" VOLCADOS_RETENIDOS="$raro" bash "$GUION_VOLCADO" "raro$raro" c > /dev/null 2>&1
done
comprobar "VOLCADOS_RETENIDOS raros (abc, 00, 08, -1, 9999999) no borran nada" 8 \
  "$(find "$D4" -maxdepth 1 -type f -name '2*Z-*.log' | wc -l | tr -d ' ')"
D13="$TMP/v13"; mkdir -p "$D13"
for i in 1 2 3; do : > "$D13/20991231T235959Z-futuro-aaaaa$i.log"; done
DIR_VOLCADOS="$D13" VOLCADOS_RETENIDOS=3 bash "$GUION_VOLCADO" ahora c > /dev/null 2>&1
comprobar "con el reloj atrasado se conservan exactamente 3, el nuevo incluido" "3 1" \
  "$(find "$D13" -maxdepth 1 -type f | wc -l | tr -d ' ') $(find "$D13" -maxdepth 1 -type f -name '*-ahora-*' | wc -l | tr -d ' ')"

echo "ci-deploy.sh: informar_relevo_fallido"
# Se carga el fuente tal cual con `source` (su guarda de BASH_SOURCE impide que
# corra main), como en ci-deploy-imagen.tests.sh.
informar() { # DIR EXTRA [VAR=valor...]
  local dir=$1 extra=$2; shift 2
  salida="$( (source "$FUENTE_CI_DEPLOY"; export DIR_VOLCADOS="$dir" "$@"; VOLCADO_LOGS_GUION="${GUION_PRUEBA_INFORMAR:-$GUION_VOLCADO}"
    informar_relevo_fallido produccion-0123456 "$extra" -f docker-compose.produccion.yml) 2>&1)"; codigo=$?
}
D5="$TMP/v5"; : > "$LOG_DOCKER"
informar "$D5" ""
f="$(volcados "$D5" | head -1)"
comprobar "devuelve 0 (quien llama sale con 1 después)" 0 "$codigo"
comprobar "ninguna línea de docker logs en la salida" 0 "$(centinelas "$salida")"
comprobar "la salida da la ruta del volcado" si \
  "$([ -n "$f" ] && dice "ssh al VPS y less $f" "$salida" || echo "no: sin fichero")"
comprobar "y una línea de estado por contenedor (nombre, estado, salud, salida, reinicios)" si \
  "$(dice "  caemanager-db estado=running salud=healthy salida=0 reinicios=0" "$salida")"
comprobar "los ids salen de ps -a -q, sin plantillas de ps" 1 "$(grep -cxF 'docker compose -f docker-compose.produccion.yml ps -a -q' "$LOG_DOCKER")"
comprobar "vuelca al fichero los tres contenedores del compose" 3 "$(grep -c '^LINEA_DE_LOG_CENTINELA' "$f" 2>/dev/null)"
comprobar "fichero 0600" 600 "$(stat -c '%a' "$f" 2>/dev/null || echo '<sin fichero>')"
D7="$TMP/v7"; informar "$D7" "caemanager-caddy"
comprobar "un extra que ya es del proyecto no se vuelca dos veces" 3 "$(grep -c '^LINEA_DE_LOG_CENTINELA' "$(volcados "$D7" | head -1)" 2>/dev/null)"
D8="$TMP/v8"; informar "$D8" "caemanager-caddy" IDS_PROYECTO="caemanager-staging-db"
comprobar "staging: el Caddy compartido, de otro proyecto, también se vuelca" "1 1" \
  "$(grep -c '^LINEA_DE_LOG_CENTINELA caemanager-staging-db ' "$(volcados "$D8" | head -1)" 2>/dev/null) $(grep -c '^LINEA_DE_LOG_CENTINELA caemanager-caddy ' "$(volcados "$D8" | head -1)" 2>/dev/null)"
informar "$TMP/v9" "caemanager-caddy" PS_FALLA=1
comprobar "un error de Compose (puede citar el .env) no sale; se avisa y se sigue" "0 0 si" \
  "$codigo $(centinelas "$salida") $(dice "docker compose ps falló" "$salida")"
comprobar "un listado fallido de Compose deja el volcado INCOMPLETO aunque se vuelque el extra" "si 1" \
  "$(dice "quedó INCOMPLETO" "$salida") $(grep -c '^LINEA_DE_LOG_CENTINELA caemanager-caddy ' "$(volcados "$TMP/v9" | head -1)" 2>/dev/null)"
informar "$TMP/v10" "no-existe"
comprobar "un contenedor que no se puede inspeccionar no imprime el error de docker y se vuelca igual" "0 si 1" \
  "$(centinelas "$salida") $(dice "no-existe: no se pudo inspeccionar" "$salida") $(grep -c '^LINEA_DE_LOG_CENTINELA no-existe ' "$(volcados "$TMP/v10" | head -1)" 2>/dev/null)"
GUION_PRUEBA_INFORMAR="$TMP/no-existe.sh" informar "$TMP/v11" ""
comprobar "sin el guion de volcado: 0, sin centinelas y avisando" "0 0 si" \
  "$codigo $(centinelas "$salida") $(dice "no se han guardado" "$salida")"

echo "ci-deploy.sh: el relevo fallido pasa por informar_relevo_fallido y sale con 1"
L_RELEVO="$(grep -n 'if ! bash /opt/talveg/deploy/relevo-app.sh desplegar' "$FUENTE_CI_DEPLOY" | head -1 | cut -d: -f1)"
comprobar "las dos líneas siguientes son la llamada y el exit 1" \
  "$(printf '%s\n' '        informar_relevo_fallido "${ENTORNO}-${SHA:0:7}" "$([ "$ENTORNO" = staging ] && echo caemanager-caddy)" "${args[@]}"' '        exit 1')" \
  "$( [ -n "$L_RELEVO" ] && sed -n "$((L_RELEVO + 1)),$((L_RELEVO + 2))p" "$FUENTE_CI_DEPLOY")"
comprobar "por defecto, el volcado del checkout del VPS" 1 \
  "$(grep -cxF 'VOLCADO_LOGS_GUION="${VOLCADO_LOGS_GUION:-/opt/talveg/deploy/volcado-logs.sh}"' "$FUENTE_CI_DEPLOY")"

echo "la clase entera: nada de lo que corre en el VPS o abre SSH escribe logs, .env ni trazas en su salida"
# Ficheros: los guiones de deploy/ (corren en el VPS dentro del comando forzado
# o los lanza un operador), el de scripts/ que habla con el VPS desde un
# workflow, y los dos workflows que abren SSH. Fuera de líneas de comentario,
# no puede aparecer ninguna forma de `docker … logs`, `journalctl`, los logs
# en disco de Docker, `cat` de un .env, `set -x`/xtrace, ni `env`/`printenv`
# sin argumentos. Las excepciones se comparan con la línea ya unida.
# volcado-logs.sh es la única excepción de fichero: escribe al suyo.
EXCEPCIONES_CLASE="$TMP/excepciones"
cat > "$EXCEPCIONES_CLASE" <<'EOF'
        echo "Drenaje de $contenedor lanzado (máx. ${max} s): journalctl -u $(unidad_drenaje "$entorno")"
            recargar_caddy || echo "::warning::tampoco se pudo recargar Caddy con las ranuras anteriores: revisa 'docker logs $CONTENEDOR_CADDY'." >&2
        bash "$RELEVO_APP" recargar "$entorno" < /dev/null             || detener "no se pudo recargar Caddy con las ranuras de $entorno: revisa 'docker logs caemanager-caddy'."
    elif ! MOTIVO_MUESTREO="$(evaluar_cierre "$(cat "$DIR_SALIDA/muestreo.log" 2>/dev/null)" "$SEGUNDOS_MUESTREO" "$INTERVALO_MUESTREO_S" "$BASE_S" pleno)"; then
EOF
guarda_clase() {
  local linea contenido
  # Une las continuaciones antes de buscar, conservando el número de la primera línea.
  awk '
    function emitir() {
      if (tolower(contenido) ~ /(docker[^#]*[[:space:]]logs([[:space:]]|$)|journalctl|\/var\/lib\/docker\/containers|(^|[[:space:];&|(])(cat|tail|head|less|more|zcat)[[:space:]][^|;&]*\.(env|log)([^A-Za-z0-9]|$)|set[[:space:]]+(-[a-z]+[[:space:]]+)*-[a-z]*x|xtrace|(^|[[:space:];&|(])(env|printenv)[[:space:]]*($|[|;&>)]))/)
        print archivo ":" inicio ":" contenido
      inicio = 0
    }
    FNR == 1 && inicio { emitir() }
    { sub(/\r$/, "") }
    !inicio && /^[[:space:]]*#/ { next }
    !inicio { archivo = FILENAME; inicio = FNR; contenido = "" }
    { contenido = contenido $0 }
    /(^|[^\\])(\\\\)*\\$/ { sub(/\\$/, "", contenido); next }
    { emitir() }
    END { if (inicio) emitir() }
  ' "$@" 2>/dev/null \
    | while IFS= read -r linea; do
        contenido="${linea#*:}"; contenido="${contenido#*:}"
        [[ "$contenido" =~ ^[[:space:]]*# ]] && continue
        grep -qxF -- "$contenido" "$EXCEPCIONES_CLASE" && continue
        printf '%s\n' "$linea"
      done
}
mapfile -t GUIONES < <( { find "$AQUI" -type f -name '*.sh' ! -name '*.tests.sh' ! -name 'volcado-logs.sh'
  printf '%s\n' "$RAIZ/scripts/carga-staging-vigia.sh" "$RAIZ/.github/workflows/deploy.yml" "$RAIZ/.github/workflows/carga-staging.yml"; } | LC_ALL=C sort)
comprobar "el inventario ve los guiones del comando forzado y los dos workflows con SSH" "1 1 1 1 1 1 1 1" \
  "$(for n in ci-deploy.sh relevo-app.sh resolve-deploy-sha.sh imagenes-retenidas.sh liberar-disco.sh carga-staging-vigia.sh deploy.yml carga-staging.yml; do printf '%s\n' "${GUIONES[@]}" | grep -c "/$n\$" | tr '\n' ' '; done | sed 's/ $//')"
comprobar "y todos existen" 0 "$(for g in "${GUIONES[@]}"; do [ -f "$g" ] || echo "$g"; done | wc -l | tr -d ' ')"
cat > "$TMP/control.sh" <<'EOF'
  [ ${#nombres} -gt 0 ] && docker logs "$n" >&2
  docker container logs x
  "$DOCKER" logs x
  docker --context remoto logs x
  journalctl CONTAINER_NAME=x
  tail /var/lib/docker/containers/abc/abc-json.log
  cat /opt/talveg/deploy/local/.env
  set -x
  set -o xtrace
env
  env | sort
  set -e -x
  tail -n 50 /var/log/talveg-drenaje-produccion.log
  echo "revisa 'docker logs x'"; docker logs app >&2
  # docker logs en un comentario no cuenta aunque acabe en \
  docker \
    logs x
EOF
comprobar "control positivo: la guarda ve las 15 formas prohibidas, incluidas la de columna 0 y la continuación, y no el comentario" 15 \
  "$(guarda_clase "$TMP/control.sh" | wc -l | tr -d ' ')"
comprobar "ningún fichero de la clase las usa" "" "$(guarda_clase "${GUIONES[@]}")"
comprobar "en volcado-logs.sh, docker logs solo dentro del bloque redirigido al fichero" 1 \
  "$(grep -cE '^[^#]*docker logs --tail "\$VOLCADO_LINEAS"' "$GUION_VOLCADO")"
comprobar "  y ese bloque cierra con la redirección al fichero" 1 \
  "$(grep -cxF '        } >> "$fichero" 2>&1 < /dev/null; } 2>/dev/null || completo=0' "$GUION_VOLCADO")"

# Mutaciones: cada una devuelve un defecto concreto, y el caso que lo vigila
# (no uno cualquiera) tiene que fallar.
if [ -z "${VOLCADO_GUION_PRUEBA:-}" ] && [ -z "${CI_DEPLOY_PRUEBA:-}" ]; then
  echo "mutaciones"
  mutar() { # NOMBRE FICHERO SED VARIABLE CASO
    local nombre=$1 fuente=$2 expr=$3 var=$4 caso=$5 m="$TMP/mutante-$RANDOM.sh" resultado
    sed "$expr" "$fuente" > "$m"
    if cmp -s "$fuente" "$m"; then comprobar "mutación '$nombre' cambia el guion" si no; return; fi
    resultado="$(env "$var=$m" bash "$AQUI/volcado-logs.tests.sh" 2>&1 | grep -cF "  FALLO $caso")"
    comprobar "mutación '$nombre' la caza «$caso»" si "$([ "$resultado" -gt 0 ] && echo si || echo no)"
  }
  mutar "el volcado escribe en la salida y no en el fichero" "$AQUI/volcado-logs.sh" \
    's#^        } >> "\$fichero" 2>&1 < /dev/null; } 2>/dev/null || completo=0$#        } < /dev/null; } || completo=0#' \
    VOLCADO_GUION_PRUEBA "ninguna línea de los logs sale por la salida"
  mutar "el stderr de docker logs sale por la salida" "$AQUI/volcado-logs.sh" \
    's#docker logs --tail "\$VOLCADO_LINEAS" "\$contenedor" 2>&1 \\$#docker logs --tail "$VOLCADO_LINEAS" "$contenedor" 2>/dev/stderr \\#; s#^        } >> "\$fichero" 2>&1 < /dev/null; } 2>/dev/null#        } >> "$fichero" < /dev/null; }#' \
    VOLCADO_GUION_PRUEBA "ninguna línea de los logs sale por la salida"
  mutar "sin umask 077 (el directorio padre nace legible por otros)" "$AQUI/volcado-logs.sh" \
    's#^    umask 077$#    umask 022#' VOLCADO_GUION_PRUEBA "el directorio es 0700, también el padre que no existía"
  mutar "la rotación borra todo" "$AQUI/volcado-logs.sh" \
    's#tail -n "+\$VOLCADOS_RETENIDOS"#tail -n +1#' VOLCADO_GUION_PRUEBA "conserva los 3 más recientes, el nuevo incluido"
  mutar "la rotación solo se hace si el volcado está completo" "$AQUI/volcado-logs.sh" \
    's#^    rotar_volcados "\$fichero"$#    [ "$completo" = 1 ] \&\& rotar_volcados "$fichero"#' \
    VOLCADO_GUION_PRUEBA "un volcado incompleto rota los antiguos y conserva el actual"
  mutar "cambia el directorio por defecto" "$AQUI/volcado-logs.sh" \
    's#/var/log/talveg/despliegues#/var/log/talveg/otro#g' VOLCADO_GUION_PRUEBA "por defecto, el directorio es /var/log/talveg/despliegues"
  mutar "cambia la retención por defecto" "$AQUI/volcado-logs.sh" \
    's#^VOLCADOS_RETENIDOS=.*#VOLCADOS_RETENIDOS="${VOLCADOS_RETENIDOS:-19}"#' \
    VOLCADO_GUION_PRUEBA "por defecto, se retienen 20 volcados, incluido el nuevo"
  mutar "el actual no cuenta entre los retenidos (reloj atrasado: quedan 4)" "$AQUI/volcado-logs.sh" \
    's#^        | grep -vxF -- "\${actual\#\#\*/}" \\$#        | cat \\#' VOLCADO_GUION_PRUEBA "con el reloj atrasado se conservan exactamente 3"
  mutar "un docker logs fallido se da por bueno" "$AQUI/volcado-logs.sh" \
    's#|| { echo "(docker logs \$contenedor falló o superó \${VOLCADO_TECHO_S} s)"; false; }; }#|| echo "(falló)"; }#' \
    VOLCADO_GUION_PRUEBA "un docker logs que falla deja el volcado INCOMPLETO"
  mutar "la rotación acepta cualquier nombre .log" "$AQUI/volcado-logs.sh" \
    "s#-regex '.\\*/\\[0-9\\]{8}T\\[0-9\\]{6}Z-\\[A-Za-z0-9._-\\]+-\\[A-Za-z0-9\\]{6}\\\\\\.log'#-regex '.*\\\\.log'#" \
    VOLCADO_GUION_PRUEBA "no toca otros nombres, subdirectorios ni enlaces"
  mutar "00 pasa como número de retenidos" "$AQUI/volcado-logs.sh" \
    's#^    \[ "\$valor" -gt 0 \] && echo "\$valor" || echo "\$defecto"$#    echo "$valor"#' \
    VOLCADO_GUION_PRUEBA "VOLCADOS_RETENIDOS raros"
  mutar "sin comprobar los padres del directorio" "$AQUI/volcado-logs.sh" \
    's#^    \[ "\$(readlink -[mf] -- "\$DIR_VOLCADOS" 2>/dev/null)" = "\$DIR_VOLCADOS" \] || return 1$#    :#' \
    VOLCADO_GUION_PRUEBA "rechaza un enlace simbólico en un directorio padre"
  mutar "una escritura fallida se anuncia como completa" "$AQUI/volcado-logs.sh" \
    's#^    if \[ "\$completo" = 1 \]; then$#    if true; then#' VOLCADO_GUION_PRUEBA "lo anuncia como INCOMPLETO"
  mutar "ci-deploy vuelve a volcar docker logs al stderr" "$FUENTE_CI_DEPLOY" \
    's#^    VOLCADO_LISTADO_INCOMPLETO="\$listado_incompleto" bash "\$VOLCADO_LOGS_GUION" "\$etiqueta" \$nombres < /dev/null >&2 \\$#    for n in $nombres; do docker logs --tail 300 "$n" >\&2; done; true \\#' \
    CI_DEPLOY_PRUEBA "ninguna línea de docker logs en la salida"
  mutar "ci-deploy da por completo el listado fallido" "$FUENTE_CI_DEPLOY" \
    '/^        listado_incompleto=1$/d' CI_DEPLOY_PRUEBA "un listado fallido de Compose deja el volcado INCOMPLETO aunque se vuelque el extra"
  mutar "ci-deploy deja pasar el error de Compose" "$FUENTE_CI_DEPLOY" \
    's#docker compose "\$@" ps -a -q 2>/dev/null)#docker compose "$@" ps -a -q)#' \
    CI_DEPLOY_PRUEBA "un error de Compose (puede citar el .env) no sale"
fi

echo
if [ "$fallos" -gt 0 ]; then
  echo "$fallos comprobaciones fallidas"
  exit 1
fi
echo "Todas las comprobaciones pasan"
