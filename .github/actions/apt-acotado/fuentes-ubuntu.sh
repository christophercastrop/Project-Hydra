#!/usr/bin/env bash
# En cada ejecución, apt-acotado prepara una carpeta de fuentes aislada y vacía.
# Este guion escribe allí las fuentes firmadas de Ubuntu y comprueba con apt
# que estén activos el codename y su -security. Si falta alguno, falla.
#
# Uso: fuentes-ubuntu.sh <codename>     (p. ej. resolute)
#
# Por qué existe: desde la imagen ubuntu26/20261207.23 hay runners (vistos en
# AWS) que arrancan con /etc/apt/sources.list.d/ubuntu.sources vacío: cloud-init
# registra que escribió el fichero, pero queda en 0 bytes
# (actions/runner-images#15501). Sin ninguna fuente de Ubuntu, `apt-get update`
# solo lee packages.microsoft.com, cualquier paquete de Ubuntu da «Unable to
# locate package» y apuntar_fuentes_a (action.yml) no encuentra ningún URIs: que
# reescribir (runs 48630739015 y 48632023822).
#
# La acción deja fuera los repositorios de terceros para que un 403 de
# packages.microsoft.com no bloquee la instalación de paquetes de Ubuntu.
# Se pregunta a apt, sin red y sin root, qué índices descargaría
# (`apt-get indextargets`). Así cuentan solo las fuentes activas (una estrofa con
# `Enabled: no` o una línea comentada no cuentan), y solo las de origen Ubuntu:
# archive.ubuntu.com y sus espejos regionales (azure., us-west-2.ec2., …),
# security.ubuntu.com, el mirror+file de la imagen o un espejo de reserva de
# elegir-espejo.sh, que la propia acción pudo haber puesto antes. Un repositorio
# de terceros, aunque sirva la misma suite, no cuenta. Hacen falta las dos
# suites: el codename y su -security.
#
# Si se reutiliza el guion con fuentes existentes, solo se escribe lo que no
# sirve otro fichero para no duplicar una suite con un Signed-By distinto.
# Las estrofas son las de la imagen en una máquina sana (mismo mirror+file,
# suites, componentes y Signed-By),
# así que apt sigue verificando cada InRelease con el llavero de Ubuntu de la
# imagen. Ni trusted ni verificación desactivada (AptAcotadoEnCiTests lo
# vigila). Después se vuelve a preguntar a apt: tiene que ver las dos suites
# desde un origen Ubuntu y cada estrofa escrita tiene que llevar su firma, o el
# guion falla cerrado.
#
# Tests: fuentes-ubuntu.tests.sh, con apt de verdad sobre un directorio temporal
# y junto con apuntar_fuentes_a de action.yml.
#
# La acción fija FUENTES_UBUNTU en la carpeta aislada. Los tests también
# ajustan ESPEJOS_UBUNTU, LLAVERO_UBUNTU, SUDO (orden para escribir el
# fichero, «sudo» por defecto) y APT_CONFIG (la de apt).
set -uo pipefail

codename="${1:?Uso: fuentes-ubuntu.sh <codename>}"
fuentes="${FUENTES_UBUNTU:-/etc/apt/sources.list.d/ubuntu.sources}"
espejos="${ESPEJOS_UBUNTU:-/etc/apt/apt-mirrors.txt}"
llavero="${LLAVERO_UBUNTU:-/usr/share/keyrings/ubuntu-archive-keyring.gpg}"
sudo="${SUDO-sudo}"
dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

fallar() { echo "::error::$1" >&2; exit 1; }

# Espejos de reserva que elegir-espejo.sh puede poner en las fuentes.
mapfile -t reservas < <(sed -nE 's#^[[:space:]]*(https://[a-z0-9.-]+/ubuntu/)[[:space:]]*$#\1#p' "$dir/elegir-espejo.sh" 2>/dev/null)
[ "${#reservas[@]}" -gt 0 ] || fallar "No se pudo leer la lista de espejos de reserva de elegir-espejo.sh."

# «deb Packages <suite> <sitio>» de cada índice que apt descargaría.
indices() {
  apt-get "$@" indextargets --no-release-info \
    --format '$(TARGET_OF) $(IDENTIFIER) $(RELEASE) $(SITE)'
}

es_origen_ubuntu() {
  [ "$1" = "mirror+file:${espejos}" ] && return 0
  [[ "$1" =~ ^https?://(([a-z0-9-]+\.)*archive|security)\.ubuntu\.com/ubuntu/?$ ]] && return 0
  local r
  for r in "${reservas[@]}"; do [ "${1%/}" = "${r%/}" ] && return 0; done
  return 1
}

# 0 si los índices $1 incluyen paquetes binarios de la suite $2 servidos desde
# un origen Ubuntu.
sirve() {
  local tipo id suite sitio
  while read -r tipo id suite sitio; do
    [ "$tipo" = deb ] && [ "$id" = Packages ] && [ "$suite" = "$2" ] && es_origen_ubuntu "$sitio" && return 0
  done <<< "$1"
  return 1
}

todos="$(indices)" || fallar "apt-get indextargets no pudo leer las fuentes de apt."
sirve "$todos" "$codename" && sirve "$todos" "${codename}-security" && exit 0

# Qué sirven los demás ficheros, sin ubuntu.sources: lo que ya sirven no se
# escribe otra vez.
partes=
eval "$(apt-config shell partes Dir::Etc::sourceparts/d)" && [ -n "$partes" ] \
  || fallar "apt-config no da el directorio de fuentes."
aparte="$(mktemp -d)" || fallar "No se pudo crear un directorio temporal."
trap 'rm -rf "$aparte"' EXIT
propio="$(realpath -m "$fuentes")"
for f in "$partes"*.list "$partes"*.sources; do
  [ -f "$f" ] && [ "$(realpath -m "$f")" != "$propio" ] || continue
  cp "$f" "$aparte/" || fallar "No se pudo leer ${f}."
done
otros="$(indices -o "Dir::Etc::sourceparts=${aparte}/")" || fallar "apt-get indextargets no pudo leer las demás fuentes."

[ -s "$llavero" ] || fallar "No está el llavero ${llavero}: no se rehacen las fuentes de Ubuntu."

# El mirror+file de la imagen si existe; si no, la base de Azure, que la sonda
# de action.yml comprueba y apuntar_fuentes_a cambia si no responde.
if [ -s "$espejos" ]; then
  uri="mirror+file:${espejos}"
else
  uri=http://azure.archive.ubuntu.com/ubuntu/
fi

estrofas=()
if ! sirve "$otros" "$codename"; then
  estrofas+=('Types: deb' "URIs: ${uri}" "Suites: ${codename} ${codename}-updates ${codename}-backports"
    'Components: main universe restricted multiverse' "Signed-By: ${llavero}" '')
fi
if ! sirve "$otros" "${codename}-security"; then
  estrofas+=('Types: deb' "URIs: ${uri}" "Suites: ${codename}-security"
    'Components: main universe restricted multiverse' "Signed-By: ${llavero}" '')
fi
n=$(( ${#estrofas[@]} / 6 ))

echo "Se escriben las fuentes firmadas de Ubuntu en la carpeta aislada ${fuentes%/*}."
printf '%s\n' "${estrofas[@]}" | $sudo tee "$fuentes" > /dev/null || fallar "No se pudo escribir ${fuentes}."
cat "$fuentes"

# Lo que cuenta es lo que apt ve, no lo que dice el fichero: las dos suites
# desde un origen Ubuntu (sin -security la máquina se quedaría sin las
# correcciones de seguridad), y cada estrofa escrita con su firma.
todos="$(indices)" || fallar "apt-get indextargets no pudo leer las fuentes rehechas."
sirve "$todos" "$codename" && sirve "$todos" "${codename}-security" \
  || fallar "Tras rehacer ${fuentes}, apt sigue sin ver Ubuntu para ${codename} y ${codename}-security."
[ "$(grep -c '^URIs:' "$fuentes")" = "$n" ] && [ "$(grep -c "^Signed-By: ${llavero}\$" "$fuentes")" = "$n" ] \
  || fallar "Las fuentes rehechas no llevan la firma en cada estrofa."
exit 0
