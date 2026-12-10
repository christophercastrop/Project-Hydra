#!/usr/bin/env bash
# Garantiza que apt ve una fuente de Ubuntu activa para el codename dado y, si
# no la ve, rehace ubuntu.sources. Termina con 0 si apt ve (o vuelve a ver) las
# fuentes de Ubuntu del codename y de su pocket de security, y con 1 si no.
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
# Qué es «hay fuentes de Ubuntu»: se pregunta a apt, sin red, qué índices
# descargaría (`apt-get indextargets`). Así cuentan solo las fuentes activas de
# sources.list y de sources.list.d/*.{list,sources} (una estrofa con
# `Enabled: no` o una línea comentada no cuentan) y solo las de origen Ubuntu:
# archive.ubuntu.com y sus espejos regionales (azure., us-west-2.ec2., …),
# security.ubuntu.com o el mirror+file de la imagen. Un repositorio de terceros,
# aunque sirva la misma suite, no cuenta. Si apt ya ve Ubuntu en cualquier
# fichero, no se escribe nada: así no hay estrofas duplicadas con Signed-By en
# conflicto.
#
# Qué se escribe: las dos estrofas que la misma imagen trae en una máquina sana,
# con el mismo mirror+file, las mismas suites, los mismos componentes y el mismo
# Signed-By, así que apt sigue verificando cada InRelease con el llavero de
# Ubuntu de la imagen. Ni trusted ni verificación desactivada
# (AptAcotadoEnCiTests lo vigila). Después se vuelve a preguntar a apt: tiene que
# ver el codename y su -security desde un origen Ubuntu, o el guion falla
# cerrado. Tests: fuentes-ubuntu.tests.sh, con apt de verdad sobre un
# directorio temporal.
#
# Variables para los tests (en el CI van con su valor por defecto):
# FUENTES_UBUNTU, ESPEJOS_UBUNTU, LLAVERO_UBUNTU, SUDO (orden para escribir el
# fichero, «sudo» por defecto) y APT_CONFIG (la de apt).
set -uo pipefail

codename="${1:?Uso: fuentes-ubuntu.sh <codename>}"
fuentes="${FUENTES_UBUNTU:-/etc/apt/sources.list.d/ubuntu.sources}"
espejos="${ESPEJOS_UBUNTU:-/etc/apt/apt-mirrors.txt}"
llavero="${LLAVERO_UBUNTU:-/usr/share/keyrings/ubuntu-archive-keyring.gpg}"
sudo="${SUDO-sudo}"

# Índices que apt descargaría ahora, una línea por índice:
# «deb Packages <suite> <sitio>». Sin red y sin root.
indices=
leer_indices() {
  indices="$(apt-get indextargets --no-release-info \
    --format '$(TARGET_OF) $(IDENTIFIER) $(RELEASE) $(SITE)')"
}

# 0 si apt tiene un índice de paquetes binarios de la suite $1 servido desde un
# origen Ubuntu; 1 si no.
ve_ubuntu() {
  local tipo id suite sitio
  while read -r tipo id suite sitio; do
    [ "$tipo" = deb ] && [ "$id" = Packages ] && [ "$suite" = "$1" ] || continue
    [ "$sitio" = "mirror+file:${espejos}" ] && return 0
    [[ "$sitio" =~ ^https?://(([a-z0-9-]+\.)*archive|security)\.ubuntu\.com/ubuntu/?$ ]] && return 0
  done <<< "$indices"
  return 1
}

leer_indices || { echo "::error::apt-get indextargets no pudo leer las fuentes de apt." >&2; exit 1; }
ve_ubuntu "$codename" && exit 0

[ -s "$llavero" ] || { echo "::error::No está el llavero ${llavero}: no se rehacen las fuentes de Ubuntu." >&2; exit 1; }

# El mirror+file de la imagen si existe; si no, la base de Azure, que la sonda
# de action.yml comprueba y apuntar_fuentes_a cambia si no responde.
if [ -s "$espejos" ]; then
  uri="mirror+file:${espejos}"
else
  uri=http://azure.archive.ubuntu.com/ubuntu/
fi
echo "::warning::apt no ve ninguna fuente de Ubuntu para ${codename} (actions/runner-images#15501): se rehace ${fuentes} con ${uri}."

printf '%s\n' \
  'Types: deb' \
  "URIs: ${uri}" \
  "Suites: ${codename} ${codename}-updates ${codename}-backports" \
  'Components: main universe restricted multiverse' \
  "Signed-By: ${llavero}" \
  '' \
  'Types: deb' \
  "URIs: ${uri}" \
  "Suites: ${codename}-security" \
  'Components: main universe restricted multiverse' \
  "Signed-By: ${llavero}" \
  | $sudo tee "$fuentes" > /dev/null || { echo "::error::No se pudo escribir ${fuentes}." >&2; exit 1; }
cat "$fuentes"

# Lo que cuenta es lo que apt ve, no lo que dice el fichero: el codename y su
# -security desde un origen Ubuntu (sin -security la máquina se quedaría sin
# las correcciones de seguridad), y cada estrofa con su firma.
leer_indices || { echo "::error::apt-get indextargets no pudo leer las fuentes rehechas." >&2; exit 1; }
ve_ubuntu "$codename" && ve_ubuntu "${codename}-security" \
  || { echo "::error::Tras rehacer ${fuentes}, apt sigue sin ver Ubuntu para ${codename} y ${codename}-security." >&2; exit 1; }
[ "$(grep -c "^Signed-By: ${llavero}\$" "$fuentes")" = 2 ] \
  || { echo "::error::Las fuentes rehechas no llevan la firma en sus dos estrofas." >&2; exit 1; }
exit 0
