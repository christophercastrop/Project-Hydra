#!/bin/bash
# Tests de deploy/relevo-app.sh (P1-F2): relevo sin corte de la aplicación.
#
# `docker`, `systemd-run`, `systemctl` y `flock` son dobles. El estado del VPS
# vive en ficheros bajo $ESTADO: un directorio por contenedor (imagen, en
# marcha, id, conexiones), los montajes de Caddy, y los servicios sin perfil de
# cada compose. Cada llamada se anota en $LOG; cada recarga de Caddy anota
# además lo que había en los ficheros de ranuras en ese instante, que es lo que
# Caddy habría servido. Corren en CI sin VPS ni Docker.
#
# Lo que el comportamiento real de Caddy hace con esos ficheros (afinidad por
# cookie, stream_close_delay, respaldo a la activa) no se puede observar aquí:
# se midió con Caddy real (cabecera del Caddyfile). Aquí se comprueba el
# contrato entre este guion, el Caddyfile y los compose: mismos nombres de
# fichero, de montaje y de ranura, y el drenaje máximo por debajo de
# stream_close_delay.
#
# Al final, mutaciones sobre una COPIA del guion: cada una tiene que cambiar el
# fichero y hacer que su caso dé el resultado equivocado.

set -uo pipefail

AQUI="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
GUION="${RELEVO_GUION:-$AQUI/relevo-app.sh}"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT
mkdir -p "$TMP/bin"

# La comprobación real tiene su propio banco. Aquí se observa su posición
# y se prueban los fallos de su contrato, también en las copias mutantes.
cp "$GUION" "$TMP/relevo-app.sh" || exit 1
GUION="$TMP/relevo-app.sh"
cat > "$TMP/comprobacion-previa.sh" <<'EOF'
if [ "${3:-}" = posterior ]; then
    [ "$#" = 5 ] && [ "$5" = transitoria ] || exit 1
    echo "posterior $1 $2 $4" >> "$LOG"
    printf '%b' "${RESPUESTA_POSTERIOR-APTO\\n}"
    echo 'DETALLE_CENTINELA' >&2
    exit "${ESTADO_POSTERIOR:-0}"
fi
echo "previa $*" >> "$LOG"
if [ "${FALLO_FRIO:-0}" = 1 ] && grep -q pg_dump "$LOG"; then exit 1; fi
if [ -n "${HISTORIA_EN_FRIO:-}" ] && grep -q pg_dump "$LOG"; then echo "$HISTORIA_EN_FRIO" > "$ESTADO/historia"; fi
printf '%b' "${RESPUESTA_PREVIA-APTO\\n}"
echo 'DETALLE_CENTINELA' >&2
exit "${ESTADO_PREVIA:-0}"
EOF

A=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
B=bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb
C=cccccccccccccccccccccccccccccccccccccccc

cat > "$TMP/bin/docker" <<'EOF'
#!/bin/bash
# Doble de docker sobre $ESTADO.
echo "docker $* IMAGEN_TAG=${IMAGEN_TAG:-}" >> "$LOG"
c() { echo "$ESTADO/c/$1"; }
nuevo_id() { n=$(( $(cat "$ESTADO/ids" 2>/dev/null || echo 0) + 1 )); echo "$n" > "$ESTADO/ids"; echo "id$n"; }
# REINICIA: el contenedor vuelve a la vida tras la siguiente lectura de su estado,
# salvo que `docker update --restart=no` le haya quitado la política.
reinicia_si_toca() { [ "${REINICIA:-}" = "$1" ] && [ ! -f "$(c "$1")/sin_reinicio" ] && : > "$(c "$1")/reinicia"; }
case "$1" in
  ps)
    [ "${INVENTARIO_FALLA:-0}" = 0 ] || exit 1
    [ ! -f "$ESTADO/redes" ] || cat "$ESTADO/redes"
    exit 0 ;;
  inspect)
    if [ "$2" = "-f" ]; then fmt=$3; nombre=$4; else fmt=""; nombre=$2; fi
    case "$fmt" in
      *migraciones-ef*)
        case "$nombre" in
          caemanager:*) echo "${EF_DESTINO-20260101000000_Anterior}" ;;
          *) cat "$(c "$nombre")/migraciones" 2>/dev/null || echo 20260101000000_Anterior ;;
        esac
        exit 0 ;;
      *guarda-correo*)   # etiqueta de imagen o contenedor; por defecto, declarada
        [ "${INSPECT_GUARDA_FALLA:-0}" = 1 ] && exit 1
        if [ -f "$ESTADO/sin-guarda/${nombre#caemanager:}" ]; then echo "<no value>"; else echo 1; fi
        exit 0 ;;
    esac
    [ -d "$(c "$nombre")" ] || { echo "Error: No such object: $nombre" >&2; exit 1; }
    case "$fmt" in
      *State.Running*RestartPolicy.Name*)
        # Como Docker: `update --restart=no` cambia la política que se lee después.
        politica="$(cat "$(c "$nombre")/politica" 2>/dev/null || echo "${POLITICA_REINICIO:-no}")"
        [ -f "$(c "$nombre")/sin_reinicio" ] && politica=no
        echo "$(cat "$(c "$nombre")/en_marcha") $politica" ;;
      *State.Running*)
        [ -f "$(c "$nombre")/estado_perdido" ] && exit 1
        cat "$(c "$nombre")/en_marcha"
        [ -f "$(c "$nombre")/reinicia" ] && { rm "$(c "$nombre")/reinicia"; echo true > "$(c "$nombre")/en_marcha"; } ;;
      *Health*)
        [ "${INSPECT_SALUD_FALLA:-}" = "$nombre" ] && exit 1
        cat "$(c "$nombre")/salud" 2>/dev/null || echo healthy ;;
      *RestartPolicy.Name*)
        [ -f "$(c "$nombre")/sin_reinicio" ] && echo no || echo unless-stopped ;;
      *.Id*) cat "$(c "$nombre")/id" ;;
      *Config.Image*)
        cat "$(c "$nombre")/imagen"
        if [ "${ERROR_TRAS_IMAGEN:-}" = "$nombre" ] ||
           { [ -f "$ESTADO/reintentada" ] && [ "${ERROR_IMAGEN_REINTENTO:-}" = "$nombre" ]; }; then exit 1; fi ;;
      *Mounts*) cat "$(c "$nombre")/montajes" 2>/dev/null; echo ;;
      "") echo "{}" ;;
    esac ;;
  run)   # Caddy desechable que valida el Caddyfile antes de recrear el de verdad
    cat > /dev/null
    [ "${VALIDA_FALLA:-0}" = 1 ] && exit 1
    exit 0 ;;
  exec)
    shift; [ "$1" = "-i" ] && shift
    nombre=$1; shift
    case "$*" in
      "printenv"*) echo "valor-de-$2" ;;
      # La base: $ESTADO/historia es la última migración que consta, y se compara con la
      # que pide la consulta. «t», «f» o cualquier otra respuesta se devuelven tal cual.
      *psql*pg_attribute*) echo "${COLUMNA_DUDA-1}" ;;
      *psql*to_regclass*) [ "${BASE_FALLA:-0}" = 1 ] && exit 1; [ "${SIN_HISTORIA:-0}" = 1 ] && echo f || echo t ;;
      *psql*pg_database_size*) [ "${BASE_FALLA:-0}" = 1 ] && exit 1; echo 1000 ;;
      *psql*pg_stat_activity*) echo "${SESIONES:-0}" ;;
      # Una respuesta por consulta; la última se repite.
      # $ESTADO/con-duda: los contratos ajenos a la siembra, uno por recuento; el último se
      # repite. $ESTADO/siembra-con-duda: existe si el de la siembra se aceptó con la duda.
      *psql*UPDATE*'"ContratosAcceso"'*)
        [ "${RESOLVER_FALLA:-0}" = 1 ] && exit 1
        if [ -f "$ESTADO/siembra-con-duda" ]; then rm "$ESTADO/siembra-con-duda"; echo 1; else echo 0; fi ;;
      *psql*'"ContratosAcceso"'*) [ "${RECUENTO_FALLA:-0}" = 1 ] && exit 1
        f="$ESTADO/con-duda"; n="$(head -1 "$f" 2>/dev/null || echo 0)"
        [ "$(wc -l < "$f" 2>/dev/null || echo 0)" -gt 1 ] && sed -i 1d "$f"
        case "$*" in *"IS NOT TRUE"*) ;; *) [ -f "$ESTADO/siembra-con-duda" ] && n=$((n + 1)) ;; esac
        [[ "$*" == *'FILTER (WHERE c."EstaEliminado")'* ]] || exit 1
        if [ "$n" = 0 ]; then echo 0; else echo "$n:${ELIMINADOS_CON_DUDA:-0}"; fi ;;
      *psql*"SELECT string_agg("*EFMigrationsHistory*)
        [ "${BASE_FALLA:-0}" = 1 ] && exit 1
        h="$(cat "$ESTADO/historia")" || exit 1
        if [[ "$EF_DESTINO" == *",$h" ]]; then echo "$EF_DESTINO"
        elif [[ "$EF_DESTINO" == *",$h,"* ]]; then echo "${EF_DESTINO%%,$h,*},$h"
        else exit 1; fi
        [ "${ERROR_TRAS_FILA:-0}" = 1 ] && exit 1 ;;
      *psql*EFMigrationsHistory*) [ "${BASE_FALLA:-0}" = 1 ] && exit 1
        h="$(cat "$ESTADO/historia" 2>/dev/null || echo f)"
        if [[ "$*" == *string_agg* && "${HISTORIA_DIVERGENTE:-0}" = 1 ]]; then
          echo t
        elif [[ "$h" == 2* && "$*" == *string_agg* ]]; then
          # Con inventarios de prueba sin huecos, la última debe cerrar la lista.
          if [[ "$*" == *",$h,' FROM"* ]]; then echo f; else echo t; fi
        elif [[ "$h" == 2* ]]; then
          pedida="$*"; pedida="${pedida##*>= \'}"; pedida="${pedida%%\'*}"
          if [[ "$h" < "$pedida" ]]; then echo f; else echo t; fi
        else echo "$h"; fi
        [ "${ERROR_TRAS_FILA:-0}" = 1 ] && exit 1 ;;
      *pg_dump*)
        if [ -n "${REAPARECE_EN_COPIA:-}" ]; then
          echo true > "$(c "$REAPARECE_EN_COPIA")/en_marcha"
        fi
        # Al guion, no al subshell desde el que llama.
        if [ -n "${CORTE_EN_COPIA:-}" ]; then
          p=$PPID; while [ "$p" -gt 1 ] && ! tr '\0' ' ' < "/proc/$p/cmdline" | grep -q '^bash .* desplegar '; do p=$(awk '/^PPid/ { print $2 }' "/proc/$p/status"); done
          while q=$(awk '/^PPid/ { print $2 }' "/proc/$p/status"); tr '\0' ' ' < "/proc/$q/cmdline" | grep -q '^bash .* desplegar '; do p=$q; done
          [ "$p" -gt 1 ] && tr '\0' ' ' < "/proc/$p/cmdline" | grep -q '^bash .* desplegar ' || exit 1
          kill -"$CORTE_EN_COPIA" "$p"
        fi
        [ "${COPIA_VACIA:-0}" = 1 ] || echo "DATOS_DE_LA_BASE"
        [ "${COPIA_FALLA:-0}" = 1 ] && { echo "DETALLE_CENTINELA" >&2; exit 1; } ;;
      *pg_restore*--list*) cat > /dev/null; [ "${INDICE_MALO:-0}" = 1 ] || echo "1; 0 1 TABLE DATA public __EFMigrationsHistory postgres" ;;
      *pg_restore*) cat > /dev/null; [ "${LECTURA_FALLA:-0}" = 1 ] && exit 1 ;;
      "caddy reload"*)
        if [ -n "${CORTE_EN_RECARGA:-}" ]; then
          tr '\0' ' ' < "/proc/$PPID/cmdline" | grep -q '^bash .* desplegar ' || exit 1
          kill -"$CORTE_EN_RECARGA" "$PPID"
        fi
        if [ "${RECARGA_TRANSITORIA:-0}" = 1 ] && [ ! -f "$ESTADO/reintentada" ]; then
          touch "$ESTADO/reintentada"
          exit 1
        fi
        if [ "${SALIDA_PRIVADA:-0}" = 1 ]; then
          echo MARCA_RECARGA >&2
          [ -f /proc/$$/fd/2 ] || exit 1
        fi
        case "$*" in
          *"/dev/stdin"*) marca="$(grep -o 'MARCA_[A-Z]*' | head -1)" ;;
          *) marca="CONTENEDOR" ;;   # recarga con el Caddyfile montado en el propio Caddy
        esac
        echo "FUENTE ${marca:-?}" >> "$LOG"
        [ "${RECARGA_FALLA:-0}" = 1 ] && exit 1
        { printf 'RECARGA produccion=['; grep -h '^to ' "$DIR_RANURAS/produccion.caddy" 2>/dev/null | tr -d '\n'
          printf '] staging=['; grep -h '^to ' "$DIR_RANURAS/staging.caddy" 2>/dev/null | tr -d '\n'; echo ']'; } >> "$LOG" ;;
      "cat /proc/net/tcp"*)
        [ -d "$(c "$nombre")" ] || exit 1
        f="$(c "$nombre")/conexiones"
        # Una lectura por llamada: cada línea del fichero es el número de
        # conexiones de una vuelta; la última se repite.
        n=$(head -1 "$f" 2>/dev/null || echo 0); [ "$(wc -l < "$f" 2>/dev/null || echo 0)" -gt 1 ] && sed -i 1d "$f"
        echo "  sl  local_address rem_address   st"
        for (( i = 0; i < n; i++ )); do echo "   $i: 0A00000B:1F90 0A000005:D$(printf '%03d' "$i") 01 0"; done
        echo "   9: 0100007F:1F90 0100007F:C000 01 0"   # el healthcheck: loopback, no cuenta
        echo "  10: 0A00000B:1F90 0A000005:E000 06 0" ;; # TIME_WAIT: no cuenta
    esac ;;
  compose)
    case "$*" in
      *" config -q")   # validación silenciosa antes de recrear Caddy
        [ "${CONFIG_Q_FALLA:-0}" = 1 ] && { echo "failed to read .env: unterminated quoted value Clave=SECRETO_CENTINELA" >&2; exit 1; }
        exit 0 ;;
      *" config --services"*)
        [ "${SERVICIOS_FALLA:-0}" = 1 ] && { echo "failed to read .env: unterminated quoted value Clave=SECRETO_CENTINELA" >&2; exit 1; }
        if [ -n "${REAPARECE_ANTERIOR:-}" ]; then
          echo true > "$(c "$REAPARECE_ANTERIOR")/en_marcha"
        fi
        case "$*" in *staging*) printf 'migrador\ndb\nseq\n' ;; *) printf 'migrador\ndb\ncaddy\nseq\n' ;; esac ;;
      *" config")   # configuración efectiva: la forma real la mide compose-techos-memoria.tests.sh
        if [ "${CONFIG_FALLA:-0}" = 1 ]; then echo "línea ilegible: SECRETO_CENTINELA" >&2; exit 1; fi
        predeterminada='      EnvioCorreo__Modo: Abierto'
        case "$*" in *staging*) predeterminada='      EnvioCorreo__Modo: Cerrado' ;; esac
        sed '/^$/d' <<YAML
name: caemanager
services:
  app-azul:
    container_name: caemanager-app-azul
    environment:
      ASPNETCORE_URLS: http://+:8080
      Clave__Secreta: SECRETO_CENTINELA
${CORREO_AZUL-$predeterminada}
    image: caemanager:x
  app-verde:
    container_name: caemanager-app-verde
    environment:
      ASPNETCORE_URLS: http://+:8080
      Clave__Secreta: SECRETO_CENTINELA
${CORREO_VERDE-$predeterminada}
    image: caemanager:x
  migrador:
    environment:
      EnvioCorreo__Modo: Abierto
networks:
  app-verde:
    environment:
      EnvioCorreo__Modo: Abierto
YAML
        ;;
      *" up "*" caddy")   # transición: recrear Caddy con el montaje
        mkdir -p "$(c caemanager-caddy)"; echo "/etc/caddy/Caddyfile /etc/caddy/ranuras /data" > "$(c caemanager-caddy)/montajes" ;;
      *" up "*)
        if [ "${SALIDA_PRIVADA:-0}" = 1 ]; then
          echo MARCA_COMPOSE
          [ -f /proc/$$/fd/1 ] || exit 1
        fi
        [ -z "${RECREAR:-}" ] || echo otro-id > "$(c "$RECREAR")/id"
        if [[ "$*" == *" -f - up "* ]]; then
          cat > "$ESTADO/montaje"
          dir="$(awk '/^        source: / {print $2}' "$ESTADO/montaje")"
          [[ "$dir" == /tmp/talveg-04.* && -d "$dir" ]] || exit 1
          echo "$dir" > "$ESTADO/directorio-04"
          # Sin MIGRA, el fallo simulado precede al consumo de la marca.
          [ "${COMPOSE_FALLA:-0}" = 0 ] || [ -n "${MIGRA:-}" ] || exit 1
          # Ejecutar la sección real del entrypoint, sin /data, gosu ni aplicación.
          sed -n '/^# Inicio de la declaración Inbound 04/,/^# Fin de la declaración Inbound 04/p' "$ENTRADA" |
            sed "s|/run/talveg-relevo|$dir|g" > "$ESTADO/entrada"
          echo 'echo "${PGOPTIONS##*=}"' >> "$ESTADO/entrada"
          PGOPTIONS='-c talveg.inbound_04=cerrada' sh "$ESTADO/entrada" --preparar-arranque > "$ESTADO/declaracion-04" || exit 1
          if sh "$ESTADO/entrada" --preparar-arranque >/dev/null 2>&1; then exit 1; fi
        else
          echo "${TALVEG_INBOUND_04:-ausente}" > "$ESTADO/declaracion-04"
        fi
        [ -n "${MIGRA:-}" ] && echo "$MIGRA" > "$ESTADO/historia"
        if [ -n "${CORTE_EN_UP:-}" ]; then
          p=$PPID
          if [[ "$*" == *" -f - up "* ]]; then
            # El montaje se limpia en un subshell. La señal va al relevo.
            p=$(awk '/^PPid/ { print $2 }' "/proc/$PPID/status") || exit 1
            cmp -s "/proc/$PPID/cmdline" "/proc/$p/cmdline" || exit 1
          fi
          [ "$p" -gt 1 ] && tr '\0' ' ' < "/proc/$p/cmdline" | grep -q '^bash .* desplegar ' || exit 1
          kill -"$CORTE_EN_UP" "$p" || exit 1
        fi
        [ "${COMPOSE_FALLA:-0}" = 1 ] && exit 1
        todo="$*"; ranura="${todo##* app-}"; pref=caemanager-app; case "$*" in *staging*) pref=caemanager-staging-app ;; esac
        d="$(c "$pref-$ranura")"; mkdir -p "$d"; echo true > "$d/en_marcha"; nuevo_id > "$d/id"
        if [ "${COMPOSE_NO_CAMBIA:-0}" = 1 ]; then echo "caemanager:otra" > "$d/imagen"; else echo "caemanager:$IMAGEN_TAG" > "$d/imagen"; fi
        [ "${FALLO_ESPERA:-0}" = 1 ] && exit 1 ;;
    esac ;;
  start)
    nombre="${*: -1}"
    [ "${START_FALLA:-}" = "$nombre" ] && exit 1
    echo true > "$(c "$nombre")/en_marcha" ;;
  stop)
    nombre="${*: -1}"
    [ "${STOP_CUELGA:-}" = "$nombre" ] && sleep 30
    [ "${STOP_FALLA:-}" = "$nombre" ] && exit 1
    [ "${STOP_NO_PARA:-}" = "$nombre" ] && exit 0   # sale con 0 y el contenedor sigue vivo
    [ "${STOP_PIERDE_ESTADO:-}" = "$nombre" ] && { : > "$(c "$nombre")/estado_perdido"; exit 0; }
    [ "${STOP_ELIMINA:-}" = "$nombre" ] && { rm -rf "$(c "$nombre")"; exit 0; }
    reinicia_si_toca "$nombre"
    [ -d "$(c "$nombre")" ] && echo false > "$(c "$nombre")/en_marcha" ;;
  kill)
    nombre="${*: -1}"
    [ "${KILL_FALLA:-}" = "$nombre" ] && exit 1
    reinicia_si_toca "$nombre"
    [ -d "$(c "$nombre")" ] && echo false > "$(c "$nombre")/en_marcha" ;;
  update)
    nombre="${*: -1}"
    [ "${UPDATE_FALLA:-}" = "$nombre" ] && exit 1
    if [ -d "$(c "$nombre")" ]; then
      case "$2" in
        --restart=no) : > "$(c "$nombre")/sin_reinicio" ;;
        --restart=unless-stopped) rm -f "$(c "$nombre")/sin_reinicio" ;;
        *) exit 1 ;;
      esac
    fi ;;
  rm) rm -rf "$(c "$2")" ;;
  # Una línea por cada salida del contenedor: ninguna debe llegar a la salida
  # del guion, solo al fichero del volcado.
  logs) echo "LINEA_DE_LOG_CENTINELA $*"; echo "ERROR_DE_LOG_CENTINELA $*" >&2 ;;
esac
exit 0
EOF
cat > "$TMP/bin/df" <<'EOF'
#!/bin/bash
printf 'S 1B Used Available Use Mounted\nx 0 0 %s 0 /\n' "${LIBRE:-9000000000}"
EOF
cat > "$TMP/bin/systemd-run" <<'EOF'
#!/bin/bash
echo "systemd-run $*" >> "$LOG"
[ "${SYSTEMD_FALLA:-0}" = 1 ] && exit 1
exit 0
EOF
cat > "$TMP/bin/systemctl" <<'EOF'
#!/bin/bash
echo "systemctl $*" >> "$LOG"
EOF
cat > "$TMP/bin/flock" <<'EOF'
#!/bin/bash
echo "flock $*" >> "$LOG"
[ "${FLOCK_FALLA:-0}" = 1 ] && exit 1
exit 0
EOF
chmod +x "$TMP/bin/"*
export PATH="$TMP/bin:$PATH" LOG="$TMP/log" ESTADO="$TMP/estado"
export ENTRADA="$AQUI/../docker-entrypoint.sh"
export RAIZ_DESPLIEGUE="$TMP/raiz" DIR_RANURAS="$TMP/ranuras" DRENAJE_INTERVALO=0 RELEVO_ESPERA_PARADA=0
# Las mutaciones corren una copia del guion fuera de deploy/: el volcado se fija aquí.
export DIR_COPIAS_RELEVO="$TMP/copias"
export VOLCADO_LOGS_GUION="$AQUI/volcado-logs.sh" DIR_VOLCADOS="$TMP/volcados"
mkdir -p "$RAIZ_DESPLIEGUE/deploy/local"
{ cat "$AQUI/local/Caddyfile"; echo "# MARCA_CHECKOUT"; } > "$RAIZ_DESPLIEGUE/deploy/local/Caddyfile"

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
contiene() { case "$2" in *"$1"*) echo si ;; *) echo "no: $2" ;; esac; }
ranuras() { grep -h '^to ' "$DIR_RANURAS/$1.caddy" 2>/dev/null || echo "<sin fichero>"; }
log() { cat "$LOG"; }
# contenedor NOMBRE IMAGEN [en_marcha] [conexiones...]
contenedor() {
  local d="$ESTADO/c/$1"; mkdir -p "$d"
  echo "caemanager:$2" > "$d/imagen"; echo "${3:-true}" > "$d/en_marcha"; echo "id-$1" > "$d/id"
  shift 3 2>/dev/null || shift $#
  printf '%s\n' "${@:-0}" > "$d/conexiones"
}
# Estado limpio: Caddy ya con el montaje, sin ficheros de ranuras.
limpio() {
  rm -rf "$ESTADO" "$DIR_RANURAS"; mkdir -p "$ESTADO/c/caemanager-caddy"
  echo "/etc/caddy/Caddyfile /etc/caddy/ranuras /data" > "$ESTADO/c/caemanager-caddy/montajes"
  echo true > "$ESTADO/c/caemanager-caddy/en_marcha"; echo id-caddy > "$ESTADO/c/caemanager-caddy/id"
  : > "$LOG"
}
fichero() { mkdir -p "$DIR_RANURAS"; printf '# prueba\n%s\n' "$2" > "$DIR_RANURAS/$1.caddy"; }
# sin_guarda SHA|CONTENEDOR: esa imagen o ese contenedor no lleva la etiqueta.
sin_guarda() { mkdir -p "$ESTADO/sin-guarda"; : > "$ESTADO/sin-guarda/$1"; }
relevo() { # [VAR=valor ...] -- ARGS
  local vars=()
  while [ "$1" != "--" ]; do vars+=("$1"); shift; done; shift
  # timeout: un drenaje que no puede retirar (activa no sana) sigue en bucle a
  # propósito; en un test eso no puede colgar la suite.
  # SIGPIPE por defecto, como lo deja sshd: el ejecutor de la CI lo hereda ignorado, y
  # bash no puede capturar una señal que ya estaba ignorada al arrancar.
  salida=$(timeout 20 env --default-signal=PIPE "${vars[@]}" bash "$GUION" "$@" 2>&1); codigo=$?
}
en_marcha() { cat "$ESTADO/c/$1/en_marcha" 2>/dev/null || echo "<no existe>"; }

echo "contrato con el Caddyfile y los compose"
CADDYFILE="$AQUI/local/Caddyfile"
for e in produccion staging; do
  comprobar "el Caddyfile importa el fichero de ranuras de $e" 1 "$(grep -cx "		import /etc/caddy/ranuras/$e.caddy" "$CADDYFILE")"
done
comprobar "el compose de producción monta DIR_RANURAS por defecto en /etc/caddy/ranuras" 1 \
  "$(grep -cx '      - /var/lib/talveg/caddy-ranuras:/etc/caddy/ranuras' "$AQUI/local/docker-compose.produccion.yml")"
comprobar "Caddy arranca con el Caddyfile aprobado si existe (no --resume, no el del checkout)" "1 0" \
  "$(grep -c 'c=/etc/caddy/Caddyfile; \[ -f /etc/caddy/ranuras/Caddyfile.aprobado \] && c=/etc/caddy/ranuras/Caddyfile.aprobado;' "$AQUI/local/docker-compose.produccion.yml") $(grep -v '^[[:space:]]*#' "$AQUI/local/docker-compose.produccion.yml" | grep -c -- '--resume')"
comprobar "el aprobado se guarda en el directorio que Caddy monta" 1 \
  "$(grep -cx 'caddyfile_aprobado() { echo "$DIR_RANURAS/Caddyfile.aprobado"; }' "$GUION")"
comprobar "Caddy crea al arrancar los ficheros que falten, con los contenedores anteriores a P1-F2" "1 1" \
  "$(grep -c "\[ -f /etc/caddy/ranuras/produccion.caddy \] || echo 'to caemanager-app:8080' > /etc/caddy/ranuras/produccion.caddy;" "$AQUI/local/docker-compose.produccion.yml") $(grep -c "\[ -f /etc/caddy/ranuras/staging.caddy \] || echo 'to caemanager-staging-app:8080' > /etc/caddy/ranuras/staging.caddy;" "$AQUI/local/docker-compose.produccion.yml")"
comprobar "el valor por defecto de DIR_RANURAS es ese directorio" 1 \
  "$(grep -cx 'DIR_RANURAS="${DIR_RANURAS:-/var/lib/talveg/caddy-ranuras}"' "$GUION")"
cierre="$(sed -n 's/^\tstream_close_delay \([0-9]*\)m$/\1/p; s/^\tstream_close_delay \([0-9]*\)h$/\1*60/p' "$CADDYFILE")"; cierre="$(( ${cierre:-0} ))"
max_prod="$(sed -n 's/^DRENAJE_MAX_PRODUCCION="${DRENAJE_MAX_PRODUCCION:-\([0-9]*\)}"$/\1/p' "$GUION")"
max_stg="$(sed -n 's/^DRENAJE_MAX_STAGING="${DRENAJE_MAX_STAGING:-\([0-9]*\)}"$/\1/p' "$GUION")"
comprobar "stream_close_delay es de al menos 12 h (cada recarga fuerza una reconexión al vencer): ${cierre:-?} min" si "$([ "$cierre" -ge 720 ] && echo si || echo no)"
comprobar "stream_close_delay (${cierre:-?} min) supera los drenajes máximos (${max_prod:-?} s, ${max_stg:-?} s)" si \
  "$([ -n "$cierre" ] && [ -n "$max_prod" ] && [ -n "$max_stg" ] && [ $(( cierre * 60 )) -gt "$max_prod" ] && [ $(( cierre * 60 )) -gt "$max_stg" ] && echo si || echo no)"
comprobar "el Caddyfile fija la afinidad por cookie con respaldo a la primera" 1 "$(grep -cx '	lb_policy cookie talveg_ranura {' "$CADDYFILE")"
comprobar "  y fallback first" 1 "$(grep -cx '		fallback first' "$CADDYFILE")"
for f in docker-compose.produccion.yml docker-compose.staging.yml; do
  pref=caemanager-app; [ "$f" = docker-compose.staging.yml ] && pref=caemanager-staging-app
  comprobar "$f: app-azul es $pref-azul, y las dos ranuras llevan perfil ranura" "1 2" \
    "$(grep -cx "    container_name: $pref-azul" "$AQUI/local/$f") $(grep -cx '    profiles: \["ranura"\]' "$AQUI/local/$f")"
  comprobar "$f: app-verde extiende app-azul como $pref-verde" 1 \
    "$(grep -A3 -x '  app-verde:' "$AQUI/local/$f" | grep -c "container_name: $pref-verde")"
  verde="$(sed -n '/^  app-verde:$/,/^  [a-z]/p' "$AQUI/local/$f")"
  comprobar "$f: app-verde repite perfil y espera al migrador (extends no los hereda en todo Compose)" "1 1" \
    "$(printf '%s\n' "$verde" | grep -c '    profiles: \["ranura"\]') $(printf '%s\n' "$verde" | grep -c 'condition: service_completed_successfully')"
  comprobar "$f: ya no queda el servicio app ni su contenedor único" "0 0" \
    "$(grep -cx '  app:' "$AQUI/local/$f") $(grep -cx "    container_name: $pref" "$AQUI/local/$f")"
done
comprobar "caddy ya no depende de la app" 0 "$(grep -A2 -x '    depends_on:' "$AQUI/local/docker-compose.produccion.yml" | grep -cx '      - app')"

echo "argumentos"
for args in "" "desplegar" "desplegar produccion" "desplegar pre $A" "desplegar produccion corto" "activa" "activa x" "recargar" "recargar x" "drenar produccion c i" "drenar produccion c i x" "otra"; do
  limpio; relevo -- $args
  comprobar "'$args' rechazado sin tocar nada" "2 0" "$codigo $(grep -c '^docker compose' "$LOG")"
done

echo "activa"
limpio; relevo -- activa produccion
comprobar "sin fichero ni contenedor: sale con 1" 1 "$codigo"
limpio; contenedor caemanager-app "$A"; relevo -- activa produccion
comprobar "sin fichero: el contenedor anterior a P1-F2 si corre" "0 caemanager-app" "$codigo $salida"
limpio; contenedor caemanager-app "$A" false; relevo -- activa produccion
comprobar "sin fichero y el anterior parado: sale con 1" 1 "$codigo"
limpio; fichero staging "to caemanager-staging-app-verde:8080 caemanager-staging-app-azul:8080"; relevo -- activa staging
comprobar "con fichero: la primera dirección, sin puerto" "0 caemanager-staging-app-verde" "$codigo $salida"

echo "desplegar: transición desde un solo contenedor (producción)"
limpio; contenedor caemanager-app "$C"; contenedor caemanager-staging-app "$C"
echo "/etc/caddy/Caddyfile /data" > "$ESTADO/c/caemanager-caddy/montajes"
relevo -- desplegar produccion "$A"
comprobar "sale con 0" 0 "$codigo"
comprobar "la nueva es azul y la anterior drena detrás" "to caemanager-app-azul:8080 caemanager-app:8080" "$(ranuras produccion)"
comprobar "crea el fichero de staging con lo que sirve staging" "to caemanager-staging-app:8080" "$(ranuras staging)"
comprobar "recrea Caddy con el montaje, desde el compose de producción" si \
  "$(contiene "docker compose -f docker-compose.produccion.yml up -d --no-deps --no-build caddy" "$(log)")"
l_caddy="$(grep -n 'up -d --no-deps --no-build caddy' "$LOG" | head -1 | cut -d: -f1)"
l_up="$(grep -n ' app-azul IMAGEN_TAG' "$LOG" | head -1 | cut -d: -f1)"
l_rec="$(grep -n '^RECARGA' "$LOG" | tail -1 | cut -d: -f1)"
comprobar "orden: Caddy con montaje < up de la ranura < recarga" si \
  "$([ -n "$l_caddy" ] && [ -n "$l_up" ] && [ -n "$l_rec" ] && [ "$l_caddy" -lt "$l_up" ] && [ "$l_up" -lt "$l_rec" ] && echo si || echo "no ($l_caddy/$l_up/$l_rec)")"
comprobar "up sin build, esperando a sano, de los servicios sin perfil y la ranura nueva" si \
  "$(contiene "docker compose -f docker-compose.produccion.yml up -d --wait --wait-timeout 180 --no-build migrador db caddy seq app-azul IMAGEN_TAG=$A" "$(log)")"
comprobar "nunca nombra la ranura activa ni el servicio app en el up" 0 "$(grep ' up ' "$LOG" | grep -cE ' app-verde| app( |$)')"
comprobar "Caddy recarga con la nueva primero" si \
  "$(contiene "RECARGA produccion=[to caemanager-app-azul:8080 caemanager-app:8080]" "$(log)")"
comprobar "lanza el drenaje del anterior como unidad de systemd" si \
  "$(contiene "systemd-run --unit talveg-drenaje-produccion --collect --quiet" "$(log)")"
comprobar "  con su id y el máximo de producción" si "$(contiene "drenar produccion caemanager-app id-caemanager-app 1800" "$(log)")"
comprobar "el anterior sigue en marcha (drena, no se corta)" true "$(en_marcha caemanager-app)"

echo "desplegar: relevo normal y ranura que aún drena"
limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo -- desplegar produccion "$B"
comprobar "azul activa: la nueva es verde" "0 to caemanager-app-verde:8080 caemanager-app-azul:8080" "$codigo $(ranuras produccion)"
comprobar "no recrea Caddy si ya tiene el montaje" 0 "$(grep -c 'no-deps --no-build caddy' "$LOG")"
comprobar "no toca el fichero del otro entorno" "to caemanager-staging-app-azul:8080" "$(ranuras staging)"
l_stop_unidad="$(grep -n 'systemctl stop talveg-drenaje-produccion' "$LOG" | tail -1 | cut -d: -f1)"; l_run="$(grep -n '^systemd-run' "$LOG" | tail -1 | cut -d: -f1)"
comprobar "para el drenaje anterior justo antes de lanzar el nuevo (no al empezar)" si \
  "$([ -n "$l_stop_unidad" ] && [ -n "$l_run" ] && [ "$l_stop_unidad" -lt "$l_run" ] && [ "$(grep -n ' up -d --wait' "$LOG" | head -1 | cut -d: -f1)" -lt "$l_stop_unidad" ] && echo si || echo no)"
contenedor caemanager-app-verde "$B"   # la siguiente: verde activa, azul aún drenando
relevo -- desplegar produccion "$C"
comprobar "la ranura que drenaba se saca de Caddy antes de recrearla" si \
  "$(contiene "RECARGA produccion=[to caemanager-app-verde:8080]" "$(log)")"
l_saca="$(grep -n 'RECARGA produccion=\[to caemanager-app-verde:8080\]' "$LOG" | tail -1 | cut -d: -f1)"
l_up="$(grep -n ' app-azul IMAGEN_TAG='"$C" "$LOG" | head -1 | cut -d: -f1)"
comprobar "  y eso va antes del up" si "$([ -n "$l_saca" ] && [ -n "$l_up" ] && [ "$l_saca" -lt "$l_up" ] && echo si || echo "no ($l_saca/$l_up)")"
comprobar "  y termina con azul activa y verde drenando" "0 to caemanager-app-azul:8080 caemanager-app-verde:8080" "$codigo $(ranuras produccion)"

echo "desplegar: relevo a la MISMA imagen (cambio de configuración, p. ej. P1-F3)"
limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo -- desplegar produccion "$A"
comprobar "arranca la otra ranura con la misma imagen y drena la anterior" \
  "0 to caemanager-app-verde:8080 caemanager-app-azul:8080 caemanager:$A" \
  "$codigo $(ranuras produccion) $(cat "$ESTADO/c/caemanager-app-verde/imagen")"
comprobar "  la anterior sigue en marcha, drenando" true "$(en_marcha caemanager-app-azul)"

echo "desplegar: saliente huérfana (su drenaje murió, p. ej. tras reiniciar el VPS)"
limpio; contenedor caemanager-app-azul "$A"; contenedor caemanager-app "$C"
fichero produccion "to caemanager-app-azul:8080 caemanager-app:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo -- desplegar produccion "$B"
comprobar "se retira (y, por ser anterior a P1-F2, se borra)" "0 <no existe>" "$codigo $(en_marcha caemanager-app)"
comprobar "  y el fichero queda con la nueva y la que servía" "to caemanager-app-verde:8080 caemanager-app-azul:8080" "$(ranuras produccion)"
comprobar "  la que servía sigue en marcha, drenando" true "$(en_marcha caemanager-app-azul)"
limpio; contenedor caemanager-app-azul "$A" false; contenedor caemanager-app "$C"
fichero produccion "to caemanager-app-azul:8080 caemanager-app:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo COMPOSE_FALLA=1 -- desplegar produccion "$B"
comprobar "con la primera muerta, la saliente viva pasa a activa y sigue sirviendo aunque la nueva falle" "1 true to caemanager-app:8080" \
  "$codigo $(en_marcha caemanager-app) $(ranuras produccion)"

echo "desplegar: la activa murió y la saliente sigue viva (Caddy ya sirve por ella)"
limpio; contenedor caemanager-app-verde "$B" false; contenedor caemanager-app-azul "$A"
fichero produccion "to caemanager-app-verde:8080 caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo -- desplegar produccion "$C"
comprobar "la nueva va en la ranura de la muerta y la viva queda detrás" "0 to caemanager-app-verde:8080 caemanager-app-azul:8080 caemanager:$C" \
  "$codigo $(ranuras produccion) $(cat "$ESTADO/c/caemanager-app-verde/imagen")"
comprobar "  la viva no se recrea ni se para" "true caemanager:$A" "$(en_marcha caemanager-app-azul) $(cat "$ESTADO/c/caemanager-app-azul/imagen")"
limpio; contenedor caemanager-app-verde "$B" false; contenedor caemanager-app-azul "$A"
fichero produccion "to caemanager-app-verde:8080 caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo COMPOSE_FALLA=1 -- desplegar produccion "$C"
comprobar "  y si la nueva no llega a sana, la viva sigue sirviendo" "1 true" "$codigo $(en_marcha caemanager-app-azul)"

echo "qué Caddyfile se recarga (Caddy es uno para los dos entornos)"
limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo -- desplegar produccion "$B"
comprobar "producción recarga el del checkout" "FUENTE MARCA_CHECKOUT" "$(grep '^FUENTE' "$LOG" | tail -1)"
comprobar "  y lo guarda como aprobado" 1 "$(grep -c 'MARCA_CHECKOUT' "$DIR_RANURAS/Caddyfile.aprobado" 2>/dev/null || echo 0)"
limpio; contenedor caemanager-staging-app-azul "$A"; fichero staging "to caemanager-staging-app-azul:8080"; fichero produccion "to caemanager-app-azul:8080"
printf '# MARCA_APROBADO\n' > "$DIR_RANURAS/Caddyfile.aprobado"
relevo -- desplegar staging "$B"
comprobar "staging recarga el aprobado, nunca el del checkout" "FUENTE MARCA_APROBADO 0" \
  "$(grep '^FUENTE' "$LOG" | sort -u | tr '\n' ' ' | sed 's/ $//') $(grep -c 'MARCA_CHECKOUT' "$DIR_RANURAS/Caddyfile.aprobado")"
limpio; contenedor caemanager-app-verde "$B"; contenedor caemanager-app-azul "$A" true 0 0
fichero produccion "to caemanager-app-verde:8080 caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
printf '# MARCA_APROBADO\n' > "$DIR_RANURAS/Caddyfile.aprobado"
relevo -- drenar produccion caemanager-app-azul id-caemanager-app-azul 1800
comprobar "el fin de un drenaje recarga el aprobado (el checkout puede ser de staging)" "FUENTE MARCA_APROBADO" "$(grep '^FUENTE' "$LOG" | tail -1)"

echo "desplegar: la activa corre pero NO está sana y la saliente sí (revisión de Codex)"
limpio; contenedor caemanager-app-azul "$A"; echo unhealthy > "$ESTADO/c/caemanager-app-azul/salud"; contenedor caemanager-app "$C"
fichero produccion "to caemanager-app-azul:8080 caemanager-app:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo COMPOSE_FALLA=1 -- desplegar produccion "$B"
comprobar "la sana se conserva como activa y, si la nueva falla, sigue sirviendo" "1 true to caemanager-app:8080" \
  "$codigo $(en_marcha caemanager-app) $(ranuras produccion)"
limpio; contenedor caemanager-app-azul "$A"; echo unhealthy > "$ESTADO/c/caemanager-app-azul/salud"; contenedor caemanager-app "$C"
fichero produccion "to caemanager-app-azul:8080 caemanager-app:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo -- desplegar produccion "$B"
comprobar "  y si la nueva llega a sana, la nueva va en la ranura de la no sana y la sana drena" \
  "0 to caemanager-app-azul:8080 caemanager-app:8080 caemanager:$B" "$codigo $(ranuras produccion) $(cat "$ESTADO/c/caemanager-app-azul/imagen")"

echo "salientes anteriores: se paran DESPUÉS de conmutar, nunca antes"
limpio; contenedor caemanager-app-azul "$A"; contenedor caemanager-app "$C"
fichero produccion "to caemanager-app-azul:8080 caemanager-app:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo COMPOSE_FALLA=1 -- desplegar produccion "$B"
comprobar "si la nueva no llega a sana, la saliente anterior sigue en marcha y en Caddy" "1 true to caemanager-app-azul:8080 caemanager-app:8080" \
  "$codigo $(en_marcha caemanager-app) $(ranuras produccion)"

limpio; contenedor caemanager-app-azul "$A"; contenedor caemanager-app "$C"
fichero produccion "to caemanager-app-azul:8080 caemanager-app:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo RECARGA_FALLA=1 -- desplegar produccion "$B"
comprobar "si Caddy rechaza la conmutación, la saliente anterior sigue en marcha y el fichero vuelve a estar como antes" \
  "1 true to caemanager-app-azul:8080 caemanager-app:8080" "$codigo $(en_marcha caemanager-app) $(ranuras produccion)"

limpio; contenedor caemanager-app-verde "$B"; contenedor caemanager-app-azul "$A"
fichero produccion "to caemanager-app-verde:8080 caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
printf '# MARCA_APROBADO\n' > "$DIR_RANURAS/Caddyfile.aprobado"
relevo COMPOSE_FALLA=1 -- desplegar produccion "$C"
comprobar "sacar la ranura libre antes del up recarga el APROBADO; si el up falla, el aprobado no cambia" \
  "1 FUENTE MARCA_APROBADO 0 1" \
  "$codigo $(grep '^FUENTE' "$LOG" | sort -u | tr '\n' ' ' | sed 's/ $//') $(grep -c 'MARCA_CHECKOUT' "$DIR_RANURAS/Caddyfile.aprobado") $(grep -c 'MARCA_APROBADO' "$DIR_RANURAS/Caddyfile.aprobado")"

limpio; contenedor caemanager-app-verde "$B"; contenedor caemanager-app-azul "$A"
fichero produccion "to caemanager-app-verde:8080 caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo COMPOSE_FALLA=1 -- desplegar produccion "$C"
comprobar "sin aprobado, la recarga previa al up usa el Caddyfile con el que corre Caddy y no crea aprobado" \
  "1 FUENTE CONTENEDOR no to caemanager-app-verde:8080" \
  "$codigo $(grep '^FUENTE' "$LOG" | sort -u | tr '\n' ' ' | sed 's/ $//') $([ -f "$DIR_RANURAS/Caddyfile.aprobado" ] && echo si || echo no) $(ranuras produccion)"

echo "fallos que antes acababan en éxito (errexit no actúa a la izquierda de || y &&)"
limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo SYSTEMD_FALLA=1 -- desplegar produccion "$B"
comprobar "systemd-run falla: se avisa de que no hay drenaje" si "$(contiene "no se pudo lanzar el drenaje de caemanager-app-azul" "$salida")"
comprobar "  y no dice «lanzado»" 0 "$(printf '%s\n' "$salida" | grep -c 'Drenaje de caemanager-app-azul lanzado')"
limpio; contenedor caemanager-app-verde "$B"; contenedor caemanager-app-azul "$A" true 0 0
fichero produccion "to caemanager-app-verde:8080 caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
salida=$(STOP_FALLA=caemanager-app-azul timeout 3 bash "$GUION" drenar produccion caemanager-app-azul id-caemanager-app-azul 0 2>&1); codigo=$?
comprobar "docker stop falla al retirar: no dice «retirado» y sigue reintentando (timeout)" "124 0 true" \
  "$codigo $(printf '%s\n' "$salida" | grep -c 'retirado de produccion') $(en_marcha caemanager-app-azul)"

echo "Caddyfile aprobado: arranque, fallo de recarga y recargar"
limpio; contenedor caemanager-staging-app-azul "$A"; fichero staging "to caemanager-staging-app-azul:8080"; fichero produccion "to caemanager-app-azul:8080"
relevo -- desplegar staging "$B"
comprobar "sin aprobado (arranque): usa el del checkout, lo guarda como aprobado y avisa" "FUENTE MARCA_CHECKOUT 1 si" \
  "$(grep '^FUENTE' "$LOG" | tail -1) $(grep -c 'MARCA_CHECKOUT' "$DIR_RANURAS/Caddyfile.aprobado" 2>/dev/null || echo 0) $(contiene "no hay Caddyfile aprobado" "$salida")"
limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo RECARGA_FALLA=1 -- desplegar produccion "$B"
comprobar "si Caddy rechaza la recarga, el Caddyfile no queda como aprobado" "1 no" \
  "$codigo $([ -f "$DIR_RANURAS/Caddyfile.aprobado" ] && echo si || echo no)"
limpio; fichero produccion "to caemanager-app-verde:8080"; fichero staging "to caemanager-staging-app-azul:8080"
printf '# MARCA_APROBADO\n' > "$DIR_RANURAS/Caddyfile.aprobado"
relevo -- recargar produccion
comprobar "recargar: recarga con el aprobado" "0 FUENTE MARCA_APROBADO" "$codigo $(grep '^FUENTE' "$LOG" | tail -1)"

echo "transición: el Caddyfile se valida antes de recrear Caddy"
limpio; contenedor caemanager-app "$C"; echo "/etc/caddy/Caddyfile /data" > "$ESTADO/c/caemanager-caddy/montajes"
relevo VALIDA_FALLA=1 -- desplegar produccion "$A"
comprobar "no valida: no se recrea Caddy, no se arranca ranura y sigue el contenedor único" "0 0 true" \
  "$(grep -c 'no-deps --no-build caddy' "$LOG") $(grep -c ' app-azul IMAGEN_TAG' "$LOG") $(en_marcha caemanager-app)"
comprobar "  y el despliegue falla" si "$([ "$codigo" -ne 0 ] && echo si || echo no)"

echo "transición: el .env de producción se valida en silencio antes de recrear Caddy"
limpio; contenedor caemanager-app "$C"; echo "/etc/caddy/Caddyfile /data" > "$ESTADO/c/caemanager-caddy/montajes"
relevo CONFIG_Q_FALLA=1 -- desplegar produccion "$A"
comprobar "no se lee: no se recrea Caddy, falla, y el error de Compose (cita el .env) no sale" "0 si 0" \
  "$(grep -c 'no-deps --no-build caddy' "$LOG") $([ "$codigo" -ne 0 ] && echo si || echo no) $(printf '%s\n' "$salida" | grep -c 'SECRETO_CENTINELA')"

echo "desplegar: la lista de servicios ilegible no saca el error de Compose"
limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo SERVICIOS_FALLA=1 -- desplegar produccion "$B"
comprobar "sale con 1, sin up y sin el error de Compose" "1 0 0" \
  "$codigo $(grep -c ' up -d --wait' "$LOG") $(printf '%s\n' "$salida" | grep -c 'SECRETO_CENTINELA')"

echo "desplegar: staging"
limpio; contenedor caemanager-staging-app-verde "$A"; fichero staging "to caemanager-staging-app-verde:8080"; fichero produccion "to caemanager-app-azul:8080"
relevo -- desplegar staging "$B"
comprobar "usa su compose y su .env, y la ranura libre" si \
  "$(contiene "docker compose -f docker-compose.staging.yml --env-file .env.staging up -d --wait --wait-timeout 180 --no-build migrador db seq app-azul IMAGEN_TAG=$B" "$(log)")"
comprobar "fichero de staging con la nueva primero" "to caemanager-staging-app-azul:8080 caemanager-staging-app-verde:8080" "$(ranuras staging)"
comprobar "no toca producción" "to caemanager-app-azul:8080" "$(ranuras produccion)"
comprobar "drenaje con el máximo de staging" si "$(contiene "drenar staging caemanager-staging-app-verde id-caemanager-staging-app-verde 300" "$(log)")"

echo "desplegar: fallos"
limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
rm -rf "$DIR_VOLCADOS"
relevo COMPOSE_FALLA=1 -- desplegar produccion "$B"
comprobar "la nueva no llega a sana: sale con 1" 1 "$codigo"
comprobar "  Caddy sigue en la de antes y no se recarga" "to caemanager-app-azul:8080 0" "$(ranuras produccion) $(grep -c '^RECARGA' "$LOG")"
comprobar "  sin drenaje" 0 "$(grep -c '^systemd-run' "$LOG")"
comprobar "  vuelca los logs de la nueva" si "$(contiene "docker logs --tail 300 caemanager-app-verde" "$(log)")"
volcado="$(find "$DIR_VOLCADOS" -maxdepth 1 -type f -name '*-produccion-bbbbbbb-ranura-*.log' 2>/dev/null | head -1)"
comprobar "  los logs van a un fichero 0600 del VPS" "600 si" \
  "$(stat -c '%a' "$volcado" 2>/dev/null || echo "<sin fichero>") $(grep -q 'LINEA_DE_LOG_CENTINELA logs --tail 300 caemanager-app-verde' "$volcado" 2>/dev/null && echo si || echo no)"
comprobar "  y no salen por la salida del guion (llega al log público del run)" 0 \
  "$(printf '%s\n' "$salida" | grep -c 'CENTINELA')"
comprobar "  la salida da la ruta del volcado" si "$(contiene "$volcado" "$salida")"
comprobar "  por defecto, el volcado-logs.sh de al lado del guion" 1 \
  "$(grep -cxF 'VOLCADO_LOGS_GUION="${VOLCADO_LOGS_GUION:-$(dirname "$GUION_RELEVO")/volcado-logs.sh}"' "$GUION")"

limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo COMPOSE_NO_CAMBIA=1 -- desplegar produccion "$B"
comprobar "la ranura nueva no corre la imagen pedida: sale con 1 sin conmutar" "1 to caemanager-app-azul:8080" "$codigo $(ranuras produccion)"

limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"
relevo ERROR_TRAS_IMAGEN=caemanager-app-verde -- desplegar produccion "$B"
comprobar "inspect devuelve la imagen pedida pero falla, sin posterior ni conmutación" "1 1 0 0 false" \
  "$codigo $(grep -cx 'NO APTO IMAGEN' <<< "$salida") $(grep -c '^posterior ' "$LOG") $(grep -c '^RECARGA' "$LOG") $(en_marcha caemanager-app-verde)"

limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo RECARGA_FALLA=1 -- desplegar produccion "$B"
comprobar "Caddy rechaza la conmutación: sale con 1" 1 "$codigo"
comprobar "  restaura el fichero con la de antes" "to caemanager-app-azul:8080" "$(ranuras produccion)"
comprobar "  para la nueva y deja la de antes en marcha" "false true" "$(en_marcha caemanager-app-verde) $(en_marcha caemanager-app-azul)"
comprobar "  sin drenaje" 0 "$(grep -c '^systemd-run' "$LOG")"
comprobar "  sin confirmación de la restauración, queda pendiente retirar la candidata" si \
  "$([ -f "$DIR_RANURAS/.produccion-retirada-pendiente" ] && echo si)"
: > "$LOG"
relevo RECARGA_FALLA=1 -- desplegar produccion "$B"
comprobar "  tampoco la reutiliza mientras Caddy no confirme la retirada" "1 0" "$codigo $(grep -c ' up -d --wait' "$LOG")"
: > "$LOG"
relevo -- desplegar produccion "$B"
comprobar "  el reintento repone el reinicio antes de la posterior" "0 si" \
  "$codigo $(awk '/^docker update --restart=unless-stopped caemanager-app-verde / {u=NR} /^posterior / {p=NR} END {if (u && u<p) print "si"}' "$LOG")"

limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"
relevo RECARGA_FALLA=1 STOP_FALLA=caemanager-app-verde -- desplegar produccion "$B"
comprobar "si falla stop tras el rechazo de Caddy, fuerza la parada y comprueba el reinicio" "1 false 1 1" \
  "$codigo $(en_marcha caemanager-app-verde) $(grep -c '^docker kill caemanager-app-verde ' "$LOG") $(grep -cx 'NO APTO CONMUTACION' <<< "$salida")"

limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"
relevo FALLO_ESPERA=1 -- desplegar produccion "$B"
comprobar "si falla la espera tras arrancar la candidata, la para sin publicar ni drenar" "1 false true 0 1" \
  "$codigo $(en_marcha caemanager-app-verde) $(en_marcha caemanager-app-azul) $(grep -Ec '^(posterior |RECARGA|systemd-run)' "$LOG") $(grep -cx 'NO APTO ARRANQUE' <<< "$salida")"

limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
export MV_REAL
MV_REAL="$(command -v mv)"
cat > "$TMP/bin/mv" <<'EOF'
#!/bin/bash
[ "${*: -1}" != "$DIR_RANURAS/produccion.caddy" ] || exit 1
exec "$MV_REAL" "$@"
EOF
chmod +x "$TMP/bin/mv"
relevo -- desplegar produccion "$B"
rm "$TMP/bin/mv"
comprobar "si falla la publicación del fichero tras la posterior, limpia el temporal y para la candidata" \
  "1 1 1 0 false to caemanager-app-azul:8080 0" \
  "$codigo $(grep -c '^posterior ' "$LOG") $(grep -cx 'NO APTO RANURAS' <<< "$salida") $(grep -c '^RECARGA' "$LOG") $(en_marcha caemanager-app-verde) $(ranuras produccion) $(find "$DIR_RANURAS" -name '.produccion.*' | wc -l)"

limpio; fichero staging "to caemanager-staging-app-azul:8080"
relevo -- desplegar produccion "$A"
comprobar "sin ninguna ranura en marcha: arranca azul sola" "0 to caemanager-app-azul:8080" "$codigo $(ranuras produccion)"
comprobar "  y no hay nada que drenar" 0 "$(grep -c '^systemd-run' "$LOG")"

echo "desplegar: guarda de envío de correo (C-04)"
# escenario_correo ENTORNO: azul activa en los dos entornos y Caddy SIN el
# montaje, para ver que abortar tampoco recrea Caddy.
escenario_correo() {
  limpio; contenedor caemanager-app-azul "$A"; contenedor caemanager-staging-app-azul "$A"
  fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
  echo "/etc/caddy/Caddyfile /data" > "$ESTADO/c/caemanager-caddy/montajes"
}
sin_tocar_nada() { # ENTORNO: la huella de un relevo abortado antes de empezar
  local e=$1 pref=caemanager-app
  [ "$e" = staging ] && pref=caemanager-staging-app
  echo "$(grep -c ' up ' "$LOG") $(grep -c '^RECARGA' "$LOG") $(grep -c '^systemd-run' "$LOG") $(ranuras "$e") $(en_marcha $pref-azul)"
}
echo "compatibilidad de lectores Inbound antes del migrador"
M5=20261229010300_AnadeCorreccionEvidenciasInbound
M6=20261229010310_LimitaAccesoAlPeriodoEnLaEmpresa
M7=20261229010322_LimitaAccesoALaParticipacionDeLaEmpleadora
for destino in "$M5,$M6" "$M5,$M6,$M7"; do
  escenario_correo
  relevo "EF_DESTINO=$destino" -- desplegar staging "$B"
  comprobar "M6/M7 con el lector de plazas de main aborta sin migrar" "1 0 0 0 to caemanager-staging-app-azul:8080 true" "$codigo $(sin_tocar_nada staging)"
  comprobar "indica el mínimo para contar las plazas" si "$(contiene 'cupo de 02A' "$salida")"
  echo "$M5" > "$ESTADO/c/caemanager-staging-app-azul/migraciones"
  relevo "EF_DESTINO=$destino" -- desplegar staging "$B"
  comprobar "02A ya separa cupo y acceso" 0 "$codigo"
done
M8=20261229010335_AnadeSelloYControlDeAusenciaInbound
ef03="$M5,$M6,$M7"
ef04="$ef03,$M8"
escenario_correo
echo "$ef03" > "$ESTADO/c/caemanager-app-azul/migraciones"
relevo "EF_DESTINO=$ef04" -- desplegar produccion "$B"
comprobar "M8 con 03 activa aborta antes del migrador" "1 0 0 0 to caemanager-app-azul:8080 true" "$codigo $(sin_tocar_nada produccion)"
comprobar "avisa de la ranura que hay que retirar" si "$(contiene 'Retira caemanager-app-azul' "$salida")"
echo "$ef04" > "$ESTADO/c/caemanager-app-azul/migraciones"
contenedor caemanager-app-verde "$C"
echo "$ef03" > "$ESTADO/c/caemanager-app-verde/migraciones"
relevo "EF_DESTINO=$ef04" -- desplegar produccion "$B"
comprobar "un circuito saliente 03 sigue siendo incompatible aunque Caddy no lo anuncie" "1 0 0 0 to caemanager-app-azul:8080 true" "$codigo $(sin_tocar_nada produccion)"
echo false > "$ESTADO/c/caemanager-app-verde/en_marcha"
relevo "EF_DESTINO=$ef04" -- desplegar produccion "$B"
comprobar "04 a 04 con 03 parada permite el relevo" 0 "$codigo"
escenario_correo
echo false > "$ESTADO/c/caemanager-staging-app-azul/en_marcha"
contenedor caemanager-staging-db x
echo t > "$ESTADO/historia"
relevo "EF_DESTINO=$ef04" -- desplegar staging "$B"
comprobar "04 puede arrancar tras la retirada de 03" 0 "$codigo"
escenario_correo
relevo 'EF_DESTINO=<no value>' -- desplegar produccion "$B"
comprobar "inventario de destino ausente impide iniciar el migrador" "1 0 0 0 to caemanager-app-azul:8080 true" "$codigo $(sin_tocar_nada produccion)"
escenario_correo
echo '<no value>' > "$ESTADO/c/caemanager-app-azul/migraciones"
relevo "EF_DESTINO=$ef04" -- desplegar produccion "$B"
comprobar "inventario de la activa ausente impide el cruce" "1 0 0 0 to caemanager-app-azul:8080 true" "$codigo $(sin_tocar_nada produccion)"

echo "comprobación antes de cualquier intervención"
for caso in 'RESPUESTA_PREVIA=' 'RESPUESTA_PREVIA=NO APTO\n' 'RESPUESTA_PREVIA=APTO\n\n' 'RESPUESTA_PREVIA=APTO\n83' 'ESTADO_PREVIA=1'; do
  escenario_correo
  relevo "$caso" -- desplegar produccion "$B"
  comprobar "rechaza $caso antes de Docker, sin publicar detalles" "1 NO APTO PREVIA previa produccion $B" "$codigo $salida $(log)"
done
escenario_correo
mv "$TMP/comprobacion-previa.sh" "$TMP/guardada.sh"
relevo -- desplegar staging "$B"
comprobar "sin guion no toca nada" "1 NO APTO PREVIA 0" "$codigo $salida $(wc -l < "$LOG")"
mv "$TMP/guardada.sh" "$TMP/comprobacion-previa.sh"

echo "comprobación posterior al migrador, antes de publicar la nueva"
limpio; contenedor caemanager-app-azul "$A"; fichero produccion "# sin direcciones"
relevo -- desplegar produccion "$B"
comprobar "si el fichero no identifica las ranuras, no recrea la que puede estar sirviendo" "1 true 0 1" \
  "$codigo $(en_marcha caemanager-app-azul) $(grep -c ' up -d --wait' "$LOG") $(grep -cx 'NO APTO RETIRADA' <<< "$salida")"
limpio; contenedor caemanager-app-azul "$A"; contenedor caemanager-app-verde "$C"
fichero produccion "to caemanager-app-azul:8080 caemanager-app-verde:8080"
relevo RECARGA_FALLA=1 -- desplegar produccion "$B"
comprobar "si Caddy aún puede enviar tráfico a la candidata, no la recrea" \
  "1 0 0 to caemanager-app-azul:8080 caemanager-app-verde:8080" \
  "$codigo $(grep -c ' up -d --wait' "$LOG") $(grep -c '^posterior ' "$LOG") $(ranuras produccion)"
: > "$LOG"
relevo ESTADO_POSTERIOR=1 -- desplegar produccion "$B"
comprobar "el reintento retira la candidata antes del up y no la vuelve a publicar" "1 si to caemanager-app-azul:8080" \
  "$codigo $(awk '/^RECARGA/ { n++ } /^RECARGA produccion=\[to caemanager-app-azul:8080\]/ { r=NR }
    / up -d --wait/ { m=NR } /^posterior / { p=NR }
    END { if (n==1 && r && r<m && m<p) print "si" }' "$LOG") $(ranuras produccion)"
limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"
: > "$DIR_RANURAS/.produccion-retirada-pendiente"
relevo RECARGA_FALLA=1 -- desplegar produccion "$B"
comprobar "una retirada interrumpida exige recarga aunque el fichero ya no anuncie la candidata" "1 0 1" \
  "$codigo $(grep -c ' up -d --wait' "$LOG") $(grep -cx 'NO APTO RETIRADA' <<< "$salida")"
relevo -- desplegar produccion "$B"
comprobar "al confirmar la retirada se puede repetir el relevo" "0 si" \
  "$codigo $([ ! -e "$DIR_RANURAS/.produccion-retirada-pendiente" ] && echo si)"
limpio; contenedor caemanager-app-azul "$A" false; fichero produccion "to caemanager-app-azul:8080"
relevo ESTADO_POSTERIOR=1 -- desplegar produccion "$B"
comprobar "sin activa, la dirección antigua tampoco publica la candidata al arrancar" "1 si false" \
  "$codigo $(awk '/^RECARGA produccion=\[to sin-ranura.invalid:8080\]/ { r=NR }
    / up -d --wait/ { m=NR } /^posterior / { p=NR }
    END { if (r && r<m && m<p) print "si" }' "$LOG") $(en_marcha caemanager-app-azul)"
for entorno in staging produccion; do
  escenario_correo
  relevo -- desplegar "$entorno" "$B"
  comprobar "$entorno solo conmuta tras la posterior del mismo SHA y ranura" "0 si" \
    "$codigo $(awk -v buscada="posterior $entorno $B verde" '
      / up -d --wait/ { m=NR } $0==buscada { p=NR; n++ } /^RECARGA/ { r=NR }
      END { if (n==1 && m && m<p && p<r) print "si" }' "$LOG")"
done
for caso in 'RESPUESTA_POSTERIOR=' 'RESPUESTA_POSTERIOR=NO APTO\n' 'RESPUESTA_POSTERIOR=APTO\n\n' \
            'RESPUESTA_POSTERIOR=APTO\nDETALLE_CENTINELA' 'ESTADO_POSTERIOR=1' 'ESTADO_POSTERIOR=124'; do
  escenario_correo
  relevo "$caso" -- desplegar produccion "$B"
  comprobar "rechaza $caso sin conmutar ni drenar, para solo la candidata" "1 to caemanager-app-azul:8080 true false 0 0" \
    "$codigo $(ranuras produccion) $(en_marcha caemanager-app-azul) $(en_marcha caemanager-app-verde) $(grep -c '^RECARGA' "$LOG") $(grep -c '^systemd-run' "$LOG")"
  comprobar "  solo el veredicto de la posterior llega al registro público" "1 0" \
    "$(grep -cx 'NO APTO POSTERIOR' <<< "$salida") $(grep -c DETALLE_CENTINELA <<< "$salida")"
done
escenario_correo
relevo COMPOSE_FALLA=1 -- desplegar produccion "$B"
comprobar "si falla Compose no se ejecuta la posterior" "1 0" "$codigo $(grep -c '^posterior ' "$LOG")"
escenario_correo
relevo ESTADO_POSTERIOR=1 STOP_FALLA=caemanager-app-verde KILL_FALLA=caemanager-app-verde -- desplegar produccion "$B"
comprobar "si la candidata no se detiene, se distingue el fallo sin conmutar" "1 1 0 true" \
  "$codigo $(grep -cx 'NO APTO PARADA' <<< "$salida") $(grep -c '^RECARGA' "$LOG") $(en_marcha caemanager-app-verde)"
escenario_correo
relevo ESTADO_POSTERIOR=1 UPDATE_FALLA=caemanager-app-verde -- desplegar produccion "$B"
comprobar "una parada con reinicio aún habilitado no se da por segura" "1 1 0 false" \
  "$codigo $(grep -cx 'NO APTO PARADA' <<< "$salida") $(grep -c '^RECARGA' "$LOG") $(en_marcha caemanager-app-verde)"

echo "salto de 02A a 04: parada, copia y recuperación"
ef05="$M5,$M6,$M7,$M8"
AZUL=caemanager-app-azul
# La activa es 02A y la imagen nueva trae 04.
escenario_salto() { escenario_correo; contenedor caemanager-db x; contenedor caemanager-staging-db x; rm -rf "$DIR_COPIAS_RELEVO"; echo "$M5" > "$ESTADO/c/$AZUL/migraciones"; echo "$M5" > "$ESTADO/c/caemanager-staging-app-azul/migraciones"; }
salto() { relevo "EF_DESTINO=$ef05" "$@" -- desplegar produccion "$B"; }
copias() { find "$DIR_COPIAS_RELEVO" -name base.dump 2>/dev/null | wc -l; }
restos() { find "$DIR_COPIAS_RELEVO" -mindepth 1 2>/dev/null | wc -l; }
ups() { grep -c ' up -d --wait' "$LOG"; }
linea() { grep -n -m1 -- "$1" "$LOG" | cut -d: -f1; }

escenario_salto; salto
comprobar "para, copia, migra y conmuta" "0 false true to caemanager-app-verde:8080 1" "$codigo $(en_marcha $AZUL) $(en_marcha caemanager-app-verde) $(ranuras produccion) $(copias)"
comprobar "  en ese orden: parada, copia, lectura entera y migrador" si \
  "$([ "$(linea "stop -t 30 $AZUL")" -lt "$(linea pg_dump)" ] && [ "$(linea pg_dump)" -lt "$(linea 'file=/dev/null')" ] && [ "$(linea 'file=/dev/null')" -lt "$(linea ' up -d --wait')" ] && echo si || echo no)"
comprobar "  la parada no deja drenaje" 0 "$(grep -c '^systemd-run' "$LOG")"
comprobar "  la copia es solo de quien despliega" "700 700 600" \
  "$(stat -c %a "$DIR_COPIAS_RELEVO") $(stat -c %a "$DIR_COPIAS_RELEVO"/*) $(stat -c %a "$DIR_COPIAS_RELEVO"/*/base.dump)"
comprobar "  la salida no da la ruta ni el nombre de la copia" 0 "$(printf '%s\n' "$salida" | grep -cE "$DIR_COPIAS_RELEVO|base\.dump")"
comprobar "  no toca el otro entorno" true "$(en_marcha caemanager-staging-app-azul)"
comprobar "  repite en frío antes de migrar" 2 "$(grep -c '^previa produccion' "$LOG")"
escenario_salto; salto FALLO_FRIO=1
comprobar "el dato cambió durante la parada, no migra y recupera la anterior" "1 0 true 1" \
  "$codigo $(ups) $(en_marcha $AZUL) $(copias)"
escenario_salto; relevo "EF_DESTINO=$ef05" -- desplegar staging "$B"
comprobar "en staging, igual, con su base y sin tocar producción" "0 false true si" \
  "$codigo $(en_marcha caemanager-staging-app-azul) $(en_marcha $AZUL) $(contiene 'exec caemanager-staging-db timeout -k 10 600 pg_dump' "$(log)")"

echo " solo en ese salto"
for caso in "de 04 a 04|$ef05|$ef05" "de 02A a 02A|$M5|$M5" "sin ninguna de ellas|20260101000000_Anterior|20260101000000_Anterior"; do
  IFS='|' read -r nombre antes_ despues_ <<< "$caso"
  escenario_correo; rm -rf "$DIR_COPIAS_RELEVO"; echo "$antes_" > "$ESTADO/c/$AZUL/migraciones"
  relevo "EF_DESTINO=$despues_" -- desplegar produccion "$B"
  comprobar "$nombre: relevo sin corte ni copia" "0 true 1 0 0" "$codigo $(en_marcha $AZUL) $(grep -c '^systemd-run' "$LOG") $(grep -c 'docker stop' "$LOG") $(restos)"
done
for caso in "anterior a 02A|20260101000000_Anterior" "ilegible|<no value>" "con el salto a medias|$M5,$M6"; do
  escenario_salto; echo "${caso#*|}" > "$ESTADO/c/$AZUL/migraciones"; salto
  comprobar "activa ${caso%%|*}: aborta sin parar ni copiar" "1 0 0 0 to $AZUL:8080 true 0" "$codigo $(sin_tocar_nada produccion) $(restos)"
done
escenario_salto; contenedor caemanager-app-verde "$C"; salto
comprobar "una saliente que no admite el salto: aborta sin parar a ninguna" "1 0 true true" "$codigo $(ups) $(en_marcha $AZUL) $(en_marcha caemanager-app-verde)"
escenario_salto; contenedor caemanager-app-verde "$C"; echo "$M5" > "$ESTADO/c/caemanager-app-verde/migraciones"; contenedor caemanager-app "$C"; echo "$M5" > "$ESTADO/c/caemanager-app/migraciones"; salto
comprobar "para también las salientes 02A" "0 false false" "$codigo $(en_marcha $AZUL) $(en_marcha caemanager-app)"

echo " antes de parar"
for caso in "sin sitio|LIBRE=1000" "tamaño exacto, sin margen|LIBRE=1073742824" "base que no responde|BASE_FALLA=1" "servicios ilegibles|SERVICIOS_FALLA=1"; do
  escenario_salto; salto "${caso#*|}"
  comprobar "${caso%%|*}: sale con 1 sin parar nada" "1 0 true 0 0" "$codigo $(ups) $(en_marcha $AZUL) $(grep -c 'docker stop' "$LOG") $(restos)"
done

echo " falla antes de la primera migración: vuelve la anterior"
for caso in "pg_dump falla|COPIA_FALLA=1" "copia vacía|COPIA_VACIA=1" "índice sin la historia|INDICE_MALO=1" "copia que no se lee entera|LECTURA_FALLA=1"; do
  escenario_salto; salto "${caso#*|}"
  comprobar "${caso%%|*}: no migra, no deja restos y vuelve la anterior" "1 0 true to $AZUL:8080 0" "$codigo $(ups) $(en_marcha $AZUL) $(ranuras produccion) $(restos)"
done
comprobar "  recupera la política de reinicio" si "$(contiene "docker update --restart=unless-stopped $AZUL" "$(log)")"
escenario_salto; salto COPIA_FALLA=1
comprobar "  no imprime el error de pg_dump" 0 "$(printf '%s\n' "$salida" | grep -c CENTINELA)"
escenario_salto; salto "STOP_FALLA=$AZUL" "KILL_FALLA=$AZUL"
comprobar "no se puede parar: no copia ni migra, y sigue sirviendo" "1 0 true 0" "$codigo $(ups) $(en_marcha $AZUL) $(grep -c pg_dump "$LOG")"
escenario_salto; salto "UPDATE_FALLA=$AZUL"
comprobar "sin desactivar el reinicio no se para, copia ni migra" "1 true 0 0 0" \
  "$codigo $(en_marcha $AZUL) $(grep -c "stop -t 30 $AZUL" "$LOG") $(grep -c pg_dump "$LOG") $(ups)"
escenario_salto; salto "REAPARECE_EN_COPIA=$AZUL"
comprobar "si reaparece 02A durante la copia se aborta antes del migrador" "1 0 true 1" "$codigo $(ups) $(en_marcha $AZUL) $(copias)"
escenario_salto; salto COMPOSE_FALLA=1
comprobar "el up falla sin migrar: vuelve la anterior y se conserva la copia" "1 true to $AZUL:8080 1" "$codigo $(en_marcha $AZUL) $(ranuras produccion) $(copias)"
comprobar "  para el migrador y lee la historia después" si \
  "$(contiene "restart=no caemanager-migrador" "$(log)")"
comprobar "  no mata las sesiones ajenas" 0 "$(grep -c pg_terminate_backend "$LOG")"
escenario_salto; salto FALLO_ESPERA=1 STOP_FALLA=caemanager-app-verde KILL_FALLA=caemanager-app-verde
comprobar "si la candidata no se puede parar, detiene el migrador sin arrancar la anterior" "1 false 0 1 1" \
  "$codigo $(en_marcha "$AZUL") $(grep -c 'docker start' "$LOG") $(grep -cx 'NO APTO PARADA' <<< "$salida") $(grep -c 'restart=no caemanager-migrador' "$LOG")"
escenario_salto; salto "RECREAR=$AZUL" COMPOSE_FALLA=1
comprobar "una ranura sustituida no se recupera por nombre" "1 0" "$codigo $(grep -c 'docker start' "$LOG")"
escenario_salto; salto HISTORIA_DIVERGENTE=1 COMPOSE_FALLA=1
comprobar "sin M6 pero con historia distinta de la anterior, no arranca" "1 false 0" \
  "$codigo $(en_marcha $AZUL) $(grep -c 'docker start' "$LOG")"
escenario_salto; salto ERROR_TRAS_FILA=1
comprobar "un error tras la fila no acredita el esquema" "1 true 0" "$codigo $(en_marcha $AZUL) $(ups)"
escenario_salto; salto SALIDA_PRIVADA=1
comprobar "la espera y la recarga son independientes de la tubería SSH" "0 0" \
  "$codigo $(grep -cE 'MARCA_COMPOSE|MARCA_RECARGA' <<< "$salida")"
registro="$(grep -l MARCA_COMPOSE "$DIR_VOLCADOS"/*-salto-produccion-*.log | head -1)"
comprobar "las dos salidas se guardan juntas en privado" "600 2" \
  "$(stat -c %a "$registro") $(grep -cE 'MARCA_COMPOSE|MARCA_RECARGA' "$registro")"
escenario_salto; salto "DIR_VOLCADOS=$LOG"
comprobar "sin registro privado no inicia la parada" "1 true 0" "$codigo $(en_marcha $AZUL) $(ups)"
for senal in TERM HUP INT PIPE; do
  escenario_salto; salto "CORTE_EN_COPIA=$senal"
  comprobar "cortado con $senal durante la copia: vuelve la anterior" "1 0 true" "$codigo $(ups) $(en_marcha $AZUL)"
  escenario_salto; salto "CORTE_EN_UP=$senal" COMPOSE_FALLA=1
  comprobar "$senal y up fallido sin migrar conserva la recuperación" "1 true 0" "$codigo $(en_marcha $AZUL) $(grep -c '^RECARGA' "$LOG")"
  for fase in UP RECARGA; do
    escenario_salto; salto "CORTE_EN_$fase=$senal" MIGRA=t
    comprobar "$senal en $fase con la nueva sana termina la conmutación y conserva el fallo" \
      "1 false true 1 1 to caemanager-app-verde:8080 0" \
      "$codigo $(en_marcha $AZUL) $(en_marcha caemanager-app-verde) $(ups) $(grep -c '^RECARGA produccion=\[to caemanager-app-verde:8080\]' "$LOG") $(ranuras produccion) $(grep -c 'docker start' "$LOG")"
  done
done
escenario_salto; salto CORTE_EN_UP=TERM COMPOSE_FALLA=1 MIGRA=t
comprobar "señal y migración parcial no reactivan 02A" "1 false 0" "$codigo $(en_marcha $AZUL) $(grep -c 'docker start' "$LOG")"
salto CORTE_EN_UP=HUP MIGRA=t
comprobar "la reanudación interrumpida retira la dirección antigua y conmuta una sola vez sin repetir la copia" "1 true 1 si" \
  "$codigo $(en_marcha $AZUL) $(copias) $(awk '
    /^RECARGA produccion=\[to sin-ranura.invalid:8080\]/ { retirada=NR; retiros++; next }
    / up -d --wait/ { m=NR }
    /^posterior produccion .* azul$/ { p=NR }
    /^RECARGA produccion=\[to caemanager-app-azul:8080\]/ { publicada=NR; publicaciones++; next }
    /^RECARGA/ { otra=1 }
    END { if (!otra && retiros==1 && publicaciones==1 && retirada<m && m<p && p<publicada) print "si" }' "$LOG")"
escenario_salto; salto COMPOSE_FALLA=1 RELEVO_ESPERA_SALUD=1 "START_FALLA=$AZUL"
comprobar "la anterior no arranca: sale con 1 y lo dice" "1 si" "$codigo $(contiene 'no volvió a estar sana' "$salida")"

echo " falla después, o no se sabe: se queda parada"
for caso in "una migración aplicada|MIGRA=t" "historia ilegible|MIGRA=" "sesión todavía abierta|SESIONES=1"; do
  escenario_salto; [ "${caso#*|}" = "MIGRA=" ] && set -- "MIGRA=?" || set -- "${caso#*|}"
  salto COMPOSE_FALLA=1 "$1"
  comprobar "${caso%%|*}: sale con 1 y la anterior no vuelve" "1 false 0 si" "$codigo $(en_marcha $AZUL) $(grep -c 'docker start' "$LOG") $(contiene 'queda PARADO' "$salida")"
done
escenario_salto; mkdir -p "$ESTADO/c/caemanager-migrador"; echo true > "$ESTADO/c/caemanager-migrador/en_marcha"
salto COMPOSE_FALLA=1 STOP_FALLA=caemanager-migrador KILL_FALLA=caemanager-migrador
comprobar "migrador que no se puede parar: la anterior no vuelve" "1 false" "$codigo $(en_marcha $AZUL)"
escenario_salto; salto MIGRA=t RECARGA_FALLA=1
comprobar "Caddy rechaza la conmutación con todo migrado: la anterior no vuelve" "1 false 0" "$codigo $(en_marcha $AZUL) $(grep -c 'docker start' "$LOG")"
escenario_salto; salto MIGRA=t RECARGA_TRANSITORIA=1
comprobar "una recarga transitoria tras migrar se recupera con la sana sin repetir el migrador" \
  "0 false 1 to caemanager-app-verde:8080" "$codigo $(en_marcha $AZUL) $(ups) $(ranuras produccion)"
escenario_salto; salto MIGRA=t RECARGA_TRANSITORIA=1 INSPECT_SALUD_FALLA=caemanager-app-verde
comprobar "sin confirmar la salud no vuelve a intentar conmutar" "1 false 0" \
  "$codigo $(en_marcha $AZUL) $(grep -c 'docker start' "$LOG")"
escenario_salto; salto MIGRA=t RECARGA_TRANSITORIA=1 ERROR_IMAGEN_REINTENTO=caemanager-app-verde
comprobar "sin confirmar la imagen no vuelve a intentar conmutar a la nueva" "1 false 0" \
  "$codigo $(en_marcha $AZUL) $(grep -c '^RECARGA produccion=\[to caemanager-app-verde:' "$LOG")"
escenario_salto; salto COMPOSE_FALLA=1 MIGRA=t; salto MIGRA=t SALIDA_PRIVADA=1
comprobar "repetir el despliegue termina el salto y conserva la única copia" "0 to $AZUL:8080 caemanager:$B true 1" "$codigo $(ranuras produccion) $(cat "$ESTADO/c/$AZUL/imagen") $(en_marcha $AZUL) $(copias)"
escenario_salto; salto COMPOSE_FALLA=1 MIGRA=t
salto COMPOSE_FALLA=1 MIGRA=t
comprobar "dos intentos fallidos no arrancan la versión anterior ni pisan la copia" \
  "1 false 0 1" "$codigo $(en_marcha $AZUL) $(grep -c 'docker start' "$LOG") $(copias)"
salto MIGRA=t RECARGA_TRANSITORIA=1
comprobar "se recupera hacia delante tras dos fallos sin repetir la copia" \
  "0 true caemanager:$B 1" "$codigo $(en_marcha $AZUL) $(cat "$ESTADO/c/$AZUL/imagen") $(copias)"

echo " nada vivo y el salto sin hacer (servidor cortado a medias)"
escenario_salto; echo false > "$ESTADO/c/$AZUL/en_marcha"; salto
comprobar "copia antes de migrar aunque no haya nada que parar" "0 1 si" \
  "$codigo $(copias) $([ "$(linea pg_dump)" -lt "$(linea ' up -d --wait')" ] && echo si || echo no)"
escenario_salto; echo false > "$ESTADO/c/$AZUL/en_marcha"; salto COPIA_FALLA=1
comprobar "  sin copia no migra" "1 0" "$codigo $(ups)"
escenario_salto; echo false > "$ESTADO/c/$AZUL/en_marcha"; salto BASE_FALLA=1
comprobar "  sin poder leer la base no migra" "1 0" "$codigo $(ups)"
escenario_salto; echo false > "$ESTADO/c/$AZUL/en_marcha"; salto SIN_HISTORIA=1
comprobar "  si desaparece la historia después de la previa no se migra" "1 0 0" "$codigo $(copias) $(ups)"
escenario_salto; echo false > "$ESTADO/c/$AZUL/en_marcha"; mv "$ESTADO/c/caemanager-db" "$ESTADO/base-ausente"; salto
comprobar "  si desaparece el contenedor tras la previa no se migra" "1 0 0" "$codigo $(copias) $(ups)"
escenario_salto; echo "$ef05" > "$ESTADO/c/$AZUL/migraciones"; salto BASE_FALLA=1
comprobar "de 04 a 04 no consulta la base" "0 0" "$codigo $(grep -c psql "$LOG")"

apertura=20261229030000_AbreEscrituraCertificadosInbound
declaracion=sin_anteriores_al_corte_3:caemanager
tanda6="$ef04,20261229010405_AnadeDestinatarioDocumentoInbound"
turnos7=(
  20261229020600_NormalizaIdentidadYProyectaRetirada
  20261229020700_CotejaAsignacionPendiente
  20261229020800_FijaRevisionDocumental
  20261229020900_ControlaGeneracionDeIdentidad
  20261229021100_ConservaDudaDePropiaActividad
)
# Las trece, en su orden: la primera es la que decide si se puede volver.
primera7=20261229020100_AnadeProcedenciaSugerida
tanda7="$tanda6,$primera7,20261229020200_ReservaResumenVencimientos,20261229020300_ConservaIdiomaYContenidoReclamacion,20261229020400_LeePerfilAsignadoYRetirada,20261229020500_LeeEquivalenciasPorNivel,${turnos7[0]},${turnos7[1]},${turnos7[2]},${turnos7[3]},20261229021000_IdentificaAltaDeContrato,${turnos7[4]},20261229021200_RetiraLecturasIniciales,$apertura"
ultima6=20261229010405_AnadeDestinatarioDocumentoInbound
comprobar "la tanda 7 del banco es la del código, sin ninguna de menos" "$tanda7" \
  "$tanda6,$(find "$AQUI/../src/CaeManager.Migrations.PostgreSQL/Migrations" -name '2026122902*.cs' -o -name '20261229030000*.cs' | grep -v Designer | sed 's#.*/##; s#\.cs$##' | LC_ALL=C sort | paste -sd,)"
VERDE=caemanager-app-verde

echo "salto de la tanda 6 a la 7"
# La activa es de la 6; la otra ranura quedó parada tras drenar, con el reinicio del compose.
escenario_7() {
  escenario_salto
  local pref
  for pref in caemanager-app caemanager-staging-app; do
    echo "$tanda6" > "$ESTADO/c/$pref-azul/migraciones"
    contenedor "$pref-verde" "$C" false; echo "$tanda6" > "$ESTADO/c/$pref-verde/migraciones"
    echo unless-stopped > "$ESTADO/c/$pref-verde/politica"
  done
  echo "$ultima6" > "$ESTADO/historia"
}
a7() { relevo "EF_DESTINO=$tanda7" "$@" -- desplegar produccion "$B"; }
escenario_7; a7 "MIGRA=$apertura"
comprobar "para, copia, migra, abre y conmuta sin nadie delante" "0 false true to $VERDE:8080 1 1 $declaracion" \
  "$codigo $(en_marcha $AZUL) $(en_marcha $VERDE) $(ranuras produccion) $(copias) $(ups) $(cat "$ESTADO/declaracion-04" 2>/dev/null)"
comprobar "  cuenta los contratos antes de parar y otra vez antes de copiar" si \
  "$([ "$(linea 'NoLoSe')" -lt "$(linea "stop -t 30 $AZUL")" ] && awk -v p="stop -t 30 $AZUL" 'index($0, p) { a = 1 } /pg_dump/ { exit !v } a && /NoLoSe/ { v = 1 }' "$LOG" && [ "$(linea pg_dump)" -lt "$(linea ' up -d --wait')" ] && echo si || echo no)"
comprobar "  quita el reinicio a la ranura que ya estaba parada, antes de migrar" si \
  "$([ "$(linea "update --restart=no $VERDE")" -lt "$(linea ' up -d --wait')" ] && echo si || echo no)"
comprobar "  la anterior no drena" 0 "$(grep -c '^systemd-run' "$LOG")"
comprobar "  no toca el otro entorno" true "$(en_marcha caemanager-staging-app-azul)"
escenario_7; relevo "EF_DESTINO=$tanda7" "MIGRA=$apertura" -- desplegar staging "$B"
comprobar "en staging, igual, sin tocar producción" "0 false true 1" "$codigo $(en_marcha caemanager-staging-app-azul) $(en_marcha $AZUL) $(copias)"
escenario_7; echo true > "$ESTADO/c/$VERDE/en_marcha"; a7 "MIGRA=$apertura"
comprobar "con las dos ranuras de la 6 vivas para las dos" "0 false si 1" \
  "$codigo $(en_marcha $AZUL) $(contiene "stop -t 30 $VERDE" "$(log)") $(copias)"

echo " contratos con la propia actividad sin resolver"
volcados_anteriores="$DIR_VOLCADOS"
export DIR_VOLCADOS="$ESTADO/privado"
recuento_privado() {
  local f
  for f in "$DIR_VOLCADOS"/*-salto-contratos-"$1"-*.log; do
    [ -f "$f" ] && [ "$(stat -c %a "$f")" = 600 ] && grep -Fxq "$2" "$f" || return 1
  done
  ! grep -Eq 'tiene [0-9]+ contratos|propia actividad|Contratos de demostración|Eliminados:|si la migración quedó a medias' <<< "$salida"
}
rechazo_contratos() {
  grep -Fxq 'NO APTO CONTRATOS' <<< "$salida" &&
    recuento_privado "$1" "Contratos de acceso con la propia actividad sin resolver: $2" &&
    recuento_privado "$1" "Eliminados: ${3:-0}" &&
    recuento_privado "$1" "Si la aplicación está operativa, resuelve los visibles en ella. Para los eliminados o si la migración quedó a medias, solicita revisión antes de repetir el despliegue." && echo si
}
for entorno in produccion staging; do
  pref=caemanager-app; [ "$entorno" = staging ] && pref=caemanager-staging-app
  escenario_7; echo 3 > "$ESTADO/con-duda"; relevo "EF_DESTINO=$tanda7" "ELIMINADOS_CON_DUDA=1" -- desplegar "$entorno" "$B"
  comprobar "$entorno: con tres, termina sin tocar nada" "1 0 0 0 to $pref-azul:8080 true 0 0 0" \
    "$codigo $(sin_tocar_nada "$entorno") $(grep -cE '^docker (stop|kill|update|start|rm)' "$LOG") $(restos) $(grep -c 'no-deps --no-build caddy' "$LOG")"
  comprobar "  y solo guarda el recuento en el registro privado" si "$(rechazo_contratos "$entorno" 3 1)"
done
for caso in "no se pueden contar|RECUENTO_FALLA=1" "la columna no se puede comprobar|COLUMNA_DUDA=" "la base no responde|BASE_FALLA=1"; do
  escenario_7; a7 "${caso#*|}"
  comprobar "${caso%%|*}: termina sin tocar nada" "1 0 0 0 to $AZUL:8080 true 0" "$codigo $(sin_tocar_nada produccion) $(grep -cE '^docker (stop|kill|update|start|rm)' "$LOG")"
done
escenario_7; printf '0\n2\n' > "$ESTADO/con-duda"; a7
comprobar "si aparecen entre el recuento y la parada, no copia ni migra y vuelve la anterior" "1 0 0 true to $AZUL:8080 si" \
  "$codigo $(grep -c pg_dump "$LOG") $(ups) $(en_marcha $AZUL) $(ranuras produccion) $(rechazo_contratos produccion 2)"
echo 0 > "$ESTADO/con-duda"; a7 "MIGRA=$apertura"
comprobar "  y una vez resueltos, repetir termina el salto" "0 true to $VERDE:8080 1" "$codigo $(en_marcha $VERDE) $(ranuras produccion) $(copias)"
escenario_7; echo 3 > "$ESTADO/con-duda"; relevo "EF_DESTINO=$tanda6" -- desplegar produccion "$B"
comprobar "un destino sin esa migración no los cuenta" "0 0" "$codigo $(grep -c NoLoSe "$LOG")"

echo " el contrato de la siembra de demostración, aceptado con la duda"
SEMILLA="$AQUI/../src/CaeManager.Infrastructure/Persistence/Seed/InboundDemoSeeder.cs"
for literal in 'Revisión de la instalación eléctrica de baja tensión.' 'Logística Delta Sur S.A. (Inbound demo)' 'Electricidad Ribera Baja S.L.'; do
  comprobar "la siembra sigue diciendo «$literal»" "si si" "$(grep -qF "$literal" "$SEMILLA" && echo si) $(grep -qF "$literal" "$GUION" && echo si)"
done
comprobar "y sigue siendo su único contrato con la duda" 1 "$(grep -rho 'PropiaActividadContrato\.NoLoSe' "$(dirname "$SEMILLA")" | wc -l)"
duda7() { local e=$1; shift; relevo "EF_DESTINO=$tanda7" "$@" -- desplegar "$e" "$B"; }
AZUL_7=caemanager-staging-app-azul
escenario_7; : > "$ESTADO/siembra-con-duda"; duda7 staging "MIGRA=$apertura"
comprobar "staging lo resuelve solo, tras la copia y antes de migrar" "0 1 si si" \
  "$codigo $(copias) $([ "$(linea pg_dump)" -lt "$(linea 'UPDATE public')" ] && [ "$(linea 'UPDATE public')" -lt "$(linea ' up -d --wait')" ] && echo si) $(recuento_privado staging 'Contratos de demostración con la propia actividad resuelta como «No»: 1' && echo si)"
escenario_7; : > "$ESTADO/siembra-con-duda"; echo 2 > "$ESTADO/con-duda"; duda7 staging
comprobar "  con otros dos que no son de la siembra, no toca nada y guarda el recuento en privado" "1 0 0 0 to $AZUL_7:8080 true 0 si" \
  "$codigo $(sin_tocar_nada staging) $(grep -c 'UPDATE public' "$LOG") $(rechazo_contratos staging 2)"
escenario_7; : > "$ESTADO/siembra-con-duda"; duda7 staging RESOLVER_FALLA=1
comprobar "  si no se puede resolver, no migra y vuelve la anterior" "1 0 true" "$codigo $(ups) $(en_marcha $AZUL_7)"
escenario_7; : > "$ESTADO/siembra-con-duda"; duda7 produccion
comprobar "  en producción no se escribe: no toca nada y lo cuenta" "1 0 0 0 to $AZUL:8080 true 0 si" \
  "$codigo $(sin_tocar_nada produccion) $(grep -c 'UPDATE public' "$LOG") $(rechazo_contratos produccion 1)"
escenario_7; duda7 staging "MIGRA=$apertura"
comprobar "  sin ninguno no se escribe" "0 0" "$codigo $(grep -c 'UPDATE public' "$LOG")"

echo " solo desde la tanda 6 exacta"
for caso in "sin la última de la 6|${tanda6%,*}" "con el salto a medias|$tanda6,$primera7" "con una migración que el destino no trae|$tanda6,20261229010500_Ajena" "ilegible|<no value>"; do
  escenario_7; echo "${caso#*|}" > "$ESTADO/c/$AZUL/migraciones"; a7
  comprobar "activa ${caso%%|*}: aborta sin parar ni copiar" "1 0 0 0 to $AZUL:8080 true 0" "$codigo $(sin_tocar_nada produccion) $(restos)"
done
escenario_7; contenedor copia-seis "$C"; echo "$tanda6" > "$ESTADO/c/copia-seis/migraciones"; echo 'copia-seis|caemanager_default' > "$ESTADO/redes"; a7
comprobar "una copia ajena de la 6 no se para: aborta" "1 true true 0 si" "$codigo $(en_marcha $AZUL) $(en_marcha copia-seis) $(ups) $(contiene 'Retira copia-seis' "$salida")"
escenario_7; echo "$tanda7" > "$ESTADO/c/$AZUL/migraciones"; echo "$apertura" > "$ESTADO/historia"; a7
comprobar "ya en la 7, una ranura de la 6 que puede reiniciarse aborta el relevo sin parar la que sirve" "1 true 0 si" \
  "$codigo $(en_marcha $AZUL) $(ups) $(contiene "Retira $VERDE" "$salida")"

echo " cortes y repetición"
for caso in "sin sitio|LIBRE=1000|0" "copia que falla|COPIA_FALLA=1|0" "up que falla antes de la primera|COMPOSE_FALLA=1|1"; do
  IFS='|' read -r nombre var copias_ <<< "$caso"
  escenario_7; a7 "$var"
  comprobar "$nombre: sigue o vuelve la 6" "1 true to $AZUL:8080 $copias_" "$codigo $(en_marcha $AZUL) $(ranuras produccion) $(copias)"
  a7 "MIGRA=$apertura"
  comprobar "  y repetir termina el salto" "0 false true to $VERDE:8080" "$codigo $(en_marcha $AZUL) $(en_marcha $VERDE) $(ranuras produccion)"
done
for senal in TERM HUP INT PIPE; do
  escenario_7; a7 "CORTE_EN_COPIA=$senal"
  comprobar "cortado con $senal durante la copia: vuelve la 6" "1 0 true" "$codigo $(ups) $(en_marcha $AZUL)"
done
escenario_7; a7 CORTE_EN_COPIA=KILL
comprobar "cortado con KILL durante la copia: queda parada y sin migrar" "0 false" "$(ups) $(en_marcha $AZUL)"
a7 COPIA_FALLA=1
comprobar "  repetir sin poder copiar no migra" 0 "$(ups)"
a7 "MIGRA=$apertura"
comprobar "  repetir copia antes de migrar y sirve la nueva" "0 1 si si" \
  "$codigo $(copias) $([ "$(linea 'NoLoSe')" -lt "$(linea ' up -d --wait')" ] && echo si) $(contiene "caemanager:$B" "$(cat "$ESTADO/c/caemanager-app-azul/imagen" "$ESTADO/c/$VERDE/imagen" 2>/dev/null)")"
for cortada in "$primera7" "${turnos7[1]}" 20261229021000_IdentificaAltaDeContrato 20261229021200_RetiraLecturasIniciales; do
  escenario_7; a7 COMPOSE_FALLA=1 "MIGRA=$cortada"
  comprobar "fallo tras ${cortada%%_*}: queda parada y la 6 no vuelve" "1 false 0 si" \
    "$codigo $(en_marcha $AZUL) $(grep -c 'docker start' "$LOG") $(contiene 'queda PARADO' "$salida")"
  a7 "MIGRA=$apertura"
  comprobar "  repetir sigue desde ahí y conserva la copia de antes de migrar" "0 1 2 $declaracion" "$codigo $(copias) $(ups) $(cat "$ESTADO/declaracion-04")"
done
escenario_7; a7 COMPOSE_FALLA=1 MIGRA=20261229021000_IdentificaAltaDeContrato; echo 1 > "$ESTADO/con-duda"; a7
comprobar "a medias y con un contrato sin resolver: no sigue y guarda el recuento" "1 1 si" "$codigo $(ups) $(rechazo_contratos produccion 1)"
export DIR_VOLCADOS="$volcados_anteriores"
escenario_7; a7 "REAPARECE_EN_COPIA=$AZUL"
comprobar "si la 6 reaparece durante la copia no se migra" "1 0" "$codigo $(ups)"
escenario_salto; echo "$M5" > "$ESTADO/historia"; a7 "MIGRA=$M6" COMPOSE_FALLA=1
comprobar "de 02A a la 7, con solo M6 aplicada, 02A no vuelve" "1 false 0" "$codigo $(en_marcha $AZUL) $(grep -c 'docker start' "$LOG")"

escenario_correo
echo "$tanda6" > "$ESTADO/c/$AZUL/migraciones"; echo false > "$ESTADO/c/$AZUL/en_marcha"
relevo "EF_DESTINO=$tanda7" POLITICA_REINICIO=unless-stopped -- desplegar produccion "$B"
comprobar "una ranura 6 con reinicio y sin base que copiar impide la apertura" "1 0" "$codigo $(ups)"
contenedor caemanager-db x
echo "$apertura" > "$ESTADO/historia"
relevo "EF_DESTINO=$tanda7" POLITICA_REINICIO=unless-stopped -- desplegar produccion "$B"
comprobar "con la base ya migrada tampoco se admite el reinicio de la tanda 6" "1 0" "$codigo $(ups)"
relevo "EF_DESTINO=$tanda7" -- desplegar produccion "$B"
comprobar "tras retirar la tanda 6, el migrador recibe la declaración" "0 1 $declaracion" \
  "$codigo $(ups) $(cat "$ESTADO/declaracion-04" 2>/dev/null)"
for turno in "${turnos7[@]}"; do
  escenario_correo
  echo "$tanda7" > "$ESTADO/c/$AZUL/migraciones"
  contenedor caemanager-app-verde "$C"
  echo "${tanda7/,$turno/}" > "$ESTADO/c/caemanager-app-verde/migraciones"
  relevo "EF_DESTINO=$tanda7" -- desplegar produccion "$B"
  comprobar "saliente sin $turno impide convivir" "1 0 si" "$codigo $(ups) $(contiene "$turno" "$salida")"
done
limpio
relevo "EF_DESTINO=$tanda7" -- desplegar produccion "$B"
comprobar "sin la base de la previa no se abre la tanda 7" "1 0" "$codigo $(ups)"
contenedor caemanager-db x
echo "$apertura" > "$ESTADO/historia"
relevo "EF_DESTINO=$tanda7" -- desplegar produccion "$B"
comprobar "sin ranuras con la tanda completa en la base" "0 1" "$codigo $(ups)"
echo "$tanda7" > "$ESTADO/c/$AZUL/migraciones"
: > "$LOG"
relevo "EF_DESTINO=$tanda7" -- desplegar produccion "$B"
comprobar "repetir el SHA de la tanda 7 admite al lector compatible" "0 1" "$codigo $(ups)"

turno11=20261230010000_HistorialMarcaIdentidadInbound
tanda8="$tanda7,$turno11"
escenario_correo
echo "$tanda7" > "$ESTADO/c/$AZUL/migraciones"
relevo "EF_DESTINO=$tanda8" -- desplegar produccion "$B"
comprobar "el turno 11 exige drenar la tanda 7 antes del migrador" "1 0 true si" \
  "$codigo $(ups) $(en_marcha "$AZUL") $(contiene B032 "$salida")"
escenario_correo
echo "$tanda8" > "$ESTADO/c/$AZUL/migraciones"
contenedor copia-siete "$C"
echo "$tanda7" > "$ESTADO/c/copia-siete/migraciones"
echo 'copia-siete|caemanager_default' > "$ESTADO/redes"
relevo "EF_DESTINO=$tanda8" -- desplegar produccion "$B"
comprobar "el turno 11 incluye lectores secundarios" "1 0 true si" \
  "$codigo $(ups) $(en_marcha copia-siete) $(contiene 'Retira copia-siete' "$salida")"
escenario_correo
echo false > "$ESTADO/c/$AZUL/en_marcha"
echo "$tanda7" > "$ESTADO/c/$AZUL/migraciones"
contenedor caemanager-db x
echo "$apertura" > "$ESTADO/historia"
relevo "EF_DESTINO=$tanda8" POLITICA_REINICIO=always -- desplegar produccion "$B"
comprobar "el turno 11 rechaza una tanda 7 que puede reiniciarse" "1 0" "$codigo $(ups)"
relevo "EF_DESTINO=$tanda8" "MIGRA=$turno11" -- desplegar produccion "$B"
comprobar "tras drenar la tanda 7 se puede migrar al turno 11" "0 1 $declaracion" \
  "$codigo $(ups) $(cat "$ESTADO/declaracion-04" 2>/dev/null)"

ultima8=20261230080000_PreparaCertificadoPosteriorInbound
inventario_ef="$(bash "$AQUI/listar-migraciones-ef.sh" "$AQUI/..")" || exit 1
[[ ",$inventario_ef," == *",$apertura,$turno11,"*",${ultima8},"* ]] || exit 1
inventario_7="${inventario_ef%%,$turno11,*}"
tanda8b="${inventario_ef%%,$ultima8*},$ultima8"
escenario_8() {
  escenario_salto
  echo "$inventario_7" > "$ESTADO/c/$AZUL/migraciones"
  echo "$inventario_7" > "$ESTADO/c/caemanager-staging-app-azul/migraciones"
  # El doble de historia sin huecos responde por la última migración aplicada.
  echo "${inventario_7##*,}" > "$ESTADO/historia"
}
escenario_8_drenado() { escenario_8; echo false > "$ESTADO/c/$AZUL/en_marcha"; }
a8() { relevo "EF_DESTINO=$tanda8b" "$@" -- desplegar produccion "$B"; }
escenario_8; a8 "MIGRA=$ultima8"
comprobar "de la 7 viva a 8B, para, copia y sirve solo la nueva" "0 false true to $VERDE:8080 1 1 $declaracion" \
  "$codigo $(en_marcha "$AZUL") $(en_marcha "$VERDE") $(ranuras produccion) $(copias) $(ups) $(cat "$ESTADO/declaracion-04" 2>/dev/null)"
comprobar "  retira el reinicio, para, verifica la copia y vuelve a comprobar antes de migrar" si \
  "$(awk -v a="$AZUL" 'index($0,"update --restart=no " a) { r=NR } index($0,"stop -t 30 " a) { s=NR }
      /pg_dump/ { d=NR } /file=\/dev\/null/ { l=NR } /^previa produccion/ { p=NR } / up -d --wait/ { m=NR }
      END { if (r && r<s && s<d && d<l && l<p && p<m) print "si" }' "$LOG")"
escenario_8; relevo "EF_DESTINO=$tanda8b" "MIGRA=$ultima8" -- desplegar staging "$B"
comprobar "de la 7 viva a 8B en staging no toca producción" "0 false true 1 1" \
  "$codigo $(en_marcha caemanager-staging-app-azul) $(en_marcha "$AZUL") $(copias) $(ups)"
escenario_8; contenedor "$VERDE" "$C"; echo "$inventario_7" > "$ESTADO/c/$VERDE/migraciones"
a8 "MIGRA=$ultima8"
comprobar "la 7 que drenaba también se para antes de copiar" "0 si 1" \
  "$codigo $([ "$(linea "stop -t 30 $VERDE")" -lt "$(linea pg_dump)" ] && echo si) $(copias)"
escenario_8_drenado; echo unless-stopped > "$ESTADO/c/$AZUL/politica"; a8 "MIGRA=$ultima8"
comprobar "la 7 parada pierde el reinicio antes de copiar" "0 si 1" \
  "$codigo $([ "$(linea "update --restart=no $AZUL")" -lt "$(linea pg_dump)" ] && echo si) $(copias)"
for fallo in COPIA_FALLA LECTURA_FALLA; do
  escenario_8; a8 "$fallo=1"
  comprobar "7 viva y $fallo, vuelve sin iniciar Compose" "1 0 0 true 1" \
    "$codigo $(ups) $(copias) $(en_marcha "$AZUL") $(grep -c "docker start $AZUL" "$LOG")"
done
escenario_8; a8 COMPOSE_FALLA=1
comprobar "sin migrar vuelve la 7 con su reinicio y su copia" "1 1 true 1 1" \
  "$codigo $(ups) $(en_marcha "$AZUL") $(grep -c "update --restart=unless-stopped $AZUL" "$LOG") $(copias)"
escenario_8; a8 FALLO_FRIO=1
comprobar "si falla la segunda previa, vuelve la 7 sin migrar" "1 0 true 1" "$codigo $(ups) $(en_marcha "$AZUL") $(copias)"
escenario_8; a8 "MIGRA=$ultima8" ESTADO_POSTERIOR=1
comprobar "si falla la posterior de 8B, conserva la copia sin reactivar la 7 ni publicar la nueva" "1 1 1 false false 0 0" \
  "$codigo $(ups) $(copias) $(en_marcha "$AZUL") $(en_marcha "$VERDE") $(grep -c 'docker start' "$LOG") $(grep -c '^RECARGA' "$LOG")"
escenario_8; a8 COMPOSE_FALLA=1 HISTORIA_DIVERGENTE=1
comprobar "una historia distinta impide recuperar la 7 aunque falte la primera de 8B" "1 false 0" \
  "$codigo $(en_marcha "$AZUL") $(grep -c 'docker start' "$LOG")"
for aplicada in "$turno11" "$ultima8"; do
  escenario_8; a8 COMPOSE_FALLA=1 "MIGRA=$aplicada"
  comprobar "tras $aplicada nunca vuelve la 7" "1 1 false 0 1" \
    "$codigo $(ups) $(en_marcha "$AZUL") $(grep -c 'docker start' "$LOG") $(copias)"
done
escenario_8; echo "${inventario_7/,$primera7/}" > "$ESTADO/c/$AZUL/migraciones"; a8
comprobar "un hueco en la 7 impide la parada automática" "1 true 0 0" "$codigo $(en_marcha "$AZUL") $(copias) $(ups)"
sin_primera_8b="${tanda8b/,$turno11/}"
inventario_6="${inventario_7%%,$primera7,*}"
esc_8_incompleta() {
  local GUION="$1" origen="${2:-$inventario_6}"
  escenario_8
  echo "$origen" > "$ESTADO/c/$AZUL/migraciones"
  echo "${origen##*,}" > "$ESTADO/historia"
  relevo "EF_DESTINO=$sin_primera_8b" "MIGRA=$ultima8" -- desplegar produccion "$B"
}
for anterior in "${inventario_7%%,$M6,*}" "$inventario_6"; do
  esc_8_incompleta "$GUION" "$anterior"
  comprobar "8B sin su primer turno no hereda la parada desde ${anterior##*,}" "1 true 0 0 0" \
    "$codigo $(en_marcha "$AZUL") $(grep -c "update --restart=no $AZUL" "$LOG") $(copias) $(ups)"
done
escenario_8; relevo "EF_DESTINO=$tanda8b,20990101000000_Otra" -- desplegar produccion "$B"
comprobar "un destino futuro no hereda la parada de 8B" "1 true 0 0" "$codigo $(en_marcha "$AZUL") $(copias) $(ups)"
escenario_8; echo "$tanda8b" > "$ESTADO/c/$AZUL/migraciones"; echo "$ultima8" > "$ESTADO/historia"; a8
comprobar "con 8B ya en servicio se mantiene el relevo sin parada" "0 true 0 1" "$codigo $(en_marcha "$AZUL") $(copias) $(ups)"
escenario_8_drenado; a8 LECTURA_FALLA=1
comprobar "de la 7 drenada a 8B, una copia ilegible impide arrancar Compose" "1 1 0 0" \
  "$codigo $(grep -c 'file=/dev/null' "$LOG") $(copias) $(ups)"
escenario_8_drenado; a8 FALLO_FRIO=1
comprobar "de la 7 drenada a 8B, una previa en frío fallida impide migrar" "1 1 0" "$codigo $(copias) $(ups)"
escenario_8_drenado; a8 "MIGRA=$ultima8"
comprobar "de la 7 drenada a 8B, copia y repite la previa en frío" "0 1 2 1" \
  "$codigo $(copias) $(grep -c '^previa produccion' "$LOG") $(ups)"
comprobar "  lee la copia entera antes de la previa en frío y del migrador" si \
  "$(awk '/pg_dump/ { d=NR } /file=\/dev\/null/ { l=NR } /^previa produccion/ { p=NR } / up -d --wait/ { m=NR }
         END { if (d && d<l && l<p && p<m) print "si" }' "$LOG")"
escenario_8_drenado; a8 COMPOSE_FALLA=1 "MIGRA=$turno11"
comprobar "un fallo tras la primera migración de 8B deja la copia de la 7" "1 1 1" "$codigo $(copias) $(ups)"
a8 "MIGRA=$ultima8"
comprobar "el reintento de 8B conserva la copia anterior sin repetirla" "0 1 1 2" \
  "$codigo $(copias) $(grep -c pg_dump "$LOG") $(ups)"

echo "desplegar: de 9B (también 9C) a 9D"
primera9=20261230090000_EligeEmpresaYAdmiteEspecificosInbound
ultima9=20261230100000_AnadeToleranciaMensualDias
tanda9d="$tanda8b,$primera9,$ultima9"
escenario_9() {
  escenario_salto
  echo "$tanda8b" > "$ESTADO/c/$AZUL/migraciones"
  echo "$tanda8b" > "$ESTADO/c/caemanager-staging-app-azul/migraciones"
  echo "$ultima8" > "$ESTADO/historia"
  echo "${1:-true}" > "$ESTADO/c/$AZUL/en_marcha"
}
a9() { relevo "EF_DESTINO=$tanda9d" "$@" -- desplegar produccion "$B"; }
escenario_9; a9 "MIGRA=$ultima9"
comprobar "9B viva sale antes de migrar y solo se publica 9D" "0 false true to $VERDE:8080 1 1" \
  "$codigo $(en_marcha "$AZUL") $(en_marcha "$VERDE") $(ranuras produccion) $(copias) $(ups)"
comprobar "se quita el reinicio, se para, se lee la copia entera y se repite la previa antes de Compose" si \
  "$(awk -v a="$AZUL" 'index($0,"update --restart=no " a) { r=NR } index($0,"stop -t 30 " a) { s=NR }
      /pg_dump/ { d=NR } /pg_restore --list/ { i=NR } /file=\/dev\/null/ { l=NR }
      /^previa produccion/ { p=NR; n++ } / up -d --wait/ { m=NR }
      END { if (n==2 && r && r<s && s<d && d<i && i<l && l<p && p<m) print "si" }' "$LOG")"
escenario_9; relevo "EF_DESTINO=$tanda9d" "MIGRA=$ultima9" -- desplegar staging "$B"
comprobar "9D en staging solo para y copia su entorno" "0 false true 1 1" \
  "$codigo $(en_marcha caemanager-staging-app-azul) $(en_marcha "$AZUL") $(copias) $(grep -c 'exec caemanager-staging-db .*pg_dump' "$LOG")"
escenario_9 false; a9 "MIGRA=$ultima9"
comprobar "parar a mano la 9B no evita la copia ni la previa en frío" "0 1 1 2 1" \
  "$codigo $(copias) $(grep -c 'file=/dev/null' "$LOG") $(grep -c '^previa produccion' "$LOG") $(ups)"
escenario_9 false; echo unless-stopped > "$ESTADO/c/$AZUL/politica"; a9 "MIGRA=$ultima9"
comprobar "la 9B parada pierde el reinicio antes de copiar" "0 si 1" \
  "$codigo $([ "$(linea "update --restart=no $AZUL")" -lt "$(linea pg_dump)" ] && echo si) $(copias)"
escenario_9; a9 "STOP_FALLA=$AZUL" "KILL_FALLA=$AZUL"
comprobar "sin parada comprobada no hay copia ni migración a 9D" "1 true 0 0" "$codigo $(en_marcha "$AZUL") $(copias) $(ups)"
escenario_9; a9 CORTE_EN_COPIA=TERM
comprobar "corte durante la copia de 9B, vuelve la anterior sin migrar" "1 true 0" "$codigo $(en_marcha "$AZUL") $(ups)"
for viva in true false; do
  for fallo in BASE_FALLA ERROR_TRAS_FILA COPIA_FALLA COPIA_VACIA INDICE_MALO LECTURA_FALLA; do
    escenario_9 "$viva"; a9 "$fallo=1"
    comprobar "9B en marcha=$viva, $fallo impide migrar" "1 $viva 0 0" \
      "$codigo $(en_marcha "$AZUL") $(copias) $(ups)"
  done
  escenario_9 "$viva"; a9 FALLO_FRIO=1
  comprobar "9B en marcha=$viva, corte en la previa en frío" "1 $viva 1 0" "$codigo $(en_marcha "$AZUL") $(copias) $(ups)"
done
escenario_9; a9 "REAPARECE_EN_COPIA=$AZUL"
comprobar "si reaparece 9B durante la copia no se aplica la 09" "1 1 0" "$codigo $(copias) $(ups)"
escenario_9; a9 "HISTORIA_EN_FRIO=$primera9"
comprobar "si cambia el historial durante la previa en frío no migra ni recupera la 9B" "1 1 0 false" \
  "$codigo $(copias) $(ups) $(en_marcha "$AZUL")"
escenario_9; a9 COMPOSE_FALLA=1
comprobar "corte sin confirmar la 09, se recupera 9B" "1 true 1 1" "$codigo $(en_marcha "$AZUL") $(copias) $(ups)"
a9 "MIGRA=$ultima9"
comprobar "tras volver a servir 9B hay que copiar otra vez" "0 2 2 2" "$codigo $(copias) $(grep -c pg_dump "$LOG") $(ups)"
for aplicada in "$primera9" "$ultima9"; do
  escenario_9; a9 CORTE_EN_UP=TERM COMPOSE_FALLA=1 "MIGRA=$aplicada"
  comprobar "corte tras $aplicada, nunca se reactiva 9B" "1 false 0 1 1" \
    "$codigo $(en_marcha "$AZUL") $(grep -c 'docker start' "$LOG") $(copias) $(ups)"
  a9 "MIGRA=$ultima9"
  comprobar "reintento tras $aplicada, conserva la copia de 9B" "0 1 1 2" \
    "$codigo $(copias) $(grep -c pg_dump "$LOG") $(ups)"
  if [ "$aplicada" = "$primera9" ]; then
    comprobar "antes de la 10 vuelve a leer la copia de 9B" 2 "$(grep -c 'file=/dev/null' "$LOG")"
  fi
done
escenario_9 false; echo "$primera9" > "$ESTADO/historia"; a9
comprobar "la 09 por sí sola no acredita una copia" "1 0 0" "$codigo $(copias) $(ups)"
escenario_9 false; a9 COMPOSE_FALLA=1 "MIGRA=$primera9"
comprobar "corte entre 09 y 10 con 9B ya parada" "1 1 1" "$codigo $(copias) $(ups)"
a9 LECTURA_FALLA=1
comprobar "si falla la relectura no se ejecuta la 10" "1 2 1" "$codigo $(grep -c 'file=/dev/null' "$LOG") $(ups)"
echo otra >> "$DIR_COPIAS_RELEVO"/*/base.dump
a9
comprobar "una copia sustituida no permite continuar la 10" "1 1 1" "$codigo $(grep -c pg_dump "$LOG") $(ups)"
escenario_9; a9 "MIGRA=$ultima9" ESTADO_POSTERIOR=1
comprobar "fallo posterior a 9D, conserva la copia y ninguna versión sirve" "1 1 false false 0" \
  "$codigo $(copias) $(en_marcha "$AZUL") $(en_marcha "$VERDE") $(grep -c '^RECARGA' "$LOG")"
escenario_9; a9 "MIGRA=$ultima9" CORTE_EN_RECARGA=TERM
comprobar "la señal al recargar deja publicada solo 9D" "1 1 false true to $VERDE:8080" \
  "$codigo $(copias) $(en_marcha "$AZUL") $(en_marcha "$VERDE") $(ranuras produccion)"
for anterior in "$inventario_7" "${tanda8b%,*}"; do
  for viva in true false; do
    escenario_9 "$viva"; echo "$anterior" > "$ESTADO/c/$AZUL/migraciones"; echo "${anterior##*,}" > "$ESTADO/historia"; a9
    comprobar "sin salto directo desde ${anterior##*,}, en marcha=$viva" "1 $viva 0 0" \
      "$codigo $(en_marcha "$AZUL") $(copias) $(ups)"
  done
done
for destino in "$tanda8b,$primera9" "$tanda8b,$ultima9" "$tanda8b,$ultima9,$primera9" "$tanda9d,20990101000000_Otra"; do
  escenario_9 false; relevo "EF_DESTINO=$destino" -- desplegar produccion "$B"
  comprobar "sin lectores tampoco se acepta un lote distinto de 09 y 10 en orden" "1 0 0" "$codigo $(copias) $(ups)"
done
escenario_9; echo "$tanda9d" > "$ESTADO/c/$AZUL/migraciones"; a9
comprobar "la imagen 9D viva no acredita la 10 con la base en 9B" "1 0 0" "$codigo $(copias) $(ups)"
echo "$ultima9" > "$ESTADO/historia"; a9
comprobar "9D sobre 9D releva sin parada ni copia" "0 true 0 1" "$codigo $(en_marcha "$AZUL") $(copias) $(ups)"

tanda8="$tanda8,20990101000000_RectificacionDePrueba"
escenario_correo
echo "$tanda7" > "$ESTADO/c/$AZUL/migraciones"
relevo "EF_DESTINO=$tanda8" -- desplegar produccion "$B"
comprobar "B037 impide que la tanda 7 siga sirviendo" "1 0 si" "$codigo $(ups) $(contiene B037 "$salida")"
escenario_correo
echo "$tanda8" > "$ESTADO/c/$AZUL/migraciones"
contenedor caemanager-app-verde "$C"
echo "$tanda7" > "$ESTADO/c/caemanager-app-verde/migraciones"
relevo "EF_DESTINO=$tanda8" -- desplegar produccion "$B"
comprobar "B037 incluye la ranura que drena" "1 0 si" "$codigo $(ups) $(contiene B037 "$salida")"
escenario_correo
echo "$tanda8" > "$ESTADO/c/$AZUL/migraciones"
relevo "EF_DESTINO=$tanda8" -- desplegar produccion "$B"
comprobar "dos lectores de la tanda 8 pueden convivir" "0 1" "$codigo $(ups)"

# Antes de la apertura ya cambian los lectores. La comprobación no concede la apertura.
cerrada7="${tanda7%,$apertura}"
escenario_correo
echo "$cerrada7" > "$ESTADO/c/$AZUL/migraciones"
contenedor copia-seis "$C"
echo "$tanda6" > "$ESTADO/c/copia-seis/migraciones"
echo 'copia-seis|caemanager_default' > "$ESTADO/redes"
relevo "EF_DESTINO=$cerrada7" -- desplegar produccion "$B"
comprobar "sin apertura también se revisa la red privada" "1 0 si" \
  "$codigo $(ups) $(contiene 'Retira copia-seis' "$salida")"
echo false > "$ESTADO/c/copia-seis/en_marcha"
relevo "EF_DESTINO=$cerrada7" POLITICA_REINICIO=always -- desplegar produccion "$B"
comprobar "sin apertura tampoco puede reiniciarse una copia de la tanda 6" "1 0" "$codigo $(ups)"
relevo "EF_DESTINO=$cerrada7" REAPARECE_ANTERIOR=copia-seis -- desplegar produccion "$B"
comprobar "sin apertura se vuelve a inventariar antes del migrador" "1 0 si" \
  "$codigo $(ups) $(contiene 'Retira copia-seis' "$salida")"
echo false > "$ESTADO/c/copia-seis/en_marcha"
relevo "EF_DESTINO=$cerrada7" "TALVEG_INBOUND_04=$declaracion" -- desplegar produccion "$B"
comprobar "sin apertura el inventario compatible mantiene el cierre" "0 1 cerrada" \
  "$codigo $(ups) $(cat "$ESTADO/declaracion-04" 2>/dev/null)"
escenario_salto
relevo "EF_DESTINO=$ef04,$apertura" -- desplegar produccion "$B"
comprobar "02A a apertura: para y copia antes de acreditar el relevo" "0 false 1 1 $declaracion" \
  "$codigo $(en_marcha $AZUL) $(copias) $(ups) $(cat "$ESTADO/declaracion-04" 2>/dev/null)"
comprobar "la apertura con parada exige las dos comprobaciones previas" 2 "$(grep -c '^previa produccion' "$LOG")"
escenario_salto
relevo "EF_DESTINO=$ef04,$apertura" CORTE_EN_UP=TERM SALIDA_PRIVADA=1 MIGRA=t -- desplegar produccion "$B"
comprobar "una señal con montaje de un uso conserva el fallo, limpia y conmuta en privado" \
  "1 false 1 to caemanager-app-verde:8080 $declaracion si 0" \
  "$codigo $(en_marcha $AZUL) $(ups) $(ranuras produccion) $(cat "$ESTADO/declaracion-04") $(test ! -e "$(cat "$ESTADO/directorio-04")" && echo si) $(grep -cE 'MARCA_COMPOSE|MARCA_RECARGA' <<< "$salida")"
escenario_salto
relevo "EF_DESTINO=$ef04,$apertura" "TALVEG_INBOUND_04=$declaracion" FALLO_FRIO=1 -- desplegar produccion "$B"
comprobar "si falla la previa en frío, recupera 02A sin entregar la declaración al migrador" "1 1 0 true sin-entrega" \
  "$codigo $(copias) $(ups) $(en_marcha $AZUL) $(cat "$ESTADO/declaracion-04" 2>/dev/null || echo sin-entrega)"
escenario_salto
relevo "EF_DESTINO=$ef04,$apertura" "REAPARECE_EN_COPIA=$AZUL" -- desplegar produccion "$B"
comprobar "si 02A reaparece durante la copia no se abre ni se migra" "1 1 0" "$codigo $(copias) $(ups)"
escenario_salto
contenedor copia-02a "$A"
echo "$M5" > "$ESTADO/c/copia-02a/migraciones"
echo 'copia-02a|caemanager_default' > "$ESTADO/redes"
relevo "EF_DESTINO=$ef04,$apertura" -- desplegar produccion "$B"
comprobar "una 02A ajena al relevo exige retirada sin detener ninguna copia" "1 true true 0 0 si" \
  "$codigo $(en_marcha $AZUL) $(en_marcha copia-02a) $(copias) $(ups) $(contiene 'Retira copia-02a' "$salida")"
echo false > "$ESTADO/c/$AZUL/en_marcha"
echo "$ef04" > "$ESTADO/c/copia-02a/migraciones"
relevo "EF_DESTINO=$ef04,$apertura" COPIA_FALLA=1 -- desplegar produccion "$B"
comprobar "una copia externa compatible no acredita el salto ni permite omitir la copia de la base" "1 1 0" \
  "$codigo $(grep -c pg_dump "$LOG") $(ups)"
for entorno in staging produccion; do
  pref=caemanager-app
  [ "$entorno" = staging ] && pref=caemanager-staging-app
  escenario_correo
  echo "$ef03" > "$ESTADO/c/$pref-azul/migraciones"
  relevo "EF_DESTINO=$ef04,$apertura" -- desplegar "$entorno" "$B"
  comprobar "$entorno: la apertura conserva el mínimo del corte 4" "1 0" "$codigo $(grep -c ' up ' "$LOG")"
  echo "$ef04" > "$ESTADO/c/$pref-azul/migraciones"
  contenedor "$pref" "$C"
  echo "$M8" > "$ESTADO/c/$pref/migraciones"
  relevo "EF_DESTINO=$ef04,$apertura" "TALVEG_INBOUND_04=$declaracion" -- desplegar "$entorno" "$B"
  comprobar "$entorno: la etiqueta del corte 4 sin la del 3 en el contenedor único impide abrir" "1 0" \
    "$codigo $(grep -c ' up ' "$LOG")"
  echo false > "$ESTADO/c/$pref/en_marcha"
  relevo "EF_DESTINO=$M8,$apertura" -- desplegar "$entorno" "$B"
  comprobar "$entorno: tampoco basta un destino incompleto" "1 0" "$codigo $(grep -c ' up ' "$LOG")"
  relevo "EF_DESTINO=$ef04,$apertura" "REAPARECE_ANTERIOR=$pref" -- desplegar "$entorno" "$B"
  comprobar "$entorno: si el anterior reaparece durante la preparación, no arranca el migrador" "1 0" \
    "$codigo $(grep -c ' up -d --wait' "$LOG")"
  echo false > "$ESTADO/c/$pref/en_marcha"
  echo "$M5" > "$ESTADO/c/$pref/migraciones"
  relevo "EF_DESTINO=$ef04,$apertura" "REAPARECE_ANTERIOR=$pref" -- desplegar "$entorno" "$B"
  comprobar "$entorno: una 02A reaparecida no se puede dejar pendiente de parada" "1 0" "$codigo $(ups)"
  echo false > "$ESTADO/c/$pref/en_marcha"
  relevo "EF_DESTINO=$ef04,$apertura" -- desplegar "$entorno" "$B"
  comprobar "$entorno: relevo comprobado declara el corte y la base" "0 $declaracion" \
    "$codigo $(cat "$ESTADO/declaracion-04" 2>/dev/null)"
  comprobar "$entorno: solo el migrador recibe el montaje de un uso" "migrador" \
    "$(awk '/^  [A-Za-z0-9_-]+:$/ { servicio=substr($1,1,length($1)-1) }
      /target: \/run\/talveg-relevo/ {print servicio}' "$ESTADO/montaje")"
  comprobar "$entorno: Compose conserva solo el cierre, incluso con una declaración heredada" "migrador" \
    "$(awk '/^  [A-Za-z0-9_-]+:$/ { servicio=substr($1,1,length($1)-1) }
      /PGOPTIONS:/ && /talveg.inbound_04=cerrada"$/ {print servicio}' "$AQUI/local/docker-compose.$entorno.yml")"
  comprobar "$entorno: tras el relevo desaparece el montaje" si \
    "$(test ! -e "$(cat "$ESTADO/directorio-04")" && echo si)"

  limpio
  relevo "EF_DESTINO=$ef04,$apertura" INVENTARIO_FALLA=1 -- desplegar "$entorno" "$B"
  comprobar "$entorno: un error de inventario no equivale a un entorno vacío" "1 0" "$codigo $(grep -c ' up ' "$LOG")"
  relevo "EF_DESTINO=$ef04,$apertura" -- desplegar "$entorno" "$B"
  comprobar "$entorno: sin la base de la previa no se entrega el montaje" "1 0 si" \
    "$codigo $(ups) $(test ! -e "$ESTADO/directorio-04" && echo si)"
  contenedor "${pref%-app}-db" x
  echo t > "$ESTADO/historia"
  relevo "EF_DESTINO=$ef04,$apertura" COMPOSE_FALLA=1 -- desplegar "$entorno" "$B"
  anterior="$(cat "$ESTADO/directorio-04")"
  comprobar "$entorno: el fallo anterior al migrador retira la declaración" "1 si" \
    "$codigo $(test -n "$anterior" && test ! -e "$anterior" && echo si)"
  relevo "EF_DESTINO=$ef04,$apertura" -- desplegar "$entorno" "$B"
  comprobar "$entorno: sin ranuras y con historia se reintenta con declaración nueva" "0 si $declaracion" \
    "$codigo $(test "$anterior" != "$(cat "$ESTADO/directorio-04")" && echo si) $(cat "$ESTADO/declaracion-04")"
  echo "$ef04,$apertura" > "$ESTADO/c/$pref-azul/migraciones"
  contenedor copia-anterior "$A"
  printf '%s\n' "${pref%-app}-db|caemanager_default" 'copia-anterior|caemanager-edge,caemanager_default' > "$ESTADO/redes"
  : > "$LOG"
  relevo "EF_DESTINO=$ef04,$apertura" -- desplegar "$entorno" "$B"
  comprobar "$entorno: repetir el SHA con otro lector en la red privada no inicia el migrador" "1 0 si" \
    "$codigo $(grep -c ' up ' "$LOG") $(contiene 'Retira copia-anterior' "$salida")"
  echo false > "$ESTADO/c/copia-anterior/en_marcha"
  relevo "EF_DESTINO=$ef04,$apertura" POLITICA_REINICIO=always -- desplegar "$entorno" "$B"
  comprobar "$entorno: una copia antigua que puede reiniciarse impide reabrir" "1 0" "$codigo $(grep -c ' up ' "$LOG")"
  relevo "EF_DESTINO=$ef04,$apertura" -- desplegar "$entorno" "$B"
  comprobar "$entorno: repetir el SHA tras retirar la copia vuelve a inventariar" "0 1" "$codigo $(grep -c ' up -d --wait' "$LOG")"
done
escenario_correo
relevo "TALVEG_INBOUND_04=$declaracion" -- desplegar produccion "$B"
comprobar "una imagen sin la apertura no transmite una declaración heredada" "0 cerrada" \
  "$codigo $(cat "$ESTADO/declaracion-04" 2>/dev/null)"

for caso in "ausente|" 'vacía|      EnvioCorreo__Modo: ""' 'solo espacios|      EnvioCorreo__Modo: "  "' "null|      EnvioCorreo__Modo: null" "otra clave con el mismo prefijo|      EnvioCorreo__ModoAntiguo: Abierto"; do
  escenario_correo; relevo "CORREO_VERDE=${caso#*|}" -- desplegar produccion "$B"
  comprobar "${caso%%|*}: aborta sin up, sin recarga, sin drenaje y sin tocar la activa" "1 0 0 0 to caemanager-app-azul:8080 true" "$codigo $(sin_tocar_nada produccion)"
  comprobar "  dice qué falta y dónde" si "$(contiene "falta EnvioCorreo__Modo, o no tiene valor, en el entorno efectivo de app-verde. Añádela a .env en el servidor" "$salida")"
  comprobar "  no imprime ningún valor" 0 "$(printf '%s\n' "$salida" | grep -c 'SECRETO_CENTINELA')"
done

escenario_correo; relevo CORREO_VERDE= -- desplegar produccion "$B"
comprobar "abortar no recrea Caddy" 0 "$(grep -c 'no-deps --no-build caddy' "$LOG")"
comprobar "la configuración se resuelve con la imagen nueva y las ranuras a la vista" si \
  "$(contiene "docker compose -f docker-compose.produccion.yml --profile ranura config IMAGEN_TAG=$B" "$(log)")"
limpio; contenedor caemanager-app-verde "$A"; fichero produccion "to caemanager-app-verde:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo CORREO_VERDE= -- desplegar produccion "$B"
comprobar "mira la ranura que arranca, no la otra: sin clave en la activa verde, azul sí la lleva" "0 to caemanager-app-azul:8080 caemanager-app-verde:8080" "$codigo $(ranuras produccion)"
limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo CORREO_VERDE= -- desplegar produccion "$B"
comprobar "  y al revés: con la clave solo en la activa azul, verde aborta" "1 to caemanager-app-azul:8080" "$codigo $(ranuras produccion)"

escenario_correo; relevo CONFIG_FALLA=1 -- desplegar produccion "$B"
comprobar "config falla: aborta igual, sin tocar nada" "1 0 0 0 to caemanager-app-azul:8080 true" "$codigo $(sin_tocar_nada produccion)"
comprobar "  con su propio mensaje" si "$(contiene "no se pudo resolver la configuración efectiva de app-verde" "$salida")"
comprobar "  y sin repetir el error de Compose, que puede citar valores" 0 "$(printf '%s\n' "$salida" | grep -c 'SECRETO_CENTINELA')"

escenario_correo; relevo CORREO_VERDE= -- desplegar staging "$B"
comprobar "staging también aborta sin la clave" "1 0 0 0 to caemanager-staging-app-azul:8080 true" "$codigo $(sin_tocar_nada staging)"
comprobar "  nombra .env.staging" si "$(contiene "Añádela a .env.staging en el servidor" "$salida")"
comprobar "  y resuelve con su compose y su .env" si \
  "$(contiene "docker compose -f docker-compose.staging.yml --env-file .env.staging --profile ranura config IMAGEN_TAG=$B" "$(log)")"
limpio; contenedor caemanager-staging-app-azul "$A"; fichero staging "to caemanager-staging-app-azul:8080"; fichero produccion "to caemanager-app-azul:8080"
relevo "CORREO_VERDE=      EnvioCorreo__Modo: Cerrado" -- desplegar staging "$B"
comprobar "staging con Cerrado explícito conmuta" "0 to caemanager-staging-app-verde:8080 caemanager-staging-app-azul:8080" "$codigo $(ranuras staging)"
limpio; contenedor caemanager-staging-app-azul "$A"; fichero staging "to caemanager-staging-app-azul:8080"; fichero produccion "to caemanager-app-azul:8080"
relevo "CORREO_VERDE=      EnvioCorreo__Modo: \"Cerrado\"" -- desplegar staging "$B"
comprobar "  también entrecomillado" "0 to caemanager-staging-app-verde:8080 caemanager-staging-app-azul:8080" "$codigo $(ranuras staging)"
limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo "CORREO_VERDE=      EnvioCorreo__Modo: \"Abierto\"" -- desplegar produccion "$B"
comprobar "un valor entrecomillado cuenta" "0 to caemanager-app-verde:8080 caemanager-app-azul:8080" "$codigo $(ranuras produccion)"

LISTA_UNA='      EnvioCorreo__DestinatariosPermitidos__0: una@ejemplo.invalid'
for caso in "Abierto|      EnvioCorreo__Modo: Abierto" \
            'Abierto entrecomillado|      EnvioCorreo__Modo: "Abierto"' \
            "Abierto aunque haya lista|      EnvioCorreo__Modo: Abierto
$LISTA_UNA" \
            "abierto en minúsculas|      EnvioCorreo__Modo: abierto" \
            "solopermitidos en minúsculas, con lista|      EnvioCorreo__Modo: solopermitidos
$LISTA_UNA" \
            "un modo que no existe|      EnvioCorreo__Modo: Entreabierto" \
            "Cerrado y otra grafía de la clave con Abierto|      EnvioCorreo__Modo: Cerrado
      ENVIOCORREO__MODO: Abierto" \
            "SoloPermitidos con lista y otra grafía de la clave con Abierto|      EnvioCorreo__Modo: SoloPermitidos
      ENVIOCORREO__MODO: Abierto
$LISTA_UNA" \
            "SoloPermitidos en otra grafía, sin lista, y Cerrado|      ENVIOCORREO__MODO: SoloPermitidos
      EnvioCorreo__Modo: Cerrado" \
            "Cerrado y la clave con «:» con Abierto|      EnvioCorreo__Modo: Cerrado
      EnvioCorreo:Modo: Abierto" \
            "Cerrado y la clave con «:» entrecomillada con Abierto|      EnvioCorreo__Modo: Cerrado
      \"EnvioCorreo:Modo\": Abierto" \
            "Solo Permitidos, con un espacio dentro, y lista|      EnvioCorreo__Modo: Solo Permitidos
$LISTA_UNA" \
            "SoloPermitidos con comillas dentro y lista|      EnvioCorreo__Modo: Solo\"Permitidos
$LISTA_UNA"; do
  escenario_correo; relevo "CORREO_VERDE=${caso#*|}" -- desplegar staging "$B"
  comprobar "staging con ${caso%%|*}: aborta sin up, sin recarga, sin drenaje y sin tocar la activa" "1 0 0 0 to caemanager-staging-app-azul:8080 true" "$codigo $(sin_tocar_nada staging)"
  comprobar "  dice qué exige y dónde" si "$(contiene "EnvioCorreo__Modo no es Cerrado ni SoloPermitidos en el entorno efectivo de app-verde" "$salida")"
  comprobar "  nombra .env.staging" si "$(contiene "Corrígelo en .env.staging en el servidor" "$salida")"
  comprobar "  no imprime el valor ni ningún otro" 0 "$(printf '%s\n' "$salida" | grep -ciE 'SECRETO_CENTINELA|abierto|ejemplo\.invalid')"
done

# SoloPermitidos solo con lista válida, como EnvioCorreoOptions.EsValida().
for caso in "sin lista|" \
            'una entrada vacía|      EnvioCorreo__DestinatariosPermitidos__0: ""' \
            "una dirección con nombre visible|      EnvioCorreo__DestinatariosPermitidos__0: Una Persona <una@ejemplo.invalid>" \
            "una válida y otra con nombre visible|$LISTA_UNA
      EnvioCorreo__DestinatariosPermitidos__1: Otra <otra@ejemplo.invalid>" \
            "un dominio suelto|      EnvioCorreo__DestinatariosPermitidos__0: ejemplo.invalid" \
            "un espacio dentro|      EnvioCorreo__DestinatariosPermitidos__0: una @ejemplo.invalid" \
            "dos arrobas|      EnvioCorreo__DestinatariosPermitidos__0: una@otra@ejemplo.invalid" \
            "un dominio sin punto|      EnvioCorreo__DestinatariosPermitidos__0: una@localhost" \
            "dos direcciones en una entrada|      EnvioCorreo__DestinatariosPermitidos__0: una@ejemplo.invalid,otra@ejemplo.invalid" \
            "la clave sin índice|      EnvioCorreo__DestinatariosPermitidos: una@ejemplo.invalid" \
            "un índice que no es número|      EnvioCorreo__DestinatariosPermitidos__a: una@ejemplo.invalid" \
            "una clave anidada bajo el índice|      EnvioCorreo__DestinatariosPermitidos__0__x: una@ejemplo.invalid" \
            "una entrada con «:» y nombre visible|$LISTA_UNA
      EnvioCorreo:DestinatariosPermitidos:1: Otra <otra@ejemplo.invalid>" \
            "otra grafía de la clave con una entrada mala|$LISTA_UNA
      ENVIOCORREO__DESTINATARIOSPERMITIDOS__1: Otra <otra@ejemplo.invalid>" \
            "solo otra clave con el mismo prefijo|      EnvioCorreo__DestinatariosPermitidosAntiguos: una@ejemplo.invalid"; do
  escenario_correo; relevo "CORREO_VERDE=      EnvioCorreo__Modo: SoloPermitidos
${caso#*|}" -- desplegar staging "$B"
  comprobar "staging con SoloPermitidos y ${caso%%|*}: aborta sin up, sin recarga, sin drenaje y sin tocar la activa" "1 0 0 0 to caemanager-staging-app-azul:8080 true" "$codigo $(sin_tocar_nada staging)"
  comprobar "  dice qué falta y dónde" si "$(contiene "la lista EnvioCorreo__DestinatariosPermitidos__<n> del entorno efectivo de app-verde no vale" "$salida")"
  comprobar "  nombra .env.staging" si "$(contiene "Corrígelo en .env.staging en el servidor" "$salida")"
  comprobar "  no imprime ninguna dirección ni ningún otro valor" 0 "$(printf '%s\n' "$salida" | grep -ciE 'SECRETO_CENTINELA|ejemplo\.invalid|localhost|persona')"
done
escenario_correo; relevo "CORREO_VERDE=      EnvioCorreo__Modo: Cerrado
      EnvioCorreo__DestinatariosPermitidos__0: \"\"" -- desplegar staging "$B"
comprobar "staging con Cerrado y una entrada de lista que la aplicación rechazaría: aborta antes de tocar nada" "1 0 0 0 to caemanager-staging-app-azul:8080 true" "$codigo $(sin_tocar_nada staging)"
comprobar "  y lo dice" si "$(contiene "la lista EnvioCorreo__DestinatariosPermitidos__<n> del entorno efectivo de app-verde no vale" "$salida")"
escenario_correo; relevo "CORREO_VERDE=      EnvioCorreo__Modo: Cerrado
      LINEA_SIN_SEPARADOR SECRETO_CENTINELA" -- desplegar staging "$B"
comprobar "staging con una línea del entorno que no se puede leer: aborta antes de tocar nada" "1 0 0 0 to caemanager-staging-app-azul:8080 true" "$codigo $(sin_tocar_nada staging)"
comprobar "  lo dice con su propio mensaje" si "$(contiene "una línea del entorno efectivo de app-verde no tiene la forma «nombre: valor»" "$salida")"
comprobar "  sin imprimir la línea" 0 "$(printf '%s\n' "$salida" | grep -c 'SECRETO_CENTINELA')"

for caso in "una dirección|$LISTA_UNA" \
            "dos direcciones|$LISTA_UNA
      EnvioCorreo__DestinatariosPermitidos__1: otra.persona+demo@sub.ejemplo.invalid" \
            "direcciones entrecomilladas|      EnvioCorreo__DestinatariosPermitidos__0: \"una@ejemplo.invalid\"
      EnvioCorreo__DestinatariosPermitidos__1: 'otra@ejemplo.invalid'" \
            "otra grafía de la clave con el mismo modo|      ENVIOCORREO__MODO: SoloPermitidos
$LISTA_UNA" \
            "una entrada con «:»|$LISTA_UNA
      EnvioCorreo:DestinatariosPermitidos:1: otra@ejemplo.invalid" \
            "otra clave con el mismo prefijo, que no es la lista|$LISTA_UNA
      EnvioCorreo__DestinatariosPermitidosAntiguos: Una Persona <una@ejemplo.invalid>"; do
  limpio; contenedor caemanager-staging-app-azul "$A"; fichero staging "to caemanager-staging-app-azul:8080"; fichero produccion "to caemanager-app-azul:8080"
  relevo "CORREO_VERDE=      EnvioCorreo__Modo: SoloPermitidos
${caso#*|}" -- desplegar staging "$B"
  comprobar "staging con SoloPermitidos y ${caso%%|*}: conmuta" "0 to caemanager-staging-app-verde:8080 caemanager-staging-app-azul:8080" "$codigo $(ranuras staging)"
done
limpio; contenedor caemanager-staging-app-azul "$A"; fichero staging "to caemanager-staging-app-azul:8080"; fichero produccion "to caemanager-app-azul:8080"
relevo "CORREO_VERDE=      EnvioCorreo__Modo: \"SoloPermitidos\"
$LISTA_UNA" -- desplegar staging "$B"
comprobar "  también con el modo entrecomillado" "0 to caemanager-staging-app-verde:8080 caemanager-staging-app-azul:8080" "$codigo $(ranuras staging)"
limpio; contenedor caemanager-staging-app-azul "$A"; fichero staging "to caemanager-staging-app-azul:8080"; fichero produccion "to caemanager-app-azul:8080"
relevo "CORREO_AZUL=      EnvioCorreo__Modo: SoloPermitidos" -- desplegar staging "$B"
comprobar "staging mira la lista de la ranura que arranca: SoloPermitidos sin lista en la otra no aborta" "0 to caemanager-staging-app-verde:8080 caemanager-staging-app-azul:8080" "$codigo $(ranuras staging)"
limpio; contenedor caemanager-staging-app-azul "$A"; fichero staging "to caemanager-staging-app-azul:8080"; fichero produccion "to caemanager-app-azul:8080"
relevo "CORREO_AZUL=      EnvioCorreo__Modo: Abierto" -- desplegar staging "$B"
comprobar "staging mira la ranura que arranca: Abierto en la que no arranca no aborta" "0 to caemanager-staging-app-verde:8080 caemanager-staging-app-azul:8080" "$codigo $(ranuras staging)"
limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo "CORREO_VERDE=      EnvioCorreo__Modo: Abierto" -- desplegar produccion "$B"
comprobar "producción no exige Cerrado" "0 to caemanager-app-verde:8080 caemanager-app-azul:8080" "$codigo $(ranuras produccion)"
limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo "CORREO_VERDE=      EnvioCorreo__Modo: Cerrado
      ENVIOCORREO__MODO: Abierto" -- desplegar produccion "$B"
comprobar "  y otra grafía de la clave no le afecta" "0 to caemanager-app-verde:8080 caemanager-app-azul:8080" "$codigo $(ranuras produccion)"

echo "comprobar-guarda: la guarda sola, sobre la ranura de desplegar"
escenario_correo; relevo -- comprobar-guarda produccion "$B"
comprobar "cumplida: sale 0 sin tocar nada" "0 0 0 0 to caemanager-app-azul:8080 true" "$codigo $(sin_tocar_nada produccion)"
comprobar "  y sin recrear Caddy" 0 "$(grep -c 'no-deps --no-build caddy' "$LOG")"
comprobar "  resuelve con la imagen de destino" si \
  "$(contiene "docker compose -f docker-compose.produccion.yml --profile ranura config IMAGEN_TAG=$B" "$(log)")"
escenario_correo; relevo CORREO_VERDE= -- comprobar-guarda produccion "$B"
comprobar "sin la clave: sale 1 sin tocar nada" "1 0 0 0 to caemanager-app-azul:8080 true" "$codigo $(sin_tocar_nada produccion)"
comprobar "  y dice qué falta" si "$(contiene "falta EnvioCorreo__Modo, o no tiene valor, en el entorno efectivo de app-verde" "$salida")"
escenario_correo; relevo "CORREO_VERDE=      EnvioCorreo__Modo: Abierto" -- comprobar-guarda staging "$B"
comprobar "staging con Abierto: sale 1 sin tocar nada" "1 0 0 0 to caemanager-staging-app-azul:8080 true" "$codigo $(sin_tocar_nada staging)"
escenario_correo; relevo "CORREO_VERDE=      EnvioCorreo__Modo: SoloPermitidos" -- comprobar-guarda staging "$B"
comprobar "staging con SoloPermitidos sin lista: sale 1 sin tocar nada" "1 0 0 0 to caemanager-staging-app-azul:8080 true" "$codigo $(sin_tocar_nada staging)"
escenario_correo; relevo "CORREO_VERDE=      EnvioCorreo__Modo: SoloPermitidos
$LISTA_UNA" -- comprobar-guarda staging "$B"
comprobar "staging con SoloPermitidos y lista: sale 0 sin tocar nada" "0 0 0 0 to caemanager-staging-app-azul:8080 true" "$codigo $(sin_tocar_nada staging)"
limpio; contenedor caemanager-app-verde "$A"; fichero produccion "to caemanager-app-verde:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo CORREO_VERDE= -- comprobar-guarda produccion "$B"
comprobar "con verde activa mira azul, como desplegar: sin clave en verde pasa" 0 "$codigo"
relevo CORREO_AZUL= -- comprobar-guarda produccion "$B"
comprobar "  y sin clave en azul no pasa" 1 "$codigo"
limpio; contenedor caemanager-app-azul "$A"; contenedor caemanager-app-verde "$B"; echo unhealthy > "$ESTADO/c/caemanager-app-verde/salud"
fichero produccion "to caemanager-app-verde:8080 caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo CORREO_AZUL= -- comprobar-guarda produccion "$C"
comprobar "con la primera del fichero insana, la que sirve es la sana: arranca verde" 0 "$codigo"
relevo -- comprobar-guarda produccion latest
comprobar "SHA no válido: uso" 2 "$codigo"
relevo -- comprobar-guarda otro "$B"
comprobar "entorno no válido: uso" 2 "$codigo"

echo "imágenes sin la guarda de correo: ignoran el modo y se comportan como Abierto"
escenario_correo; sin_guarda "$B"; relevo -- desplegar staging "$B"
comprobar "staging no arranca una imagen sin la etiqueta aunque el modo sea Cerrado" "1 0 0 0 to caemanager-staging-app-azul:8080 true" "$codigo $(sin_tocar_nada staging)"
comprobar "  dice qué falta" si "$(contiene "caemanager:$B no declara es.talveg.guarda-correo" "$salida")"
comprobar "  no llega a resolver la configuración, y no imprime ningún valor" "0 0" \
  "$(grep -c 'profile ranura config' "$LOG") $(printf '%s\n' "$salida" | grep -c 'SECRETO_CENTINELA')"
escenario_correo; sin_guarda "$B"; relevo -- comprobar-guarda staging "$B"
comprobar "comprobar-guarda lo mismo: la vuelta atrás se detiene antes de restaurar nada" "1 0 0 0 to caemanager-staging-app-azul:8080 true" "$codigo $(sin_tocar_nada staging)"
escenario_correo; relevo INSPECT_GUARDA_FALLA=1 -- desplegar staging "$B"
comprobar "si no se puede leer la etiqueta, staging tampoco arranca" "1 0 0 0 to caemanager-staging-app-azul:8080 true" "$codigo $(sin_tocar_nada staging)"
escenario_correo; sin_guarda "$B"; relevo "CORREO_VERDE=      EnvioCorreo__Modo: Abierto" -- comprobar-guarda produccion "$B"
comprobar "producción con Abierto sí admite una imagen sin la etiqueta: no cambia nada" "0 0 0 0 to caemanager-app-azul:8080 true" "$codigo $(sin_tocar_nada produccion)"
for caso in "Cerrado|      EnvioCorreo__Modo: Cerrado" \
            "SoloPermitidos|      EnvioCorreo__Modo: SoloPermitidos" \
            "abierto en minúsculas|      EnvioCorreo__Modo: abierto" \
            "Abierto y otra grafía de la clave con Cerrado|      EnvioCorreo__Modo: Abierto
      ENVIOCORREO__MODO: Cerrado"; do
  escenario_correo; sin_guarda "$B"; relevo "CORREO_VERDE=${caso#*|}" -- desplegar produccion "$B"
  comprobar "producción, imagen sin la etiqueta y ${caso%%|*}: aborta sin tocar nada" "1 0 0 0 to caemanager-app-azul:8080 true" "$codigo $(sin_tocar_nada produccion)"
  comprobar "  dice por qué" si "$(contiene "esa imagen ignoraría el modo" "$salida")"
done
escenario_correo; relevo INSPECT_GUARDA_FALLA=1 "CORREO_VERDE=      EnvioCorreo__Modo: Cerrado" -- desplegar produccion "$B"
comprobar "producción con la etiqueta ilegible y Cerrado: aborta" "1 0 0 0 to caemanager-app-azul:8080 true" "$codigo $(sin_tocar_nada produccion)"
escenario_correo; sin_guarda "$B"; relevo CORREO_VERDE= -- desplegar produccion "$B"
comprobar "producción, imagen sin la etiqueta y sin la clave: aborta por la clave" "1 0" \
  "$codigo $(grep -c ' up ' "$LOG")"
comprobar "  y lo dice" si "$(contiene "falta EnvioCorreo__Modo, o no tiene valor" "$salida")"

echo "saliente sin la guarda: no drena salvo con Abierto"
# saliente_staging: staging sirve con azul (imagen A, sin la etiqueta) y releva a B.
saliente_staging() {
  limpio; contenedor caemanager-staging-app-azul "$A"; sin_guarda caemanager-staging-app-azul
  fichero staging "to caemanager-staging-app-azul:8080"; fichero produccion "to caemanager-app-azul:8080"
}
saliente_staging; relevo -- desplegar staging "$B"
comprobar "conmuta y la saliente sale de Caddy, sin drenaje" "0 to caemanager-staging-app-verde:8080 0" "$codigo $(ranuras staging) $(grep -c '^systemd-run' "$LOG")"
comprobar "  y queda parada" false "$(en_marcha caemanager-staging-app-azul)"
comprobar "  sin borrarla, que es una ranura" 0 "$(grep -c '^docker rm' "$LOG")"
comprobar "  Caddy deja de verla antes de pararla" si \
  "$(l_r="$(grep -n '^RECARGA.*staging=\[to caemanager-staging-app-verde:8080\]' "$LOG" | tail -1 | cut -d: -f1)"; l_s="$(grep -n 'docker stop -t 30 caemanager-staging-app-azul' "$LOG" | cut -d: -f1)"; [ -n "$l_r" ] && [ -n "$l_s" ] && [ "$l_r" -lt "$l_s" ] && echo si || echo "no ($l_r/$l_s)")"
kills_de() { grep -c "^docker kill $1 " "$LOG"; }
stops_de() { grep -c "^docker stop -t 30 $1 " "$LOG"; }
AZUL_STG=caemanager-staging-app-azul
saliente_staging; relevo "STOP_FALLA=$AZUL_STG" -- desplegar staging "$B"
comprobar "docker stop falla: se fuerza y el relevo es válido, sin drenaje" "0 false 1 0 to caemanager-staging-app-verde:8080" \
  "$codigo $(en_marcha "$AZUL_STG") $(kills_de "$AZUL_STG") $(grep -c '^systemd-run' "$LOG") $(ranuras staging)"
saliente_staging; relevo "STOP_NO_PARA=$AZUL_STG" -- desplegar staging "$B"
comprobar "docker stop sale con 0 pero sigue viva: se fuerza, que decide el contenedor" "0 false 1" "$codigo $(en_marcha "$AZUL_STG") $(kills_de "$AZUL_STG")"
saliente_staging; relevo RELEVO_TOPE_STOP=1 "STOP_CUELGA=$AZUL_STG" -- desplegar staging "$B"
comprobar "docker stop colgado: el tope lo corta y se fuerza" "0 false" "$codigo $(en_marcha "$AZUL_STG")"
saliente_staging; relevo "STOP_FALLA=$AZUL_STG" "KILL_FALLA=$AZUL_STG" -- desplegar staging "$B"
comprobar "stop y kill fallan: el relevo acaba en error, sin drenaje, fuera de Caddy" "1 true 0 to caemanager-staging-app-verde:8080" \
  "$codigo $(en_marcha "$AZUL_STG") $(grep -c '^systemd-run' "$LOG") $(ranuras staging)"
comprobar "  tras un número acotado de intentos" "3 3" "$(stops_de "$AZUL_STG") $(kills_de "$AZUL_STG")"
comprobar "  nombra la ranura que sigue viva" si "$(contiene "::error::no se pudo parar $AZUL_STG" "$salida")"
comprobar "  y da el relevo por incompleto" si "$(contiene "::error::Relevo de staging incompleto" "$salida")"
saliente_staging; relevo "STOP_PIERDE_ESTADO=$AZUL_STG" -- desplegar staging "$B"
comprobar "si su estado no se puede leer, no cuenta como parada" "1 0" "$codigo $(grep -c '^systemd-run' "$LOG")"
saliente_staging; relevo "STOP_ELIMINA=$AZUL_STG" -- desplegar staging "$B"
comprobar "si deja de existir al pararla, cuenta como parada" 0 "$codigo"
saliente_staging; relevo "REINICIA=$AZUL_STG" -- desplegar staging "$B"
comprobar "con política de reinicio: se le quita antes de pararla y no vuelve" "0 false" "$codigo $(en_marcha "$AZUL_STG")"
saliente_staging; relevo "REINICIA=$AZUL_STG" "UPDATE_FALLA=$AZUL_STG" -- desplegar staging "$B"
comprobar "si no se le puede quitar y vuelve tras pararla, el relevo acaba en error" "1 true" "$codigo $(en_marcha "$AZUL_STG")"
saliente_staging; relevo "INSPECT_SALUD_FALLA=caemanager-staging-app-verde" -- desplegar staging "$B"
comprobar "un fallo al leer la salud de la nueva no es «sin healthcheck»: no se para" "1 true 0 0" \
  "$codigo $(en_marcha "$AZUL_STG") $(stops_de "$AZUL_STG") $(grep -c '^systemd-run' "$LOG")"
saliente_staging; mkdir -p "$ESTADO/c/caemanager-staging-app-verde"; echo unhealthy > "$ESTADO/c/caemanager-staging-app-verde/salud"
relevo -- desplegar staging "$B"
comprobar "si la nueva no está sana, no se para, no drena y el relevo acaba en error" "1 true 0 0 to caemanager-staging-app-verde:8080 caemanager-staging-app-azul:8080" \
  "$codigo $(en_marcha "$AZUL_STG") $(stops_de "$AZUL_STG") $(grep -c '^systemd-run' "$LOG") $(ranuras staging)"
comprobar "  y dice por qué" si "$(contiene "no se para porque caemanager-staging-app-verde no está sana" "$salida")"
# Saliente de un relevo anterior: staging sirve con el contenedor anterior a P1-F2
# y verde sigue en el fichero. La nueva va a azul.
VERDE_STG=caemanager-staging-app-verde
saliente_previa() {
  limpio; contenedor caemanager-staging-app "$A"; contenedor "$VERDE_STG" "$A"; sin_guarda "$VERDE_STG"
  fichero staging "to caemanager-staging-app:8080 $VERDE_STG:8080"; fichero produccion "to caemanager-app-azul:8080"
}
saliente_previa; relevo "STOP_FALLA=$VERDE_STG" -- desplegar staging "$B"
comprobar "saliente previa sin la etiqueta: también se fuerza" "0 false 1" "$codigo $(en_marcha "$VERDE_STG") $(kills_de "$VERDE_STG")"
saliente_previa; relevo "STOP_FALLA=$VERDE_STG" "KILL_FALLA=$VERDE_STG" -- desplegar staging "$B"
comprobar "  y si sigue viva, el relevo acaba en error" "1 true" "$codigo $(en_marcha "$VERDE_STG")"
comprobar "  nombrándola" si "$(contiene "::error::no se pudo parar $VERDE_STG" "$salida")"
saliente_previa; mkdir -p "$ESTADO/c/$AZUL_STG"; echo unhealthy > "$ESTADO/c/$AZUL_STG/salud"
relevo -- desplegar staging "$B"
comprobar "  y con la nueva sin sanar no se para: acaba en error" "1 true 0" "$codigo $(en_marcha "$VERDE_STG") $(stops_de "$VERDE_STG")"
saliente_previa; : > "$ESTADO/c/$VERDE_STG/estado_perdido"
relevo "STOP_FALLA=$VERDE_STG" "KILL_FALLA=$VERDE_STG" -- desplegar staging "$B"
comprobar "saliente previa con el estado ilegible: no cuenta como parada, acaba en error" "1 3" "$codigo $(stops_de "$VERDE_STG")"
saliente_previa; rm -rf "$ESTADO/c/$VERDE_STG"; relevo -- desplegar staging "$B"
comprobar "saliente previa que ya no existe: no bloquea el relevo" 0 "$codigo"
# Un relevo que no pudo parar el contenedor anterior a las ranuras lo deja fuera del
# fichero y vivo: el siguiente tiene que encontrarlo igual.
LEGADO_STG=caemanager-staging-app
saliente_anterior() {
  limpio; contenedor "$LEGADO_STG" "$A"; sin_guarda "$LEGADO_STG"
  fichero staging "to $LEGADO_STG:8080"; fichero produccion "to caemanager-app-azul:8080"
}
saliente_anterior; relevo "STOP_FALLA=$LEGADO_STG" "KILL_FALLA=$LEGADO_STG" -- desplegar staging "$B"
comprobar "el contenedor anterior sin parar queda fuera del fichero, y el relevo en error" "1 true to caemanager-staging-app-azul:8080" \
  "$codigo $(en_marcha "$LEGADO_STG") $(ranuras staging)"
relevo "STOP_FALLA=$LEGADO_STG" "KILL_FALLA=$LEGADO_STG" -- desplegar staging "$C"
comprobar "  el reintento lo encuentra sin estar anotado: si sigue vivo, otra vez error" "1 true" "$codigo $(en_marcha "$LEGADO_STG")"
comprobar "  nombrándolo" si "$(contiene "::error::no se pudo parar $LEGADO_STG" "$salida")"
relevo -- desplegar staging "$A"
comprobar "  y en cuanto se puede parar, lo retira y el relevo vale" "0 <no existe>" "$codigo $(en_marcha "$LEGADO_STG")"
# retirar-sin-guarda: la usa volver-atras.sh cuando el destino ya sirve.
saliente_anterior; relevo "STOP_FALLA=$LEGADO_STG" "KILL_FALLA=$LEGADO_STG" -- desplegar staging "$B"
relevo "STOP_FALLA=$LEGADO_STG" "KILL_FALLA=$LEGADO_STG" -- retirar-sin-guarda staging "$B"
comprobar "retirar-sin-guarda: si sigue viva, sale con 1 y la nombra" "1 true si" \
  "$codigo $(en_marcha "$LEGADO_STG") $(contiene "::error::no se pudo parar $LEGADO_STG" "$salida")"
relevo -- retirar-sin-guarda staging "$B"
comprobar "  y en cuanto se puede, la retira" "0 <no existe> to caemanager-staging-app-azul:8080" "$codigo $(en_marcha "$LEGADO_STG") $(ranuras staging)"
: > "$LOG"; relevo -- retirar-sin-guarda staging "$B"
comprobar "  sin nada pendiente no toca nada" "0 0" "$codigo $(grep -cE '^(docker (stop|kill|update|rm)|RECARGA)' "$LOG")"
saliente_staging; mkdir -p "$ESTADO/c/caemanager-staging-app-verde"; echo unhealthy > "$ESTADO/c/caemanager-staging-app-verde/salud"
relevo -- desplegar staging "$B"
relevo -- retirar-sin-guarda staging "$B"
comprobar "  con la que sirve aún sin sanar no para la anotada y sale con 1" "1 true to caemanager-staging-app-verde:8080 caemanager-staging-app-azul:8080" \
  "$codigo $(en_marcha "$AZUL_STG") $(ranuras staging)"
rm "$ESTADO/c/caemanager-staging-app-verde/salud"
relevo -- retirar-sin-guarda staging "$B"
comprobar "  una que siguiera anotada también sale de Caddy" "0 false to caemanager-staging-app-verde:8080" "$codigo $(en_marcha "$AZUL_STG") $(ranuras staging)"
# Conmutación interrumpida: el fichero señala la sana y Caddy puede servir la anterior.
interrumpida() {
  saliente_staging; mkdir -p "$ESTADO/c/$VERDE_STG"; echo unhealthy > "$ESTADO/c/$VERDE_STG/salud"
  relevo -- desplegar staging "$B"; rm "$ESTADO/c/$VERDE_STG/salud"; : > "$LOG"
}
interrumpida; relevo RECARGA_FALLA=1 -- retirar-sin-guarda staging "$B"
comprobar "  si Caddy no acepta la recarga, no para nada: sale con 1" "1 true 0 si" \
  "$codigo $(en_marcha "$AZUL_STG") $(stops_de "$AZUL_STG") $(contiene "::error::no se pudo confirmar que Caddy sirve $VERDE_STG" "$salida")"
interrumpida; relevo CONFIG_FALLA=1 RECARGA_FALLA=1 -- retirar-sin-guarda staging "$B"
comprobar "  si tampoco se puede leer el modo, no para nada: sale con 1" "1 true 0 si" \
  "$codigo $(en_marcha "$AZUL_STG") $(stops_de "$AZUL_STG") $(contiene "::error::no se pudo leer EnvioCorreo__Modo" "$salida")"
interrumpida; relevo "CORREO_AZUL=      EnvioCorreo__Modo: Abierto
      LINEA_SIN_SEPARADOR" -- retirar-sin-guarda staging "$B"
comprobar "  una línea del entorno ilegible no cuenta como modo leído distinto de Abierto: no para nada" "1 true 0 si" \
  "$codigo $(en_marcha "$AZUL_STG") $(stops_de "$AZUL_STG") $(contiene "::error::no se pudo leer EnvioCorreo__Modo" "$salida")"
saliente_staging; relevo -- retirar-sin-guarda staging "$A"
comprobar "  la imagen que sirve sin la guarda con modo Cerrado no se da por buena ni se para" "1 true 0 si" \
  "$codigo $(en_marcha "$AZUL_STG") $(stops_de "$AZUL_STG") $(contiene "::error::$AZUL_STG sirve staging e ignora" "$salida")"
saliente_staging; relevo "CORREO_VERDE=      EnvioCorreo__Modo: Abierto" -- retirar-sin-guarda staging "$A"
comprobar "  staging tampoco la da por buena con modo Abierto, como al arrancarla" "1 true" "$codigo $(en_marcha "$AZUL_STG")"
limpio; contenedor caemanager-app-azul "$A"; sin_guarda caemanager-app-azul
fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo -- retirar-sin-guarda produccion "$A"
comprobar "  producción con modo Abierto hace lo que esa imagen haría: vale" "0 true" "$codigo $(en_marcha caemanager-app-azul)"
ranura_sin_anotar() {
  limpio; contenedor "$LEGADO_STG" "$A"; contenedor "$VERDE_STG" "$A"; sin_guarda "$VERDE_STG"
  fichero staging "to $LEGADO_STG:8080"; fichero produccion "to caemanager-app-azul:8080"
}
ranura_sin_anotar; relevo "STOP_FALLA=$VERDE_STG" "KILL_FALLA=$VERDE_STG" -- desplegar staging "$B"
comprobar "una ranura sin anotar que ignora la guarda también se busca" "1 true" "$codigo $(en_marcha "$VERDE_STG")"
limpio; contenedor caemanager-staging-app "$A"; sin_guarda caemanager-staging-app
fichero staging "to caemanager-staging-app:8080"; fichero produccion "to caemanager-app-azul:8080"
relevo -- desplegar staging "$B"
comprobar "el contenedor anterior a P1-F2 se borra, que no tiene servicio" "0 <no existe>" "$codigo $(en_marcha caemanager-staging-app)"
limpio; contenedor caemanager-staging-app-azul "$A"; fichero staging "to caemanager-staging-app-azul:8080"; fichero produccion "to caemanager-app-azul:8080"
relevo -- desplegar staging "$B"
comprobar "saliente que declara la guarda: drena como siempre" "0 to caemanager-staging-app-verde:8080 caemanager-staging-app-azul:8080 1 true" \
  "$codigo $(ranuras staging) $(grep -c '^systemd-run' "$LOG") $(en_marcha caemanager-staging-app-azul)"
saliente_produccion() {
  limpio; contenedor caemanager-app-azul "$A"; sin_guarda caemanager-app-azul
  fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
}
saliente_produccion; relevo -- desplegar produccion "$B"
comprobar "producción con Abierto: la saliente sin la etiqueta drena con normalidad" "0 to caemanager-app-verde:8080 caemanager-app-azul:8080 1 true" \
  "$codigo $(ranuras produccion) $(grep -c '^systemd-run' "$LOG") $(en_marcha caemanager-app-azul)"
saliente_produccion; relevo "CORREO_VERDE=      EnvioCorreo__Modo: Cerrado" -- desplegar produccion "$B"
comprobar "producción con otro modo: se retira sin drenar" "0 to caemanager-app-verde:8080 0 false" \
  "$codigo $(ranuras produccion) $(grep -c '^systemd-run' "$LOG") $(en_marcha caemanager-app-azul)"

echo "la etiqueta y el Dockerfile"
comprobar "el Dockerfile declara la etiqueta que lee el guion" 1 "$(tr -d '\r' < "$AQUI/../Dockerfile" | grep -cx 'LABEL es.talveg.guarda-correo="1"')"
comprobar "  en la etapa final, la que se despliega" si \
  "$(l_f="$(grep -n '^FROM ' "$AQUI/../Dockerfile" | tail -1 | cut -d: -f1)"; l_l="$(grep -n '^LABEL es.talveg.guarda-correo=' "$AQUI/../Dockerfile" | cut -d: -f1)"; [ -n "$l_f" ] && [ -n "$l_l" ] && [ "$l_l" -gt "$l_f" ] && echo si || echo "no ($l_f/$l_l)")"
comprobar "  y no en deploy.yml, que la pondría a cualquier commit que construya" 0 "$(grep -c 'es.talveg.guarda-correo' "$AQUI/../.github/workflows/deploy.yml")"
comprobar "el guion lee ese mismo nombre" 1 "$(grep -cx 'ETIQUETA_GUARDA_CORREO="es.talveg.guarda-correo"' "$GUION")"
DI_CORREO="$AQUI/../src/CaeManager.Infrastructure/DependencyInjection/InfrastructureServiceCollectionExtensions.cs"
comprobar "lo que la etiqueta declara: SMTP y Microsoft 365 se registran detrás de la guarda" "1 1" \
  "$(grep -c 'ActivatorUtilities.CreateInstance<GuardaEnvioEmailService>' "$DI_CORREO") $(grep -c 'ActivatorUtilities.CreateInstance<GuardaEnvioMicrosoft365GraphClient>' "$DI_CORREO")"

comprobar "ningún compose da valor a la clave: la decide cada .env" "0 0" \
  "$(grep -c 'EnvioCorreo__Modo' "$AQUI/local/docker-compose.produccion.yml") $(grep -c 'EnvioCorreo__Modo' "$AQUI/local/docker-compose.staging.yml")"
comprobar "los dos .env de ejemplo la llevan activa" "1 1" \
  "$(grep -c '^EnvioCorreo__Modo=[A-Za-z]' "$AQUI/local/.env.example") $(grep -c '^EnvioCorreo__Modo=[A-Za-z]' "$AQUI/local/.env.staging.example")"
comprobar "el ejemplo de staging nace Cerrado, que el relevo admite allí sin lista" 1 \
  "$(tr -d '\r' < "$AQUI/local/.env.staging.example" | grep -cx 'EnvioCorreo__Modo=Cerrado')"

echo "conexiones_establecidas"
limpio; contenedor x "$A" true 3
# shellcheck source=deploy/relevo-app.sh
n="$(source "$GUION"; conexiones_establecidas x)"
comprobar "cuenta las ESTABLISHED al 8080 sin loopback ni TIME_WAIT" 3 "$n"
n="$(source "$GUION"; conexiones_establecidas no-existe)"
comprobar "si no se puede leer, nada (no un 0)" "" "$n"

echo "drenar"
limpio; contenedor caemanager-app-verde "$B"; contenedor caemanager-app-azul "$A" true 2 1 0 0
fichero produccion "to caemanager-app-verde:8080 caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo -- drenar produccion caemanager-app-azul id-caemanager-app-azul 1800
comprobar "espera a dos lecturas seguidas sin conexiones y retira" "0 4" "$codigo $(grep -c 'cat /proc/net/tcp' "$LOG")"
comprobar "  bajo el cerrojo de despliegue" si "$(contiene "flock -w 600 9" "$(log)")"
comprobar "  quita la saliente de Caddy antes de pararla" si "$(contiene "RECARGA produccion=[to caemanager-app-verde:8080]" "$(log)")"
l_rec="$(grep -n '^RECARGA' "$LOG" | tail -1 | cut -d: -f1)"; l_stop="$(grep -n 'docker stop -t 30 caemanager-app-azul' "$LOG" | cut -d: -f1)"
comprobar "  orden: recarga < stop" si "$([ -n "$l_rec" ] && [ -n "$l_stop" ] && [ "$l_rec" -lt "$l_stop" ] && echo si || echo "no ($l_rec/$l_stop)")"
comprobar "  la para sin borrarla (es una ranura)" "false 0" "$(en_marcha caemanager-app-azul) $(grep -c '^docker rm' "$LOG")"

limpio; contenedor caemanager-app-azul "$B"; contenedor caemanager-app "$A" true 5
fichero produccion "to caemanager-app-azul:8080 caemanager-app:8080"; fichero staging "to caemanager-staging-app:8080"
relevo -- drenar produccion caemanager-app id-caemanager-app 0
comprobar "vencido el máximo retira aunque haya conexiones" "0 to caemanager-app-azul:8080" "$codigo $(ranuras produccion)"
comprobar "  y el contenedor anterior a P1-F2 se borra" "<no existe>" "$(en_marcha caemanager-app)"

limpio; contenedor caemanager-app-azul "$A" true 0 0; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo -- drenar produccion caemanager-app-azul otro-id 1800
comprobar "si el contenedor ya no es el que drenaba (se recreó), no lo toca" "0 true 0" "$codigo $(en_marcha caemanager-app-azul) $(grep -c '^docker stop' "$LOG")"

limpio; contenedor caemanager-app-azul "$A" true 0 0; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
relevo -- drenar produccion caemanager-app-azul id-caemanager-app-azul 1800
comprobar "nunca para la ranura activa" "true 0" "$(en_marcha caemanager-app-azul) $(grep -c '^docker stop' "$LOG")"

limpio; contenedor caemanager-app-azul "$A" false; fichero produccion "to caemanager-app-verde:8080 caemanager-app-azul:8080"
relevo -- drenar produccion caemanager-app-azul id-caemanager-app-azul 1800
comprobar "si ya está parada, termina sin más" "0 0" "$codigo $(grep -c '^docker stop' "$LOG")"

limpio; contenedor caemanager-app-verde "$B"; echo unhealthy > "$ESTADO/c/caemanager-app-verde/salud"; contenedor caemanager-app-azul "$A" true 0 0
fichero produccion "to caemanager-app-verde:8080 caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
salida=$(timeout 5 bash "$GUION" drenar produccion caemanager-app-azul id-caemanager-app-azul 0 2>&1); codigo=$?
comprobar "con la activa no sana, la saliente no se retira y el drenaje sigue reintentando" "124 true to caemanager-app-verde:8080 caemanager-app-azul:8080" \
  "$codigo $(en_marcha caemanager-app-azul) $(ranuras produccion)"

echo "ci-deploy.sh y volver-atras.sh lo usan"
comprobar "ci-deploy.sh hace el relevo en vez de un up de todo el stack" "1 0" \
  "$(grep -c '^    if ! bash /opt/talveg/deploy/relevo-app.sh desplegar "\$ENTORNO" "\$SHA" < /dev/null; then$' "$AQUI/ci-deploy.sh") $(grep -cE '^[^#]*docker compose [^|]* up ' "$AQUI/ci-deploy.sh")"
comprobar "volver-atras.sh también" "1 0" \
  "$(grep -c 'bash "\$RELEVO_APP" desplegar "\$entorno" "\$sha"' "$AQUI/volver-atras.sh") $(grep -cE '^[^#]*docker compose [^|]* up ' "$AQUI/volver-atras.sh")"
comprobar "volver-atras.sh pide la guarda con la orden que este guion atiende" 1 \
  "$(grep -c 'bash "\$RELEVO_APP" comprobar-guarda "\$entorno" "\$sha" < /dev/null' "$AQUI/volver-atras.sh")"

# Mutaciones: cada una devuelve un defecto concreto y su caso tiene que verlo.
if [ -z "${RELEVO_GUION:-}" ]; then
  echo "mutaciones"
  mutar() { # NOMBRE SED ESCENARIO COMPROBACIÓN
    local nombre=$1 expr=$2 esc=$3 comp=$4
    local m="$TMP/mutante.sh" rc=0
    sed "$expr" "$GUION" > "$m" || { echo "  FALLO al aplicar la mutación '$nombre'" >&2; exit 1; }
    cmp -s "$GUION" "$m" || rc=$?
    case "$rc" in
      0) echo "  FALLO la mutación '$nombre' no cambia el guion" >&2; exit 1 ;;
      1) ;; # Solo las copias distintas pueden probar el escenario.
      *) echo "  FALLO al comparar la mutación '$nombre'" >&2; exit 1 ;;
    esac
    "$esc" "$m"
    comprobar "mutación '$nombre' la caza su caso" si "$("$comp")"
  }
  esc_recarga() { limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
                  salida=$(RECARGA_FALLA=1 bash "$1" desplegar produccion "$B" 2>&1); codigo=$?; }
  comp_recarga() { [ "$(ranuras produccion)" != "to caemanager-app-azul:8080" ] && echo si || echo no; }
  mutar "no restaura el fichero si Caddy rechaza la conmutación" \
    's#^        if escribir_ranuras "\$entorno" "\${antes\[0\]}" "\${antes\[1\]:-}" #        if : #' esc_recarga comp_recarga

  esc_volcado() { limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
                  salida=$(COMPOSE_FALLA=1 bash "$1" desplegar produccion "$B" 2>&1); codigo=$?; }
  comp_volcado() { printf '%s\n' "$salida" | grep -q 'CENTINELA' && echo si || echo no; }
  mutar "la ranura fallida vuelca sus logs a la salida (log público del run)" \
    's#^    bash "\$VOLCADO_LOGS_GUION" "\$etiqueta" "\$contenedor" < /dev/null >&2 \\$#    docker logs --tail 300 "$contenedor" >\&2; true \\#' esc_volcado comp_volcado

  esc_servicios() { limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
                    salida=$(SERVICIOS_FALLA=1 bash "$1" desplegar produccion "$B" 2>&1); codigo=$?; }
  mutar "el error de config --services sale por la salida" \
    's#config --services 2>/dev/null)"; then$#config --services)"; then#' esc_servicios comp_volcado
  esc_config_q() { limpio; contenedor caemanager-app "$C"; echo "/etc/caddy/Caddyfile /data" > "$ESTADO/c/caemanager-caddy/montajes"
                   salida=$(CONFIG_Q_FALLA=1 bash "$1" desplegar produccion "$A" 2>&1); codigo=$?; }
  mutar "el error de config -q (transición de Caddy) sale por la salida" \
    's#config -q > /dev/null 2>&1 ); then$#config -q ); then#' esc_config_q comp_volcado

  esc_activa() { limpio; contenedor caemanager-app-azul "$A" true 0 0; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
                 timeout 20 bash "$1" drenar produccion caemanager-app-azul id-caemanager-app-azul 1800 > /dev/null 2>&1; }
  comp_activa() { [ "$(en_marcha caemanager-app-azul)" = false ] && echo si || echo no; }
  mutar "para la ranura activa" 's#^    if \[ "\$a" = "\$contenedor" \]; then$#    if false; then#' esc_activa comp_activa

  esc_id() { limpio; contenedor caemanager-app-verde "$B"; contenedor caemanager-app-azul "$A" true 0 0; fichero produccion "to caemanager-app-verde:8080 caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
             timeout 20 bash "$1" drenar produccion caemanager-app-azul otro-id 1800 > /dev/null 2>&1; }
  comp_id() { [ "$(en_marcha caemanager-app-azul)" = false ] && echo si || echo no; }
  mutar "no comprueba que el contenedor sea el mismo" \
    's#^    if \[ "\$(id_de "\$contenedor")" != "\$id" \]; then$#    if false; then#; s#^        if \[ "\$(id_de "\$contenedor")" != "\$id" \] || ! en_marcha "\$contenedor"; then$#        if ! en_marcha "$contenedor"; then#' esc_id comp_id

  esc_drena2() { limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
                 salida=$(bash "$1" desplegar produccion "$B" 2>&1); }
  comp_drena() { [ "$(ranuras produccion)" != "to caemanager-app-verde:8080 caemanager-app-azul:8080" ] && echo si || echo no; }
  mutar "la anterior no queda detrás para drenar (corte inmediato)" \
    's#escribir_ranuras "\$entorno" "\$cont_nueva" "\$activa_"; then$#escribir_ranuras "$entorno" "$cont_nueva"; then#' esc_drena2 comp_drena

  esc_sana() { limpio; contenedor caemanager-app-verde "$B" false; contenedor caemanager-app-azul "$A" true 0 0
               fichero produccion "to caemanager-app-verde:8080 caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
               timeout 5 bash "$1" drenar produccion caemanager-app-azul id-caemanager-app-azul 0 > /dev/null 2>&1; }
  comp_sana() { [ "$(en_marcha caemanager-app-azul)" = false ] && echo si || echo no; }
  mutar "retira la saliente aunque la activa no esté sana" \
    's#^    if \[ -z "\$a" \] || ! sana "\$a"; then$#    if false; then#' esc_sana comp_sana

  esc_cero() { limpio; contenedor caemanager-app-verde "$B"; contenedor caemanager-app-azul "$A" true 3 3 3 3 3 3
               fichero produccion "to caemanager-app-verde:8080 caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
               timeout 10 bash "$1" drenar produccion caemanager-app-azul id-caemanager-app-azul 0 > /dev/null 2>&1; }
  comp_cero() { [ "$(en_marcha caemanager-app-azul)" = true ] && echo si || echo no; }
  mutar "el máximo de drenaje no se respeta" \
    's#^        if \[ "\$vacias" -ge 2 \] || \[ \$(( SECONDS - inicio )) -ge "\$max" \]; then$#        if [ "$vacias" -ge 2 ]; then#' esc_cero comp_cero

  esc_correo() { limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
                 CORREO_VERDE="${CORREO_MUTANTE-}" bash "$1" desplegar produccion "$B" > /dev/null 2>&1; }
  comp_correo() { [ "$(ranuras produccion)" != "to caemanager-app-azul:8080" ] && echo si || echo no; }
  mutar "el relevo no exige la guarda de correo" \
    's#^    exigir_guarda_de_correo "\$entorno" "\$sha" "app-\$nueva" || return 1$#    :#' esc_correo comp_correo
  mutar "basta con que cualquier servicio lleve la clave" \
    's#actual = (\$0 == "  " servicio ":"); if (actual) visto = 1;#actual = 1; visto = 1;#' esc_correo comp_correo
  mutar "una sección que no es services cuenta como servicio" \
    's#en_servicios = (\$0 == "services:");#en_servicios = 1;#' esc_correo comp_correo
  CORREO_MUTANTE='      EnvioCorreo__Modo: ""'
  mutar "un valor vacío cuenta como presente" \
    's#presente = (valor != "" \&\& valor != "null" \&\& valor != "~")#presente = 1#' esc_correo comp_correo
  unset CORREO_MUTANTE

  esc_staging() { limpio; contenedor caemanager-staging-app-azul "$A"; fichero staging "to caemanager-staging-app-azul:8080"; fichero produccion "to caemanager-app-azul:8080"
                  CORREO_VERDE="$CORREO_MUTANTE" bash "$1" desplegar staging "$B" > /dev/null 2>&1; }
  comp_staging() { [ "$(ranuras staging)" != "to caemanager-staging-app-azul:8080" ] && echo si || echo no; }
  CORREO_MUTANTE='      EnvioCorreo__Modo: Abierto'
  mutar "staging no exige Cerrado ni SoloPermitidos" \
    's#^    \[ "\$entorno" = staging \] \&\& modo_exigido="\$MODOS_CORREO_STAGING" #    [ "$entorno" = staging ] \&\& #' esc_staging comp_staging
  mutar "un modo distinto de los admitidos no aborta" \
    's#if (discrepa) exit 3#if (0) exit 3#' esc_staging comp_staging
  mutar "la comparación con los modos admitidos va al revés" \
    's#if (v == partes\[i\]) return 1#if (v != partes[i]) return 1#' esc_staging comp_staging
  mutar "staging admite Abierto" \
    's#^MODOS_CORREO_STAGING="Cerrado|SoloPermitidos"$#MODOS_CORREO_STAGING="Cerrado|SoloPermitidos|Abierto"#' esc_staging comp_staging
  CORREO_MUTANTE='      EnvioCorreo__Modo: Cerrado
      ENVIOCORREO__MODO: Abierto'
  mutar "otra grafía de la clave no cuenta" \
    's#clave_n = tolower(clave); lista_n = tolower(lista)#clave_n = clave; lista_n = lista#; s#nombre = tolower(nombre); #nombre = nombre; #' esc_staging comp_staging
  CORREO_MUTANTE='      EnvioCorreo__Modo: Cerrado
      EnvioCorreo:Modo: Abierto'
  mutar "«:» en el nombre no cuenta como «__»" \
    's#gsub(/:/, "__", nombre)#nombre = nombre#' esc_staging comp_staging
  CORREO_MUTANTE='      EnvioCorreo__Modo: Cerrado
      "EnvioCorreo:Modo": Abierto'
  mutar "un nombre entrecomillado no cuenta" \
    's#nombre = substr(nombre, 2, length(nombre) - 2)#nombre = nombre#' esc_staging comp_staging
  CORREO_MUTANTE='      EnvioCorreo__Modo: Cerrado
      LINEA_SIN_SEPARADOR'
  mutar "una línea ilegible no aborta" \
    's#if (ilegible) exit 5#if (0) exit 5#' esc_staging comp_staging
  esc_ilegible_retirar() { interrumpida; CORREO_AZUL='      EnvioCorreo__Modo: Abierto
      LINEA_SIN_SEPARADOR' bash "$1" retirar-sin-guarda staging "$B" > /dev/null 2>&1; }
  comp_ilegible_retirar() { [ "$(en_marcha "$AZUL_STG")" = false ] && echo si || echo no; }
  mutar "una línea ilegible cuenta como modo leído distinto de Abierto" \
    's#if (ilegible) exit 5#if (ilegible) exit 3#' esc_ilegible_retirar comp_ilegible_retirar
  CORREO_MUTANTE='      EnvioCorreo__Modo: Solo Permitidos
      EnvioCorreo__DestinatariosPermitidos__0: una@ejemplo.invalid'
  mutar "el modo se compara sin los espacios de dentro" \
    's#valor = crudo_de(resto)#valor = valor_de($0)#' esc_staging comp_staging
  CORREO_MUTANTE='      ENVIOCORREO__MODO: SoloPermitidos
      EnvioCorreo__Modo: Cerrado'
  mutar "dos grafías con modos admitidos distintos no abortan" \
    's#(vistos++ \&\& valor != modo)#0#' esc_staging comp_staging
  CORREO_MUTANTE='      EnvioCorreo__Modo: SoloPermitidos'
  mutar "SoloPermitidos sin lista pasa" \
    's#\&\& !direcciones)) exit 4#\&\& 0)) exit 4#' esc_staging comp_staging
  mutar "staging no pide la lista para SoloPermitidos" \
    's# modo_con_lista="\$MODO_CORREO_CON_LISTA" lista=# lista=#' esc_staging comp_staging
  CORREO_MUTANTE='      EnvioCorreo__Modo: SoloPermitidos
      EnvioCorreo__DestinatariosPermitidos__0: una@ejemplo.invalid
      EnvioCorreo__DestinatariosPermitidos__1: Otra <otra@ejemplo.invalid>'
  mutar "una entrada mala no invalida la lista si hay otra buena" \
    's#else lista_mala = 1#else lista_mala = 0#' esc_staging comp_staging
  mutar "la dirección no se comprueba" \
    's#\&\& crudo_de(resto) ~ exacta) direcciones++#) direcciones++#' esc_staging comp_staging
  CORREO_MUTANTE='      EnvioCorreo__Modo: SoloPermitidos
      EnvioCorreo__DestinatariosPermitidos__0: una@ejemplo.invalid
      ENVIOCORREO__DESTINATARIOSPERMITIDOS__1: Otra <otra@ejemplo.invalid>'
  mutar "otra grafía de la lista no cuenta" \
    's#clave_n = tolower(clave); lista_n = tolower(lista)#clave_n = clave; lista_n = lista#; s#nombre = tolower(nombre); #nombre = nombre; #' esc_staging comp_staging
  CORREO_MUTANTE='      EnvioCorreo__Modo: SoloPermitidos
      EnvioCorreo__DestinatariosPermitidos: una@ejemplo.invalid'
  mutar "la clave sin índice cuenta como lista" \
    's#if (nombre ~ hijo \&\& #if (#' esc_staging comp_staging
  CORREO_MUTANTE='      EnvioCorreo__Modo: SoloPermitidos
      EnvioCorreo__DestinatariosPermitidos__0__x: una@ejemplo.invalid'
  mutar "una clave anidada bajo el índice cuenta como entrada" \
    's#"__\[0-9\]+\$"#"__[0-9]+"#' esc_staging comp_staging
  CORREO_MUTANTE='      EnvioCorreo__Modo: SoloPermitidos
      EnvioCorreo__DestinatariosPermitidos__a: una@ejemplo.invalid'
  mutar "un índice que no es número cuenta como entrada" \
    's#"__\[0-9\]+\$"#"__[^_]+$"#' esc_staging comp_staging
  CORREO_MUTANTE='      EnvioCorreo__Modo: Cerrado
      EnvioCorreo__DestinatariosPermitidos__0: ""'
  mutar "con Cerrado la lista no se mira" \
    's#if (lista_mala || (modo_con_lista#if ((modo == modo_con_lista \&\& lista_mala) || (modo_con_lista#' esc_staging comp_staging
  unset CORREO_MUTANTE

  esc_staging_lista() { limpio; contenedor caemanager-staging-app-azul "$A"; fichero staging "to caemanager-staging-app-azul:8080"; fichero produccion "to caemanager-app-azul:8080"
                        CORREO_VERDE='      EnvioCorreo__Modo: SoloPermitidos
      EnvioCorreo__DestinatariosPermitidos__0: una@ejemplo.invalid' bash "$1" desplegar staging "$B" > /dev/null 2>&1; }
  comp_staging_lista() { [ "$(ranuras staging)" = "to caemanager-staging-app-azul:8080" ] && echo si || echo no; }
  mutar "staging vuelve a exigir solo Cerrado" \
    's#^MODOS_CORREO_STAGING="Cerrado|SoloPermitidos"$#MODOS_CORREO_STAGING="Cerrado"#' esc_staging_lista comp_staging_lista
  mutar "una dirección exacta no cuenta" \
    's#direcciones++#lista_mala = 1#' esc_staging_lista comp_staging_lista

  esc_prod_abierto() { limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
                       bash "$1" desplegar produccion "$B" > /dev/null 2>&1; }
  comp_prod_abierto() { [ "$(ranuras produccion)" = "to caemanager-app-azul:8080" ] && echo si || echo no; }
  mutar "producción también exige Cerrado o SoloPermitidos" \
    's#^    \[ "\$entorno" = staging \] \&\& modo_exigido=#    modo_exigido=#' esc_prod_abierto comp_prod_abierto

  esc_orden() { limpio; contenedor caemanager-app-azul "$A"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
                CORREO_VERDE= bash "$1" comprobar-guarda produccion "$B" > /dev/null 2>&1; codigo=$?; }
  comp_orden() { [ "$codigo" = 0 ] && echo si || echo no; }
  mutar "la orden comprobar-guarda no comprueba nada" \
    's#^    exigir_guarda_de_correo "\$entorno" "\$sha" "app-\$nueva"$#    :#' esc_orden comp_orden

  esc_img_staging() { limpio; contenedor caemanager-staging-app-azul "$A"; sin_guarda "$B"; fichero staging "to caemanager-staging-app-azul:8080"; fichero produccion "to caemanager-app-azul:8080"
                      bash "$1" desplegar staging "$B" > /dev/null 2>&1; }
  comp_img_staging() { [ "$(ranuras staging)" != "to caemanager-staging-app-azul:8080" ] && echo si || echo no; }
  mutar "no se mira la etiqueta de la imagen de destino" \
    's#^    if ! declara_guarda_de_correo "caemanager:\$sha"; then$#    if false; then#' esc_img_staging comp_img_staging
  esc_img_inspect() { limpio; contenedor caemanager-staging-app-azul "$A"; fichero staging "to caemanager-staging-app-azul:8080"; fichero produccion "to caemanager-app-azul:8080"
                      INSPECT_GUARDA_FALLA=1 bash "$1" desplegar staging "$B" > /dev/null 2>&1; }
  mutar "un fallo de inspect cuenta como que la declara" \
    's#"\$1" 2>/dev/null || true)" = 1 \]$#"$1" 2>/dev/null || echo 1)" = 1 ]#' esc_img_inspect comp_img_staging

  esc_img_prod() { limpio; contenedor caemanager-app-azul "$A"; sin_guarda "$B"; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
                   CORREO_VERDE='      EnvioCorreo__Modo: Cerrado' bash "$1" desplegar produccion "$B" > /dev/null 2>&1; }
  comp_img_prod() { [ "$(ranuras produccion)" != "to caemanager-app-azul:8080" ] && echo si || echo no; }
  mutar "producción no exige Abierto a una imagen sin la etiqueta" \
    's#^        modo_exigido="\$MODO_CORREO_SIN_GUARDA"$#        :#' esc_img_prod comp_img_prod

  esc_sal() { limpio; contenedor caemanager-staging-app-azul "$A"; sin_guarda caemanager-staging-app-azul; fichero staging "to caemanager-staging-app-azul:8080"; fichero produccion "to caemanager-app-azul:8080"
              bash "$1" desplegar staging "$B" > /dev/null 2>&1; }
  comp_sal() { [ "$(en_marcha caemanager-staging-app-azul)" = true ] && echo si || echo no; }
  mutar "la saliente sin la etiqueta drena igual" \
    's#^        if saliente_ignora_la_guarda "\$entorno" "\$sha" "app-\$nueva" "\$activa_"; then$#        if false; then#' esc_sal comp_sal

  esc_sal_insana() { limpio; contenedor caemanager-staging-app-azul "$A"; sin_guarda caemanager-staging-app-azul; fichero staging "to caemanager-staging-app-azul:8080"; fichero produccion "to caemanager-app-azul:8080"
                     mkdir -p "$ESTADO/c/caemanager-staging-app-verde"; echo unhealthy > "$ESTADO/c/caemanager-staging-app-verde/salud"
                     bash "$1" desplegar staging "$B" > /dev/null 2>&1; }
  comp_sal_insana() { [ "$(en_marcha caemanager-staging-app-azul)" = false ] && echo si || echo no; }
  mutar "se retira la saliente aunque la nueva no esté sana" \
    's#^    if ! sana "\$nueva"; then$#    if false; then#' esc_sal_insana comp_sal_insana

  esc_parada() { saliente_staging; STOP_FALLA="$AZUL_STG" KILL_FALLA="$AZUL_STG" bash "$1" desplegar staging "$B" > /dev/null 2>&1; codigo=$?; }
  comp_parada() { [ "$codigo" = 0 ] && echo si || echo no; }
  mutar "la parada se da por buena sin mirar el contenedor" \
    's#^parada_confirmada() { ! puede_estar_en_marcha "\$1"; }$#parada_confirmada() { true; }#' esc_parada comp_parada
  mutar "el relevo no falla si la imagen sin guarda sigue viva" \
    's#^    if \[ "\$sin_guarda_viva" != 0 \]; then$#    if false; then#' esc_parada comp_parada

  esc_forzar() { saliente_staging; STOP_FALLA="$AZUL_STG" bash "$1" desplegar staging "$B" > /dev/null 2>&1; }
  comp_forzar() { [ "$(en_marcha "$AZUL_STG")" = true ] && echo si || echo no; }
  mutar "no se fuerza la parada" \
    's#^        timeout "\$RELEVO_TOPE_KILL" docker kill "\$contenedor" > /dev/null 2>&1 || true$#        :#' esc_forzar comp_forzar

  esc_previa() { saliente_previa; STOP_FALLA="$VERDE_STG" KILL_FALLA="$VERDE_STG" bash "$1" desplegar staging "$B" > /dev/null 2>&1; codigo=$?; }
  mutar "una saliente previa sin la etiqueta queda en un aviso" \
    's#^        if puede_estar_en_marcha "\$previa" \&\& saliente_ignora_la_guarda "\$entorno" "\$sha" "app-\$nueva" "\$previa"; then$#        if false; then#' esc_previa comp_parada
  esc_previa_ilegible() { saliente_previa; : > "$ESTADO/c/$VERDE_STG/estado_perdido"; STOP_FALLA="$VERDE_STG" KILL_FALLA="$VERDE_STG" bash "$1" desplegar staging "$B" > /dev/null 2>&1; codigo=$?; }
  mutar "el estado ilegible de una saliente previa cuenta como parada" \
    's#^        if puede_estar_en_marcha "\$previa" \&\& #        if en_marcha "$previa" \&\& #' esc_previa_ilegible comp_parada

  esc_reintento() { saliente_anterior; STOP_FALLA="$LEGADO_STG" KILL_FALLA="$LEGADO_STG" bash "$1" desplegar staging "$B" > /dev/null 2>&1
                    STOP_FALLA="$LEGADO_STG" KILL_FALLA="$LEGADO_STG" bash "$1" desplegar staging "$C" > /dev/null 2>&1; codigo=$?; }
  mutar "el reintento solo mira lo anotado en el fichero" \
    's#^        if puede_estar_en_marcha "\$c" \&\& saliente_ignora_la_guarda "\$entorno" "\$sha" "\$servicio" "\$c"; then$#        if false; then#' esc_reintento comp_parada

  esc_ausente() { saliente_previa; rm -rf "$ESTADO/c/$VERDE_STG"; bash "$1" desplegar staging "$B" > /dev/null 2>&1; codigo=$?; }
  comp_ausente() { [ "$codigo" != 0 ] && echo si || echo no; }
  mutar "un contenedor inexistente cuenta como vivo" \
    's#^        \*\[Nn\]"o such object"\*|\*\[Nn\]"o such container"\*) return 1 ;;$#        nunca) return 1 ;;#' esc_ausente comp_ausente

  esc_pendientes() { saliente_anterior; STOP_FALLA="$LEGADO_STG" KILL_FALLA="$LEGADO_STG" bash "$1" desplegar staging "$B" > /dev/null 2>&1
                     STOP_FALLA="$LEGADO_STG" KILL_FALLA="$LEGADO_STG" bash "$1" retirar-sin-guarda staging "$B" > /dev/null 2>&1; codigo=$?; }
  mutar "retirar-sin-guarda sale bien con la imagen viva" \
    's#^    return "\$fallo"$#    return 0#' esc_pendientes comp_parada

  esc_activa_sin_guarda() { saliente_staging; bash "$1" retirar-sin-guarda staging "$A" > /dev/null 2>&1; codigo=$?; }
  mutar "retirar-sin-guarda da por buena la imagen que sirve sin la guarda" \
    's#^    if saliente_ignora_la_guarda "\$entorno" "\$sha" "\$servicio" "\$activa_" || {.*; then$#    if false; then#' esc_activa_sin_guarda comp_parada
  esc_activa_abierto() { saliente_staging; CORREO_VERDE='      EnvioCorreo__Modo: Abierto' bash "$1" retirar-sin-guarda staging "$A" > /dev/null 2>&1; codigo=$?; }
  mutar "staging da por buena la imagen que sirve sin la guarda con modo Abierto" \
    's#^\(    if saliente_ignora_la_guarda "\$entorno" "\$sha" "\$servicio" "\$activa_"\) || {.*; then$#\1; then#' esc_activa_abierto comp_parada

  esc_interrumpida_recarga() { interrumpida; RECARGA_FALLA=1 bash "$1" retirar-sin-guarda staging "$B" > /dev/null 2>&1; }
  esc_interrumpida_modo() { interrumpida; CONFIG_FALLA=1 bash "$1" retirar-sin-guarda staging "$B" > /dev/null 2>&1; }
  comp_azul_parada() { [ "$(en_marcha "$AZUL_STG")" = false ] && echo si || echo no; }
  mutar "retirar-sin-guarda para sin confirmar que Caddy sirve la sana" \
    's#|| ! recargar_caddy; then$#|| false; then#' esc_interrumpida_recarga comp_azul_parada
  mutar "retirar-sin-guarda para sin poder leer el modo" \
    's#^    if \[ "\$modo" != 3 \]; then$#    if false; then#' esc_interrumpida_modo comp_azul_parada

  esc_reinicio() { saliente_staging; REINICIA="$AZUL_STG" bash "$1" desplegar staging "$B" > /dev/null 2>&1; codigo=$?; }
  mutar "no se quita la política de reinicio" \
    's#^        timeout "\$RELEVO_TOPE_KILL" docker update --restart=no "\$contenedor" > /dev/null 2>&1 || true$#        :#' esc_reinicio comp_ausente

  esc_reinicio_sin_update() { saliente_staging; REINICIA="$AZUL_STG" UPDATE_FALLA="$AZUL_STG" bash "$1" desplegar staging "$B" > /dev/null 2>&1; codigo=$?; }
  mutar "la parada no se vuelve a mirar tras la pausa" \
    's#^    sleep "\$RELEVO_ESPERA_PARADA"$#    return 0#' esc_reinicio_sin_update comp_parada

  esc_ranura_sin_anotar() { ranura_sin_anotar; STOP_FALLA="$VERDE_STG" KILL_FALLA="$VERDE_STG" bash "$1" desplegar staging "$B" > /dev/null 2>&1; codigo=$?; }
  mutar "solo se busca sin anotar el contenedor anterior a las ranuras" \
    's#^    for c in "\$base" "\$base-azul" "\$base-verde"; do$#    for c in "$base"; do#' esc_ranura_sin_anotar comp_parada

  esc_salud() { saliente_staging; INSPECT_SALUD_FALLA=caemanager-staging-app-verde bash "$1" desplegar staging "$B" > /dev/null 2>&1; }
  mutar "un fallo al leer la salud cuenta como sin healthcheck" \
    's#^    salud="\$(docker inspect -f .{{if .State.Health}}{{.State.Health.Status}}{{end}}. "\$1" 2>/dev/null)" || return 1$#    salud=""#' esc_salud comp_sal_insana

  esc_sal_ok() { limpio; contenedor caemanager-staging-app-azul "$A"; fichero staging "to caemanager-staging-app-azul:8080"; fichero produccion "to caemanager-app-azul:8080"
                 bash "$1" desplegar staging "$B" > /dev/null 2>&1; }
  comp_sal_ok() { [ "$(en_marcha caemanager-staging-app-azul)" = false ] && echo si || echo no; }
  mutar "se corta también a la saliente que declara la guarda" \
    's#^    declara_guarda_de_correo "\$saliente" \&\& return 1$#    :#' esc_sal_ok comp_sal_ok

  esc_sal_prod() { limpio; contenedor caemanager-app-azul "$A"; sin_guarda caemanager-app-azul; fichero produccion "to caemanager-app-azul:8080"; fichero staging "to caemanager-staging-app-azul:8080"
                   bash "$1" desplegar produccion "$B" > /dev/null 2>&1; }
  comp_sal_prod() { [ "$(en_marcha caemanager-app-azul)" = false ] && echo si || echo no; }
  mutar "producción corta la saliente sin la etiqueta aunque el modo sea Abierto" \
    's#^    ! medir_guarda_de_correo "\$entorno" "\$sha" "\$servicio" "\$MODO_CORREO_SIN_GUARDA"$#    true#' esc_sal_prod comp_sal_prod

  esc_salto() { escenario_salto; echo "${SALIENTE:-$M5}" > "$ESTADO/c/$AZUL/migraciones"; EF_DESTINO="$ef05" bash "$1" desplegar produccion "$B" > /dev/null 2>&1; codigo=$?; }
  comp_migra() { [ "$(ups)" != 0 ] && echo si || echo no; }
  comp_para() { grep -q 'docker stop' "$LOG" && echo si || echo no; }
  comp_no_vuelve() { [ "$(en_marcha $AZUL)" = false ] && echo si || echo no; }
  comp_vuelve() { [ "$(en_marcha $AZUL)" = true ] && echo si || echo no; }
  esc_salto_viejo() { SALIENTE=20260101000000_Anterior esc_salto "$1"; }
  mutar "cualquier versión incompatible se para sola" 's#^    if \[\[ "\$actual" == \*",\$MIGRACION_02A,"\* \&\& #    if [[ #' esc_salto_viejo comp_migra
  esc_salto_medio() { SALIENTE="$M5,$M6" esc_salto "$1"; }
  mutar "se para también una versión con el salto a medias" 's# \&\& "\$actual" != \*",\$SALTO_04,"\*##' esc_salto_medio comp_migra
  esc_salto_copia() { COPIA_FALLA=1 esc_salto "$1"; }
  mutar "se migra sin copia" 's#^    if ! copiar_base "\$entorno" "\$sha"; then$#    if false; then#' esc_salto_copia comp_migra
  esc_salto_lectura() { LECTURA_FALLA=1 esc_salto "$1"; }
  mutar "la copia no se lee entera" 's#^        docker exec -i .*pg_restore .*--file=/dev/null.*$#        true#' esc_salto_lectura comp_migra
  esc_salto_vivo() { STOP_FALLA=$AZUL KILL_FALLA=$AZUL esc_salto "$1"; }
  mutar "se migra con la anterior viva" 's#^        if ! parar_con_tope "\$contenedor"; then$#        if false; then#; s#^    exigir_lectores_inbound "\$entorno" "\$sha" \&\& \[.*#    true || {#' esc_salto_vivo comp_migra
  esc_salto_nada_vivo() { escenario_salto; echo false > "$ESTADO/c/$AZUL/en_marcha"; COPIA_FALLA=1 EF_DESTINO="$ef05" bash "$1" desplegar produccion "$B" > /dev/null 2>&1; }
  mutar "sin nada vivo se migra sin copia" 's#^            f) PARAR_Y_COPIAR=si; .*$#            f) ;;#' esc_salto_nada_vivo comp_migra
  esc_salto_sitio() { LIBRE=1000 esc_salto "$1"; }
  mutar "no se mira el sitio libre" 's# \&\& ! copia_posible "\$entorno"; }; then$# \&\& false; }; then#' esc_salto_sitio comp_para
  esc_salto_up() { RELEVO_ESPERA_SALUD=1 COMPOSE_FALLA=1 esc_salto "$1"; }
  mutar "tras un fallo sin migrar no vuelve la anterior" 's#^    docker start "\$servia".*#    :#' esc_salto_up comp_no_vuelve
  esc_salto_migrado() { COMPOSE_FALLA=1 MIGRA=t esc_salto "$1"; }
  mutar "vuelve la anterior aunque ya haya migraciones" 's#^    if \[ "\$empezado" != f \]; then$#    if false; then#' esc_salto_migrado comp_vuelve
  esc_salto_sesion() { COMPOSE_FALLA=1 SESIONES=1 esc_salto "$1"; }
  mutar "no se espera a que cierre la sesión del migrador" 's#\[ "\$sesiones" = 0 \] \&\& { empezado=#{ empezado=#' esc_salto_sesion comp_vuelve
  esc_salto_corte() { CORTE_EN_COPIA=TERM esc_salto "$1"; }
  mutar "un corte a medias deja la aplicación parada" "s#^            trap 'recuperar_parada || true' EXIT\$#            :#" esc_salto_corte comp_no_vuelve

  esc_7() { escenario_7; [ -z "${CON_DUDA:-}" ] || printf "$CON_DUDA" > "$ESTADO/con-duda"; echo "${ACTIVA7:-$tanda6}" > "$ESTADO/c/$AZUL/migraciones"; EF_DESTINO="$tanda7" bash "$1" desplegar produccion "$B" > /dev/null 2>&1; codigo=$?; }
  esc_7_duda() { CON_DUDA='3\n' esc_7 "$1"; }
  mutar "no se cuentan los contratos antes de parar" 's#^    if \[ "\$SALTO_SIN_ACREDITAR" = si \] \&\& ! exigir_sin.*$#    if false; then#' esc_7_duda comp_para
  esc_7_duda_tarde() { CON_DUDA='0\n3\n' esc_7 "$1"; }
  mutar "no se vuelven a contar tras parar" 's#^    exigir_sin_contratos_con_duda "\$entorno" "\$sha" salvo-siembra || return 1$#    :#; s#^    exigir_sin_contratos_con_duda "\$entorno" "\$sha"$#    :#' esc_7_duda_tarde comp_migra
  esc_7_recuento() { RECUENTO_FALLA=1 esc_7 "$1"; }
  mutar "un recuento que falla cuenta como cero" 's#^    if ! cuantos=.*$#    cuantos="$(contratos_con_duda "$entorno")" || cuantos=0; if false; then#' esc_7_recuento comp_para
  esc_7_prod() { escenario_7; : > "$ESTADO/siembra-con-duda"; EF_DESTINO="$tanda7" bash "$1" desplegar produccion "$B" > /dev/null 2>&1; }
  comp_escribe() { grep -q 'UPDATE public' "$LOG" && echo si || echo no; }
  mutar "en producción también se resuelve el contrato de la siembra" 's#\[ "\$1" = staging \] \&\& \[ "\${2:-}" = salvo-siembra \]#[ "${2:-}" = salvo-siembra ]#; s#^    \[ "\$entorno" = staging \] \&\& \[\[ "\$INV#    [[ "$INV#' esc_7_prod comp_escribe
  esc_7_otra() { ACTIVA7="${tanda6%,*}" esc_7 "$1"; }
  mutar "vale cualquier versión con 04" 's#^    \[ "\$(tr .* = "\$previas" \] || return 1$#    :#' esc_7_otra comp_para
  comp_verde_con_reinicio() { grep -q "update --restart=no $VERDE" "$LOG" && echo no || echo si; }
  mutar "la ranura parada conserva su reinicio" 's#^            RANURAS_CON_REINICIO+=("\$contenedor")$#            :#' esc_7 comp_verde_con_reinicio
  esc_7_migrada() { COMPOSE_FALLA=1 MIGRA="$primera7" RELEVO_ESPERA_SALUD=1 esc_7 "$1"; }
  mutar "la vuelta solo mira migraciones posteriores a la primera del salto" 's#historia_distinta "\$entorno" "\$servia"#salto_empezado "$entorno" 20261229020200_ReservaResumenVencimientos#' esc_7_migrada comp_vuelve
  mutar "sin el primer turno de 8B se permite parar la 6" \
    's# || "\$2" == \*",\$APERTURA_7,"?\*##' esc_8_incompleta comp_para
  esc_9_sin_copia() {
    local GUION="$1"
    escenario_9 false
    echo "$primera9" > "$ESTADO/historia"
    a9 "MIGRA=$ultima9"
  }
  mutar "la 09 permite migrar sin acreditar la copia de 9B" \
    's#^    if .* ! comprobar_copia_9d .*; then$#    if false; then#' esc_9_sin_copia comp_migra
fi

if [ "$fallos" -gt 0 ]; then
  echo "$fallos comprobación(es) fallaron."
  exit 1
fi
echo "Todas las comprobaciones pasaron."
