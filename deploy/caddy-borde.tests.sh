#!/bin/bash
# Proxy de borde con la imagen EXACTA que fija el compose de producción: el
# Caddyfile de deploy/local carga con ella, y Caddy no deja pasar al upstream
# un X-Forwarded-For que llega de fuera. Lo ejecuta el job «Proxy de borde
# (Caddy de producción)» de ci.yml, que el agregador «Build, format y tests»
# exige en success.
#
# POR QUÉ HACE FALTA. La aplicación acepta X-Forwarded-For y X-Forwarded-Proto
# de cualquier remitente (KnownProxies y KnownIPNetworks vacíos, ver
# src/CaeManager.Web/Services/CabecerasDeProxyDeBorde.cs). Que la IP del
# cliente sea auténtica —el limitador del login, el techo por IP de /api/v1,
# el cupo de /extension— depende de que Caddy reemplace esas cabeceras. El
# trinquete SupuestosDelProxyDeBordeTests solo lee el texto del Caddyfile;
# esto mide el comportamiento de la imagen. Staging no levanta su propio
# Caddy, así que sin esta medición la primera ejecución real de una versión
# nueva de Caddy (Dependabot, ecosistema docker) sería producción.
#
# QUÉ HACE, en este orden. Cualquier fallo es rojo.
#   1. Lee del compose de producción la ÚNICA línea `image: caddy:` y exige
#      versión y digest (caddy:<versión>-alpine@sha256:<64 hex>). No hay copia
#      a mano de la imagen en ningún otro sitio que pueda quedarse atrás.
#   2. `caddy validate` del Caddyfile real con esa imagen, sin red, con
#      DOMINIO y ACME_EMAIL de prueba y los dos ficheros de ranuras que
#      escribe deploy/relevo-app.sh. Valida todas las directivas, también las
#      que una versión nueva podría rechazar (lb_policy cookie … fallback,
#      stream_close_delay, handle_errors).
#   3. Levanta ese mismo Caddyfile, sin cambiar una línea, en una red Docker
#      interna (sin salida a Internet: la emisión de certificados de los
#      dominios reales falla en segundo plano y no llega a Let's Encrypt).
#      DOMINIO vale http://borde.test, así que el bloque {$DOMINIO} sirve en
#      claro. El upstream es la propia imagen de Caddy respondiendo con las
#      cabeceras que recibe, con el nombre de la ranura azul de producción.
#      Un cliente en la misma red manda X-Forwarded-For falsificados (uno,
#      una cadena de varios saltos y la cabecera repetida) y un
#      X-Forwarded-Proto falso. Al upstream tiene que llegar exactamente la IP
#      del cliente en X-Forwarded-For y `http` en X-Forwarded-Proto.
#   4. Prueba de sensibilidad: el mismo Caddyfile con la mutación
#      `servers { trusted_proxies static private_ranges }` en las opciones
#      globales TIENE que dejar pasar el valor falso. Si no lo deja pasar, la
#      medición del paso 3 no distingue nada y el guion falla.
#
# Sin montajes de ficheros del runner (docker create + docker cp + docker
# start): vale igual con un Docker remoto o con el runner propio. Sin puertos
# publicados en el host: todo ocurre dentro de la red interna.
set -euo pipefail

RAIZ="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
COMPOSE="${COMPOSE:-$RAIZ/deploy/local/docker-compose.produccion.yml}"
CADDYFILE="${CADDYFILE:-$RAIZ/deploy/local/Caddyfile}"

FALSA="203.0.113.9"
OTRA_FALSA="198.51.100.7"

rojo() {
  echo "::error::$1"
  exit 1
}

# --- 1. La imagen del compose de producción --------------------------------
mapfile -t imagenes < <(tr -d '\r' < "$COMPOSE" | sed -nE 's/^[[:space:]]+image:[[:space:]]+(caddy:[^[:space:]#]+).*$/\1/p')
[[ "${#imagenes[@]}" -eq 1 ]] || rojo "Se esperaba una sola imagen de Caddy en $COMPOSE y hay ${#imagenes[@]}: ${imagenes[*]:-ninguna}."
IMAGEN="${imagenes[0]}"
[[ "$IMAGEN" =~ ^caddy:[0-9]+\.[0-9]+\.[0-9]+-alpine@sha256:[0-9a-f]{64}$ ]] \
  || rojo "La imagen de Caddy del compose no lleva versión exacta y digest: $IMAGEN"
echo "Imagen de Caddy del compose de producción: $IMAGEN"

ID="borde-ci-${GITHUB_RUN_ID:-local}-${GITHUB_RUN_ATTEMPT:-0}-$$"
RED="$ID-red"
TMP="$(mktemp -d)"
CONTENEDORES=("$ID-validar" "$ID-eco" "$ID-caddy" "$ID-mutado" "$ID-cliente")
limpiar() {
  docker rm -f "${CONTENEDORES[@]}" > /dev/null 2>&1 || true
  docker network rm "$RED" > /dev/null 2>&1 || true
  rm -rf "$TMP"
}
trap limpiar EXIT

# Por digest y sin etiqueta (caddy@sha256:…): es el mismo contenido que fija el
# compose, y así ningún comando depende de cómo trate Docker «etiqueta@digest».
digest="${IMAGEN#*@}"
REF="${IMAGEN%%:*}@$digest"
docker pull -q "$REF" > /dev/null
docker image inspect --format '{{join .RepoDigests " "}}' "$REF" | grep -qF "$digest" \
  || rojo "La imagen descargada no trae el digest del compose ($digest)."

# Los dos ficheros de ranuras que importa el Caddyfile, con la forma que les da
# deploy/relevo-app.sh (`to <activa>:8080`).
mkdir -p "$TMP/ranuras"
echo 'to caemanager-app-azul:8080' > "$TMP/ranuras/produccion.caddy"
echo 'to caemanager-staging-app-azul:8080' > "$TMP/ranuras/staging.caddy"

# preparar NOMBRE CADDYFILE [docker create ARGS...] -> contenedor creado, con el
# Caddyfile y las ranuras dentro, sin arrancar.
preparar() {
  local nombre="$1" fichero="$2"
  shift 2
  docker create --name "$nombre" "$@" > /dev/null
  docker cp "$fichero" "$nombre:/etc/caddy/Caddyfile"
  docker cp "$TMP/ranuras" "$nombre:/etc/caddy/ranuras"
}

# --- 2. caddy validate del Caddyfile real -----------------------------------
preparar "$ID-validar" "$CADDYFILE" --network none \
  -e DOMINIO=app.example.com -e ACME_EMAIL=ci@example.com \
  "$REF" caddy validate --config /etc/caddy/Caddyfile --adapter caddyfile
docker start -a "$ID-validar" || true
codigo="$(docker wait "$ID-validar")"
[[ "$codigo" == "0" ]] || rojo "caddy validate rechaza deploy/local/Caddyfile con $IMAGEN (código $codigo). Producción y staging se quedarían sin proxy."
echo "OK: caddy validate acepta el Caddyfile con $IMAGEN"

# --- 3. Medición real del X-Forwarded-For -----------------------------------
docker network create --internal "$RED" > /dev/null

# Upstream de eco: la misma imagen, devolviendo lo que le llega.
printf '%s\n' ':8080 {' \
  '	respond "xff=[{http.request.header.X-Forwarded-For}] proto=[{http.request.header.X-Forwarded-Proto}]" 200' \
  '}' > "$TMP/eco.caddy"
preparar "$ID-eco" "$TMP/eco.caddy" --network "$RED" --network-alias caemanager-app-azul \
  "$REF" caddy run --config /etc/caddy/Caddyfile --adapter caddyfile

# El Caddyfile de producción tal cual.
preparar "$ID-caddy" "$CADDYFILE" --network "$RED" --network-alias borde.test \
  -e DOMINIO=http://borde.test -e ACME_EMAIL=ci@example.com \
  "$REF" caddy run --config /etc/caddy/Caddyfile --adapter caddyfile

# Mutación de sensibilidad: confiar en las redes privadas, donde vive el cliente.
awk '{ print } /^[[:space:]]*email \{\$ACME_EMAIL\}[[:space:]]*$/ { print "\tservers {"; print "\t\ttrusted_proxies static private_ranges"; print "\t}"; n++ } END { if (n != 1) exit 3 }' \
  "$CADDYFILE" > "$TMP/Caddyfile.mutado" \
  || rojo "No se pudo insertar la mutación: el Caddyfile ya no tiene una única línea «email {\$ACME_EMAIL}» en sus opciones globales."
preparar "$ID-mutado" "$TMP/Caddyfile.mutado" --network "$RED" --network-alias borde-mutado.test \
  -e DOMINIO=http://borde-mutado.test -e ACME_EMAIL=ci@example.com \
  "$REF" caddy run --config /etc/caddy/Caddyfile --adapter caddyfile

docker create --name "$ID-cliente" --network "$RED" "$REF" sleep 600 > /dev/null

for c in "$ID-eco" "$ID-caddy" "$ID-mutado" "$ID-cliente"; do
  docker start "$c" > /dev/null
done

IP_CLIENTE="$(docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' "$ID-cliente")"
[[ "$IP_CLIENTE" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]] || rojo "No se pudo leer la IP del cliente (obtenido: «$IP_CLIENTE»)."
echo "IP real del cliente en la red interna: $IP_CLIENTE"

# pedir HOST [--header ...] -> imprime la respuesta del eco a través de Caddy
pedir() {
  local host="$1"
  shift
  docker exec "$ID-cliente" wget -q -O - -T 5 "$@" "http://$host/"
}

# Espera a que cada Caddy responda con el eco (no basta con que escuche: un 502
# mientras el eco arranca no es una respuesta válida).
for host in borde.test borde-mutado.test; do
  listo=""
  for _ in $(seq 1 30); do
    if resp="$(pedir "$host" 2> /dev/null)" && [[ "$resp" == xff=* ]]; then listo=1; break; fi
    sleep 1
  done
  if [[ -z "$listo" ]]; then
    docker logs "$ID-caddy" 2>&1 | tail -n 40 || true
    docker logs "$ID-mutado" 2>&1 | tail -n 20 || true
    docker logs "$ID-eco" 2>&1 | tail -n 20 || true
    rojo "Caddy no respondió con el eco en http://$host/ en 30 s: el Caddyfile no arranca o no llega al upstream con $IMAGEN."
  fi
done

ESPERADO="xff=[$IP_CLIENTE] proto=[http]"
FALLOS=0
# medir DESCRIPCION [--header ...]
medir() {
  local desc="$1" resp
  shift
  resp="$(pedir borde.test "$@")" || { echo "FALLO: $desc — la petición no respondió" >&2; FALLOS=$((FALLOS + 1)); return; }
  if [[ "$resp" == "$ESPERADO" && "$resp" != *"$FALSA"* && "$resp" != *"$OTRA_FALSA"* ]]; then
    echo "OK: $desc — al upstream llega «$resp»"
  else
    echo "FALLO: $desc — esperado «$ESPERADO», llega «$resp»" >&2
    FALLOS=$((FALLOS + 1))
  fi
}

medir "sin cabeceras de reenvío"
medir "X-Forwarded-For falso y X-Forwarded-Proto falso" \
  --header "X-Forwarded-For: $FALSA" --header "X-Forwarded-Proto: https"
medir "cadena de varios saltos" --header "X-Forwarded-For: $FALSA, $OTRA_FALSA"
medir "cabecera repetida" --header "X-Forwarded-For: $FALSA" --header "X-Forwarded-For: $OTRA_FALSA"

(( FALLOS == 0 )) || rojo "Caddy ($IMAGEN) deja llegar al upstream cabeceras de reenvío que puso el cliente ($FALLOS caso(s)). La aplicación las acepta de cualquier remitente: cualquiera podría dictar la IP con la que se limitan el login y /api/v1."

# --- 4. Sensibilidad: la mutación tiene que dejar pasar el valor falso ------
resp="$(pedir borde-mutado.test --header "X-Forwarded-For: $FALSA")" || rojo "El Caddy mutado no respondió."
if [[ "$resp" == *"$FALSA"* ]]; then
  echo "OK: con trusted_proxies static private_ranges el valor falso SÍ llega («$resp»): la medición distingue."
else
  rojo "Con la mutación trusted_proxies el valor falso no llega al upstream («$resp»): la medición no es sensible y su verde no demuestra nada."
fi

echo "Proxy de borde verificado con $IMAGEN."
