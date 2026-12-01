#!/usr/bin/env bash
# Tests de scripts/ci-puerto-postgres.sh, sin Docker: `docker` se sustituye por
# un guion falso en el PATH que imprime lo que diga DOCKER_PORT_SALIDA.
set -uo pipefail

guion="$(cd "$(dirname "$0")" && pwd)/ci-puerto-postgres.sh"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

mkdir -p "$tmp/bin"
cat > "$tmp/bin/docker" <<'FALSO'
#!/usr/bin/env bash
# Registra con qué argumentos lo llamaron, imprime la salida pedida y sale con
# DOCKER_PORT_RC (0 por defecto).
printf '%s\n' "$*" > "${DOCKER_ARGS_FICHERO:?}"
printf '%b' "${DOCKER_PORT_SALIDA:-}"
exit "${DOCKER_PORT_RC:-0}"
FALSO
export DOCKER_ARGS_FICHERO="$tmp/args"
chmod +x "$tmp/bin/docker"

fallos=0
pasados=0

comprobar() {
  local descripcion="$1" esperado_rc="$2" esperado_salida="$3"
  shift 3
  : > "$tmp/env"
  local salida rc
  salida=$(GITHUB_ENV="$tmp/env" PATH="$tmp/bin:$PATH" "$@" 2>/dev/null)
  rc=$?
  if [ "$rc" != "$esperado_rc" ] || [ "$salida" != "$esperado_salida" ]; then
    echo "FALLO: $descripcion (rc=$rc, salida='$salida'; esperaba rc=$esperado_rc, salida='$esperado_salida')"
    fallos=$((fallos + 1))
  else
    pasados=$((pasados + 1))
  fi
}

comprobar "puerto válido por PUERTO_PG" 0 32768 env PUERTO_PG=32768 bash "$guion"
if ! grep -qx 'CAEMANAGER_TESTS_PG=Host=localhost;Port=32768;Username=postgres;Password=postgres' "$tmp/env" \
   || ! grep -qx 'PGPORT=32768' "$tmp/env" || ! grep -qx 'PGHOST=localhost' "$tmp/env"; then
  echo "FALLO: GITHUB_ENV no recibe PGHOST, PGPORT y CAEMANAGER_TESTS_PG"
  fallos=$((fallos + 1))
else
  pasados=$((pasados + 1))
fi

comprobar "PUERTO_PG no numérico" 1 "" env PUERTO_PG=abc bash "$guion"
if [ -s "$tmp/env" ]; then
  echo "FALLO: con un puerto inválido no debe escribirse nada en GITHUB_ENV"
  fallos=$((fallos + 1))
else
  pasados=$((pasados + 1))
fi

comprobar "PUERTO_PG vacío" 1 "" env PUERTO_PG= bash "$guion"
comprobar "docker port con IPv4 e IPv6" 0 49153 \
  env DOCKER_PORT_SALIDA='0.0.0.0:49153\n[::]:49153\n' bash "$guion" contenedor
if [ "$(cat "$tmp/args")" != "port contenedor 5432/tcp" ] \
   || ! grep -qx 'CAEMANAGER_TESTS_PG=Host=localhost;Port=49153;Username=postgres;Password=postgres' "$tmp/env"; then
  echo "FALLO: la forma con contenedor debe pedir 'docker port <id> 5432/tcp' y escribir en GITHUB_ENV (args: $(cat "$tmp/args"))"
  fallos=$((fallos + 1))
else
  pasados=$((pasados + 1))
fi

comprobar "docker port sin salida" 1 "" env DOCKER_PORT_SALIDA='' bash "$guion" contenedor
comprobar "docker port falla" 1 "" env DOCKER_PORT_SALIDA='0.0.0.0:49153\n' DOCKER_PORT_RC=1 bash "$guion" contenedor
comprobar "PUERTO_PG con espacio" 1 "" env PUERTO_PG='5432 ' bash "$guion"
comprobar "PUERTO_PG con salto de línea" 1 "" env PUERTO_PG=$'5432\nPGHOST=otro' bash "$guion"

echo "ci-puerto-postgres: $pasados pasados, $fallos fallidos"
[ "$fallos" -eq 0 ]
